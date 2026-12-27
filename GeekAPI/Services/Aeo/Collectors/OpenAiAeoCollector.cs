using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.Extensions.Configuration;

namespace GeekAPI.Services.Aeo.Collectors;

/// <summary>Collects web-search-grounded answers from OpenAI's Responses API.</summary>
public sealed class OpenAiAeoCollector(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration) : IAeoEngineCollector
{
    private const string Endpoint = "https://api.openai.com/v1/responses";
    private const string DefaultModel = "gpt-4.1-mini";

    public string Engine => "openai";

    public async Task<AeoCollectResponse> CollectAsync(AeoCollectRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var model = AeoCollectorHelpers.ResolveModel(request.Model, configuration, "AeoProviders:OpenAI:Model", DefaultModel);
        var apiKey = AeoCollectorHelpers.ResolveApiKey(configuration, "AeoProviders:OpenAI:ApiKey", "OPENAI_API_KEY");
        if (apiKey is null)
        {
            return AeoCollectorHelpers.MissingApiKey(Engine, model, request.WebSearchEnabled);
        }

        object payload = request.WebSearchEnabled
            ? new
            {
                model,
                input = request.PromptText,
                tools = new object[] { new { type = "web_search" } }
            }
            : new
            {
                model,
                input = request.PromptText
            };

        var (doc, error) = await AeoCollectorHelpers.PostJsonAsync(
            httpClientFactory,
            "aeo-openai",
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
        var answerBuilder = new StringBuilder();
        var citedUrls = new List<string>();
        var seenUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in output.EnumerateArray())
            {
                if (!item.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var part in content.EnumerateArray())
                {
                    if (part.TryGetProperty("text", out var textProp) && textProp.ValueKind == JsonValueKind.String)
                    {
                        answerBuilder.Append(textProp.GetString());
                    }

                    if (!part.TryGetProperty("annotations", out var annotations) || annotations.ValueKind != JsonValueKind.Array)
                    {
                        continue;
                    }

                    foreach (var annotation in annotations.EnumerateArray())
                    {
                        var type = annotation.TryGetProperty("type", out var t) ? t.GetString() : null;
                        if (string.Equals(type, "url_citation", StringComparison.Ordinal) &&
                            annotation.TryGetProperty("url", out var urlProp) &&
                            urlProp.ValueKind == JsonValueKind.String)
                        {
                            AeoCollectorHelpers.AddUniqueUrl(citedUrls, seenUrls, urlProp.GetString());
                        }
                    }
                }
            }
        }

        if (answerBuilder.Length == 0 &&
            root.TryGetProperty("output_text", out var outputText) &&
            outputText.ValueKind == JsonValueKind.String)
        {
            answerBuilder.Append(outputText.GetString());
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
