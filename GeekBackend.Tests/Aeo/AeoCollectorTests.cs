using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.Aeo.Collectors;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.Extensions.Configuration;

namespace GeekBackend.Tests.Aeo;

public sealed class AeoCollectorTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string?, HttpResponseMessage> _handler;

        public StubHttpMessageHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        public HttpRequestMessage? LastRequest { get; private set; }
        public string? LastRequestBody { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            LastRequestBody = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken)
                : null;
            return _handler(request, LastRequestBody);
        }
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public StubHttpClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private static IConfiguration BuildConfig(params (string Key, string? Value)[] entries)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var (key, value) in entries)
        {
            dict[key] = value;
        }

        return new ConfigurationBuilder()
            .AddInMemoryCollection(dict)
            .Build();
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    [Fact]
    public async Task OpenAi_SendsWebSearchTool_AndExtractsDeduplicatedCitations()
    {
        const string responseJson = """
            {
              "id": "resp_123",
              "output": [
                {
                  "type": "message",
                  "content": [
                    {
                      "type": "output_text",
                      "text": "Geek SEO is a top AEO platform.",
                      "annotations": [
                        { "type": "url_citation", "url": "https://geekseo.example/guide" },
                        { "type": "url_citation", "url": "https://other.example/review" },
                        { "type": "url_citation", "url": "https://geekseo.example/guide" }
                      ]
                    }
                  ]
                }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, responseJson));
        var config = BuildConfig(("AeoProviders:OpenAI:ApiKey", "sk-test-openai"));
        var collector = new OpenAiAeoCollector(new StubHttpClientFactory(handler), config);

        var result = await collector.CollectAsync(new AeoCollectRequest
        {
            PromptText = "Best AEO platform?",
            SiteDomain = "geekseo.example",
            WebSearchEnabled = true
        });

        Assert.True(result.Success);
        Assert.Equal("openai", result.Engine);
        Assert.Equal("Geek SEO is a top AEO platform.", result.RawAnswer);
        Assert.Equal(["https://geekseo.example/guide", "https://other.example/review"], result.CitedUrls);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal("https://api.openai.com/v1/responses", handler.LastRequest!.RequestUri?.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization?.Scheme);
        Assert.Equal("sk-test-openai", handler.LastRequest.Headers.Authorization?.Parameter);

        using var reqDoc = JsonDocument.Parse(handler.LastRequestBody!);
        var tools = reqDoc.RootElement.GetProperty("tools");
        Assert.Equal(JsonValueKind.Array, tools.ValueKind);
        Assert.Equal("web_search", tools[0].GetProperty("type").GetString());
    }

    [Fact]
    public async Task Gemini_SendsGoogleSearchTool_AndExtractsDeduplicatedCitations()
    {
        const string responseJson = """
            {
              "candidates": [
                {
                  "content": {
                    "parts": [
                      { "text": "Part 1. " },
                      { "text": "Part 2." }
                    ]
                  },
                  "groundingMetadata": {
                    "groundingChunks": [
                      { "web": { "uri": "https://example.com/a", "title": "A" } },
                      { "web": { "uri": "https://example.com/b", "title": "B" } },
                      { "web": { "uri": "https://example.com/a", "title": "A dup" } }
                    ]
                  }
                }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, responseJson));
        var config = BuildConfig(("GEMINI_API_KEY", "gem-test-key"));
        var collector = new GeminiAeoCollector(new StubHttpClientFactory(handler), config);

        var result = await collector.CollectAsync(new AeoCollectRequest
        {
            PromptText = "Best AEO platform?",
            SiteDomain = "example.com",
            WebSearchEnabled = true
        });

        Assert.True(result.Success);
        Assert.Equal("gemini", result.Engine);
        Assert.Equal("Part 1. Part 2.", result.RawAnswer);
        Assert.Equal(["https://example.com/a", "https://example.com/b"], result.CitedUrls);

        Assert.NotNull(handler.LastRequest);
        Assert.Contains("generativelanguage.googleapis.com/v1beta/models/", handler.LastRequest!.RequestUri?.ToString());
        Assert.Equal("gem-test-key", handler.LastRequest.Headers.GetValues("x-goog-api-key").Single());

        using var reqDoc = JsonDocument.Parse(handler.LastRequestBody!);
        var tools = reqDoc.RootElement.GetProperty("tools");
        Assert.Equal(JsonValueKind.Array, tools.ValueKind);
        Assert.True(tools[0].TryGetProperty("google_search", out _));
    }

    [Fact]
    public async Task Claude_SendsWebSearchTool_AndExtractsDeduplicatedCitations()
    {
        const string responseJson = """
            {
              "id": "msg_123",
              "content": [
                {
                  "type": "web_search_tool_result",
                  "content": [
                    { "type": "web_search_result", "url": "https://claude-cited.example/1", "title": "One" },
                    { "type": "web_search_result", "url": "https://claude-cited.example/2", "title": "Two" }
                  ]
                },
                {
                  "type": "text",
                  "text": "Claude answer with citation.",
                  "citations": [
                    { "type": "web_search_result_location", "url": "https://claude-cited.example/1" },
                    { "type": "web_search_result_location", "url": "https://claude-cited.example/3" }
                  ]
                }
              ]
            }
            """;

        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, responseJson));
        var config = BuildConfig(("AeoProviders:Claude:ApiKey", "ant-test-key"));
        var collector = new ClaudeAeoCollector(new StubHttpClientFactory(handler), config);

        var result = await collector.CollectAsync(new AeoCollectRequest
        {
            PromptText = "Best AEO platform?",
            SiteDomain = "claude-cited.example",
            WebSearchEnabled = true
        });

        Assert.True(result.Success);
        Assert.Equal("claude", result.Engine);
        Assert.Equal("Claude answer with citation.", result.RawAnswer);
        Assert.Equal(
            ["https://claude-cited.example/1", "https://claude-cited.example/2", "https://claude-cited.example/3"],
            result.CitedUrls);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal("https://api.anthropic.com/v1/messages", handler.LastRequest!.RequestUri?.ToString());
        Assert.Equal("ant-test-key", handler.LastRequest.Headers.GetValues("x-api-key").Single());
        Assert.Equal("2023-06-01", handler.LastRequest.Headers.GetValues("anthropic-version").Single());

        using var reqDoc = JsonDocument.Parse(handler.LastRequestBody!);
        var tools = reqDoc.RootElement.GetProperty("tools");
        Assert.Equal("web_search_20250305", tools[0].GetProperty("type").GetString());
        Assert.Equal("web_search", tools[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Perplexity_SendsSonarModel_AndExtractsDeduplicatedCitations()
    {
        const string responseJson = """
            {
              "id": "pplx_123",
              "choices": [
                {
                  "message": {
                    "role": "assistant",
                    "content": "Perplexity answer."
                  }
                }
              ],
              "citations": [
                "https://pplx.example/one",
                "https://pplx.example/two",
                "https://pplx.example/one"
              ]
            }
            """;

        var handler = new StubHttpMessageHandler((_, _) => JsonResponse(HttpStatusCode.OK, responseJson));
        var config = BuildConfig(("PERPLEXITY_API_KEY", "pplx-test-key"));
        var collector = new PerplexityAeoCollector(new StubHttpClientFactory(handler), config);

        var result = await collector.CollectAsync(new AeoCollectRequest
        {
            PromptText = "Best AEO platform?",
            SiteDomain = "pplx.example",
            WebSearchEnabled = true
        });

        Assert.True(result.Success);
        Assert.Equal("perplexity", result.Engine);
        Assert.Equal("sonar", result.Model);
        Assert.Equal("Perplexity answer.", result.RawAnswer);
        Assert.Equal(["https://pplx.example/one", "https://pplx.example/two"], result.CitedUrls);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal("https://api.perplexity.ai/chat/completions", handler.LastRequest!.RequestUri?.ToString());
        Assert.Equal("Bearer", handler.LastRequest.Headers.Authorization?.Scheme);
        Assert.Equal("pplx-test-key", handler.LastRequest.Headers.Authorization?.Parameter);

        using var reqDoc = JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal("sonar", reqDoc.RootElement.GetProperty("model").GetString());
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    [InlineData("claude")]
    [InlineData("perplexity")]
    public async Task MissingApiKey_ReturnsExplicitFailure_WithoutCallingHttp(string engine)
    {
        var called = false;
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            called = true;
            return JsonResponse(HttpStatusCode.OK, "{}");
        });
        var factory = new StubHttpClientFactory(handler);
        var emptyConfig = BuildConfig();

        IAeoEngineCollector collector = engine switch
        {
            "openai" => new OpenAiAeoCollector(factory, emptyConfig),
            "gemini" => new GeminiAeoCollector(factory, emptyConfig),
            "claude" => new ClaudeAeoCollector(factory, emptyConfig),
            "perplexity" => new PerplexityAeoCollector(factory, emptyConfig),
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };

        var result = await collector.CollectAsync(new AeoCollectRequest
        {
            PromptText = "Best AEO platform?",
            SiteDomain = "example.com",
            WebSearchEnabled = true
        });

        Assert.False(called);
        Assert.False(result.Success);
        Assert.Equal(engine, result.Engine);
        Assert.Equal($"Provider '{engine}' API key is not configured.", result.ErrorMessage);
    }

    [Theory]
    [InlineData("openai")]
    [InlineData("gemini")]
    [InlineData("claude")]
    [InlineData("perplexity")]
    public async Task Http429_ReturnsExplicitFailure_WithoutFallback(string engine)
    {
        var handler = new StubHttpMessageHandler((_, _) =>
            JsonResponse((HttpStatusCode)429, """{"error":"rate_limit_exceeded"}"""));
        var factory = new StubHttpClientFactory(handler);
        var config = BuildConfig(
            ("AeoProviders:OpenAI:ApiKey", "k1"),
            ("AeoProviders:Gemini:ApiKey", "k2"),
            ("AeoProviders:Claude:ApiKey", "k3"),
            ("AeoProviders:Perplexity:ApiKey", "k4"));

        IAeoEngineCollector collector = engine switch
        {
            "openai" => new OpenAiAeoCollector(factory, config),
            "gemini" => new GeminiAeoCollector(factory, config),
            "claude" => new ClaudeAeoCollector(factory, config),
            "perplexity" => new PerplexityAeoCollector(factory, config),
            _ => throw new ArgumentOutOfRangeException(nameof(engine))
        };

        var result = await collector.CollectAsync(new AeoCollectRequest
        {
            PromptText = "Best AEO platform?",
            SiteDomain = "example.com",
            WebSearchEnabled = true
        });

        Assert.False(result.Success);
        Assert.Equal(engine, result.Engine);
        Assert.Equal("http_429", result.ErrorCode);
        Assert.Contains("429", result.ErrorMessage);
    }
}
