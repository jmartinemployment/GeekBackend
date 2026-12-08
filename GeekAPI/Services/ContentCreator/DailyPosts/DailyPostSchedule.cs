using System.Threading.Channels;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>A day asked for by a person or an internal caller: written now, again if <see cref="Again"/> and it was written before.</summary>
public sealed record DailyPostRequest(Guid PlanId, DateOnly Day, bool Again);

/// <summary>
/// What wakes the daily writing: a day asked for, or a plan saved (null), so a new plan's next day is written at once when its hour has
/// passed. A channel, not a timer: nothing looks until it is told to or its one timer comes due.
/// </summary>
public sealed class DailyPostQueue
{
    private readonly Channel<DailyPostRequest?> _channel = Channel.CreateUnbounded<DailyPostRequest?>(new UnboundedChannelOptions { SingleReader = true });

    public ChannelReader<DailyPostRequest?> Reader => _channel.Reader;

    public void Ask(DailyPostRequest request) => _channel.Writer.TryWrite(request);

    /// <summary>A plan changed: look at the plans again.</summary>
    public void Wake() => _channel.Writer.TryWrite(null);
}

/// <summary>
/// Writes each daily plan's next day at the plan's hour in its time zone (7:00 America/New_York by default), built like
/// <see cref="Visitors.VisitorDailyReportHostedService"/>: one timer to the next hour any plan comes due, and a look at the start, so a
/// day missed while GeekAPI was down is written then. The day written at a plan's hour is the next day, so the drafts wait in the
/// Planner a day ahead for approval. A day already written (ready or failed) is not written again by the timer: a failed day is written
/// again only when it is asked for. Before its first look, the start fails every day still running, as nothing can be writing one then
/// (AGENTS.md: a job ends ready or failed, never pending for ever). No loop reads the plans on a timer of its own.
/// </summary>
public sealed partial class DailyPostSchedule(
    IServiceScopeFactory scopes,
    DailyPostQueue queue,
    TimeProvider clock,
    ILogger<DailyPostSchedule> logger) : BackgroundService
{
    public const string InterruptedReason = "GeekAPI restarted while this day was being written. Write the day again.";

    /// <summary>When the plans cannot be read, the next look is this far off (one look, not a loop of them).</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var failed = await scope.ServiceProvider.GetRequiredService<IDailyPostPlanStore>().FailInterruptedAsync(InterruptedReason, stoppingToken).ConfigureAwait(false);
            if (!failed.IsSuccess) LogRecoveryFailed(failed.Error);
        }
        catch (Exception ex) when (HostedServiceScan.ShouldLogAndContinue(ex, stoppingToken))
        {
            LogRecoveryFault(ex);
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            DateTimeOffset? next;
            try
            {
                next = await LookAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (HostedServiceScan.ShouldLogAndContinue(ex, stoppingToken))
            {
                LogLookFault(ex);
                next = clock.GetUtcNow().Add(RetryDelay);
            }

            await WaitAsync(next, stoppingToken).ConfigureAwait(false);
            while (queue.Reader.TryRead(out var request))
            {
                if (request is null) continue;
                try
                {
                    using var scope = scopes.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<DailyPostDays>().WriteAsync(request.PlanId, request.Day, request.Again, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (HostedServiceScan.ShouldLogAndContinue(ex, stoppingToken))
                {
                    LogRequestFault(ex, request.PlanId, request.Day);
                }
            }
        }
    }

    /// <summary>Writes every plan's next day that has come due; answers when the next one comes due, or null when no plan is on.</summary>
    internal async Task<DateTimeOffset?> LookAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var plans = await scope.ServiceProvider.GetRequiredService<IDailyPostPlanStore>().ListEnabledAsync(ct).ConfigureAwait(false);
        if (!plans.IsSuccess)
        {
            LogPlansUnread(plans.Error);
            return clock.GetUtcNow().Add(RetryDelay);
        }

        DateTimeOffset? next = null;
        foreach (var plan in plans.Value!)
        {
            if (ZoneOf(plan) is not { } zone)
            {
                LogBadZone(plan.Id, plan.TimeZone);
                continue;
            }

            var now = clock.GetUtcNow();
            var due = DueDay(plan, zone, now);
            if (due is { } day)
                await scope.ServiceProvider.GetRequiredService<DailyPostDays>().WriteAsync(plan.Id, day, again: false, ct).ConfigureAwait(false);

            var at = NextHour(plan.Hour, zone, clock.GetUtcNow());
            if (next is null || at < next) next = at;
        }

        return next;
    }

    /// <summary>
    /// The day a plan writes now, or null: once its hour has passed in its zone, the next day, unless that day (or a later one) was
    /// already written.
    /// </summary>
    internal static DateOnly? DueDay(DailyPostPlan plan, TimeZoneInfo zone, DateTimeOffset nowUtc)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone);
        if (local.Hour < plan.Hour) return null;
        var day = DateOnly.FromDateTime(local.DateTime).AddDays(1);
        return plan.LastDay is { } last && last >= day ? null : day;
    }

    /// <summary>The next time the clock in <paramref name="zone"/> reads <paramref name="hour"/>:00, after <paramref name="nowUtc"/>.</summary>
    internal static DateTimeOffset NextHour(short hour, TimeZoneInfo zone, DateTimeOffset nowUtc)
    {
        var local = TimeZoneInfo.ConvertTime(nowUtc, zone);
        var day = DateOnly.FromDateTime(local.DateTime);
        if (local.TimeOfDay >= TimeSpan.FromHours(hour)) day = day.AddDays(1);
        var wall = day.ToDateTime(new TimeOnly(hour, 0));
        // A wall time a clock change skips is read as the hour after it.
        while (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(wall, zone), TimeSpan.Zero);
    }

    internal static TimeZoneInfo? ZoneOf(DailyPostPlan plan)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(plan.TimeZone);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return null;
        }
    }

    /// <summary>Waits for the next due time or for the queue, whichever comes first; with no due time, for the queue alone.</summary>
    private async Task WaitAsync(DateTimeOffset? next, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var asked = queue.Reader.WaitToReadAsync(stop.Token).AsTask();
        if (next is { } at)
        {
            var wait = at - clock.GetUtcNow();
            var timer = Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero, clock, stop.Token);
            await Task.WhenAny(asked, timer).ConfigureAwait(false);
        }
        else
        {
            await Task.WhenAny(asked).ConfigureAwait(false);
        }

        await stop.CancelAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "The daily posts' start could not fail the days still running: {Error}")]
    private partial void LogRecoveryFailed(string? error);

    [LoggerMessage(Level = LogLevel.Error, Message = "The daily posts' start could not fail the days still running.")]
    private partial void LogRecoveryFault(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "The daily posts' look failed; the next look is in five minutes.")]
    private partial void LogLookFault(Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "The daily plans could not be read; the next look is in five minutes: {Error}")]
    private partial void LogPlansUnread(string? error);

    [LoggerMessage(Level = LogLevel.Error, Message = "Daily plan {PlanId}'s time zone \"{TimeZone}\" is not one this machine knows, so it is not written.")]
    private partial void LogBadZone(Guid planId, string timeZone);

    [LoggerMessage(Level = LogLevel.Error, Message = "Daily plan {PlanId}: the day {Day} asked for failed on a fault.")]
    private partial void LogRequestFault(Exception ex, Guid planId, DateOnly day);
}
