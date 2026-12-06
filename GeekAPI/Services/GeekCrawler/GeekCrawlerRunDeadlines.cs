using System.Collections.Concurrent;
using GeekAPI.HttpClients;
using GeekAPI.Services;

namespace GeekAPI.Services.GeekCrawler;

/// <summary>The run reads and the one write the stall check makes, each in its own scope, since the repository is scoped.</summary>
public interface IGeekCrawlerRunStore
{
    Task<GeekCrawlerRunDto?> GetRunAsync(Guid runId, CancellationToken ct);

    Task<IReadOnlyList<GeekCrawlerRunDto>> GetRunsByStatusAsync(string status, int limit, CancellationToken ct);

    Task<GeekCrawlerPageActivityDto?> GetPageActivityAsync(Guid runId, CancellationToken ct);

    /// <summary>Sets the run back to pending, so a worker can take it again.</summary>
    Task RequeueAsync(Guid runId, CancellationToken ct);
}

/// <summary>What the ingest path tells the stall check: a run had an event, so its next check is due after <paramref name="after"/>.</summary>
public interface IGeekCrawlerRunDeadlines
{
    void Arm(Guid runId, TimeSpan after);
}

/// <summary>The run store over GeekRepository, one scope per call.</summary>
public sealed class ScopedGeekCrawlerRunStore(IServiceScopeFactory scopes) : IGeekCrawlerRunStore
{
    public async Task<GeekCrawlerRunDto?> GetRunAsync(Guid runId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>()
            .GetRunAsync(runId, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GeekCrawlerRunDto>> GetRunsByStatusAsync(string status, int limit, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>()
            .GetRunsByStatusAsync(status, limit, ct).ConfigureAwait(false);
    }

    public async Task<GeekCrawlerPageActivityDto?> GetPageActivityAsync(Guid runId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>()
            .GetPageActivityAsync(runId, ct).ConfigureAwait(false);
    }

    public async Task RequeueAsync(Guid runId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>()
            .PatchRunAsync(runId, new PatchGeekCrawlerRunCommand(Status: "pending"), ct).ConfigureAwait(false);
    }
}

/// <summary>
/// One check per running run (plans/remove-polling.md, step 5), not a scan. Each progress event arms the run's check for the grace the
/// run is owed. When the check is due it reads the run and its pages: a run gone quiet is set back to pending and woken, as the scan
/// did; a run still making progress is checked again at the time its last page would make it stale. Nothing ticks.
/// </summary>
public sealed class GeekCrawlerRunDeadlines : IGeekCrawlerRunDeadlines
{
    /// <summary>How long a failed read or requeue waits before it is tried again.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>The most running runs read at startup. Matches the scan it replaces.</summary>
    public const int StartupLimit = 200;

    private static readonly TimeSpan NoProgressCheck = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _timers = new();
    private readonly IGeekCrawlerRunStore _store;
    private readonly GeekCrawlerWake _wake;
    private readonly bool _enabled;
    private readonly TimeProvider _clock;
    private readonly ILogger<GeekCrawlerRunDeadlines> _logger;

    public GeekCrawlerRunDeadlines(
        IGeekCrawlerRunStore store,
        GeekCrawlerWake wake,
        GeekCrawlerOptions options,
        TimeProvider clock,
        ILogger<GeekCrawlerRunDeadlines> logger)
    {
        _store = store;
        _wake = wake;
        _enabled = !(options.SeedsOnly || options.WakeZeroPagePendingOnly);
        _clock = clock;
        _logger = logger;
    }

    /// <summary>How many runs have a check armed.</summary>
    public int ArmedCount => _timers.Count;

    public void Arm(Guid runId, TimeSpan after)
    {
        if (!_enabled)
            return;

        var timer = new CancellationTokenSource();
        _timers.AddOrUpdate(
            runId,
            timer,
            (_, previous) =>
            {
                previous.Cancel();
                return timer;
            });
        _ = RunAsync(runId, _clock.GetUtcNow() + after, timer);
    }

    /// <summary>Arms a check for every running run, once. Runs at startup, after the worker's own orphan pass.</summary>
    public async Task RebuildAsync(CancellationToken ct)
    {
        if (!_enabled)
            return;

        var running = await _store.GetRunsByStatusAsync("running", StartupLimit, ct).ConfigureAwait(false);
        foreach (var run in running)
            Arm(run.Id, NoProgressCheck);
    }

    private async Task RunAsync(Guid runId, DateTimeOffset dueUtc, CancellationTokenSource timer)
    {
        try
        {
            await WaitUntilAsync(dueUtc, timer.Token).ConfigureAwait(false);
            await CheckAsync(runId, timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
            // Replaced by a newer check for the same run.
        }
        catch (Exception ex) when (HostedServiceScan.ShouldLogAndContinue(ex, timer.Token))
        {
            _logger.LogError(ex, "Stall check for Geek-Crawler run {RunId} failed; trying again in {Minutes} minute(s).", runId, RetryDelay.TotalMinutes);
            Arm(runId, RetryDelay);
        }
        finally
        {
            // Removes this check only while it is still the armed one, so a newer check for the run is never removed.
            _timers.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(runId, timer));
        }
    }

    private async Task WaitUntilAsync(DateTimeOffset dueUtc, CancellationToken ct)
    {
        for (var remaining = dueUtc - _clock.GetUtcNow(); remaining > TimeSpan.Zero; remaining = dueUtc - _clock.GetUtcNow())
        {
            await Task.Delay(remaining, _clock, ct).ConfigureAwait(false);
        }
    }

    private async Task CheckAsync(Guid runId, CancellationToken ct)
    {
        var run = await _store.GetRunAsync(runId, ct).ConfigureAwait(false);
        if (run is null || !string.Equals(run.Status, "running", StringComparison.OrdinalIgnoreCase))
            return; // Finished, or not running: nothing to watch.

        var activity = await _store.GetPageActivityAsync(runId, ct).ConfigureAwait(false);
        if (activity is null)
        {
            Arm(runId, NoProgressCheck);
            return;
        }

        var now = _clock.GetUtcNow();
        var lastCrawled = activity.LastCrawledAtUtc;
        var stalled = activity.PageCount == 0
            ? GeekCrawlerRecovery.ShouldRecoverRunningOrphan(run, now, hasSavedPages: false)
            : lastCrawled is DateTimeOffset last && GeekCrawlerRecovery.ShouldRecoverStalledRunning(run, now, last);

        if (stalled)
        {
            await _store.RequeueAsync(runId, ct).ConfigureAwait(false);
            _wake.Wake(runId);
            _logger.LogInformation("Stall recovery reset and woke Geek-Crawler run {RunId} to pending.", runId);
            return;
        }

        // Still making progress, or not yet stale: check again when it would become stale.
        var dueAt = activity.PageCount == 0
            ? run.StartedAtUtc is DateTimeOffset started ? started + GeekCrawlerRecovery.PendingWakeGrace : now + NoProgressCheck
            : (lastCrawled ?? now) + GeekCrawlerRecovery.StalledRunningGrace;
        var after = dueAt - now;
        Arm(runId, after > TimeSpan.Zero ? after : GeekCrawlerRecovery.PendingWakeGrace);
    }
}
