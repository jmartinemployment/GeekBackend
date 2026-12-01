using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.YouTube;

/// <summary>
/// One HTTP call to Google: the OAuth token endpoint, or a YouTube Data API v3 read. The access token travels in the
/// Authorization header and the client secret and refresh token in a form body, never in an address. A failure is a
/// failed Result carrying a <see cref="SocialFailureCodes"/> value; its message names the HTTP status and, where Google
/// gives one, a fixed error word (an OAuth error such as <c>invalid_grant</c>, or a Data API reason such as
/// <c>quotaExceeded</c>), and never the text Google wrote beside it.
/// </summary>
public sealed partial class YouTubeClient
{
    /// <summary>Google's token endpoint, for the code exchange and for trading a refresh token for an access token.</summary>
    public static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");

    private readonly HttpClient _http;

    /// <param name="http">Points at https://www.googleapis.com/.</param>
    public YouTubeClient(HttpClient http) => _http = http;

    /// <summary>
    /// POSTs the form to the token endpoint. The answer is the token response's JSON. Google answers
    /// <c>invalid_grant</c> when a refresh token "may have expired or has been invalidated" and says to "Authenticate the
    /// user again", so that word is token_invalid: the channel must be reconnected.
    /// </summary>
    public async Task<Result<JsonElement>> TokenAsync(IEnumerable<KeyValuePair<string, string>> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent(form) };
        return await ReadAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>Google's revocation endpoint. A 200 means the token is revoked; Google's guide gives 400 for an error.</summary>
    public static readonly Uri RevokeEndpoint = new("https://oauth2.googleapis.com/revoke");

    /// <summary>POSTs <c>token</c> in a form body to the revocation endpoint. Google's answer to a revocation carries no body to read.</summary>
    public async Task<Result<bool>> RevokeAsync(SocialToken token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, RevokeEndpoint)
        {
            Content = new FormUrlEncodedContent(new[] { new KeyValuePair<string, string>("token", token.Reveal()) }),
        };

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<bool>.Failure("Google could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<bool>.Failure("Google did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return Result<bool>.Success(true);

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            string? word = null;
            try
            {
                using var document = JsonDocument.Parse(body);
                word = ErrorWord(document.RootElement);
            }
            catch (JsonException)
            {
            }

            var described = word is null
                ? $"Google refused the call (HTTP {(int)response.StatusCode})."
                : $"Google refused the call (HTTP {(int)response.StatusCode}, {word}).";
            return Result<bool>.Failure(described, CodeFor(response.StatusCode, word));
        }
    }

    /// <summary>GET <c>/youtube/v3/{pathAndQuery}</c> with <paramref name="accessToken"/>.</summary>
    public async Task<Result<JsonElement>> GetAsync(string pathAndQuery, SocialToken accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"youtube/v3/{pathAndQuery.TrimStart('/')}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Reveal());
        return await ReadAsync(request, ct).ConfigureAwait(false);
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
            return Result<JsonElement>.Failure("Google could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<JsonElement>.Failure("Google did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonElement root = default;
            var parsed = false;
            try
            {
                using var document = JsonDocument.Parse(body);
                root = document.RootElement.Clone();
                parsed = true;
            }
            catch (JsonException)
            {
            }

            if (response.IsSuccessStatusCode)
            {
                return parsed
                    ? Result<JsonElement>.Success(root)
                    : Result<JsonElement>.Failure("Google answered with a body that is not JSON.", SocialFailureCodes.PlatformRejected);
            }

            var word = parsed ? ErrorWord(root) : null;
            var described = word is null
                ? $"Google refused the call (HTTP {(int)response.StatusCode})."
                : $"Google refused the call (HTTP {(int)response.StatusCode}, {word}).";
            return Result<JsonElement>.Failure(described, CodeFor(response.StatusCode, word));
        }
    }

    /// <summary>
    /// The failure a status means, with the words that change it: <c>invalid_grant</c> (the grant is gone; reconnect),
    /// <c>invalid_client</c> and <c>unauthorized_client</c> (GeekSocial's own client id or secret is wrong: the operator's to
    /// fix, and never a reason to ask anyone to reconnect a channel), and <c>quotaExceeded</c> (a 403 on YouTube's errors page: "you have exceeded your quota", which is the project's
    /// daily quota and not the channel's permission).
    /// </summary>
    public static string CodeFor(HttpStatusCode status, string? word = null) => word switch
    {
        "invalid_grant" => SocialFailureCodes.TokenInvalid,
        "invalid_client" or "unauthorized_client" => SocialFailureCodes.NotConfigured,
        "quotaExceeded" => SocialFailureCodes.RateLimited,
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
    /// The fixed error word in Google's answer, or null. The token endpoint answers <c>{"error": "invalid_grant", ...}</c>;
    /// a Data API error carries its reason in <c>error.errors[0].reason</c>. YouTube's errors page lists the reasons but
    /// not the envelope, so the reason is read only where it is present and is a plain word; a person's text never is.
    /// </summary>
    private static string? ErrorWord(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("error", out var error))
            return null;

        if (error.ValueKind == JsonValueKind.String)
            return error.GetString() is { } oauth && OAuthErrorWord().IsMatch(oauth) ? oauth : null;

        if (error.ValueKind == JsonValueKind.Object
            && error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
            && errors[0].ValueKind == JsonValueKind.Object
            && errors[0].TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
            && reason.GetString() is { } word && ReasonWord().IsMatch(word))
            return word;

        return null;
    }

    [GeneratedRegex("^[a-z_]{1,64}$")]
    private static partial Regex OAuthErrorWord();

    [GeneratedRegex("^[A-Za-z]{1,64}$")]
    private static partial Regex ReasonWord();
}
