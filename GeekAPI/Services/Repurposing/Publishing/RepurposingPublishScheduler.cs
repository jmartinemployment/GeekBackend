using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;

namespace GeekAPI.Services.Repurposing.Publishing;

/// <summary>What a publisher answers for one post: published with the network's id for it, or failed with why.</summary>
public sealed record PublishOutcome(bool Published, string? PlatformPostId, string? Error)
{
    public static PublishOutcome Done(string? platformPostId) => new(true, platformPostId, null);

    public static PublishOutcome Failed(string error) => new(false, null, error);
}

/// <summary>
/// Sends one kind of post through one kind of account (plan, Step 6: "What can be published, and how"). A publisher that needs Meta
/// to prepare the post first (a Reel) says so, and is asked to prepare it <see cref="RepurposingPublishScheduler.PrepareLead"/> before
/// its time; it answers Meta's id for what it prepared. Whatever it cannot do it throws or answers as failed, with the reason.
/// </summary>
public interface IHeldPostPublisher
{
    /// <summary>Whether this publisher sends a <paramref name="postType"/> through an account of <paramref name="accountPlatform"/>.</summary>
    bool Sends(string accountPlatform, string postType);

    bool NeedsPreparation { get; }

    Task<string> PrepareAsync(HeldPostForSending post, CancellationToken ct);

    Task<PublishOutcome> PublishAsync(HeldPostForSending post, CancellationToken ct);
}

/// <summary>The publish scheduler as the routes see it: a post just scheduled is armed, one unscheduled is disarmed.</summary>
public interface IPublishSchedule
{
    /// <summary>Whether GeekAPI has a publisher for a <paramref name="postType"/> on <paramref name="network"/> (a held post's platform).</summary>
    bool Sends(string network, string postType);

    void Watch(SenderHeldPost post);

    void Forget(Guid heldPostId);
}

/// <summary>The scheduler's times, fixed by the plan; a test may shorten them.</summary>
public sealed record PublishSchedulerSettings(TimeSpan StartDelay, int ClaimSeconds, TimeSpan RenewEvery)
{
    /// <summary>A post this much past its time is not sent: it is failed as having missed its time.</summary>
    public static readonly TimeSpan LateLimit = TimeSpan.FromMinutes(15);

    /// <summary>How long before a Reel's time Meta is asked to fetch and prepare it.</summary>
    public static readonly TimeSpan PrepareLead = TimeSpan.FromMinutes(30);

    /// <summary>A start that could not read the posts tries again this much later, and says so each time.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    /// <summary>After the deploy overlap, as the workflow worker's sweep waits (<see cref="RepurposeWorkerSettings.SweepDelay"/>).</summary>
    public static PublishSchedulerSettings From(RepurposeWorkerSettings worker) =>
        new(worker.SweepDelay, RepurposeWorkerSettings.DefaultLeaseSeconds, RepurposeWorkerSettings.DefaultRenewEvery);
}

/// <summary>
/// The publish scheduler (plan, Step 6: "Scheduling"). One single-shot timer per scheduled post, with no polling; for a post that
/// needs preparing (a Reel), a second timer <see cref="PublishSchedulerSettings.PrepareLead"/> before its time. The timers are rebuilt
/// from GeekRepository once per start, after the deploy overlap, so a post scheduled on the outgoing instance is not lost; before that,
/// every post whose sender's hold lapsed is failed, never sent again, because it may have reached the network.
/// <para>
/// At its time a post is taken by one atomic claim on its state and its time (a reschedule moves the time, so an old timer takes
/// nothing), held while it is sent by renewing the claim, and finished by this sender alone: published, or failed with the reason. A
/// post more than <see cref="PublishSchedulerSettings.LateLimit"/> late is failed as having missed its time. Nothing is retried: a
/// failed post says why, and a person schedules it again. Every change is told to the screen.
/// </para>
/// </summary>
public sealed class RepurposingPublishScheduler(
    IServiceScopeFactory scopes,
    IEnumerable<IHeldPostPublisher> publishers,
    PublishSchedulerSettings settings,
    TimeProvider clock,
    ILogger<RepurposingPublishScheduler> logger) : BackgroundService, IPublishSchedule
{
    public const string StaleError =
        "GeekAPI stopped while this post was being sent, so it may have been published. Check the account before scheduling it again. It will not be sent again.";

    private readonly IReadOnlyList<IHeldPostPublisher> _publishers = publishers.ToList();
    private readonly string _instance = Guid.NewGuid().ToString("N")[..12];
    private readonly object _gate = new();
    private readonly Dictionary<(Guid Post, bool Prepare), (ITimer Timer, long Generation)> _timers = new();
    private long _generation;
    private CancellationToken _stopping = CancellationToken.None;

    /// <summary>A scheduled post as the sender needs it. A scheduled post always has its time (the migration checks it).</summary>
    public static SenderHeldPost SenderOf(HeldPost post) => new(
        post.Id, post.TenantId, post.Status, post.Platform, post.PostType,
        post.ScheduledFor ?? throw new InvalidOperationException($"Held post {post.Id} is {post.Status} without a time."),
        post.PreparedAt, post.ClaimedUntil);

    /// <summary>The longest one timer is set for; a time further ahead is reached in steps of this.</summary>
    public static readonly TimeSpan LongestTimer = TimeSpan.FromDays(7);

    /// <summary>The timers armed now, for the tests.</summary>
    public int Armed
    {
        get { lock (_gate) return _timers.Count; }
    }

    /// <summary>
    /// Arms a scheduled post's timers, replacing any it had: the send at its time, and the preparation before it when its publisher
    /// needs one and it is not prepared yet. Called by the schedule route after a schedule, and at each start.
    /// </summary>
    public void Watch(SenderHeldPost post)
    {
        if (post.Status != HeldPostStatuses.Scheduled) return;
        Arm(post, prepare: false, post.ScheduledFor);
        if (post.PreparedAt is null && NeedsPreparation(post.Platform, post.PostType))
            Arm(post, prepare: true, post.ScheduledFor - PublishSchedulerSettings.PrepareLead);
        else
            Disarm(post.Id, prepare: true);
    }

    /// <summary>Disarms a post's timers: it was unscheduled, deleted, or its account was disconnected.</summary>
    public void Forget(Guid heldPostId)
    {
        Disarm(heldPostId, prepare: false);
        Disarm(heldPostId, prepare: true);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try
        {
            await Task.Delay(settings.StartDelay, clock, stoppingToken).ConfigureAwait(false);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (await ReloadAsync(stoppingToken).ConfigureAwait(false)) return;
                await Task.Delay(PublishSchedulerSettings.RetryAfter, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Fails lapsed holds, then arms every scheduled post. False, and said in the log, when GeekRepository could not answer.</summary>
    private async Task<bool> ReloadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IHeldPostSendingStore>();
        var notifier = scope.ServiceProvider.GetRequiredService<IRepurposeProgressNotifier>();

        var stale = await store.FailStaleAsync(new FailStaleHeldPostsCommand(StaleError), ct).ConfigureAwait(false);
        if (!stale.IsSuccess)
        {
            logger.LogError("The posts left being sent by an earlier start could not be failed: {Error}. Tried again in {Minutes} minutes; nothing is sent until then.",
                stale.Error, PublishSchedulerSettings.RetryAfter.TotalMinutes);
            return false;
        }

        foreach (var post in stale.Value!)
        {
            logger.LogError("Held post {HeldPostId} was being sent when GeekAPI stopped; it was failed and will not be sent again.", post.Id);
            await notifier.HeldPostUpdatedAsync(post.TenantId, post.Id, post.Status, ct).ConfigureAwait(false);
        }

        var posts = await store.ListForSenderAsync(ct).ConfigureAwait(false);
        if (!posts.IsSuccess)
        {
            logger.LogError("The scheduled posts could not be read: {Error}. Tried again in {Minutes} minutes; nothing is sent until then.",
                posts.Error, PublishSchedulerSettings.RetryAfter.TotalMinutes);
            return false;
        }

        var scheduled = posts.Value!.Where(p => p.Status == HeldPostStatuses.Scheduled).ToList();
        foreach (var post in scheduled) Watch(post);
        logger.LogInformation("The publish scheduler armed {Count} scheduled posts.", scheduled.Count);
        return true;
    }

    public bool Sends(string network, string postType) =>
        _publishers.Any(p => SocialAccountPlatforms.All.Any(a => SocialAccountPlatforms.Network(a) == network && p.Sends(a, postType)));

    private bool NeedsPreparation(string network, string postType) =>
        _publishers.Any(p => p.NeedsPreparation && SocialAccountPlatforms.All.Any(a => SocialAccountPlatforms.Network(a) == network && p.Sends(a, postType)));

    private IHeldPostPublisher? PublisherFor(string accountPlatform, string postType) =>
        _publishers.FirstOrDefault(p => p.Sends(accountPlatform, postType));

    private void Arm(SenderHeldPost post, bool prepare, DateTimeOffset at)
    {
        lock (_gate) ArmLocked(post, prepare, at);
    }

    /// <summary>
    /// Sets the timer for <paramref name="at"/>, or for <see cref="LongestTimer"/> when that is sooner: a .NET timer refuses a due
    /// time past about 49 days, so a post further ahead is reached in steps, each re-armed by <see cref="Fire"/>. Called under the gate.
    /// </summary>
    private void ArmLocked(SenderHeldPost post, bool prepare, DateTimeOffset at)
    {
        var due = at - clock.GetUtcNow();
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (due > LongestTimer) due = LongestTimer;

        var key = (post.Id, prepare);
        if (_timers.Remove(key, out var previous)) previous.Timer.Dispose();
        // The generation, not the timer, names this arming. The timer is stored before it is started, so one due at once, which a
        // clock may fire on this very thread, finds itself armed.
        var generation = ++_generation;
        var timer = clock.CreateTimer(_ => Fire(post, prepare, at, generation), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timers[key] = (timer, generation);
        timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Disarm(Guid heldPostId, bool prepare)
    {
        lock (_gate)
        {
            if (_timers.Remove((heldPostId, prepare), out var armed)) armed.Timer.Dispose();
        }
    }

    private void Fire(SenderHeldPost post, bool prepare, DateTimeOffset at, long generation)
    {
        lock (_gate)
        {
            if (!_timers.TryGetValue((post.Id, prepare), out var armed) || armed.Generation != generation) return;
            // A step towards a time further ahead than one timer reaches: armed again, in place, so no Watch can slip in between.
            if (clock.GetUtcNow() < at)
            {
                ArmLocked(post, prepare, at);
                return;
            }

            _timers.Remove((post.Id, prepare));
            armed.Timer.Dispose();
        }

        _ = Task.Run(() => prepare ? PrepareAsync(post, _stopping) : SendAsync(post, _stopping), CancellationToken.None);
    }

    /// <summary>Asks Meta to prepare a scheduled Reel and keeps Meta's id. A failure is said; the send prepares it again at its time.</summary>
    internal async Task PrepareAsync(SenderHeldPost post, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IHeldPostSendingStore>();
            var read = await store.ReadScheduledAsync(post.Id, new ReadScheduledHeldPostCommand(post.ScheduledFor), ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                if (read.ErrorCode == RepurposingFailureCodes.NotFound)
                    logger.LogInformation("Held post {HeldPostId} moved before it was prepared.", post.Id);
                else
                    logger.LogError("Held post {HeldPostId} could not be read to prepare it: {Error}. It is prepared at its time instead.", post.Id, read.Error);
                return;
            }

            var publisher = PublisherFor(read.Value!.Account.Platform, read.Value.Post.PostType);
            if (publisher is not { NeedsPreparation: true }) return;
            var platformMediaId = await publisher.PrepareAsync(read.Value, ct).ConfigureAwait(false);
            var kept = await store.PrepareAsync(post.Id, new PrepareHeldPostCommand(post.ScheduledFor, platformMediaId), ct).ConfigureAwait(false);
            if (!kept.IsSuccess)
                logger.LogError("Held post {HeldPostId} was prepared at the network as {PlatformMediaId}, but that could not be kept: {Error}.", post.Id, platformMediaId, kept.Error);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Held post {HeldPostId} could not be prepared; it is prepared at its time instead.", post.Id);
        }
    }

    /// <summary>Claims the post, sends it while holding the claim, and finishes it with what happened.</summary>
    internal async Task SendAsync(SenderHeldPost post, CancellationToken ct)
    {
        var tenantId = post.TenantId;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IHeldPostSendingStore>();
            var notifier = scope.ServiceProvider.GetRequiredService<IRepurposeProgressNotifier>();
            var claimId = $"{_instance}-{Guid.NewGuid():N}";

            var claimed = await store.ClaimAsync(post.Id, new ClaimHeldPostCommand(claimId, post.ScheduledFor, settings.ClaimSeconds), ct).ConfigureAwait(false);
            if (!claimed.IsSuccess)
            {
                if (claimed.ErrorCode is RepurposingFailureCodes.Conflict or RepurposingFailureCodes.NotFound)
                    logger.LogInformation("Held post {HeldPostId} was not sent here: {Error}", post.Id, claimed.Error);
                else
                {
                    logger.LogError("Held post {HeldPostId} could not be claimed: {Error}. It is looked at again in {Minutes} minutes.", post.Id, claimed.Error, PublishSchedulerSettings.RetryAfter.TotalMinutes);
                    Arm(post, prepare: false, clock.GetUtcNow() + PublishSchedulerSettings.RetryAfter);
                }
                return;
            }

            await notifier.HeldPostUpdatedAsync(tenantId, post.Id, HeldPostStatuses.Publishing, ct).ConfigureAwait(false);
            var outcome = await SendClaimedAsync(store, claimed.Value!, claimId, ct).ConfigureAwait(false);
            var finished = await store.FinishAsync(post.Id, new FinishHeldPostCommand(
                claimId, outcome.Published ? HeldPostStatuses.Published : HeldPostStatuses.Failed, outcome.Published ? outcome.PlatformPostId : null,
                outcome.Published ? null : outcome.Error), CancellationToken.None).ConfigureAwait(false);
            if (!finished.IsSuccess)
            {
                logger.LogCritical(
                    "Held post {HeldPostId} was {Outcome} at the network but that could not be written: {Error}. The post stays publishing until its hold lapses, then fails as possibly published.",
                    post.Id, outcome.Published ? "published" : $"refused ({outcome.Error})", finished.Error);
                return;
            }

            if (outcome.Published) logger.LogInformation("Held post {HeldPostId} was published as {PlatformPostId}.", post.Id, outcome.PlatformPostId);
            else logger.LogWarning("Held post {HeldPostId} failed: {Error}", post.Id, outcome.Error);
            await notifier.HeldPostUpdatedAsync(tenantId, post.Id, finished.Value!.Status, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Sending held post {HeldPostId} failed before its outcome could be written; its hold lapses and it fails as possibly published.", post.Id);
        }
    }

    /// <summary>What sending the claimed post came to. The claim is renewed while the publisher works; a lost claim stops nothing already sent.</summary>
    private async Task<PublishOutcome> SendClaimedAsync(IHeldPostSendingStore store, HeldPostForSending claimed, string claimId, CancellationToken ct)
    {
        var post = claimed.Post;
        var late = clock.GetUtcNow() - post.ScheduledFor!.Value;
        if (late > PublishSchedulerSettings.LateLimit)
            return PublishOutcome.Failed($"The post missed its time: GeekAPI reached it {Math.Round(late.TotalMinutes)} minutes late, and a post more than {PublishSchedulerSettings.LateLimit.TotalMinutes:0} minutes late is not sent.");
        if (claimed.Account.Status != SocialAccountStatuses.Connected)
            return PublishOutcome.Failed($"The account must be connected again: {claimed.Account.StatusReason}");
        var publisher = PublisherFor(claimed.Account.Platform, post.PostType);
        if (publisher is null)
            return PublishOutcome.Failed($"GeekAPI has no way to send a {post.PostType} through a {claimed.Account.Platform} account.");

        using var renewing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var renewal = RenewWhileSendingAsync(store, post.Id, claimId, renewing.Token);
        try
        {
            return await publisher.PublishAsync(claimed, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Publishing held post {HeldPostId} threw.", post.Id);
            return PublishOutcome.Failed($"Sending the post failed partway ({ex.GetType().Name}), so it may have been published. Check the account before scheduling it again.");
        }
        finally
        {
            await renewing.CancelAsync().ConfigureAwait(false);
            await renewal.ConfigureAwait(false);
        }
    }

    private async Task RenewWhileSendingAsync(IHeldPostSendingStore store, Guid heldPostId, string claimId, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                await Task.Delay(settings.RenewEvery, clock, ct).ConfigureAwait(false);
                var renewed = await store.RenewClaimAsync(heldPostId, new RenewHeldPostClaimCommand(claimId, settings.ClaimSeconds), ct).ConfigureAwait(false);
                if (!renewed.IsSuccess)
                    logger.LogError("The hold on held post {HeldPostId} could not be renewed while it is sent: {Error}.", heldPostId, renewed.Error);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            foreach (var (timer, _) in _timers.Values) timer.Dispose();
            _timers.Clear();
        }

        base.Dispose();
    }
}
