using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// A <c>short_video</c> through a YouTube channel (plan, Step 6: "What can be published, and how"). GeekAPI opens the upload, the media
/// server sends the file, and the post is recorded only after one read confirms YouTube has the video on the channel picked at connect.
/// Copied from GeekSocial's <c>YouTubeVideoUploader</c> (<c>StartAsync</c>'s request and <c>FindAsync</c>'s check) and changed for v2:
/// <list type="bullet">
/// <item>GeekSocial refuses a sign-in that lists more than one channel; here the channel picked at connect must be among the channels the
/// sign-in lists, and the video must be found on it afterwards.</item>
/// <item>No <c>Origin</c> header: the media server sends the file from a server, not a browser.</item>
/// <item>The upload address goes to the media server on its signed internal call (<see cref="VpsMediaPushClient"/>) and nowhere else; it
/// is never logged or put into a failure.</item>
/// </list>
/// The video goes up with the person's three answers as they were given at scheduling (<see cref="YouTubeSettings"/>), never a default:
/// <c>privacyStatus</c>, <c>selfDeclaredMadeForKids</c> and <c>containsSyntheticMedia</c>. Subscribers are told only of a public one, as
/// GeekSocial does. The title is the post's title and the description its text, both checked at scheduling against YouTube's limits
/// (<see cref="YouTubeShortRules"/>) and again here, never shortened.
/// <para>
/// Up to the push nothing exists on YouTube (an opened upload with no bytes makes no video), so a failure there is "nothing was
/// published". After YouTube took the file, any failure to confirm it is "may have been published", with YouTube's id for it.
/// </para>
/// </summary>
/// <remarks>
/// Not proven against YouTube. A Google Cloud project that has not passed YouTube's API audit has every API upload locked private,
/// whatever privacy was asked.
/// </remarks>
public sealed partial class YouTubeShortPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    /// <summary>
    /// The largest clip sent as a Short: 1 GB. A cut is at most five minutes (<c>slice.js</c>, <c>MAX_CUT_MS</c>) at 1080 by 1920, CRF 23,
    /// a few hundred MB, so this leaves room. A larger file is refused before anything is sent, which bounds the push
    /// (<see cref="VpsMediaPushClient.PushLimit"/>) and so the post's hold (<see cref="PublishTimes.Hold"/>).
    /// </summary>
    public const long LargestShortBytes = 1_000_000_000;

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.YouTube && postType == PostTypes.ShortVideo;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending sending, CancellationToken ct)
    {
        var post = sending.Post;
        if (post.MediaId is not { } mediaId) return PublishFailures.NotSent("The Short names no clip on the media server.");
        if (YouTubeShortRules.AnswersProblem(post.YouTubePrivacy, post.YouTubeMadeForKids, post.YouTubeAlteredContent) is { } unanswered)
            return PublishFailures.NotSent($"YouTube's questions were not answered when the Short was scheduled: {unanswered}");
        if (YouTubeShortRules.WordsProblem(post.Title, post.BodyText) is { } words) return PublishFailures.NotSent(words);

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tokens = services.GetRequiredService<AccountTokenProvider>();
        var google = services.GetRequiredService<YouTubeClient>();

        var usable = await tokens.GetAsync(sending.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess) return PublishFailures.NotSent($"The YouTube channel's sign-in could not be used: {usable.Error}");
        var channelId = usable.Value!.Account.PlatformAccountId;

        var reaches = await SignInReachesAsync(google, channelId, usable.Value.AccessToken, ct).ConfigureAwait(false);
        if (!reaches.IsSuccess) return PublishFailures.NotSent(reaches.Error!);

        var files = await services.GetRequiredService<IVpsMediaClient>().ListAsync(post.WorkspaceId, ct).ConfigureAwait(false);
        if (!files.IsSuccess) return PublishFailures.NotSent($"The Short's clip could not be looked up on the media server: {files.Error}");
        if (files.Value!.Media.FirstOrDefault(m => m.MediaId == mediaId) is not { } clip)
            return PublishFailures.NotSent("The Short's clip is no longer on the media server.");
        if (!clip.ContentType.StartsWith("video/", StringComparison.Ordinal) || clip.Bytes <= 0)
            return PublishFailures.NotSent($"The Short's file on the media server is not a video YouTube can take ({clip.ContentType}, {clip.Bytes} bytes).");
        if (clip.Bytes > LargestShortBytes)
            return PublishFailures.NotSent($"The Short's clip is {clip.Bytes} bytes, more than the {LargestShortBytes} bytes GeekAPI sends as a Short.");

        // Shared daily YouTube API quota ledger check (Pacific Time day boundary) before opening resumable upload.
        var quotaGuard = services.GetService<YouTubeQuotaGuard>();
        if (quotaGuard is not null)
        {
            var reserved = await quotaGuard.ReserveUploadAsync(post.WorkspaceId, ct).ConfigureAwait(false);
            if (!reserved.IsSuccess)
            {
                var stepFailures = services.GetService<IPublishingStepFailureStore>();
                if (stepFailures is not null)
                {
                    try
                    {
                        await stepFailures.RecordAsync(new RecordPublishingStepFailureCommand(
                            post.WorkspaceId,
                            "youtube_quota_guard",
                            PublishingFailureCodes.PlatformDailyQuotaReached,
                            DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Never mask quota refusal with telemetry errors.
                    }
                }
                return PublishFailures.Rejected(reserved.Error!);
            }
        }

        var privacy = post.YouTubePrivacy!;
        var json = JsonSerializer.Serialize(new
        {
            snippet = new { title = post.Title!.Trim(), description = post.BodyText.Trim() },
            status = new
            {
                privacyStatus = privacy,
                selfDeclaredMadeForKids = post.YouTubeMadeForKids!.Value,
                containsSyntheticMedia = post.YouTubeAlteredContent!.Value,
            },
        });
        var opened = await google.OpenUploadAsync(
            "snippet,status", json, privacy == YouTubePrivacies.Public, clip.Bytes, clip.ContentType, usable.Value.AccessToken, origin: null, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent($"YouTube did not open the upload. {opened.Error}");

        var pushed = await services.GetRequiredService<VpsMediaPushClient>()
            .PushAsync(post.WorkspaceId, mediaId, opened.Value!, clip.Bytes, ct).ConfigureAwait(false);
        if (!pushed.IsSuccess)
        {
            return pushed.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent("YouTube", pushed.Error!)
                : PublishFailures.NotSent($"The video was not sent to YouTube: {pushed.Error}");
        }

        var videoId = pushed.Value!.VideoId;

        // The push can outlast an access token's last minutes, so the check asks for a usable token again (renewed when it is due).
        var again = await tokens.GetAsync(sending.Account.Id, ct).ConfigureAwait(false);
        if (!again.IsSuccess)
            return PublishFailures.MaybeSent("YouTube", $"YouTube took the video as {videoId}, but the sign-in could not be used to confirm it: {again.Error}");

        return await ConfirmAsync(google, channelId, videoId, again.Value!.AccessToken, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The one check after the push, as GeekSocial's <c>FindAsync</c> reads it: the video on exactly the picked channel, and not failed,
    /// rejected or deleted. Found, its id is the answer. Not kept by YouTube, it was not published. Anything else may be live.
    /// </summary>
    private static async Task<PublishOutcome> ConfirmAsync(YouTubeClient google, string channelId, string videoId, SocialToken accessToken, CancellationToken ct)
    {
        var answer = await google.GetAsync($"videos?part=snippet,status&id={Uri.EscapeDataString(videoId)}", accessToken, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return PublishFailures.MaybeSent("YouTube", $"YouTube took the video as {videoId}, but did not answer whether it has it. {answer.Error}");

        if (answer.Value.ValueKind != JsonValueKind.Object
            || !answer.Value.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array || items.GetArrayLength() != 1
            || Text(items[0], "id") != videoId
            || !items[0].TryGetProperty("snippet", out var snippet) || Text(snippet, "channelId") != channelId
            || !items[0].TryGetProperty("status", out var status))
            return PublishFailures.MaybeSent("YouTube", $"YouTube took the video as {videoId}, but does not list it on channel {channelId}.");

        if (Text(status, "uploadStatus") is "failed" or "rejected" or "deleted")
        {
            var why = Word(status, "failureReason") ?? Word(status, "rejectionReason");
            return PublishFailures.NotSent($"YouTube took the upload as {videoId} but did not keep the video: {Text(status, "uploadStatus")}{(why is null ? "" : $" ({why})")}.");
        }

        return PublishOutcome.Done(videoId);
    }

    /// <summary>Success only when <c>channels.list?mine=true</c> lists the channel picked at connect among the sign-in's channels.</summary>
    private static async Task<Result<bool>> SignInReachesAsync(YouTubeClient google, string channelId, SocialToken accessToken, CancellationToken ct)
    {
        var answer = await google.GetAsync("channels?part=id&mine=true&maxResults=50", accessToken, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            return Result<bool>.Failure($"YouTube did not say which channels this sign-in is for. {answer.Error}", answer.ErrorCode!);

        var listed = answer.Value.ValueKind == JsonValueKind.Object
            && answer.Value.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array
            && items.EnumerateArray().Any(item => Text(item, "id") == channelId);
        return listed
            ? Result<bool>.Success(true)
            : Result<bool>.Failure(
                $"The Google sign-in no longer reaches channel {channelId}, the one picked when it was connected. Connect the channel again and choose it on Google's screen.",
                SocialFailureCodes.Forbidden);
    }

    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>One of YouTube's fixed reason words (<c>duplicate</c>, <c>uploadAborted</c>), or null; never free text.</summary>
    private static string? Word(JsonElement element, string name) => Text(element, name) is { } word && ReasonWord().IsMatch(word) ? word : null;

    [GeneratedRegex("^[A-Za-z]{1,64}$")]
    private static partial Regex ReasonWord();
}
