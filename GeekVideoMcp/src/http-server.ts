import { createServer, type IncomingMessage, type RequestListener, type Server, type ServerResponse } from "node:http";
import type { AddressInfo } from "node:net";

import { StreamableHTTPServerTransport } from "@modelcontextprotocol/sdk/server/streamableHttp.js";

import { DEFAULT_PORT, type GeekVideoMcpConfig } from "./config.ts";
import { GeekVideoMcpError, extractBearerToken, redactSecrets } from "./errors.ts";
import { GeekVideoApiClient } from "./geek-api-client.ts";
import { SERVER_NAME, createGeekVideoMcpServer } from "./mcp-server.ts";

export const MAX_BODY_BYTES = 1024 * 1024; // 1 MiB
export const DEFAULT_BODY_TIMEOUT_MS = 10_000;

export interface HttpLogLine {
  readonly method: string;
  readonly path: string;
  readonly status: number;
  readonly code: string | null;
  readonly ms: number;
  readonly error?: string;
}

export interface GeekVideoHttpHandlerOptions {
  readonly config: Pick<GeekVideoMcpConfig, "geekApiUrl" | "requestTimeoutMs">;
  readonly log?: (line: HttpLogLine) => void;
  readonly bodyTimeoutMs?: number;
  readonly maxBodyBytes?: number;
  readonly fetchImpl?: typeof fetch;
}

export interface GeekVideoHttpServerOptions extends GeekVideoHttpHandlerOptions {
  readonly host?: string;
  readonly port?: number;
}

export interface StartedGeekVideoHttpServer {
  readonly server: Server;
  readonly host: string;
  readonly port: number;
  readonly url: string;
  close(): Promise<void>;
}

function sendJson(
  res: ServerResponse,
  status: number,
  payload: unknown,
  extraHeaders?: Record<string, string>,
): void {
  if (res.headersSent || res.writableEnded) {
    return;
  }
  const text = JSON.stringify(payload);
  res.writeHead(status, {
    "content-type": "application/json",
    "content-length": String(Buffer.byteLength(text)),
    "cache-control": "no-store",
    ...extraHeaders,
  });
  res.end(text);
}

function ignoreRequestError(): void {
  // Intentionally swallow late IncomingMessage socket errors (e.g. ECONNRESET)
  // after the server has already rejected an incomplete request body with 408/413.
}

async function readJsonBody(
  req: IncomingMessage,
  maxBodyBytes: number,
  timeoutMs: number,
): Promise<unknown> {
  const rawContentLength = req.headers["content-length"];
  if (typeof rawContentLength === "string" && /^\d+$/.test(rawContentLength.trim())) {
    const declared = Number(rawContentLength.trim());
    if (!Number.isSafeInteger(declared) || declared > maxBodyBytes) {
      req.on("error", ignoreRequestError);
      req.resume();
      throw new GeekVideoMcpError(
        413,
        "body_too_large",
        `Request body may not exceed ${maxBodyBytes} bytes.`,
      );
    }
  }

  const rawBuffer = await new Promise<Buffer>((resolveBody, rejectBody) => {
    const chunks: Buffer[] = [];
    let totalBytes = 0;
    let settled = false;

    const cleanup = (): void => {
      clearTimeout(deadline);
      req.off("data", onData);
      req.off("end", onEnd);
      req.off("error", onError);
      req.off("aborted", onAborted);
    };

    const fail = (err: GeekVideoMcpError): void => {
      if (settled) {
        return;
      }
      settled = true;
      cleanup();
      req.on("error", ignoreRequestError);
      req.pause();
      rejectBody(err);
    };

    const onData = (chunk: Buffer | string): void => {
      const buf = Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk);
      totalBytes += buf.length;
      if (totalBytes > maxBodyBytes) {
        fail(
          new GeekVideoMcpError(
            413,
            "body_too_large",
            `Request body may not exceed ${maxBodyBytes} bytes.`,
          ),
        );
        return;
      }
      chunks.push(buf);
    };

    const onEnd = (): void => {
      if (settled) {
        return;
      }
      settled = true;
      cleanup();
      resolveBody(Buffer.concat(chunks));
    };

    const onError = (): void => {
      fail(new GeekVideoMcpError(400, "invalid_request", "Failed to read request body."));
    };

    const onAborted = (): void => {
      fail(new GeekVideoMcpError(408, "body_timeout", "Request body stream was aborted before completion."));
    };

    const deadline = setTimeout(() => {
      fail(
        new GeekVideoMcpError(
          408,
          "body_timeout",
          `Request body was not received within ${timeoutMs}ms.`,
        ),
      );
    }, timeoutMs);

    req.on("data", onData);
    req.on("end", onEnd);
    req.on("error", onError);
    req.on("aborted", onAborted);
  });

  const rawText = rawBuffer.toString("utf8").trim();
  if (!rawText) {
    throw new GeekVideoMcpError(400, "invalid_request", "Request body must be non-empty JSON.");
  }

  try {
    return JSON.parse(rawText) as unknown;
  } catch {
    throw new GeekVideoMcpError(400, "invalid_request", "Request body is not valid JSON.");
  }
}

/**
 * Creates a stateless Node HTTP request listener exposing:
 * - GET /health (unauthenticated Railway healthcheck)
 * - POST /mcp (strict Bearer JWT authenticated Streamable HTTP JSON-RPC endpoint)
 *
 * Each POST /mcp request builds a fresh GeekVideoApiClient, McpServer, and
 * StreamableHTTPServerTransport and closes them in finally so no token or tenant state
 * can ever leak across requests.
 */
export function createGeekVideoHttpHandler(options: GeekVideoHttpHandlerOptions): RequestListener {
  const maxBodyBytes = options.maxBodyBytes ?? MAX_BODY_BYTES;
  const bodyTimeoutMs = options.bodyTimeoutMs ?? DEFAULT_BODY_TIMEOUT_MS;
  const log = options.log ?? (() => {});

  return async (req: IncomingMessage, res: ServerResponse): Promise<void> => {
    const started = performance.now();
    const method = (req.method ?? "").toUpperCase();
    const path = (req.url ?? "").split("?")[0] ?? "";
    let status = 200;
    let code: string | null = null;
    let unexpectedError: string | undefined;
    let bearerToken: string | undefined;

    try {
      if (method === "GET" && path === "/health") {
        sendJson(res, 200, { status: "ok", service: SERVER_NAME });
        return;
      }

      if (path !== "/mcp") {
        throw new GeekVideoMcpError(404, "not_found", "No such route.");
      }

      // Enforce strict Bearer JWT authentication BEFORE method checks or MCP transport setup.
      bearerToken = extractBearerToken(req.headers.authorization);

      if (method !== "POST") {
        status = 405;
        code = "method_not_allowed";
        sendJson(
          res,
          405,
          {
            error: "Method not allowed. Use POST /mcp for stateless Streamable HTTP JSON-RPC requests.",
            code: "method_not_allowed",
          },
          { allow: "POST" },
        );
        return;
      }

      const parsedBody = await readJsonBody(req, maxBodyBytes, bodyTimeoutMs);

      const apiClient = new GeekVideoApiClient({
        baseUrl: options.config.geekApiUrl,
        bearerToken,
        requestTimeoutMs: options.config.requestTimeoutMs,
        ...(options.fetchImpl ? { fetchImpl: options.fetchImpl } : {}),
      });
      const mcpServer = createGeekVideoMcpServer(apiClient);
      const transport = new StreamableHTTPServerTransport({
        sessionIdGenerator: undefined,
        enableJsonResponse: true,
      });

      try {
        await mcpServer.connect(transport);
        await transport.handleRequest(req, res, parsedBody);
        status = res.statusCode;
      } finally {
        await Promise.allSettled([transport.close(), mcpServer.close()]);
      }
    } catch (err) {
      if (err instanceof GeekVideoMcpError) {
        status = err.status;
        code = err.code;
        const extraHeaders: Record<string, string> = {};
        if (err.status === 401) {
          extraHeaders["www-authenticate"] = `Bearer realm="${SERVER_NAME}"`;
        }
        if (err.status === 408 || err.status === 413) {
          extraHeaders["connection"] = "close";
        }
        sendJson(
          res,
          err.status,
          {
            error: redactSecrets(err.message, [bearerToken]),
            code: err.code,
          },
          extraHeaders,
        );
      } else {
        status = 500;
        code = "internal_error";
        const rawErr = err instanceof Error ? `${err.name}: ${err.message}` : String(err);
        unexpectedError = redactSecrets(rawErr, [bearerToken]);
        sendJson(res, 500, {
          error: "Internal MCP server error.",
          code: "internal_error",
        });
      }
    } finally {
      log({
        method,
        path: redactSecrets(path, [bearerToken]),
        status,
        code,
        ms: Math.round(performance.now() - started),
        ...(unexpectedError !== undefined ? { error: unexpectedError } : {}),
      });
    }
  };
}

export async function startGeekVideoHttpServer(
  options: GeekVideoHttpServerOptions,
): Promise<StartedGeekVideoHttpServer> {
  const host = options.host ?? "0.0.0.0";
  const requestedPort = options.port ?? DEFAULT_PORT;
  const server = createServer(createGeekVideoHttpHandler(options));

  await new Promise<void>((resolve, reject) => {
    const onError = (err: Error): void => {
      server.off("listening", onListening);
      reject(err);
    };
    const onListening = (): void => {
      server.off("error", onError);
      resolve();
    };
    server.once("error", onError);
    server.once("listening", onListening);
    server.listen(requestedPort, host);
  });

  const address = server.address() as AddressInfo;
  const displayHost = host === "0.0.0.0" ? "127.0.0.1" : host;

  return {
    server,
    host,
    port: address.port,
    url: `http://${displayHost}:${address.port}`,
    close(): Promise<void> {
      return new Promise<void>((resolve, reject) => {
        server.closeIdleConnections?.();
        server.close((err) => {
          if (err) {
            reject(err);
            return;
          }
          resolve();
        });
      });
    },
  };
}
