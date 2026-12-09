using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Accounts;

/// <summary>
/// One HTTP call to Google's Business Profile APIs: the Account Management API (the accounts a login owns or manages), the Business
/// Information API (an account's locations) and the v4 API that makes a location's local posts. Each address is one of those three
/// hosts; anything else is refused before it is sent. The access token travels in the Authorization header, never in an address. A
/// failure is a failed Result carrying a <see cref="SocialFailureCodes"/> value; its message names the HTTP status and, where Google
/// gives one, its fixed word (an <c>ErrorInfo</c> reason such as <c>SERVICE_DISABLED</c>, or the status such as
/// <c>RESOURCE_EXHAUSTED</c>), and never the text Google wrote beside it. The sign-in itself (code exchange, renewal, revoke) is
/// <see cref="Social.YouTube.YouTubeClient"/>'s, because it is the same Google OAuth client and the same endpoints.
/// </summary>
public sealed partial class GoogleBusinessClient(HttpClient http)
{
    public const string AccountManagementHost = "mybusinessaccountmanagement.googleapis.com";
    public const string BusinessInformationHost = "mybusinessbusinessinformation.googleapis.com";
    public const string LocalPostsHost = "mybusiness.googleapis.com";

    private static readonly string[] Hosts = [AccountManagementHost, BusinessInformationHost, LocalPostsHost];

    private const string UnknownAdvice = " It may have been posted: check the Business Profile before scheduling it again.";

    /// <summary>The words that mean the project cannot call these APIs at all: an API not enabled, or a project Google has not approved.</summary>
    public static readonly IReadOnlyList<string> ProjectWords = ["SERVICE_DISABLED", "accessNotConfigured", "API_DISABLED"];

    public static Uri Address(string host, string pathAndQuery) => new($"https://{host}/{pathAndQuery.TrimStart('/')}");

    /// <summary>GET <paramref name="address"/> as the holder of <paramref name="token"/>.</summary>
    public async Task<Result<JsonElement>> GetAsync(Uri address, SocialToken token, CancellationToken ct)
    {
        if (!IsOwnAddress(address))
            return Result<JsonElement>.Failure("That is not an address of Google's Business Profile APIs.", SocialFailureCodes.InvalidRequest);

        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Reveal());

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<JsonElement>.Failure("Google could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<JsonElement>.Failure("Google did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var (described, word) = Refusal(response, body);
                return Result<JsonElement>.Failure(described, CodeFor(response.StatusCode, word));
            }

            return Json(response, body);
        }
    }

    /// <summary>
    /// POST that makes something people see (a local post). One attempt. Any answer that does not prove Google refused the call is
    /// outcome_unknown: a timeout, a connection that broke after the request left, or a 5xx.
    /// </summary>
    public async Task<Result<JsonElement>> CreateAsync(Uri address, string jsonBody, SocialToken token, CancellationToken ct)
    {
        if (!IsOwnAddress(address))
            return Result<JsonElement>.Failure("That is not an address of Google's Business Profile APIs.", SocialFailureCodes.InvalidRequest);

        using var request = new HttpRequestMessage(HttpMethod.Post, address) { Content = new StringContent(jsonBody, Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Reveal());

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return NeverLeft(ex)
                ? Result<JsonElement>.Failure("Google could not be reached.", SocialFailureCodes.PlatformUnavailable)
                : Result<JsonElement>.Failure("The connection to Google broke during the call." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<JsonElement>.Failure("Google did not answer in time." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var (described, word) = Refusal(response, body);
                var code = CodeFor(response.StatusCode, word);
                return code == SocialFailureCodes.PlatformUnavailable
                    ? Result<JsonElement>.Failure(described + UnknownAdvice, SocialFailureCodes.OutcomeUnknown)
                    : Result<JsonElement>.Failure(described, code);
            }

            var answer = Json(response, body);
            return answer.IsSuccess
                ? answer
                : Result<JsonElement>.Failure(answer.Error + UnknownAdvice, SocialFailureCodes.OutcomeUnknown);
        }
    }

    /// <summary>
    /// The failure a status means, with the words that change it: an API the project has not enabled (not_configured, the operator's to
    /// fix and never a reason to connect again), a quota (rate_limited: before Google approves Business Profile API access the project's
    /// quota is 0, so every call is refused this way), and otherwise the status.
    /// </summary>
    public static string CodeFor(HttpStatusCode status, string? word = null) => word switch
    {
        _ when word is not null && ProjectWords.Contains(word) => SocialFailureCodes.NotConfigured,
        "RESOURCE_EXHAUSTED" or "RATE_LIMIT_EXCEEDED" or "rateLimitExceeded" => SocialFailureCodes.RateLimited,
        _ => status switch
        {
            HttpStatusCode.Unauthorized => SocialFailureCodes.TokenInvalid,
            HttpStatusCode.Forbidden => SocialFailureCodes.Forbidden,
            HttpStatusCode.NotFound => SocialFailureCodes.NotFound,
            HttpStatusCode.TooManyRequests => SocialFailureCodes.RateLimited,
            >= HttpStatusCode.InternalServerError => SocialFailureCodes.PlatformUnavailable,
            _ => SocialFailureCodes.PlatformRejected,
        },
    };

    /// <summary>
    /// The fixed word in a Google API error, or null: the <c>ErrorInfo</c> detail's <c>reason</c> when there is one, otherwise the
    /// error's <c>status</c>, otherwise the older <c>errors[0].reason</c>. Only a plain word is read; a person's text never is.
    /// </summary>
    internal static string? ErrorWord(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
            return null;

        if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
        {
            foreach (var detail in details.EnumerateArray())
            {
                if (detail.ValueKind == JsonValueKind.Object
                    && detail.TryGetProperty("@type", out var type) && type.ValueKind == JsonValueKind.String
                    && type.GetString()!.EndsWith("google.rpc.ErrorInfo", StringComparison.Ordinal)
                    && detail.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                    && reason.GetString() is { } word && Word().IsMatch(word))
                    return word;
            }
        }

        if (error.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
            && status.GetString() is { } statusWord && Word().IsMatch(statusWord))
            return statusWord;

        if (error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
            && errors[0].ValueKind == JsonValueKind.Object
            && errors[0].TryGetProperty("reason", out var legacy) && legacy.ValueKind == JsonValueKind.String
            && legacy.GetString() is { } legacyWord && Word().IsMatch(legacyWord))
            return legacyWord;

        return null;
    }

    private static bool IsOwnAddress(Uri address) =>
        address.IsAbsoluteUri && address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0 && address.IsDefaultPort
        && Hosts.Contains(address.Host, StringComparer.Ordinal);

    private static Result<JsonElement> Json(HttpResponseMessage response, string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.Length == 0 ? "{}" : body);
            return Result<JsonElement>.Success(document.RootElement.Clone());
        }
        catch (JsonException)
        {
            return Result<JsonElement>.Failure(
                $"Google answered HTTP {(int)response.StatusCode} with {AnswerOf(response, body)}, not JSON.", SocialFailureCodes.PlatformRejected);
        }
    }

    private static (string Described, string? Word) Refusal(HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        try
        {
            using var document = JsonDocument.Parse(body);
            var word = ErrorWord(document.RootElement);
            return (word is null ? $"Google refused the call (HTTP {status})." : $"Google refused the call (HTTP {status}, {word}).", word);
        }
        catch (JsonException)
        {
            return ($"Google refused the call (HTTP {status}) with {AnswerOf(response, body)}, not JSON.", null);
        }
    }

    private static string AnswerOf(HttpResponseMessage response, string body) =>
        body.Length == 0
            ? "an empty body"
            : $"{body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)} characters of {response.Content.Headers.ContentType?.MediaType ?? "an unnamed type"}";

    private static bool NeverLeft(HttpRequestException ex) => ex.HttpRequestError is
        HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError
        or HttpRequestError.SecureConnectionError
        or HttpRequestError.ProxyTunnelError;

    [GeneratedRegex("^[A-Za-z_]{1,64}$")]
    private static partial Regex Word();
}
