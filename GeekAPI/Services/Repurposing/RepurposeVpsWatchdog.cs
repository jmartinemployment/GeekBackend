using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;

namespace GeekAPI.Services.Repurposing;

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
/// (<see cref="IRepurposeWorkflowStore.ExpireVpsWaitAsync"/>), so a report that arrived first always wins, and two instances during a
/// deploy fail a run once. A store that cannot answer is said in the log and tried again <see cref="RetryAfter"/> later.
/// </para>
/// </summary>
public sealed class RepurposeVpsWatchdog(
    IServiceScopeFactory scopes,
    RepurposeWorkerSettings settings,
    TimeProvider clock,
    ILogger<RepurposeVpsWatchdog> logger) : BackgroundService, IVpsWaitWatch
{
    /// <summary>How soon a wait that could not be read or failed is tried again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, (ITimer Timer, long Generation)> _timers = new();
    private long _generation;
    private CancellationToken _stopping = CancellationToken.None;

    /// <summary>The timers armed now, for the tests.</summary>
    public int Armed
    {
        get { lock (_gate) return _timers.Count; }
    }

    /// <summary>Arms the wait's timer at its deadline, replacing any timer the run already had.</summary>
    public void Watch(VpsWait wait) => Arm(wait, wait.Since + settings.MaxVpsWait - clock.GetUtcNow());

    /// <summary>Arms a timer for every run waiting now. A store that cannot answer is said, and asked again after <see cref="RetryAfter"/>.</summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await using var scope = scopes.CreateAsyncScope();
                var waits = await scope.ServiceProvider.GetRequiredService<IRepurposeWorkflowStore>().ListVpsWaitsAsync(stoppingToken).ConfigureAwait(false);
                if (waits.IsSuccess)
                {
                    foreach (var wait in waits.Value!) Watch(wait);
                    logger.LogInformation("The watchdog is watching {Count} runs waiting for the media server.", waits.Value!.Count);
                    return;
                }

                logger.LogError("The runs waiting for the media server could not be read: {Error}. Asked again in {Minutes} minutes.", waits.Error, RetryAfter.TotalMinutes);
                await Task.Delay(RetryAfter, clock, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>The words a run's failure says, at <paramref name="step"/>, after <paramref name="limit"/>.</summary>
    public static string ExpiredError(string step, TimeSpan limit)
    {
        var what = step == RepurposeWorkflowSteps.VpsTranscription ? "the transcription" : "the cutting of the Shorts";
        return $"The media server did not report on {what} within {limit.TotalHours:0.#} hours, so the run was stopped. Start it again; if this happens again, the media server needs looking at.";
    }

    /// <summary>Fails the wait if it is still the one this timer was armed for. Answers when to look again, or null when done.</summary>
    internal async Task<TimeSpan?> ExpireAsync(VpsWait wait, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var workflows = scope.ServiceProvider.GetRequiredService<IRepurposeWorkflowStore>();
            var expired = await workflows.ExpireVpsWaitAsync(wait.Id, new ExpireVpsWaitCommand(wait.Step, wait.Since, ExpiredError(wait.Step, settings.MaxVpsWait)), ct).ConfigureAwait(false);
            if (expired.IsSuccess)
            {
                logger.LogWarning(
                    "Workflow {WorkflowId} waited for the media server at {Step} since {Since} with no report, and was failed.", wait.Id, wait.Step, wait.Since);
                await scope.ServiceProvider.GetRequiredService<IRepurposeProgressNotifier>()
                    .WorkflowProgressAsync(wait.TenantId, wait.Id, RepurposeWorkflowStatuses.Failed, wait.Step, null, ct).ConfigureAwait(false);
                return null;
            }

            if (expired.ErrorCode is RepurposingFailureCodes.Conflict or RepurposingFailureCodes.NotFound)
            {
                logger.LogInformation("Workflow {WorkflowId} moved on before its wait for the media server ran out: {Error}", wait.Id, expired.Error);
                return null;
            }

            logger.LogError(
                "Workflow {WorkflowId}'s wait for the media server ran out but it could not be failed: {Error}. Tried again in {Minutes} minutes.",
                wait.Id, expired.Error, RetryAfter.TotalMinutes);
            return RetryAfter;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failing workflow {WorkflowId}'s overlong wait for the media server threw. Tried again in {Minutes} minutes.", wait.Id, RetryAfter.TotalMinutes);
            return RetryAfter;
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
        }

        _ = Task.Run(async () =>
        {
            var again = await ExpireAsync(wait, _stopping).ConfigureAwait(false);
            if (again is { } after && !_stopping.IsCancellationRequested) Arm(wait, after);
        }, CancellationToken.None);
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
