using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.YouTube;

/// <summary>
/// One HTTP call to Google: the OAuth token endpoint, a YouTube Data API v3 read, or the opening of one video upload. The access token travels in the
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
            var (described, word) = Refusal(response, body);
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

    /// <summary>POST JSON to <c>/youtube/v3/{pathAndQuery}</c> (for example <c>comments?part=snippet</c>) with <paramref name="accessToken"/>. One attempt.</summary>
    public async Task<Result<JsonElement>> PostJsonAsync(string pathAndQuery, string jsonBody, SocialToken accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"youtube/v3/{pathAndQuery.TrimStart('/')}")
        {
            Content = new StringContent(jsonBody, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Reveal());
        return await ReadAsync(request, ct).ConfigureAwait(false);
    }

    /// <summary>The path every upload address Google answers with must be on, at https://www.googleapis.com.</summary>
    public const string UploadPath = "/upload/youtube/v3/videos";

    /// <summary>The same for a thumbnail.</summary>
    public const string ThumbnailPath = "/upload/youtube/v3/thumbnails/set";

    /// <summary>
    /// Opens a resumable upload: <c>POST /upload/youtube/v3/videos?uploadType=resumable</c> with the video's words as JSON and
    /// the file's size and type in <c>X-Upload-Content-Length</c> and <c>X-Upload-Content-Type</c>. Google answers 200 with
    /// the upload's address in <c>Location</c>. An address anywhere but Google's own upload path is refused, so a browser is
    /// never told to send a person's video to another host. One attempt.
    /// </summary>
    /// <param name="origin">
    /// Sent as <c>Origin</c> only when given: GeekSocial passes its screen's address, because a browser there sends the file;
    /// Geek-Social-v2 passes none, because its media server sends the file from a server.
    /// </param>
    public Task<Result<Uri>> OpenUploadAsync(
        string part, string json, bool notifySubscribers, long fileBytes, string contentType, SocialToken accessToken, string? origin, CancellationToken ct) =>
        OpenAsync(UploadPath, $"uploadType=resumable&part={part}&notifySubscribers={(notifySubscribers ? "true" : "false")}",
            json, fileBytes, contentType, accessToken, origin, ct);

    /// <summary>
    /// Opens a resumable upload of a thumbnail: <c>POST /upload/youtube/v3/thumbnails/set?uploadType=resumable&amp;videoId=</c>.
    /// Google's discovery document lists the resumable protocol for it; its reference page does not show it. One attempt.
    /// </summary>
    public Task<Result<Uri>> OpenThumbnailAsync(
        string videoId, long fileBytes, string contentType, SocialToken accessToken, CancellationToken ct) =>
        OpenAsync(ThumbnailPath, $"uploadType=resumable&videoId={Uri.EscapeDataString(videoId)}", null, fileBytes, contentType, accessToken,
            YouTubeOptions.ScreenOrigin, ct);

    /// <summary>
    /// Uploads a custom JPEG or PNG thumbnail for <paramref name="videoId"/> via <c>POST /upload/youtube/v3/thumbnails/set?uploadType=resumable</c>
    /// followed by a <c>PUT</c> of the image bytes to the returned Google upload session URI. One attempt.
    /// </summary>
    public async Task<Result<bool>> SetThumbnailAsync(
        string videoId, byte[] imageBytes, string contentType, SocialToken accessToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(imageBytes);
        var valid = SocialVideoUploadValidator.Validate(new SocialThumbnailRequest
        {
            VideoId = videoId,
            ContentType = contentType,
            FileBytes = imageBytes.LongLength,
        });
        if (!valid.IsSuccess)
            return Result<bool>.Failure(valid.Error!, valid.ErrorCode!);

        var opened = await OpenAsync(
            ThumbnailPath,
            $"uploadType=resumable&videoId={Uri.EscapeDataString(videoId)}",
            null,
            imageBytes.LongLength,
            contentType,
            accessToken,
            origin: null,
            ct).ConfigureAwait(false);
        if (!opened.IsSuccess)
            return Result<bool>.Failure(opened.Error!, opened.ErrorCode!);

        using var put = new HttpRequestMessage(HttpMethod.Put, opened.Value!)
        {
            Content = new ByteArrayContent(imageBytes),
        };
        put.Content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        put.Content.Headers.ContentLength = imageBytes.LongLength;

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(put, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<bool>.Failure("Google could not be reached to upload the thumbnail.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<bool>.Failure("Google did not answer in time while uploading the thumbnail.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return Result<bool>.Success(true);

            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var (described, word) = Refusal(response, body);
            return Result<bool>.Failure(described, CodeFor(response.StatusCode, word));
        }
    }

    private async Task<Result<Uri>> OpenAsync(
        string path, string query, string? json, long fileBytes, string contentType, SocialToken accessToken, string? origin, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{path.TrimStart('/')}?{query}")
        {
            Content = json is null ? null : new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken.Reveal());
        request.Headers.Add("X-Upload-Content-Length", fileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("X-Upload-Content-Type", contentType);
        if (origin is not null)
            request.Headers.Add("Origin", origin);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return Result<Uri>.Failure("Google could not be reached.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<Uri>.Failure("Google did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            if (response.StatusCode != HttpStatusCode.OK)
            {
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                var (described, word) = Refusal(response, body);
                return Result<Uri>.Failure(described, CodeFor(response.StatusCode, word));
            }

            var address = response.Headers.Location;
            return address is { IsAbsoluteUri: true } && address.Scheme == Uri.UriSchemeHttps && address.IsDefaultPort
                && address.Host == "www.googleapis.com" && address.AbsolutePath == path && address.UserInfo.Length == 0
                ? Result<Uri>.Success(address)
                : Result<Uri>.Failure(
                    "Google's answer named no upload address of its own, so no file was asked for.", SocialFailureCodes.PlatformRejected);
        }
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
            if (!response.IsSuccessStatusCode)
            {
                var (described, word) = Refusal(response, body);
                return Result<JsonElement>.Failure(described, CodeFor(response.StatusCode, word));
            }

            try
            {
                using var document = JsonDocument.Parse(body);
                return Result<JsonElement>.Success(document.RootElement.Clone());
            }
            catch (JsonException)
            {
                return Result<JsonElement>.Failure(
                    $"Google answered HTTP {(int)response.StatusCode} with {AnswerOf(response, body)}, not JSON.", SocialFailureCodes.PlatformRejected);
            }
        }
    }

    /// <summary>
    /// A refusal in words, and Google's fixed error word when its answer carries one: the status, then the word, or, when the answer
    /// is not JSON, what the answer was instead (its media type and length, or that it was empty). Never the text Google wrote.
    /// </summary>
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

    /// <summary>What an answer that is not JSON was: its media type and length, or that it was empty.</summary>
    private static string AnswerOf(HttpResponseMessage response, string body) =>
        body.Length == 0
            ? "an empty body"
            : $"{body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)} characters of {response.Content.Headers.ContentType?.MediaType ?? "an unnamed type"}";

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
        "quotaExceeded" or "uploadLimitExceeded" => SocialFailureCodes.RateLimited,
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
