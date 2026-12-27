using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.Extensions.Configuration;

namespace GeekAPI.Services.Aeo.Collectors;

/// <summary>Collects Google-Search-grounded answers from the Gemini GenerateContent API.</summary>
public sealed class GeminiAeoCollector(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : IAeoEngineCollector
{
    private const string DefaultModel = "gemini-2.5-flash";

    public string Engine => "gemini";

    public async Task<AeoCollectResponse> CollectAsync(AeoCollectRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var model = AeoCollectorHelpers.ResolveModel(request.Model, configuration, "AeoProviders:Gemini:Model", DefaultModel);
        var apiKey = AeoCollectorHelpers.ResolveApiKey(configuration, "AeoProviders:Gemini:ApiKey", "GEMINI_API_KEY");
        if (apiKey is null)
        {
            return AeoCollectorHelpers.MissingApiKey(Engine, model, request.WebSearchEnabled);
        }

        var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(model)}:generateContent";
        var contents = new[]
        {
            new
            {
                parts = new[] { new { text = request.PromptText } }
            }
        };

        object payload = request.WebSearchEnabled
            ? new
            {
                contents,
                tools = new object[] { new { google_search = new { } } }
            }
            : new
            {
                contents
            };

        var (doc, error) = await AeoCollectorHelpers.PostJsonAsync(
            httpClientFactory,
            "aeo-gemini",
            endpoint,
            payload,
            Engine,
            model,
            request.WebSearchEnabled,
            headers => headers.Add("x-goog-api-key", apiKey),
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

        if (root.TryGetProperty("candidates", out var candidates) &&
            candidates.ValueKind == JsonValueKind.Array &&
            candidates.GetArrayLength() > 0)
        {
            var first = candidates[0];

            if (first.TryGetProperty("content", out var content) &&
                content.TryGetProperty("parts", out var parts) &&
                parts.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in parts.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                    {
                        answerBuilder.Append(textProp.GetString());
                    }
                }
            }

            if (first.TryGetProperty("groundingMetadata", out var grounding) &&
                grounding.TryGetProperty("groundingChunks", out var chunks) &&
                chunks.ValueKind == JsonValueKind.Array)
            {
                foreach (var chunk in chunks.EnumerateArray())
                {
                    if (chunk.TryGetProperty("web", out var web) &&
                        web.TryGetProperty("uri", out var uriProp) &&
                        uriProp.ValueKind == JsonValueKind.String)
                    {
                        AeoCollectorHelpers.AddUniqueUrl(citedUrls, seenUrls, uriProp.GetString());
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
