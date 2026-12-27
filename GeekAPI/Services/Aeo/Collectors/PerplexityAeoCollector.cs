using System.Net.Http.Headers;
using System.Text.Json;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.Extensions.Configuration;

namespace GeekAPI.Services.Aeo.Collectors;

/// <summary>Collects search-grounded answers from Perplexity's Chat Completions API.</summary>
public sealed class PerplexityAeoCollector(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : IAeoEngineCollector
{
    private const string Endpoint = "https://api.perplexity.ai/chat/completions";
    private const string DefaultModel = "sonar";

    public string Engine => "perplexity";

    public async Task<AeoCollectResponse> CollectAsync(AeoCollectRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var model = AeoCollectorHelpers.ResolveModel(request.Model, configuration, "AeoProviders:Perplexity:Model", DefaultModel);
        var apiKey = AeoCollectorHelpers.ResolveApiKey(configuration, "AeoProviders:Perplexity:ApiKey", "PERPLEXITY_API_KEY");
        if (apiKey is null)
        {
            return AeoCollectorHelpers.MissingApiKey(Engine, model, request.WebSearchEnabled);
        }

        var payload = new
        {
            model,
            messages = new[]
            {
                new { role = "user", content = request.PromptText }
            }
        };

        var (doc, error) = await AeoCollectorHelpers.PostJsonAsync(
            httpClientFactory,
            "aeo-perplexity",
            Endpoint,
            payload,
            Engine,
            model,
            request.WebSearchEnabled,
            headers => headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey),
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
        var rawAnswer = string.Empty;
        if (root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array &&
            choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("message", out var message) &&
            message.TryGetProperty("content", out var contentProp) &&
            contentProp.ValueKind == JsonValueKind.String)
        {
            rawAnswer = contentProp.GetString() ?? string.Empty;
        }

        var citedUrls = new List<string>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("citations", out var citations) && citations.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in citations.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    AeoCollectorHelpers.AddUniqueUrl(citedUrls, seenUrls, item.GetString());
                }
            }
        }

        return new AeoCollectResponse
        {
            Engine = Engine,
            Model = model,
            WebSearchEnabled = webSearchEnabled,
            RawAnswer = rawAnswer,
            CitedUrls = citedUrls,
            Success = true
        };
    }
}
