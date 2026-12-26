using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Metrics;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// What a publisher answers for one post: published with the network's id for it, or failed with why, in words and as a
/// <see cref="PostFailureKinds"/> kind (<see cref="PostFailureKinds.Other"/> when it names none).
/// </summary>
public sealed record PublishOutcome(
    bool Published,
    string? PlatformPostId,
    string? Error,
    string? FailureKind = null,
    string? FirstCommentPlatformId = null,
    string? FirstCommentStatus = null)
{
    public static PublishOutcome Done(string? platformPostId, string? firstCommentPlatformId = null, string? firstCommentStatus = null) =>
        new(true, platformPostId, null, null, firstCommentPlatformId, firstCommentStatus);

    public static PublishOutcome Failed(string error, string? failureKind = null) => new(false, null, error, failureKind);
}

/// <summary>
/// Sends one kind of post through one kind of account (plan, Step 6: "What can be published, and how"). A publisher that needs Meta
/// to prepare the post first (a Reel) says so, and is asked to prepare it <see cref="PublishTimes.PrepareLead"/> before its time; it
/// answers Meta's id for what it prepared. Whatever it cannot do it throws or answers as failed, with the reason.
/// </summary>
public interface IPostPublisher
{
    /// <summary>Whether this publisher sends a <paramref name="postType"/> through an account of <paramref name="accountPlatform"/>.</summary>
    bool Sends(string accountPlatform, string postType);

    bool NeedsPreparation { get; }

    /// <summary>
    /// Whether Send now must wait until the preparation has happened. True for a Reel, whose video takes minutes to prepare; false
    /// for an Instagram graphic, which its send can make and check within seconds when no preparation happened.
    /// </summary>
    bool SendNowWaitsForPreparation => NeedsPreparation;

    Task<string> PrepareAsync(PostForSending post, CancellationToken ct);

    Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct);
}

/// <summary>The publishing schedule as the routes see it: a post just scheduled is watched, one unscheduled is forgotten.</summary>
public interface IPublishSchedule
{
    /// <summary>Whether GeekAPI has a publisher for a <paramref name="postType"/> on <paramref name="network"/> (a draft's platform).</summary>
    bool Sends(string network, string postType);

    /// <summary>Whether a <paramref name="postType"/> on <paramref name="network"/> is prepared ahead of its time (a Reel).</summary>
    bool NeedsPreparation(string network, string postType);

    /// <summary>Whether Send now refuses a <paramref name="postType"/> on <paramref name="network"/> until it has been prepared (a Reel).</summary>
    bool SendNowWaitsForPreparation(string network, string postType) => NeedsPreparation(network, postType);

    void Watch(SenderPost post);

    void Forget(Guid heldPostId);
}

/// <summary>
/// A person's Send now: the post is sent now, through the same claim, send and finish a timer would run, and the post is answered as the
/// send left it. It takes a scheduled post, or a failed one of a try-again kind (<see cref="PostFailureKinds.IsTryAgain"/>).
/// </summary>
public interface IPostRelease
{
    /// <summary>
    /// Sends the post now and answers it published, failed or not sent (a demo post). A post the claim does not take (moved on, sent,
    /// or failed in a way whose cause must be fixed) is a conflict, and sends nothing. A send whose outcome cannot be written is a
    /// failure, and the post stays publishing until its hold lapses, as a timer's does. Not tied to the request that asked: see
    /// <see cref="PostSendWork.ReleaseAsync"/>.
    /// </summary>
    Task<Result<Post>> ReleaseAsync(Post post);
}

/// <summary>The publishing schedule's times, fixed by the plan.</summary>
public static class PublishTimes
{
    /// <summary>A post this much past its time is not sent: it is failed as having missed its time.</summary>
    public static readonly TimeSpan LateLimit = TimeSpan.FromMinutes(15);

    /// <summary>How long before a Reel's time Meta is asked to fetch and prepare it.</summary>
    public static readonly TimeSpan PrepareLead = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Room for the calls around a send, beside the push itself: a token renewal, the channel check, the media lookup, opening the
    /// upload and the confirmation; or a LinkedIn or Meta send, a handful of calls each limited to two minutes at most.
    /// </summary>
    public static readonly TimeSpan CallsAllowance = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a claimed post is held: the longest send there is, the push of the largest Short GeekAPI sends, plus the calls around
    /// it. The hold is taken once and never renewed. It matters only to a later start, which fails a post whose hold lapsed as possibly
    /// sent; a hold that lapsed while its send still ran would fail a post that was published.
    /// </summary>
    public static readonly TimeSpan Hold = VpsMediaPushClient.PushLimit(YouTubeShortPublisher.LargestShortBytes) + CallsAllowance;

    public static int HoldSeconds => (int)Math.Ceiling(Hold.TotalSeconds);
}

/// <summary>
/// Schedule-time guard blocking dependent Short drafts whose <see cref="AgentRunDraft.AwaitingYouTubeUrl"/> flag is still set,
/// returning <see cref="PublishingFailureCodes.AwaitingYouTubeUrl"/> (<c>409 Conflict</c>) unless
/// <c>allowWithoutYouTubeUrl: true</c> is passed. Preserves <see cref="PublishTimes.LateLimit"/> and send-time checks untouched.
/// </summary>
public static class AwaitingYouTubeUrlGuard
{
    public const string RefusalMessage =
        "This draft is waiting for the parent YouTube video URL before it can be scheduled. Publish the YouTube video first or pass allowWithoutYouTubeUrl: true.";

    public static Result<Post>? Check(AgentRunDraft draft, bool allowWithoutYouTubeUrl) =>
        draft.AwaitingYouTubeUrl && !allowWithoutYouTubeUrl
            ? Result<Post>.Failure(RefusalMessage, PublishingFailureCodes.AwaitingYouTubeUrl)
            : null;
}

/// <summary>Which publisher sends what.</summary>
public sealed class PostPublishers(IEnumerable<IPostPublisher> publishers)
{
    private readonly IReadOnlyList<IPostPublisher> _all = publishers.ToList();

    /// <summary>Whether any publisher sends a <paramref name="postType"/> on <paramref name="network"/> (a draft's platform).</summary>
    public bool Sends(string network, string postType) =>
        _all.Any(p => SocialAccountPlatforms.All.Any(a => SocialAccountPlatforms.Network(a) == network && p.Sends(a, postType)));

    public bool NeedsPreparation(string network, string postType) =>
        _all.Any(p => p.NeedsPreparation && SocialAccountPlatforms.All.Any(a => SocialAccountPlatforms.Network(a) == network && p.Sends(a, postType)));

    public bool SendNowWaitsForPreparation(string network, string postType) =>
        _all.Any(p => p.SendNowWaitsForPreparation && SocialAccountPlatforms.All.Any(a => SocialAccountPlatforms.Network(a) == network && p.Sends(a, postType)));

    public IPostPublisher? For(string accountPlatform, string postType) => _all.FirstOrDefault(p => p.Sends(accountPlatform, postType));
}

/// <summary>
/// The publishing schedule on GeekAPI's <see cref="IScheduler"/>. A scheduled post is two kinds of work:
/// its send at its time (<see cref="PostSendWork"/>), and, for a post that needs preparing (a Reel), its preparation
/// <see cref="PublishTimes.PrepareLead"/> before (<see cref="ReelPrepareWork"/>). Watching a post again or forgetting it moves or
/// disposes both.
/// </summary>
public sealed class PublishSchedule(IScheduler scheduler, PostPublishers publishers) : IPublishSchedule
{
    /// <summary>A post as the sender needs it.</summary>
    public static SenderPost SenderOf(Post post) => new(
        post.Id, post.WorkspaceId, post.Status, post.Platform, post.PostType, post.ScheduledFor, post.PreparedAt, post.ClaimedUntil);

    /// <summary>The preparation's item for a scheduled post that needs one and has not had it; null otherwise.</summary>
    public static ScheduledItem? PreparationOf(SenderPost post, PostPublishers publishers) =>
        post.Status == PostStatuses.Scheduled && post.PreparedAt is null && publishers.NeedsPreparation(post.Platform, post.PostType)
            ? new ScheduledItem(ReelPrepareWork.KindName, post.Id, post.ScheduledFor - PublishTimes.PrepareLead)
            : null;

    public bool Sends(string network, string postType) => publishers.Sends(network, postType);

    public bool NeedsPreparation(string network, string postType) => publishers.NeedsPreparation(network, postType);

    public bool SendNowWaitsForPreparation(string network, string postType) => publishers.SendNowWaitsForPreparation(network, postType);

    public void Watch(SenderPost post)
    {
        if (post.Status != PostStatuses.Scheduled) return;
        scheduler.Watch(new ScheduledItem(PostSendWork.KindName, post.Id, post.ScheduledFor));
        if (PreparationOf(post, publishers) is { } preparation) scheduler.Watch(preparation);
        else scheduler.Forget(ReelPrepareWork.KindName, post.Id);
    }

    public void Forget(Guid heldPostId)
    {
        scheduler.Forget(PostSendWork.KindName, heldPostId);
        scheduler.Forget(ReelPrepareWork.KindName, heldPostId);
    }
}

/// <summary>
/// A post's send at its time. Taken by one atomic claim on its state and its time (a reschedule moves the time, so an old timer takes
/// nothing), held for <see cref="PublishTimes.Hold"/>, and finished by this sender alone: published, or failed with the reason. A post
/// more than <see cref="PublishTimes.LateLimit"/> late is failed as having missed its time. Nothing is retried: a failed post says why,
/// and a person schedules it again. A post in the demo account's workspace is never sent: before anything else its workspace is read,
/// and a demo one ends <see cref="PostStatuses.NotSent"/> with no token read, no publisher asked and nothing sent anywhere; a workspace
/// that cannot be read fails the post with why. Every change is told to the screen, and a published or not sent post's file is put to
/// the staging rule.
/// </summary>
public sealed class PostSendWork(IServiceScopeFactory scopes, PostPublishers publishers, ILogger<PostSendWork> logger) : IScheduledWork, IPostRelease
{
    public const string KindName = "post-send";

    public const string StaleError =
        "GeekAPI stopped while this post was being sent, so it may have been published. Check the account before scheduling it again. It will not be sent again.";

    private readonly string _instance = Guid.NewGuid().ToString("N")[..12];

    public string Kind => KindName;

    public string? TooLate(TimeSpan late) =>
        late > PublishTimes.LateLimit
            ? $"The post missed its time: GeekAPI reached it {Math.Round(late.TotalMinutes)} minutes late, and a post more than {PublishTimes.LateLimit.TotalMinutes:0} minutes late is not sent."
            : null;

    /// <summary>Fails every post whose sender's hold lapsed (it may have reached the network), then answers every scheduled post's send.</summary>
    public async Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPostSendingStore>();
        var notifier = scope.ServiceProvider.GetRequiredService<IPublishingNotifier>();

        var stale = await store.FailStaleAsync(new FailStalePostsCommand(StaleError), ct).ConfigureAwait(false);
        if (!stale.IsSuccess)
            return Result<IReadOnlyList<ScheduledItem>>.Failure($"The posts left being sent by an earlier start could not be failed: {stale.Error}", stale.ErrorCode!);

        foreach (var post in stale.Value!)
        {
            logger.LogError("Post {PostId} was being sent when GeekAPI stopped; it was failed and will not be sent again.", post.Id);
            await notifier.PostUpdatedAsync(post.WorkspaceId, post.Id, post.Status, ct).ConfigureAwait(false);
        }

        var posts = await store.ListForSenderAsync(ct).ConfigureAwait(false);
        if (!posts.IsSuccess)
            return Result<IReadOnlyList<ScheduledItem>>.Failure($"The scheduled posts could not be read: {posts.Error}", posts.ErrorCode!);

        IReadOnlyList<ScheduledItem> items = posts.Value!
            .Where(p => p.Status == PostStatuses.Scheduled)
            .Select(p => new ScheduledItem(KindName, p.Id, p.ScheduledFor))
            .ToList();
        return Result<IReadOnlyList<ScheduledItem>>.Success(items);
    }

    public Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct) => ClaimAsync(item, again: false, ct);

    /// <summary>A timer's claim, or with <paramref name="again"/> a Send now's on a failed post of a try-again kind.</summary>
    private async Task<ScheduledClaim> ClaimAsync(ScheduledItem item, bool again, CancellationToken ct)
    {
        var scope = scopes.CreateAsyncScope();
        try
        {
            var store = scope.ServiceProvider.GetRequiredService<IPostSendingStore>();
            var notifier = scope.ServiceProvider.GetRequiredService<IPublishingNotifier>();
            var claimId = $"{_instance}-{Guid.NewGuid():N}";

            var claimed = await store.ClaimAsync(item.Id, new ClaimPostCommand(claimId, item.At, PublishTimes.HoldSeconds, again), ct).ConfigureAwait(false);
            if (!claimed.IsSuccess)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
                return claimed.ErrorCode is StoreFailureCodes.Conflict or StoreFailureCodes.NotFound
                    ? ScheduledClaim.LeftAlone(claimed.Error!)
                    : ScheduledClaim.Failed(claimed.Error!);
            }

            await notifier.PostUpdatedAsync(claimed.Value!.Post.WorkspaceId, item.Id, PostStatuses.Publishing, ct).ConfigureAwait(false);
            return ScheduledClaim.Taken(new ClaimedPost(scope, store, notifier, publishers, claimed.Value!, claimId, logger));
        }
        catch
        {
            await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// A Send now: the claim a timer takes, with the post's own time, which the caller has just read, so the claim takes only the post as
    /// it is (or, for a failed post, only while it is still failed of a try-again kind); then held, run and finished as a timer's is,
    /// with no late check, since a Send now is not a time. The claim is the only thing the caller's read is trusted for: a post that moved
    /// on since, or a second Send now, is a conflict and sends nothing. Once claimed the send runs to its outcome whoever asked for it, so
    /// the claim is always finished.
    /// </summary>
    public async Task<Result<Post>> ReleaseAsync(Post post)
    {
        // Not tied to the request that asked: a claim the request's abort cancelled after GeekRepository committed would leave the post
        // publishing with no sender, and the next start would fail it as possibly sent.
        var again = post.Status == PostStatuses.Failed;
        var claim = await ClaimAsync(new ScheduledItem(KindName, post.Id, post.ScheduledFor), again, CancellationToken.None).ConfigureAwait(false);
        if (claim.Left is { } left) return Result<Post>.Failure(left, StoreFailureCodes.Conflict);
        if (claim.Error is { } error) return Result<Post>.Failure(error, StoreFailureCodes.StoreUnavailable);
        if (claim.Claimed is not ClaimedPost held)
            return Result<Post>.Failure("The post could not be claimed for its release.", StoreFailureCodes.StoreUnavailable);

        await using (held.ConfigureAwait(false))
        {
            var outcome = await held.RunAsync(CancellationToken.None).ConfigureAwait(false);
            await held.FinishAsync(outcome, CancellationToken.None).ConfigureAwait(false);
            return held.Finished is { } finished
                ? Result<Post>.Success(finished)
                : Result<Post>.Failure(
                    "The send's outcome could not be written, so the post stays publishing until its hold lapses. Nothing else was written.",
                    StoreFailureCodes.StoreUnavailable);
        }
    }

    /// <summary>
    /// A post this sender holds. Its run decides whether it is a demo post, and its finish writes that; the scheduler calls the two once
    /// each, in that order.
    /// </summary>
    private sealed class ClaimedPost(
        AsyncServiceScope scope,
        IPostSendingStore store,
        IPublishingNotifier notifier,
        PostPublishers publishers,
        PostForSending claimed,
        string claimId,
        ILogger logger) : IClaimedItem
    {
        private bool _notSent;
        private string? _firstCommentPlatformId;
        private string? _firstCommentStatus;

        /// <summary>The post as its finish wrote it; null until the finish is written.</summary>
        public Post? Finished { get; private set; }

        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            var post = claimed.Post;
            var demo = await DemoPost.IsAsync(scope.ServiceProvider, post.WorkspaceId, ct).ConfigureAwait(false);
            if (!demo.IsSuccess)
                return ScheduledOutcome.Failed($"Whether this post is the demo account's could not be read, so it was not sent: {demo.Error}");
            if (demo.Value)
            {
                _notSent = true;
                return ScheduledOutcome.Succeeded(null);
            }

            if (claimed.Account.Status != SocialAccountStatuses.Connected)
                return ScheduledOutcome.Failed($"The account must be connected again: {claimed.Account.StatusReason}");
            var publisher = publishers.For(claimed.Account.Platform, post.PostType);
            if (publisher is null)
                return ScheduledOutcome.Failed($"GeekAPI has no way to send a {post.PostType} through a {claimed.Account.Platform} account.");

            // Pre-publish content hash & UnifiedCopyGuardrail verification gate (fail-closed before external dispatch).
            if (await VerifyBeforePublishAsync(post, ct).ConfigureAwait(false) is { } blocked)
                return blocked;

            try
            {
                var sent = await publisher.PublishAsync(claimed, ct).ConfigureAwait(false);
                _firstCommentPlatformId = sent.FirstCommentPlatformId;
                _firstCommentStatus = sent.FirstCommentStatus;
                return sent.Published ? ScheduledOutcome.Succeeded(sent.PlatformPostId) : ScheduledOutcome.Failed(sent.Error!, sent.FailureKind);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Publishing post {PostId} threw.", post.Id);
                return ScheduledOutcome.Failed($"Sending the post failed partway ({ex.GetType().Name}), so it may have been published. Check the account before scheduling it again.");
            }
        }

        private async Task<ScheduledOutcome?> VerifyBeforePublishAsync(Post post, CancellationToken ct)
        {
            var stepFailures = scope.ServiceProvider.GetService<IPublishingStepFailureStore>();

            if (!string.IsNullOrWhiteSpace(post.ValidationContentHash))
            {
                var expectedHash = UnifiedCopyGuardrail.ComputeContentHash(post.Platform, "bodyText", post.BodyText);
                if (!string.Equals(expectedHash, post.ValidationContentHash.Trim(), StringComparison.Ordinal))
                {
                    const string reason = "Pre-publish hash verification failed: post content does not match the approved validation hash. Nothing was sent.";
                    await RecordStepFailureAsync(stepFailures, post, "pre_publish_hash_gate", PublishingFailureCodes.ContentHashMismatch, reason, ct).ConfigureAwait(false);
                    return ScheduledOutcome.Failed(reason, PostFailureKinds.Rejected);
                }
            }

            var policy = WorkspaceBrandPolicy.Empty;
            var brandStore = scope.ServiceProvider.GetService<IBrandBrainStore>();
            if (brandStore is not null)
            {
                var profile = await brandStore.GetBaseProfileAsync(post.WorkspaceId, ct).ConfigureAwait(false);
                if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
                {
                    var reason = $"Pre-publish Brand Brain check failed closed because Brand Brain could not be read: {profile.Error}";
                    await RecordStepFailureAsync(stepFailures, post, "pre_publish_guardrail_gate", PublishingFailureCodes.CopyGuardrailBlocked, reason, ct).ConfigureAwait(false);
                    return ScheduledOutcome.Failed(reason, PostFailureKinds.Rejected);
                }

                var rules = await brandStore.ListPolicyRulesAsync(post.WorkspaceId, profile.IsSuccess ? profile.Value!.Id : null, activeOnly: true, ct).ConfigureAwait(false);
                if (!rules.IsSuccess)
                {
                    var reason = $"Pre-publish Brand Brain check failed closed because policy rules could not be read: {rules.Error}";
                    await RecordStepFailureAsync(stepFailures, post, "pre_publish_guardrail_gate", PublishingFailureCodes.CopyGuardrailBlocked, reason, ct).ConfigureAwait(false);
                    return ScheduledOutcome.Failed(reason, PostFailureKinds.Rejected);
                }

                policy = WorkspaceBrandPolicy.FromBrandBrain(profile.IsSuccess ? profile.Value : null, rules.Value);
            }

            var violations = new List<CopyViolation>();
            var bodyReport = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(post.Platform, "bodyText", post.BodyText, EnforcePiiChecks: true),
                policy);
            violations.AddRange(bodyReport.Violations);

            if (!string.IsNullOrWhiteSpace(post.Title))
            {
                var titleField = string.Equals(post.Platform, PostPlatforms.YouTube, StringComparison.OrdinalIgnoreCase)
                    ? "youtubeTitle"
                    : "title";
                var titleReport = UnifiedCopyGuardrail.Evaluate(
                    new CopyGuardrailInput(post.Platform, titleField, post.Title, EnforcePiiChecks: true),
                    policy);
                violations.AddRange(titleReport.Violations);
            }

            var blockers = violations
                .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
                .ToList();
            if (blockers.Count > 0)
            {
                var reason = $"Pre-publish copy guardrail blocked send: {string.Join(" ", blockers.Select(v => v.Message))}";
                await RecordStepFailureAsync(stepFailures, post, "pre_publish_guardrail_gate", PublishingFailureCodes.CopyGuardrailBlocked, reason, ct).ConfigureAwait(false);
                return ScheduledOutcome.Failed(reason, PostFailureKinds.Rejected);
            }

            return null;
        }

        private async Task RecordStepFailureAsync(
            IPublishingStepFailureStore? stepFailures,
            Post post,
            string stepName,
            string errorCode,
            string errorMessage,
            CancellationToken ct)
        {
            if (stepFailures is null) return;
            try
            {
                await stepFailures.RecordAsync(new RecordPublishingStepFailureCommand(
                    post.WorkspaceId,
                    stepName,
                    errorCode,
                    DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not record step failure {StepName} for post {PostId}.", stepName, post.Id);
            }
        }

        public async Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct)
        {
            var post = claimed.Post;
            var notSent = _notSent && outcome.Done;
            var status = notSent ? PostStatuses.NotSent : outcome.Done ? PostStatuses.Published : PostStatuses.Failed;
            var finished = await store.FinishAsync(post.Id, new FinishPostCommand(
                claimId, status, outcome.Done && !notSent ? outcome.Result : null, outcome.Done ? null : outcome.Error,
                outcome.Done ? null : KindOf(outcome),
                outcome.Done && !notSent ? _firstCommentPlatformId : null,
                outcome.Done && !notSent ? _firstCommentStatus : null), ct).ConfigureAwait(false);
            if (!finished.IsSuccess)
            {
                logger.LogCritical(
                    "Post {PostId} was {Outcome} but that could not be written: {Error}. The post stays publishing until its hold lapses, then fails as possibly published.",
                    post.Id, outcome.Done ? status : $"failed ({outcome.Error})", finished.Error);
                return;
            }

            Finished = finished.Value;
            if (notSent) logger.LogInformation("Post {PostId} is the demo account's: its time came and it was not sent.", post.Id);
            else if (outcome.Done) logger.LogInformation("Post {PostId} was published as {PlatformPostId}.", post.Id, outcome.Result);
            else logger.LogWarning("Post {PostId} failed: {Error}", post.Id, outcome.Error);
            await notifier.PostUpdatedAsync(post.WorkspaceId, post.Id, finished.Value!.Status, ct).ConfigureAwait(false);

            if (status == PostStatuses.Failed)
            {
                var alertMailer = scope.ServiceProvider.GetService<GeekAPI.Services.Publishing.Notifications.PublishingAlertMailer>();
                if (alertMailer is not null)
                {
                    await alertMailer.SendFailedPostAlertAsync(post.WorkspaceId, finished.Value!, outcome.Error, CancellationToken.None).ConfigureAwait(false);
                }
            }

            // Enqueue the 5 single-shot metric checkpoints (t_1h..t_30d) on Scheduler.cs for non-demo published posts (zero polling).
            if (!notSent && outcome.Done && !string.IsNullOrWhiteSpace(finished.Value.PlatformPostId))
            {
                var metricScheduler = scope.ServiceProvider.GetService<IMetricSyncScheduler>();
                if (metricScheduler is not null)
                {
                    try
                    {
                        var publishedAt = finished.Value.PublishedAt ?? DateTimeOffset.UtcNow;
                        await metricScheduler.EnqueueForPublishedPostAsync(post.WorkspaceId, post.Id, publishedAt, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "Could not enqueue single-shot metric sync checkpoints for published post {PostId}.", post.Id);
                    }
                }
            }

            // A published or not sent post no longer needs its file: the staging rule clears it once it is in the library and nothing else
            // needs it.
            if (outcome.Done && post.MediaId is { } mediaId)
                await scope.ServiceProvider.GetRequiredService<IMediaStaging>().ClearIfDoneAsync(post.WorkspaceId, mediaId, ct).ConfigureAwait(false);
        }

        /// <summary>A failure's kind as the post keeps it: a missed time, the publisher's own kind, or other.</summary>
        private static string KindOf(ScheduledOutcome outcome) => outcome.Kind switch
        {
            ScheduledOutcome.MissedTime => PostFailureKinds.MissedTime,
            { } kind when PostFailureKinds.All.Contains(kind) => kind,
            _ => PostFailureKinds.Other,
        };

        public ValueTask DisposeAsync() => scope.DisposeAsync();
    }
}

/// <summary>
/// A Reel's preparation, <see cref="PublishTimes.PrepareLead"/> before its time: Meta is asked to fetch and prepare it, and Meta's id is
/// kept. Taken only while the post is still scheduled for the time it was armed for; one moved, unscheduled or deleted since finishes
/// as nothing to do. Kept only while the post is still scheduled for that time and unprepared, so a preparation that finishes after a
/// reschedule keeps nothing. A preparation that fails is said, and the send prepares the Reel at its time instead. A Reel in the demo
/// account's workspace is never prepared: Meta is not asked anything, and its send ends it not sent.
/// </summary>
public sealed class ReelPrepareWork(IServiceScopeFactory scopes, PostPublishers publishers, ILogger<ReelPrepareWork> logger) : IScheduledWork
{
    public const string KindName = "reel-prepare";

    public string Kind => KindName;

    /// <summary>However late, a preparation still runs: the send at the post's own time decides whether the post is late.</summary>
    public string? TooLate(TimeSpan late) => null;

    public async Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var posts = await scope.ServiceProvider.GetRequiredService<IPostSendingStore>().ListForSenderAsync(ct).ConfigureAwait(false);
        if (!posts.IsSuccess)
            return Result<IReadOnlyList<ScheduledItem>>.Failure($"The posts to prepare could not be read: {posts.Error}", posts.ErrorCode!);

        IReadOnlyList<ScheduledItem> items = posts.Value!
            .Select(p => PublishSchedule.PreparationOf(p, publishers))
            .OfType<ScheduledItem>()
            .ToList();
        return Result<IReadOnlyList<ScheduledItem>>.Success(items);
    }

    public async Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct)
    {
        var scope = scopes.CreateAsyncScope();
        try
        {
            var store = scope.ServiceProvider.GetRequiredService<IPostSendingStore>();
            var scheduledFor = item.At + PublishTimes.PrepareLead;
            var read = await store.ReadScheduledAsync(item.Id, new ReadScheduledPostCommand(scheduledFor), ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
                return read.ErrorCode == StoreFailureCodes.NotFound
                    ? ScheduledClaim.LeftAlone($"Post {item.Id} moved, was unscheduled or was deleted before it was prepared.")
                    : ScheduledClaim.Failed(read.Error!);
            }

            return ScheduledClaim.Taken(new ClaimedPreparation(scope, store, publishers, read.Value!, scheduledFor, logger));
        }
        catch
        {
            await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ClaimedPreparation(
        AsyncServiceScope scope,
        IPostSendingStore store,
        PostPublishers publishers,
        PostForSending post,
        DateTimeOffset scheduledFor,
        ILogger logger) : IClaimedItem
    {
        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            var publisher = publishers.For(post.Account.Platform, post.Post.PostType);
            if (publisher is not { NeedsPreparation: true }) return ScheduledOutcome.Succeeded(null);

            var demo = await DemoPost.IsAsync(scope.ServiceProvider, post.Post.WorkspaceId, ct).ConfigureAwait(false);
            if (!demo.IsSuccess)
                return ScheduledOutcome.Failed($"Whether this Reel is the demo account's could not be read, so Meta was not asked to prepare it: {demo.Error}");
            if (demo.Value) return ScheduledOutcome.Succeeded(null);

            try
            {
                return ScheduledOutcome.Succeeded(await publisher.PrepareAsync(post, ct).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Preparing post {PostId} threw.", post.Post.Id);
                return ScheduledOutcome.Failed($"{ex.GetType().Name}: {ex.Message}");
            }
        }

        public async Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct)
        {
            var id = post.Post.Id;
            if (!outcome.Done)
            {
                logger.LogError("Post {PostId} could not be prepared: {Error}. It is prepared at its time instead.", id, outcome.Error);
                return;
            }

            if (outcome.Result is not { } platformMediaId) return;
            var kept = await store.PrepareAsync(id, new PreparePostCommand(scheduledFor, platformMediaId), ct).ConfigureAwait(false);
            if (kept.IsSuccess) return;
            if (kept.ErrorCode is StoreFailureCodes.Conflict or StoreFailureCodes.NotFound)
                logger.LogInformation("Post {PostId} moved or was prepared while Meta prepared it as {PlatformMediaId}; nothing was kept: {Error}", id, platformMediaId, kept.Error);
            else
                logger.LogError("Post {PostId} was prepared at the network as {PlatformMediaId}, but that could not be kept: {Error}. It is prepared at its time instead.", id, platformMediaId, kept.Error);
        }

        public ValueTask DisposeAsync() => scope.DisposeAsync();
    }
}

/// <summary>
/// Whether a post is the demo account's: its workspace is read and <c>Workspace.Demo</c> answered. A workspace that cannot be read is a
/// failure, never "not the demo".
/// </summary>
internal static class DemoPost
{
    public static async Task<Result<bool>> IsAsync(IServiceProvider services, Guid workspaceId, CancellationToken ct)
    {
        var workspace = await services.GetRequiredService<IWorkspaceStore>().GetAsync(workspaceId, ct).ConfigureAwait(false);
        return workspace.IsSuccess
            ? Result<bool>.Success(workspace.Value!.Demo)
            : Result<bool>.Failure(workspace.Error ?? "The workspace could not be read.", workspace.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
    }
}
