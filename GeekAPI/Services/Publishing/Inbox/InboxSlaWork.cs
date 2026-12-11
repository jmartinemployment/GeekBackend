using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Inbox;

/// <summary>Arms or disarms single-shot SLA timers on GeekAPI's <see cref="IScheduler"/> (zero polling).</summary>
public interface IInboxSlaScheduler
{
    void WatchThread(Guid threadId, DateTimeOffset slaDueAt);

    void ForgetThread(Guid threadId);
}

/// <summary>
/// Single-shot SLA breach worker on GeekAPI's <see cref="Scheduler"/> (zero polling).
/// Loads every open/pending_review thread with an unbreached <c>sla_due_at</c> at startup,
/// arms one timer per thread, marks <c>sla_breached_at</c> + immutable <c>inbox_audit_events</c> when due,
/// and broadcasts SignalR <c>InboxSlaBreached</c> on <c>/hubs/publishing</c>.
/// </summary>
public sealed class InboxSlaWork(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<InboxSlaWork> logger) : IScheduledWork, IInboxSlaScheduler
{
    public const string KindName = "inbox-sla";

    public string Kind => KindName;

    /// <summary>An overdue SLA is still breached and recorded, never skipped.</summary>
    public string? TooLate(TimeSpan late) => null;

    public void WatchThread(Guid threadId, DateTimeOffset slaDueAt)
    {
        if (threadId == Guid.Empty) return;
        using var scope = scopes.CreateScope();
        var scheduler = scope.ServiceProvider.GetService<IScheduler>();
        scheduler?.Watch(new ScheduledItem(KindName, threadId, slaDueAt));
    }

    public void ForgetThread(Guid threadId)
    {
        if (threadId == Guid.Empty) return;
        using var scope = scopes.CreateScope();
        var scheduler = scope.ServiceProvider.GetService<IScheduler>();
        scheduler?.Forget(KindName, threadId);
    }

    public async Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IInboxStore>();
        var pending = await store.ListPendingSlaAsync(ct).ConfigureAwait(false);
        if (!pending.IsSuccess)
            return Result<IReadOnlyList<ScheduledItem>>.Failure($"Pending inbox SLA timers could not be loaded: {pending.Error}", pending.ErrorCode!);

        IReadOnlyList<ScheduledItem> items = pending.Value!
            .Select(c => new ScheduledItem(KindName, c.ThreadId, c.SlaDueAt))
            .ToList();
        return Result<IReadOnlyList<ScheduledItem>>.Success(items);
    }

    public Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct) =>
        Task.FromResult(ScheduledClaim.Taken(new SlaCheckRun(scopes, clock, item.Id, logger)));

    private sealed class SlaCheckRun(
        IServiceScopeFactory scopes,
        TimeProvider clock,
        Guid threadId,
        ILogger<InboxSlaWork> logger) : IClaimedItem
    {
        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<IInboxStore>();
            var notifier = scope.ServiceProvider.GetRequiredService<IPublishingNotifier>();
            var now = clock.GetUtcNow();

            var breached = await store.MarkSlaBreachedAsync(threadId, new MarkInboxSlaBreachedCommand(now), ct).ConfigureAwait(false);
            if (!breached.IsSuccess)
            {
                if (breached.ErrorCode is StoreFailureCodes.Conflict or StoreFailureCodes.NotFound)
                    return ScheduledOutcome.Succeeded("Thread no longer eligible for SLA breach.");
                logger.LogError("Could not mark SLA breached on inbox thread {ThreadId}: {Error}", threadId, breached.Error);
                return ScheduledOutcome.Failed(breached.Error ?? "Could not mark SLA breached.");
            }

            var thread = breached.Value!;
            var breachedAt = thread.SlaBreachedAt ?? now;
            await notifier.InboxSlaBreachedAsync(thread.WorkspaceId, thread.Id, breachedAt, ct).ConfigureAwait(false);
            await notifier.InboxThreadUpdatedAsync(thread.WorkspaceId, thread.Id, thread.Status, ct).ConfigureAwait(false);
            logger.LogWarning("Inbox thread {ThreadId} breached its SLA deadline at {BreachedAt}.", thread.Id, breachedAt);
            return ScheduledOutcome.Succeeded("breached");
        }

        public Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
