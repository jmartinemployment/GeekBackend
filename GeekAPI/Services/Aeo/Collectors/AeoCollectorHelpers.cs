using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GeekApplication.Models.Aeo;
using Microsoft.Extensions.Configuration;

namespace GeekAPI.Services.Aeo.Collectors;

internal static class AeoCollectorHelpers
{
    private const int MaxErrorSnippetLength = 500;

    public static string? ResolveApiKey(IConfiguration configuration, string primaryKey, string fallbackEnvKey)
    {
        var primary = configuration[primaryKey];
        if (!string.IsNullOrWhiteSpace(primary))
        {
            return primary.Trim();
        }

        var fallback = configuration[fallbackEnvKey];
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback.Trim();
    }

    public static string ResolveModel(string? requestModel, IConfiguration configuration, string configKey, string defaultModel)
    {
        if (!string.IsNullOrWhiteSpace(requestModel))
        {
            return requestModel.Trim();
        }

        var configured = configuration[configKey];
        return string.IsNullOrWhiteSpace(configured) ? defaultModel : configured.Trim();
    }

    public static AeoCollectResponse MissingApiKey(string engine, string model, bool webSearchEnabled) =>
        Failure(engine, model, webSearchEnabled, "missing_api_key", $"Provider '{engine}' API key is not configured.");

    public static AeoCollectResponse Failure(
        string engine,
        string model,
        bool webSearchEnabled,
        string errorCode,
        string errorMessage) =>
        new()
        {
            Engine = engine,
            Model = model,
            WebSearchEnabled = webSearchEnabled,
            Success = false,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage
        };

    public static void AddUniqueUrl(List<string> urls, HashSet<string> seen, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        var trimmed = candidate.Trim();
        if (seen.Add(trimmed))
        {
            urls.Add(trimmed);
        }
    }

    public static async Task<(JsonDocument? Document, AeoCollectResponse? Error)> PostJsonAsync(
        IHttpClientFactory httpClientFactory,
        string clientName,
        string endpoint,
        object payload,
        string engine,
        string model,
        bool webSearchEnabled,
        Action<HttpRequestHeaders> configureHeaders,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        configureHeaders(request.Headers);
        request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        try
        {
            var client = httpClientFactory.CreateClient(clientName);
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);

            if (!response.IsSuccessStatusCode)
            {
                var statusCode = (int)response.StatusCode;
                var snippet = body.Length > MaxErrorSnippetLength ? body[..MaxErrorSnippetLength] : body;
                return (null, Failure(
                    engine,
                    model,
                    webSearchEnabled,
                    $"http_{statusCode}",
                    $"Provider '{engine}' returned HTTP {statusCode}: {snippet}"));
            }

            if (string.IsNullOrWhiteSpace(body))
            {
                return (null, Failure(
                    engine,
                    model,
                    webSearchEnabled,
                    "empty_response",
                    $"Provider '{engine}' returned an empty response body."));
            }

            return (JsonDocument.Parse(body), null);
        }
        catch (HttpRequestException ex)
        {
            return (null, Failure(engine, model, webSearchEnabled, "http_request_error", ex.Message));
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            return (null, Failure(engine, model, webSearchEnabled, "timeout", ex.Message));
        }
        catch (JsonException ex)
        {
            return (null, Failure(engine, model, webSearchEnabled, "invalid_json", ex.Message));
        }
    }
}
