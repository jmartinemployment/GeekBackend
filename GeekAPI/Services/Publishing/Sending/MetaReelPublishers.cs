using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// What a Reel's two steps share (plan, Step 6: "What can be published, and how"). <b>30 minutes before its time</b> Meta is asked to
/// fetch the clip from the media server's one-hour <c>/m/{token}</c> address and prepare it, and Meta's id is kept. <b>At its time</b> its
/// status is read once: ready to publish (Instagram: container FINISHED; Facebook: file uploaded) means it is published; anything else
/// fails with Meta's status as the reason. There is no waiting loop and
/// no retry (plan, "Retries": none decided). A Reel whose preparation did not happen is prepared at its time and read once, and one
/// prepared late (after a restart) says how short its lead was when it is not ready.
/// </summary>
internal static class Reels
{
    /// <summary>The account's usable token and the Graph API client, for one send or one preparation.</summary>
    public sealed record Session(MetaGraphClient Graph, AccountTokenProvider Tokens, SocialAccountTokens Account, SocialToken Token)
    {
        public Task<bool> MarkIfAuthRefusedAsync(string? errorCode, string? error, CancellationToken ct) =>
            Tokens.MarkNeedsReconnectIfAuthRefusedAsync(Account.Id, errorCode, error, ct);
    }

    public static async Task<Result<Session>> OpenAsync(IServiceProvider services, PostForSending post, string network, CancellationToken ct)
    {
        var tokens = services.GetRequiredService<AccountTokenProvider>();
        var usable = await tokens.GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        return usable.IsSuccess
            ? Result<Session>.Success(new Session(services.GetRequiredService<MetaGraphClient>(), tokens, usable.Value!.Account, usable.Value.AccessToken))
            : Result<Session>.Failure($"The {network} account's sign-in could not be used: {usable.Error}", usable.ErrorCode!);
    }

    /// <summary>
    /// The address Meta fetches the clip from for the next hour. A media server that is not set up, or a Reel with no clip, is refused
    /// in words. The address carries a signed token: it goes to Meta in the call's body or header only, and is never logged or put into
    /// a failure.
    /// </summary>
    public static Result<Uri> FetchAddress(RepurposingMediaSettings media, MediaUploadTokenSigner signer, Post post)
    {
        if (!media.Configured) return Result<Uri>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (post.MediaId is not { } mediaId) return Result<Uri>.Failure("The Reel names no clip on the media server.", SocialFailureCodes.InvalidRequest);
        return Result<Uri>.Success(signer.CreateFetchAddress(post.WorkspaceId, mediaId).Address);
    }

    /// <summary>A Meta id as the Graph API writes one: digits only. Anything else is never put into an address.</summary>
    public static bool IsMetaId(string? id) => id is { Length: >= 1 and <= 64 } && id.All(char.IsAsciiDigit);

    /// <summary>
    /// Said when a Reel is not ready at its time and Meta had less than the usual lead to prepare it: it was prepared late, which only
    /// happens when GeekAPI was not running at the preparation's time. Empty when the lead was the usual one.
    /// </summary>
    public static string LeadOf(Post post)
    {
        if (post.PreparedAt is not { } preparedAt) return string.Empty;
        var lead = post.ScheduledFor - preparedAt;
        var usual = PublishTimes.PrepareLead;
        return lead >= usual - TimeSpan.FromMinutes(1)
            ? string.Empty
            : $" Meta was asked to prepare it only {Math.Max(0, Math.Round(lead.TotalMinutes)).ToString(CultureInfo.InvariantCulture)} minutes before its time, not {usual.TotalMinutes:0}, because GeekAPI was not running when it should have asked.";
    }

    /// <summary>Said when a Reel is not ready at its time because it was prepared only then: the preparation ahead of it did not happen.</summary>
    public static string PreparedAtItsTime =>
        $" Meta was asked to prepare it only at its time, because the preparation {PublishTimes.PrepareLead.TotalMinutes:0} minutes ahead did not happen.";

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
public sealed class InstagramReelPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    private const string Network = "Instagram";

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Instagram && postType == PostTypes.ShortVideo;

    public bool NeedsPreparation => true;

    public async Task<string> PrepareAsync(PostForSending post, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var session = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!session.IsSuccess) throw new PostPreparationException(session.Error!);
        var container = await ContainerAsync(session.Value!, post.Post, ct).ConfigureAwait(false);
        return container.IsSuccess ? container.Value! : throw new PostPreparationException(container.Error!);
    }

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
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
        if (!status.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(status.ErrorCode, status.Error, ct).ConfigureAwait(false);
            return PublishFailures.NotSent($"Instagram did not say whether the Reel was ready. {status.Error}");
        }

        var code = Reels.StringOf(status.Value, "status_code");
        var detail = Reels.StringOf(status.Value, "status") is { } said ? $": {said}" : string.Empty;
        switch (code)
        {
            case "FINISHED":
                break;
            case "ERROR" or "EXPIRED":
                return PublishFailures.Rejected($"Instagram could not prepare the Reel ({code}{detail}).");
            case "PUBLISHED":
                return PublishFailures.MaybeSent(Network, "Instagram says the Reel's container was published already.");
            default:
                return PublishFailures.StillProcessing($"Instagram had not finished preparing the Reel: its status was {code ?? "not given"}{detail}.{lead}");
        }

        var accountPath = Uri.EscapeDataString(session.Account.PlatformAccountId);
        var allowance = await InstagramAllowance.CheckAsync(session, accountPath, ct).ConfigureAwait(false);
        if (allowance is not null) return PublishFailures.NotSent(allowance);

        var published = await session.Graph.PostWriteAsync($"{accountPath}/media_publish", session.Token,
            [new KeyValuePair<string, string>("creation_id", containerId)], ct).ConfigureAwait(false);
        if (!published.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(published.ErrorCode, published.Error, ct).ConfigureAwait(false);
            return published.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent(Network, $"Publishing the Reel on Instagram ended without a clear answer. {published.Error}")
                : PublishFailures.NotSent($"Instagram refused to publish the Reel. {published.Error}");
        }

        return Reels.StringOf(published.Value, "id") is { } id && Reels.IsMetaId(id)
            ? PublishOutcome.Done(id)
            : PublishFailures.MaybeSent(Network, "Instagram accepted the Reel and returned no id for it.");
    }

    internal async Task<Result<JsonElement>> PublishOnCallbackAsync(PostForSending post, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return Result<JsonElement>.Failure(opened.Error!, opened.ErrorCode!);
        var session = opened.Value!;

        var made = await ContainerAsync(session, post.Post, ct).ConfigureAwait(false);
        if (!made.IsSuccess) return Result<JsonElement>.Failure(made.Error!, made.ErrorCode!);

        var accountPath = Uri.EscapeDataString(session.Account.PlatformAccountId);
        var allowance = await InstagramAllowance.CheckAsync(session, accountPath, ct).ConfigureAwait(false);
        if (allowance is not null) return Result<JsonElement>.Failure(allowance, SocialFailureCodes.PlatformRejected);

        var published = await session.Graph.PostWriteAsync($"{accountPath}/media_publish", session.Token,
            [new KeyValuePair<string, string>("creation_id", made.Value!)], ct).ConfigureAwait(false);

        return published.IsSuccess
            ? (Reels.StringOf(published.Value, "id") is { } id && Reels.IsMetaId(id)
                ? Result<JsonElement>.Success(published.Value!)
                : Result<JsonElement>.Failure("Instagram accepted the Reel and returned no id for it.", SocialFailureCodes.OutcomeUnknown))
            : published;
    }

    /// <summary>The container Meta prepares the Reel in: its id, or why Instagram did not make one.</summary>
    private async Task<Result<string>> ContainerAsync(Reels.Session session, Post post, CancellationToken ct)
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
        if (!made.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(made.ErrorCode, made.Error, ct).ConfigureAwait(false);
            return Result<string>.Failure($"Instagram did not take the Reel to prepare. {made.Error}", made.ErrorCode!);
        }

        return Reels.StringOf(made.Value, "id") is { } id && Reels.IsMetaId(id)
            ? Result<string>.Success(id)
            : Result<string>.Failure("Instagram answered the Reel without a container id it could be read by.", SocialFailureCodes.PlatformRejected);
    }
}

/// <summary>
/// A <c>short_video</c> through a Facebook Page, as a Reel, as Meta's Reels Publishing page describes it (read 2026-12-02); written new,
/// GeekSocial has no Facebook Reel:
/// <list type="bullet">
/// <item>Prepare: <c>POST /{page-id}/video_reels</c> with <c>upload_phase=start</c>, which answers the video's id and its upload address,
/// then the hosted-file upload: <c>POST</c> to that address on <c>rupload.facebook.com</c> with <c>Authorization: OAuth {page token}</c>
/// and <c>file_url</c> (the media server's fetch address) as headers, answered <c>{"success": true}</c>. The video's id is the answer.</item>
/// <item>Publish: <c>GET /{video-id}?fields=status</c> once. Once the file is uploaded (<c>video_status: upload_complete</c> or
/// <c>ready</c>, or its uploading phase <c>complete</c>): <c>POST /{page-id}/video_reels</c> with <c>upload_phase=finish</c>, the
/// video's id, <c>video_state=PUBLISHED</c> and the description, answered <c>{"success": true}</c>; the video's id is the Reel's, and
/// Meta processes and publishes it after that. Meta's failures are refusals; an upload still under way fails as still processing.</item>
/// </list>
/// </summary>
/// <remarks>
/// Proven against Meta on 16 Dec 2026: a hosted file never reaches <c>ready</c> before the finish step. It stays at
/// <c>upload_complete</c> with its processing phase <c>not_started</c> (post a12c1b22, read 7 hours apart), because Meta starts
/// processing only when finish is called. See <see cref="FinishDecisionOf"/>.
/// </remarks>
public sealed class FacebookReelPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    private const string Network = "Facebook";

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Facebook && postType == PostTypes.ShortVideo;

    public bool NeedsPreparation => true;

    public async Task<string> PrepareAsync(PostForSending post, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var session = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!session.IsSuccess) throw new PostPreparationException(session.Error!);
        var video = await UploadAsync(session.Value!, post.Post, ct).ConfigureAwait(false);
        return video.IsSuccess ? video.Value! : throw new PostPreparationException(video.Error!);
    }

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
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
        if (!read.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(read.ErrorCode, read.Error, ct).ConfigureAwait(false);
            return PublishFailures.NotSent($"Facebook did not say whether the Reel was ready. {read.Error}");
        }

        var status = read.Value.ValueKind == JsonValueKind.Object && read.Value.TryGetProperty("status", out var found) ? found : default;
        var videoStatus = Reels.StringOf(status, "video_status");
        switch (FinishDecisionOf(status, videoStatus))
        {
            case FinishDecision.Finish:
                break;
            case FinishDecision.Rejected:
                return PublishFailures.Rejected($"Facebook could not prepare the Reel ({Describe(status, videoStatus)}).");
            case FinishDecision.AlreadyPublished:
                return PublishFailures.MaybeSent(Network, $"Facebook says the Reel was published already ({Describe(status, videoStatus)}).");
            default:
                return PublishFailures.StillProcessing($"Facebook had not finished receiving the Reel's file: {Describe(status, videoStatus)}.{lead}");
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
            await session.MarkIfAuthRefusedAsync(finished.ErrorCode, finished.Error, ct).ConfigureAwait(false);
            return finished.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent(Network, $"Publishing the Reel on Facebook ended without a clear answer. {finished.Error}")
                : PublishFailures.NotSent($"Facebook refused to publish the Reel. {finished.Error}");
        }

        if (!Reels.Succeeded(finished.Value))
            return PublishFailures.MaybeSent(Network, "Facebook answered the publish without saying it succeeded.");

        return await FirstCommentChainer.ChainFacebookAsync(scope.ServiceProvider, session, post.Post, videoId, ct).ConfigureAwait(false);
    }

    /// <summary>Starts the Reel's upload and has Meta fetch the clip from the media server: the video's id, or why not.</summary>
    private async Task<Result<string>> UploadAsync(Reels.Session session, Post post, CancellationToken ct)
    {
        var address = Reels.FetchAddress(media, signer, post);
        if (!address.IsSuccess) return Result<string>.Failure(address.Error!, address.ErrorCode!);

        var started = await session.Graph.PostFormAsync($"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/video_reels", session.Token,
            [new KeyValuePair<string, string>("upload_phase", "start")], ct).ConfigureAwait(false);
        if (!started.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(started.ErrorCode, started.Error, ct).ConfigureAwait(false);
            return Result<string>.Failure($"Facebook did not start the Reel's upload. {started.Error}", started.ErrorCode!);
        }

        if (Reels.StringOf(started.Value, "video_id") is not { } videoId || !Reels.IsMetaId(videoId))
            return Result<string>.Failure("Facebook started the Reel's upload without a video id it could be read by.", SocialFailureCodes.PlatformRejected);
        if (Reels.StringOf(started.Value, "upload_url") is not { } uploadAddress || !Uri.TryCreate(uploadAddress, UriKind.Absolute, out var uploadUrl))
            return Result<string>.Failure("Facebook started the Reel's upload without an upload address.", SocialFailureCodes.PlatformRejected);

        var fetched = await session.Graph.PostToUploadHostAsync(uploadUrl, session.Token,
            [new KeyValuePair<string, string>("file_url", address.Value!.AbsoluteUri)], ct).ConfigureAwait(false);
        if (!fetched.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(fetched.ErrorCode, fetched.Error, ct).ConfigureAwait(false);
            return Result<string>.Failure($"Facebook did not take the Reel's file. {fetched.Error}", fetched.ErrorCode!);
        }
        return Reels.Succeeded(fetched.Value)
            ? Result<string>.Success(videoId)
            : Result<string>.Failure("Facebook answered the Reel's file without saying it took it.", SocialFailureCodes.PlatformRejected);
    }

    internal enum FinishDecision { Finish, Rejected, AlreadyPublished, Wait }

    /// <summary>
    /// What the read status allows. Meta starts processing a Reel only once <c>upload_phase=finish</c> is called, so a video whose
    /// upload is complete (<c>upload_complete</c>, or its uploading phase <c>complete</c>) is finished as published: waiting for
    /// <c>ready</c> first waits forever, its processing phase stays <c>not_started</c>. <c>ready</c> is finished too. Meta's failures
    /// are refusals, a publishing phase already complete means it went out, and an upload still under way waits.
    /// </summary>
    internal static FinishDecision FinishDecisionOf(JsonElement status, string? videoStatus)
    {
        if (videoStatus is "error" or "expired" or "upload_failed") return FinishDecision.Rejected;
        if (PhaseOf(status, "uploading_phase") is "error" || PhaseOf(status, "processing_phase") is "error") return FinishDecision.Rejected;
        if (PhaseOf(status, "publishing_phase") is "complete" || videoStatus is "published") return FinishDecision.AlreadyPublished;
        if (videoStatus is "ready" or "upload_complete" || PhaseOf(status, "uploading_phase") is "complete") return FinishDecision.Finish;
        return FinishDecision.Wait;
    }

    private static string? PhaseOf(JsonElement status, string phase) =>
        status.ValueKind == JsonValueKind.Object && status.TryGetProperty(phase, out var value) ? Reels.StringOf(value, "status") : null;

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
