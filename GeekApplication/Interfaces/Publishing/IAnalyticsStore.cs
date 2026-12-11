using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>
/// Persistence and deterministic analytics rollups for <c>geek_publishing.post_metric_snapshots</c>,
/// <c>geek_publishing.metric_sync_schedules</c>, <c>geek_publishing.account_metric_snapshots</c>,
/// and <c>geek_publishing.post_attribution</c> (migration 0141).
/// </summary>
public interface IAnalyticsStore
{
    /// <summary>Enqueues the 5 single-shot checkpoints (<c>t_1h..t_30d</c>) for a published post, idempotently.</summary>
    Task<Result<IReadOnlyList<MetricSyncSchedule>>> EnqueueCheckpointsAsync(
        Guid workspaceId, EnqueueMetricCheckpointsCommand command, CancellationToken ct = default);

    /// <summary>Lists all queued metric sync checkpoints across workspaces for Scheduler.cs startup load.</summary>
    Task<Result<IReadOnlyList<MetricSyncSchedule>>> ListPendingSchedulesAsync(CancellationToken ct = default);

    /// <summary>Fails running checkpoints whose claim hold lapsed after a GeekAPI restart.</summary>
    Task<Result<int>> FailStaleSchedulesAsync(FailStaleMetricSyncsCommand command, CancellationToken ct = default);

    /// <summary>Atomically claims one queued checkpoint and returns its post and account platform.</summary>
    Task<Result<MetricSyncTarget>> ClaimScheduleAsync(Guid scheduleId, ClaimMetricSyncCommand command, CancellationToken ct = default);

    /// <summary>Marks a claimed checkpoint completed, skipped, or failed.</summary>
    Task<Result<MetricSyncSchedule>> CompleteScheduleAsync(Guid scheduleId, CompleteMetricSyncCommand command, CancellationToken ct = default);

    /// <summary>
    /// Writes a normalized post metric snapshot AND atomically updates <c>geek_publishing.post_metrics</c>
    /// in the same database transaction so legacy callers never regress.
    /// </summary>
    Task<Result<PostMetricSnapshot>> RecordSnapshotAsync(
        Guid workspaceId, RecordPostMetricSnapshotCommand command, CancellationToken ct = default);

    /// <summary>Deterministic workspace overview KPIs and per-platform rollups.</summary>
    Task<Result<AnalyticsOverview>> GetOverviewAsync(Guid workspaceId, int? days, CancellationToken ct = default);

    /// <summary>Deterministic channel and format performance breakdown with <c>insufficientSample = (sampleSize &lt; 5)</c>.</summary>
    Task<Result<FormatAnalyticsReport>> GetFormatsAsync(Guid workspaceId, int? days, CancellationToken ct = default);

    /// <summary>Deterministic repurposing lineage rollup grouping every derived post under its source asset.</summary>
    Task<Result<LineageAnalyticsReport>> GetLineageAsync(Guid workspaceId, int? days, CancellationToken ct = default);
}
