import { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";

import type { GeekVideoApiClient } from "./geek-api-client.ts";
import { registerGeekVideoResources } from "./resources.ts";
import { registerGeekVideoTools } from "./tools.ts";

export const SERVER_NAME = "geek-video-mcp";
export const SERVER_VERSION = "1.0.0";

/**
 * Creates a stateless McpServer instance bound to a single caller's GeekVideoApiClient,
 * exposing all 7 geek-video:// resources and all 14 video_* tools.
 */
export function createGeekVideoMcpServer(apiClient: GeekVideoApiClient): McpServer {
  const server = new McpServer({
    name: SERVER_NAME,
    version: SERVER_VERSION,
  });

  registerGeekVideoResources(server, apiClient);
  registerGeekVideoTools(server, apiClient);

  return server;
}
