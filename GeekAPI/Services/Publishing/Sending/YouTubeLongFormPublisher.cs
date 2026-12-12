using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Video;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// A <c>video_long_form</c> (16:9 MP4) published through a YouTube channel: reserves 1,600 daily quota units via
/// <see cref="YouTubeQuotaGuard"/> (honoring <see cref="YouTubeQuotaOptions.WorkspaceOverrides"/>), opens a resumable
/// upload without <c>Origin</c>, pushes the MP4 from the VPS media server via <see cref="VpsMediaPushClient"/>, confirms
/// the video on the connected channel, attempts a best-effort 50-unit <c>thumbnails.set</c> upload (never failing an
/// already-published video on quota exhaustion or channel verification refusal), and invokes any registered
/// <see cref="IYouTubePublishHook"/> with <c>https://www.youtube.com/watch?v={platformPostId}</c>.
/// </summary>
public sealed partial class YouTubeLongFormPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    public const long LargestLongFormBytes = 1_000_000_000;
    public const int ThumbnailUnitCost = 50;

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.YouTube && postType == PostTypes.VideoLongForm;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending sending, CancellationToken ct)
    {
        var post = sending.Post;
        if (post.MediaId is not { } mediaId) return PublishFailures.NotSent("The video names no file on the media server.");
        if (YouTubeShortRules.AnswersProblem(post.YouTubePrivacy, post.YouTubeMadeForKids, post.YouTubeAlteredContent) is { } unanswered)
            return PublishFailures.NotSent($"YouTube's questions were not answered when the video was scheduled: {unanswered}");
        if (YouTubeShortRules.WordsProblem(post.Title, post.BodyText) is { } words) return PublishFailures.NotSent(words);

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var tokens = services.GetRequiredService<AccountTokenProvider>();
        var google = services.GetRequiredService<YouTubeClient>();

        var usable = await tokens.GetAsync(sending.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess) return PublishFailures.NotSent($"The YouTube channel's sign-in could not be used: {usable.Error}");
        var channelId = usable.Value!.Account.PlatformAccountId;

        var reaches = await YouTubeVideoPublishing.SignInReachesAsync(google, channelId, usable.Value.AccessToken, ct).ConfigureAwait(false);
        if (!reaches.IsSuccess) return PublishFailures.NotSent(reaches.Error!);

        var files = await services.GetRequiredService<IVpsMediaClient>().ListAsync(post.WorkspaceId, ct).ConfigureAwait(false);
        if (!files.IsSuccess) return PublishFailures.NotSent($"The video could not be looked up on the media server: {files.Error}");
        if (files.Value!.Media.FirstOrDefault(m => m.MediaId == mediaId) is not { } clip)
            return PublishFailures.NotSent("The video file is no longer on the media server.");
        if (!clip.ContentType.StartsWith("video/", StringComparison.Ordinal) || clip.Bytes <= 0)
            return PublishFailures.NotSent($"The file on the media server is not a video YouTube can take ({clip.ContentType}, {clip.Bytes} bytes).");
        if (clip.Bytes > LargestLongFormBytes)
            return PublishFailures.NotSent($"The video file is {clip.Bytes} bytes, more than the {LargestLongFormBytes} bytes GeekAPI sends as a long-form video.");

        var quotaRefusal = await YouTubeVideoPublishing.ReserveUploadQuotaAsync(services, post.WorkspaceId, ct).ConfigureAwait(false);
        if (quotaRefusal is not null) return quotaRefusal;

        var (outcome, latestToken) = await YouTubeVideoPublishing.UploadAndConfirmAsync(
            services, google, tokens, sending.Account.Id, channelId, post, clip, usable.Value.AccessToken, ct).ConfigureAwait(false);
        if (!outcome.Published || outcome.PlatformPostId is not { } videoId)
            return outcome;

        var logger = services.GetService<ILogger<YouTubeLongFormPublisher>>();
        await TryUploadThumbnailAsync(services, google, files.Value.Media, post, videoId, latestToken ?? usable.Value.AccessToken, logger, ct)
            .ConfigureAwait(false);

        var hook = services.GetService<IYouTubePublishHook>();
        if (hook is not null)
        {
            var watchUrl = $"https://www.youtube.com/watch?v={videoId}";
            try
            {
                await hook.OnYouTubeVideoPublishedAsync(post.WorkspaceId, post.Id, post.DraftId, videoId, watchUrl, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (logger is not null)
                    LogHookFailed(logger, post.Id, videoId, ex);
            }
        }

        return outcome;
    }

    private static async Task TryUploadThumbnailAsync(
        IServiceProvider services,
        YouTubeClient google,
        IReadOnlyList<MediaItem> workspaceMedia,
        Post post,
        string videoId,
        SocialToken accessToken,
        ILogger<YouTubeLongFormPublisher>? logger,
        CancellationToken ct)
    {
        try
        {
            var thumbnailMediaId = await ResolveThumbnailMediaIdAsync(services, post, logger, ct).ConfigureAwait(false);
            if (thumbnailMediaId is not { } thumbId) return;

            var thumbItem = workspaceMedia.FirstOrDefault(m => m.MediaId == thumbId);
            if (thumbItem is null)
            {
                if (logger is not null) LogThumbnailMissingOnMediaServer(logger, thumbId, videoId);
                return;
            }

            if (thumbItem.ContentType is not ("image/jpeg" or "image/png")
                || thumbItem.Bytes is <= 0 or > SocialVideoUploadValidator.MaxThumbnailBytes)
            {
                if (logger is not null) LogThumbnailInvalid(logger, thumbId, thumbItem.ContentType, thumbItem.Bytes);
                return;
            }

            var fetched = await services.GetRequiredService<IVpsMediaClient>()
                .FetchAsync(post.WorkspaceId, thumbId, SocialVideoUploadValidator.MaxThumbnailBytes, ct)
                .ConfigureAwait(false);
            if (!fetched.IsSuccess || fetched.Value is null)
            {
                if (logger is not null) LogThumbnailSkipped(logger, videoId, fetched.Error ?? "Could not fetch thumbnail.");
                return;
            }

            var quotaGuard = services.GetService<YouTubeQuotaGuard>();
            if (quotaGuard is not null)
            {
                var reserved = await quotaGuard.ReserveUnitsAsync(post.WorkspaceId, ThumbnailUnitCost, "thumbnails.set", ct).ConfigureAwait(false);
                if (!reserved.IsSuccess)
                {
                    if (logger is not null) LogThumbnailSkipped(logger, videoId, reserved.Error ?? "Thumbnail quota refused.");
                    return;
                }
            }

            var set = await google.SetThumbnailAsync(videoId, fetched.Value, thumbItem.ContentType, accessToken, ct).ConfigureAwait(false);
            if (!set.IsSuccess && logger is not null)
                LogThumbnailSkipped(logger, videoId, set.Error ?? "YouTube refused thumbnail upload.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (logger is not null) LogThumbnailException(logger, videoId, ex);
        }
    }

    private static async Task<Guid?> ResolveThumbnailMediaIdAsync(
        IServiceProvider services,
        Post post,
        ILogger<YouTubeLongFormPublisher>? logger,
        CancellationToken ct)
    {
        var provider = services.GetService<IYouTubeThumbnailProvider>();
        if (provider is not null)
        {
            try
            {
                if (await provider.GetThumbnailMediaIdAsync(post.WorkspaceId, post.Id, post.DraftId, ct).ConfigureAwait(false) is { } provided
                    && provided != Guid.Empty)
                    return provided;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (logger is not null) LogThumbnailException(logger, post.Id.ToString("D"), ex);
            }
        }

        if (post.MediaPreflightJson is { ValueKind: JsonValueKind.Object } preflight
            && preflight.TryGetProperty("thumbnailMediaId", out var thumbProp)
            && thumbProp.ValueKind == JsonValueKind.String
            && Guid.TryParse(thumbProp.GetString(), out var metaThumbId)
            && metaThumbId != Guid.Empty)
        {
            return metaThumbId;
        }

        var videoRepo = services.GetService<IVideoRepositoryClient>();
        if (videoRepo is null) return null;

        try
        {
            if (post.DraftId is { } draftId && services.GetService<IAgentRunDraftStore>() is { } draftStore)
            {
                var draft = await draftStore.GetAsync(post.WorkspaceId, draftId, ct).ConfigureAwait(false);
                if (draft.IsSuccess && draft.Value?.SourceVideoProjectId is { } projectId)
                {
                    var project = await videoRepo.GetProjectAsync(post.WorkspaceId, projectId, ct).ConfigureAwait(false);
                    if (project.IsSuccess && project.Value?.ThumbnailMediaId is { } thumbId && thumbId != Guid.Empty)
                        return thumbId;
                }
            }

            var projects = await videoRepo.ListProjectsAsync(post.WorkspaceId, ct: ct).ConfigureAwait(false);
            if (projects.IsSuccess && projects.Value is not null)
            {
                var matched = projects.Value.FirstOrDefault(p =>
                    p.YouTubePostId == post.Id || (post.DraftId is { } d && p.YouTubeDraftId == d));
                if (matched?.ThumbnailMediaId is { } matchedThumb && matchedThumb != Guid.Empty)
                    return matchedThumb;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (logger is not null) LogThumbnailException(logger, post.Id.ToString("D"), ex);
        }

        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping YouTube thumbnail {ThumbnailMediaId} for video {VideoId}: not found on media server.")]
    private static partial void LogThumbnailMissingOnMediaServer(ILogger logger, Guid thumbnailMediaId, string videoId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping YouTube thumbnail {ThumbnailMediaId}: unsupported content type {ContentType} or byte count {Bytes}.")]
    private static partial void LogThumbnailInvalid(ILogger logger, Guid thumbnailMediaId, string contentType, long bytes);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Best-effort YouTube thumbnail upload skipped for video {VideoId}: {Reason}")]
    private static partial void LogThumbnailSkipped(ILogger logger, string videoId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Best-effort YouTube thumbnail resolution or upload threw for {Target}.")]
    private static partial void LogThumbnailException(ILogger logger, string target, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "YouTube publish hook failed after publishing post {PostId} as video {VideoId}.")]
    private static partial void LogHookFailed(ILogger logger, Guid postId, string videoId, Exception exception);
}

internal static partial class YouTubeVideoPublishing
{
    public static async Task<PublishOutcome?> ReserveUploadQuotaAsync(IServiceProvider services, Guid workspaceId, CancellationToken ct)
    {
        var quotaGuard = services.GetService<YouTubeQuotaGuard>();
        if (quotaGuard is null) return null;

        var reserved = await quotaGuard.ReserveUploadAsync(workspaceId, ct).ConfigureAwait(false);
        if (reserved.IsSuccess) return null;

        var stepFailures = services.GetService<IPublishingStepFailureStore>();
        if (stepFailures is not null)
        {
            try
            {
                await stepFailures.RecordAsync(new RecordPublishingStepFailureCommand(
                    workspaceId,
                    "youtube_quota_guard",
                    PublishingFailureCodes.PlatformDailyQuotaReached,
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Never mask quota refusal with telemetry errors.
            }
        }

        return PublishFailures.Rejected(reserved.Error!);
    }

    public static async Task<(PublishOutcome Outcome, SocialToken? LatestAccessToken)> UploadAndConfirmAsync(
        IServiceProvider services,
        YouTubeClient google,
        AccountTokenProvider tokens,
        Guid accountId,
        string channelId,
        Post post,
        MediaItem clip,
        SocialToken initialAccessToken,
        CancellationToken ct)
    {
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
            "snippet,status",
            json,
            privacy == YouTubePrivacies.Public,
            clip.Bytes,
            clip.ContentType,
            initialAccessToken,
            origin: null,
            ct).ConfigureAwait(false);
        if (!opened.IsSuccess)
            return (PublishFailures.NotSent($"YouTube did not open the upload. {opened.Error}"), null);

        var pushed = await services.GetRequiredService<VpsMediaPushClient>()
            .PushAsync(post.WorkspaceId, post.MediaId!.Value, opened.Value!, clip.Bytes, ct)
            .ConfigureAwait(false);
        if (!pushed.IsSuccess)
        {
            var failure = pushed.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent("YouTube", pushed.Error!)
                : PublishFailures.NotSent($"The video was not sent to YouTube: {pushed.Error}");
            return (failure, null);
        }

        var videoId = pushed.Value!.VideoId;

        // The push can outlast an access token's last minutes, so the check asks for a usable token again (renewed when it is due).
        var again = await tokens.GetAsync(accountId, ct).ConfigureAwait(false);
        if (!again.IsSuccess)
        {
            return (PublishFailures.MaybeSent(
                "YouTube",
                $"YouTube took the video as {videoId}, but the sign-in could not be used to confirm it: {again.Error}"), null);
        }

        var confirmed = await ConfirmAsync(google, channelId, videoId, again.Value!.AccessToken, ct).ConfigureAwait(false);
        return (confirmed, again.Value.AccessToken);
    }

    public static async Task<PublishOutcome> ConfirmAsync(
        YouTubeClient google, string channelId, string videoId, SocialToken accessToken, CancellationToken ct)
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
            return PublishFailures.NotSent(
                $"YouTube took the upload as {videoId} but did not keep the video: {Text(status, "uploadStatus")}{(why is null ? "" : $" ({why})")}.");
        }

        return PublishOutcome.Done(videoId);
    }

    /// <summary>Success only when <c>channels.list?mine=true</c> lists the channel picked at connect among the sign-in's channels.</summary>
    public static async Task<Result<bool>> SignInReachesAsync(
        YouTubeClient google, string channelId, SocialToken accessToken, CancellationToken ct)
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

    private static string? Word(JsonElement element, string name) => Text(element, name) is { } word && ReasonWord().IsMatch(word) ? word : null;

    [GeneratedRegex("^[A-Za-z]{1,64}$")]
    private static partial Regex ReasonWord();
}
