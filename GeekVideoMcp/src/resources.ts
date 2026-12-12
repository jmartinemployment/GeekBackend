import { ResourceTemplate } from "@modelcontextprotocol/sdk/server/mcp.js";
import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import type { ReadResourceResult } from "@modelcontextprotocol/sdk/types.js";

import {
  RenderJobSchema,
  TenantBrandSchema,
  ToolsPagesResponseSchema,
  VerifiedNewsArticlesResponseSchema,
  VideoProjectListSchema,
  VideoProjectSchema,
  VideoShortListSchema,
  VideoStoryboardSchema,
  parseUpstreamResponse,
  parseUuidParam,
} from "./contracts.ts";
import type { GeekVideoApiClient } from "./geek-api-client.ts";

const JSON_MIME_TYPE = "application/json";

function jsonResourceResult(uri: URL, payload: unknown): ReadResourceResult {
  return {
    contents: [
      {
        uri: uri.toString(),
        mimeType: JSON_MIME_TYPE,
        text: JSON.stringify(payload, null, 2),
      },
    ],
  };
}

/**
 * Registers all 8 Geek-Video MCP resources (4 static + 4 URI templates) on the given McpServer.
 */
export function registerGeekVideoResources(server: McpServer, apiClient: GeekVideoApiClient): void {
  // 1. geek-video://brand
  server.registerResource(
    "brand",
    "geek-video://brand",
    {
      title: "Tenant Brand Kit",
      description: "Active workspace white-label brand kit, voice defaults, theme tokens, and named asset slots.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, extra) => {
      const raw = await apiClient.getBrand(extra.signal);
      const validated = parseUpstreamResponse(TenantBrandSchema, raw, "tenant brand");
      return jsonResourceResult(uri, validated);
    },
  );

  // 2. geek-video://tools-pages
  server.registerResource(
    "tools-pages",
    "geek-video://tools-pages",
    {
      title: "Crawled Site Tools Pages",
      description: "Crawled workspace site pages under the default /tools/ path prefix available for grounded video storyboards.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, extra) => {
      const raw = await apiClient.listToolsPages(undefined, extra.signal);
      const validated = parseUpstreamResponse(ToolsPagesResponseSchema, raw, "tools pages");
      return jsonResourceResult(uri, validated);
    },
  );

  // 3. geek-video://news-articles
  server.registerResource(
    "news-articles",
    "geek-video://news-articles",
    {
      title: "Verified News Articles",
      description: "Recent verified news articles from GeekRepository available for grounded news_article video storyboards.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, extra) => {
      const raw = await apiClient.listNewsArticles(undefined, extra.signal);
      const validated = parseUpstreamResponse(
        VerifiedNewsArticlesResponseSchema,
        raw,
        "verified news articles",
      );
      return jsonResourceResult(uri, validated);
    },
  );

  // 4. geek-video://projects
  server.registerResource(
    "projects",
    "geek-video://projects",
    {
      title: "Video Projects",
      description: "All video projects belonging to the caller's workspace.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, extra) => {
      const raw = await apiClient.listProjects(undefined, extra.signal);
      const validated = parseUpstreamResponse(VideoProjectListSchema, raw, "video project list");
      return jsonResourceResult(uri, validated);
    },
  );

  // 4. geek-video://projects/{id}/storyboard (registered before projects/{id} for unambiguous matching)
  server.registerResource(
    "project-storyboard",
    new ResourceTemplate("geek-video://projects/{id}/storyboard", { list: undefined }),
    {
      title: "Project Storyboard",
      description: "Current storyboard, scenes, version, and Brand Policy guardrail report for a video project.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, variables, extra) => {
      const projectId = parseUuidParam(variables["id"], "id");
      const raw = await apiClient.getStoryboard(projectId, extra.signal);
      const validated = parseUpstreamResponse(VideoStoryboardSchema, raw, "video storyboard");
      return jsonResourceResult(uri, validated);
    },
  );

  // 5. geek-video://projects/{id}/shorts
  server.registerResource(
    "project-shorts",
    new ResourceTemplate("geek-video://projects/{id}/shorts", { list: undefined }),
    {
      title: "Project Shorts",
      description: "Planned and rendered vertical 9:16 Shorts associated with a video project.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, variables, extra) => {
      const projectId = parseUuidParam(variables["id"], "id");
      const raw = await apiClient.listShorts(projectId, extra.signal);
      const validated = parseUpstreamResponse(VideoShortListSchema, raw, "video shorts list");
      return jsonResourceResult(uri, validated);
    },
  );

  // 6. geek-video://projects/{id}
  server.registerResource(
    "project",
    new ResourceTemplate("geek-video://projects/{id}", { list: undefined }),
    {
      title: "Video Project",
      description: "Metadata, render status, media IDs, and publishing linkage for a single video project.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, variables, extra) => {
      const projectId = parseUuidParam(variables["id"], "id");
      const raw = await apiClient.getProject(projectId, extra.signal);
      const validated = parseUpstreamResponse(VideoProjectSchema, raw, "video project");
      return jsonResourceResult(uri, validated);
    },
  );

  // 7. geek-video://jobs/{jobId}
  server.registerResource(
    "render-job",
    new ResourceTemplate("geek-video://jobs/{jobId}", { list: undefined }),
    {
      title: "Render Job",
      description: "Current status, progress percentage, immutable render spec, and output media IDs for a render job.",
      mimeType: JSON_MIME_TYPE,
    },
    async (uri, variables, extra) => {
      const jobId = parseUuidParam(variables["jobId"], "jobId");
      const raw = await apiClient.getJob(jobId, extra.signal);
      const validated = parseUpstreamResponse(RenderJobSchema, raw, "render job");
      return jsonResourceResult(uri, validated);
    },
  );
}
