using GeekApplication.Results;

namespace GeekAPI.Services.Scheduling;

/// <summary>One item waiting for its time: which kind of work it is, which one, and when it runs.</summary>
public sealed record ScheduledItem(string Kind, Guid Id, DateTimeOffset At);

/// <summary>
/// What running an item came to: done, with what it made, or failed, with why in words and, where its work names one, the kind of
/// failure. An item reached too late is <see cref="MissedTime"/>.
/// </summary>
public sealed record ScheduledOutcome(bool Done, string? Result, string? Error, string? Kind = null)
{
    /// <summary>The kind of an item the scheduler reached after its work's late limit: it was not run.</summary>
    public const string MissedTime = "missed_time";

    public static ScheduledOutcome Succeeded(string? result) => new(true, result, null);

    public static ScheduledOutcome Failed(string error, string? kind = null) => new(false, null, error, kind);

    public static ScheduledOutcome Missed(string why) => new(false, null, why, MissedTime);
}

/// <summary>
/// What claiming an item answered: taken by this instance alone; left, because it is not this instance's to run (it moved, it is gone,
/// or another instance took it); or failed, because the client's store could not answer.
/// </summary>
public sealed record ScheduledClaim(IClaimedItem? Claimed, string? Left, string? Error)
{
    public static ScheduledClaim Taken(IClaimedItem claimed) => new(claimed, null, null);

    public static ScheduledClaim LeftAlone(string why) => new(null, why, null);

    public static ScheduledClaim Failed(string error) => new(null, null, error);
}

/// <summary>An item this instance holds: it runs it once and finishes it once. Disposing it lets go of what the claim opened.</summary>
public interface IClaimedItem : IAsyncDisposable
{
    Task<ScheduledOutcome> RunAsync(CancellationToken ct);

    /// <summary>Writes the outcome to the client's store and tells the client's screen.</summary>
    Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct);
}

/// <summary>
/// A kind of work the <see cref="Scheduler"/> runs at a time. The client keeps its items in its own store and says how one is claimed,
/// run and finished; the scheduler only keeps the time.
/// </summary>
public interface IScheduledWork
{
    string Kind { get; }

    /// <summary>
    /// Called once at GeekAPI's start: settles what an earlier start left claimed, and answers every item of this kind waiting for its
    /// time. A failure stops GeekAPI with its error (<see cref="IStopGeekApi"/>).
    /// </summary>
    Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct);

    /// <summary>Takes the item for this instance alone, by one compare-and-set on the item's state and time in the client's store.</summary>
    Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct);

    /// <summary>
    /// The failure an item claimed <paramref name="late"/> past its time finishes with, without running; null when it still runs. A
    /// late item is never ignored: it is claimed and finished with these words.
    /// </summary>
    string? TooLate(TimeSpan late);
}

/// <summary>The scheduler as a client's routes see it: an item scheduled is watched, one unscheduled is forgotten.</summary>
public interface IScheduler
{
    void Watch(ScheduledItem item);

    void Forget(string kind, Guid id);
}

/// <summary>
/// How long the scheduler waits after GeekAPI starts before it loads: past the deploy overlap, so an item scheduled on the outgoing
/// instance is loaded here (<see cref="Repurposing.RepurposeWorkerSettings.SweepDelay"/>).
/// </summary>
public sealed record SchedulerSettings(TimeSpan StartDelay);

/// <summary>
/// GeekAPI's scheduler: runs each item of every registered <see cref="IScheduledWork"/> at its time, with no polling. One single-shot
/// timer per item; a time further ahead than <see cref="LongestTimer"/> is reached in steps, each re-armed where it fires. Watching an
/// item again replaces its timer, forgetting it disposes it, and so does stopping.
/// <para>
/// At its time an item is claimed, run and finished, each by its client. An item claimed more than its work allows past its time is
/// finished as late without running. Nothing is retried on a timer: when the client's store answers a load or a claim with an error, or
/// does not answer, GeekAPI stops (<see cref="IStopGeekApi"/>), Railway starts it again, and that start loads the item again.
/// </para>
/// </summary>
public sealed class Scheduler : BackgroundService, IScheduler
{
    /// <summary>The longest one timer is set for; a .NET timer refuses a due time past about 49 days.</summary>
    public static readonly TimeSpan LongestTimer = TimeSpan.FromDays(7);

    private readonly Dictionary<string, IScheduledWork> _works;
    private readonly SchedulerSettings _settings;
    private readonly TimeProvider _clock;
    private readonly IStopGeekApi _stop;
    private readonly ILogger<Scheduler> _logger;
    private readonly object _gate = new();
    private readonly Dictionary<(string Kind, Guid Id), (ITimer Timer, long Generation)> _timers = new();
    private readonly HashSet<Task> _running = [];
    private readonly TaskCompletionSource _loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _generation;
    private CancellationToken _stopping = CancellationToken.None;

    public Scheduler(IEnumerable<IScheduledWork> works, SchedulerSettings settings, TimeProvider clock, IStopGeekApi stop, ILogger<Scheduler> logger)
    {
        _works = new Dictionary<string, IScheduledWork>(StringComparer.Ordinal);
        foreach (var work in works)
        {
            if (!_works.TryAdd(work.Kind, work))
                throw new InvalidOperationException($"Two kinds of scheduled work are both named {work.Kind}.");
        }

        _settings = settings;
        _clock = clock;
        _stop = stop;
        _logger = logger;
    }

    /// <summary>The timers armed now.</summary>
    public int Armed
    {
        get { lock (_gate) return _timers.Count; }
    }

    /// <summary>Completes when the start's load has armed every item, or stopped GeekAPI.</summary>
    public Task Loaded => _loaded.Task;

    /// <summary>Completes when every item fired so far has finished.</summary>
    public Task IdleAsync()
    {
        lock (_gate) return Task.WhenAll(_running.ToArray());
    }

    /// <summary>Arms the item's timer at its time, replacing any it had.</summary>
    public void Watch(ScheduledItem item)
    {
        if (!_works.ContainsKey(item.Kind))
            throw new InvalidOperationException($"No scheduled work named {item.Kind} is registered, so {item.Id} cannot be watched.");
        lock (_gate) ArmLocked(item);
    }

    /// <summary>Disposes the item's timer, if it has one.</summary>
    public void Forget(string kind, Guid id)
    {
        lock (_gate)
        {
            if (_timers.Remove((kind, id), out var armed)) armed.Timer.Dispose();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try
        {
            await Task.Delay(_settings.StartDelay, _clock, stoppingToken).ConfigureAwait(false);
            foreach (var work in _works.Values)
            {
                var loaded = await work.LoadAsync(stoppingToken).ConfigureAwait(false);
                if (!loaded.IsSuccess)
                {
                    _stop.Stop($"The scheduler's {work.Kind} items could not be loaded at GeekAPI's start", loaded.Error!);
                    return;
                }

                foreach (var item in loaded.Value!)
                {
                    if (item.Kind != work.Kind)
                    {
                        _stop.Stop($"The scheduler's {work.Kind} items could not be loaded at GeekAPI's start", $"Its load answered an item of kind {item.Kind}.");
                        return;
                    }

                    Watch(item);
                }

                _logger.LogInformation("The scheduler armed {Count} {Kind} items.", loaded.Value!.Count, work.Kind);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stop.Stop("The scheduler's items could not be loaded at GeekAPI's start", $"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _loaded.TrySetResult();
        }
    }

    /// <summary>
    /// Sets the timer for the item's time, or for <see cref="LongestTimer"/> when that is sooner. The generation, not the timer, names
    /// this arming, and the timer is stored before it is started, so one due at once, which a clock may fire on this very thread, finds
    /// itself armed. Called under the gate.
    /// </summary>
    private void ArmLocked(ScheduledItem item)
    {
        var due = item.At - _clock.GetUtcNow();
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (due > LongestTimer) due = LongestTimer;

        var key = (item.Kind, item.Id);
        if (_timers.Remove(key, out var previous)) previous.Timer.Dispose();
        var generation = ++_generation;
        var timer = _clock.CreateTimer(_ => Fire(item, generation), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _timers[key] = (timer, generation);
        timer.Change(due, Timeout.InfiniteTimeSpan);
    }

    private void Fire(ScheduledItem item, long generation)
    {
        lock (_gate)
        {
            var key = (item.Kind, item.Id);
            // A later Watch for the same item replaced this timer: that one decides.
            if (!_timers.TryGetValue(key, out var armed) || armed.Generation != generation) return;
            // A step towards a time further ahead than one timer reaches: armed again, in place, so no Watch slips in between.
            if (_clock.GetUtcNow() < item.At)
            {
                ArmLocked(item);
                return;
            }

            _timers.Remove(key);
            armed.Timer.Dispose();

            var run = Task.Run(() => RunAsync(item, _stopping), CancellationToken.None);
            _running.Add(run);
            run.ContinueWith(done =>
            {
                lock (_gate) _running.Remove(done);
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>Claims the item, runs it unless it is too late, and finishes it with what happened.</summary>
    private async Task RunAsync(ScheduledItem item, CancellationToken ct)
    {
        var work = _works[item.Kind];
        try
        {
            var claim = await work.ClaimAsync(item, ct).ConfigureAwait(false);
            if (claim.Error is { } error)
            {
                _stop.Stop($"{item.Kind} {item.Id} could not be claimed at its time, so it did not run; GeekAPI's next start loads it again", error);
                return;
            }

            if (claim.Claimed is not { } claimed)
            {
                _logger.LogInformation("{Kind} {ItemId} was not run here: {Why}", item.Kind, item.Id, claim.Left);
                return;
            }

            await using (claimed.ConfigureAwait(false))
            {
                var outcome = work.TooLate(_clock.GetUtcNow() - item.At) is { } late
                    ? ScheduledOutcome.Missed(late)
                    : await claimed.RunAsync(ct).ConfigureAwait(false);
                await claimed.FinishAsync(outcome, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Kind} {ItemId} failed before its outcome could be written; GeekAPI's next start settles it.", item.Kind, item.Id);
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
