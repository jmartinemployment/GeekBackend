using System.Net;
using System.Text.Json;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// Meta Instagram API with Instagram Login credentials, read once from the environment at start:
/// <c>PUBLISHING_INSTAGRAM_APP_ID</c> and <c>PUBLISHING_INSTAGRAM_APP_SECRET</c>. Connects Instagram Creator
/// and Business accounts directly without requiring a linked Facebook Page. Both unset leaves direct Instagram
/// login marked not_configured without blocking startup; setting only one stops the start.
/// </summary>
public sealed record InstagramDirectOptions(string? AppId, string? AppSecret)
{
    public const string AppIdVariable = "PUBLISHING_INSTAGRAM_APP_ID";
    public const string AppSecretVariable = "PUBLISHING_INSTAGRAM_APP_SECRET";

    public static InstagramDirectOptions From(Func<string, string?> readEnvironment)
    {
        var id = Clean(readEnvironment(AppIdVariable));
        var secret = Clean(readEnvironment(AppSecretVariable));
        return new InstagramDirectOptions(id, secret);
    }

    public string? Missing()
    {
        var names = new List<string>();
        if (AppId is null) names.Add(AppIdVariable);
        if (AppSecret is null) names.Add(AppSecretVariable);
        return names.Count == 0
            ? null
            : $"Instagram direct login is not set up for connecting accounts: {string.Join(" and ", names)} {(names.Count == 1 ? "is" : "are")} not set on GeekAPI.";
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// HTTP client for Meta's Instagram API with Instagram Login (<c>api.instagram.com</c> for code exchange and
/// <c>graph.instagram.com</c> for long-lived token exchange/refresh, profile reads, media container creation,
/// status checks, and publishing). Refuses any other host and never includes tokens or secrets in errors.
/// </summary>
public sealed class InstagramDirectClient(HttpClient http)
{
    public const string ApiHost = "api.instagram.com";
    public const string GraphHost = "graph.instagram.com";
    public const string ApiVersion = "v21.0";

    private const string UnknownAdvice = " It may have been posted: check Instagram before scheduling it again.";

    public static Uri ApiAddress(string pathAndQuery) => new($"https://{ApiHost}/{pathAndQuery.TrimStart('/')}");

    public static Uri GraphAddress(string pathAndQuery) => new($"https://{GraphHost}/{pathAndQuery.TrimStart('/')}");

    public static Uri Versioned(string pathAndQuery) => GraphAddress($"{ApiVersion}/{pathAndQuery.TrimStart('/')}");

    public async Task<Result<JsonElement>> GetAsync(Uri address, CancellationToken ct)
    {
        if (!IsOwnAddress(address))
            return Result<JsonElement>.Failure("That is not an address of Meta's Instagram API.", SocialFailureCodes.InvalidRequest);

        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<JsonElement>.Failure("Instagram could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<JsonElement>.Failure("Instagram did not answer in time.", SocialFailureCodes.PlatformUnavailable);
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
    /// Form-encoded POST to <c>api.instagram.com</c> or <c>graph.instagram.com</c>. When <paramref name="outcomeMayBeUnknown"/>
    /// is true (for <c>media_publish</c>), transport drops after send and 5xx answers report <see cref="SocialFailureCodes.OutcomeUnknown"/>.
    /// </summary>
    public async Task<Result<JsonElement>> PostFormAsync(
        Uri address,
        IReadOnlyList<KeyValuePair<string, string>> form,
        bool outcomeMayBeUnknown,
        CancellationToken ct)
    {
        if (!IsOwnAddress(address))
            return Result<JsonElement>.Failure("That is not an address of Meta's Instagram API.", SocialFailureCodes.InvalidRequest);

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
                return Result<JsonElement>.Failure("Instagram could not be reached.", SocialFailureCodes.PlatformUnavailable);
            return Result<JsonElement>.Failure("The connection to Instagram broke during the call." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return outcomeMayBeUnknown
                ? Result<JsonElement>.Failure("Instagram did not answer in time." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown)
                : Result<JsonElement>.Failure("Instagram did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                if (outcomeMayBeUnknown && (int)response.StatusCode >= 500)
                {
                    return Result<JsonElement>.Failure(
                        $"Instagram answered HTTP {(int)response.StatusCode}.{UnknownAdvice}",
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
        && (string.Equals(address.Host, GraphHost, StringComparison.OrdinalIgnoreCase)
            || string.Equals(address.Host, ApiHost, StringComparison.OrdinalIgnoreCase));

    private static bool NeverLeft(HttpRequestException ex) =>
        ex.HttpRequestError is HttpRequestError.NameResolutionError
            or HttpRequestError.ConnectionError
            or HttpRequestError.SecureConnectionError
            or HttpRequestError.ProxyTunnelError;

    private static Result<JsonElement> ParseJson(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return Result<JsonElement>.Failure("Instagram answered an empty body.", SocialFailureCodes.PlatformUnavailable);
        try
        {
            using var doc = JsonDocument.Parse(body);
            return Result<JsonElement>.Success(doc.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Result<JsonElement>.Failure("Instagram answered a body that did not parse.", SocialFailureCodes.PlatformUnavailable);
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
                        if (doc.RootElement.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var ci))
                            graphCode = ci;
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore unparseable error payloads.
            }
        }

        var failureCode = status switch
        {
            HttpStatusCode.Unauthorized => SocialFailureCodes.TokenInvalid,
            HttpStatusCode.Forbidden => SocialFailureCodes.Forbidden,
            HttpStatusCode.TooManyRequests => SocialFailureCodes.RateLimited,
            _ when graphCode is 190 => SocialFailureCodes.TokenInvalid,
            _ when graphCode is 10 or 200 => SocialFailureCodes.Forbidden,
            _ when graphCode is 4 or 17 or 32 or 613 => SocialFailureCodes.RateLimited,
            _ when (int)status >= 500 => SocialFailureCodes.PlatformUnavailable,
            _ => SocialFailureCodes.PlatformRejected,
        };

        var detail = string.IsNullOrWhiteSpace(graphMessage) ? null : graphMessage.Trim();
        var summary = detail is not null
            ? $"Instagram refused the call (HTTP {(int)status}{(graphCode is not null ? $", code {graphCode}" : "")}{(graphType is not null ? $", {graphType}" : "")}): {detail}"
            : $"Instagram refused the call (HTTP {(int)status}).";

        return (summary, failureCode);
    }
}
