import assert from "node:assert/strict";
import { describe, it } from "node:test";

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";

import { REDACTED_TOKEN } from "../src/errors.ts";
import { GeekVideoApiClient } from "../src/geek-api-client.ts";
import { createGeekVideoMcpServer } from "../src/mcp-server.ts";

const DEMO_JWT =
  "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJkZW1vLTAwMDEtNDAwMC04MDAwLTAwMDAwMDAwMDAwMSIsImVtYWlsIjoiZGVtb0BnZWVrYXR5b3Vyc3BvdC5jb20ifQ.ZGVtb19zZWNyZXRfdG9rZW5fc2lnbmF0dXJl";

const PROJECT_ID = "22222222-2222-4222-8222-222222222222";
const SHORT_ID = "44444444-4444-4444-8444-444444444444";
const SAMPLE_LONG_FORM_ID = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const SAMPLE_SHORT_ID = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const SAMPLE_THUMBNAIL_ID = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";

interface CapturedCall {
  method: string;
  pathname: string;
  body: unknown;
}

function jsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { "content-type": "application/json" },
  });
}

async function createDemoHarness(
  handler: (call: CapturedCall) => Response | Promise<Response>,
) {
  const calls: CapturedCall[] = [];
  const fetchImpl: typeof fetch = async (input, init) => {
    const url = new URL(typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url);
    const method = (init?.method ?? "GET").toUpperCase();
    const rawBody = typeof init?.body === "string" ? init.body : undefined;
    const body = rawBody ? (JSON.parse(rawBody) as unknown) : undefined;
    const call: CapturedCall = { method, pathname: url.pathname, body };
    calls.push(call);
    return handler(call);
  };

  const apiClient = new GeekVideoApiClient({
    baseUrl: "https://api.example.test",
    bearerToken: DEMO_JWT,
    fetchImpl,
  });
  const server = createGeekVideoMcpServer(apiClient);
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  await server.connect(serverTransport);

  const client = new Client({ name: "demo-security-test", version: "1.0.0" });
  await client.connect(clientTransport);

  return {
    client,
    calls,
    close: async () => {
      await client.close();
      await server.close();
    },
  };
}

function parseToolJson(result: unknown): Record<string, unknown> {
  assert.ok(result !== null && typeof result === "object" && "content" in result);
  const content = (result as { content: Array<{ type: string; text?: string }> }).content;
  assert.ok(Array.isArray(content) && content.length > 0);
  const first = content[0];
  assert.equal(first?.type, "text");
  return JSON.parse(first?.text ?? "{}") as Record<string, unknown>;
}

describe("GeekVideoMcp demo status and demo_preview_only security", () => {
  it("video_demo_status returns validated demo quota and sample media IDs for a demo workspace", async () => {
    const h = await createDemoHarness((call) => {
      assert.equal(call.method, "GET");
      assert.equal(call.pathname, "/api/geek-video/demo/status");
      return jsonResponse({
        isDemo: true,
        dailyStoryboardLimit: 5,
        remainingStoryboardsToday: 4,
        sampleProjectId: PROJECT_ID,
        sampleLongFormMediaId: SAMPLE_LONG_FORM_ID,
        sampleShortMediaId: SAMPLE_SHORT_ID,
        sampleThumbnailMediaId: SAMPLE_THUMBNAIL_ID,
      });
    });

    try {
      const res = await h.client.callTool({ name: "video_demo_status", arguments: {} });
      assert.equal(res.isError, undefined);
      const parsed = parseToolJson(res);
      assert.equal(parsed["isDemo"], true);
      assert.equal(parsed["dailyStoryboardLimit"], 5);
      assert.equal(parsed["remainingStoryboardsToday"], 4);
      assert.equal(parsed["sampleProjectId"], PROJECT_ID);
      assert.equal(parsed["sampleLongFormMediaId"], SAMPLE_LONG_FORM_ID);
      assert.equal(parsed["sampleShortMediaId"], SAMPLE_SHORT_ID);
      assert.equal(parsed["sampleThumbnailMediaId"], SAMPLE_THUMBNAIL_ID);
    } finally {
      await h.close();
    }
  });

  it("video_demo_status returns non-demo status cleanly with null sample IDs", async () => {
    const h = await createDemoHarness(() =>
      jsonResponse({
        isDemo: false,
        dailyStoryboardLimit: 0,
        remainingStoryboardsToday: 0,
        sampleProjectId: null,
        sampleLongFormMediaId: null,
        sampleShortMediaId: null,
        sampleThumbnailMediaId: null,
      }),
    );

    try {
      const res = await h.client.callTool({ name: "video_demo_status", arguments: {} });
      assert.equal(res.isError, undefined);
      const parsed = parseToolJson(res);
      assert.equal(parsed["isDemo"], false);
      assert.equal(parsed["dailyStoryboardLimit"], 0);
      assert.equal(parsed["remainingStoryboardsToday"], 0);
      assert.equal(parsed["sampleProjectId"], null);
      assert.equal(parsed["sampleLongFormMediaId"], null);
      assert.equal(parsed["sampleShortMediaId"], null);
      assert.equal(parsed["sampleThumbnailMediaId"], null);
    } finally {
      await h.close();
    }
  });

  it("surfaces 403 demo_preview_only with sampleMediaId and sampleThumbnailMediaId on render and re-export refusals", async () => {
    const h = await createDemoHarness((call) => {
      if (call.pathname === `/api/geek-video/projects/${PROJECT_ID}/render`) {
        return jsonResponse(
          {
            error: "Demo workspaces are preview-only and cannot queue video renders.",
            code: "demo_preview_only",
            sampleMediaId: SAMPLE_LONG_FORM_ID,
            sampleThumbnailMediaId: SAMPLE_THUMBNAIL_ID,
          },
          403,
        );
      }
      if (call.pathname === `/api/geek-video/projects/${PROJECT_ID}/shorts/${SHORT_ID}/render`) {
        return jsonResponse(
          {
            error: "Demo workspaces are preview-only and cannot queue video renders.",
            code: "demo_preview_only",
            sampleMediaId: SAMPLE_SHORT_ID,
            sampleThumbnailMediaId: SAMPLE_THUMBNAIL_ID,
          },
          403,
        );
      }
      if (call.pathname === `/api/geek-video/projects/${PROJECT_ID}/re-export`) {
        return jsonResponse(
          {
            error: `Demo workspaces are preview-only. Token echo test ${DEMO_JWT}`,
            code: "demo_preview_only",
            sampleMediaId: SAMPLE_LONG_FORM_ID,
          },
          403,
        );
      }
      return jsonResponse({ error: "Unexpected route", code: "not_found" }, 404);
    });

    try {
      const longForm = await h.client.callTool({
        name: "video_render_long_form",
        arguments: { projectId: PROJECT_ID },
      });
      assert.equal(longForm.isError, true);
      const longBody = parseToolJson(longForm);
      assert.equal(longBody["status"], 403);
      assert.equal(longBody["code"], "demo_preview_only");
      assert.deepEqual(longBody["details"], {
        sampleMediaId: SAMPLE_LONG_FORM_ID,
        sampleThumbnailMediaId: SAMPLE_THUMBNAIL_ID,
      });

      const shortRender = await h.client.callTool({
        name: "video_render_short",
        arguments: { projectId: PROJECT_ID, shortId: SHORT_ID },
      });
      assert.equal(shortRender.isError, true);
      const shortBody = parseToolJson(shortRender);
      assert.equal(shortBody["status"], 403);
      assert.equal(shortBody["code"], "demo_preview_only");
      assert.deepEqual(shortBody["details"], {
        sampleMediaId: SAMPLE_SHORT_ID,
        sampleThumbnailMediaId: SAMPLE_THUMBNAIL_ID,
      });

      const reExport = await h.client.callTool({
        name: "video_reexport_local_project",
        arguments: { projectId: PROJECT_ID },
      });
      assert.equal(reExport.isError, true);
      const reExportBody = parseToolJson(reExport);
      assert.equal(reExportBody["status"], 403);
      assert.equal(reExportBody["code"], "demo_preview_only");
      assert.deepEqual(reExportBody["details"], {
        sampleMediaId: SAMPLE_LONG_FORM_ID,
      });
      assert.ok(!String(reExportBody["error"]).includes(DEMO_JWT));
      assert.ok(String(reExportBody["error"]).includes(REDACTED_TOKEN));
    } finally {
      await h.close();
    }
  });

  it("surfaces 403 demo_preview_only cleanly for visual generation, thumbnail generation, and publishing draft tools", async () => {
    const h = await createDemoHarness(() =>
      jsonResponse(
        {
          error: "Demo workspaces are preview-only and cannot perform paid or publishing operations.",
          code: "demo_preview_only",
        },
        403,
      ),
    );

    try {
      const checks = [
        h.client.callTool({
          name: "video_generate_scene_visual",
          arguments: { projectId: PROJECT_ID, sceneId: "scene_01" },
        }),
        h.client.callTool({
          name: "video_generate_thumbnail",
          arguments: { projectId: PROJECT_ID },
        }),
        h.client.callTool({
          name: "video_create_youtube_draft",
          arguments: {
            projectId: PROJECT_ID,
            privacy: "unlisted",
            madeForKids: false,
            alteredContent: false,
          },
        }),
        h.client.callTool({
          name: "video_create_short_drafts",
          arguments: { projectId: PROJECT_ID, shortId: SHORT_ID },
        }),
      ];

      const results = await Promise.all(checks);
      for (const res of results) {
        assert.equal(res.isError, true);
        const body = parseToolJson(res);
        assert.equal(body["status"], 403);
        assert.equal(body["code"], "demo_preview_only");
      }
      assert.equal(h.calls.length, 4);
    } finally {
      await h.close();
    }
  });
});
