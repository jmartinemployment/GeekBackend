import assert from "node:assert/strict";
import { describe, it } from "node:test";
import { inspect } from "node:util";

import { loadConfig } from "../src/config.ts";
import {
  extractBearerToken,
  GeekVideoMcpError,
  REDACTED_TOKEN,
  redactSecrets,
} from "../src/errors.ts";
import { GeekVideoApiClient } from "../src/geek-api-client.ts";

const SAMPLE_JWT =
  "eyJhbGciOiJSUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMTExMTExMS0wMDAwLTAwMDAtMDAwMC0wMDAwMDAwMDAwMDEiLCJzY29wZSI6ImdlZWstc29jaWFsLXYyLm1hbmFnZSJ9.c2lnbmF0dXJlX3NlY3JldF9wYXlsb2FkXzEyMzQ1";

describe("loadConfig", () => {
  it("loads valid https GEEK_API_URL with default port and requestTimeoutMs", () => {
    const cfg = loadConfig({ GEEK_API_URL: "https://api.geekatyourspot.com" });
    assert.equal(cfg.geekApiUrl, "https://api.geekatyourspot.com");
    assert.equal(cfg.port, 3000);
    assert.equal(cfg.requestTimeoutMs, 30_000);
    assert.equal(cfg.stdioJwt, undefined);
  });

  it("allows loopback http://localhost and http://127.0.0.1 and parses explicit port/timeout/stdioJwt", () => {
    const cfg = loadConfig({
      GEEK_API_URL: "http://127.0.0.1:5050",
      PORT: "4123",
      REQUEST_TIMEOUT_MS: "15000",
      GEEK_VIDEO_JWT: SAMPLE_JWT,
    });
    assert.equal(cfg.geekApiUrl, "http://127.0.0.1:5050");
    assert.equal(cfg.port, 4123);
    assert.equal(cfg.requestTimeoutMs, 15_000);
    assert.equal(cfg.stdioJwt, SAMPLE_JWT);

    const localhostCfg = loadConfig({ GEEK_API_URL: "http://localhost:5001" });
    assert.equal(localhostCfg.geekApiUrl, "http://localhost:5001");
  });

  it("rejects missing, empty, non-loopback http, trailing-slash, or query/fragment GEEK_API_URL", () => {
    assert.throws(() => loadConfig({}), /GEEK_API_URL/);
    assert.throws(() => loadConfig({ GEEK_API_URL: "   " }), /GEEK_API_URL/);
    assert.throws(() => loadConfig({ GEEK_API_URL: "http://api.geekatyourspot.com" }), /https|loopback/i);
    assert.throws(() => loadConfig({ GEEK_API_URL: "https://api.geekatyourspot.com/" }), /trailing slash/i);
    assert.throws(() => loadConfig({ GEEK_API_URL: "https://api.geekatyourspot.com?foo=bar" }), /query|fragment/i);
    assert.throws(() => loadConfig({ GEEK_API_URL: "https://api.geekatyourspot.com#frag" }), /query|fragment/i);
    assert.throws(() => loadConfig({ GEEK_API_URL: "ftp://api.geekatyourspot.com" }), /https|loopback/i);
  });

  it("rejects empty or out-of-range PORT and REQUEST_TIMEOUT_MS", () => {
    assert.throws(() => loadConfig({ GEEK_API_URL: "https://api.example.com", PORT: "" }), /PORT/);
    assert.throws(() => loadConfig({ GEEK_API_URL: "https://api.example.com", PORT: "0" }), /PORT/);
    assert.throws(() => loadConfig({ GEEK_API_URL: "https://api.example.com", PORT: "70000" }), /PORT/);
    assert.throws(() => loadConfig({ GEEK_API_URL: "https://api.example.com", PORT: "3000abc" }), /PORT/);

    assert.throws(
      () => loadConfig({ GEEK_API_URL: "https://api.example.com", REQUEST_TIMEOUT_MS: "" }),
      /REQUEST_TIMEOUT_MS/,
    );
    assert.throws(
      () => loadConfig({ GEEK_API_URL: "https://api.example.com", REQUEST_TIMEOUT_MS: "500" }),
      /REQUEST_TIMEOUT_MS/,
    );
    assert.throws(
      () => loadConfig({ GEEK_API_URL: "https://api.example.com", REQUEST_TIMEOUT_MS: "200000" }),
      /REQUEST_TIMEOUT_MS/,
    );
  });

  it("never loads database URLs or API keys onto config", () => {
    const cfg = loadConfig({
      GEEK_API_URL: "https://api.geekatyourspot.com",
      DATABASE_URL: "postgres://should-never-be-read",
      REPO_API_KEY: "should-never-be-read",
      X_API_KEY: "should-never-be-read",
    });
    const keys = Object.keys(cfg);
    assert.deepEqual(keys.sort(), ["geekApiUrl", "port", "requestTimeoutMs"]);
  });
});

describe("extractBearerToken & redactSecrets", () => {
  it("extracts a valid Bearer token cleanly", () => {
    assert.equal(extractBearerToken(`Bearer ${SAMPLE_JWT}`), SAMPLE_JWT);
    assert.equal(extractBearerToken(`bearer ${SAMPLE_JWT}`), SAMPLE_JWT);
    assert.equal(extractBearerToken([`Bearer ${SAMPLE_JWT}`]), SAMPLE_JWT);
  });

  it("rejects missing, empty, non-Bearer, multi-part, or control-char Authorization headers with 401", () => {
    const badInputs: Array<string | string[] | undefined> = [
      undefined,
      "",
      "   ",
      "Bearer",
      "Bearer   ",
      "Basic dXNlcjpwYXNz",
      "Token abc123",
      `Bearer ${SAMPLE_JWT} extra`,
      `Bearer ${SAMPLE_JWT}\r\nX-Evil: 1`,
      [`Bearer ${SAMPLE_JWT}`, `Bearer ${SAMPLE_JWT}`],
    ];

    for (const bad of badInputs) {
      assert.throws(
        () => extractBearerToken(bad),
        (err: unknown) =>
          err instanceof GeekVideoMcpError && err.status === 401 && err.code === "unauthorized",
      );
    }
  });

  it("redacts JWTs and explicit caller tokens without touching unrelated text", () => {
    const raw = `Upstream rejected Bearer ${SAMPLE_JWT} and raw token ${SAMPLE_JWT} for project abc-123`;
    const redacted = redactSecrets(raw, [SAMPLE_JWT]);
    assert.doesNotMatch(redacted, /eyJhbGci/);
    assert.doesNotMatch(redacted, /c2lnbmF0dXJl/);
    assert.ok(redacted.includes(REDACTED_TOKEN));
    assert.ok(redacted.includes("project abc-123"));

    // Also redacts JWTs even when not passed in extraSecrets
    const jwtOnly = redactSecrets(`Token leak: ${SAMPLE_JWT} in trace`);
    assert.equal(jwtOnly, `Token leak: ${REDACTED_TOKEN} in trace`);
  });
});

describe("GeekVideoApiClient", () => {
  it("forwards Authorization: Bearer <jwt>, never sends X-API-Key, and hides token on inspect/JSON", async () => {
    const captured: Array<{ url: string; method: string; headers: Headers; body: string | null }> = [];
    const fakeFetch: typeof fetch = async (input, init) => {
      const url = typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
      captured.push({
        url,
        method: init?.method ?? "GET",
        headers: new Headers(init?.headers),
        body: typeof init?.body === "string" ? init.body : null,
      });
      return new Response(JSON.stringify({ workspaceId: "ws-1", slug: "alpha" }), {
        status: 200,
        headers: { "content-type": "application/json" },
      });
    };

    const client = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      requestTimeoutMs: 5_000,
      fetchImpl: fakeFetch,
    });

    // Token must never leak via util.inspect or JSON.stringify
    assert.doesNotMatch(inspect(client), /eyJhbGci/);
    assert.doesNotMatch(JSON.stringify(client), /eyJhbGci/);
    assert.ok(inspect(client).includes(REDACTED_TOKEN));

    const brand = await client.getBrand();
    assert.deepEqual(brand, { workspaceId: "ws-1", slug: "alpha" });
    assert.equal(captured.length, 1);
    assert.equal(captured[0]!.url, "https://api.geekatyourspot.com/api/geek-video/brand");
    assert.equal(captured[0]!.method, "GET");
    assert.equal(captured[0]!.headers.get("authorization"), `Bearer ${SAMPLE_JWT}`);
    assert.equal(captured[0]!.headers.get("x-api-key"), null);

    // Typed helpers build exact paths and query params
    await client.listToolsPages({ pathPrefix: "/tools/", search: "zapier" });
    assert.equal(
      captured[1]!.url,
      "https://api.geekatyourspot.com/api/geek-video/tools-pages?pathPrefix=%2Ftools%2F&search=zapier",
    );

    await client.getJob("job-123");
    assert.equal(captured[2]!.url, "https://api.geekatyourspot.com/api/geek-video/jobs/job-123");
    assert.equal(captured[2]!.method, "GET");

    await client.cancelJob("job-123");
    assert.equal(captured[3]!.url, "https://api.geekatyourspot.com/api/geek-video/jobs/job-123/cancel");
    assert.equal(captured[3]!.method, "POST");
  });

  it("translates GeekAPI { error, code } refusals into GeekVideoMcpError and redacts JWTs from error payloads", async () => {
    const fakeFetch: typeof fetch = async () =>
      new Response(
        JSON.stringify({
          error: `Demo workspace cannot render (token ${SAMPLE_JWT})`,
          code: "demo_preview_only",
        }),
        { status: 403, headers: { "content-type": "application/json" } },
      );

    const client = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      fetchImpl: fakeFetch,
    });

    await assert.rejects(
      () => client.renderLongForm("proj-1"),
      (err: unknown) => {
        assert.ok(err instanceof GeekVideoMcpError);
        assert.equal(err.status, 403);
        assert.equal(err.code, "demo_preview_only");
        assert.doesNotMatch(err.message, /eyJhbGci/);
        assert.ok(err.message.includes(REDACTED_TOKEN));
        return true;
      },
    );
  });

  it("redacts JWTs from network errors and enforces request timeouts", async () => {
    const networkFailFetch: typeof fetch = async () => {
      throw new Error(`connect ECONNREFUSED with Bearer ${SAMPLE_JWT}`);
    };

    const client = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      fetchImpl: networkFailFetch,
    });

    await assert.rejects(
      () => client.listProjects(),
      (err: unknown) => {
        assert.ok(err instanceof GeekVideoMcpError);
        assert.equal(err.status, 502);
        assert.equal(err.code, "upstream_unreachable");
        assert.doesNotMatch(err.message, /eyJhbGci/);
        return true;
      },
    );

    const slowFetch: typeof fetch = async (_input, init) =>
      new Promise((_resolve, reject) => {
        // AbortSignal.timeout does not keep Node alive. A real request's open socket does, so stand in for it here.
        const openSocket = setTimeout(() => reject(new Error("The request timeout never fired.")), 5_000);
        init?.signal?.addEventListener("abort", () => {
          clearTimeout(openSocket);
          reject(init.signal?.reason ?? new DOMException("Timed out", "TimeoutError"));
        });
      });

    const slowClient = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      requestTimeoutMs: 50,
      fetchImpl: slowFetch,
    });

    await assert.rejects(
      () => slowClient.getBrand(),
      (err: unknown) => {
        assert.ok(err instanceof GeekVideoMcpError);
        assert.equal(err.status, 504);
        assert.equal(err.code, "upstream_timeout");
        return true;
      },
    );
  });

  it("rejects empty or whitespace bearerToken in constructor with 401", () => {
    assert.throws(
      () =>
        new GeekVideoApiClient({
          baseUrl: "https://api.geekatyourspot.com",
          bearerToken: "   ",
        }),
      (err: unknown) => err instanceof GeekVideoMcpError && err.status === 401 && err.code === "unauthorized",
    );
  });

  it("translates timeout, caller abort, and stream errors during response.text() into redacted GeekVideoMcpError", async () => {
    const failingStreamResponse = (onRead: () => unknown): Response =>
      new Response(
        new ReadableStream({
          pull(controller) {
            controller.error(onRead());
          },
        }),
        { status: 200, statusText: "OK" },
      );

    const timeoutDuringBodyFetch: typeof fetch = async () =>
      failingStreamResponse(() => new DOMException(`Body timed out with Bearer ${SAMPLE_JWT}`, "TimeoutError"));

    const timeoutClient = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      requestTimeoutMs: 5_000,
      fetchImpl: timeoutDuringBodyFetch,
    });

    await assert.rejects(
      () => timeoutClient.getBrand(),
      (err: unknown) => {
        assert.ok(err instanceof GeekVideoMcpError);
        assert.equal(err.status, 504);
        assert.equal(err.code, "upstream_timeout");
        assert.doesNotMatch(err.message, /eyJhbGci/);
        return true;
      },
    );

    const callerAbortController = new AbortController();
    const abortDuringBodyFetch: typeof fetch = async () =>
      failingStreamResponse(() => {
        callerAbortController.abort();
        return new DOMException("Aborted", "AbortError");
      });

    const abortClient = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      fetchImpl: abortDuringBodyFetch,
    });

    await assert.rejects(
      () => abortClient.getBrand(callerAbortController.signal),
      (err: unknown) => {
        assert.ok(err instanceof GeekVideoMcpError);
        assert.equal(err.status, 499);
        assert.equal(err.code, "request_aborted");
        return true;
      },
    );

    const streamResetFetch: typeof fetch = async () =>
      failingStreamResponse(() => new Error(`socket hang up for Bearer ${SAMPLE_JWT}`));

    const streamResetClient = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      fetchImpl: streamResetFetch,
    });

    await assert.rejects(
      () => streamResetClient.getBrand(),
      (err: unknown) => {
        assert.ok(err instanceof GeekVideoMcpError);
        assert.equal(err.status, 502);
        assert.equal(err.code, "upstream_unreachable");
        assert.doesNotMatch(err.message, /eyJhbGci/);
        assert.ok(err.message.includes(REDACTED_TOKEN));
        return true;
      },
    );
  });

  it("fails closed when redacting secrets nested deeper than 8 levels in GeekVideoMcpError.details", () => {
    let nested: Record<string, unknown> = {
      leakedJwt: SAMPLE_JWT,
      leakedList: [`Bearer ${SAMPLE_JWT}`],
    };
    for (let i = 0; i < 12; i++) {
      nested = { level: nested };
    }

    const err = new GeekVideoMcpError(500, "upstream_error", "Upstream error", nested, [SAMPLE_JWT]);
    const serialized = JSON.stringify(err.details);
    assert.doesNotMatch(serialized, /eyJhbGci/);
    assert.doesNotMatch(serialized, /c2lnbmF0dXJl/);
    assert.ok(serialized.includes("[TRUNCATED]"));
  });

  it("redacts JWTs and explicit secrets embedded in GeekVideoMcpError.code", () => {
    const errWithJwt = new GeekVideoMcpError(
      403,
      `err_${SAMPLE_JWT}`,
      "Forbidden",
      undefined,
      [SAMPLE_JWT],
    );
    assert.doesNotMatch(errWithJwt.code, /eyJhbGci/);
    assert.doesNotMatch(errWithJwt.code, /c2lnbmF0dXJl/);
    assert.equal(errWithJwt.code, `err_${REDACTED_TOKEN}`);

    const errWithExtraSecret = new GeekVideoMcpError(
      500,
      "code_super-secret-value",
      "Failed",
      undefined,
      ["super-secret-value"],
    );
    assert.equal(errWithExtraSecret.code, `code_${REDACTED_TOKEN}`);
  });

  it("sends Content-Type: application/json and '{}' when createShortDrafts is called with omitted payload", async () => {
    const captured: Array<{ method: string; url: string; contentType: string | null; body: string | null }> = [];
    const fakeFetch: typeof fetch = async (input, init) => {
      const url = typeof input === "string" ? input : input instanceof URL ? input.toString() : input.url;
      const headers = new Headers(init?.headers);
      captured.push({
        method: init?.method ?? "GET",
        url,
        contentType: headers.get("content-type"),
        body: typeof init?.body === "string" ? init.body : null,
      });
      return new Response(JSON.stringify([]), {
        status: 200,
        headers: { "content-type": "application/json" },
      });
    };

    const client = new GeekVideoApiClient({
      baseUrl: "https://api.geekatyourspot.com",
      bearerToken: SAMPLE_JWT,
      fetchImpl: fakeFetch,
    });

    await client.createShortDrafts("proj-1", "short-1");
    assert.equal(captured.length, 1);
    assert.equal(captured[0]!.method, "POST");
    assert.equal(
      captured[0]!.url,
      "https://api.geekatyourspot.com/api/geek-video/projects/proj-1/shorts/short-1/drafts",
    );
    assert.equal(captured[0]!.contentType, "application/json");
    assert.equal(captured[0]!.body, "{}");
  });

  it("handles non-object JSON error responses (null, array, primitive) without crashing", async () => {
    for (const rawJson of ["null", '["bad"]', "42"]) {
      const fakeFetch: typeof fetch = async () =>
        new Response(rawJson, {
          status: 500,
          statusText: "Internal Server Error",
          headers: { "content-type": "application/json" },
        });

      const client = new GeekVideoApiClient({
        baseUrl: "https://api.geekatyourspot.com",
        bearerToken: SAMPLE_JWT,
        fetchImpl: fakeFetch,
      });

      await assert.rejects(
        () => client.getBrand(),
        (err: unknown) => {
          assert.ok(err instanceof GeekVideoMcpError);
          assert.equal(err.status, 500);
          assert.equal(err.code, "upstream_error");
          assert.equal(err.message, "Internal Server Error");
          return true;
        },
      );
    }
  });
});
