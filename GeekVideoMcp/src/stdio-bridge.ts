import { realpathSync } from "node:fs";
import { resolve } from "node:path";
import type { Readable, Writable } from "node:stream";
import { fileURLToPath } from "node:url";

import type { McpServer } from "@modelcontextprotocol/sdk/server/mcp.js";
import { StdioServerTransport } from "@modelcontextprotocol/sdk/server/stdio.js";

import { loadConfig } from "./config.ts";
import { GeekVideoMcpError, redactSecrets } from "./errors.ts";
import { GeekVideoApiClient } from "./geek-api-client.ts";
import { createGeekVideoMcpServer } from "./mcp-server.ts";

export interface StdioBridgeOptions {
  readonly env?: NodeJS.ProcessEnv;
  readonly stdin?: Readable;
  readonly stdout?: Writable;
  readonly fetchImpl?: typeof fetch;
}

export interface StartedStdioBridge {
  readonly server: McpServer;
  readonly transport: StdioServerTransport;
  close(): Promise<void>;
}

/**
 * Starts the local stdio MCP bridge bound to GEEK_API_URL and GEEK_VIDEO_JWT.
 * Writes zero non-JSON-RPC output to stdout and never echoes GEEK_VIDEO_JWT.
 */
export async function startStdioBridge(options: StdioBridgeOptions = {}): Promise<StartedStdioBridge> {
  const env = options.env ?? process.env;
  const config = loadConfig(env);

  if (!config.stdioJwt) {
    throw new GeekVideoMcpError(
      401,
      "unauthorized",
      "GEEK_VIDEO_JWT is required to start the GeekVideoMcp stdio bridge.",
    );
  }

  const apiClient = new GeekVideoApiClient({
    baseUrl: config.geekApiUrl,
    bearerToken: config.stdioJwt,
    requestTimeoutMs: config.requestTimeoutMs,
    ...(options.fetchImpl ? { fetchImpl: options.fetchImpl } : {}),
  });

  const server = createGeekVideoMcpServer(apiClient);
  const transport = new StdioServerTransport(options.stdin, options.stdout);
  await server.connect(transport);

  return {
    server,
    transport,
    async close(): Promise<void> {
      await Promise.allSettled([transport.close(), server.close()]);
    },
  };
}

function isExecutedDirectly(): boolean {
  const entry = process.argv[1];
  if (!entry) {
    return false;
  }
  const modulePath = fileURLToPath(import.meta.url);
  try {
    return realpathSync(entry) === realpathSync(modulePath);
  } catch {
    return resolve(entry) === resolve(modulePath);
  }
}

if (isExecutedDirectly()) {
  startStdioBridge()
    .then((bridge) => {
      let closing = false;
      const shutdown = (exitCode: number): void => {
        if (closing) {
          return;
        }
        closing = true;
        bridge
          .close()
          .finally(() => {
            process.exit(exitCode);
          });
      };

      process.once("SIGINT", () => shutdown(0));
      process.once("SIGTERM", () => shutdown(0));
      process.stdin.once("end", () => shutdown(0));
      process.stdin.once("close", () => shutdown(0));
    })
    .catch((err: unknown) => {
      const rawMessage = err instanceof Error ? err.message : String(err);
      const safeMessage = redactSecrets(rawMessage, [process.env["GEEK_VIDEO_JWT"]]);
      process.stderr.write(`${safeMessage}\n`);
      process.exit(1);
    });
}
