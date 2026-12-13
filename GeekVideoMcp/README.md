# GeekVideoMcp

Stateless Model Context Protocol (MCP) server for Geek-Video (`GeekBackend/GeekVideoMcp`), built with Node 22, TypeScript, `@modelcontextprotocol/sdk`, and `zod`.

It exposes all 8 `geek-video://` MCP Resources and all 18 `video_*` MCP Tools over:

- **Streamable HTTP (`POST /mcp`)** following the MCP Streamable HTTP (`2025-03-26`) stateless JSON-RPC profile for hosted agents and remote clients.
- **Local stdio bridge (`dist/src/stdio-bridge.js`)** for desktop MCP clients such as Antigravity, Cursor, and Claude Desktop.

## Security Model

- **Zero database credentials and zero API key fallbacks:** `GeekVideoMcp` never connects to Postgres or MongoDB, never reads `REPO_API_KEY`, and never sends `X-API-Key`.
- **Strict caller JWT passthrough:** Every `/mcp` HTTP request must include `Authorization: Bearer <GeekOAuth JWT>`. Requests without a valid Bearer header receive HTTP `401` before reaching MCP transport dispatch.
- **Per-request tenant isolation:** Each `POST /mcp` request constructs a fresh `GeekVideoApiClient`, `McpServer`, and stateless `StreamableHTTPServerTransport`, then tears them down immediately when the request completes.
- **Log and error redaction:** Bearer tokens and JWT payloads are stripped from logs and error outputs.

## Environment Variables

| Variable | Required | Default | Description |
| --- | --- | --- | --- |
| `GEEK_API_URL` | Yes | None | Base URL of `GeekAPI` with no trailing slash (must be `https://...`, or `http://localhost` / `http://127.0.0.1` for local development). |
| `PORT` | No | `3000` | HTTP port for the Streamable HTTP server (`1` to `65535`). |
| `REQUEST_TIMEOUT_MS` | No | `30000` | Upstream `GeekAPI` HTTP request timeout in milliseconds (`1000` to `120000`). |
| `GEEK_VIDEO_JWT` | Stdio bridge only | None | Caller `GeekOAuth` Bearer JWT used only by `dist/src/stdio-bridge.js`. Never required or used by the HTTP server. |

## Local Development

```bash
cd GeekVideoMcp
npm ci
npm run typecheck
npm run build
npm test
```

Run the Streamable HTTP server locally:

```bash
GEEK_API_URL="http://127.0.0.1:5000" PORT=3000 npm start
```

Verify the unauthenticated health endpoint:

```bash
curl -s http://127.0.0.1:3000/health
# {"status":"ok","service":"geek-video-mcp"}
```

## Railway Deployment

`GeekVideoMcp` deploys from the `GeekBackend` repository root using:

- **Config-as-code path:** `railway.geekvideomcp.toml`
- **Dockerfile:** `Dockerfile.videomcp` (multi-stage Node 22 Alpine build, non-root `USER node`, `CMD ["node", "dist/src/main.js"]`)
- **Healthcheck path:** `/health`
- **Custom domain:** `video-mcp.geekatyourspot.com`

Steps in Railway:

1. Create a service pointing at the `GeekBackend` repository (do not change the repo root build context).
2. Set **Config-as-code** to `railway.geekvideomcp.toml`.
3. Configure service variables:
   - `GEEK_API_URL=https://api.geekatyourspot.com` (`config.ts` requires `https://` for all non-loopback hosts)
   - `PORT=3000`
   - `REQUEST_TIMEOUT_MS=30000`
4. Attach custom domain `video-mcp.geekatyourspot.com` and confirm `GET https://video-mcp.geekatyourspot.com/health` returns `200 OK`.

## Antigravity / Cursor `mcp_config.json`

### Option A: Remote Streamable HTTP (Recommended)

```json
{
  "mcpServers": {
    "geek-video": {
      "serverUrl": "https://video-mcp.geekatyourspot.com/mcp",
      "headers": {
        "Authorization": "Bearer <YOUR_GEEK_OAUTH_JWT>"
      }
    }
  }
}
```

### Option B: Local Stdio Bridge

Build first with `npm run build`, then configure your client to spawn `dist/src/stdio-bridge.js` (`GEEK_API_URL` uses `https://api.geekatyourspot.com`; `config.ts` requires `https://` for all non-loopback hosts):

```json
{
  "mcpServers": {
    "geek-video-local": {
      "command": "node",
      "args": [
        "/path/to/GeekBackend/GeekVideoMcp/dist/src/stdio-bridge.js"
      ],
      "env": {
        "GEEK_API_URL": "https://api.geekatyourspot.com",
        "GEEK_VIDEO_JWT": "<YOUR_GEEK_OAUTH_JWT>"
      }
    }
  }
}
```

## Exposed MCP Surface

### 8 Resources (`geek-video://`)

| URI / Template | Kind | Description |
| --- | --- | --- |
| `geek-video://brand` | Static | Active workspace white-label brand kit, voice defaults, theme tokens, and named asset slots. |
| `geek-video://tools-pages` | Static | Crawled workspace site pages under the default `/tools/` prefix for grounded storyboards. |
| `geek-video://news-articles` | Static | Recent verified news articles from GeekRepository available for grounded `news_article` storyboards. |
| `geek-video://projects` | Static | All video projects belonging to the caller's workspace. |
| `geek-video://projects/{id}` | Template | Metadata, render status, media IDs, and publishing linkage for a single video project. |
| `geek-video://projects/{id}/storyboard` | Template | Current storyboard, scenes, version, and Brand Policy `guardrailReport` for a project. |
| `geek-video://projects/{id}/shorts` | Template | Planned and rendered vertical 9:16 Shorts for a project. |
| `geek-video://jobs/{jobId}` | Template | Current status, progress percentage, immutable render spec, and output media IDs for a render job. |

### 18 Tools (`video_*`)

| Tool | Description |
| --- | --- |
| `video_get_brand_kit` | Fetch the active workspace's white-label brand kit and defaults. |
| `video_update_brand_kit` | Create or update the active workspace's white-label brand kit, theme tokens, and asset slots. |
| `video_list_tools_pages` | List crawled site pages (default `/tools/`) with optional `pathPrefix`, `ragProjectId`, and `search` filters. |
| `video_list_news_articles` | List recent verified news articles from GeekRepository with optional `topic` and `days` (1 to 30) filters. |
| `video_create_project` | Create a new workspace-scoped video project for small businesses from a site page, RAG project, script, uploaded video, or news article. |
| `video_generate_storyboard` | Generate a grounded 16:9 storyboard for `site_page`, `rag_project`, `script`, `uploaded_video`, or `news_article` projects, immediately evaluated against workspace Brand Policy guardrails. |
| `video_update_storyboard` | Save storyboard edits with optimistic concurrency (`expectedVersion`) and return the updated `guardrailReport` immediately. |
| `video_render_long_form` | Queue a 16:9 Long-Form render job after guardrail checks (refuses demo workspaces with `demo_preview_only`). |
| `video_reexport_local_project` | Queue a non-destructive `re_export` render job from an existing local editor file. |
| `video_plan_shorts` | Plan vertical 9:16 Shorts: native 9:16 scene Shorts (`native_vertical`) without cropping 16:9 motion graphics, or `center_reframe` / `branded_split` video-crop Shorts for `uploaded_video` projects. |
| `video_render_short` | Queue a 9:16 Short render job (native 9:16 scene Shorts or `center_reframe` / `branded_split` `uploaded_video` Shorts) with captions (refuses demo workspaces with `demo_preview_only`). |
| `video_create_youtube_draft` | Create a YouTube Long-Form publishing draft requiring explicit `privacy`, `madeForKids`, and `alteredContent` values. |
| `video_create_short_drafts` | Create multi-platform Short drafts (`linkedin`, `facebook`, `instagram`, `google_business`) with YouTube URL dependency tracking. |
| `video_get_job_status` | Fetch stage, progress percentage, lease state, and output media IDs for a render job. |
| `video_cancel_job` | Cancel a queued or active render job in the caller's workspace. |
| `video_generate_scene_visual` | Generate a custom mascot scene visual with optional SVG text overlays and attach it to a storyboard scene (refuses demo workspaces with `demo_preview_only`). |
| `video_generate_thumbnail` | Generate a custom 1280x720 YouTube thumbnail with optional mascot reference and SVG headline overlays and attach it to a video project (refuses demo workspaces with `demo_preview_only`). |
| `video_demo_status` | Check whether the active workspace is a preview-only demo workspace, returning daily storyboard quota and configured sample preview media IDs. |
