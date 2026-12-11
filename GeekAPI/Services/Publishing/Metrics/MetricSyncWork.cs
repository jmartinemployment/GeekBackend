using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekAPI.Services.Publishing.Metrics;

/// <summary>Enqueues the 5 single-shot metric sync checkpoints (<c>t_1h..t_30d</c>) and wakes <see cref="IScheduler"/> (zero polling).</summary>
public interface IMetricSyncScheduler
{
    Task EnqueueForPublishedPostAsync(Guid workspaceId, Guid postId, DateTimeOffset publishedAt, CancellationToken ct);
}

/// <summary>Outcome of executing one metric sync (scheduled checkpoint or manual refresh).</summary>
public sealed record MetricSyncExecutionResult(
    string Status,
    PostMetricSnapshot? Snapshot = null,
    string? Note = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

/// <summary>
/// Shared execution path for single-shot scheduled metric checkpoints and manual user-triggered refreshes.
/// Dispatches to the matching <see cref="IPlatformMetricReader"/>, handles read-path auth/permission refusals
/// (marking the account <c>needs_reconnect</c>, recording <c>step_failures</c>, and pushing SignalR <c>AccountUpdated</c>),
/// persists snapshots (atomically updating <c>post_metrics</c>), and pushes SignalR <c>MetricsUpdated</c>.
/// </summary>
public sealed class MetricSyncService(
    IEnumerable<IPlatformMetricReader> readers,
    IAnalyticsStore analytics,
    ISocialAccountStore accounts,
    IPublishingStepFailureStore stepFailures,
    IPublishingNotifier notifier,
    TimeProvider clock,
    ILogger<MetricSyncService> logger)
{
    private readonly IReadOnlyList<IPlatformMetricReader> _readers = readers.ToList();

    public async Task<MetricSyncExecutionResult> SyncPostAsync(
        Post post,
        string? accountPlatform,
        string checkpoint,
        CancellationToken ct)
    {
        if (post.Status != PostStatuses.Published || string.IsNullOrWhiteSpace(post.PlatformPostId))
        {
            return new MetricSyncExecutionResult(
                MetricSyncStatuses.Skipped,
                Note: "Metrics can only be synced for published posts that carry a platform post id.");
        }

        var reader = _readers.FirstOrDefault(r => r.Supports(post.Platform, accountPlatform));
        if (reader is null)
        {
            return new MetricSyncExecutionResult(
                MetricSyncStatuses.Skipped,
                Note: $"No metric reader is registered for platform '{post.Platform}'.");
        }

        PlatformMetricReading reading;
        try
        {
            reading = await reader.ReadAsync(post, accountPlatform, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Metric read for post {PostId} ({Platform}, {Checkpoint}) threw.", post.Id, post.Platform, checkpoint);
            await RecordStepFailureAsync(post.WorkspaceId, $"metric_sync:{post.Platform}", SocialFailureCodes.PlatformUnavailable, ct).ConfigureAwait(false);
            return new MetricSyncExecutionResult(
                MetricSyncStatuses.Failed,
                ErrorCode: SocialFailureCodes.PlatformUnavailable,
                ErrorMessage: $"Metric read threw {ex.GetType().Name}: {ex.Message}");
        }

        if (reading.Status == PlatformMetricReading.SkippedStatus)
        {
            logger.LogInformation("Metric sync skipped for post {PostId} ({Platform}, {Checkpoint}): {Note}",
                post.Id, post.Platform, checkpoint, reading.Note);
            return new MetricSyncExecutionResult(MetricSyncStatuses.Skipped, Note: reading.Note);
        }

        if (reading.Status == PlatformMetricReading.FailedStatus)
        {
            var code = string.IsNullOrWhiteSpace(reading.ErrorCode) ? SocialFailureCodes.PlatformUnavailable : reading.ErrorCode;
            var error = string.IsNullOrWhiteSpace(reading.ErrorMessage) ? "Platform metric read failed." : reading.ErrorMessage;

            if (reading.AuthRefused && post.AccountId is { } accountId)
            {
                var marked = await accounts.MarkNeedsReconnectAsync(accountId, new SocialAccountProblemCommand(error), ct).ConfigureAwait(false);
                if (marked.IsSuccess)
                {
                    await notifier.AccountUpdatedAsync(post.WorkspaceId, accountId, SocialAccountStatuses.NeedsReconnect, ct).ConfigureAwait(false);
                }
                else
                {
                    logger.LogError("Could not mark account {AccountId} needs_reconnect during metric sync: {Code}", accountId, marked.ErrorCode);
                }
            }

            await RecordStepFailureAsync(post.WorkspaceId, $"metric_sync:{post.Platform}", code, ct).ConfigureAwait(false);
            logger.LogWarning("Metric sync failed for post {PostId} ({Platform}, {Checkpoint}): {Code} - {Error}",
                post.Id, post.Platform, checkpoint, code, error);

            return new MetricSyncExecutionResult(
                MetricSyncStatuses.Failed,
                ErrorCode: code,
                ErrorMessage: error);
        }

        var engagementRateBps = AnalyticsMath.ComputeEngagementRateBps(
            reading.Impressions,
            reading.Reach,
            reading.Likes,
            reading.Comments,
            reading.Shares,
            reading.Saves,
            reading.VideoViews);

        var saved = await analytics.RecordSnapshotAsync(
            post.WorkspaceId,
            new RecordPostMetricSnapshotCommand(
                post.Id,
                checkpoint,
                post.Platform,
                post.PlatformPostId,
                reading.Impressions,
                reading.Reach,
                reading.Likes,
                reading.Comments,
                reading.Shares,
                reading.Saves,
                reading.Clicks,
                reading.VideoViews,
                reading.AvgWatchSeconds,
                engagementRateBps,
                reading.Note),
            ct).ConfigureAwait(false);

        if (!saved.IsSuccess)
        {
            var code = saved.ErrorCode ?? StoreFailureCodes.StoreUnavailable;
            await RecordStepFailureAsync(post.WorkspaceId, $"metric_sync_save:{post.Platform}", code, ct).ConfigureAwait(false);
            return new MetricSyncExecutionResult(
                MetricSyncStatuses.Failed,
                ErrorCode: code,
                ErrorMessage: saved.Error ?? "Could not record normalized metric snapshot.");
        }

        await notifier.MetricsUpdatedAsync(post.WorkspaceId, post.Id, checkpoint, ct).ConfigureAwait(false);
        return new MetricSyncExecutionResult(MetricSyncStatuses.Completed, Snapshot: saved.Value, Note: saved.Value!.Note);
    }

    private async Task RecordStepFailureAsync(Guid workspaceId, string stepName, string errorCode, CancellationToken ct)
    {
        var recorded = await stepFailures.RecordAsync(
            new RecordPublishingStepFailureCommand(workspaceId, stepName, errorCode, clock.GetUtcNow()),
            ct).ConfigureAwait(false);
        if (!recorded.IsSuccess)
            logger.LogWarning("Could not record metric sync step failure ({StepName}, {Code}): {Error}", stepName, errorCode, recorded.Error);
    }
}

/// <summary>
/// Single-shot metric checkpoint scheduler on GeekAPI's <see cref="Scheduler"/> (zero polling).
/// When a non-demo post publishes, <see cref="EnqueueForPublishedPostAsync"/> writes its 5 checkpoints
/// (<c>t_1h</c>, <c>t_6h</c>, <c>t_24h</c>, <c>t_7d</c>, <c>t_30d</c>) into <c>geek_publishing.metric_sync_schedules</c>
/// and arms one timer per checkpoint on <see cref="IScheduler"/>.
/// </summary>
public sealed class MetricSyncWork(
    IServiceScopeFactory scopes,
    ILogger<MetricSyncWork> logger) : IScheduledWork, IMetricSyncScheduler
{
    public const string KindName = "metric-sync";

    public const int ClaimHoldSeconds = 300;

    public const string StaleClaimError =
        "GeekAPI stopped while this metric sync checkpoint was running; the claim expired.";

    private readonly string _instance = Guid.NewGuid().ToString("N")[..12];

    public string Kind => KindName;

    /// <summary>A late metric snapshot is still valid to collect, so checkpoints are never discarded for lateness.</summary>
    public string? TooLate(TimeSpan late) => null;

    public async Task EnqueueForPublishedPostAsync(Guid workspaceId, Guid postId, DateTimeOffset publishedAt, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var analytics = scope.ServiceProvider.GetRequiredService<IAnalyticsStore>();
        var scheduler = scope.ServiceProvider.GetService<IScheduler>();

        var enqueued = await analytics.EnqueueCheckpointsAsync(
            workspaceId,
            new EnqueueMetricCheckpointsCommand(postId, publishedAt),
            ct).ConfigureAwait(false);

        if (!enqueued.IsSuccess)
        {
            logger.LogError("Could not enqueue metric sync checkpoints for published post {PostId}: {Error}", postId, enqueued.Error);
            return;
        }

        if (scheduler is not null)
        {
            foreach (var item in enqueued.Value!)
            {
                if (item.Status == MetricSyncStatuses.Queued)
                    scheduler.Watch(new ScheduledItem(KindName, item.Id, item.DueAt));
            }
        }

        logger.LogInformation("Enqueued {Count} single-shot metric sync checkpoints for post {PostId}.", enqueued.Value!.Count, postId);
    }

    public async Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var analytics = scope.ServiceProvider.GetRequiredService<IAnalyticsStore>();

        var settled = await analytics.FailStaleSchedulesAsync(new FailStaleMetricSyncsCommand(StaleClaimError), ct).ConfigureAwait(false);
        if (!settled.IsSuccess)
            return Result<IReadOnlyList<ScheduledItem>>.Failure($"Stale metric sync checkpoints could not be settled: {settled.Error}", settled.ErrorCode!);

        if (settled.Value > 0)
            logger.LogWarning("Settled {Count} stale running metric sync checkpoint(s) from an earlier GeekAPI start.", settled.Value);

        var pending = await analytics.ListPendingSchedulesAsync(ct).ConfigureAwait(false);
        if (!pending.IsSuccess)
            return Result<IReadOnlyList<ScheduledItem>>.Failure($"Pending metric sync checkpoints could not be loaded: {pending.Error}", pending.ErrorCode!);

        IReadOnlyList<ScheduledItem> items = pending.Value!
            .Select(s => new ScheduledItem(KindName, s.Id, s.DueAt))
            .ToList();
        return Result<IReadOnlyList<ScheduledItem>>.Success(items);
    }

    public async Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct)
    {
        var scope = scopes.CreateAsyncScope();
        try
        {
            var analytics = scope.ServiceProvider.GetRequiredService<IAnalyticsStore>();
            var claimId = $"{_instance}-{Guid.NewGuid():N}";
            var claimed = await analytics.ClaimScheduleAsync(item.Id, new ClaimMetricSyncCommand(claimId, ClaimHoldSeconds), ct).ConfigureAwait(false);
            if (!claimed.IsSuccess)
            {
                await scope.DisposeAsync().ConfigureAwait(false);
                return claimed.ErrorCode is StoreFailureCodes.Conflict or StoreFailureCodes.NotFound
                    ? ScheduledClaim.LeftAlone(claimed.Error!)
                    : ScheduledClaim.Failed(claimed.Error!);
            }

            return ScheduledClaim.Taken(new ClaimedMetricSync(scope, analytics, claimed.Value!, claimId, logger));
        }
        catch
        {
            await scope.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed class ClaimedMetricSync(
        AsyncServiceScope scope,
        IAnalyticsStore analytics,
        MetricSyncTarget target,
        string claimId,
        ILogger logger) : IClaimedItem
    {
        private string _finalStatus = MetricSyncStatuses.Failed;
        private string? _finalNoteOrError;

        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            var service = scope.ServiceProvider.GetRequiredService<MetricSyncService>();
            var result = await service.SyncPostAsync(
                target.Post,
                target.AccountPlatform,
                target.Schedule.Checkpoint,
                ct).ConfigureAwait(false);

            _finalStatus = result.Status;
            _finalNoteOrError = result.Status == MetricSyncStatuses.Failed ? result.ErrorMessage : result.Note;

            return result.Status is MetricSyncStatuses.Completed or MetricSyncStatuses.Skipped
                ? ScheduledOutcome.Succeeded(result.Note)
                : ScheduledOutcome.Failed(result.ErrorMessage ?? "Metric sync failed.", result.ErrorCode);
        }

        public async Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct)
        {
            var status = _finalStatus is MetricSyncStatuses.Completed or MetricSyncStatuses.Skipped or MetricSyncStatuses.Failed
                ? _finalStatus
                : (outcome.Done ? MetricSyncStatuses.Completed : MetricSyncStatuses.Failed);
            var message = _finalNoteOrError ?? (outcome.Done ? outcome.Result : outcome.Error);

            var completed = await analytics.CompleteScheduleAsync(
                target.Schedule.Id,
                new CompleteMetricSyncCommand(claimId, status, message),
                ct).ConfigureAwait(false);

            if (!completed.IsSuccess)
            {
                logger.LogError("Could not finish metric sync schedule {ScheduleId} ({Status}): {Error}",
                    target.Schedule.Id, status, completed.Error);
            }
        }

        public ValueTask DisposeAsync() => scope.DisposeAsync();
    }
}
