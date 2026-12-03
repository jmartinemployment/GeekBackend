using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>What the media server answered for a push: YouTube's id for the video, and the bytes it sent.</summary>
public sealed record PushedVideo(string VideoId, long Bytes);

/// <summary>
/// <c>POST /internal/push</c> on the media server (<c>geek-social-vps/media/publish.js</c>), with <c>X-API-Key</c>: the server sends one
/// of the workspace's files to a YouTube upload GeekAPI opened, in one PUT, and answers YouTube's id for the video. The upload address is
/// sent to the media server on this signed call only and is never logged here or written into a failure: whoever holds it can fill the
/// upload. The client's own loggers are removed at its registration for the same reason.
/// <para>
/// <b>Why a client of its own.</b> <see cref="VpsMediaClient"/>'s timeout (<see cref="VpsMediaClient.Timeout"/>, 30 seconds) is the
/// HttpClient's, so it applies to every request it sends, and a push lasts as long as the upload. This client has no HttpClient
/// timeout; each push is given its own limit, <see cref="PushLimit"/>, scaled to the file.
/// </para>
/// <para>
/// What each answer means for whether YouTube has the video:
/// <list type="bullet">
/// <item>200 with an id: YouTube took it.</item>
/// <item>502 <c>push_failed</c>: the server's PUT failed or YouTube refused it, and YouTube did not answer a video, so none was made. The
/// server's words (YouTube's own message) are kept, as <see cref="SocialFailureCodes.PlatformRejected"/>.</item>
/// <item>400 or 404 from the server, or a key it refused: it checked the call before sending anything, so nothing was sent.</item>
/// <item>No connection made: nothing was sent (<see cref="StoreFailureCodes.MediaUnavailable"/>).</item>
/// <item>Anything else (a connection that broke, the limit reached, another status, an answer that does not read): the server may still
/// be sending, or may have finished, so YouTube may have the video (<see cref="SocialFailureCodes.OutcomeUnknown"/>).</item>
/// </list>
/// </para>
/// </summary>
public sealed class VpsMediaPushClient(HttpClient http, RepurposingMediaSettings settings, ILogger<VpsMediaPushClient> logger)
{
    public const string Route = "internal/push";

    /// <summary>
    /// The slowest rate a push is waited for: 1 MB a second (8 Mbit/s), far below what the VPS's link and Google's upload host move. A
    /// Short is a cut of at most five minutes (<c>slice.js</c>, <c>MAX_CUT_MS</c>) re-encoded at 1080 by 1920, CRF 23, a few hundred MB
    /// at most, so this rate covers the largest by several minutes.
    /// </summary>
    public const long SlowestBytesPerSecond = 1_000_000;

    /// <summary>
    /// Added to every limit: YouTube's answer after the last byte, and the server's own stop. The server ends a push that moves no byte for
    /// two minutes (<c>PUSH_IDLE_MS</c>) and answers 502, so a stalled upload comes back as its own refusal well inside the limit; the
    /// limit is reached only when the server itself stops answering.
    /// </summary>
    public static readonly TimeSpan AnswerAllowance = TimeSpan.FromMinutes(5);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>How long a push of <paramref name="bytes"/> is waited for: the file at <see cref="SlowestBytesPerSecond"/>, plus <see cref="AnswerAllowance"/>.</summary>
    public static TimeSpan PushLimit(long bytes) =>
        AnswerAllowance + TimeSpan.FromSeconds(Math.Ceiling(Math.Max(0, bytes) / (double)SlowestBytesPerSecond));

    private sealed record PushBody(Guid WorkspaceId, Guid MediaId, string UploadUrl);

    private sealed record Answer(string? VideoId, long? Bytes, string? Error, string? Code);

    /// <summary>Has the media server send one of the workspace's files (<paramref name="bytes"/> long) to the YouTube upload at <paramref name="uploadUrl"/>.</summary>
    public async Task<Result<PushedVideo>> PushAsync(Guid workspaceId, Guid mediaId, Uri uploadUrl, long bytes, CancellationToken ct)
    {
        if (!settings.Configured)
            return Result<PushedVideo>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        var limit = PushLimit(bytes);
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(limit);

        HttpResponseMessage response;
        try
        {
            response = await http.PostAsJsonAsync(Route, new PushBody(workspaceId, mediaId, uploadUrl.AbsoluteUri), Json, timed.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (NeverLeft(ex))
        {
            logger.LogError("The media server could not be reached for a push ({Error}); nothing was sent.", ex.HttpRequestError);
            return Result<PushedVideo>.Failure("The media server could not be reached, so the video was not sent to YouTube.", StoreFailureCodes.MediaUnavailable);
        }
        catch (HttpRequestException ex)
        {
            logger.LogError("The connection to the media server broke during a push ({Error}).", ex.HttpRequestError);
            return Unknown("The connection to the media server broke while it was sending the video to YouTube.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogError("The media server did not answer a push within {Minutes} minutes.", Math.Round(limit.TotalMinutes));
            return Unknown($"The media server did not answer within {Math.Round(limit.TotalMinutes)} minutes while it was sending the video to YouTube.");
        }

        using (response)
        {
            Answer? answer;
            try
            {
                answer = await response.Content.ReadFromJsonAsync<Answer>(Json, timed.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException
                                       || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogError("The media server answered a push {Status} with a body that does not read ({Error}).", (int)response.StatusCode, ex.GetType().Name);
                answer = null;
            }

            logger.LogInformation("The media server answered a push {Status}.", (int)response.StatusCode);
            switch (response.StatusCode)
            {
                case HttpStatusCode.OK when answer is { VideoId: { } videoId, Bytes: { } sent } && SocialVideoUploadValidator.IsVideoId(videoId):
                    return Result<PushedVideo>.Success(new PushedVideo(videoId, sent));
                case HttpStatusCode.OK:
                    return Unknown("The media server said YouTube took the video but gave no video id that can be read.");
                case HttpStatusCode.BadGateway when answer is { Code: "push_failed", Error: { } said }:
                    return Result<PushedVideo>.Failure(Scrub(said, uploadUrl), SocialFailureCodes.PlatformRejected);
                case HttpStatusCode.BadRequest:
                    return Result<PushedVideo>.Failure(
                        $"The media server refused to send the video: {Scrub(answer?.Error ?? "it gave no reason.", uploadUrl)}", StoreFailureCodes.InvalidRequest);
                case HttpStatusCode.NotFound:
                    return Result<PushedVideo>.Failure("The Short's clip is no longer on the media server, so nothing was sent to YouTube.", StoreFailureCodes.NotFound);
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    return Result<PushedVideo>.Failure(
                        $"The media server refused GeekAPI's key (HTTP {(int)response.StatusCode}), so nothing was sent to YouTube. Check {RepurposingMediaSettings.ApiKeyVariable}.",
                        StoreFailureCodes.NotConfigured);
                default:
                    return Unknown($"The media server answered {(int)response.StatusCode} while it was sending the video to YouTube.");
            }
        }
    }

    private static Result<PushedVideo> Unknown(string what) => Result<PushedVideo>.Failure(
        $"{what} YouTube may have the video, so it may have been published.", SocialFailureCodes.OutcomeUnknown);

    /// <summary>
    /// The server's words with the upload address taken out wherever they carry it (whole, or its upload_id), and cut to a length a
    /// failure can hold. YouTube's messages do not name the address; this makes sure no wording ever can.
    /// </summary>
    internal static string Scrub(string said, Uri uploadUrl)
    {
        var text = said.Replace(uploadUrl.AbsoluteUri, "[the upload address]", StringComparison.Ordinal)
            .Replace(uploadUrl.OriginalString, "[the upload address]", StringComparison.Ordinal);
        var uploadId = UploadIdOf(uploadUrl);
        if (uploadId is { Length: > 0 })
            text = text.Replace(uploadId, "[the upload id]", StringComparison.Ordinal);
        text = text.Trim();
        return text.Length <= 600 ? text : text[..600] + "…";
    }

    private static string? UploadIdOf(Uri uploadUrl)
    {
        foreach (var pair in uploadUrl.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            if (separator > 0 && pair[..separator] == "upload_id")
                return Uri.UnescapeDataString(pair[(separator + 1)..]);
        }

        return null;
    }

    /// <summary>True when the request cannot have reached the server: the name did not resolve or no connection was made.</summary>
    private static bool NeverLeft(HttpRequestException ex) => ex.HttpRequestError is
        HttpRequestError.NameResolutionError
        or HttpRequestError.ConnectionError
        or HttpRequestError.SecureConnectionError
        or HttpRequestError.ProxyTunnelError;
}
