using GeekAPI.Controllers.GeekCrawler.Hubs;
using GeekApplication.Models.GeekCrawler;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Services.GeekCrawler;

/// <summary>Pushes Geek-Crawler run status, block-hash diffs, and schedule wakes over <c>/hubs/geek-crawler-realtime</c>.</summary>
public sealed class GeekCrawlerProgressNotifier
{
    private readonly IHubContext<GeekCrawlerRealtimeHub> _hub;

    public GeekCrawlerProgressNotifier(IHubContext<GeekCrawlerRealtimeHub> hub) => _hub = hub;

    public Task PushAsync(object payload, Guid runId, string ownerUserId, CancellationToken ct = default)
    {
        var tasks = new List<Task>
        {
            _hub.Clients.Group(GeekCrawlerRealtimeHub.RunGroup(runId)).SendAsync("GeekCrawlerEvent", payload, ct),
        };

        if (!string.IsNullOrWhiteSpace(ownerUserId))
            tasks.Add(_hub.Clients.User(ownerUserId).SendAsync("GeekCrawlerEvent", payload, ct));

        return Task.WhenAll(tasks);
    }

    /// <summary>RAG index progress — separate hub method so crawl status is not overwritten.</summary>
    public Task PushRagIndexAsync(object payload, Guid runId, string ownerUserId, CancellationToken ct = default)
    {
        var tasks = new List<Task>
        {
            _hub.Clients.Group(GeekCrawlerRealtimeHub.RunGroup(runId))
                .SendAsync("GeekCrawlerRagIndexEvent", payload, ct),
        };

        if (!string.IsNullOrWhiteSpace(ownerUserId))
        {
            tasks.Add(
                _hub.Clients.User(ownerUserId)
                    .SendAsync("GeekCrawlerRagIndexEvent", payload, ct));
        }

        return Task.WhenAll(tasks);
    }

    /// <summary>Pushes <c>CrawlDiffComputed</c> when a completed crawl detects material block/URL changes.</summary>
    public Task PushDiffComputedAsync(CrawlRunDiff diff, CancellationToken ct = default)
    {
        var payload = new
        {
            diffId = diff.Id,
            previousRunId = diff.PreviousRunId,
            currentRunId = diff.CurrentRunId,
            crawlType = diff.CrawlType,
            seedKey = diff.SeedKey,
            seedUrl = diff.SeedUrl,
            addedCount = diff.AddedUrls.Count,
            removedCount = diff.RemovedUrls.Count,
            changedCount = diff.ChangedPages.Count,
            unchangedPageCount = diff.UnchangedPageCount,
            hasMaterialChanges = diff.HasMaterialChanges,
            computedAtUtc = diff.ComputedAtUtc,
        };

        var tasks = new List<Task>
        {
            _hub.Clients.Group(GeekCrawlerRealtimeHub.RunGroup(diff.CurrentRunId))
                .SendAsync("CrawlDiffComputed", payload, ct),
        };

        if (!string.IsNullOrWhiteSpace(diff.OwnerUserId))
            tasks.Add(_hub.Clients.User(diff.OwnerUserId).SendAsync("CrawlDiffComputed", payload, ct));

        return Task.WhenAll(tasks);
    }

    /// <summary>Pushes <c>WakeCrawlSchedule</c> to connected external Geek-Crawler-v2 workers (zero polling).</summary>
    public Task PushScheduleWakeAsync(WakeCrawlScheduleEvent wake, CancellationToken ct = default) =>
        _hub.Clients.Group(GeekCrawlerRealtimeHub.ScheduleWakeGroup)
            .SendAsync("WakeCrawlSchedule", wake, ct);
}
