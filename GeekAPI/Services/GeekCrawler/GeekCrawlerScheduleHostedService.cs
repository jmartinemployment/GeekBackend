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
/// Event-driven schedule wake starter: pushes a <see cref="WakeCrawlScheduleEvent"/> over
/// <c>/hubs/geek-crawler-realtime</c> for each admitted seed URL so an external Geek-Crawler-v2 worker
/// starts the crawl with zero polling. A schedule with no usable seeds is disabled.
/// </summary>
public sealed class GeekCrawlerScheduleStarter(
    IServiceScopeFactory scopes,
    TimeProvider clock,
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
        var notifier = scope.ServiceProvider.GetRequiredService<GeekCrawlerProgressNotifier>();

        var seeds = JsonSerializer.Deserialize<List<string>>(schedule.SeedUrlsJson, JsonOpts) ?? [];
        var admission = GeekCrawlerSeedNormalizer.AdmitSeeds(seeds);
        if (admission.Accepted.Count == 0)
        {
            logger.LogWarning("Schedule {ScheduleId} has no admitted seeds; disabling.", schedule.Id);
            await repo.PatchScheduleAsync(
                schedule.Id,
                new PatchGeekCrawlerScheduleCommand(Enabled: false),
                ct).ConfigureAwait(false);
            return ScheduleStart.Disabled;
        }

        var now = clock.GetUtcNow();
        foreach (var seedUrl in admission.Accepted)
        {
            var wake = new WakeCrawlScheduleEvent(
                ScheduleId: schedule.Id,
                OwnerUserId: schedule.OwnerUserId,
                CrawlType: schedule.CrawlType,
                SeedUrl: seedUrl,
                MaxPages: null,
                TriggeredAtUtc: now);
            await notifier.PushScheduleWakeAsync(wake, ct).ConfigureAwait(false);
        }

        logger.LogInformation(
            "Pushed WakeCrawlSchedule over /hubs/geek-crawler-realtime for schedule {ScheduleId} ({SeedCount} seed(s)).",
            schedule.Id,
            admission.Accepted.Count);
        return ScheduleStart.Started;
    }
}
