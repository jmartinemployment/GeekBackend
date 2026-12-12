export const DEFAULT_PORT = 3000;
export const DEFAULT_REQUEST_TIMEOUT_MS = 30_000;
export const MIN_REQUEST_TIMEOUT_MS = 1_000;
export const MAX_REQUEST_TIMEOUT_MS = 120_000;

const LOOPBACK_HOSTS = new Set(["localhost", "127.0.0.1", "::1", "[::1]"]);
const CONTROL_OR_SPACE_RE = /[\s\u0000-\u001f\u007f]/;

export interface GeekVideoMcpConfig {
  readonly geekApiUrl: string;
  readonly port: number;
  readonly requestTimeoutMs: number;
  readonly stdioJwt?: string;
}

function parseStrictBaseUrl(rawValue: string | undefined): string {
  const trimmed = rawValue?.trim();
  if (!trimmed) {
    throw new Error("GEEK_API_URL is required and must be a non-empty URL.");
  }
  if (trimmed.endsWith("/")) {
    throw new Error("GEEK_API_URL must not have a trailing slash.");
  }
  if (trimmed.includes("?") || trimmed.includes("#")) {
    throw new Error("GEEK_API_URL must not include a query string or fragment.");
  }

  let parsed: URL;
  try {
    parsed = new URL(trimmed);
  } catch {
    throw new Error("GEEK_API_URL must be a valid absolute URL.");
  }

  if (parsed.username || parsed.password) {
    throw new Error("GEEK_API_URL must not include embedded credentials.");
  }
  if (parsed.search || parsed.hash) {
    throw new Error("GEEK_API_URL must not include a query string or fragment.");
  }

  const hostname = parsed.hostname.toLowerCase();
  if (parsed.protocol === "https:") {
    if (!hostname) {
      throw new Error("GEEK_API_URL must include a hostname.");
    }
    return trimmed;
  }

  if (parsed.protocol === "http:" && LOOPBACK_HOSTS.has(hostname)) {
    return trimmed;
  }

  throw new Error(
    "GEEK_API_URL must use https: (or http://localhost / http://127.0.0.1 loopback for local development).",
  );
}

function parseStrictInteger(
  name: string,
  rawValue: string | undefined,
  defaultValue: number,
  min: number,
  max: number,
): number {
  if (rawValue === undefined) {
    return defaultValue;
  }
  const trimmed = rawValue.trim();
  if (!/^\d+$/.test(trimmed)) {
    throw new Error(`${name} must be an integer between ${min} and ${max}; received "${rawValue}".`);
  }
  const parsed = Number(trimmed);
  if (!Number.isSafeInteger(parsed) || parsed < min || parsed > max) {
    throw new Error(`${name} must be an integer between ${min} and ${max}; received "${rawValue}".`);
  }
  return parsed;
}

function parseOptionalStdioJwt(rawValue: string | undefined): string | undefined {
  if (rawValue === undefined) {
    return undefined;
  }
  const trimmed = rawValue.trim();
  if (!trimmed) {
    return undefined;
  }
  if (CONTROL_OR_SPACE_RE.test(trimmed)) {
    throw new Error("GEEK_VIDEO_JWT must not contain whitespace or control characters.");
  }
  return trimmed;
}

/**
 * Loads strict stateless configuration for GeekVideoMcp.
 * Intentionally accepts zero database URLs and zero shared API keys.
 */
export function loadConfig(source: NodeJS.ProcessEnv = process.env): GeekVideoMcpConfig {
  const geekApiUrl = parseStrictBaseUrl(source["GEEK_API_URL"]);
  const port = parseStrictInteger("PORT", source["PORT"], DEFAULT_PORT, 1, 65535);
  const requestTimeoutMs = parseStrictInteger(
    "REQUEST_TIMEOUT_MS",
    source["REQUEST_TIMEOUT_MS"],
    DEFAULT_REQUEST_TIMEOUT_MS,
    MIN_REQUEST_TIMEOUT_MS,
    MAX_REQUEST_TIMEOUT_MS,
  );
  const stdioJwt = parseOptionalStdioJwt(source["GEEK_VIDEO_JWT"]);

  if (stdioJwt !== undefined) {
    return { geekApiUrl, port, requestTimeoutMs, stdioJwt };
  }
  return { geekApiUrl, port, requestTimeoutMs };
}
