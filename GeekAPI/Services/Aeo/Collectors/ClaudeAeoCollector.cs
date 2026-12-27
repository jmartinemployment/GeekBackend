using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.Extensions.Configuration;

namespace GeekAPI.Services.Aeo.Collectors;

/// <summary>Collects web-search-grounded answers from Anthropic's Messages API.</summary>
public sealed class ClaudeAeoCollector(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : IAeoEngineCollector
{
    private const string Endpoint = "https://api.anthropic.com/v1/messages";
    private const string DefaultModel = "claude-sonnet-4-20250514";
    private const string AnthropicVersion = "2023-06-01";
    private const int DefaultMaxTokens = 2048;

    public string Engine => "claude";

    public async Task<AeoCollectResponse> CollectAsync(AeoCollectRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var model = AeoCollectorHelpers.ResolveModel(request.Model, configuration, "AeoProviders:Claude:Model", DefaultModel);
        var apiKey = AeoCollectorHelpers.ResolveApiKey(configuration, "AeoProviders:Claude:ApiKey", "ANTHROPIC_API_KEY");
        if (apiKey is null)
        {
            return AeoCollectorHelpers.MissingApiKey(Engine, model, request.WebSearchEnabled);
        }

        var messages = new[]
        {
            new { role = "user", content = request.PromptText }
        };

        object payload = request.WebSearchEnabled
            ? new
            {
                model,
                max_tokens = DefaultMaxTokens,
                messages,
                tools = new object[]
                {
                    new { type = "web_search_20250305", name = "web_search" }
                }
            }
            : new
            {
                model,
                max_tokens = DefaultMaxTokens,
                messages
            };

        var (doc, error) = await AeoCollectorHelpers.PostJsonAsync(
            httpClientFactory,
            "aeo-claude",
            Endpoint,
            payload,
            Engine,
            model,
            request.WebSearchEnabled,
            headers =>
            {
                headers.Add("x-api-key", apiKey);
                headers.Add("anthropic-version", AnthropicVersion);
            },
            ct);

        if (error is not null || doc is null)
        {
            return error!;
        }

        using (doc)
        {
            return ParseResponse(doc.RootElement, model, request.WebSearchEnabled);
        }
    }

    private AeoCollectResponse ParseResponse(JsonElement root, string model, bool webSearchEnabled)
    {
        var answerBuilder = new StringBuilder();
        var citedUrls = new List<string>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                var blockType = block.TryGetProperty("type", out var t) ? t.GetString() : null;

                if (string.Equals(blockType, "text", StringComparison.Ordinal))
                {
                    if (block.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                    {
                        answerBuilder.Append(textProp.GetString());
                    }

                    if (block.TryGetProperty("citations", out var citations) && citations.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var citation in citations.EnumerateArray())
                        {
                            if (citation.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                            {
                                AeoCollectorHelpers.AddUniqueUrl(citedUrls, seenUrls, urlProp.GetString());
                            }
                        }
                    }
                }
                else if (string.Equals(blockType, "web_search_tool_result", StringComparison.Ordinal) &&
                         block.TryGetProperty("content", out var searchResults) &&
                         searchResults.ValueKind == JsonValueKind.Array)
                {
                    foreach (var resultItem in searchResults.EnumerateArray())
                    {
                        if (resultItem.TryGetProperty("url", out var urlProp) && urlProp.ValueKind == JsonValueKind.String)
                        {
                            AeoCollectorHelpers.AddUniqueUrl(citedUrls, seenUrls, urlProp.GetString());
                        }
                    }
                }
            }
        }

        return new AeoCollectResponse
        {
            Engine = Engine,
            Model = model,
            WebSearchEnabled = webSearchEnabled,
            RawAnswer = answerBuilder.ToString(),
            CitedUrls = citedUrls,
            Success = true
        };
    }
}
