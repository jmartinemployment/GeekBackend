using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.LinkedIn;

/// <summary>
/// One HTTP call to LinkedIn. Every versioned call carries <c>Linkedin-Version</c> and <c>X-Restli-Protocol-Version:
/// 2.0.0</c> (LinkedIn's versioning and Posts API pages: "All APIs require" both). The token travels in the Authorization
/// header and the client secret in a form body, never in an address. A failure is a failed Result carrying a
/// <see cref="SocialFailureCodes"/> value; its message names the HTTP status and, where LinkedIn gives them, its fixed
/// error word (<c>code</c>, such as <c>ACCESS_DENIED</c>) and number (<c>serviceErrorCode</c>). The text LinkedIn wrote beside
/// them is never shown or logged, because it can carry a person's name.
/// </summary>
public sealed partial class LinkedInClient
{
    /// <summary>The API version every call names (LinkedIn supports 202610 until 2027-10-15). Pinned so a change is a reviewed edit.</summary>
    public const string ApiVersion = "202610";

    /// <summary>LinkedIn's token endpoint (authorization-code flow, step 3).</summary>
    public static readonly Uri TokenEndpoint = new("https://www.linkedin.com/oauth/v2/accessToken");

    private const string UnknownAdvice = " It may have been applied: check LinkedIn before doing it again.";

    private readonly HttpClient _http;

    /// <param name="http">Points at https://api.linkedin.com/.</param>
    public LinkedInClient(HttpClient http) => _http = http;

    /// <summary>POSTs the form to the token endpoint. The answer is the token response's JSON.</summary>
    public async Task<Result<JsonElement>> TokenAsync(IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        return await ReadAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>GET <c>/rest/{pathAndQuery}</c> as the holder of <paramref name="token"/>.</summary>
    public async Task<Result<JsonElement>> GetAsync(string pathAndQuery, SocialToken token, CancellationToken ct)
    {
        using var request = Versioned(HttpMethod.Get, pathAndQuery, token);
        return await ReadAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// GET <c>/v2/userinfo</c>: whose profile <paramref name="token"/> is (Sign In with LinkedIn using OpenID Connect). It is
    /// not one of the versioned APIs, so it carries no version headers.
    /// </summary>
    public async Task<Result<JsonElement>> UserInfoAsync(SocialToken token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "v2/userinfo");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Reveal());
        return await ReadAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// POST that creates something people see (a post, a comment, a reaction). One attempt. LinkedIn answers with the new
    /// entity's id in the <c>x-restli-id</c> header (Posts and Comments APIs) or, where its page shows none, in the body's
    /// <c>id</c> (Reactions API: "the reaction id is in the response body"). Any answer that does not prove LinkedIn refused
    /// the call is outcome_unknown: a timeout, a connection that broke after the request left, a 5xx, or a success with
    /// no id.
    /// </summary>
    public async Task<Result<string>> CreateAsync(string path, string jsonBody, SocialToken token, CancellationToken ct)
    {
        using var request = Versioned(HttpMethod.Post, path, token);
        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return NeverLeft(ex)
                ? Result<string>.Failure("LinkedIn could not be reached.", SocialFailureCodes.PlatformUnavailable)
                : Result<string>.Failure("The connection to LinkedIn broke during the call." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<string>.Failure("LinkedIn did not answer in time." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                var id = response.Headers.TryGetValues("x-restli-id", out var values) ? values.FirstOrDefault() : null;
                if (string.IsNullOrWhiteSpace(id))
                    id = await BodyIdAsync(response, ct).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(id)
                    ? Result<string>.Failure(
                        $"LinkedIn answered HTTP {(int)response.StatusCode} and returned no id." + UnknownAdvice, SocialFailureCodes.OutcomeUnknown)
                    : Result<string>.Success(id.Trim());
            }

            var code = CodeFor(response.StatusCode);
            var described = Describe(response.StatusCode, await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return code == SocialFailureCodes.PlatformUnavailable
                ? Result<string>.Failure(described + UnknownAdvice, SocialFailureCodes.OutcomeUnknown)
                : Result<string>.Failure(described, code);
        }
    }

    /// <summary>
    /// POST an action that prepares or completes a media upload (<c>images?action=initializeUpload</c>,
    /// <c>videos?action=initializeUpload</c>, <c>videos?action=finalizeUpload</c>). Nothing people see is created by it, so
    /// any failure is a plain failure. Success carries the answer's JSON, or null when LinkedIn answered with no body
    /// (the finalize step's page documents only "200 OK").
    /// </summary>
    public async Task<Result<JsonElement?>> ActionAsync(string pathAndQuery, string jsonBody, SocialToken token, CancellationToken ct)
    {
        using var request = Versioned(HttpMethod.Post, pathAndQuery, token);
        request.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<JsonElement?>.Failure("LinkedIn could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<JsonElement?>.Failure("LinkedIn did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Result<JsonElement?>.Failure(Describe(response.StatusCode, body), CodeFor(response.StatusCode));

            if (string.IsNullOrWhiteSpace(body))
                return Result<JsonElement?>.Success(null);
            try
            {
                using var document = JsonDocument.Parse(body);
                return Result<JsonElement?>.Success(document.RootElement.Clone());
            }
            catch (JsonException)
            {
                return Result<JsonElement?>.Failure("LinkedIn answered with a body that is not JSON.", SocialFailureCodes.PlatformRejected);
            }
        }
    }

    /// <summary>The body's <c>id</c> string, or null when the body is empty, not JSON, or has none.</summary>
    private static async Task<string?> BodyIdAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body))
            return null;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    ? id.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static HttpRequestMessage Versioned(HttpMethod method, string pathAndQuery, SocialToken token)
    {
        var request = new HttpRequestMessage(method, $"rest/{pathAndQuery.TrimStart('/')}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Reveal());
        request.Headers.Add("Linkedin-Version", ApiVersion);
        request.Headers.Add("X-Restli-Protocol-Version", "2.0.0");
        return request;
    }

    private async Task<Result<JsonElement>> ReadAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<JsonElement>.Failure("LinkedIn could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<JsonElement>.Failure("LinkedIn did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            // A refusal is named by its status and whichever fixed words its body carries (Describe reads them, and says the
            // status alone when the body has none). Only a success has a body that must be read.
            if (!response.IsSuccessStatusCode)
                return Result<JsonElement>.Failure(Describe(response.StatusCode, body), CodeFor(response.StatusCode));

            try
            {
                using var document = JsonDocument.Parse(body);
                return Result<JsonElement>.Success(document.RootElement.Clone());
            }
            catch (JsonException)
            {
                return Result<JsonElement>.Failure(Unreadable(response, body), SocialFailureCodes.PlatformRejected);
            }
        }
    }

    /// <summary>
    /// A success whose body is not JSON, named by what it was: its status, and its media type and length, or that it was empty. Never
    /// its text, which can carry a person's name.
    /// </summary>
    private static string Unreadable(HttpResponseMessage response, string body) =>
        body.Length == 0
            ? $"LinkedIn answered HTTP {(int)response.StatusCode} with an empty body, not JSON."
            : $"LinkedIn answered HTTP {(int)response.StatusCode} with {body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)} characters of {response.Content.Headers.ContentType?.MediaType ?? "an unnamed type"}, not JSON.";

    /// <summary>The failure a status means. LinkedIn's Posts API lists 401 for a missing or bad token, 403 ACCESS_DENIED, 404, 429 and 5xx.</summary>
    public static string CodeFor(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => SocialFailureCodes.TokenInvalid,
        HttpStatusCode.Forbidden => SocialFailureCodes.Forbidden,
        HttpStatusCode.NotFound => SocialFailureCodes.NotFound,
        HttpStatusCode.TooManyRequests => SocialFailureCodes.RateLimited,
        >= HttpStatusCode.InternalServerError => SocialFailureCodes.PlatformUnavailable,
        _ => SocialFailureCodes.PlatformRejected,
    };

    /// <summary>
    /// The refusal in words: the HTTP status and whichever fixed words the body carries. The token endpoint answers an OAuth
    /// error (<c>invalid_request</c>); the API answers a <c>code</c> and a <c>serviceErrorCode</c>. Each is taken only when it
    /// is a plain word or a number, so nothing a person wrote can be among them.
    /// </summary>
    private static string Describe(HttpStatusCode status, string body)
    {
        var details = new List<string> { $"HTTP {(int)status}" };
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var root = document.RootElement;
                if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    && error.GetString() is { } oauth && OAuthErrorWord().IsMatch(oauth))
                    details.Add(oauth);
                if (root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                    && code.GetString() is { } word && ErrorWord().IsMatch(word))
                    details.Add(word);
                if (root.TryGetProperty("serviceErrorCode", out var number) && number.ValueKind == JsonValueKind.Number
                    && number.TryGetInt64(out var serviceErrorCode))
                    details.Add($"serviceErrorCode {serviceErrorCode.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
            }
        }
        catch (JsonException)
        {
            // A body that is not JSON carries no fixed word to name; the status alone is the answer.
        }

        return $"LinkedIn refused the call ({string.Join(", ", details)}).";
    }

    /// <summary>True when the request cannot have reached LinkedIn: the name did not resolve or no connection was made.</summary>
    private static bool NeverLeft(HttpRequestException ex) => ex.HttpRequestError is
        HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError
        or HttpRequestError.SecureConnectionError
        or HttpRequestError.ProxyTunnelError;

    [GeneratedRegex("^[a-z_]{1,64}$")]
    private static partial Regex OAuthErrorWord();

    [GeneratedRegex("^[A-Z0-9_]{1,64}$")]
    private static partial Regex ErrorWord();
}
