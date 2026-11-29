using System.Collections.Concurrent;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;

namespace GeekAPI.Services.Social.Scheduling;

/// <summary>What the operator actions need of the scheduler: arm a post's timer, and stop one the store has cancelled.</summary>
public interface IHeldPostScheduler
{
    /// <summary>True once the queued posts have been loaded and their timers armed, since this process started.</summary>
    bool Hydrated { get; }

    /// <summary>Arms the timer of a post the store just accepted. If the queued posts have not been loaded yet, they are loaded first.</summary>
    Task RegisterAsync(Guid heldPostId, DateTime publishAtUtc, CancellationToken ct);

    /// <summary>Stops the timer of a post the store has already moved to cancelled; false when no timer was waiting for it.</summary>
    bool Disarm(Guid heldPostId);
}

/// <summary>What happens when a post's timer fires. Separate so the scheduler can be tested without a store or a platform.</summary>
public interface IHeldPostRunner
{
    Task RunAsync(Guid heldPostId, DateTime publishAtUtc, CancellationToken ct);
}

/// <summary>
/// Holds one exact, single-shot, in-memory timer per held post and fires it once. There is no loop, no ticker and no
/// polling: a timer is a single Task.Delay until the post's time (chained when the wait is longer than
/// <see cref="MaxChunk"/>), and the database is the source of truth. A restart loses the timers and rebuilds them once
/// from the store. GeekAPI never touches Postgres; every read and write goes through <see cref="ISocialStore"/>.
/// </summary>
/// <remarks>
/// A hydration that cannot reach the store is retried a few times, then reported loudly and tried again at the next
/// scheduling event. It never blocks startup (this is a BackgroundService; nothing waits on it). Who sends a post is
/// decided by the store's atomic claim, never by this dictionary: after a rolling deploy two containers may each hold a
/// timer for the same post, and only one wins the claim.
/// </remarks>
public sealed class HeldPostScheduler : BackgroundService, IHeldPostScheduler
{
    internal const int HydrationAttempts = 5;
    internal static readonly TimeSpan HydrationGap = TimeSpan.FromSeconds(2);

    /// <summary>A post that fires more than this long after its time is not sent; its targets become missed.</summary>
    internal static readonly TimeSpan LateGrace = TimeSpan.FromMinutes(15);

    /// <summary>Only a claim older than this is treated as dead at startup. A younger one belongs to a live container.</summary>
    internal static readonly TimeSpan StaleClaim = TimeSpan.FromMinutes(5);

    /// <summary>No single Task.Delay is longer than this, so none can run into a timer limit.</summary>
    internal static readonly TimeSpan MaxChunk = TimeSpan.FromDays(24);

    /// <summary>The earliest a person may schedule a post, and the latest. Checked where a post is accepted.</summary>
    public static readonly TimeSpan MinLead = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan MaxLead = TimeSpan.FromDays(60);

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _timers = new();
    private readonly SemaphoreSlim _hydrating = new(1, 1);
    private readonly IServiceScopeFactory _scopes;
    private readonly TimeProvider _clock;
    private readonly ILogger<HeldPostScheduler> _logger;
    private CancellationToken _stopping;
    private volatile bool _hydrated;

    public HeldPostScheduler(IServiceScopeFactory scopes, TimeProvider clock, ILogger<HeldPostScheduler> logger)
    {
        _scopes = scopes;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>The number of timers waiting. Used by tests and the status page.</summary>
    public int Waiting => _timers.Count;

    /// <inheritdoc />
    public bool Hydrated => _hydrated;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        try
        {
            await HydrateAsync(stoppingToken).ConfigureAwait(false);
            // The timers run on their own; this task only keeps the service alive until the host stops.
            await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            foreach (var timer in _timers.Values) timer.Cancel();
        }
    }

    /// <inheritdoc />
    public async Task RegisterAsync(Guid heldPostId, DateTime publishAtUtc, CancellationToken ct)
    {
        // A store that was down at boot is picked up at the next scheduling event.
        if (!_hydrated)
            await HydrateAsync(ct).ConfigureAwait(false);
        Arm(heldPostId, publishAtUtc);
    }

    /// <inheritdoc />
    public bool Disarm(Guid heldPostId)
    {
        if (!_timers.TryRemove(heldPostId, out var timer)) return false;
        // Cancel only. RunAsync owns the source and disposes it in its finally.
        timer.Cancel();
        return true;
    }

    private void Arm(Guid heldPostId, DateTime publishAtUtc)
    {
        var timer = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        // A second registration of the same post replaces the first, so one post never has two timers.
        // Cancel only: the replaced timer's RunAsync disposes its own source.
        if (_timers.TryGetValue(heldPostId, out var existing))
            existing.Cancel();
        _timers[heldPostId] = timer;
        _ = RunAsync(heldPostId, publishAtUtc, timer);
    }

    private async Task RunAsync(Guid heldPostId, DateTime publishAtUtc, CancellationTokenSource timer)
    {
        try
        {
            // Chained waits: a wait is never longer than MaxChunk, and the remaining time is recomputed from the clock.
            while (true)
            {
                var remaining = publishAtUtc - _clock.GetUtcNow().UtcDateTime;
                if (remaining <= TimeSpan.Zero) break;
                await Task.Delay(remaining > MaxChunk ? MaxChunk : remaining, _clock, timer.Token).ConfigureAwait(false);
            }

            // Drop our own entry first: from here the post is no longer cancellable by Disarm, and the store's atomic
            // claim, not this dictionary, decides who sends it.
            _timers.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(heldPostId, timer));
            using var scope = _scopes.CreateScope();
            var runner = scope.ServiceProvider.GetRequiredService<IHeldPostRunner>();
            await runner.RunAsync(heldPostId, publishAtUtc, _stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled by Disarm or by shutdown: nothing to do. A shutdown leaves the row queued; the next start re-arms it.
        }
        catch (Exception ex)
        {
            // The runner reports its own failures. Anything that escapes is a bug: logged, and the row stays as the
            // store left it (queued, or processing until the stale-claim recovery fails it). It is never sent twice.
            _logger.LogError(ex, "A held post's timer failed unexpectedly: {HeldPostId}", heldPostId);
        }
        finally
        {
            // The only place a timer's source is disposed. A replacement may already own this post's dictionary entry,
            // so remove only our own.
            _timers.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(heldPostId, timer));
            timer.Dispose();
        }
    }

    /// <summary>
    /// Fails claims old enough to be dead, then reads every queued post once and arms its timer. Safe to call more than
    /// once and from several callers: one runs at a time and the rest wait, then find it done.
    /// </summary>
    private async Task HydrateAsync(CancellationToken ct)
    {
        // The caller's token only bounds how long the caller waits for its turn. Hydration itself runs on the
        // scheduler's own stopping token, so a request whose client disconnects cannot abort it for everyone.
        await _hydrating.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_hydrated) return;

            for (var attempt = 1; attempt <= HydrationAttempts; attempt++)
            {
                if (await TryHydrateOnceAsync(_stopping).ConfigureAwait(false))
                {
                    _hydrated = true;
                    return;
                }
                if (attempt < HydrationAttempts)
                    await Task.Delay(HydrationGap, _clock, _stopping).ConfigureAwait(false);
            }

            // Loud, not silent. The queued posts are safe in the database; they wait for the next scheduling event.
            _logger.LogCritical(
                "Held posts could not be loaded after {Attempts} attempts. Scheduled posts will not fire until the store answers; hydration is tried again at the next scheduling event.",
                HydrationAttempts);
            await KeepFailureAsync("load held posts at startup", _stopping).ConfigureAwait(false);
        }
        finally
        {
            _hydrating.Release();
        }
    }

    private async Task<bool> TryHydrateOnceAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ISocialStore>();
            var now = _clock.GetUtcNow().UtcDateTime;

            // Claims left by a container that died mid-send. They are failed (outcome_unknown), never re-sent.
            var stale = await store.FailStaleHeldPostsAsync(
                new FailStaleHeldPostsCommand { ClaimedBefore = now - StaleClaim, At = now }, ct).ConfigureAwait(false);
            if (!stale.IsSuccess)
            {
                _logger.LogWarning("Stale held-post claims could not be failed: {Code} {Error}", stale.ErrorCode, stale.Error);
                return false;
            }
            if (stale.Value!.HeldPostIds.Count > 0)
            {
                _logger.LogError(
                    "{Count} held post(s) were being sent when GeekAPI last stopped and were failed with an unknown outcome; they are not sent again: {HeldPostIds}",
                    stale.Value.HeldPostIds.Count, string.Join(", ", stale.Value.HeldPostIds));
            }

            var queued = await store.ListQueuedHeldPostsAsync(ct).ConfigureAwait(false);
            if (!queued.IsSuccess)
            {
                _logger.LogWarning("Queued held posts could not be listed: {Code} {Error}", queued.ErrorCode, queued.Error);
                return false;
            }

            foreach (var held in queued.Value!)
                Arm(held.Id, held.PublishAt);

            _logger.LogInformation("Held posts loaded: {Count} timer(s) armed.", queued.Value!.Count);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Loading held posts failed.");
            return false;
        }
    }

    private async Task KeepFailureAsync(string step, CancellationToken ct)
    {
        try
        {
            using var scope = _scopes.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<ISocialStore>();
            // Written to the store when it answers; when it does not, the critical log above is what survives.
            await store.RecordStepFailureAsync(new RecordSocialStepFailureCommand
            {
                TenantId = null,
                Step = step,
                Code = SocialFailureCodes.StoreUnavailable,
                At = _clock.GetUtcNow().UtcDateTime,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "The held-post hydration failure could not be kept in the store.");
        }
    }
}
