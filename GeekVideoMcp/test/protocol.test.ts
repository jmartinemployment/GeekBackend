import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { createServer, type IncomingMessage, type Server, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";
import { fileURLToPath } from "node:url";
import { after, before, describe, it } from "node:test";

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StdioClientTransport } from "@modelcontextprotocol/sdk/client/stdio.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";

import { REDACTED_TOKEN } from "../src/errors.ts";
import {
  MAX_BODY_BYTES,
  createGeekVideoHttpHandler,
  startGeekVideoHttpServer,
  type HttpLogLine,
  type StartedGeekVideoHttpServer,
} from "../src/http-server.ts";

const TENANT_A_JWT =
  "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJhYWFhYWFhYS0wMDAwLTQwMDAtODAwMC0wMDAwMDAwMDAwMDEiLCJ0ZW5hbnQiOiJ0ZW5hbnQtYSJ9.c2lnX3RlbmFudF9hX3NlY3JldF90b2tlbl8xMjM0NQ";
const TENANT_B_JWT =
  "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJiYmJiYmJiYi0wMDAwLTQwMDAtODAwMC0wMDAwMDAwMDAwMDIiLCJ0ZW5hbnQiOiJ0ZW5hbnQtYiJ9.c2lnX3RlbmFudF9iX3NlY3JldF90b2tlbl82Nzg5MA";
const DEMO_JWT =
  "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJkZGRkZGRkZC0wMDAwLTQwMDAtODAwMC0wMDAwMDAwMDAwMDMiLCJ0ZW5hbnQiOiJkZW1vIn0.c2lnX2RlbW9fd29ya3NwYWNlX3NlY3JldF90b2tlbg";

const WORKSPACE_A_ID = "11111111-1111-4111-8111-111111111111";
const WORKSPACE_B_ID = "22222222-2222-4222-8222-222222222222";
const WORKSPACE_DEMO_ID = "33333333-3333-4333-8333-333333333333";

const RAG_PROJECT_A_ID = "44444444-4444-4444-8444-444444444444";
const RUN_A_ID = "55555555-5555-4555-8555-555555555555";
const SITE_PAGE_A_ID = "66666666-6666-4666-8666-666666666666";
const PROJECT_A_ID = "77777777-7777-4777-8777-777777777777";
const PROJECT_DEMO_ID = "77777777-7777-4777-8777-777777777778";
const STORYBOARD_A_ID = "88888888-8888-4888-8888-888888888888";
const SHORT_A_ID = "99999999-9999-4999-8999-999999999999";
const LONG_JOB_A_ID = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
const SHORT_JOB_A_ID = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";
const LOGO_MEDIA_ID = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
const SCENE_VISUAL_MEDIA_ID = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
const THUMBNAIL_MEDIA_ID = "ffffffff-ffff-4fff-8fff-ffffffffffff";
const USER_A_ID = "dddddddd-dddd-4ddd-8ddd-dddddddddddd";
const NOW = "2026-04-20T18:00:00Z";

const EXPECTED_TOOLS = [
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
];

const EXPECTED_STATIC_RESOURCES = [
  "geek-video://brand",
  "geek-video://news-articles",
  "geek-video://projects",
  "geek-video://tools-pages",
];

const EXPECTED_TEMPLATE_RESOURCES = [
  "geek-video://jobs/{jobId}",
  "geek-video://projects/{id}",
  "geek-video://projects/{id}/shorts",
  "geek-video://projects/{id}/storyboard",
];

interface TenantIdentity {
  workspaceId: string;
  slug: string;
  appName: string;
  isDemo: boolean;
}

const TOKENS = new Map<string, TenantIdentity>([
  [
    TENANT_A_JWT,
    { workspaceId: WORKSPACE_A_ID, slug: "acme-studio", appName: "Acme Studio", isDemo: false },
  ],
  [
    TENANT_B_JWT,
    { workspaceId: WORKSPACE_B_ID, slug: "beta-studio", appName: "Beta Studio", isDemo: false },
  ],
  [
    DEMO_JWT,
    { workspaceId: WORKSPACE_DEMO_ID, slug: "demo-studio", appName: "Demo Studio", isDemo: true },
  ],
]);

interface MockGeekApiState {
  server: Server;
  url: string;
  sawApiKeyHeader: boolean;
  close(): Promise<void>;
}

async function readRequestJson(req: IncomingMessage): Promise<Record<string, unknown>> {
  const chunks: Buffer[] = [];
  for await (const chunk of req) {
    chunks.push(Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk));
  }
  const text = Buffer.concat(chunks).toString("utf8").trim();
  if (!text) {
    return {};
  }
  return JSON.parse(text) as Record<string, unknown>;
}

function sendJson(res: ServerResponse, status: number, payload: unknown): void {
  const text = JSON.stringify(payload);
  res.writeHead(status, {
    "content-type": "application/json",
    "content-length": Buffer.byteLength(text),
  });
  res.end(text);
}

async function startMockGeekApi(): Promise<MockGeekApiState> {
  const projects = new Map<string, Record<string, unknown>>();
  const storyboards = new Map<string, Record<string, unknown>>();
  const shortsByProject = new Map<string, Record<string, unknown>[]>();
  const jobs = new Map<string, Record<string, unknown>>();
  let sawApiKeyHeader = false;

  // Seed a demo project so demo render guard can be tested directly.
  projects.set(PROJECT_DEMO_ID, {
    id: PROJECT_DEMO_ID,
    workspaceId: WORKSPACE_DEMO_ID,
    sourceType: "site_page",
    ragProjectId: null,
    sourcePageId: null,
    sourceUrl: "https://demo.example.com/tools/marketing/zapier",
    sourceTitle: "Demo Zapier Walkthrough",
    contentAngle: "tool_overview",
    status: "demo_preview_only",
    version: 1,
    longFormMediaId: null,
    thumbnailMediaId: null,
    durationMs: null,
    localProjectPath: null,
    youTubeDraftId: null,
    youTubePostId: null,
    youTubeUrl: null,
    createdByUserId: USER_A_ID,
    createdAt: NOW,
    updatedAt: NOW,
  });

  const server = createServer(async (req, res) => {
    if (req.headers["x-api-key"] !== undefined) {
      sawApiKeyHeader = true;
    }

    const authHeader = req.headers.authorization;
    const match = typeof authHeader === "string" ? /^Bearer\s+([^\s]+)$/i.exec(authHeader.trim()) : null;
    const token = match?.[1];
    const tenant = token ? TOKENS.get(token) : undefined;
    if (!tenant || !token) {
      sendJson(res, 401, { error: "Unauthorized token.", code: "unauthorized" });
      return;
    }

    const parsedUrl = new URL(req.url ?? "/", "http://127.0.0.1");
    const pathname = parsedUrl.pathname;
    const method = (req.method ?? "GET").toUpperCase();

    if (method === "GET" && pathname === "/api/geek-video/brand") {
      sendJson(res, 200, {
        workspaceId: tenant.workspaceId,
        slug: tenant.slug,
        customDomain: `${tenant.slug}.example.com`,
        appName: tenant.appName,
        logoMediaId: LOGO_MEDIA_ID,
        faviconMediaId: null,
        watermarkMediaId: null,
        themeTokens: {
          canvasColor: "#101820",
          accentColor: "#f2aa4c",
          accentHoverColor: "#d99235",
          headingFont: "Inter",
          bodyFont: "Inter",
          footerText: tenant.appName,
        },
        defaultVoiceId: "am_mark",
        defaultFps: 24,
        defaultResolution: "1920x1080",
        brandAssets: { logo_light: "logos/light.png" },
        updatedAt: NOW,
      });
      return;
    }

    if (method === "GET" && pathname === "/api/geek-video/tools-pages") {
      const pathPrefix = parsedUrl.searchParams.get("pathPrefix") ?? "/tools/";
      const pages =
        tenant.workspaceId === WORKSPACE_A_ID
          ? [
              {
                ragProjectId: RAG_PROJECT_A_ID,
                runId: RUN_A_ID,
                sitePageId: SITE_PAGE_A_ID,
                url: "https://acme.example.com/tools/marketing/zapier",
                title: "Zapier Automation Guide",
                section: "tools",
                crawledAt: NOW,
              },
            ]
          : [];
      sendJson(res, 200, {
        pathPrefix,
        totalCount: pages.length,
        pages,
      });
      return;
    }

    if (method === "GET" && pathname === "/api/geek-video/news-articles") {
      const topic = parsedUrl.searchParams.get("topic") ?? "ai-news";
      const daysParam = Number(parsedUrl.searchParams.get("days") ?? "7");
      const days = Number.isFinite(daysParam) ? Math.min(30, Math.max(1, Math.trunc(daysParam))) : 7;
      const articles =
        tenant.workspaceId === WORKSPACE_A_ID
          ? [
              {
                resolvedUrl: "https://news.example.com/ai-scheduling-assistant",
                headline: "AI scheduling tools cut weekly admin hours for small businesses",
                publisherName: "Tech Daily",
                datePublished: NOW,
              },
            ]
          : [];
      sendJson(res, 200, {
        topic,
        days,
        articles,
      });
      return;
    }

    if (method === "GET" && pathname === "/api/geek-video/projects") {
      const list = [...projects.values()].filter((p) => p["workspaceId"] === tenant.workspaceId);
      sendJson(res, 200, list);
      return;
    }

    if (method === "POST" && pathname === "/api/geek-video/projects") {
      const body = await readRequestJson(req);
      const project = {
        id: PROJECT_A_ID,
        workspaceId: tenant.workspaceId,
        sourceType: body["sourceType"] ?? "site_page",
        ragProjectId: body["ragProjectId"] ?? null,
        sourcePageId: body["sourcePageId"] ?? null,
        sourceUrl: body["sourceUrl"] ?? null,
        sourceTitle: body["sourceTitle"] ?? "Untitled",
        contentAngle: body["contentAngle"] ?? "tool_overview",
        status: "draft",
        version: 1,
        longFormMediaId: null,
        thumbnailMediaId: null,
        durationMs: null,
        localProjectPath: null,
        youTubeDraftId: null,
        youTubePostId: null,
        youTubeUrl: null,
        createdByUserId: USER_A_ID,
        createdAt: NOW,
        updatedAt: NOW,
      };
      projects.set(PROJECT_A_ID, project);
      sendJson(res, 201, project);
      return;
    }

    const projectMatch = /^\/api\/geek-video\/projects\/([^/]+)$/.exec(pathname);
    if (projectMatch && method === "GET") {
      const project = projects.get(projectMatch[1]!);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      sendJson(res, 200, project);
      return;
    }

    const genStoryboardMatch = /^\/api\/geek-video\/projects\/([^/]+)\/storyboard\/generate$/.exec(pathname);
    if (genStoryboardMatch && method === "POST") {
      const projectId = genStoryboardMatch[1]!;
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      const body = await readRequestJson(req);
      const customHeadline = typeof body["newsHeadline"] === "string" ? body["newsHeadline"] : null;
      const customScript = typeof body["scriptText"] === "string" ? body["scriptText"] : null;
      const storyboard = {
        id: STORYBOARD_A_ID,
        workspaceId: tenant.workspaceId,
        videoProjectId: projectId,
        title: customHeadline ?? (customScript ? "Script Video Walkthrough" : "Zapier Automation for Small Businesses"),
        description: customScript
          ? customScript.slice(0, 140)
          : "How small businesses connect leads and invoices with Zapier.",
        tags: ["zapier", "automation"],
        voiceId: "am_mark",
        canvasColor: "#101820",
        aspectRatio: "16:9",
        fps: 24,
        scenes: [
          {
            sceneId: "scene-1",
            chapterTitle: "Why Automate Workflows",
            narrationText: "Manual handoffs cost small businesses hours each week.",
            visualPreset: "logo_intro",
            shortCandidate: true,
            shortHookHint: "Stop copying leads by hand.",
            estimatedDurationMs: 12_000,
          },
          {
            sceneId: "scene-2",
            chapterTitle: "Connect Zapier Triggers",
            narrationText: "Connect your intake form directly to your CRM in minutes.",
            visualPreset: "feature_callout",
            shortCandidate: true,
            shortHookHint: "Connect your CRM in 60 seconds.",
            estimatedDurationMs: 18_000,
          },
        ],
        guardrailReport: {
          passed: true,
          errorCount: 0,
          warningCount: 0,
          issues: [],
        },
        version: 1,
        updatedAt: NOW,
      };
      storyboards.set(projectId, storyboard);
      project["status"] = "storyboard_ready";
      sendJson(res, 200, storyboard);
      return;
    }

    const storyboardMatch = /^\/api\/geek-video\/projects\/([^/]+)\/storyboard$/.exec(pathname);
    if (storyboardMatch) {
      const projectId = storyboardMatch[1]!;
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      const current = storyboards.get(projectId);
      if (method === "GET") {
        if (!current) {
          sendJson(res, 404, { error: "Storyboard not found.", code: "not_found" });
          return;
        }
        sendJson(res, 200, current);
        return;
      }
      if (method === "PATCH") {
        const body = await readRequestJson(req);
        if (!current) {
          sendJson(res, 404, { error: "Storyboard not found.", code: "not_found" });
          return;
        }
        if (body["expectedVersion"] !== current["version"]) {
          sendJson(res, 409, { error: "Storyboard version mismatch.", code: "conflict" });
          return;
        }
        const title = typeof body["title"] === "string" ? body["title"] : String(current["title"]);
        const description = typeof body["description"] === "string" ? body["description"] : String(current["description"]);
        const mentionsBannedAbbrev = /\bSMBs?\b/i.test(`${title} ${description}`);
        const guardrailReport = mentionsBannedAbbrev
          ? {
              passed: false,
              errorCount: 1,
              warningCount: 0,
              issues: [
                {
                  field: "title",
                  severity: "error",
                  code: "brand_vocabulary",
                  message: "Use 'small businesses' instead of 'SMBs'.",
                  ruleId: null,
                  suggestion: "small businesses",
                },
              ],
            }
          : {
              passed: true,
              errorCount: 0,
              warningCount: 0,
              issues: [],
            };

        const updated = {
          ...current,
          title,
          description,
          ...(Array.isArray(body["tags"]) ? { tags: body["tags"] } : {}),
          ...(Array.isArray(body["scenes"]) ? { scenes: body["scenes"] } : {}),
          guardrailReport,
          version: Number(current["version"]) + 1,
          updatedAt: NOW,
        };
        storyboards.set(projectId, updated);
        sendJson(res, 200, updated);
        return;
      }
    }

    const genVisualMatch = /^\/api\/geek-video\/projects\/([^/]+)\/scenes\/([^/]+)\/generate-visual$/.exec(pathname);
    if (genVisualMatch && method === "POST") {
      const projectId = genVisualMatch[1]!;
      const sceneId = decodeURIComponent(genVisualMatch[2]!);
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      if (tenant.isDemo) {
        sendJson(res, 403, {
          error: `Demo workspaces are preview-only and cannot generate scene visuals (caller Bearer ${token}).`,
          code: "demo_preview_only",
        });
        return;
      }
      const body = await readRequestJson(req);
      if (body["provider"] === "ideogram") {
        sendJson(res, 503, {
          error: "Image generator provider is not configured.",
          code: "not_configured",
        });
        return;
      }
      const current = storyboards.get(projectId);
      if (!current) {
        sendJson(res, 404, { error: "Storyboard not found.", code: "not_found" });
        return;
      }
      const nextVersion = Number(current["version"]) + 1;
      const scenes = (current["scenes"] as Array<Record<string, unknown>>).map((scene) =>
        scene["sceneId"] === sceneId
          ? { ...scene, generatedVisualMediaId: SCENE_VISUAL_MEDIA_ID }
          : scene,
      );
      storyboards.set(projectId, { ...current, scenes, version: nextVersion, updatedAt: NOW });
      sendJson(res, 200, {
        projectId,
        sceneId,
        mediaId: SCENE_VISUAL_MEDIA_ID,
        contentType: "image/png",
        provider: typeof body["provider"] === "string" ? body["provider"] : "openai",
        storyboardVersion: nextVersion,
        updatedAt: NOW,
      });
      return;
    }

    const genThumbMatch = /^\/api\/geek-video\/projects\/([^/]+)\/thumbnail\/generate$/.exec(pathname);
    if (genThumbMatch && method === "POST") {
      const projectId = genThumbMatch[1]!;
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      if (tenant.isDemo) {
        sendJson(res, 403, {
          error: `Demo workspaces are preview-only and cannot generate thumbnails (caller Bearer ${token}).`,
          code: "demo_preview_only",
        });
        return;
      }
      const body = await readRequestJson(req);
      if (body["provider"] === "ideogram") {
        sendJson(res, 503, {
          error: "Thumbnail image provider is not configured.",
          code: "not_configured",
        });
        return;
      }
      const nextProjectVersion = Number(project["version"]) + 1;
      project["version"] = nextProjectVersion;
      project["thumbnailMediaId"] = THUMBNAIL_MEDIA_ID;
      sendJson(res, 200, {
        projectId,
        thumbnailMediaId: THUMBNAIL_MEDIA_ID,
        contentType: "image/png",
        provider: typeof body["provider"] === "string" ? body["provider"] : "openai",
        projectVersion: nextProjectVersion,
        updatedAt: NOW,
      });
      return;
    }

    const renderLongMatch = /^\/api\/geek-video\/projects\/([^/]+)\/render$/.exec(pathname);
    if (renderLongMatch && method === "POST") {
      const projectId = renderLongMatch[1]!;
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      if (tenant.isDemo) {
        // Deliberately echo token in upstream error to prove MCP redacts it from responses and logs!
        sendJson(res, 403, {
          error: `Demo workspaces are preview-only and cannot render videos (caller Bearer ${token}).`,
          code: "demo_preview_only",
        });
        return;
      }
      const body = await readRequestJson(req);
      const scenePadMs = typeof body["scenePadMs"] === "number" ? body["scenePadMs"] : 400;
      const job = {
        id: LONG_JOB_A_ID,
        workspaceId: tenant.workspaceId,
        videoProjectId: projectId,
        videoShortId: null,
        jobType: "long_form",
        renderSpec: {
          jobId: LONG_JOB_A_ID,
          workspaceId: tenant.workspaceId,
          videoProjectId: projectId,
          videoShortId: null,
          jobType: "long_form",
          voiceId: "am_mark",
          canvasColor: "#101820",
          aspectRatio: "16:9",
          fps: 24,
          resolution: "1920x1080",
          scenePadMs,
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
      };
      jobs.set(LONG_JOB_A_ID, job);
      sendJson(res, 202, job);
      return;
    }

    const planShortsMatch = /^\/api\/geek-video\/projects\/([^/]+)\/shorts\/plan$/.exec(pathname);
    if (planShortsMatch && method === "POST") {
      const projectId = planShortsMatch[1]!;
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      const shortItem = {
        id: SHORT_A_ID,
        workspaceId: tenant.workspaceId,
        videoProjectId: projectId,
        title: "Automate Leads with Zapier",
        hookText: "Stop copying leads by hand.",
        sourceMode: "native_scenes",
        sceneIds: ["scene-1", "scene-2"],
        startMs: null,
        endMs: null,
        cropMode: "native_vertical",
        captionStyle: "bold_word_highlight",
        ctaText: "Watch the full walkthrough.",
        localProjectPath: null,
        outputMediaId: null,
        thumbnailMediaId: null,
        status: "planned",
        createdAt: NOW,
        updatedAt: NOW,
      };
      shortsByProject.set(projectId, [shortItem]);
      sendJson(res, 200, {
        projectId,
        aspectRatio: "9:16",
        scenePadMs: 250,
        shorts: [shortItem],
      });
      return;
    }

    const listShortsMatch = /^\/api\/geek-video\/projects\/([^/]+)\/shorts$/.exec(pathname);
    if (listShortsMatch && method === "GET") {
      const projectId = listShortsMatch[1]!;
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      sendJson(res, 200, shortsByProject.get(projectId) ?? []);
      return;
    }

    const renderShortMatch = /^\/api\/geek-video\/projects\/([^/]+)\/shorts\/([^/]+)\/render$/.exec(pathname);
    if (renderShortMatch && method === "POST") {
      const projectId = renderShortMatch[1]!;
      const shortId = renderShortMatch[2]!;
      const project = projects.get(projectId);
      if (!project || project["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Video project not found.", code: "not_found" });
        return;
      }
      const body = await readRequestJson(req);
      const scenePadMs = typeof body["scenePadMs"] === "number" ? body["scenePadMs"] : 250;
      const job = {
        id: SHORT_JOB_A_ID,
        workspaceId: tenant.workspaceId,
        videoProjectId: projectId,
        videoShortId: shortId,
        jobType: "short_repurpose",
        renderSpec: {
          jobId: SHORT_JOB_A_ID,
          workspaceId: tenant.workspaceId,
          videoProjectId: projectId,
          videoShortId: shortId,
          jobType: "short_repurpose",
          voiceId: "am_mark",
          canvasColor: "#101820",
          aspectRatio: "9:16",
          fps: 24,
          resolution: "1080x1920",
          scenePadMs,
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
      };
      jobs.set(SHORT_JOB_A_ID, job);
      sendJson(res, 202, job);
      return;
    }

    const getJobMatch = /^\/api\/geek-video\/jobs\/([^/]+)$/.exec(pathname);
    if (getJobMatch && method === "GET") {
      const job = jobs.get(getJobMatch[1]!);
      if (!job || job["workspaceId"] !== tenant.workspaceId) {
        sendJson(res, 404, { error: "Render job not found.", code: "not_found" });
        return;
      }
      sendJson(res, 200, job);
      return;
    }

    sendJson(res, 404, { error: `Unhandled mock route: ${method} ${pathname}`, code: "not_found" });
  });

  await new Promise<void>((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => resolve());
  });

  const address = server.address() as AddressInfo;
  return {
    server,
    url: `http://127.0.0.1:${address.port}`,
    get sawApiKeyHeader() {
      return sawApiKeyHeader;
    },
    close() {
      return new Promise<void>((resolve, reject) => {
        server.closeIdleConnections?.();
        server.close((err) => (err ? reject(err) : resolve()));
      });
    },
  };
}

function parseFirstTextJson(result: unknown): Record<string, unknown> {
  assert.ok(typeof result === "object" && result !== null && "content" in result, "Expected tool result with content");
  const content = (result as { content?: unknown }).content as Array<{ type: string; text?: string }>;
  assert.ok(Array.isArray(content) && content.length > 0, "Expected non-empty content array");
  const first = content[0];
  assert.equal(first?.type, "text");
  assert.ok(typeof first?.text === "string", "Expected text content string");
  return JSON.parse(first.text) as Record<string, unknown>;
}

async function createConnectedHttpClient(mcpUrl: string, bearerToken: string): Promise<{
  client: Client;
  transport: StreamableHTTPClientTransport;
}> {
  const client = new Client({ name: "protocol-e2e-client", version: "1.0.0" });
  const transport = new StreamableHTTPClientTransport(new URL(mcpUrl), {
    requestInit: {
      headers: {
        Authorization: `Bearer ${bearerToken}`,
      },
    },
  });
  await client.connect(transport);
  return { client, transport };
}

describe("GeekVideoMcp Protocol E2E (Streamable HTTP + Stdio)", () => {
  let mockApi: MockGeekApiState;
  let mcpServer: StartedGeekVideoHttpServer;
  const serverLogs: HttpLogLine[] = [];

  before(async () => {
    mockApi = await startMockGeekApi();
    mcpServer = await startGeekVideoHttpServer({
      config: {
        geekApiUrl: mockApi.url,
        requestTimeoutMs: 10_000,
      },
      host: "127.0.0.1",
      port: 0,
      log: (line) => serverLogs.push(line),
    });
  });

  after(async () => {
    await mcpServer.close();
    await mockApi.close();
  });

  it("serves GET /health without auth and returns 404 for unknown routes", async () => {
    const healthRes = await fetch(`${mcpServer.url}/health`);
    assert.equal(healthRes.status, 200);
    const healthBody = (await healthRes.json()) as Record<string, unknown>;
    assert.deepEqual(healthBody, { status: "ok", service: "geek-video-mcp" });

    const missingRes = await fetch(`${mcpServer.url}/unknown`);
    assert.equal(missingRes.status, 404);
    const missingBody = (await missingRes.json()) as Record<string, unknown>;
    assert.equal(missingBody["code"], "not_found");
  });

  it("enforces strict Bearer JWT auth before transport and answers 405 for authenticated GET/DELETE /mcp", async () => {
    const noAuthPost = await fetch(`${mcpServer.url}/mcp`, {
      method: "POST",
      headers: { "content-type": "application/json", accept: "application/json, text/event-stream" },
      body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/list" }),
    });
    assert.equal(noAuthPost.status, 401);
    assert.match(noAuthPost.headers.get("www-authenticate") ?? "", /^Bearer\s+realm="geek-video-mcp"/);
    assert.equal(((await noAuthPost.json()) as Record<string, unknown>)["code"], "unauthorized");

    const malformedAuth = await fetch(`${mcpServer.url}/mcp`, {
      method: "POST",
      headers: {
        authorization: "Basic dXNlcjpwYXNz",
        "content-type": "application/json",
        accept: "application/json, text/event-stream",
      },
      body: JSON.stringify({ jsonrpc: "2.0", id: 1, method: "tools/list" }),
    });
    assert.equal(malformedAuth.status, 401);

    const noAuthGet = await fetch(`${mcpServer.url}/mcp`, { method: "GET" });
    assert.equal(noAuthGet.status, 401);

    const authedGet = await fetch(`${mcpServer.url}/mcp`, {
      method: "GET",
      headers: { authorization: `Bearer ${TENANT_A_JWT}` },
    });
    assert.equal(authedGet.status, 405);
    assert.equal(authedGet.headers.get("allow"), "POST");
    assert.equal(((await authedGet.json()) as Record<string, unknown>)["code"], "method_not_allowed");

    const authedDelete = await fetch(`${mcpServer.url}/mcp`, {
      method: "DELETE",
      headers: { authorization: `Bearer ${TENANT_A_JWT}` },
    });
    assert.equal(authedDelete.status, 405);
    assert.equal(authedDelete.headers.get("allow"), "POST");
  });

  it("rejects oversized POST /mcp bodies with 413 and malformed JSON with 400", async () => {
    const oversizedPayload = "x".repeat(MAX_BODY_BYTES + 128);
    const oversizedRes = await fetch(`${mcpServer.url}/mcp`, {
      method: "POST",
      headers: {
        authorization: `Bearer ${TENANT_A_JWT}`,
        "content-type": "application/json",
        accept: "application/json, text/event-stream",
      },
      body: oversizedPayload,
    });
    assert.equal(oversizedRes.status, 413);
    assert.equal(((await oversizedRes.json()) as Record<string, unknown>)["code"], "body_too_large");

    const invalidJsonRes = await fetch(`${mcpServer.url}/mcp`, {
      method: "POST",
      headers: {
        authorization: `Bearer ${TENANT_A_JWT}`,
        "content-type": "application/json",
        accept: "application/json, text/event-stream",
      },
      body: "{not valid json",
    });
    assert.equal(invalidJsonRes.status, 400);
    assert.equal(((await invalidJsonRes.json()) as Record<string, unknown>)["code"], "invalid_request");
  });

  it("exposes all 18 tools and all 8 resources over real Streamable HTTP and runs the full /tools/marketing/zapier workflow", async () => {
    const { client, transport } = await createConnectedHttpClient(`${mcpServer.url}/mcp`, TENANT_A_JWT);
    try {
      const toolsList = await client.listTools();
      assert.deepEqual(
        toolsList.tools.map((t) => t.name).sort(),
        EXPECTED_TOOLS,
      );

      const staticResources = await client.listResources();
      assert.deepEqual(
        staticResources.resources.map((r) => r.uri).sort(),
        EXPECTED_STATIC_RESOURCES,
      );

      const templateResources = await client.listResourceTemplates();
      assert.deepEqual(
        templateResources.resourceTemplates.map((r) => r.uriTemplate).sort(),
        EXPECTED_TEMPLATE_RESOURCES,
      );

      // Resource reads: tools-pages & brand
      const brandRes = await client.readResource({ uri: "geek-video://brand" });
      const brandPayload = JSON.parse((brandRes.contents[0] as { text: string }).text) as Record<string, unknown>;
      assert.equal(brandPayload["workspaceId"], WORKSPACE_A_ID);

      const toolsPagesRes = await client.readResource({ uri: "geek-video://tools-pages" });
      const toolsPagesResourcePayload = JSON.parse(
        (toolsPagesRes.contents[0] as { text: string }).text,
      ) as Record<string, unknown>;
      assert.equal(toolsPagesResourcePayload["totalCount"], 1);

      // 1. video_list_tools_pages
      const listed = await client.callTool({
        name: "video_list_tools_pages",
        arguments: { pathPrefix: "/tools/", search: "zapier" },
      });
      assert.notEqual(listed.isError, true);
      const listedJson = parseFirstTextJson(listed);
      const pages = listedJson["pages"] as Array<Record<string, unknown>>;
      assert.equal(pages.length, 1);
      assert.equal(pages[0]?.["url"], "https://acme.example.com/tools/marketing/zapier");

      // 2. video_create_project
      const created = await client.callTool({
        name: "video_create_project",
        arguments: {
          sourceType: "site_page",
          sourceTitle: "Zapier Automation Guide",
          ragProjectId: RAG_PROJECT_A_ID,
          sourcePageId: SITE_PAGE_A_ID,
          sourceUrl: "https://acme.example.com/tools/marketing/zapier",
          contentAngle: "tool_overview",
        },
      });
      assert.notEqual(created.isError, true);
      const createdJson = parseFirstTextJson(created);
      assert.equal(createdJson["id"], PROJECT_A_ID);

      // 3. video_generate_storyboard
      const generated = await client.callTool({
        name: "video_generate_storyboard",
        arguments: { projectId: PROJECT_A_ID },
      });
      assert.notEqual(generated.isError, true);
      const generatedJson = parseFirstTextJson(generated);
      assert.equal(generatedJson["version"], 1);

      // 4. video_update_storyboard with immediate guardrailReport feedback
      const updatedWithViolation = await client.callTool({
        name: "video_update_storyboard",
        arguments: {
          projectId: PROJECT_A_ID,
          expectedVersion: 1,
          title: "Zapier for SMBs",
          description: "Helping SMBs automate workflows.",
        },
      });
      assert.notEqual(updatedWithViolation.isError, true);
      const updatedViolationJson = parseFirstTextJson(updatedWithViolation);
      const report1 = updatedViolationJson["guardrailReport"] as Record<string, unknown>;
      assert.equal(report1["passed"], false);
      assert.equal(report1["errorCount"], 1);

      const updatedClean = await client.callTool({
        name: "video_update_storyboard",
        arguments: {
          projectId: PROJECT_A_ID,
          expectedVersion: 2,
          title: "Zapier Automation for Small Businesses",
          description: "Helping small businesses automate repetitive handoffs.",
        },
      });
      assert.notEqual(updatedClean.isError, true);
      const updatedCleanJson = parseFirstTextJson(updatedClean);
      const report2 = updatedCleanJson["guardrailReport"] as Record<string, unknown>;
      assert.equal(report2["passed"], true);
      assert.equal(updatedCleanJson["version"], 3);

      // Resource read: storyboard
      const storyboardRes = await client.readResource({
        uri: `geek-video://projects/${PROJECT_A_ID}/storyboard`,
      });
      const storyboardPayload = JSON.parse(
        (storyboardRes.contents[0] as { text: string }).text,
      ) as Record<string, unknown>;
      assert.equal(storyboardPayload["version"], 3);

      // 4b. video_generate_scene_visual (happy path + not_configured error)
      const genVisual = await client.callTool({
        name: "video_generate_scene_visual",
        arguments: {
          projectId: PROJECT_A_ID,
          sceneId: "scene-1",
          prompt: "Bright studio desk showing mascot automating intake forms.",
          overlayTitle: "Automate Workflows",
          overlaySubtitle: "For small businesses",
          provider: "openai",
          useMascotReference: true,
        },
      });
      assert.notEqual(genVisual.isError, true);
      const genVisualJson = parseFirstTextJson(genVisual);
      assert.equal(genVisualJson["projectId"], PROJECT_A_ID);
      assert.equal(genVisualJson["sceneId"], "scene-1");
      assert.equal(genVisualJson["mediaId"], SCENE_VISUAL_MEDIA_ID);
      assert.equal(genVisualJson["provider"], "openai");
      assert.equal(genVisualJson["storyboardVersion"], 4);

      const genVisualNotConfigured = await client.callTool({
        name: "video_generate_scene_visual",
        arguments: {
          projectId: PROJECT_A_ID,
          sceneId: "scene-1",
          provider: "ideogram",
        },
      });
      assert.equal(genVisualNotConfigured.isError, true);
      const genVisualNotConfiguredJson = parseFirstTextJson(genVisualNotConfigured);
      assert.equal(genVisualNotConfiguredJson["code"], "not_configured");
      assert.equal(genVisualNotConfiguredJson["status"], 503);

      // 4c. video_generate_thumbnail (happy path + not_configured error)
      const genThumb = await client.callTool({
        name: "video_generate_thumbnail",
        arguments: {
          projectId: PROJECT_A_ID,
          overlayTitle: "Zapier Automation Guide",
          overlaySubtitle: "Save hours each week",
          provider: "google-imagen",
          useMascotReference: true,
        },
      });
      assert.notEqual(genThumb.isError, true);
      const genThumbJson = parseFirstTextJson(genThumb);
      assert.equal(genThumbJson["projectId"], PROJECT_A_ID);
      assert.equal(genThumbJson["thumbnailMediaId"], THUMBNAIL_MEDIA_ID);
      assert.equal(genThumbJson["provider"], "google-imagen");
      assert.equal(genThumbJson["projectVersion"], 2);

      const genThumbNotConfigured = await client.callTool({
        name: "video_generate_thumbnail",
        arguments: {
          projectId: PROJECT_A_ID,
          provider: "ideogram",
        },
      });
      assert.equal(genThumbNotConfigured.isError, true);
      const genThumbNotConfiguredJson = parseFirstTextJson(genThumbNotConfigured);
      assert.equal(genThumbNotConfiguredJson["code"], "not_configured");
      assert.equal(genThumbNotConfiguredJson["status"], 503);

      // 5. video_render_long_form
      const longRender = await client.callTool({
        name: "video_render_long_form",
        arguments: { projectId: PROJECT_A_ID, scenePadMs: 450 },
      });
      assert.notEqual(longRender.isError, true);
      const longRenderJson = parseFirstTextJson(longRender);
      assert.equal(longRenderJson["id"], LONG_JOB_A_ID);
      assert.equal(longRenderJson["status"], "queued");

      // 6. video_plan_shorts
      const plannedShorts = await client.callTool({
        name: "video_plan_shorts",
        arguments: { projectId: PROJECT_A_ID, captionStyle: "bold_word_highlight" },
      });
      assert.notEqual(plannedShorts.isError, true);
      const plannedShortsJson = parseFirstTextJson(plannedShorts);
      assert.equal(plannedShortsJson["aspectRatio"], "9:16");

      // 7. video_render_short
      const shortRender = await client.callTool({
        name: "video_render_short",
        arguments: { projectId: PROJECT_A_ID, shortId: SHORT_A_ID, scenePadMs: 250 },
      });
      assert.notEqual(shortRender.isError, true);
      const shortRenderJson = parseFirstTextJson(shortRender);
      assert.equal(shortRenderJson["id"], SHORT_JOB_A_ID);

      // 8. video_get_job_status + resource read geek-video://jobs/{jobId}
      const jobStatus = await client.callTool({
        name: "video_get_job_status",
        arguments: { jobId: LONG_JOB_A_ID },
      });
      assert.notEqual(jobStatus.isError, true);
      assert.equal(parseFirstTextJson(jobStatus)["id"], LONG_JOB_A_ID);

      const jobResource = await client.readResource({
        uri: `geek-video://jobs/${SHORT_JOB_A_ID}`,
      });
      const jobResourcePayload = JSON.parse(
        (jobResource.contents[0] as { text: string }).text,
      ) as Record<string, unknown>;
      assert.equal(jobResourcePayload["id"], SHORT_JOB_A_ID);
    } finally {
      await client.close();
      await transport.close();
    }
  });

  it("enforces strict cross-tenant isolation across concurrent HTTP requests without token leakage", async () => {
    const connA = await createConnectedHttpClient(`${mcpServer.url}/mcp`, TENANT_A_JWT);
    const connB = await createConnectedHttpClient(`${mcpServer.url}/mcp`, TENANT_B_JWT);
    try {
      const [brandA, brandB, jobA, jobB] = await Promise.all([
        connA.client.callTool({ name: "video_get_brand_kit", arguments: {} }),
        connB.client.callTool({ name: "video_get_brand_kit", arguments: {} }),
        connA.client.callTool({ name: "video_get_job_status", arguments: { jobId: LONG_JOB_A_ID } }),
        connB.client.callTool({ name: "video_get_job_status", arguments: { jobId: LONG_JOB_A_ID } }),
      ]);

      assert.equal(parseFirstTextJson(brandA)["workspaceId"], WORKSPACE_A_ID);
      assert.equal(parseFirstTextJson(brandB)["workspaceId"], WORKSPACE_B_ID);

      assert.notEqual(jobA.isError, true);
      assert.equal(parseFirstTextJson(jobA)["id"], LONG_JOB_A_ID);

      assert.equal(jobB.isError, true);
      const jobBError = parseFirstTextJson(jobB);
      assert.equal(jobBError["status"], 404);
      assert.equal(jobBError["code"], "not_found");

      await assert.rejects(
        () => connB.client.readResource({ uri: `geek-video://projects/${PROJECT_A_ID}` }),
        /not found/i,
      );
    } finally {
      await Promise.allSettled([
        connA.client.close(),
        connA.transport.close(),
        connB.client.close(),
        connB.transport.close(),
      ]);
    }
  });

  it("blocks workspace.demo rendering with demo_preview_only and never leaks JWTs in responses or server logs", async () => {
    const { client, transport } = await createConnectedHttpClient(`${mcpServer.url}/mcp`, DEMO_JWT);
    try {
      const renderAttempt = await client.callTool({
        name: "video_render_long_form",
        arguments: { projectId: PROJECT_DEMO_ID },
      });
      assert.equal(renderAttempt.isError, true);
      const errJson = parseFirstTextJson(renderAttempt);
      assert.equal(errJson["code"], "demo_preview_only");
      assert.equal(errJson["status"], 403);
      assert.ok(String(errJson["error"]).includes(REDACTED_TOKEN));
      assert.ok(!JSON.stringify(errJson).includes(DEMO_JWT));

      const demoVisualAttempt = await client.callTool({
        name: "video_generate_scene_visual",
        arguments: { projectId: PROJECT_DEMO_ID, sceneId: "scene-1" },
      });
      assert.equal(demoVisualAttempt.isError, true);
      const demoVisualErr = parseFirstTextJson(demoVisualAttempt);
      assert.equal(demoVisualErr["code"], "demo_preview_only");
      assert.equal(demoVisualErr["status"], 403);
      assert.ok(String(demoVisualErr["error"]).includes(REDACTED_TOKEN));
      assert.ok(!JSON.stringify(demoVisualErr).includes(DEMO_JWT));

      const demoThumbAttempt = await client.callTool({
        name: "video_generate_thumbnail",
        arguments: { projectId: PROJECT_DEMO_ID },
      });
      assert.equal(demoThumbAttempt.isError, true);
      const demoThumbErr = parseFirstTextJson(demoThumbAttempt);
      assert.equal(demoThumbErr["code"], "demo_preview_only");
      assert.equal(demoThumbErr["status"], 403);
      assert.ok(String(demoThumbErr["error"]).includes(REDACTED_TOKEN));
      assert.ok(!JSON.stringify(demoThumbErr).includes(DEMO_JWT));
    } finally {
      await client.close();
      await transport.close();
    }

    assert.equal(mockApi.sawApiKeyHeader, false, "GeekVideoMcp must never send X-API-Key");

    const serializedLogs = JSON.stringify(serverLogs);
    assert.ok(!serializedLogs.includes(TENANT_A_JWT), "Server logs must never contain Tenant A JWT");
    assert.ok(!serializedLogs.includes(TENANT_B_JWT), "Server logs must never contain Tenant B JWT");
    assert.ok(!serializedLogs.includes(DEMO_JWT), "Server logs must never contain Demo JWT");
  });

  it("runs the local stdio bridge over StdioClientTransport and fails cleanly when GEEK_VIDEO_JWT is omitted", async () => {
    const bridgePath = fileURLToPath(new URL("../src/stdio-bridge.ts", import.meta.url));

    // 1. Valid stdio bridge session
    const client = new Client({ name: "stdio-e2e-client", version: "1.0.0" });
    const transport = new StdioClientTransport({
      command: process.execPath,
      args: [bridgePath],
      env: {
        PATH: process.env["PATH"] ?? "",
        GEEK_API_URL: mockApi.url,
        GEEK_VIDEO_JWT: TENANT_A_JWT,
      },
      stderr: "pipe",
    });

    await client.connect(transport);
    try {
      const toolsList = await client.listTools();
      assert.deepEqual(
        toolsList.tools.map((t) => t.name).sort(),
        EXPECTED_TOOLS,
      );

      const toolsPages = await client.readResource({ uri: "geek-video://tools-pages" });
      const parsedPages = JSON.parse((toolsPages.contents[0] as { text: string }).text) as Record<string, unknown>;
      assert.equal(parsedPages["totalCount"], 1);

      const brandCall = await client.callTool({ name: "video_get_brand_kit", arguments: {} });
      assert.notEqual(brandCall.isError, true);
      assert.equal(parseFirstTextJson(brandCall)["workspaceId"], WORKSPACE_A_ID);
    } finally {
      await client.close();
      await transport.close();
    }

    // 2. Missing GEEK_VIDEO_JWT fails cleanly to stderr with exit code 1 and empty stdout
    const missingJwtOutcome = await new Promise<{ code: number | null; stdout: string; stderr: string }>(
      (resolve, reject) => {
        const child = spawn(process.execPath, [bridgePath], {
          env: {
            PATH: process.env["PATH"] ?? "",
            GEEK_API_URL: mockApi.url,
          },
          stdio: ["pipe", "pipe", "pipe"],
        });
        let stdout = "";
        let stderr = "";
        child.stdout.on("data", (chunk: Buffer) => {
          stdout += chunk.toString("utf8");
        });
        child.stderr.on("data", (chunk: Buffer) => {
          stderr += chunk.toString("utf8");
        });
        child.once("error", reject);
        child.once("close", (code) => resolve({ code, stdout, stderr }));
      },
    );

    assert.equal(missingJwtOutcome.code, 1);
    assert.equal(missingJwtOutcome.stdout, "");
    assert.match(missingJwtOutcome.stderr, /GEEK_VIDEO_JWT/);
  });

  it("returns 408 body_timeout when a client stalls mid-body", async () => {
    const slowServer = await startGeekVideoHttpServer({
      config: { geekApiUrl: mockApi.url, requestTimeoutMs: 5_000 },
      host: "127.0.0.1",
      port: 0,
      bodyTimeoutMs: 60,
    });
    try {
      const { request } = await import("node:http");
      const result = await new Promise<{ status: number | undefined; body: string }>((resolve, reject) => {
        const req = request(
          `${slowServer.url}/mcp`,
          {
            method: "POST",
            headers: {
              authorization: `Bearer ${TENANT_A_JWT}`,
              "content-type": "application/json",
              "content-length": "50",
            },
          },
          (res) => {
            let body = "";
            res.setEncoding("utf8");
            res.on("data", (chunk: string) => {
              body += chunk;
            });
            res.on("end", () => resolve({ status: res.statusCode, body }));
          },
        );
        req.on("error", reject);
        // Send partial payload and stall until server body timeout fires.
        req.write('{"jsonrpc":"2.0"');
      });

      assert.equal(result.status, 408);
      const parsed = JSON.parse(result.body) as Record<string, unknown>;
      assert.equal(parsed["code"], "body_timeout");
    } finally {
      await slowServer.close();
    }
  });

  it("starts src/main.ts cleanly and shuts down gracefully on SIGTERM without leaking secrets", async () => {
    const mainPath = fileURLToPath(new URL("../src/main.ts", import.meta.url));
    // Grab an ephemeral free port, then release it so main.ts can bind it.
    const probe = createServer();
    await new Promise<void>((resolve) => probe.listen(0, "127.0.0.1", () => resolve()));
    const freePort = (probe.address() as AddressInfo).port;
    await new Promise<void>((resolve) => probe.close(() => resolve()));

    const child = spawn(process.execPath, [mainPath], {
      env: {
        PATH: process.env["PATH"] ?? "",
        GEEK_API_URL: mockApi.url,
        PORT: String(freePort),
        GEEK_VIDEO_JWT: TENANT_A_JWT,
      },
      stdio: ["ignore", "pipe", "pipe"],
    });

    let stdout = "";
    let stderr = "";
    child.stdout.on("data", (chunk: Buffer) => {
      stdout += chunk.toString("utf8");
    });
    child.stderr.on("data", (chunk: Buffer) => {
      stderr += chunk.toString("utf8");
    });

    // Wait for listening event on stdout
    await new Promise<void>((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`main.ts did not emit listening event. stdout=${stdout} stderr=${stderr}`)), 5_000);
      const check = (): void => {
        if (stdout.includes('"event":"listening"')) {
          clearTimeout(timer);
          resolve();
        }
      };
      child.stdout.on("data", check);
      child.once("exit", (code) => {
        clearTimeout(timer);
        reject(new Error(`main.ts exited early with code ${code}. stderr=${stderr}`));
      });
      check();
    });

    const healthRes = await fetch(`http://127.0.0.1:${freePort}/health`);
    assert.equal(healthRes.status, 200);

    const exitCode = await new Promise<number | null>((resolve, reject) => {
      child.once("error", reject);
      child.once("close", (code) => resolve(code));
      child.kill("SIGTERM");
    });

    assert.equal(exitCode, 0);
    assert.equal(stderr, "");
    assert.ok(stdout.includes('"event":"shutdown"'));
    assert.ok(!stdout.includes(TENANT_A_JWT), "main.ts logs must never contain GEEK_VIDEO_JWT");
  });

  it("retains an IncomingMessage error listener after fast-path 413, streaming 413, and 408 rejections", async () => {
    const { PassThrough } = await import("node:stream");

    const invokeMockRequest = async (
      headers: Record<string, string>,
      maxBodyBytes: number,
      bodyTimeoutMs: number,
      feed?: (reqStream: InstanceType<typeof PassThrough>) => void,
    ): Promise<{
      reqStream: InstanceType<typeof PassThrough>;
      status: number;
      body: Record<string, unknown>;
    }> => {
      const handler = createGeekVideoHttpHandler({
        config: { geekApiUrl: mockApi.url, requestTimeoutMs: 5_000 },
        maxBodyBytes,
        bodyTimeoutMs,
      });

      const reqStream = new PassThrough();
      const mockReq = Object.assign(reqStream, {
        method: "POST",
        url: "/mcp",
        headers: {
          authorization: `Bearer ${TENANT_A_JWT}`,
          "content-type": "application/json",
          ...headers,
        },
        complete: false,
      }) as unknown as IncomingMessage;

      let status = 0;
      let rawBody = "";
      let resolveDone!: () => void;
      const done = new Promise<void>((resolve) => {
        resolveDone = resolve;
      });

      const resState = {
        headersSent: false,
        writableEnded: false,
        statusCode: 200,
        writeHead(code: number) {
          status = code;
          resState.statusCode = code;
          resState.headersSent = true;
          return resState;
        },
        end(chunk?: string | Buffer) {
          if (chunk !== undefined) {
            rawBody += typeof chunk === "string" ? chunk : chunk.toString("utf8");
          }
          resState.writableEnded = true;
          resolveDone();
          return resState;
        },
      };
      const mockRes = resState as unknown as ServerResponse;

      void handler(mockReq, mockRes);
      feed?.(reqStream);
      await done;

      return {
        reqStream,
        status,
        body: JSON.parse(rawBody) as Record<string, unknown>,
      };
    };

    // 1. Fast-path 413 via Content-Length > maxBodyBytes
    const fast413 = await invokeMockRequest({ "content-length": "2048" }, 64, 5_000);
    assert.equal(fast413.status, 413);
    assert.equal(fast413.body["code"], "body_too_large");
    assert.doesNotThrow(() => {
      fast413.reqStream.emit("error", new Error("ECONNRESET"));
    });

    // 2. Streaming 413 without Content-Length
    const stream413 = await invokeMockRequest({}, 64, 5_000, (stream) => {
      stream.write("a".repeat(128));
    });
    assert.equal(stream413.status, 413);
    assert.equal(stream413.body["code"], "body_too_large");
    assert.doesNotThrow(() => {
      stream413.reqStream.emit("error", new Error("ECONNRESET"));
    });

    // 3. 408 body_timeout after partial write
    const timeout408 = await invokeMockRequest({}, 1024, 30, (stream) => {
      stream.write('{"jsonrpc":"2.0"');
    });
    assert.equal(timeout408.status, 408);
    assert.equal(timeout408.body["code"], "body_timeout");
    assert.doesNotThrow(() => {
      timeout408.reqStream.emit("error", new Error("ECONNRESET"));
    });

    // 4. Non-safe-integer digit-only Content-Length is rejected fast-path with 413
    const huge413 = await invokeMockRequest(
      { "content-length": "99999999999999999999999999" },
      64,
      5_000,
    );
    assert.equal(huge413.status, 413);
    assert.equal(huge413.body["code"], "body_too_large");
    assert.doesNotThrow(() => {
      huge413.reqStream.emit("error", new Error("ECONNRESET"));
    });
  });

  it("redacts JWTs embedded in HTTP request URL paths before writing server logs", async () => {
    const startIndex = serverLogs.length;
    const res = await fetch(`${mcpServer.url}/mcp/${TENANT_A_JWT}`);
    assert.equal(res.status, 404);

    const recentLogs = serverLogs.slice(startIndex);
    assert.ok(recentLogs.length >= 1, "Expected at least one HTTP log line");
    const serialized = JSON.stringify(recentLogs);
    assert.ok(!serialized.includes(TENANT_A_JWT), "HTTP log path must redact embedded JWTs");
    assert.ok(!serialized.includes("eyJhbGci"), "HTTP log path must not contain raw JWT header");
    assert.equal(recentLogs[recentLogs.length - 1]!.path, `/mcp/${REDACTED_TOKEN}`);
  });

  it("reads geek-video://news-articles, invokes video_list_news_articles, and forwards optional script/news/chapter inputs to video_generate_storyboard", async () => {
    const { client, transport } = await createConnectedHttpClient(`${mcpServer.url}/mcp`, TENANT_A_JWT);
    try {
      const newsResource = await client.readResource({ uri: "geek-video://news-articles" });
      assert.equal(newsResource.contents.length, 1);
      const resourceBody = JSON.parse((newsResource.contents[0] as { text: string }).text) as Record<string, unknown>;
      assert.equal(resourceBody["topic"], "ai-news");
      assert.equal(resourceBody["days"], 7);
      assert.equal((resourceBody["articles"] as unknown[]).length, 1);

      const newsToolRes = await client.callTool({
        name: "video_list_news_articles",
        arguments: { topic: "ai-news", days: 14 },
      });
      assert.notEqual(newsToolRes.isError, true);
      const newsToolBody = parseFirstTextJson(newsToolRes);
      assert.equal(newsToolBody["topic"], "ai-news");
      assert.equal(newsToolBody["days"], 14);
      assert.equal((newsToolBody["articles"] as unknown[]).length, 1);

      const genScriptRes = await client.callTool({
        name: "video_generate_storyboard",
        arguments: {
          projectId: PROJECT_A_ID,
          scriptText: "Hook: Automate weekly invoice reminders for small businesses.",
          newsHeadline: "AI scheduling tools cut weekly admin hours for small businesses",
          newsPublisher: "Tech Daily",
          newsUrl: "https://news.example.com/ai-scheduling-assistant",
          newsPublishedAt: NOW,
          chapters: [{ startMs: 0, endMs: 12_000, title: "Intro", text: "Welcome." }],
        },
      });
      assert.notEqual(genScriptRes.isError, true);
      const genScriptBody = parseFirstTextJson(genScriptRes);
      assert.equal(
        genScriptBody["title"],
        "AI scheduling tools cut weekly admin hours for small businesses",
      );

      const badChapterRes = await client.callTool({
        name: "video_generate_storyboard",
        arguments: {
          projectId: PROJECT_A_ID,
          chapters: [{ startMs: 10_000, endMs: 5_000, title: "Invalid" }],
        },
      });
      assert.equal(badChapterRes.isError, true);
    } finally {
      await transport.close();
      await client.close();
    }
  });
});
