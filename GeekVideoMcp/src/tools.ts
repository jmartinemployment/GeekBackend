import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import type { CallToolResult } from "@modelcontextprotocol/sdk/types.js";

import {
  CreateProjectInputSchema,
  CreateShortDraftsInputSchema,
  CreateYouTubeDraftInputSchema,
  DemoStatusSchema,
  EmptyToolInputSchema,
  GenerateSceneVisualInputSchema,
  GenerateStoryboardInputSchema,
  GenerateThumbnailInputSchema,
  GeneratedSceneVisualSchema,
  GeneratedThumbnailSchema,
  JobIdInputSchema,
  ListNewsArticlesInputSchema,
  ListToolsPagesInputSchema,
  PlanShortsInputSchema,
  PlannedShortsResultSchema,
  ProjectIdInputSchema,
  RenderJobSchema,
  RenderLongFormInputSchema,
  RenderShortInputSchema,
  TenantBrandSchema,
  ToolsPagesResponseSchema,
  UpdateBrandKitInputSchema,
  UpdateStoryboardInputSchema,
  VerifiedNewsArticlesResponseSchema,
  VideoDraftListSchema,
  VideoDraftSchema,
  VideoProjectSchema,
  VideoStoryboardSchema,
  parseUpstreamResponse,
} from "./contracts.ts";
import { GeekVideoMcpError, redactSecrets } from "./errors.ts";
import type { GeekVideoApiClient } from "./geek-api-client.ts";

function toolSuccess(payload: Record<string, unknown>): CallToolResult {
  return {
    content: [
      {
        type: "text",
        text: JSON.stringify(payload, null, 2),
      },
    ],
    structuredContent: payload,
  };
}

function toolError(err: unknown): CallToolResult {
  if (err instanceof GeekVideoMcpError) {
    const body: Record<string, unknown> = {
      error: redactSecrets(err.message),
      code: err.code,
      status: err.status,
    };
    if (err.details !== undefined) {
      body["details"] = err.details;
    }
    return {
      isError: true,
      content: [
        {
          type: "text",
          text: JSON.stringify(body, null, 2),
        },
      ],
    };
  }

  const rawMessage = err instanceof Error ? err.message : String(err);
  return {
    isError: true,
    content: [
      {
        type: "text",
        text: JSON.stringify(
          {
            error: redactSecrets(rawMessage),
            code: "internal_error",
            status: 500,
          },
          null,
          2,
        ),
      },
    ],
  };
}

async function runTool(fn: () => Promise<Record<string, unknown>>): Promise<CallToolResult> {
  try {
    const payload = await fn();
    return toolSuccess(payload);
  } catch (err) {
    return toolError(err);
  }
}

/**
 * Registers all 18 Geek-Video MCP tools on the given McpServer with strict Zod validation
 * and structured error translation.
 */
export function registerGeekVideoTools(server: McpServer, apiClient: GeekVideoApiClient): void {
  // 1. video_get_brand_kit
  server.registerTool(
    "video_get_brand_kit",
    {
      title: "Get Tenant Brand Kit",
      description: "Fetch the active workspace's white-label brand kit, default voice, theme tokens, and brand asset slots.",
      inputSchema: EmptyToolInputSchema,
      annotations: { readOnlyHint: true, idempotentHint: true },
    },
    async (_args, extra) =>
      runTool(async () => {
        const raw = await apiClient.getBrand(extra.signal);
        return parseUpstreamResponse(TenantBrandSchema, raw, "tenant brand");
      }),
  );

  // 2. video_update_brand_kit
  server.registerTool(
    "video_update_brand_kit",
    {
      title: "Update Tenant Brand Kit",
      description: "Create or update the active workspace's white-label brand kit, theme tokens, voice defaults, and asset slot mappings.",
      inputSchema: UpdateBrandKitInputSchema,
      annotations: { idempotentHint: true },
    },
    async (args, extra) =>
      runTool(async () => {
        const raw = await apiClient.updateBrand(args, extra.signal);
        return parseUpstreamResponse(TenantBrandSchema, raw, "tenant brand");
      }),
  );

  // 3. video_list_tools_pages
  server.registerTool(
    "video_list_tools_pages",
    {
      title: "List Crawled Tools Pages",
      description: "List crawled site pages (defaulting to /tools/) available for grounded video storyboard generation, with optional pathPrefix, ragProjectId, and search filters.",
      inputSchema: ListToolsPagesInputSchema,
      annotations: { readOnlyHint: true, idempotentHint: true },
    },
    async (args, extra) =>
      runTool(async () => {
        const raw = await apiClient.listToolsPages(args, extra.signal);
        return parseUpstreamResponse(ToolsPagesResponseSchema, raw, "tools pages");
      }),
  );

  // 4. video_create_project
  server.registerTool(
    "video_create_project",
    {
      title: "Create Video Project",
      description: "Create a new workspace-scoped video project from a crawled site page, RAG project, script, uploaded video, or verified news article.",
      inputSchema: CreateProjectInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const raw = await apiClient.createProject(args, extra.signal);
        return parseUpstreamResponse(VideoProjectSchema, raw, "video project");
      }),
  );

  // 5. video_generate_storyboard
  server.registerTool(
    "video_generate_storyboard",
    {
      title: "Generate Grounded Storyboard",
      description: "Generate a grounded 16:9 storyboard for a site_page, rag_project, script, uploaded_video, or news_article video project, immediately evaluated against workspace Brand Policy guardrails.",
      inputSchema: GenerateStoryboardInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const { projectId, ...rest } = args;
        const payload = Object.keys(rest).length > 0 ? rest : undefined;
        const raw = await apiClient.generateStoryboard(projectId, payload, extra.signal);
        return parseUpstreamResponse(VideoStoryboardSchema, raw, "video storyboard");
      }),
  );

  // 6. video_update_storyboard
  server.registerTool(
    "video_update_storyboard",
    {
      title: "Update Storyboard",
      description: "Save edits to a project's storyboard with optimistic concurrency (expectedVersion). Immediately evaluates workspace Brand Policy guardrails and returns the saved storyboard including guardrailReport.",
      inputSchema: UpdateStoryboardInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const { projectId, ...payload } = args;
        const raw = await apiClient.updateStoryboard(projectId, payload, extra.signal);
        return parseUpstreamResponse(VideoStoryboardSchema, raw, "video storyboard");
      }),
  );

  // 7. video_render_long_form
  server.registerTool(
    "video_render_long_form",
    {
      title: "Render Long-Form Video",
      description: "Queue a 16:9 Long-Form render job after verifying Brand Policy guardrails. Optional scenePadMs controls inter-scene narration breathing room. Refuses demo workspaces with demo_preview_only.",
      inputSchema: RenderLongFormInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const payload = args.scenePadMs !== undefined ? { scenePadMs: args.scenePadMs } : undefined;
        const raw = await apiClient.renderLongForm(args.projectId, payload, extra.signal);
        return parseUpstreamResponse(RenderJobSchema, raw, "render job");
      }),
  );

  // 8. video_reexport_local_project
  server.registerTool(
    "video_reexport_local_project",
    {
      title: "Re-export Local Project",
      description: "Queue a non-destructive re_export render job from the project's existing local editor file without overwriting manual timeline edits.",
      inputSchema: ProjectIdInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const raw = await apiClient.reexportLocalProject(args.projectId, extra.signal);
        return parseUpstreamResponse(RenderJobSchema, raw, "render job");
      }),
  );

  // 9. video_plan_shorts
  server.registerTool(
    "video_plan_shorts",
    {
      title: "Plan 9:16 Vertical Shorts",
      description: "Plan vertical 9:16 Shorts: native 9:16 scene Shorts (native_vertical) from storyboard short-candidate scenes or explicit sceneGroups without cropping 16:9 motion graphics, or video-crop Shorts (center_reframe or branded_split) for uploaded_video projects.",
      inputSchema: PlanShortsInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const { projectId, ...rest } = args;
        const payload = Object.keys(rest).length > 0 ? rest : undefined;
        const raw = await apiClient.planShorts(projectId, payload, extra.signal);
        return parseUpstreamResponse(PlannedShortsResultSchema, raw, "planned shorts result");
      }),
  );

  // 10. video_render_short
  server.registerTool(
    "video_render_short",
    {
      title: "Render Vertical Short",
      description: "Queue a 9:16 Short render job (native 9:16 scene assembly with optional scenePadMs, or center_reframe/branded_split video-crop rendering for uploaded_video Shorts) with captions. Refuses demo workspaces with demo_preview_only.",
      inputSchema: RenderShortInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const payload = args.scenePadMs !== undefined ? { scenePadMs: args.scenePadMs } : undefined;
        const raw = await apiClient.renderShort(args.projectId, args.shortId, payload, extra.signal);
        return parseUpstreamResponse(RenderJobSchema, raw, "render job");
      }),
  );

  // 11. video_create_youtube_draft
  server.registerTool(
    "video_create_youtube_draft",
    {
      title: "Create YouTube Long-Form Draft",
      description: "Create a YouTube Long-Form publishing draft for a rendered video project. Requires explicit privacy, madeForKids, and alteredContent disclosures (never defaulted).",
      inputSchema: CreateYouTubeDraftInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const { projectId, ...payload } = args;
        const raw = await apiClient.createYouTubeDraft(projectId, payload, extra.signal);
        return parseUpstreamResponse(VideoDraftSchema, raw, "YouTube draft");
      }),
  );

  // 12. video_create_short_drafts
  server.registerTool(
    "video_create_short_drafts",
    {
      title: "Create Multi-Platform Short Drafts",
      description: "Create platform-tailored social drafts (linkedin, facebook, instagram, google_business) for a rendered Short, with automatic YouTube URL dependency tracking.",
      inputSchema: CreateShortDraftsInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const { projectId, shortId, ...rest } = args;
        const payload = Object.keys(rest).length > 0 ? rest : {};
        const raw = await apiClient.createShortDrafts(projectId, shortId, payload, extra.signal);
        const drafts = parseUpstreamResponse(VideoDraftListSchema, raw, "Short drafts list");
        return { drafts, count: drafts.length };
      }),
  );

  // 13. video_get_job_status
  server.registerTool(
    "video_get_job_status",
    {
      title: "Get Render Job Status",
      description: "Fetch the current stage, progress percentage, lease state, and output media IDs for a workspace render job.",
      inputSchema: JobIdInputSchema,
      annotations: { readOnlyHint: true, idempotentHint: true },
    },
    async (args, extra) =>
      runTool(async () => {
        const raw = await apiClient.getJob(args.jobId, extra.signal);
        return parseUpstreamResponse(RenderJobSchema, raw, "render job");
      }),
  );

  // 14. video_cancel_job
  server.registerTool(
    "video_cancel_job",
    {
      title: "Cancel Render Job",
      description: "Cancel a queued or active render job belonging to the caller's workspace.",
      inputSchema: JobIdInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const raw = await apiClient.cancelJob(args.jobId, extra.signal);
        return parseUpstreamResponse(RenderJobSchema, raw, "render job");
      }),
  );

  // 15. video_generate_scene_visual
  server.registerTool(
    "video_generate_scene_visual",
    {
      title: "Generate Mascot Scene Visual",
      description: "Generate a custom visual for a storyboard scene with optional workspace mascot reference and crisp SVG text overlays, then attach it to the scene. Refuses demo workspaces with demo_preview_only.",
      inputSchema: GenerateSceneVisualInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const { projectId, sceneId, ...rest } = args;
        const payload = Object.keys(rest).length > 0 ? rest : undefined;
        const raw = await apiClient.generateSceneVisual(projectId, sceneId, payload, extra.signal);
        return parseUpstreamResponse(GeneratedSceneVisualSchema, raw, "generated scene visual");
      }),
  );

  // 16. video_generate_thumbnail
  server.registerTool(
    "video_generate_thumbnail",
    {
      title: "Generate YouTube Thumbnail",
      description: "Generate a custom 1280x720 YouTube thumbnail for a video project with optional workspace mascot reference and crisp SVG headline overlays, then attach it to the project. Refuses demo workspaces with demo_preview_only.",
      inputSchema: GenerateThumbnailInputSchema,
    },
    async (args, extra) =>
      runTool(async () => {
        const { projectId, ...rest } = args;
        const payload = Object.keys(rest).length > 0 ? rest : undefined;
        const raw = await apiClient.generateThumbnail(projectId, payload, extra.signal);
        return parseUpstreamResponse(GeneratedThumbnailSchema, raw, "generated thumbnail");
      }),
  );

  // 17. video_list_news_articles
  server.registerTool(
    "video_list_news_articles",
    {
      title: "List Verified News Articles",
      description: "List recent verified news articles from GeekRepository for grounded news_article video projects, with optional topic and days (1 to 30) filters.",
      inputSchema: ListNewsArticlesInputSchema,
      annotations: { readOnlyHint: true, idempotentHint: true },
    },
    async (args, extra) =>
      runTool(async () => {
        const raw = await apiClient.listNewsArticles(args, extra.signal);
        return parseUpstreamResponse(
          VerifiedNewsArticlesResponseSchema,
          raw,
          "verified news articles",
        );
      }),
  );

  // 18. video_demo_status
  server.registerTool(
    "video_demo_status",
    {
      title: "Get Demo Workspace Status",
      description: "Check whether the active workspace is a preview-only demo workspace, including daily storyboard generation quota and pre-rendered sample media IDs.",
      inputSchema: EmptyToolInputSchema,
      annotations: { readOnlyHint: true, idempotentHint: true },
    },
    async (_args, extra) =>
      runTool(async () => {
        const raw = await apiClient.getDemoStatus(extra.signal);
        return parseUpstreamResponse(DemoStatusSchema, raw, "demo status");
      }),
  );
}
