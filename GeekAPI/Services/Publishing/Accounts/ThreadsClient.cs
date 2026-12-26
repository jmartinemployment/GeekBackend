using System.Net;
using System.Text.Json;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Meta Threads API app credentials, read once from the environment at start:
/// <c>PUBLISHING_THREADS_APP_ID</c> and <c>PUBLISHING_THREADS_APP_SECRET</c>. Both unset leaves Threads
/// marked not_configured without blocking startup; setting only one stops the start.
/// </summary>
public sealed record ThreadsOptions(string? AppId, string? AppSecret)
{
    public const string AppIdVariable = "PUBLISHING_THREADS_APP_ID";
    public const string AppSecretVariable = "PUBLISHING_THREADS_APP_SECRET";

    public static ThreadsOptions From(Func<string, string?> readEnvironment)
    {
        var id = Clean(readEnvironment(AppIdVariable));
        var secret = Clean(readEnvironment(AppSecretVariable));
        return new ThreadsOptions(id, secret);
    }

    public string? Missing()
    {
        var names = new List<string>();
        if (AppId is null) names.Add(AppIdVariable);
        if (AppSecret is null) names.Add(AppSecretVariable);
        return names.Count == 0
            ? null
            : $"Threads is not set up for connecting accounts: {string.Join(" and ", names)} {(names.Count == 1 ? "is" : "are")} not set on GeekAPI.";
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// HTTP client for Meta's Threads Graph API (<c>graph.threads.net</c>): OAuth token exchange, 60-day token refresh,
/// profile reads, media container creation, status checks, and publishing. Refuses any host other than
/// <c>graph.threads.net</c>, and never includes tokens or secrets in failure messages.
/// </summary>
public sealed class ThreadsClient(HttpClient http)
{
    public const string GraphHost = "graph.threads.net";
    public const string ApiVersion = "v1.0";

    private const string UnknownAdvice = " It may have been posted: check Threads before scheduling it again.";

    public static Uri Address(string pathAndQuery) => new($"https://{GraphHost}/{pathAndQuery.TrimStart('/')}");

    public static Uri Versioned(string pathAndQuery) => Address($"{ApiVersion}/{pathAndQuery.TrimStart('/')}");

    public async Task<Result<JsonElement>> GetAsync(Uri address, CancellationToken ct)
    {
        if (!IsOwnAddress(address))
            return Result<JsonElement>.Failure("That is not an address of Meta's Threads API.", SocialFailureCodes.InvalidRequest);

        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<JsonElement>.Failure("Threads could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<JsonElement>.Failure("Threads did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var (described, code) = ParseError(response.StatusCode, body);
                return Result<JsonElement>.Failure(described, code);
            }

            return ParseJson(body);
        }
    }

    /// <summary>
    /// Form-encoded POST to <c>graph.threads.net</c>. When <paramref name="outcomeMayBeUnknown"/> is true
    /// (for <c>threads_publish</c>), transport drops after send and 5xx answers report <see cref="SocialFailureCodes.OutcomeUnknown"/>.
    /// </summary>
    public async Task<Result<JsonElement>> PostFormAsync(
        Uri address,
        IReadOnlyList<KeyValuePair<string, string>> form,
        bool outcomeMayBeUnknown,
        CancellationToken ct)
    {
        if (!IsOwnAddress(address))
            return Result<JsonElement>.Failure("That is not an address of Meta's Threads API.", SocialFailureCodes.InvalidRequest);

        using var request = new HttpRequestMessage(HttpMethod.Post, address)
        {
            Content = new FormUrlEncodedContent(form),
        };

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            if (!outcomeMayBeUnknown || NeverLeft(ex))
                return Result<JsonElement>.Failure("Threads could not be reached.", SocialFailureCodes.PlatformUnavailable);
            return Result<JsonElement>.Failure("The connection to Threads broke during the call." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return outcomeMayBeUnknown
                ? Result<JsonElement>.Failure("Threads did not answer in time." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown)
                : Result<JsonElement>.Failure("Threads did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (outcomeMayBeUnknown && (int)response.StatusCode >= 500)
                {
                    return Result<JsonElement>.Failure(
                        $"Threads answered HTTP {(int)response.StatusCode}.{UnknownAdvice}",
                        SocialFailureCodes.OutcomeUnknown);
                }

                var (described, code) = ParseError(response.StatusCode, body);
                return Result<JsonElement>.Failure(described, code);
            }

            return ParseJson(body);
        }
    }

    private static bool IsOwnAddress(Uri address) =>
        address.IsAbsoluteUri
        && address.Scheme == Uri.UriSchemeHttps
        && string.Equals(address.Host, GraphHost, StringComparison.OrdinalIgnoreCase);

    private static bool NeverLeft(HttpRequestException ex) =>
        ex.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError
            or HttpRequestError.ProxyTunnelError;

    private static Result<JsonElement> ParseJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return Result<JsonElement>.Failure("Threads answered an empty body.", SocialFailureCodes.PlatformUnavailable);
        try
        {
            using var doc = JsonDocument.Parse(body);
            return Result<JsonElement>.Success(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Result<JsonElement>.Failure("Threads answered a body that did not parse.", SocialFailureCodes.PlatformUnavailable);
        }
    }

    private static (string Message, string Code) ParseError(HttpStatusCode status, string body)
    {
        int? graphCode = null;
        string? graphType = null;
        string? graphMessage = null;

        if (!string.IsNullOrWhiteSpace(body))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object)
                    {
                        if (err.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var ci))
                            graphCode = ci;
                        if (err.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String)
                            graphType = t.GetString();
                        if (err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                            graphMessage = m.GetString();
                    }
                    else if (doc.RootElement.TryGetProperty("error_message", out var em) && em.ValueKind == JsonValueKind.String)
                    {
                        graphMessage = em.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore non-JSON error bodies.
            }
        }

        var failureCode = graphCode switch
        {
            190 => SocialFailureCodes.TokenInvalid,
            10 or 200 => SocialFailureCodes.Forbidden,
            4 or 17 or 32 or 613 => SocialFailureCodes.RateLimited,
            _ => status switch
            {
                HttpStatusCode.Unauthorized => SocialFailureCodes.TokenInvalid,
                HttpStatusCode.Forbidden => SocialFailureCodes.Forbidden,
                HttpStatusCode.TooManyRequests => SocialFailureCodes.RateLimited,
                >= HttpStatusCode.InternalServerError => SocialFailureCodes.PlatformUnavailable,
                _ => SocialFailureCodes.InvalidRequest,
            },
        };

        var detail = string.Join(", ", new[]
        {
            $"HTTP {(int)status}",
            graphType,
            graphCode is { } gc ? $"code {gc}" : null,
        }.Where(part => !string.IsNullOrWhiteSpace(part)));

        var cleanMessage = string.IsNullOrWhiteSpace(graphMessage)
            ? $"Threads refused the call ({detail})."
            : $"Threads refused the call ({detail}): {graphMessage.Trim()}";
        if (cleanMessage.Length > 320) cleanMessage = cleanMessage[..320];

        return (cleanMessage, failureCode);
    }
}
