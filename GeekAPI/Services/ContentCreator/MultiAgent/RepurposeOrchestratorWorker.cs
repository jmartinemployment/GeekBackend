using System.Collections.Concurrent;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// One-shot timers at the time another worker's lease lapses, so a workflow whose holder died is taken then, without polling. A timer
/// set again for the same workflow replaces the one before; when it fires it wakes the worker, which claims, or finds the lease
/// extended by the holder's next phase and sets a timer at the new time.
/// </summary>
public sealed class RepurposeLeaseTimers(RepurposeWorkQueue queue, TimeProvider clock) : IDisposable
{
    /// <summary>A second past the lapse, so the claim finds the lease gone rather than about to go.</summary>
    private static readonly TimeSpan PastLapse = TimeSpan.FromSeconds(1);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, (ITimer Timer, long Generation)> _timers = new();
    private long _generation;

    public void LookAgainAt(Guid runId, DateTimeOffset lapses)
    {
        var due = lapses - clock.GetUtcNow() + PastLapse;
        if (due < PastLapse) due = PastLapse;
        lock (_gate)
        {
            if (_timers.Remove(runId, out var previous)) previous.Timer.Dispose();
            var generation = ++_generation;
            var timer = clock.CreateTimer(_ => Fire(runId, generation), null, due, Timeout.InfiniteTimeSpan);
            _timers[runId] = (timer, generation);
        }
    }

    public int Armed
    {
        get { lock (_gate) return _timers.Count; }
    }

    private void Fire(Guid runId, long generation)
    {
        lock (_gate)
        {
            if (!_timers.TryGetValue(runId, out var armed) || armed.Generation != generation) return;
            _timers.Remove(runId);
            armed.Timer.Dispose();
        }

        queue.Wake(runId);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var (timer, _) in _timers.Values) timer.Dispose();
            _timers.Clear();
        }
    }
}

/// <summary>
/// The durable worker (plan, Step 2). It is woken through <see cref="RepurposeWorkQueue"/> when a run is started, by a lease timer, or
/// by the one sweep after a start, and runs at most <see cref="RepurposeWorkerSettings.MaxConcurrentRuns"/> workflows at a time, each
/// in a scope of its own. The sweep runs once, after an outgoing instance can no longer be running (Railway's overlap and draining,
/// then <see cref="RepurposeWorkerSettings.SweepMargin"/>), and takes every workflow left queued or with a lapsed lease, setting a
/// timer at each lease still held. A sweep that cannot read the workflows, or a run that fails where nothing can record it, stops
/// GeekAPI (<see cref="IStopGeekApi"/>), and the next start sweeps again. A second wake for a workflow already running here is
/// dropped: the run in hand finishes it.
/// </summary>
public sealed class RepurposeOrchestratorWorker(
    IServiceScopeFactory scopes,
    RepurposeWorkQueue queue,
    RepurposeLeaseTimers timers,
    RepurposeWorkerSettings settings,
    TimeProvider clock,
    IStopGeekApi stop,
    ILogger<RepurposeOrchestratorWorker> logger) : BackgroundService
{
    private readonly ConcurrentDictionary<Guid, Task> _running = new();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sweep = SweepAsync(stoppingToken);
        using var slots = new SemaphoreSlim(settings.MaxConcurrentRuns, settings.MaxConcurrentRuns);
        try
        {
            await foreach (var runId in queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!_running.TryAdd(runId, done.Task)) continue;
                try
                {
                    await slots.WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _running.TryRemove(runId, out _);
                    done.SetResult();
                    throw;
                }

                _ = Task.Run(async () =>
                {
                    try
                    {
                        await RunOneAsync(runId, stoppingToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        slots.Release();
                        _running.TryRemove(runId, out _);
                        done.SetResult();
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            // Each run in hand releases its workflow on the way out; the host's shutdown waits for that.
            await Task.WhenAll(_running.Values).ConfigureAwait(false);
            await sweep.ConfigureAwait(false);
        }
    }

    private async Task RunOneAsync(Guid runId, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var outcome = await scope.ServiceProvider.GetRequiredService<RepurposeWorkflowProcessor>()
                .ProcessAsync(runId, stoppingToken).ConfigureAwait(false);
            if (outcome.LookAgainAt is { } at && !stoppingToken.IsCancellationRequested) timers.LookAgainAt(runId, at);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            // Raised outside the processor's own handling: a claim or a failure GeekRepository did not answer.
            stop.Stop($"Workflow {runId} could not be processed, and nothing recorded why; GeekAPI's next start takes it back", $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    private async Task SweepAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(settings.SweepDelay, clock, stoppingToken).ConfigureAwait(false);
            await using var scope = scopes.CreateAsyncScope();
            var recoverable = await scope.ServiceProvider.GetRequiredService<IAgentRunStore>().ListRecoverableAsync(stoppingToken).ConfigureAwait(false);
            if (!recoverable.IsSuccess)
            {
                stop.Stop("The workflows left by an earlier start could not be read at GeekAPI's start", recoverable.Error!);
                return;
            }

            var now = clock.GetUtcNow();
            foreach (var workflow in recoverable.Value!)
            {
                if (workflow.LockedUntil is { } lapses && lapses > now) timers.LookAgainAt(workflow.Id, lapses);
                else if (!queue.Wake(workflow.Id)) logger.LogError("Workflow {RunId} could not be woken by the sweep (shutting down).", workflow.Id);
            }

            logger.LogInformation("The sweep found {Count} workflows to take back.", recoverable.Value!.Count);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
