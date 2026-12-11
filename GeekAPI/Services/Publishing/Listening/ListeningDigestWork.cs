using System.Threading.Channels;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Listening;

public sealed record ListeningDigestTrigger(Guid WorkspaceId, string TriggerKind);

/// <summary>
/// Event-driven in-memory wake channel for Trend & Social Listening digests (zero polling).
/// Woken on material competitor <c>CrawlDiffComputed</c> or explicit operator request.
/// </summary>
public sealed class ListeningDigestWake
{
    private readonly Channel<ListeningDigestTrigger> _channel = Channel.CreateUnbounded<ListeningDigestTrigger>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    public ChannelReader<ListeningDigestTrigger> Reader => _channel.Reader;

    public bool Enqueue(Guid workspaceId, string triggerKind) =>
        workspaceId != Guid.Empty && _channel.Writer.TryWrite(new ListeningDigestTrigger(workspaceId, triggerKind));
}

/// <summary>
/// Event-driven background worker draining <see cref="ListeningDigestWake"/> (zero polling, zero timers).
/// </summary>
public sealed class ListeningDigestWorker(
    ListeningDigestWake wake,
    IServiceScopeFactory scopes,
    ILogger<ListeningDigestWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var req in wake.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var analyst = scope.ServiceProvider.GetRequiredService<TrendAnalystAgent>();
                var res = await analyst.GenerateDigestAsync(req.WorkspaceId, req.TriggerKind, stoppingToken).ConfigureAwait(false);
                if (!res.IsSuccess)
                {
                    logger.LogWarning(
                        "Listening digest worker ({Trigger}) failed for workspace {WorkspaceId}: {Error}",
                        req.TriggerKind, req.WorkspaceId, res.Error);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Listening digest worker threw for workspace {WorkspaceId}.", req.WorkspaceId);
            }
        }
    }
}

/// <summary>
/// Single-shot weekly scheduled digest work on GeekAPI's <see cref="Scheduler"/> (zero polling).
/// Loads workspaces with active monitors once at startup, arms one timer per workspace, and re-arms 7 days later.
/// </summary>
public sealed class ListeningDigestWork(
    IServiceScopeFactory scopes,
    TimeProvider clock,
    ILogger<ListeningDigestWork> logger) : IScheduledWork
{
    public const string KindName = "listening-digest";

    public string Kind => KindName;

    public string? TooLate(TimeSpan late) => null;

    public async Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IListeningIdeasStore>();
        var list = await store.ListWorkspacesForScheduledDigestAsync(ct).ConfigureAwait(false);
        if (!list.IsSuccess)
        {
            return Result<IReadOnlyList<ScheduledItem>>.Failure(
                $"Scheduled listening workspaces could not be loaded: {list.Error}", list.ErrorCode!);
        }

        IReadOnlyList<ScheduledItem> items = list.Value!
            .Select(w => new ScheduledItem(KindName, w.WorkspaceId, w.NextDueAt))
            .ToList();
        return Result<IReadOnlyList<ScheduledItem>>.Success(items);
    }

    public Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct) =>
        Task.FromResult(ScheduledClaim.Taken(new DigestRun(scopes, clock, item.Id, logger)));

    private sealed class DigestRun(
        IServiceScopeFactory scopes,
        TimeProvider clock,
        Guid workspaceId,
        ILogger<ListeningDigestWork> logger) : IClaimedItem
    {
        public async Task<ScheduledOutcome> RunAsync(CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var analyst = scope.ServiceProvider.GetRequiredService<TrendAnalystAgent>();
            var scheduler = scope.ServiceProvider.GetService<IScheduler>();

            var res = await analyst.GenerateDigestAsync(workspaceId, ListeningTriggerKinds.Scheduled, ct).ConfigureAwait(false);

            // Re-arm one single-shot timer 7 days ahead (zero polling).
            scheduler?.Watch(new ScheduledItem(KindName, workspaceId, clock.GetUtcNow().AddDays(7)));

            if (!res.IsSuccess)
            {
                logger.LogWarning("Scheduled listening digest failed for workspace {WorkspaceId}: {Error}", workspaceId, res.Error);
                return ScheduledOutcome.Failed(res.Error ?? "Listening digest failed.");
            }

            return ScheduledOutcome.Succeeded(res.Value!.Digest.Status);
        }

        public Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
