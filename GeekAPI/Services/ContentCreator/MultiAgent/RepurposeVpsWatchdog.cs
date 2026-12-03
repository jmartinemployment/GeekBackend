using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>What the handoff tells the watchdog when it releases a run to the media server.</summary>
public interface IVpsWaitWatch
{
    void Watch(VpsWait wait);
}

/// <summary>
/// Fails a run whose wait for the media server goes on past <see cref="RepurposeWorkerSettings.MaxVpsWait"/>. The media server's
/// reports survive GeekAPI being down and its own restarts (its outbox), so a wait that long means the report will not come: a job file
/// it could not read, a report GeekAPI refused, or a server that is gone. Without this the run would wait for ever with nothing said.
/// <para>
/// One timer per wait, without polling: armed by the handoff when it releases a run to the media server, and for every wait at each
/// start. When it fires the run is failed only if it is still waiting at the same step and unchanged since the wait began
/// (<see cref="IAgentRunStore.ExpireVpsWaitAsync"/>), so a report that arrived first always wins, and two instances during a
/// deploy fail a run once. Nothing is retried on a timer: a store that answers with an error, or does not answer, at the start or at a
/// deadline stops GeekAPI (<see cref="IStopGeekApi"/>), and the next start's load arms that wait again, at once when it is past.
/// </para>
/// </summary>
public sealed class RepurposeVpsWatchdog(
    IServiceScopeFactory scopes,
    RepurposeWorkerSettings settings,
    TimeProvider clock,
    IStopGeekApi stop,
    ILogger<RepurposeVpsWatchdog> logger) : BackgroundService, IVpsWaitWatch
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, (ITimer Timer, long Generation)> _timers = new();
    private readonly HashSet<Task> _running = [];
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _generation;
    private CancellationToken _stopping = CancellationToken.None;

    /// <summary>The timers armed now, for the tests.</summary>
    public int Armed
    {
        get { lock (_gate) return _timers.Count; }
    }

    /// <summary>Arms the wait's timer at its deadline, replacing any timer the run already had.</summary>
    public void Watch(VpsWait wait) => Arm(wait, wait.Since + settings.MaxVpsWait - clock.GetUtcNow());

    /// <summary>Completes when the start's load has armed every wait, or stopped GeekAPI.</summary>
    public Task Loaded => _loaded.Task;

    /// <summary>Completes when every deadline fired so far has been dealt with.</summary>
    public Task IdleAsync()
    {
        lock (_gate) return Task.WhenAll(_running.ToArray());
    }

    /// <summary>Arms a timer for every run waiting now, once per start. A store that cannot answer stops GeekAPI.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var waits = await scope.ServiceProvider.GetRequiredService<IAgentRunStore>().ListVpsWaitsAsync(stoppingToken).ConfigureAwait(false);
            if (!waits.IsSuccess)
            {
                stop.Stop("The runs waiting for the media server could not be read at GeekAPI's start", waits.Error!);
                return;
            }

            foreach (var wait in waits.Value!) Watch(wait);
            logger.LogInformation("The watchdog is watching {Count} runs waiting for the media server.", waits.Value!.Count);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _loaded.TrySetResult();
        }
    }

    /// <summary>The words a run's failure says, at <paramref name="step"/>, after <paramref name="limit"/>.</summary>
    public static string ExpiredError(string step, TimeSpan limit)
    {
        var what = step == AgentRunSteps.VpsTranscription ? "the transcription" : "the cutting of the Shorts";
        return $"The media server did not report on {what} within {limit.TotalHours:0.#} hours, so the run was stopped. Start it again; if this happens again, the media server needs looking at.";
    }

    /// <summary>Fails the wait if it is still the one this timer was armed for.</summary>
    internal async Task ExpireAsync(VpsWait wait, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var workflows = scope.ServiceProvider.GetRequiredService<IAgentRunStore>();
            var expired = await workflows.ExpireVpsWaitAsync(wait.Id, new ExpireVpsWaitCommand(wait.Step, wait.Since, ExpiredError(wait.Step, settings.MaxVpsWait)), ct).ConfigureAwait(false);
            if (expired.IsSuccess)
            {
                logger.LogWarning(
                    "Workflow {RunId} waited for the media server at {Step} since {Since} with no report, and was failed.", wait.Id, wait.Step, wait.Since);
                await scope.ServiceProvider.GetRequiredService<IAgentRunNotifier>()
                    .RunProgressAsync(wait.WorkspaceId, wait.Id, AgentRunStatuses.Failed, wait.Step, null, ct).ConfigureAwait(false);
                await scope.ServiceProvider.GetRequiredService<IMediaStaging>().ClearRunAsync(expired.Value!, ct).ConfigureAwait(false);
                return;
            }

            if (expired.ErrorCode is StoreFailureCodes.Conflict or StoreFailureCodes.NotFound)
            {
                logger.LogInformation("Workflow {RunId} moved on before its wait for the media server ran out: {Error}", wait.Id, expired.Error);
                return;
            }

            stop.Stop($"Workflow {wait.Id}'s wait for the media server ran out but it could not be failed; GeekAPI's next start fails it", expired.Error!);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Failing workflow {RunId}'s overlong wait for the media server threw. GeekAPI's next start fails it.", wait.Id);
        }
    }

    private void Arm(VpsWait wait, TimeSpan due)
    {
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        lock (_gate)
        {
            if (_timers.Remove(wait.Id, out var previous)) previous.Timer.Dispose();
            // The generation, not the timer, names this arming. The timer is stored before it is started, so one due at once, which a
            // clock may fire on this very thread, finds itself armed.
            var generation = ++_generation;
            var timer = clock.CreateTimer(_ => Fire(wait, generation), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            _timers[wait.Id] = (timer, generation);
            timer.Change(due, Timeout.InfiniteTimeSpan);
        }
    }

    private void Fire(VpsWait wait, long generation)
    {
        lock (_gate)
        {
            // A later Watch for the same run replaced this timer: that one decides.
            if (!_timers.TryGetValue(wait.Id, out var armed) || armed.Generation != generation) return;
            _timers.Remove(wait.Id);
            armed.Timer.Dispose();

            var run = Task.Run(() => ExpireAsync(wait, _stopping), CancellationToken.None);
            _running.Add(run);
            run.ContinueWith(done =>
            {
                lock (_gate) _running.Remove(done);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    public override void Dispose()
    {
        lock (_gate)
        {
            foreach (var (timer, _) in _timers.Values) timer.Dispose();
            _timers.Clear();
        }

        base.Dispose();
    }
}
