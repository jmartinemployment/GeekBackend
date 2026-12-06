using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>What a publisher answers for one post: published with the network's id for it, or failed with why.</summary>
public sealed record PublishOutcome(bool Published, string? PlatformPostId, string? Error)
{
    public static PublishOutcome Done(string? platformPostId) => new(true, platformPostId, null);

    public static PublishOutcome Failed(string error) => new(false, null, error);
}

/// <summary>
/// Sends one kind of post through one kind of account (plan, Step 6: "What can be published, and how"), when the post is released.
/// Whatever it cannot do it throws or answers as failed, with the reason.
/// </summary>
public interface IPostPublisher
{
    /// <summary>Whether this publisher sends a <paramref name="postType"/> through an account of <paramref name="accountPlatform"/>.</summary>
    bool Sends(string accountPlatform, string postType);

    Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct);
}

/// <summary>The publishers as the routes see them. A scheduled post sets no timer: it is sent when it is released (<see cref="IPostRelease"/>).</summary>
public interface IPublishSchedule
{
    /// <summary>Whether GeekAPI has a publisher for a <paramref name="postType"/> on <paramref name="network"/> (a draft's platform).</summary>
    bool Sends(string network, string postType);
}

/// <summary>
/// A person's release of a scheduled post: it is sent now, through the claim, send and finish that the sender runs for every send, and
/// answers the post as the send left it.
/// </summary>
public interface IPostRelease
{
    /// <summary>
    /// Sends the post now and answers it published, failed or not sent (a demo post). A post no longer scheduled is a conflict, and
    /// sends nothing: the claim takes only a scheduled post. A send whose outcome cannot be written is a failure, and the post stays
    /// publishing until its hold lapses.
    /// </summary>
    Task<Result<Post>> ReleaseAsync(Post post);
}

/// <summary>The publishing times, fixed by the plan.</summary>
public static class PublishTimes
{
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

/// <summary>Which publisher sends what.</summary>
public sealed class PostPublishers(IEnumerable<IPostPublisher> publishers)
{
    private readonly IReadOnlyList<IPostPublisher> _all = publishers.ToList();

    /// <summary>Whether any publisher sends a <paramref name="postType"/> on <paramref name="network"/> (a draft's platform).</summary>
    public bool Sends(string network, string postType) =>
        _all.Any(p => SocialAccountPlatforms.All.Any(a => SocialAccountPlatforms.Network(a) == network && p.Sends(a, postType)));

    public IPostPublisher? For(string accountPlatform, string postType) => _all.FirstOrDefault(p => p.Sends(accountPlatform, postType));
}

/// <summary>The publishers as the routes ask them: whether a kind of post is sent at all.</summary>
public sealed class PublishSchedule(PostPublishers publishers) : IPublishSchedule
{
    public bool Sends(string network, string postType) => publishers.Sends(network, postType);
}

/// <summary>
/// A post's send, by its release (<see cref="IPostRelease"/>): one atomic claim on its state and its time, held for
/// <see cref="PublishTimes.Hold"/>, and finished by this sender alone: published, or failed with the reason. Nothing is retried: a failed
/// post says why, and a person schedules it again. A post in the demo account's workspace is never sent: before anything else its
/// workspace is read, and a demo one ends <see cref="PostStatuses.NotSent"/> with no token read, no publisher asked and nothing sent
/// anywhere; a workspace that cannot be read fails the post with why. Every change is told to the screen, and a published or not sent
/// post's file is put to the staging rule. At GeekAPI's start it fails the posts whose hold an earlier start left, which may have been
/// sent, and arms nothing: no scheduled post is sent at a time.
/// </summary>
public sealed class PostSendWork(IServiceScopeFactory scopes, PostPublishers publishers, ILogger<PostSendWork> logger) : IScheduledWork, IPostRelease
{
    public const string KindName = "post-send";

    public const string StaleError =
        "GeekAPI stopped while this post was being sent, so it may have been published. Check the account before scheduling it again. It will not be sent again.";

    private readonly string _instance = Guid.NewGuid().ToString("N")[..12];

    public string Kind => KindName;

    /// <summary>Nothing is armed for a post, so none is ever late: a release is sent when it is asked for.</summary>
    public string? TooLate(TimeSpan late) => null;

    /// <summary>Fails every post whose sender's hold lapsed (it may have reached the network). Arms nothing: a scheduled post waits for its release.</summary>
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

        return Result<IReadOnlyList<ScheduledItem>>.Success(Array.Empty<ScheduledItem>());
    }

    public async Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct)
    {
        var scope = scopes.CreateAsyncScope();
        try
        {
            var store = scope.ServiceProvider.GetRequiredService<IPostSendingStore>();
            var notifier = scope.ServiceProvider.GetRequiredService<IPublishingNotifier>();
            var claimId = $"{_instance}-{Guid.NewGuid():N}";

            var claimed = await store.ClaimAsync(item.Id, new ClaimPostCommand(claimId, item.At, PublishTimes.HoldSeconds), ct).ConfigureAwait(false);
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
    /// A release: the claim is taken with the post's own time, which the caller has just read, so it takes only the post as it is; then
    /// the post is held, run and finished, with no late check, since a release is not a time. The caller's read is trusted for nothing
    /// else: a post that moved on since, or a second release, is a conflict and sends nothing. Once claimed the send runs to its outcome
    /// whoever asked for it, so the claim is always finished.
    /// </summary>
    public async Task<Result<Post>> ReleaseAsync(Post post)
    {
        // Not tied to the request that asked: a claim the request's abort cancelled after GeekRepository committed would leave the post
        // publishing with no sender, and the next start would fail it as possibly sent.
        var claim = await ClaimAsync(new ScheduledItem(KindName, post.Id, post.ScheduledFor), CancellationToken.None).ConfigureAwait(false);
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
    /// A post this sender holds. Its run decides whether it is a demo post, and its finish writes that; the sender calls the two once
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

            try
            {
                var sent = await publisher.PublishAsync(claimed, ct).ConfigureAwait(false);
                return sent.Published ? ScheduledOutcome.Succeeded(sent.PlatformPostId) : ScheduledOutcome.Failed(sent.Error!);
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

        public async Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct)
        {
            var post = claimed.Post;
            var notSent = _notSent && outcome.Done;
            var status = notSent ? PostStatuses.NotSent : outcome.Done ? PostStatuses.Published : PostStatuses.Failed;
            var finished = await store.FinishAsync(post.Id, new FinishPostCommand(
                claimId, status, outcome.Done && !notSent ? outcome.Result : null, outcome.Done ? null : outcome.Error), ct).ConfigureAwait(false);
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

            // A published or not sent post no longer needs its file: the staging rule clears it once it is in the library and nothing else
            // needs it.
            if (outcome.Done && post.MediaId is { } mediaId)
                await scope.ServiceProvider.GetRequiredService<IMediaStaging>().ClearIfDoneAsync(post.WorkspaceId, mediaId, ct).ConfigureAwait(false);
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
