using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// Persistence and deterministic performance data loader for <c>geek_publishing.strategy_reports</c> (migration 0146).
/// </summary>
public interface IStrategyReportStore
{
    /// <summary>
    /// Reads published posts with their latest normalized metrics and attribution counts for deterministic
    /// cohort statistics and best-time scoring (zero LLM arithmetic).
    /// </summary>
    Task<Result<IReadOnlyList<PublishedPostPerformanceRow>>> ListPublishedPerformanceAsync(
        Guid workspaceId, int? days, CancellationToken ct = default);

    /// <summary>Persists a strategy report (completed, insufficient_data, blocked_policy, or failed).</summary>
    Task<Result<StrategyReport>> SaveAsync(
        Guid workspaceId, SaveStrategyReportCommand command, CancellationToken ct = default);

    /// <summary>Returns the most recent strategy report for the workspace, or not_found.</summary>
    Task<Result<StrategyReport>> GetLatestAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Lists recent strategy reports for the workspace, newest first.</summary>
    Task<Result<IReadOnlyList<StrategyReport>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default);
}

/// <summary>
/// Persistence for <c>geek_publishing.smart_queues</c>, <c>smart_queue_slots</c>, and
/// <c>smart_queue_items</c> (migration 0146), including atomic evergreen draft cloning into <c>review_state = 'waiting'</c>.
/// </summary>
public interface ISmartQueueStore
{
    Task<Result<IReadOnlyList<SmartQueueDetail>>> ListAsync(Guid workspaceId, CancellationToken ct = default);

    Task<Result<SmartQueueDetail>> GetAsync(Guid workspaceId, Guid queueId, CancellationToken ct = default);

    Task<Result<SmartQueueDetail>> CreateAsync(Guid workspaceId, CreateSmartQueueCommand command, CancellationToken ct = default);

    Task<Result<SmartQueueDetail>> UpdateAsync(Guid workspaceId, Guid queueId, UpdateSmartQueueCommand command, CancellationToken ct = default);

    Task<Result<SmartQueue>> SetPausedAsync(Guid workspaceId, Guid queueId, SetSmartQueuePausedCommand command, CancellationToken ct = default);

    Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid queueId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<SmartQueueSlot>>> ReplaceSlotsAsync(Guid workspaceId, Guid queueId, ReplaceSmartQueueSlotsCommand command, CancellationToken ct = default);

    Task<Result<SmartQueueItem>> EnqueueItemAsync(Guid workspaceId, Guid queueId, EnqueueSmartQueueItemCommand command, CancellationToken ct = default);

    Task<Result<bool>> RemoveItemAsync(Guid workspaceId, Guid queueId, Guid itemId, CancellationToken ct = default);

    /// <summary>Marks a queued item as scheduled with the scheduled timestamp.</summary>
    Task<Result<SmartQueueItem>> MarkItemScheduledAsync(
        Guid workspaceId, Guid queueId, Guid itemId, MarkSmartQueueItemScheduledCommand command, CancellationToken ct = default);

    /// <summary>
    /// Atomically clones the item's draft into a brand-new <c>content_creator.agent_run_drafts</c> row with
    /// <c>review_state = 'waiting'</c> (requiring explicit human approval before publishing), increments
    /// <c>recycle_count</c>, points the item at the new waiting draft with <c>status = 'queued'</c>,
    /// and returns the new draft id. Never auto-schedules or auto-publishes.
    /// </summary>
    Task<Result<RecycledDraftResult>> RecycleItemToWaitingDraftAsync(
        Guid workspaceId, RecycleSmartQueueItemCommand command, CancellationToken ct = default);

    /// <summary>
    /// Lists all active evergreen-enabled scheduled items across workspaces with their deterministic
    /// <c>last_scheduled_at + min_recycle_days</c> due time so Scheduler.cs can arm single-shot timers (zero polling).
    /// </summary>
    Task<Result<IReadOnlyList<DueEvergreenRecycle>>> ListPendingEvergreenRecyclesAsync(CancellationToken ct = default);

    /// <summary>Lists scheduled post timestamps already occupying an account from <paramref name="fromUtc"/> onward.</summary>
    Task<Result<IReadOnlyList<DateTimeOffset>>> ListOccupiedAccountTimesAsync(
        Guid workspaceId, Guid accountId, DateTimeOffset fromUtc, CancellationToken ct = default);
}
