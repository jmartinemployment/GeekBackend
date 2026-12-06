using GeekAPI.Services;

namespace GeekAPI.Services.GeekCrawler;

/// <summary>
/// The stall check is one deadline per running run (plans/remove-polling.md, step 5), not a scan every two minutes. At startup every
/// running run is armed once; after that each progress event re-arms its run. This service does the startup arming, then waits for the
/// host to stop. A run this process has never seen is armed by the first event it gets here.
/// </summary>
public sealed class GeekCrawlerStallRecoveryHostedService(
    GeekCrawlerRunDeadlines deadlines,
    GeekCrawlerOptions options,
    TimeProvider clock,
    ILogger<GeekCrawlerStallRecoveryHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (options.SeedsOnly || options.WakeZeroPagePendingOnly)
        {
            logger.LogInformation(
                "Geek-Crawler stall recovery disabled (local/seeds-only — avoid stealing peer workers' runs).");
            return;
        }

        while (true)
        {
            try
            {
                await deadlines.RebuildAsync(stoppingToken).ConfigureAwait(false);
                break;
            }
            catch (Exception ex) when (HostedServiceScan.ShouldLogAndContinue(ex, stoppingToken))
            {
                logger.LogError(
                    ex,
                    "Geek-Crawler running runs could not be read at startup; trying again in {Minutes} minute(s).",
                    GeekCrawlerRunDeadlines.RetryDelay.TotalMinutes);
                await Task.Delay(GeekCrawlerRunDeadlines.RetryDelay, clock, stoppingToken).ConfigureAwait(false);
            }
        }

        await Task.Delay(Timeout.InfiniteTimeSpan, stoppingToken).ConfigureAwait(false);
    }
}
