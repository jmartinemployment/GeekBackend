using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Queues;

/// <summary>
/// Orchestrates Smart Queue advancement and single-shot evergreen recycling.
/// <para>
/// Non-negotiable human-approval safety invariants:
/// 1) Advancing a queue ONLY schedules a queued draft whose <c>review_state == 'approved'</c>, whose stored
///    <c>validation_content_hash</c> matches <see cref="UnifiedCopyGuardrail.ComputeContentHash"/>, and which passes
///    <see cref="UnifiedCopyGuardrail"/>.
/// 2) When <c>evergreen_enabled</c> is true and <c>min_recycle_days</c> have elapsed since <c>last_scheduled_at</c>,
///    recycling creates a brand-new draft copy in <c>review_state = 'waiting'</c> on the Planner calendar so a human
///    explicitly approves every recycled post before publishing (zero auto-send).
/// </para>
/// </summary>
public sealed class SmartQueueService(
    ISmartQueueStore queueStore,
    IAgentRunDraftStore draftStore,
    IBrandBrainStore brandBrain,
    DraftPosts draftPosts,
    IPublishingNotifier notifier,
    TimeProvider? clock = null)
{
    public async Task<Result<AdvanceSmartQueueResult>> AdvanceNextAsync(
        Guid workspaceId,
        Guid queueId,
        CancellationToken ct = default)
    {
        var detailRes = await queueStore.GetAsync(workspaceId, queueId, ct).ConfigureAwait(false);
        if (!detailRes.IsSuccess)
            return Result<AdvanceSmartQueueResult>.Failure(detailRes.Error!, detailRes.ErrorCode!);

        var detail = detailRes.Value!;
        var queue = detail.Queue;
        if (queue.IsPaused)
        {
            return Result<AdvanceSmartQueueResult>.Failure(
                "Smart queue is paused. Resume the queue before scheduling the next slot.",
                StoreFailureCodes.Conflict);
        }

        if (!detail.Slots.Any(s => s.IsActive))
        {
            return Result<AdvanceSmartQueueResult>.Failure(
                "Smart queue has no active weekly time slots configured.",
                StoreFailureCodes.InvalidRequest);
        }

        var now = (clock ?? TimeProvider.System).GetUtcNow();

        // 1) Look for the first queued item whose draft is explicitly approved and passes UnifiedCopyGuardrail.
        var queuedItems = detail.Items
            .Where(i => string.Equals(i.Status, SmartQueueItemStatuses.Queued, StringComparison.Ordinal))
            .OrderBy(i => i.Position)
            .ThenBy(i => i.CreatedAt)
            .ToList();

        var brandPolicy = await LoadBrandPolicyAsync(workspaceId, ct).ConfigureAwait(false);
        var unapprovedSkipped = 0;

        foreach (var item in queuedItems)
        {
            var draftRes = await draftStore.GetAsync(workspaceId, item.DraftId, ct).ConfigureAwait(false);
            if (!draftRes.IsSuccess) continue;
            var draft = draftRes.Value!;

            if (!string.Equals(draft.ReviewState, DraftReviewStates.Approved, StringComparison.Ordinal))
            {
                unapprovedSkipped++;
                continue;
            }

            // Verify content hash integrity and Brand Brain guardrail before scheduling.
            var computedHash = UnifiedCopyGuardrail.ComputeContentHash(draft.Platform, "bodyText", draft.BodyText);
            if (!string.IsNullOrWhiteSpace(draft.ValidationContentHash)
                && !string.Equals(draft.ValidationContentHash, computedHash, StringComparison.Ordinal))
            {
                return Result<AdvanceSmartQueueResult>.Failure(
                    "Draft text changed since approval hash was stamped. Re-approve the draft in Planner before scheduling.",
                    StoreFailureCodes.Conflict);
            }

            var guardrailReport = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(draft.Platform, "bodyText", draft.BodyText, EnforcePiiChecks: true),
                brandPolicy,
                now);
            if (!guardrailReport.Passed)
            {
                var reasons = string.Join(" ", guardrailReport.Violations
                    .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
                    .Select(v => v.Message));
                return Result<AdvanceSmartQueueResult>.Failure(
                    $"Queued draft failed copy guardrail: {reasons}",
                    StoreFailureCodes.InvalidRequest);
            }

            if (draftPosts.Refusal(draft) is { } refusal)
                return Result<AdvanceSmartQueueResult>.Failure(refusal, StoreFailureCodes.InvalidRequest);
            if (AwaitingYouTubeUrlGuard.Check(draft, allowWithoutYouTubeUrl: false) is { } awaitingRefusal)
                return Result<AdvanceSmartQueueResult>.Failure(awaitingRefusal.Error!, awaitingRefusal.ErrorCode!);

            if (PostTypes.IsYouTubeVideo(draft.PostType, draft.Platform))
            {
                return Result<AdvanceSmartQueueResult>.Failure(
                    "YouTube videos require explicit privacy, Made for Kids, and Altered Content answers in Planner before scheduling.",
                    StoreFailureCodes.InvalidRequest);
            }

            // Compute next open DST-safe slot after minimum lead time (Instagram Reels require >= 30m lead time).
            var isInstagramReel = string.Equals(draft.PostType, PostTypes.ShortVideo, StringComparison.Ordinal)
                && string.Equals(draft.Platform, PostPlatforms.Instagram, StringComparison.OrdinalIgnoreCase);
            var lead = isInstagramReel ? TimeSpan.FromMinutes(35) : TimeSpan.FromMinutes(2);
            var minStart = now + lead;

            var occupiedRes = await queueStore
                .ListOccupiedAccountTimesAsync(workspaceId, queue.AccountId, minStart.AddMinutes(-10), ct)
                .ConfigureAwait(false);
            if (!occupiedRes.IsSuccess)
                return Result<AdvanceSmartQueueResult>.Failure(occupiedRes.Error!, occupiedRes.ErrorCode!);

            var nextSlot = SmartQueueResolver.ResolveNextSlotUtc(
                detail.Slots, queue.TimeZone, minStart, occupiedRes.Value!);
            if (nextSlot is null)
            {
                return Result<AdvanceSmartQueueResult>.Failure(
                    "No open time slot was found for this account within the next 26 weeks.",
                    StoreFailureCodes.Conflict);
            }

            var scheduledPost = await draftPosts
                .ScheduleAsync(workspaceId, draft, queue.AccountId, nextSlot.Value, youTube: null, ct)
                .ConfigureAwait(false);
            if (!scheduledPost.IsSuccess)
                return Result<AdvanceSmartQueueResult>.Failure(scheduledPost.Error!, scheduledPost.ErrorCode!);

            var marked = await queueStore.MarkItemScheduledAsync(
                workspaceId, queueId, item.Id, new MarkSmartQueueItemScheduledCommand(nextSlot.Value), ct).ConfigureAwait(false);
            if (!marked.IsSuccess)
                return Result<AdvanceSmartQueueResult>.Failure(marked.Error!, marked.ErrorCode!);

            await notifier.SmartQueueUpdatedAsync(workspaceId, queueId, "scheduled", ct).ConfigureAwait(false);
            return Result<AdvanceSmartQueueResult>.Success(new AdvanceSmartQueueResult(
                Outcome: "scheduled",
                QueueId: queueId,
                ItemId: item.Id,
                DraftId: draft.Id,
                PostId: scheduledPost.Value!.Id,
                ScheduledFor: nextSlot.Value,
                RecycledDraftId: null,
                Message: $"Scheduled approved draft for {nextSlot.Value.UtcDateTime:yyyy-MM-dd HH:mm} UTC."));
        }

        // 2) No approved queued items ready: if evergreen recycling is enabled and an item has passed min_recycle_days,
        //    clone it into a brand-new 'waiting' draft for explicit human approval (NEVER auto-scheduled).
        if (queue.EvergreenEnabled)
        {
            var eligible = detail.Items
                .Where(i => string.Equals(i.Status, SmartQueueItemStatuses.Scheduled, StringComparison.Ordinal)
                    && i.LastScheduledAt is { } last
                    && last.AddDays(queue.MinRecycleDays) <= now)
                .OrderBy(i => i.LastScheduledAt)
                .ThenBy(i => i.Position)
                .FirstOrDefault();

            if (eligible is not null)
            {
                var recycled = await queueStore.RecycleItemToWaitingDraftAsync(
                    workspaceId,
                    new RecycleSmartQueueItemCommand(queueId, eligible.Id, now),
                    ct).ConfigureAwait(false);
                if (!recycled.IsSuccess)
                    return Result<AdvanceSmartQueueResult>.Failure(recycled.Error!, recycled.ErrorCode!);

                await notifier.SmartQueueUpdatedAsync(workspaceId, queueId, "recycled_to_waiting", ct).ConfigureAwait(false);
                return Result<AdvanceSmartQueueResult>.Success(new AdvanceSmartQueueResult(
                    Outcome: "recycled_waiting_approval",
                    QueueId: queueId,
                    ItemId: eligible.Id,
                    DraftId: recycled.Value!.NewDraftId,
                    PostId: null,
                    ScheduledFor: null,
                    RecycledDraftId: recycled.Value.NewDraftId,
                    Message: "Created a recycled draft in Waiting for Approval on the Planner calendar. Approve it before scheduling."));
            }
        }

        var emptyMessage = unapprovedSkipped > 0
            ? $"{unapprovedSkipped} queued draft(s) are still awaiting human approval in Planner. Approve a draft before scheduling."
            : "No approved drafts or recycle-eligible evergreen items are ready in this queue.";

        return Result<AdvanceSmartQueueResult>.Success(new AdvanceSmartQueueResult(
            Outcome: "nothing_ready",
            QueueId: queueId,
            ItemId: null,
            DraftId: null,
            PostId: null,
            ScheduledFor: null,
            RecycledDraftId: null,
            Message: emptyMessage));
    }

    private async Task<WorkspaceBrandPolicy> LoadBrandPolicyAsync(Guid workspaceId, CancellationToken ct)
    {
        var profileRes = await brandBrain.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        var profile = profileRes.IsSuccess ? profileRes.Value : null;
        IReadOnlyList<BrandPolicyRule> rules = [];
        if (profile is not null)
        {
            var rulesRes = await brandBrain.ListPolicyRulesAsync(workspaceId, profile.Id, activeOnly: true, ct).ConfigureAwait(false);
            if (rulesRes.IsSuccess && rulesRes.Value is not null) rules = rulesRes.Value;
        }
        return WorkspaceBrandPolicy.FromBrandBrain(profile, rules);
    }
}

/// <summary>
/// Single-shot <see cref="IScheduledWork"/> on <see cref="Scheduler"/> (zero polling) that fires when an
/// evergreen-enabled Smart Queue item reaches <c>last_scheduled_at + min_recycle_days</c> and clones it into
/// a fresh <c>review_state = 'waiting'</c> draft so a human reviews and approves it before publishing.
/// </summary>
public sealed class EvergreenRecycleWork(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<EvergreenRecycleWork> logger) : IScheduledWork
{
    public const string WorkKind = "smart-queue-evergreen-recycle";

    private readonly Dictionary<Guid, DueEvergreenRecycle> _known = new();
    private readonly Lock _gate = new();

    public string Kind => WorkKind;

    public string? TooLate(TimeSpan late) => null;

    public async Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISmartQueueStore>();
        var pending = await store.ListPendingEvergreenRecyclesAsync(ct).ConfigureAwait(false);
        if (!pending.IsSuccess)
        {
            return Result<IReadOnlyList<ScheduledItem>>.Failure(
                $"Pending evergreen smart-queue recycles could not be loaded: {pending.Error}",
                pending.ErrorCode!);
        }

        var items = new List<ScheduledItem>(pending.Value!.Count);
        lock (_gate)
        {
            _known.Clear();
            foreach (var item in pending.Value!)
            {
                _known[item.ItemId] = item;
                items.Add(new ScheduledItem(WorkKind, item.ItemId, item.DueAt));
            }
        }
        return Result<IReadOnlyList<ScheduledItem>>.Success(items);
    }

    public Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct) =>
        Task.FromResult(ScheduledClaim.Taken(new RecycleRun(this, scopes, clock, item.Id, logger)));

    private DueEvergreenRecycle? TryTakeKnown(Guid itemId)
    {
        lock (_gate)
        {
            return _known.TryGetValue(itemId, out var target) ? target : null;
        }
    }

    private void RemoveKnown(Guid itemId)
    {
        lock (_gate) _known.Remove(itemId);
    }

    private sealed class RecycleRun(
        EvergreenRecycleWork owner,
        IServiceScopeFactory scopes,
        TimeProvider clock,
        Guid itemId,
        ILogger<EvergreenRecycleWork> logger) : IClaimedItem
    {
        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            var target = owner.TryTakeKnown(itemId);

            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<ISmartQueueStore>();
            var notifier = scope.ServiceProvider.GetRequiredService<IPublishingNotifier>();

            if (target is null)
            {
                var refreshed = await store.ListPendingEvergreenRecyclesAsync(ct).ConfigureAwait(false);
                if (refreshed.IsSuccess)
                    target = refreshed.Value!.FirstOrDefault(x => x.ItemId == itemId);
            }

            if (target is null)
                return ScheduledOutcome.Succeeded("not_pending");

            var recycled = await store.RecycleItemToWaitingDraftAsync(
                target.WorkspaceId,
                new RecycleSmartQueueItemCommand(target.QueueId, target.ItemId, clock.GetUtcNow()),
                ct).ConfigureAwait(false);

            if (recycled.IsSuccess)
            {
                owner.RemoveKnown(itemId);
                await notifier.SmartQueueUpdatedAsync(target.WorkspaceId, target.QueueId, "recycled_to_waiting", ct).ConfigureAwait(false);
                logger.LogInformation(
                    "Evergreen smart queue {QueueId} recycled item {ItemId} into waiting draft {DraftId} for workspace {WorkspaceId}.",
                    target.QueueId, target.ItemId, recycled.Value!.NewDraftId, target.WorkspaceId);
                return ScheduledOutcome.Succeeded("recycled_to_waiting");
            }

            if (recycled.ErrorCode is StoreFailureCodes.Conflict or StoreFailureCodes.NotFound)
                return ScheduledOutcome.Succeeded("skipped");

            logger.LogWarning("Evergreen recycle failed for item {ItemId}: {Error}", target.ItemId, recycled.Error);
            return ScheduledOutcome.Failed(recycled.Error ?? "Evergreen recycle failed.");
        }

        public Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
