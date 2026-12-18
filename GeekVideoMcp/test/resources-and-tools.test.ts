import assert from "node:assert/strict";
import { describe, it } from "node:test";

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { InMemoryTransport } from "@modelcontextprotocol/sdk/inMemory.js";

import { parseUuidParam } from "../src/contracts.ts";
import { GeekVideoMcpError, REDACTED_TOKEN } from "../src/errors.ts";
import { GeekVideoApiClient } from "../src/geek-api-client.ts";
import { createGeekVideoMcpServer } from "../src/mcp-server.ts";

const SAMPLE_JWT =
  "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMTExMTExMS0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDEiLCJzY29wZSI6ImdlZWstc29jaWFsLXYyLm1hbmFnZSJ9.c2lnbmF0dXJlX3NlY3JldF9wYXlsb2FkXzEyMzQ1";

const WORKSPACE_ID = "11111111-1111-4111-8111-111111111111";
const PROJECT_ID = "22222222-2222-4222-8222-222222222222";
const OTHER_PROJECT_ID = "99999999-9999-4999-8999-999999999999";
const STORYBOARD_ID = "33333333-3333-4333-8333-333333333333";
const SHORT_ID = "44444444-4444-4444-8444-444444444444";
const JOB_ID = "55555555-5555-4555-8555-555555555555";
const RAG_PROJECT_ID = "66666666-6666-4666-8666-666666666666";
const RUN_ID = "77777777-7777-4777-8777-777777777777";
const SITE_PAGE_ID = "88888888-8888-4888-8888-888888888888";
const MEDIA_ID = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const THUMB_MEDIA_ID = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const DRAFT_ID = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const SHORT_DRAFT_LI_ID = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
const SHORT_DRAFT_IG_ID = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
const USER_ID = "ffffffff-ffff-4fff-8fff-ffffffffffff";
const NOW = "2026-04-20T15:30:00Z";

interface CapturedRequest {
  url: string;
  pathname: string;
  search: string;
  method: string;
  headers: Headers;
  body: unknown;
}

function makeBrandFixture() {
  return {
    workspaceId: WORKSPACE_ID,
    slug: "acme-studio",
    customDomain: "video.acme.example",
    appName: "Acme Video Studio",
    logoMediaId: MEDIA_ID,
    faviconMediaId: null,
    watermarkMediaId: null,
    themeTokens: {
      canvasColor: "#101820",
      accentColor: "#f2aa4c",
      accentHoverColor: "#d99235",
      headingFont: "Inter",
      bodyFont: "Inter",
      footerText: "Acme Studio",
    },
    defaultVoiceId: "am_mark",
    defaultFps: 24,
    defaultResolution: "1920x1080",
    brandAssets: {
      logo_light: "logos/light.png",
      mascot_front: "mascots/front.png",
    },
    updatedAt: NOW,
  };
}

function makeToolsPagesFixture() {
  return {
    pathPrefix: "/tools/",
    totalCount: 1,
    pages: [
      {
        ragProjectId: RAG_PROJECT_ID,
        runId: RUN_ID,
        sitePageId: SITE_PAGE_ID,
        url: "https://tenant.example.com/tools/marketing/zapier",
        title: "Zapier Automation Guide",
        section: "tools",
        crawledAt: NOW,
      },
    ],
  };
}

function makeProjectFixture(overrides: Record<string, unknown> = {}) {
  return {
    id: PROJECT_ID,
    workspaceId: WORKSPACE_ID,
    sourceType: "site_page",
    ragProjectId: RAG_PROJECT_ID,
    sourcePageId: SITE_PAGE_ID,
    sourceUrl: "https://tenant.example.com/tools/marketing/zapier",
    sourceTitle: "Zapier Automation Guide",
    contentAngle: "tool_overview",
    status: "storyboard_ready",
    version: 2,
    longFormMediaId: MEDIA_ID,
    thumbnailMediaId: THUMB_MEDIA_ID,
    durationMs: 92_500,
    localProjectPath: "/studio/projects/acme-studio/zapier/project.concat",
    youTubeDraftId: null,
    youTubePostId: null,
    youTubeUrl: null,
    createdByUserId: USER_ID,
    createdAt: NOW,
    updatedAt: NOW,
    ...overrides,
  };
}

function makeStoryboardFixture(overrides: Record<string, unknown> = {}) {
  return {
    id: STORYBOARD_ID,
    workspaceId: WORKSPACE_ID,
    videoProjectId: PROJECT_ID,
    title: "Zapier Automation Walkthrough",
    description: "Learn how small businesses automate repetitive handoffs using Zapier.",
    tags: ["automation", "zapier"],
    voiceId: "am_mark",
    canvasColor: "#101820",
    aspectRatio: "16:9",
    fps: 24,
    scenes: [
      {
        sceneId: "scene-1",
        chapterTitle: "Introduction",
        narrationText: "Connect your everyday apps in minutes without writing custom glue code.",
        visualPreset: "logo_intro",
        layers: [{ kind: "brand_asset", assetSlot: "logo_light", mediaId: null, text: null, props: null }],
        titleOverlay: "Zapier Automation",
        generatedVisualMediaId: null,
        shortCandidate: true,
        shortHookHint: "Stop copying data between apps by hand.",
        estimatedDurationMs: 6_500,
      },
    ],
    guardrailReport: {
      passed: true,
      errorCount: 0,
      warningCount: 0,
      issues: [],
    },
    version: 3,
    updatedAt: NOW,
    ...overrides,
  };
}

function makeShortFixture(overrides: Record<string, unknown> = {}) {
  return {
    id: SHORT_ID,
    workspaceId: WORKSPACE_ID,
    videoProjectId: PROJECT_ID,
    title: "Stop copying data between apps",
    hookText: "Stop copying data between apps by hand.",
    sourceMode: "native_scenes",
    sceneIds: ["scene-1"],
    startMs: null,
    endMs: null,
    cropMode: "native_vertical",
    captionStyle: "word_highlight",
    ctaText: "Watch the full walkthrough on our channel.",
    localProjectPath: "/studio/projects/acme-studio/zapier/short-1.concat",
    outputMediaId: MEDIA_ID,
    thumbnailMediaId: THUMB_MEDIA_ID,
    status: "rendered",
    createdAt: NOW,
    updatedAt: NOW,
    ...overrides,
  };
}

function makePlannedShortsFixture() {
  return {
    projectId: PROJECT_ID,
    aspectRatio: "9:16",
    scenePadMs: 300,
    shorts: [makeShortFixture({ status: "planned", outputMediaId: null, localProjectPath: null })],
  };
}

function makeRenderJobFixture(overrides: Record<string, unknown> = {}) {
  return {
    id: JOB_ID,
    workspaceId: WORKSPACE_ID,
    videoProjectId: PROJECT_ID,
    videoShortId: null,
    jobType: "long_form",
    renderSpec: {
      jobId: JOB_ID,
      workspaceId: WORKSPACE_ID,
      videoProjectId: PROJECT_ID,
      videoShortId: null,
      jobType: "long_form",
      voiceId: "am_mark",
      canvasColor: "#101820",
      aspectRatio: "16:9",
      fps: 24,
      resolution: "1920x1080",
      scenePadMs: 300,
      scenes: makeStoryboardFixture().scenes,
      brandAssets: { logo_light: "logos/light.png" },
      captionStyle: null,
      ctaText: null,
      hookText: null,
      localProjectPath: null,
      sourceMediaId: null,
      startMs: null,
      endMs: null,
      cropMode: null,
      appName: "Acme Video Studio",
      logoMediaId: MEDIA_ID,
      watermarkMediaId: null,
    },
    status: "queued",
    progressPct: 0,
    workerId: null,
    leaseExpiresAt: null,
    localProjectPath: null,
    outputMediaId: null,
    thumbnailMediaId: null,
    errorMessage: null,
    createdAt: NOW,
    updatedAt: NOW,
    completedAt: null,
    ...overrides,
  };
}

function makeDraftFixture(overrides: Record<string, unknown> = {}) {
  return {
    id: DRAFT_ID,
    workspaceId: WORKSPACE_ID,
    runId: null,
    method: "standalone",
    platform: "youtube",
    postType: "video_long_form",
    title: "Zapier Automation Walkthrough",
    bodyText: "Learn how small businesses automate repetitive handoffs using Zapier.",
    mediaId: MEDIA_ID,
    carouselSlides: null,
    hashtags: null,
    createdAt: NOW,
    updatedAt: NOW,
    linkUrl: null,
    graphic: null,
    pictureMediaId: null,
    reviewState: "approved",
    reviewedAt: null,
    plannedFor: null,
    postKind: null,
    campaign: null,
    variant: null,
    callout: null,
    tool: null,
    useCase: null,
    plannedAt: null,
    publishState: null,
    publishAt: null,
    postId: null,
    publishNote: null,
    writtenFor: null,
    validationReport: { passed: true, violations: [] },
    validationContentHash: "abc123",
    carouselSpecJson: null,
    renderPreflightJson: {
      youtubePrivacy: "unlisted",
      youtubeMadeForKids: false,
      youtubeAlteredContent: true,
    },
    sourceVideoProjectId: PROJECT_ID,
    awaitingYouTubeUrl: false,
    ...overrides,
  };
}

async function createConnectedHarness(
  handler: (req: CapturedRequest) => Response | Promise<Response>,
) {
  const captured: CapturedRequest[] = [];
  const fetchImpl: typeof fetch = async (input, init) => {
    const rawUrl = typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
    const parsed = new URL(rawUrl);
    const bodyText = typeof init?.body === "string" ? init.body : undefined;
    const req: CapturedRequest = {
      url: rawUrl,
      pathname: parsed.pathname,
      search: parsed.search,
      method: (init?.method ?? "GET").toUpperCase(),
      headers: new Headers(init?.headers),
      body: bodyText ? JSON.parse(bodyText) : undefined,
    };
    captured.push(req);
    return handler(req);
  };

  const apiClient = new GeekVideoApiClient({
    baseUrl: "https://api.example.com",
    bearerToken: SAMPLE_JWT,
    requestTimeoutMs: 5_000,
    fetchImpl,
  });

  const server = createGeekVideoMcpServer(apiClient);
  const client = new Client({ name: "test-client", version: "1.0.0" });
  const [clientTransport, serverTransport] = InMemoryTransport.createLinkedPair();
  await Promise.all([server.connect(serverTransport), client.connect(clientTransport)]);

  return {
    client,
    server,
    captured,
    async close() {
      await Promise.all([client.close(), server.close()]);
    },
  };
}

function jsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: { "content-type": "application/json" },
  });
}

function parseFirstTextContent(result: unknown): Record<string, unknown> {
  assert.ok(result && typeof result === "object" && "content" in result, "Expected tool result with content");
  const content = (result as { content?: unknown }).content;
  assert.ok(Array.isArray(content), "Expected tool result content array");
  const first = content[0] as { type?: string; text?: string } | undefined;
  assert.ok(first && first.type === "text" && typeof first.text === "string");
  return JSON.parse(first.text) as Record<string, unknown>;
}

describe("GeekVideoMcp resources (all 8)", () => {
  it("lists all 4 static resources and all 4 resource templates with application/json mimeType", async () => {
    const h = await createConnectedHarness(() => jsonResponse({}));
    try {
      const staticResult = await h.client.listResources();
      const staticUris = staticResult.resources.map((r) => r.uri).sort();
      assert.deepEqual(staticUris, [
        "geek-video://brand",
        "geek-video://news-articles",
        "geek-video://projects",
        "geek-video://tools-pages",
      ]);
      for (const r of staticResult.resources) {
        assert.equal(r.mimeType, "application/json");
      }

      const templateResult = await h.client.listResourceTemplates();
      const templateUris = templateResult.resourceTemplates.map((t) => t.uriTemplate).sort();
      assert.deepEqual(templateUris, [
        "geek-video://jobs/{jobId}",
        "geek-video://projects/{id}",
        "geek-video://projects/{id}/shorts",
        "geek-video://projects/{id}/storyboard",
      ]);
      for (const t of templateResult.resourceTemplates) {
        assert.equal(t.mimeType, "application/json");
      }
    } finally {
      await h.close();
    }
  });

  it("reads every single one of the 8 resources with validated JSON and caller Bearer JWT", async () => {
    const brand = makeBrandFixture();
    const toolsPages = makeToolsPagesFixture();
    const newsArticles = {
      topic: "ai-news",
      days: 7,
      articles: [
        {
          resolvedUrl: "https://news.example.com/ai-scheduling",
          headline: "AI scheduling tools cut admin time for small businesses",
          publisherName: "Tech Daily",
          datePublished: NOW,
        },
      ],
    };
    const projects = [makeProjectFixture()];
    const project = makeProjectFixture();
    const storyboard = makeStoryboardFixture();
    const shorts = [makeShortFixture()];
    const job = makeRenderJobFixture();

    const h = await createConnectedHarness((req) => {
      assert.equal(req.headers.get("authorization"), `Bearer ${SAMPLE_JWT}`);
      assert.equal(req.headers.get("x-api-key"), null);

      if (req.method === "GET" && req.pathname === "/api/geek-video/brand") return jsonResponse(brand);
      if (req.method === "GET" && req.pathname === "/api/geek-video/tools-pages") return jsonResponse(toolsPages);
      if (req.method === "GET" && req.pathname === "/api/geek-video/news-articles") return jsonResponse(newsArticles);
      if (req.method === "GET" && req.pathname === "/api/geek-video/projects") return jsonResponse(projects);
      if (req.method === "GET" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}`) return jsonResponse(project);
      if (req.method === "GET" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/storyboard`) {
        return jsonResponse(storyboard);
      }
      if (req.method === "GET" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/shorts`) {
        return jsonResponse(shorts);
      }
      if (req.method === "GET" && req.pathname === `/api/geek-video/jobs/${JOB_ID}`) return jsonResponse(job);
      return jsonResponse({ error: "unexpected route", code: "not_found" }, 404);
    });

    try {
      const checks: Array<{ uri: string; expected: unknown }> = [
        { uri: "geek-video://brand", expected: brand },
        { uri: "geek-video://tools-pages", expected: toolsPages },
        { uri: "geek-video://news-articles", expected: newsArticles },
        { uri: "geek-video://projects", expected: projects },
        { uri: `geek-video://projects/${PROJECT_ID}`, expected: project },
        { uri: `geek-video://projects/${PROJECT_ID}/storyboard`, expected: storyboard },
        { uri: `geek-video://projects/${PROJECT_ID}/shorts`, expected: shorts },
        { uri: `geek-video://jobs/${JOB_ID}`, expected: job },
      ];

      for (const { uri, expected } of checks) {
        const res = await h.client.readResource({ uri });
        assert.equal(res.contents.length, 1);
        const item = res.contents[0]!;
        assert.equal(item.uri, uri);
        assert.equal(item.mimeType, "application/json");
        assert.ok("text" in item && typeof item.text === "string");
        assert.deepEqual(JSON.parse(item.text), expected);
      }

      assert.equal(h.captured.length, 8);
    } finally {
      await h.close();
    }
  });

  it("rejects invalid or all-zero UUIDs on template resources without calling GeekAPI", async () => {
    const h = await createConnectedHarness(() => {
      throw new Error("GeekAPI must not be called for invalid UUID resource URIs");
    });

    try {
      const badUris = [
        "geek-video://projects/not-a-uuid",
        "geek-video://projects/00000000-0000-0000-0000-000000000000",
        "geek-video://projects/not-a-uuid/storyboard",
        "geek-video://projects/not-a-uuid/shorts",
        "geek-video://jobs/bad-job-id",
        "geek-video://jobs/00000000-0000-0000-0000-000000000000",
      ];

      for (const uri of badUris) {
        await assert.rejects(
          () => h.client.readResource({ uri }),
          (err: unknown) => {
            assert.ok(err instanceof Error);
            assert.match(err.message, /uuid|guid/i);
            return true;
          },
        );
      }

      assert.equal(h.captured.length, 0);
    } finally {
      await h.close();
    }
  });

  it("rejects malformed upstream GeekAPI responses on resource read via strict Zod validation", async () => {
    const h = await createConnectedHarness(() =>
      jsonResponse({ workspaceId: "not-a-uuid", slug: "" }),
    );

    try {
      await assert.rejects(
        () => h.client.readResource({ uri: "geek-video://brand" }),
        (err: unknown) => {
          assert.ok(err instanceof Error);
          assert.match(err.message, /invalid.*payload/i);
          assert.doesNotMatch(err.message, /eyJhbGci/);
          return true;
        },
      );
    } finally {
      await h.close();
    }
  });
});

describe("GeekVideoMcp tools (all 18)", () => {
  it("lists the exact 18 video_* tools", async () => {
    const h = await createConnectedHarness(() => jsonResponse({}));
    try {
      const res = await h.client.listTools();
      const names = res.tools.map((t) => t.name).sort();
      assert.deepEqual(names, [
        "video_cancel_job",
        "video_create_project",
        "video_create_short_drafts",
        "video_create_youtube_draft",
        "video_demo_status",
        "video_generate_scene_visual",
        "video_generate_storyboard",
        "video_generate_thumbnail",
        "video_get_brand_kit",
        "video_get_job_status",
        "video_list_news_articles",
        "video_list_tools_pages",
        "video_plan_shorts",
        "video_reexport_local_project",
        "video_render_long_form",
        "video_render_short",
        "video_update_brand_kit",
        "video_update_storyboard",
      ]);
      assert.equal(res.tools.length, 18);
    } finally {
      await h.close();
    }
  });

  it("invokes the 14 core workflow tools with exact GeekAPI HTTP methods, routes, queries, bodies, and validated structuredContent", async () => {
    const brand = makeBrandFixture();
    const toolsPages = makeToolsPagesFixture();
    const project = makeProjectFixture();
    const storyboardWithWarning = makeStoryboardFixture({
      version: 4,
      guardrailReport: {
        passed: false,
        errorCount: 1,
        warningCount: 1,
        issues: [
          {
            field: "scenes[0].narrationText",
            severity: "error",
            code: "banned_term",
            message: "Use small businesses instead of SMBs.",
            ruleId: null,
            suggestion: "Replace SMBs with small businesses.",
          },
          {
            field: "title",
            severity: "warning",
            code: "title_length",
            message: "Keep titles concise for YouTube.",
            ruleId: null,
            suggestion: null,
          },
        ],
      },
    });
    const longFormJob = makeRenderJobFixture();
    const reexportJob = makeRenderJobFixture({ jobType: "re_export" });
    const plannedShorts = makePlannedShortsFixture();
    const shortJob = makeRenderJobFixture({ videoShortId: SHORT_ID, jobType: "short_repurpose" });
    const ytDraft = makeDraftFixture();
    const shortDrafts = [
      makeDraftFixture({
        id: SHORT_DRAFT_LI_ID,
        platform: "linkedin",
        postType: "short_video",
        awaitingYouTubeUrl: true,
      }),
      makeDraftFixture({
        id: SHORT_DRAFT_IG_ID,
        platform: "instagram",
        postType: "short_video",
        awaitingYouTubeUrl: false,
      }),
    ];
    const cancelledJob = makeRenderJobFixture({ status: "cancelled" });

    const h = await createConnectedHarness((req) => {
      assert.equal(req.headers.get("authorization"), `Bearer ${SAMPLE_JWT}`);
      assert.equal(req.headers.get("x-api-key"), null);

      if (req.method === "GET" && req.pathname === "/api/geek-video/brand") return jsonResponse(brand);
      if (req.method === "PUT" && req.pathname === "/api/geek-video/brand") return jsonResponse(brand);
      if (req.method === "GET" && req.pathname === "/api/geek-video/tools-pages") return jsonResponse(toolsPages);
      if (req.method === "POST" && req.pathname === "/api/geek-video/projects") return jsonResponse(project, 201);
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/storyboard/generate`) {
        return jsonResponse(makeStoryboardFixture());
      }
      if (req.method === "PATCH" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/storyboard`) {
        return jsonResponse(storyboardWithWarning);
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/render`) {
        return jsonResponse(longFormJob, 201);
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/re-export`) {
        return jsonResponse(reexportJob, 201);
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/shorts/plan`) {
        return jsonResponse(plannedShorts);
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/shorts/${SHORT_ID}/render`) {
        return jsonResponse(shortJob, 201);
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/youtube-draft`) {
        return jsonResponse(ytDraft, 201);
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/shorts/${SHORT_ID}/drafts`) {
        return jsonResponse(shortDrafts);
      }
      if (req.method === "GET" && req.pathname === `/api/geek-video/jobs/${JOB_ID}`) {
        return jsonResponse(longFormJob);
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/jobs/${JOB_ID}/cancel`) {
        return jsonResponse(cancelledJob);
      }
      return jsonResponse({ error: `Unexpected ${req.method} ${req.pathname}`, code: "not_found" }, 404);
    });

    try {
      // 1. video_get_brand_kit
      const r1 = await h.client.callTool({ name: "video_get_brand_kit", arguments: {} });
      assert.ok(!r1.isError);
      assert.deepEqual(r1.structuredContent, brand);
      assert.deepEqual(parseFirstTextContent(r1), brand);
      assert.equal(h.captured.at(-1)?.method, "GET");
      assert.equal(h.captured.at(-1)?.pathname, "/api/geek-video/brand");

      // 2. video_update_brand_kit
      const updateBrandArgs = {
        slug: "acme-studio",
        appName: "Acme Video Studio",
        defaultVoiceId: "am_mark",
        defaultFps: 24,
        defaultResolution: "1920x1080",
        themeTokens: { canvasColor: "#101820", accentColor: "#f2aa4c" },
        brandAssets: { logo_light: "logos/light.png" },
      };
      const r2 = await h.client.callTool({ name: "video_update_brand_kit", arguments: updateBrandArgs });
      assert.ok(!r2.isError);
      assert.deepEqual(r2.structuredContent, brand);
      assert.equal(h.captured.at(-1)?.method, "PUT");
      assert.equal(h.captured.at(-1)?.pathname, "/api/geek-video/brand");
      assert.deepEqual(h.captured.at(-1)?.body, updateBrandArgs);

      // 3. video_list_tools_pages
      const r3 = await h.client.callTool({
        name: "video_list_tools_pages",
        arguments: { pathPrefix: "/tools/", ragProjectId: RAG_PROJECT_ID, search: "zapier" },
      });
      assert.ok(!r3.isError);
      assert.deepEqual(r3.structuredContent, toolsPages);
      assert.equal(h.captured.at(-1)?.method, "GET");
      assert.equal(h.captured.at(-1)?.pathname, "/api/geek-video/tools-pages");
      assert.equal(
        h.captured.at(-1)?.search,
        `?pathPrefix=%2Ftools%2F&ragProjectId=${RAG_PROJECT_ID}&search=zapier`,
      );

      // 4. video_create_project
      const createProjectArgs = {
        sourceType: "site_page",
        sourceTitle: "Zapier Automation Guide",
        contentAngle: "tool_overview",
        ragProjectId: RAG_PROJECT_ID,
        sourcePageId: SITE_PAGE_ID,
        sourceUrl: "https://tenant.example.com/tools/marketing/zapier",
      };
      const r4 = await h.client.callTool({ name: "video_create_project", arguments: createProjectArgs });
      assert.ok(!r4.isError);
      assert.deepEqual(r4.structuredContent, project);
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, "/api/geek-video/projects");
      assert.deepEqual(h.captured.at(-1)?.body, createProjectArgs);

      // 5. video_generate_storyboard
      const r5 = await h.client.callTool({
        name: "video_generate_storyboard",
        arguments: { projectId: PROJECT_ID },
      });
      assert.ok(!r5.isError);
      assert.deepEqual(r5.structuredContent, makeStoryboardFixture());
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/storyboard/generate`);

      // 6. video_update_storyboard — must send expectedVersion and immediately return guardrailReport
      const updateStoryboardArgs = {
        projectId: PROJECT_ID,
        expectedVersion: 3,
        title: "Zapier Automation Walkthrough",
        description: "Learn how small businesses automate repetitive handoffs using Zapier.",
        tags: ["automation", "zapier"],
        scenes: [
          {
            sceneId: "scene-1",
            chapterTitle: "Introduction",
            narrationText: "SMBs save hours with Zapier.",
            visualPreset: "logo_intro",
            shortCandidate: true,
          },
        ],
      };
      const r6 = await h.client.callTool({
        name: "video_update_storyboard",
        arguments: updateStoryboardArgs,
      });
      assert.ok(!r6.isError);
      assert.deepEqual(r6.structuredContent, storyboardWithWarning);
      const savedStoryboard = r6.structuredContent as {
        guardrailReport: { passed: boolean; errorCount: number; warningCount: number; issues: unknown[] };
      };
      assert.equal(savedStoryboard.guardrailReport.passed, false);
      assert.equal(savedStoryboard.guardrailReport.errorCount, 1);
      assert.equal(savedStoryboard.guardrailReport.warningCount, 1);
      assert.equal(savedStoryboard.guardrailReport.issues.length, 2);
      assert.equal(h.captured.at(-1)?.method, "PATCH");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/storyboard`);
      assert.deepEqual(h.captured.at(-1)?.body, {
        expectedVersion: 3,
        title: "Zapier Automation Walkthrough",
        description: "Learn how small businesses automate repetitive handoffs using Zapier.",
        tags: ["automation", "zapier"],
        scenes: [
          {
            sceneId: "scene-1",
            chapterTitle: "Introduction",
            narrationText: "SMBs save hours with Zapier.",
            visualPreset: "logo_intro",
            shortCandidate: true,
          },
        ],
      });

      // 7. video_render_long_form
      const r7 = await h.client.callTool({
        name: "video_render_long_form",
        arguments: { projectId: PROJECT_ID, scenePadMs: 450 },
      });
      assert.ok(!r7.isError);
      assert.deepEqual(r7.structuredContent, longFormJob);
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/render`);
      assert.deepEqual(h.captured.at(-1)?.body, { scenePadMs: 450 });

      // 8. video_reexport_local_project
      const r8 = await h.client.callTool({
        name: "video_reexport_local_project",
        arguments: { projectId: PROJECT_ID },
      });
      assert.ok(!r8.isError);
      assert.deepEqual(r8.structuredContent, reexportJob);
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/re-export`);
      assert.equal(h.captured.at(-1)?.body, undefined);

      // 9. video_plan_shorts
      const r9 = await h.client.callTool({
        name: "video_plan_shorts",
        arguments: {
          projectId: PROJECT_ID,
          sceneGroups: [["scene-1"]],
          captionStyle: "word_highlight",
          ctaText: "Watch the full walkthrough.",
          replaceExistingPlanned: true,
        },
      });
      assert.ok(!r9.isError);
      assert.deepEqual(r9.structuredContent, plannedShorts);
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/shorts/plan`);
      assert.deepEqual(h.captured.at(-1)?.body, {
        sceneGroups: [["scene-1"]],
        captionStyle: "word_highlight",
        ctaText: "Watch the full walkthrough.",
        replaceExistingPlanned: true,
      });

      // 10. video_render_short
      const r10 = await h.client.callTool({
        name: "video_render_short",
        arguments: { projectId: PROJECT_ID, shortId: SHORT_ID, scenePadMs: 300 },
      });
      assert.ok(!r10.isError);
      assert.deepEqual(r10.structuredContent, shortJob);
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/shorts/${SHORT_ID}/render`);
      assert.deepEqual(h.captured.at(-1)?.body, { scenePadMs: 300 });

      // 11. video_create_youtube_draft
      const r11 = await h.client.callTool({
        name: "video_create_youtube_draft",
        arguments: {
          projectId: PROJECT_ID,
          privacy: "unlisted",
          madeForKids: false,
          alteredContent: true,
          title: "Zapier Automation Walkthrough",
          description: "Learn how small businesses automate repetitive handoffs using Zapier.",
          tags: ["zapier", "automation"],
          thumbnailMediaId: THUMB_MEDIA_ID,
        },
      });
      assert.ok(!r11.isError);
      assert.deepEqual(r11.structuredContent, ytDraft);
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/youtube-draft`);
      assert.deepEqual(h.captured.at(-1)?.body, {
        privacy: "unlisted",
        madeForKids: false,
        alteredContent: true,
        title: "Zapier Automation Walkthrough",
        description: "Learn how small businesses automate repetitive handoffs using Zapier.",
        tags: ["zapier", "automation"],
        thumbnailMediaId: THUMB_MEDIA_ID,
      });

      // 12. video_create_short_drafts (array wrapped in clean object envelope for structuredContent)
      const r12 = await h.client.callTool({
        name: "video_create_short_drafts",
        arguments: {
          projectId: PROJECT_ID,
          shortId: SHORT_ID,
          platforms: ["linkedin", "instagram"],
          ctaText: "See the complete breakdown.",
          captions: { linkedin: "Automate handoffs in minutes." },
        },
      });
      assert.ok(!r12.isError);
      assert.deepEqual(r12.structuredContent, { drafts: shortDrafts, count: 2 });
      assert.deepEqual(parseFirstTextContent(r12), { drafts: shortDrafts, count: 2 });
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/projects/${PROJECT_ID}/shorts/${SHORT_ID}/drafts`);
      assert.deepEqual(h.captured.at(-1)?.body, {
        platforms: ["linkedin", "instagram"],
        ctaText: "See the complete breakdown.",
        captions: { linkedin: "Automate handoffs in minutes." },
      });

      // 13. video_get_job_status
      const r13 = await h.client.callTool({
        name: "video_get_job_status",
        arguments: { jobId: JOB_ID },
      });
      assert.ok(!r13.isError);
      assert.deepEqual(r13.structuredContent, longFormJob);
      assert.equal(h.captured.at(-1)?.method, "GET");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/jobs/${JOB_ID}`);

      // 14. video_cancel_job
      const r14 = await h.client.callTool({
        name: "video_cancel_job",
        arguments: { jobId: JOB_ID },
      });
      assert.ok(!r14.isError);
      assert.deepEqual(r14.structuredContent, cancelledJob);
      assert.equal(h.captured.at(-1)?.method, "POST");
      assert.equal(h.captured.at(-1)?.pathname, `/api/geek-video/jobs/${JOB_ID}/cancel`);

      assert.equal(h.captured.length, 14);
    } finally {
      await h.close();
    }
  });

  for (const contentAngle of ["educational", "software_tutorial"] as const)
  it(`accepts the ${contentAngle} content angle when creating a project and in the returned project`, async () => {
    const project = makeProjectFixture({ contentAngle });
    const h = await createConnectedHarness(() => jsonResponse(project));

    try {
      const args = { sourceType: "script", sourceTitle: "How Invoices Work", contentAngle };
      const res = await h.client.callTool({ name: "video_create_project", arguments: args });
      assert.ok(!res.isError);
      assert.deepEqual(res.structuredContent, project);
      assert.deepEqual(h.captured.at(-1)?.body, args);
    } finally {
      await h.close();
    }
  });

  it("invokes video_generate_scene_visual and video_generate_thumbnail with URL-encoded sceneId and strict validation", async () => {
    const h = await createConnectedHarness((req) => {
      if (
        req.method === "POST" &&
        req.pathname === `/api/geek-video/projects/${PROJECT_ID}/scenes/scene%2F1%20hero/generate-visual`
      ) {
        return jsonResponse({
          projectId: PROJECT_ID,
          sceneId: "scene/1 hero",
          mediaId: MEDIA_ID,
          contentType: "image/png",
          provider: "openai",
          storyboardVersion: 4,
          updatedAt: NOW,
        });
      }
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/thumbnail/generate`) {
        return jsonResponse({
          projectId: PROJECT_ID,
          thumbnailMediaId: THUMB_MEDIA_ID,
          contentType: "image/png",
          provider: "google-imagen",
          projectVersion: 3,
          updatedAt: NOW,
        });
      }
      return jsonResponse({ error: "not found", code: "not_found" }, 404);
    });

    try {
      const visualRes = await h.client.callTool({
        name: "video_generate_scene_visual",
        arguments: {
          projectId: PROJECT_ID,
          sceneId: "scene/1 hero",
          prompt: "Show our mascot pointing at an invoice workflow diagram.",
          overlayTitle: "Automated Invoices",
          overlaySubtitle: "Save hours each week",
          provider: "openai",
          useMascotReference: true,
        },
      });
      assert.notEqual(visualRes.isError, true);
      const visualBody = parseFirstTextContent(visualRes);
      assert.equal(visualBody["mediaId"], MEDIA_ID);
      assert.equal(visualBody["storyboardVersion"], 4);
      assert.deepEqual(h.captured[0]!.body, {
        prompt: "Show our mascot pointing at an invoice workflow diagram.",
        overlayTitle: "Automated Invoices",
        overlaySubtitle: "Save hours each week",
        provider: "openai",
        useMascotReference: true,
      });

      const thumbRes = await h.client.callTool({
        name: "video_generate_thumbnail",
        arguments: {
          projectId: PROJECT_ID,
          overlayTitle: "Zapier Workflow Guide",
          provider: "google-imagen",
          useMascotReference: false,
          referenceMediaId: MEDIA_ID,
        },
      });
      assert.notEqual(thumbRes.isError, true);
      const thumbBody = parseFirstTextContent(thumbRes);
      assert.equal(thumbBody["thumbnailMediaId"], THUMB_MEDIA_ID);
      assert.equal(thumbBody["projectVersion"], 3);
      assert.deepEqual(h.captured[1]!.body, {
        overlayTitle: "Zapier Workflow Guide",
        provider: "google-imagen",
        useMascotReference: false,
        referenceMediaId: MEDIA_ID,
      });

      // Invalid provider must be rejected before hitting GeekAPI
      const badProvider = await h.client.callTool({
        name: "video_generate_thumbnail",
        arguments: { projectId: PROJECT_ID, provider: "unknown-provider" },
      });
      assert.equal(badProvider.isError, true);
      assert.equal(h.captured.length, 2);
    } finally {
      await h.close();
    }
  });

  it("enforces strict Zod input validation before calling GeekAPI", async () => {
    const h = await createConnectedHarness(() => {
      throw new Error("GeekAPI must not be called when tool input fails Zod validation");
    });

    try {
      // Missing expectedVersion on video_update_storyboard
      const missingVersion = await h.client.callTool({
        name: "video_update_storyboard",
        arguments: {
          projectId: PROJECT_ID,
          title: "Missing Version",
          description: "No expectedVersion supplied.",
        },
      });
      assert.equal(missingVersion.isError, true);

      // Missing explicit YouTube disclosures (must NEVER default privacy/madeForKids/alteredContent)
      const missingPrivacy = await h.client.callTool({
        name: "video_create_youtube_draft",
        arguments: {
          projectId: PROJECT_ID,
          madeForKids: false,
          alteredContent: false,
        },
      });
      assert.equal(missingPrivacy.isError, true);

      const missingAltered = await h.client.callTool({
        name: "video_create_youtube_draft",
        arguments: {
          projectId: PROJECT_ID,
          privacy: "private",
          madeForKids: false,
        },
      });
      assert.equal(missingAltered.isError, true);

      // YouTube title containing forbidden '<' character
      const badYouTubeTitle = await h.client.callTool({
        name: "video_create_youtube_draft",
        arguments: {
          projectId: PROJECT_ID,
          privacy: "private",
          madeForKids: false,
          alteredContent: false,
          title: "Bad <Title>",
        },
      });
      assert.equal(badYouTubeTitle.isError, true);

      // Out-of-range scenePadMs
      const badScenePad = await h.client.callTool({
        name: "video_render_long_form",
        arguments: { projectId: PROJECT_ID, scenePadMs: 99_999 },
      });
      assert.equal(badScenePad.isError, true);

      // Invalid UUID & empty GUID
      const badJobId = await h.client.callTool({
        name: "video_get_job_status",
        arguments: { jobId: "not-a-uuid" },
      });
      assert.equal(badJobId.isError, true);

      const emptyGuid = await h.client.callTool({
        name: "video_cancel_job",
        arguments: { jobId: "00000000-0000-0000-0000-000000000000" },
      });
      assert.equal(emptyGuid.isError, true);

      // Unsupported platform in captions map
      const badCaptionPlatform = await h.client.callTool({
        name: "video_create_short_drafts",
        arguments: {
          projectId: PROJECT_ID,
          shortId: SHORT_ID,
          captions: { tiktok: "Not supported" },
        },
      });
      assert.equal(badCaptionPlatform.isError, true);

      // Non-http(s) sourceUrl rejected
      const badSourceUrl = await h.client.callTool({
        name: "video_create_project",
        arguments: {
          sourceType: "site_page",
          sourceTitle: "Bad URL Test",
          sourceUrl: "javascript:alert(1)",
        },
      });
      assert.equal(badSourceUrl.isError, true);

      // Unknown extra key rejected by strict schema
      const extraField = await h.client.callTool({
        name: "video_get_job_status",
        arguments: { jobId: JOB_ID, unexpectedFlag: true },
      });
      assert.equal(extraField.isError, true);

      assert.equal(h.captured.length, 0);
    } finally {
      await h.close();
    }
  });

  it("translates upstream 403 demo_preview_only, 409 conflict/awaiting_youtube_url, 404 not_found, 400 blockers, 401 unauthorized, and 502 invalid_upstream_response cleanly without leaking JWTs", async () => {
    let scenario = "demo";
    const h = await createConnectedHarness(() => {
      switch (scenario) {
        case "demo":
          return jsonResponse(
            {
              error: `Demo workspaces are preview-only (token ${SAMPLE_JWT}).`,
              code: "demo_preview_only",
            },
            403,
          );
        case "conflict":
          return jsonResponse(
            {
              error: "Storyboard version mismatch; expected 2 but current is 3.",
              code: "conflict",
            },
            409,
          );
        case "awaiting_youtube_url":
          return jsonResponse(
            {
              error: "Publish the YouTube video first before scheduling dependent Short drafts.",
              code: "awaiting_youtube_url",
            },
            409,
          );
        case "not_found":
          return jsonResponse({ error: "Video project not found.", code: "not_found" }, 404);
        case "guardrail":
          return jsonResponse(
            {
              error: "Storyboard has blocking Brand Policy violations and cannot be rendered.",
              code: "invalid_request",
            },
            400,
          );
        case "unauthorized":
          return jsonResponse(
            {
              error: `Rejected Bearer ${SAMPLE_JWT}`,
              code: "unauthorized",
            },
            401,
          );
        case "malformed":
          return jsonResponse({ id: "not-a-uuid", status: "unknown_status" }, 200);
        default:
          return jsonResponse({}, 500);
      }
    });

    try {
      // 403 demo_preview_only + zero JWT leak
      scenario = "demo";
      const demoRes = await h.client.callTool({
        name: "video_render_long_form",
        arguments: { projectId: PROJECT_ID },
      });
      assert.equal(demoRes.isError, true);
      const demoBody = parseFirstTextContent(demoRes);
      assert.equal(demoBody["status"], 403);
      assert.equal(demoBody["code"], "demo_preview_only");
      assert.doesNotMatch(JSON.stringify(demoBody), /eyJhbGci/);
      assert.ok(String(demoBody["error"]).includes(REDACTED_TOKEN));

      // 409 conflict on stale expectedVersion
      scenario = "conflict";
      const conflictRes = await h.client.callTool({
        name: "video_update_storyboard",
        arguments: {
          projectId: PROJECT_ID,
          expectedVersion: 2,
          title: "Stale Write",
          description: "Attempting stale save.",
        },
      });
      assert.equal(conflictRes.isError, true);
      const conflictBody = parseFirstTextContent(conflictRes);
      assert.equal(conflictBody["status"], 409);
      assert.equal(conflictBody["code"], "conflict");

      // 409 awaiting_youtube_url
      scenario = "awaiting_youtube_url";
      const awaitingRes = await h.client.callTool({
        name: "video_create_short_drafts",
        arguments: { projectId: PROJECT_ID, shortId: SHORT_ID },
      });
      assert.equal(awaitingRes.isError, true);
      const awaitingBody = parseFirstTextContent(awaitingRes);
      assert.equal(awaitingBody["status"], 409);
      assert.equal(awaitingBody["code"], "awaiting_youtube_url");

      // 404 not_found on cross-tenant project/job ID
      scenario = "not_found";
      const notFoundRes = await h.client.callTool({
        name: "video_get_job_status",
        arguments: { jobId: OTHER_PROJECT_ID },
      });
      assert.equal(notFoundRes.isError, true);
      const notFoundBody = parseFirstTextContent(notFoundRes);
      assert.equal(notFoundBody["status"], 404);
      assert.equal(notFoundBody["code"], "not_found");

      // 400 guardrail blocker on video_render_long_form
      scenario = "guardrail";
      const guardrailRes = await h.client.callTool({
        name: "video_render_long_form",
        arguments: { projectId: PROJECT_ID },
      });
      assert.equal(guardrailRes.isError, true);
      const guardrailBody = parseFirstTextContent(guardrailRes);
      assert.equal(guardrailBody["status"], 400);
      assert.equal(guardrailBody["code"], "invalid_request");

      // 401 unauthorized + zero JWT leak
      scenario = "unauthorized";
      const unauthRes = await h.client.callTool({
        name: "video_get_brand_kit",
        arguments: {},
      });
      assert.equal(unauthRes.isError, true);
      const unauthBody = parseFirstTextContent(unauthRes);
      assert.equal(unauthBody["status"], 401);
      assert.equal(unauthBody["code"], "unauthorized");
      assert.doesNotMatch(JSON.stringify(unauthBody), /eyJhbGci/);

      // 502 invalid_upstream_response when GeekAPI returns malformed DTO
      scenario = "malformed";
      const malformedRes = await h.client.callTool({
        name: "video_get_job_status",
        arguments: { jobId: JOB_ID },
      });
      assert.equal(malformedRes.isError, true);
      const malformedBody = parseFirstTextContent(malformedRes);
      assert.equal(malformedBody["status"], 502);
      assert.equal(malformedBody["code"], "invalid_upstream_response");
    } finally {
      await h.close();
    }
  });
});

describe("white-label seam and parameter helpers", () => {
  it("parseUuidParam throws GeekVideoMcpError(400, invalid_request) for malformed, array, or empty GUIDs", () => {
    assert.equal(parseUuidParam(PROJECT_ID, "id"), PROJECT_ID);

    for (const bad of ["", "not-a-uuid", "00000000-0000-0000-0000-000000000000", [PROJECT_ID], undefined]) {
      assert.throws(
        () => parseUuidParam(bad, "id"),
        (err: unknown) =>
          err instanceof GeekVideoMcpError && err.status === 400 && err.code === "invalid_request",
      );
    }
  });

  it("exposes zero hardcoded tenant brand names or tenant hex colors in resource and tool metadata", async () => {
    const h = await createConnectedHarness(() => jsonResponse({}));
    try {
      const [resources, templates, tools] = await Promise.all([
        h.client.listResources(),
        h.client.listResourceTemplates(),
        h.client.listTools(),
      ]);
      const serialized = JSON.stringify({ resources, templates, tools });
      assert.doesNotMatch(serialized, /geek @ your spot/i);
      assert.doesNotMatch(serialized, /geekatyourspot/i);
      assert.doesNotMatch(serialized, /#0b162a/i);
      assert.doesNotMatch(serialized, /#c83803/i);
    } finally {
      await h.close();
    }
  });

  it("video_create_short_drafts with omitted optional fields sends Content-Type: application/json and '{}'", async () => {
    const shortDrafts = [
      makeDraftFixture({
        id: SHORT_DRAFT_LI_ID,
        platform: "linkedin",
        postType: "short_video",
        awaitingYouTubeUrl: true,
      }),
    ];
    const h = await createConnectedHarness((req) => {
      if (req.method === "POST" && req.pathname === `/api/geek-video/projects/${PROJECT_ID}/shorts/${SHORT_ID}/drafts`) {
        return jsonResponse(shortDrafts);
      }
      return jsonResponse({ error: "not found", code: "not_found" }, 404);
    });

    try {
      const res = await h.client.callTool({
        name: "video_create_short_drafts",
        arguments: { projectId: PROJECT_ID, shortId: SHORT_ID },
      });
      assert.notEqual(res.isError, true);
      assert.equal(h.captured.length, 1);
      assert.equal(h.captured[0]!.method, "POST");
      assert.equal(h.captured[0]!.headers.get("content-type"), "application/json");
      assert.deepEqual(h.captured[0]!.body, {});
    } finally {
      await h.close();
    }
  });

  it("advertises UUID JSON Schema pattern in tools/list that accepts uppercase UUIDs", async () => {
    const h = await createConnectedHarness(() => jsonResponse({}));
    try {
      const toolsList = await h.client.listTools();
      const jobStatusTool = toolsList.tools.find((t) => t.name === "video_get_job_status");
      assert.ok(jobStatusTool, "Expected video_get_job_status tool");
      const props = jobStatusTool.inputSchema.properties as Record<string, { pattern?: string }> | undefined;
      const pattern = props?.["jobId"]?.pattern;
      assert.ok(typeof pattern === "string" && pattern.length > 0, "Expected JSON Schema pattern on jobId");

      // JSON Schema regexes do not support JS /i flags, so the advertised pattern must match uppercase hex directly.
      const schemaRegex = new RegExp(pattern);
      assert.equal(schemaRegex.test("11111111-AAAA-4BBB-8CCC-DDDDDDDDDDDD"), true);
      assert.equal(schemaRegex.test("11111111-aaaa-4bbb-8ccc-dddddddddddd"), true);
      assert.equal(schemaRegex.test("11111111-aAbB-4CcD-8eEf-0123456789Ab"), true);
      assert.equal(schemaRegex.test("not-a-uuid"), false);
    } finally {
      await h.close();
    }
  });
});
