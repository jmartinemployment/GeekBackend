using GeekAPI.Services.Social.Orchestration;
using GeekAPI.Services.Social.Realtime;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;

namespace GeekAPI.Services.Social.Scheduling;

/// <summary>
/// What happens when a held post's timer fires: claim it, check it is still on time, send each account once, record each
/// outcome, finish. The claim is the only thing that decides who sends; the scheduler's dictionary never does. An account
/// is marked as being sent before anything is sent to it, so a restart in the middle can tell a send that began (unknown,
/// never sent again) from one that never did (nothing was sent). Only a failure proven to be before anything reached the
/// platform (<see cref="SocialFailureCodes.PlatformUnavailable"/>) is tried again, at most three attempts with a short
/// backoff; an unknown outcome is final.
/// </summary>
/// <remarks>
/// It sends through <see cref="SocialOperatorActions.PublishAsync"/>, once per account with no schedule: the same checks
/// (account connected and not paused, the Reviewer, the token), the same Sender and the same record of the post as a post
/// written and published now. Nothing here talks to a platform or to Postgres.
/// </remarks>
public sealed class HeldPostRunner : IHeldPostRunner
{
    internal const int MaxAttempts = 3;
    internal static readonly TimeSpan[] Backoff = { TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5) };

    private readonly ISocialStore _store;
    private readonly SocialOperatorActions _actions;
    private readonly ISocialRealtime _realtime;
    private readonly TimeProvider _clock;
    private readonly ILogger<HeldPostRunner> _logger;

    public HeldPostRunner(
        ISocialStore store, SocialOperatorActions actions, ISocialRealtime realtime, TimeProvider clock, ILogger<HeldPostRunner> logger)
    {
        _store = store;
        _actions = actions;
        _realtime = realtime;
        _clock = clock;
        _logger = logger;
    }

    public async Task RunAsync(Guid heldPostId, DateTime publishAtUtc, CancellationToken ct)
    {
        var now = Now();

        // 1. The atomic claim: queued -> processing, in one statement. Anyone who does not win it does nothing.
        var claim = await _store.ClaimHeldPostAsync(heldPostId, new HeldPostAtCommand { At = now }, ct).ConfigureAwait(false);
        if (!claim.IsSuccess)
        {
            switch (claim.ErrorCode)
            {
                case SocialFailureCodes.Conflict:
                    _logger.LogInformation("Held post {HeldPostId} was not queued (cancelled, or claimed by another container); nothing to do.", heldPostId);
                    return;
                case SocialFailureCodes.NotFound:
                    _logger.LogWarning("Held post {HeldPostId} no longer exists; nothing to do.", heldPostId);
                    return;
                default:
                    // The store could not be reached: the post stays queued, and the next start arms it again.
                    _logger.LogError("Held post {HeldPostId} could not be claimed: {Code} {Error}", heldPostId, claim.ErrorCode, claim.Error);
                    await KeepFailureAsync(null, "claim a held post", claim.ErrorCode, ct).ConfigureAwait(false);
                    return;
            }
        }

        var held = claim.Value!;
        await NotifyAsync(held, SocialHeldPostStatuses.Processing, ct).ConfigureAwait(false);

        // 2. An account removed since the post was held can leave it with no targets: cancelled, nothing sent.
        if (held.Targets.Count == 0)
        {
            _logger.LogWarning("Held post {HeldPostId} has no accounts left; it is cancelled and nothing is sent.", held.Id);
            await FinishAsync(held, SocialHeldPostStatuses.Cancelled, ct).ConfigureAwait(false);
            return;
        }

        // 3. Too late: the claim happened more than the grace window after the post's time. Nothing is sent.
        if (now - held.PublishAt > HeldPostScheduler.LateGrace)
        {
            foreach (var target in held.Targets)
            {
                await RecordAsync(held, target, SocialHeldTargetStatuses.Missed, null, SocialHeldFailureCodes.MissedWindow,
                    "GeekSocial was not running at the chosen time and this post was too late to send. Nothing was sent.", ct).ConfigureAwait(false);
            }
            await FinishAsync(held, SocialHeldPostStatuses.Missed, ct).ConfigureAwait(false);
            return;
        }

        // 4. Each account, in order, once. One account's refusal never stops the others.
        var outcomes = new List<string>(held.Targets.Count);
        foreach (var target in held.Targets)
        {
            ct.ThrowIfCancellationRequested();
            outcomes.Add(await SendTargetAsync(held, target, ct).ConfigureAwait(false));
        }

        // 5. The post's own state follows from what its accounts did.
        await FinishAsync(held, Summarise(outcomes), ct).ConfigureAwait(false);
    }

    /// <summary>Sends to one account and answers the state it ended in. Queued means nothing was sent: the send could not even be marked as begun.</summary>
    private async Task<string> SendTargetAsync(HeldPost held, HeldPostTarget target, CancellationToken ct)
    {
        // Mark the send as begun before anything is sent. If that cannot be stored, nothing is sent to this account.
        var began = await _store.RecordHeldTargetOutcomeAsync(held.Id, target.Id,
            new RecordHeldTargetOutcomeCommand { Status = SocialHeldTargetStatuses.Processing, At = Now() }, ct).ConfigureAwait(false);
        if (!began.IsSuccess)
        {
            _logger.LogError("Held post {HeldPostId} could not mark account {AccountId} as being sent, so nothing was sent to it: {Code} {Error}",
                held.Id, target.AccountId, began.ErrorCode, began.Error);
            await KeepFailureAsync(held.TenantId, "begin a held post's send", began.ErrorCode, ct).ConfigureAwait(false);
            return SocialHeldTargetStatuses.Queued;
        }

        var request = new SocialPostRequest
        {
            Kind = target.Kind,
            Text = held.Text,
            LinkUrl = target.Kind == SocialPostKinds.Link ? held.LinkUrl : null,
            LinkTitle = target.Kind == SocialPostKinds.Link ? held.LinkTitle : null,
            LinkDescription = target.Kind == SocialPostKinds.Link ? held.LinkDescription : null,
            ImageUrl = target.Kind is SocialPostKinds.Image or SocialPostKinds.Link ? held.ImageUrl : null,
            VideoUrl = target.Kind == SocialPostKinds.Video ? held.VideoUrl : null,
            ApprovedLink = held.ApprovedLink,
            ScheduledFor = null,   // GeekSocial held it; the network gets an ordinary publish-now call
        };

        for (var attempt = 1; ; attempt++)
        {
            GeekApplication.Results.Result<SocialReviewed<SocialPost>> result;
            try
            {
                result = await _actions.PublishAsync(held.TenantId, target.AccountId, request, held.ActorUserId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // An exception after the send may have started: unknown, never sent again.
                _logger.LogError(ex, "Held post {HeldPostId} threw while sending to account {AccountId}.", held.Id, target.AccountId);
                await RecordAsync(held, target, SocialHeldTargetStatuses.OutcomeUnknown, null, SocialFailureCodes.OutcomeUnknown,
                    "GeekSocial lost track of this send. It may have published. Check the account on its network. It will not be sent again.", ct).ConfigureAwait(false);
                return SocialHeldTargetStatuses.OutcomeUnknown;
            }

            if (result.IsSuccess)
            {
                if (result.Value!.Violations is { } violations)
                {
                    await RecordAsync(held, target, SocialHeldTargetStatuses.Refused, null, SocialHeldFailureCodes.ReviewRefused,
                        $"The text breaks: {string.Join(", ", violations)}. Nothing was sent.", ct).ConfigureAwait(false);
                    return SocialHeldTargetStatuses.Refused;
                }

                await RecordAsync(held, target, SocialHeldTargetStatuses.Published, result.Value.Value!.PlatformPostId, null, null, ct).ConfigureAwait(false);
                return SocialHeldTargetStatuses.Published;
            }

            // Only a failure proven to be before anything was sent is tried again: three attempts, short backoff.
            if (result.ErrorCode == SocialFailureCodes.PlatformUnavailable && attempt < MaxAttempts)
            {
                _logger.LogWarning("Held post {HeldPostId} could not reach the platform for account {AccountId} (attempt {Attempt} of {Max}); trying again.",
                    held.Id, target.AccountId, attempt, MaxAttempts);
                await Task.Delay(Backoff[attempt - 1], _clock, ct).ConfigureAwait(false);
                continue;
            }

            var status = result.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? SocialHeldTargetStatuses.OutcomeUnknown
                : SocialHeldTargetStatuses.Refused;
            await RecordAsync(held, target, status, null, result.ErrorCode, result.Error, ct).ConfigureAwait(false);
            return status;
        }
    }

    /// <summary>published (every account), partly_published (some), failed (none). An unknown outcome counts as not published.</summary>
    internal static string Summarise(IReadOnlyList<string> outcomes)
    {
        var published = outcomes.Count(o => o == SocialHeldTargetStatuses.Published);
        return published == outcomes.Count ? SocialHeldPostStatuses.Published
            : published > 0 ? SocialHeldPostStatuses.PartlyPublished
            : SocialHeldPostStatuses.Failed;
    }

    /// <summary>
    /// Stores what became of one account. A store that fails here after a post went live is the worst case: the post is on the
    /// network and not in the store. It is logged at Critical with the platform's id and kept as a step failure, never
    /// swallowed and never sent again; the account stays "processing" and the next start's stale-claim recovery reports it
    /// as an unknown outcome.
    /// </summary>
    private async Task RecordAsync(HeldPost held, HeldPostTarget target, string status, string? platformPostId, string? code, string? text, CancellationToken ct)
    {
        var recorded = await _store.RecordHeldTargetOutcomeAsync(held.Id, target.Id,
            new RecordHeldTargetOutcomeCommand { Status = status, PlatformPostId = platformPostId, FailureCode = code, FailureText = text, At = Now() }, ct).ConfigureAwait(false);
        if (!recorded.IsSuccess)
        {
            if (platformPostId is not null)
            {
                _logger.LogCritical("Held post {HeldPostId} is live on account {AccountId} as {PlatformPostId} and its outcome could not be stored: {Code}. It is not sent again.",
                    held.Id, target.AccountId, platformPostId, recorded.ErrorCode);
            }
            else
            {
                _logger.LogError("Held post {HeldPostId} could not store the outcome ({Status}) for account {AccountId}: {Code} {Error}",
                    held.Id, status, target.AccountId, recorded.ErrorCode, recorded.Error);
            }
            await KeepFailureAsync(held.TenantId, "record a held post's outcome", recorded.ErrorCode, ct).ConfigureAwait(false);
            return;
        }

        await NotifyAsync(held, SocialHeldPostStatuses.Processing, ct).ConfigureAwait(false);
    }

    private async Task FinishAsync(HeldPost held, string status, CancellationToken ct)
    {
        var finished = await _store.FinishHeldPostAsync(held.Id, new FinishHeldPostCommand { Status = status, At = Now() }, ct).ConfigureAwait(false);
        if (!finished.IsSuccess)
        {
            _logger.LogError("Held post {HeldPostId} could not be finished as {Status}: {Code} {Error}", held.Id, status, finished.ErrorCode, finished.Error);
            await KeepFailureAsync(held.TenantId, "finish a held post", finished.ErrorCode, ct).ConfigureAwait(false);
            return;
        }

        _logger.LogInformation("Held post {HeldPostId} finished as {Status}.", held.Id, status);
        await NotifyAsync(held, status, ct).ConfigureAwait(false);
    }

    private Task NotifyAsync(HeldPost held, string status, CancellationToken ct) =>
        _realtime.HeldPostChangedAsync(held.TenantId, held.Id, status, ct);

    private async Task KeepFailureAsync(Guid? tenantId, string step, string? code, CancellationToken ct)
    {
        var kept = await _store.RecordStepFailureAsync(new RecordSocialStepFailureCommand
        {
            TenantId = tenantId,
            Step = step,
            Code = string.IsNullOrWhiteSpace(code) ? SocialFailureCodes.StoreUnavailable : code,
            At = Now(),
        }, ct).ConfigureAwait(false);
        if (!kept.IsSuccess)
            _logger.LogError("The failed step \"{Step}\" could not be kept for the status page: {Code}", step, kept.ErrorCode);
    }

    private DateTime Now() => _clock.GetUtcNow().UtcDateTime;
}
