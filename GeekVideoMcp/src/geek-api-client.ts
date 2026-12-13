import { inspect } from "node:util";

import { DEFAULT_REQUEST_TIMEOUT_MS } from "./config.ts";
import { GeekVideoMcpError, REDACTED_TOKEN, redactSecrets } from "./errors.ts";

const TOKEN_INVALID_CHARS_RE = /[\s\u0000-\u001f\u007f]/;

export interface GeekVideoApiClientOptions {
  readonly baseUrl: string;
  readonly bearerToken: string;
  readonly requestTimeoutMs?: number;
  readonly fetchImpl?: typeof fetch;
}

export interface ListToolsPagesQuery {
  readonly pathPrefix?: string;
  readonly ragProjectId?: string;
  readonly search?: string;
}

export interface ListNewsArticlesQuery {
  readonly topic?: string;
  readonly days?: number;
}

export interface RenderOptionsPayload {
  readonly scenePadMs?: number;
}

function defaultCodeForStatus(status: number): string {
  switch (status) {
    case 400:
      return "invalid_request";
    case 401:
      return "unauthorized";
    case 403:
      return "forbidden";
    case 404:
      return "not_found";
    case 409:
      return "conflict";
    case 429:
      return "rate_limited";
    default:
      return status >= 500 ? "upstream_error" : "request_failed";
  }
}

function encodeSegment(label: string, value: string): string {
  const trimmed = value.trim();
  if (!trimmed) {
    throw new GeekVideoMcpError(400, "invalid_request", `${label} is required.`);
  }
  return encodeURIComponent(trimmed);
}

function isAbortOrTimeout(err: unknown): boolean {
  if (!(err instanceof Error)) {
    return false;
  }
  return err.name === "TimeoutError" || err.name === "AbortError";
}

/**
 * Stateless per-request GeekAPI client bound to exactly one caller's GeekOAuth Bearer JWT.
 * Never sends X-API-Key, never falls back to a service credential, and redacts its token
 * from all error messages, JSON serialization, and Node util.inspect output.
 */
export class GeekVideoApiClient {
  readonly #baseUrl: string;
  readonly #bearerToken: string;
  readonly #requestTimeoutMs: number;
  readonly #fetch: typeof fetch;

  constructor(options: GeekVideoApiClientOptions) {
    const baseUrl = options.baseUrl.trim();
    if (!baseUrl || baseUrl.endsWith("/")) {
      throw new GeekVideoMcpError(500, "invalid_configuration", "baseUrl must be a non-empty URL without a trailing slash.");
    }

    const token = options.bearerToken.trim();
    if (!token || TOKEN_INVALID_CHARS_RE.test(token)) {
      throw new GeekVideoMcpError(401, "unauthorized", "A valid non-empty Bearer token is required.");
    }

    this.#baseUrl = baseUrl;
    this.#bearerToken = token;
    this.#requestTimeoutMs = options.requestTimeoutMs ?? DEFAULT_REQUEST_TIMEOUT_MS;
    this.#fetch = options.fetchImpl ?? globalThis.fetch;
  }

  [inspect.custom](): string {
    return `GeekVideoApiClient { baseUrl: ${JSON.stringify(this.#baseUrl)}, bearerToken: ${JSON.stringify(REDACTED_TOKEN)} }`;
  }

  toJSON(): { baseUrl: string; bearerToken: string } {
    return { baseUrl: this.#baseUrl, bearerToken: REDACTED_TOKEN };
  }

  async requestJson<TResponse = unknown>(
    method: string,
    path: string,
    body?: unknown,
    signal?: AbortSignal,
  ): Promise<TResponse> {
    const normalizedPath = path.startsWith("/") ? path : `/${path}`;
    const url = `${this.#baseUrl}${normalizedPath}`;

    const headers: Record<string, string> = {
      Authorization: `Bearer ${this.#bearerToken}`,
      Accept: "application/json",
    };

    let serializedBody: string | undefined;
    if (body !== undefined) {
      headers["Content-Type"] = "application/json";
      serializedBody = JSON.stringify(body);
    }

    const timeoutSignal = AbortSignal.timeout(this.#requestTimeoutMs);
    const combinedSignal = signal ? AbortSignal.any([signal, timeoutSignal]) : timeoutSignal;

    let response: Response;
    let rawText: string;
    try {
      response = await this.#fetch(url, {
        method,
        headers,
        body: serializedBody,
        signal: combinedSignal,
      });
      rawText = await response.text();
    } catch (err) {
      if (signal?.aborted) {
        throw new GeekVideoMcpError(
          499,
          "request_aborted",
          "The request to GeekAPI was cancelled by the caller.",
          undefined,
          [this.#bearerToken],
        );
      }
      if (timeoutSignal.aborted || isAbortOrTimeout(err)) {
        throw new GeekVideoMcpError(
          504,
          "upstream_timeout",
          `GeekAPI request timed out after ${this.#requestTimeoutMs}ms.`,
          undefined,
          [this.#bearerToken],
        );
      }
      const rawMessage = err instanceof Error ? err.message : String(err);
      throw new GeekVideoMcpError(
        502,
        "upstream_unreachable",
        `Failed to reach GeekAPI: ${redactSecrets(rawMessage, [this.#bearerToken])}`,
        undefined,
        [this.#bearerToken],
      );
    }

    if (!response.ok) {
      let errorMessage = response.statusText || `GeekAPI returned HTTP ${response.status}.`;
      let errorCode = defaultCodeForStatus(response.status);
      let details: unknown;

      if (rawText.trim().length > 0) {
        try {
          const parsed: unknown = JSON.parse(rawText);
          if (parsed !== null && typeof parsed === "object" && !Array.isArray(parsed)) {
            const obj = parsed as Record<string, unknown>;
            if (typeof obj["error"] === "string" && obj["error"].trim().length > 0) {
              errorMessage = obj["error"];
            } else if (typeof obj["message"] === "string" && obj["message"].trim().length > 0) {
              errorMessage = obj["message"];
            } else if (typeof obj["title"] === "string" && obj["title"].trim().length > 0) {
              errorMessage = obj["title"];
            }
            if (typeof obj["code"] === "string" && obj["code"].trim().length > 0) {
              errorCode = obj["code"].trim();
            }
            if (obj["details"] !== undefined) {
              details = obj["details"];
            }

            const sampleMediaId =
              typeof obj["sampleMediaId"] === "string" && obj["sampleMediaId"].trim().length > 0
                ? obj["sampleMediaId"].trim()
                : undefined;
            const sampleThumbnailMediaId =
              typeof obj["sampleThumbnailMediaId"] === "string" && obj["sampleThumbnailMediaId"].trim().length > 0
                ? obj["sampleThumbnailMediaId"].trim()
                : undefined;

            if (sampleMediaId !== undefined || sampleThumbnailMediaId !== undefined) {
              const sampleMeta: Record<string, unknown> = {};
              if (sampleMediaId !== undefined) {
                sampleMeta["sampleMediaId"] = sampleMediaId;
              }
              if (sampleThumbnailMediaId !== undefined) {
                sampleMeta["sampleThumbnailMediaId"] = sampleThumbnailMediaId;
              }

              if (details === undefined) {
                details = sampleMeta;
              } else if (details !== null && typeof details === "object" && !Array.isArray(details)) {
                details = { ...(details as Record<string, unknown>), ...sampleMeta };
              } else {
                details = { upstreamDetails: details, ...sampleMeta };
              }
            }
          }
        } catch {
          errorMessage = rawText.trim().slice(0, 500);
        }
      }

      throw new GeekVideoMcpError(response.status, errorCode, errorMessage, details, [this.#bearerToken]);
    }

    if (response.status === 204 || rawText.trim().length === 0) {
      return undefined as TResponse;
    }

    try {
      return JSON.parse(rawText) as TResponse;
    } catch {
      throw new GeekVideoMcpError(
        502,
        "invalid_upstream_response",
        "GeekAPI returned a non-JSON response payload.",
        undefined,
        [this.#bearerToken],
      );
    }
  }

  // ----- Demo Status -----

  getDemoStatus<T = unknown>(signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("GET", "/api/geek-video/demo/status", undefined, signal);
  }

  // ----- Brand -----

  getBrand<T = unknown>(signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("GET", "/api/geek-video/brand", undefined, signal);
  }

  updateBrand<T = unknown>(payload: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("PUT", "/api/geek-video/brand", payload, signal);
  }

  // ----- Tools Pages -----

  listToolsPages<T = unknown>(query?: ListToolsPagesQuery, signal?: AbortSignal): Promise<T> {
    const params = new URLSearchParams();
    if (query?.pathPrefix !== undefined) {
      params.set("pathPrefix", query.pathPrefix);
    }
    if (query?.ragProjectId !== undefined && query.ragProjectId.trim().length > 0) {
      params.set("ragProjectId", query.ragProjectId.trim());
    }
    if (query?.search !== undefined && query.search.trim().length > 0) {
      params.set("search", query.search.trim());
    }
    const qs = params.toString();
    const path = qs ? `/api/geek-video/tools-pages?${qs}` : "/api/geek-video/tools-pages";
    return this.requestJson<T>("GET", path, undefined, signal);
  }

  // ----- Verified News Articles -----

  listNewsArticles<T = unknown>(query?: ListNewsArticlesQuery, signal?: AbortSignal): Promise<T> {
    const params = new URLSearchParams();
    if (query?.topic !== undefined && query.topic.trim().length > 0) {
      params.set("topic", query.topic.trim());
    }
    if (query?.days !== undefined) {
      params.set("days", String(query.days));
    }
    const qs = params.toString();
    const path = qs ? `/api/geek-video/news-articles?${qs}` : "/api/geek-video/news-articles";
    return this.requestJson<T>("GET", path, undefined, signal);
  }

  // ----- Projects -----

  listProjects<T = unknown>(status?: string, signal?: AbortSignal): Promise<T> {
    const trimmed = status?.trim();
    const path = trimmed
      ? `/api/geek-video/projects?status=${encodeURIComponent(trimmed)}`
      : "/api/geek-video/projects";
    return this.requestJson<T>("GET", path, undefined, signal);
  }

  getProject<T = unknown>(projectId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("GET", `/api/geek-video/projects/${encodeSegment("projectId", projectId)}`, undefined, signal);
  }

  createProject<T = unknown>(payload: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("POST", "/api/geek-video/projects", payload, signal);
  }

  updateProject<T = unknown>(projectId: string, payload: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("PATCH", `/api/geek-video/projects/${encodeSegment("projectId", projectId)}`, payload, signal);
  }

  deleteProject<T = unknown>(projectId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("DELETE", `/api/geek-video/projects/${encodeSegment("projectId", projectId)}`, undefined, signal);
  }

  // ----- Storyboards -----

  getStoryboard<T = unknown>(projectId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "GET",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/storyboard`,
      undefined,
      signal,
    );
  }

  updateStoryboard<T = unknown>(projectId: string, payload: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "PATCH",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/storyboard`,
      payload,
      signal,
    );
  }

  generateStoryboard<T = unknown>(
    projectId: string,
    payload?: unknown,
    signal?: AbortSignal,
  ): Promise<T> {
    const isSignal = payload instanceof AbortSignal;
    const effectivePayload = isSignal ? undefined : payload;
    const effectiveSignal = isSignal ? payload : signal;
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/storyboard/generate`,
      effectivePayload,
      effectiveSignal,
    );
  }

  // ----- Visuals & Thumbnails -----

  generateSceneVisual<T = unknown>(
    projectId: string,
    sceneId: string,
    payload?: unknown,
    signal?: AbortSignal,
  ): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/scenes/${encodeSegment("sceneId", sceneId)}/generate-visual`,
      payload,
      signal,
    );
  }

  generateThumbnail<T = unknown>(projectId: string, payload?: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/thumbnail/generate`,
      payload,
      signal,
    );
  }

  // ----- Rendering & Jobs -----

  renderLongForm<T = unknown>(projectId: string, payload?: RenderOptionsPayload, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/render`,
      payload,
      signal,
    );
  }

  reexportLocalProject<T = unknown>(projectId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/re-export`,
      undefined,
      signal,
    );
  }

  listProjectJobs<T = unknown>(projectId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "GET",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/jobs`,
      undefined,
      signal,
    );
  }

  getJob<T = unknown>(jobId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>("GET", `/api/geek-video/jobs/${encodeSegment("jobId", jobId)}`, undefined, signal);
  }

  cancelJob<T = unknown>(jobId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/jobs/${encodeSegment("jobId", jobId)}/cancel`,
      undefined,
      signal,
    );
  }

  // ----- Shorts & Drafts -----

  listShorts<T = unknown>(projectId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "GET",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/shorts`,
      undefined,
      signal,
    );
  }

  planShorts<T = unknown>(projectId: string, payload?: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/shorts/plan`,
      payload,
      signal,
    );
  }

  updateShort<T = unknown>(projectId: string, shortId: string, payload: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "PATCH",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/shorts/${encodeSegment("shortId", shortId)}`,
      payload,
      signal,
    );
  }

  deleteShort<T = unknown>(projectId: string, shortId: string, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "DELETE",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/shorts/${encodeSegment("shortId", shortId)}`,
      undefined,
      signal,
    );
  }

  renderShort<T = unknown>(
    projectId: string,
    shortId: string,
    payload?: RenderOptionsPayload,
    signal?: AbortSignal,
  ): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/shorts/${encodeSegment("shortId", shortId)}/render`,
      payload,
      signal,
    );
  }

  createYouTubeDraft<T = unknown>(projectId: string, payload: unknown, signal?: AbortSignal): Promise<T> {
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/youtube-draft`,
      payload,
      signal,
    );
  }

  createShortDrafts<T = unknown>(
    projectId: string,
    shortId: string,
    payload?: unknown,
    signal?: AbortSignal,
  ): Promise<T> {
    const body = payload ?? {};
    return this.requestJson<T>(
      "POST",
      `/api/geek-video/projects/${encodeSegment("projectId", projectId)}/shorts/${encodeSegment("shortId", shortId)}/drafts`,
      body,
      signal,
    );
  }
}
