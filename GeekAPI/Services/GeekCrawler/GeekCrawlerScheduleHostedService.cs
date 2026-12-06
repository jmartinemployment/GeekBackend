using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services;
using GeekApplication.Models.GeekCrawler;

namespace GeekAPI.Services.GeekCrawler;

/// <summary>
/// Reads every enabled crawl schedule once at startup and arms its timer (plans/remove-polling.md, step 3). The timers run on their own
/// after that; this service only waits for the host to stop. It replaces the once-a-minute scan of due schedules.
/// </summary>
public sealed class GeekCrawlerScheduleHostedService(
    GeekCrawlerScheduleTimers timers,
    TimeProvider clock,
    ILogger<GeekCrawlerScheduleHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            try
            {
                await timers.RebuildAsync(stoppingToken).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (HostedServiceScan.ShouldLogAndContinue(ex, stoppingToken))
            {
                logger.LogError(
                    ex,
                    "Geek-Crawler schedules could not be read at startup; trying again in {Minutes} minute(s).",
                    GeekCrawlerScheduleTimers.RetryDelay.TotalMinutes);
                await Task.Delay(GeekCrawlerScheduleTimers.RetryDelay, clock, stoppingToken).ConfigureAwait(false);
            }
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
    }
}

/// <summary>
/// Starts one schedule's crawl through GeekAPI's start path, the same path a person's crawl takes. Its outcome is the timer's: a schedule
/// with no seeds, or one this process can never run, is disabled and not started again.
/// </summary>
public sealed class GeekCrawlerScheduleStarter(
    IServiceScopeFactory scopes,
    ILogger<GeekCrawlerScheduleStarter> logger) : IGeekCrawlerScheduleStarter
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public async Task<ScheduleStart> StartAsync(GeekCrawlerScheduleDto schedule, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<HttpGeekCrawlerRepository>();
        var crawler = scope.ServiceProvider.GetRequiredService<GeekCrawlerService>();

        var seeds = JsonSerializer.Deserialize<List<string>>(schedule.SeedUrlsJson, JsonOpts) ?? [];
        if (seeds.Count == 0)
        {
            logger.LogWarning("Schedule {ScheduleId} has no seeds; disabling.", schedule.Id);
            await repo.PatchScheduleAsync(
                schedule.Id,
                new PatchGeekCrawlerScheduleCommand(Enabled: false),
                ct).ConfigureAwait(false);
            return ScheduleStart.Disabled;
        }

        try
        {
            var normalized = GeekCrawlerSeedNormalizer.NormalizeSeeds(seeds);
            var run = await crawler.StartCrawlAsync(
                schedule.OwnerUserId,
                schedule.CrawlType,
                normalized,
                ct).ConfigureAwait(false);

            await repo.PatchScheduleAsync(
                schedule.Id,
                new PatchGeekCrawlerScheduleCommand(LastRunId: run.Id),
                ct).ConfigureAwait(false);

            logger.LogInformation(
                "Started scheduled Geek-Crawler run {RunId} for schedule {ScheduleId}.",
                run.Id,
                schedule.Id);
            return ScheduleStart.Started;
        }
        catch (InProcessCrawlUnavailableException ex)
        {
            // A schedule that can never run must stop asking. GeekAPI no longer crawls, so this
            // refusal is permanent and identical for every schedule -- leaving it enabled means
            // one Error per interval forever with nothing anyone can do from here. Disabling it
            // matches what the no-seeds case above already does, and it is logged at Error with
            // the two working shapes named so the owner can move the schedule to the external
            // crawler.
            logger.LogError(
                "Schedule {ScheduleId} disabled: {Reason}",
                schedule.Id,
                ex.Message);
            await repo.PatchScheduleAsync(
                schedule.Id,
                new PatchGeekCrawlerScheduleCommand(Enabled: false),
                ct).ConfigureAwait(false);
            return ScheduleStart.Disabled;
        }
    }
}
