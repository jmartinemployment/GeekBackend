using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.Repurposing.Media;
using GeekAPI.Services.Repurposing.Platforms;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Models.Repurposing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using HeldPost = GeekApplication.Models.Repurposing.HeldPost;

namespace GeekAPI.Services.Repurposing.Publishing;

/// <summary>
/// What a Reel's two steps share (plan, Step 6: "What can be published, and how"). <b>30 minutes before its time</b> Meta is asked to
/// fetch the clip from the media server's one-hour <c>/m/{token}</c> address and prepare it, and Meta's id is kept. <b>At its time</b> its
/// status is read once: ready means it is published; anything else fails with Meta's status as the reason. There is no waiting loop and
/// no retry (plan, "Retries": none decided). A Reel whose preparation did not happen is prepared at its time and read once, and one
/// prepared late (after a restart) says how short its lead was when it is not ready.
/// </summary>
internal static class Reels
{
    /// <summary>The account's usable token and the Graph API client, for one send or one preparation.</summary>
    public sealed record Session(MetaGraphClient Graph, SocialAccountTokens Account, SocialToken Token);

    public static async Task<Result<Session>> OpenAsync(IServiceProvider services, HeldPostForSending post, string network, CancellationToken ct)
    {
        var usable = await services.GetRequiredService<AccountTokenProvider>().GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        return usable.IsSuccess
            ? Result<Session>.Success(new Session(services.GetRequiredService<MetaGraphClient>(), usable.Value!.Account, usable.Value.AccessToken))
            : Result<Session>.Failure($"The {network} account's sign-in could not be used: {usable.Error}", usable.ErrorCode!);
    }

    /// <summary>
    /// The address Meta fetches the clip from for the next hour. A media server that is not set up, or a Reel with no clip, is refused
    /// in words. The address carries a signed token: it goes to Meta in the call's body or header only, and is never logged or put into
    /// a failure.
    /// </summary>
    public static Result<Uri> FetchAddress(RepurposingMediaSettings media, MediaUploadTokenSigner signer, HeldPost post)
    {
        if (!media.Configured) return Result<Uri>.Failure(RepurposingMediaSettings.Unconfigured, RepurposingFailureCodes.NotConfigured);
        if (post.MediaId is not { } mediaId) return Result<Uri>.Failure("The Reel names no clip on the media server.", SocialFailureCodes.InvalidRequest);
        return Result<Uri>.Success(signer.CreateFetchAddress(post.TenantId, mediaId).Address);
    }

    /// <summary>A Meta id as the Graph API writes one: digits only. Anything else is never put into an address.</summary>
    public static bool IsMetaId(string? id) => id is { Length: >= 1 and <= 64 } && id.All(char.IsAsciiDigit);

    /// <summary>
    /// Said when a Reel is not ready at its time and Meta had less than the usual lead to prepare it: it was prepared late, which only
    /// happens when GeekAPI was not running at the preparation's time. Empty when the lead was the usual one.
    /// </summary>
    public static string LeadOf(HeldPost post)
    {
        if (post.PreparedAt is not { } preparedAt || post.ScheduledFor is not { } at) return string.Empty;
        var lead = at - preparedAt;
        var usual = PublishSchedulerSettings.PrepareLead;
        return lead >= usual - TimeSpan.FromMinutes(1)
            ? string.Empty
            : $" Meta was asked to prepare it only {Math.Max(0, Math.Round(lead.TotalMinutes)).ToString(CultureInfo.InvariantCulture)} minutes before its time, not {usual.TotalMinutes:0}, because GeekAPI was not running when it should have asked.";
    }

    /// <summary>Said when a Reel is not ready at its time because it was prepared only then: the preparation ahead of it did not happen.</summary>
    public static string PreparedAtItsTime =>
        $" Meta was asked to prepare it only at its time, because the preparation {PublishSchedulerSettings.PrepareLead.TotalMinutes:0} minutes ahead did not happen.";

    public static string? StringOf(JsonElement element, string name) => PlatformAnswers.StringOf(element, name);

    /// <summary>True when Meta answered <c>{"success": true}</c>.</summary>
    public static bool Succeeded(JsonElement answer) =>
        answer.ValueKind == JsonValueKind.Object && answer.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True;
}

/// <summary>
/// A <c>short_video</c> through an Instagram professional account, as a Reel. Copied from GeekSocial's <c>InstagramPublisher</c> (the
/// container, the allowance check and the publish, with <c>media_type=REELS</c>) without its waiting loop:
/// <list type="bullet">
/// <item>Prepare: <c>POST /{ig-user-id}/media</c> with <c>media_type=REELS</c>, <c>video_url</c> (the media server's fetch address) and
/// the caption. Meta's answer is the container's id, which the scheduler keeps.</item>
/// <item>Publish: <c>GET /{container-id}?fields=status_code,status</c> once. <c>FINISHED</c> is ready: the account's
/// <c>content_publishing_limit</c> is read, then <c>POST /{ig-user-id}/media_publish</c> with <c>creation_id</c>, and the published
/// media's id is the answer. Any other status fails with it.</item>
/// </list>
/// </summary>
public sealed class InstagramReelPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IHeldPostPublisher
{
    private const string Network = "Instagram";

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Instagram && postType == HeldPostTypes.ShortVideo;

    public bool NeedsPreparation => true;

    public async Task<string> PrepareAsync(HeldPostForSending post, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var session = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!session.IsSuccess) throw new HeldPostPreparationException(session.Error!);
        var container = await ContainerAsync(session.Value!, post.Post, ct).ConfigureAwait(false);
        return container.IsSuccess ? container.Value! : throw new HeldPostPreparationException(container.Error!);
    }

    public async Task<PublishOutcome> PublishAsync(HeldPostForSending post, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;

        string containerId;
        string lead;
        if (post.Post.PlatformMediaId is { } prepared)
        {
            if (!Reels.IsMetaId(prepared)) return PublishFailures.NotSent("The Reel's kept Instagram container id is not one Meta writes.");
            (containerId, lead) = (prepared, Reels.LeadOf(post.Post));
        }
        else
        {
            var made = await ContainerAsync(session, post.Post, ct).ConfigureAwait(false);
            if (!made.IsSuccess)
                return PublishFailures.NotSent($"The Reel was not prepared ahead, and asking Instagram to prepare it at its time failed: {made.Error}");
            (containerId, lead) = (made.Value!, Reels.PreparedAtItsTime);
        }

        var status = await session.Graph.GetAsync(Uri.EscapeDataString(containerId), session.Token,
            [new KeyValuePair<string, string>("fields", "status_code,status")], ct).ConfigureAwait(false);
        if (!status.IsSuccess) return PublishFailures.NotSent($"Instagram did not say whether the Reel was ready. {status.Error}");

        var code = Reels.StringOf(status.Value, "status_code");
        var detail = Reels.StringOf(status.Value, "status") is { } said ? $": {said}" : string.Empty;
        switch (code)
        {
            case "FINISHED":
                break;
            case "ERROR" or "EXPIRED":
                return PublishFailures.NotSent($"Instagram could not prepare the Reel ({code}{detail}).");
            case "PUBLISHED":
                return PublishFailures.MaybeSent(Network, "Instagram says the Reel's container was published already.");
            default:
                return PublishFailures.NotSent($"Instagram had not finished preparing the Reel at its time: its status was {code ?? "not given"}{detail}.{lead}");
        }

        var accountPath = Uri.EscapeDataString(session.Account.PlatformAccountId);
        var allowance = await CheckAllowanceAsync(session, accountPath, ct).ConfigureAwait(false);
        if (allowance is not null) return PublishFailures.NotSent(allowance);

        var published = await session.Graph.PostWriteAsync($"{accountPath}/media_publish", session.Token,
            [new KeyValuePair<string, string>("creation_id", containerId)], ct).ConfigureAwait(false);
        if (!published.IsSuccess)
        {
            return published.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent(Network, $"Publishing the Reel on Instagram ended without a clear answer. {published.Error}")
                : PublishFailures.NotSent($"Instagram refused to publish the Reel. {published.Error}");
        }

        return Reels.StringOf(published.Value, "id") is { } id && Reels.IsMetaId(id)
            ? PublishOutcome.Done(id)
            : PublishFailures.MaybeSent(Network, "Instagram accepted the Reel and returned no id for it.");
    }

    /// <summary>The container Meta prepares the Reel in: its id, or why Instagram did not make one.</summary>
    private async Task<Result<string>> ContainerAsync(Reels.Session session, HeldPost post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.BodyText)) return Result<string>.Failure("The Reel has no caption.", SocialFailureCodes.InvalidRequest);
        var address = Reels.FetchAddress(media, signer, post);
        if (!address.IsSuccess) return Result<string>.Failure(address.Error!, address.ErrorCode!);

        var made = await session.Graph.PostFormAsync($"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/media", session.Token,
        [
            new KeyValuePair<string, string>("media_type", "REELS"),
            new("video_url", address.Value!.AbsoluteUri),
            new("caption", post.BodyText.Trim()),
        ], ct).ConfigureAwait(false);
        if (!made.IsSuccess) return Result<string>.Failure($"Instagram did not take the Reel to prepare. {made.Error}", made.ErrorCode!);

        return Reels.StringOf(made.Value, "id") is { } id && Reels.IsMetaId(id)
            ? Result<string>.Success(id)
            : Result<string>.Failure("Instagram answered the Reel without a container id it could be read by.", SocialFailureCodes.PlatformRejected);
    }

    /// <summary>
    /// Reads <c>content_publishing_limit</c>, as GeekSocial does before it publishes. Null when the account may publish; otherwise why not,
    /// in words. An answer that cannot be read is a reason, not a go-ahead.
    /// </summary>
    private static async Task<string?> CheckAllowanceAsync(Reels.Session session, string accountPath, CancellationToken ct)
    {
        var limit = await session.Graph.GetAsync($"{accountPath}/content_publishing_limit", session.Token,
            [new KeyValuePair<string, string>("fields", "quota_usage,config")], ct).ConfigureAwait(false);
        if (!limit.IsSuccess) return $"Instagram did not say how many posts the account may still publish. {limit.Error}";

        if (!limit.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return "Instagram answered the publishing limit without a data list.";

        var entry = data[0];
        if (!(entry.ValueKind == JsonValueKind.Object
              && entry.TryGetProperty("quota_usage", out var usageValue) && usageValue.ValueKind == JsonValueKind.Number && usageValue.TryGetInt64(out var used)
              && entry.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object
              && config.TryGetProperty("quota_total", out var totalValue) && totalValue.ValueKind == JsonValueKind.Number && totalValue.TryGetInt64(out var total)))
            return "Instagram answered the publishing limit without its usage and total.";

        return used >= total
            ? $"This Instagram account has published {used.ToString(CultureInfo.InvariantCulture)} of the {total.ToString(CultureInfo.InvariantCulture)} posts Instagram allows in 24 hours."
            : null;
    }
}

/// <summary>
/// A <c>short_video</c> through a Facebook Page, as a Reel, as Meta's Reels Publishing page describes it (read 2026-12-02); written new,
/// GeekSocial has no Facebook Reel:
/// <list type="bullet">
/// <item>Prepare: <c>POST /{page-id}/video_reels</c> with <c>upload_phase=start</c>, which answers the video's id and its upload address,
/// then the hosted-file upload: <c>POST</c> to that address on <c>rupload.facebook.com</c> with <c>Authorization: OAuth {page token}</c>
/// and <c>file_url</c> (the media server's fetch address) as headers, answered <c>{"success": true}</c>. The video's id is the answer.</item>
/// <item>Publish: <c>GET /{video-id}?fields=status</c> once. <c>video_status: ready</c> ("The video is ready to be published") is ready:
/// <c>POST /{page-id}/video_reels</c> with <c>upload_phase=finish</c>, the video's id, <c>video_state=PUBLISHED</c> and the description,
/// answered <c>{"success": true}</c>; the video's id is the Reel's. Any other status fails with it and its phases.</item>
/// </list>
/// </summary>
/// <remarks>Not proven against Meta: that a hosted file reaches <c>ready</c> before the finish step is the page's word, settled by the first real Reel.</remarks>
public sealed class FacebookReelPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IHeldPostPublisher
{
    private const string Network = "Facebook";

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Facebook && postType == HeldPostTypes.ShortVideo;

    public bool NeedsPreparation => true;

    public async Task<string> PrepareAsync(HeldPostForSending post, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var session = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!session.IsSuccess) throw new HeldPostPreparationException(session.Error!);
        var video = await UploadAsync(session.Value!, post.Post, ct).ConfigureAwait(false);
        return video.IsSuccess ? video.Value! : throw new HeldPostPreparationException(video.Error!);
    }

    public async Task<PublishOutcome> PublishAsync(HeldPostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The Reel has no description.");

        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;

        string videoId;
        string lead;
        if (post.Post.PlatformMediaId is { } prepared)
        {
            if (!Reels.IsMetaId(prepared)) return PublishFailures.NotSent("The Reel's kept Facebook video id is not one Meta writes.");
            (videoId, lead) = (prepared, Reels.LeadOf(post.Post));
        }
        else
        {
            var uploaded = await UploadAsync(session, post.Post, ct).ConfigureAwait(false);
            if (!uploaded.IsSuccess)
                return PublishFailures.NotSent($"The Reel was not prepared ahead, and asking Facebook to prepare it at its time failed: {uploaded.Error}");
            (videoId, lead) = (uploaded.Value!, Reels.PreparedAtItsTime);
        }

        var read = await session.Graph.GetAsync(videoId, session.Token, [new KeyValuePair<string, string>("fields", "status")], ct).ConfigureAwait(false);
        if (!read.IsSuccess) return PublishFailures.NotSent($"Facebook did not say whether the Reel was ready. {read.Error}");

        var status = read.Value.ValueKind == JsonValueKind.Object && read.Value.TryGetProperty("status", out var found) ? found : default;
        var videoStatus = Reels.StringOf(status, "video_status");
        switch (videoStatus)
        {
            case "ready":
                break;
            case "error" or "expired" or "upload_failed":
                return PublishFailures.NotSent($"Facebook could not prepare the Reel ({Describe(status, videoStatus)}).");
            default:
                return PublishFailures.NotSent($"Facebook had not finished preparing the Reel at its time: {Describe(status, videoStatus)}.{lead}");
        }

        var finished = await session.Graph.PostWriteAsync($"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/video_reels", session.Token,
        [
            new KeyValuePair<string, string>("upload_phase", "finish"),
            new("video_id", videoId),
            new("video_state", "PUBLISHED"),
            new("description", post.Post.BodyText.Trim()),
        ], ct).ConfigureAwait(false);
        if (!finished.IsSuccess)
        {
            return finished.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent(Network, $"Publishing the Reel on Facebook ended without a clear answer. {finished.Error}")
                : PublishFailures.NotSent($"Facebook refused to publish the Reel. {finished.Error}");
        }

        return Reels.Succeeded(finished.Value)
            ? PublishOutcome.Done(videoId)
            : PublishFailures.MaybeSent(Network, "Facebook answered the publish without saying it succeeded.");
    }

    /// <summary>Starts the Reel's upload and has Meta fetch the clip from the media server: the video's id, or why not.</summary>
    private async Task<Result<string>> UploadAsync(Reels.Session session, HeldPost post, CancellationToken ct)
    {
        var address = Reels.FetchAddress(media, signer, post);
        if (!address.IsSuccess) return Result<string>.Failure(address.Error!, address.ErrorCode!);

        var started = await session.Graph.PostFormAsync($"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/video_reels", session.Token,
            [new KeyValuePair<string, string>("upload_phase", "start")], ct).ConfigureAwait(false);
        if (!started.IsSuccess) return Result<string>.Failure($"Facebook did not start the Reel's upload. {started.Error}", started.ErrorCode!);

        if (Reels.StringOf(started.Value, "video_id") is not { } videoId || !Reels.IsMetaId(videoId))
            return Result<string>.Failure("Facebook started the Reel's upload without a video id it could be read by.", SocialFailureCodes.PlatformRejected);
        if (Reels.StringOf(started.Value, "upload_url") is not { } uploadAddress || !Uri.TryCreate(uploadAddress, UriKind.Absolute, out var uploadUrl))
            return Result<string>.Failure("Facebook started the Reel's upload without an upload address.", SocialFailureCodes.PlatformRejected);

        var fetched = await session.Graph.PostToUploadHostAsync(uploadUrl, session.Token,
            [new KeyValuePair<string, string>("file_url", address.Value!.AbsoluteUri)], ct).ConfigureAwait(false);
        if (!fetched.IsSuccess) return Result<string>.Failure($"Facebook did not take the Reel's file. {fetched.Error}", fetched.ErrorCode!);
        return Reels.Succeeded(fetched.Value)
            ? Result<string>.Success(videoId)
            : Result<string>.Failure("Facebook answered the Reel's file without saying it took it.", SocialFailureCodes.PlatformRejected);
    }

    /// <summary>The video's status and its phases in Meta's own words, with a processing error Meta gave.</summary>
    private static string Describe(JsonElement status, string? videoStatus)
    {
        var parts = new List<string> { $"its status was {videoStatus ?? "not given"}" };
        foreach (var phase in new[] { "uploading_phase", "processing_phase", "publishing_phase" })
        {
            if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty(phase, out var value) && Reels.StringOf(value, "status") is { } said)
                parts.Add($"{phase.Replace('_', ' ')} {said}");
        }

        if (status.ValueKind == JsonValueKind.Object && status.TryGetProperty("processing_phase", out var processing)
            && processing.ValueKind == JsonValueKind.Object && processing.TryGetProperty("error", out var error)
            && Reels.StringOf(error, "message") is { } message)
            parts.Add($"Meta said: {message}");

        return string.Join(", ", parts);
    }
}
