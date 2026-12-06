using System.Collections.Concurrent;
using GeekAPI.HttpClients;
using GeekAPI.Services;

namespace GeekAPI.Services.GeekCrawler;

/// <summary>The schedule store the timers read and claim through. Each call runs in its own scope, because the repository is scoped.</summary>
public interface IGeekCrawlerScheduleStore
{
    Task<GeekCrawlerScheduleDto?> GetScheduleAsync(Guid scheduleId, CancellationToken ct);

    /// <summary>A compare-and-set on the due time: null when the schedule is no longer due at the expected time, or is disabled.</summary>
    Task<GeekCrawlerScheduleDto?> ClaimScheduleAsync(Guid scheduleId, ClaimGeekCrawlerScheduleCommand command, CancellationToken ct);

    /// <summary>One page of enabled schedules after <paramref name="afterId"/>, in id order.</summary>
    Task<IReadOnlyList<GeekCrawlerScheduleDto>> ListEnabledSchedulesAsync(Guid? afterId, int limit, CancellationToken ct);
}

/// <summary>Starts one schedule's crawl. Answers Disabled when the schedule must not run again, and throws for any other failure.</summary>
public interface IGeekCrawlerScheduleStarter
{
    Task<ScheduleStart> StartAsync(GeekCrawlerScheduleDto schedule, CancellationToken ct);
}

public enum ScheduleStart
{
    Started,
    Disabled,
}

/// <summary>What the schedule endpoints tell the timers: a schedule was created or changed, or removed.</summary>
public interface IGeekCrawlerSchedules
{
    /// <summary>Fires the schedule at <paramref name="dueUtc"/>, replacing any earlier time for it.</summary>
    void Watch(Guid scheduleId, DateTimeOffset dueUtc);

    /// <summary>Stops the schedule's timer. A schedule with no timer is left alone.</summary>
    void Forget(Guid scheduleId);
}

/// <summary>The schedule store over GeekRepository, one scope per call.</summary>
public sealed class ScopedGeekCrawlerScheduleStore(IServiceScopeFactory scopes) : IGeekCrawlerScheduleStore
{
    public async Task<GeekCrawlerScheduleDto?> GetScheduleAsync(Guid scheduleId, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>()
            .GetScheduleAsync(scheduleId, ct).ConfigureAwait(false);
    }

    public async Task<GeekCrawlerScheduleDto?> ClaimScheduleAsync(Guid scheduleId, ClaimGeekCrawlerScheduleCommand command, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>()
            .ClaimScheduleAsync(scheduleId, command, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GeekCrawlerScheduleDto>> ListEnabledSchedulesAsync(Guid? afterId, int limit, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>()
            .ListEnabledSchedulesAsync(afterId, limit, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// One timer per enabled crawl schedule (plans/remove-polling.md, step 3). A timer waits until its schedule is due, claims the run
/// (a compare-and-set on the due time, so two containers cannot both start it), starts it, and arms again at the new due time.
/// Nothing ticks: a schedule is read when it is due, and at startup every enabled schedule is read once to arm it.
/// </summary>
public sealed class GeekCrawlerScheduleTimers : IGeekCrawlerSchedules
{
    /// <summary>No single delay is longer than this, so none runs into a timer limit.</summary>
    public static readonly TimeSpan MaxChunk = TimeSpan.FromDays(24);

    /// <summary>How long a failed read or start waits before it is tried again.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>The page size of the startup read.</summary>
    public const int PageSize = 200;

    /// <summary>Most crawls started at once, so a startup with many overdue schedules does not start them all together.</summary>
    private const int MaxConcurrentStarts = 4;

    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _timers = new();
    private readonly SemaphoreSlim _starts = new(MaxConcurrentStarts, MaxConcurrentStarts);
    private readonly IGeekCrawlerScheduleStore _store;
    private readonly IGeekCrawlerScheduleStarter _starter;
    private readonly TimeProvider _clock;
    private readonly ILogger<GeekCrawlerScheduleTimers> _logger;

    public GeekCrawlerScheduleTimers(
        IGeekCrawlerScheduleStore store,
        IGeekCrawlerScheduleStarter starter,
        TimeProvider clock,
        ILogger<GeekCrawlerScheduleTimers> logger)
    {
        _store = store;
        _starter = starter;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>How many schedules have a timer armed.</summary>
    public int ArmedCount => _timers.Count;

    public void Watch(Guid scheduleId, DateTimeOffset dueUtc)
    {
        var timer = new CancellationTokenSource();
        _timers.AddOrUpdate(
            scheduleId,
            timer,
            (_, previous) =>
            {
                previous.Cancel();
                return timer;
            });
        _ = RunAsync(scheduleId, dueUtc, timer);
    }

    public void Forget(Guid scheduleId)
    {
        if (_timers.TryRemove(scheduleId, out var timer))
            timer.Cancel();
    }

    /// <summary>Arms every enabled schedule, reading them a page at a time. Throws when the store cannot be read.</summary>
    public async Task RebuildAsync(CancellationToken ct)
    {
        Guid? after = null;
        while (true)
        {
            var page = await _store.ListEnabledSchedulesAsync(after, PageSize, ct).ConfigureAwait(false);
            foreach (var schedule in page)
                Watch(schedule.Id, schedule.NextRunUtc);

            if (page.Count < PageSize)
                return;
            after = page[^1].Id;
        }
    }

    private async Task RunAsync(Guid scheduleId, DateTimeOffset dueUtc, CancellationTokenSource timer)
    {
        try
        {
            await WaitUntilAsync(dueUtc, timer.Token).ConfigureAwait(false);
            await FireAsync(scheduleId, timer.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timer.IsCancellationRequested)
        {
            // Forgotten, or replaced by a newer time for the same schedule.
        }
        catch (Exception ex) when (HostedServiceScan.ShouldLogAndContinue(ex, timer.Token))
        {
            _logger.LogError(
                ex,
                "Scheduled Geek-Crawler run for schedule {ScheduleId} failed; trying again in {Minutes} minute(s).",
                scheduleId,
                RetryDelay.TotalMinutes);
            Watch(scheduleId, _clock.GetUtcNow() + RetryDelay);
        }
        finally
        {
            // Removes this timer only while it is still the armed one, so a newer timer for the schedule is never removed.
            _timers.TryRemove(new KeyValuePair<Guid, CancellationTokenSource>(scheduleId, timer));
        }
    }

    private async Task WaitUntilAsync(DateTimeOffset dueUtc, CancellationToken ct)
    {
        for (var remaining = dueUtc - _clock.GetUtcNow(); remaining > TimeSpan.Zero; remaining = dueUtc - _clock.GetUtcNow())
        {
            await Task.Delay(remaining > MaxChunk ? MaxChunk : remaining, _clock, ct).ConfigureAwait(false);
        }
    }

    private async Task FireAsync(Guid scheduleId, CancellationToken ct)
    {
        var schedule = await _store.GetScheduleAsync(scheduleId, ct).ConfigureAwait(false);
        if (schedule is null || !schedule.Enabled)
            return; // This timer ends and is removed; nothing is armed for it.

        var now = _clock.GetUtcNow();
        if (schedule.NextRunUtc > now)
        {
            // Moved later since it was armed: wait for the new time.
            Watch(scheduleId, schedule.NextRunUtc);
            return;
        }

        var claimed = await _store.ClaimScheduleAsync(
            scheduleId,
            new ClaimGeekCrawlerScheduleCommand(schedule.NextRunUtc, now.AddHours(schedule.IntervalHours), now),
            ct).ConfigureAwait(false);
        if (claimed is null)
            return; // Another container claimed this run, or the schedule changed. The claim's winner arms the next one.

        ScheduleStart outcome;
        await _starts.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            outcome = await _starter.StartAsync(claimed, ct).ConfigureAwait(false);
        }
        finally
        {
            _starts.Release();
        }

        if (outcome == ScheduleStart.Disabled)
            return; // The starter disabled the schedule. Nothing is armed for it.

        Watch(scheduleId, claimed.NextRunUtc);
    }
}
