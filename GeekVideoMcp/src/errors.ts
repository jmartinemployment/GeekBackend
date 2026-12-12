export const REDACTED_TOKEN = "[REDACTED]";

const JWT_RE = /(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}\.[A-Za-z0-9_-]{4,}(?![A-Za-z0-9_-])/g;
const BEARER_RE = /\bBearer\s+[^\s"',;)]+/gi;
const CONTROL_CHAR_RE = /[\u0000-\u001f\u007f]/;
const STRICT_BEARER_HEADER_RE = /^Bearer\s+([^\s]+)$/i;

export function redactSecrets(text: string, extraSecrets?: readonly (string | undefined)[]): string {
  let sanitized = text;

  if (extraSecrets && extraSecrets.length > 0) {
    const distinct = [...new Set(extraSecrets.filter((s): s is string => typeof s === "string" && s.length > 0))]
      .sort((a, b) => b.length - a.length);
    for (const secret of distinct) {
      sanitized = sanitized.split(secret).join(REDACTED_TOKEN);
    }
  }

  sanitized = sanitized.replace(JWT_RE, REDACTED_TOKEN);
  sanitized = sanitized.replace(BEARER_RE, `Bearer ${REDACTED_TOKEN}`);
  return sanitized;
}

const MAX_REDACT_DEPTH = 8;
const TRUNCATED_VALUE = "[TRUNCATED]";

function redactUnknown(value: unknown, extraSecrets?: readonly (string | undefined)[], depth = 0): unknown {
  if (value === null || value === undefined) {
    return value;
  }
  if (typeof value === "string") {
    return redactSecrets(value, extraSecrets);
  }
  if (typeof value === "object") {
    if (depth > MAX_REDACT_DEPTH) {
      return TRUNCATED_VALUE;
    }
    if (Array.isArray(value)) {
      return value.map((item) => redactUnknown(item, extraSecrets, depth + 1));
    }
    const out: Record<string, unknown> = {};
    for (const [key, val] of Object.entries(value as Record<string, unknown>)) {
      out[key] = redactUnknown(val, extraSecrets, depth + 1);
    }
    return out;
  }
  return value;
}

export class GeekVideoMcpError extends Error {
  readonly status: number;
  readonly code: string;
  readonly details?: unknown;

  constructor(
    status: number,
    code: string,
    message: string,
    details?: unknown,
    extraSecrets?: readonly (string | undefined)[],
  ) {
    super(redactSecrets(message, extraSecrets));
    this.name = "GeekVideoMcpError";
    this.status = status;
    this.code = redactSecrets(code, extraSecrets);
    if (details !== undefined) {
      this.details = redactUnknown(details, extraSecrets);
    }
  }
}

/**
 * Strictly extracts a single non-empty Bearer token from an HTTP Authorization header.
 * Throws HTTP 401 GeekVideoMcpError on missing, malformed, multi-value, or control-char headers.
 */
export function extractBearerToken(authorizationHeader: string | string[] | undefined): string {
  if (authorizationHeader === undefined) {
    throw new GeekVideoMcpError(401, "unauthorized", "Missing Authorization: Bearer token.");
  }

  let raw: string;
  if (Array.isArray(authorizationHeader)) {
    if (authorizationHeader.length !== 1 || authorizationHeader[0] === undefined) {
      throw new GeekVideoMcpError(401, "unauthorized", "Exactly one Authorization header is required.");
    }
    raw = authorizationHeader[0];
  } else {
    raw = authorizationHeader;
  }

  if (CONTROL_CHAR_RE.test(raw)) {
    throw new GeekVideoMcpError(401, "unauthorized", "Authorization header contains invalid control characters.");
  }

  const trimmed = raw.trim();
  const match = STRICT_BEARER_HEADER_RE.exec(trimmed);
  if (!match || !match[1]) {
    throw new GeekVideoMcpError(
      401,
      "unauthorized",
      "Authorization header must use the 'Bearer <token>' scheme with a non-empty token.",
    );
  }

  return match[1];
}
