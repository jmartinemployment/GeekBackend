using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing;

/// <summary>
/// Retention purge scheduled on GeekAPI's single-shot <see cref="Scheduler"/> (no polling loops):
/// enforces LinkedIn's 48h comment/metrics and 24h commenter-profile limits plus 30-day rolling purges across
/// both <c>geek_social</c> (<see cref="ISocialStore.PurgeExpiredAsync"/>) and <c>geek_publishing</c>
/// (<see cref="IPublishingMaintenanceStore.PurgeExpiredAsync"/>). After each run it arms the next single-shot
/// timer on <see cref="IScheduler"/>.
/// </summary>
public sealed class RetentionPurgeWork(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<RetentionPurgeWork> logger) : IScheduledWork
{
    public const string KindName = "retention-purge";

    /// <summary>Deterministic scheduler item id so re-arming replaces the timer instead of duplicating it.</summary>
    public static readonly Guid ItemId = new("7c28e530-9f41-4c9a-9a3b-1b7d2e5f8001");

    /// <summary>Single-shot cadence between retention purge passes (hourly so 24h/48h LinkedIn limits are enforced promptly).</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    public string Kind => KindName;

    /// <summary>A retention purge is never skipped for being late: running it late is strictly better than leaving expired data behind.</summary>
    public string? TooLate(TimeSpan late) => null;

    public Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        IReadOnlyList<ScheduledItem> items = [new ScheduledItem(KindName, ItemId, clock.GetUtcNow())];
        return Task.FromResult(Result<IReadOnlyList<ScheduledItem>>.Success(items));
    }

    public Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct) =>
        Task.FromResult(ScheduledClaim.Taken(new PurgeRun(scopes, clock, logger)));

    private sealed class PurgeRun(IServiceScopeFactory scopes, TimeProvider clock, ILogger<RetentionPurgeWork> logger) : IClaimedItem
    {
        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            await using var scope = scopes.CreateAsyncScope();
            var social = scope.ServiceProvider.GetService<ISocialStore>();
            var maintenance = scope.ServiceProvider.GetRequiredService<IPublishingMaintenanceStore>();
            var failures = scope.ServiceProvider.GetService<IPublishingStepFailureStore>();

            var errors = new List<string>();
            var socialSummary = "skipped";
            if (social is not null)
            {
                var socialPurge = await social.PurgeExpiredAsync(now.UtcDateTime, ct).ConfigureAwait(false);
                if (!socialPurge.IsSuccess)
                {
                    var code = socialPurge.ErrorCode ?? SocialFailureCodes.StoreUnavailable;
                    logger.LogError("Retention purge failed on geek_social ({Code}): {Error}", code, socialPurge.Error);
                    errors.Add($"geek_social: {socialPurge.Error}");
                    await RecordFailureAsync(failures, "purge geek_social retention", code, now, ct).ConfigureAwait(false);
                }
                else
                {
                    var r = socialPurge.Value!;
                    socialSummary = $"events={r.EventsScrubbed},failures={r.FailuresDeleted},deletions={r.DeletionRequestsDeleted},held={r.HeldPostsDeleted}";
                }
            }

            var pubPurge = await maintenance.PurgeExpiredAsync(new PublishingPurgeCommand(now), ct).ConfigureAwait(false);
            var pubSummary = "failed";
            if (!pubPurge.IsSuccess)
            {
                var code = pubPurge.ErrorCode ?? SocialFailureCodes.StoreUnavailable;
                logger.LogError("Retention purge failed on geek_publishing ({Code}): {Error}", code, pubPurge.Error);
                errors.Add($"geek_publishing: {pubPurge.Error}");
                await RecordFailureAsync(failures, "purge geek_publishing retention", code, now, ct).ConfigureAwait(false);
            }
            else
            {
                var r = pubPurge.Value!;
                pubSummary = $"failures={r.StepFailuresDeleted},choices={r.ConnectChoicesDeleted},linkedin_metrics={r.LinkedInMetricsDeleted},inbox_texts={r.InboxTextsPurged},inbox_authors={r.InboxAuthorsPurged},inbox_drafts={r.InboxDraftsDeleted},inbox_triage={r.InboxTriageDeleted}";
            }

            var summary = $"social({socialSummary}) publishing({pubSummary})";
            if (errors.Count > 0)
                return ScheduledOutcome.Failed(string.Join("; ", errors));

            logger.LogInformation("Retention purge completed: {Summary}", summary);
            return ScheduledOutcome.Succeeded(summary);
        }

        public async Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var scheduler = scope.ServiceProvider.GetService<IScheduler>();
            if (scheduler is not null)
            {
                var nextAt = clock.GetUtcNow() + Interval;
                scheduler.Watch(new ScheduledItem(KindName, ItemId, nextAt));
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private async Task RecordFailureAsync(IPublishingStepFailureStore? failures, string step, string code, DateTimeOffset at, CancellationToken ct)
        {
            if (failures is null) return;
            var safeCode = string.IsNullOrWhiteSpace(code) ? SocialFailureCodes.StoreUnavailable : code;
            var recorded = await failures.RecordAsync(new RecordPublishingStepFailureCommand(null, step, safeCode, at), ct).ConfigureAwait(false);
            if (!recorded.IsSuccess)
                logger.LogError("Could not record retention purge failure ({Code}): {Error}", recorded.ErrorCode, recorded.Error);
        }
    }
}
