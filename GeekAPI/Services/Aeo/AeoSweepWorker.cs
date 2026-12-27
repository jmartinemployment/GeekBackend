using System.Collections.Concurrent;
using System.Threading.Channels;
using GeekAPI.Controllers.Aeo.Hubs;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using GeekApplication.Services.Aeo;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Services.Aeo;

/// <summary>
/// Background worker that executes AEO sweeps on demand via a <see cref="Channel{T}"/>
/// and wakes on a weekly schedule without polling <c>SELECT pending</c>.
/// On startup, fails any orphaned <c>running</c> sweeps from a prior process crash/restart.
/// </summary>
public sealed class AeoSweepWorker(
    IServiceScopeFactory scopeFactory,
    IHubContext<AeoRealtimeHub> hubContext,
    ILogger<AeoSweepWorker> logger) : BackgroundService
{
    private readonly Channel<SweepWorkItem> _channel = Channel.CreateUnbounded<SweepWorkItem>(
        new UnboundedChannelOptions { SingleReader = true, SingleWriter = false });

    private readonly ConcurrentDictionary<Guid, string> _trackedSites = new();

    public ValueTask EnqueueSweepAsync(Guid sweepRunId, string ownerUserId, CancellationToken ct = default)
    {
        return _channel.Writer.WriteAsync(new SweepWorkItem(sweepRunId, ownerUserId), ct);
    }

    public void TrackSiteForWeeklySchedule(Guid siteId, string ownerUserId)
    {
        if (siteId != Guid.Empty && !string.IsNullOrWhiteSpace(ownerUserId))
            _trackedSites[siteId] = ownerUserId;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var repo = scope.ServiceProvider.GetRequiredService<IAeoRepository>();
            var failedCount = await repo.FailStaleRunningSweepsAsync(
                "Sweep interrupted by GeekAPI service restart.",
                cancellationToken);

            if (failedCount > 0)
                logger.LogWarning("Marked {Count} stale running AEO sweep(s) as failed on startup.", failedCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to recover stale running AEO sweeps on startup.");
        }

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var nextWeeklyDelay = ComputeNextWeeklyDelay(DateTimeOffset.UtcNow);
                using var wakeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                wakeCts.CancelAfter(nextWeeklyDelay);

                bool hasItem;
                try
                {
                    hasItem = await _channel.Reader.WaitToReadAsync(wakeCts.Token);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    await EnqueueWeeklySweepsAsync(stoppingToken);
                    continue;
                }

                if (!hasItem)
                    break;

                while (_channel.Reader.TryRead(out var workItem))
                {
                    await RunSweepAsync(workItem, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled error in AeoSweepWorker loop.");
            }
        }
    }

    internal static TimeSpan ComputeNextWeeklyDelay(DateTimeOffset utcNow)
    {
        // Weekly schedule: Sunday 02:00 UTC.
        var daysUntilSunday = ((int)DayOfWeek.Sunday - (int)utcNow.DayOfWeek + 7) % 7;
        var candidate = new DateTimeOffset(
            utcNow.Year, utcNow.Month, utcNow.Day, 2, 0, 0, TimeSpan.Zero).AddDays(daysUntilSunday);

        if (candidate <= utcNow)
            candidate = candidate.AddDays(7);

        return candidate - utcNow;
    }

    private async Task EnqueueWeeklySweepsAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IAeoRepository>();
        var collectors = scope.ServiceProvider.GetServices<IAeoEngineCollector>()
            .Select(c => c.Engine)
            .ToList();

        if (collectors.Count == 0)
            return;

        var scheduledSites = await repo.ListWeeklyScheduledSitesAsync(ct);
        var sitesToRun = new Dictionary<Guid, string>();
        foreach (var s in scheduledSites)
            sitesToRun[s.Id] = s.OwnerUserId;
        foreach (var (siteId, ownerUserId) in _trackedSites)
            sitesToRun.TryAdd(siteId, ownerUserId);

        if (sitesToRun.Count == 0)
            return;

        foreach (var (siteId, ownerUserId) in sitesToRun)
        {
            if (ct.IsCancellationRequested) break;
            try
            {
                var site = await repo.GetSiteAsync(siteId, ownerUserId, ct);
                if (site is null) continue;

                var prompts = await repo.ListPromptsAsync(siteId, activeOnly: true, ct);
                if (prompts.Count == 0) continue;

                var run = await repo.CreateSweepRunAsync(
                    new AeoSweepRun
                    {
                        SiteId = siteId,
                        TriggerType = "scheduled",
                        Status = "queued",
                        Engines = collectors,
                        SampleCount = 3,
                        TotalSamples = prompts.Count * collectors.Count * 3,
                        StartedAt = DateTime.UtcNow
                    },
                    ct);

                await EnqueueSweepAsync(run.Id, ownerUserId, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to enqueue weekly scheduled sweep for site {SiteId}.", siteId);
            }
        }
    }

    private async Task RunSweepAsync(SweepWorkItem workItem, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var repo = scope.ServiceProvider.GetRequiredService<IAeoRepository>();
        var collectors = scope.ServiceProvider.GetServices<IAeoEngineCollector>()
            .ToDictionary(c => c.Engine, StringComparer.OrdinalIgnoreCase);

        var run = await repo.GetSweepRunAsync(workItem.SweepRunId, ct);
        if (run is null)
            return;

        var site = await repo.GetSiteAsync(run.SiteId, workItem.OwnerUserId, ct);
        if (site is null)
        {
            run.Status = "failed";
            run.ErrorMessage = "Site not found or owner mismatch.";
            run.CompletedAt = DateTime.UtcNow;
            await repo.UpdateSweepRunAsync(run, ct);
            await PublishProgressAsync(run, ct);
            return;
        }

        var prompts = await repo.ListPromptsAsync(site.Id, activeOnly: true, ct);
        var engines = run.Engines.Count > 0 ? run.Engines : [.. collectors.Keys];
        var sampleCount = Math.Max(1, run.SampleCount);

        run.Status = "running";
        run.TotalSamples = prompts.Count * engines.Count * sampleCount;
        run.CompletedSamples = 0;
        run.FailedSamples = 0;
        run.StartedAt = DateTime.UtcNow;
        await repo.UpdateSweepRunAsync(run, ct);
        await PublishProgressAsync(run, ct);

        var brandVariants = BuildBrandVariants(site);
        var existingGaps = await repo.ListGapActionsAsync(site.Id, status: null, ct);
        var gapsByPromptId = existingGaps
            .Where(g => g.PromptId.HasValue)
            .GroupBy(g => g.PromptId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        try
        {
            foreach (var prompt in prompts)
            {
                ct.ThrowIfCancellationRequested();
                var anyMissingMentionOrCitation = false;

                foreach (var engineName in engines)
                {
                    ct.ThrowIfCancellationRequested();
                    collectors.TryGetValue(engineName, out var collector);

                    for (var sampleIndex = 0; sampleIndex < sampleCount; sampleIndex++)
                    {
                        ct.ThrowIfCancellationRequested();

                        var result = await ExecuteSingleSampleAsync(
                            repo,
                            collector,
                            engineName,
                            site,
                            prompt,
                            run.Id,
                            sampleIndex,
                            brandVariants,
                            ct);

                        if (string.Equals(result.Status, "completed", StringComparison.Ordinal))
                        {
                            run.CompletedSamples++;
                            if (!result.Mentioned || !result.Cited)
                                anyMissingMentionOrCitation = true;
                        }
                        else
                        {
                            run.FailedSamples++;
                        }

                        await repo.UpdateSweepRunAsync(run, ct);
                        await PublishProgressAsync(run, ct);
                    }
                }

                if (anyMissingMentionOrCitation)
                {
                    var existingId = Guid.Empty;
                    var existingStatus = "open";
                    if (gapsByPromptId.TryGetValue(prompt.Id, out var existing))
                    {
                        if (string.Equals(existing.Status, "done", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(existing.Status, "dismissed", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        existingId = existing.Id;
                        existingStatus = existing.Status;
                    }

                    var upserted = await repo.UpsertGapActionAsync(
                        new AeoGapAction
                        {
                            Id = existingId,
                            SiteId = site.Id,
                            PromptId = prompt.Id,
                            Title = $"Improve AI visibility for: {Truncate(prompt.PromptText, 80)}",
                            Description = $"Brand '{site.BrandName}' was missing a mention or citation in sweep {run.Id:D}.",
                            TargetUrl = prompt.TargetUrl,
                            Priority = string.Equals(prompt.BuyingStage, "decision", StringComparison.OrdinalIgnoreCase)
                                ? "high"
                                : "medium",
                            Status = existingStatus
                        },
                        ct);

                    gapsByPromptId[prompt.Id] = upserted;
                }
            }

            run.Status = run.CompletedSamples == 0 && run.FailedSamples > 0 ? "failed" : "completed";
            run.CompletedAt = DateTime.UtcNow;
            await repo.UpdateSweepRunAsync(run, ct);
            await PublishProgressAsync(run, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "AEO sweep {RunId} failed for site {SiteId}.", run.Id, run.SiteId);
            run.Status = "failed";
            run.ErrorMessage = ex.Message;
            run.CompletedAt = DateTime.UtcNow;
            await repo.UpdateSweepRunAsync(run, ct);
            await PublishProgressAsync(run, ct);
        }
    }

    private static async Task<AeoSweepResult> ExecuteSingleSampleAsync(
        IAeoRepository repo,
        IAeoEngineCollector? collector,
        string engineName,
        AeoSite site,
        AeoPrompt prompt,
        Guid runId,
        int sampleIndex,
        IReadOnlyList<string> brandVariants,
        CancellationToken ct)
    {
        if (collector is null)
        {
            var missing = new AeoSweepResult
            {
                SweepRunId = runId,
                SiteId = site.Id,
                PromptId = prompt.Id,
                Engine = engineName,
                Model = "unknown",
                WebSearchEnabled = true,
                ConditionsHash = AeoScoringCalculator.ComputeConditionsHash(engineName, "unknown", true, prompt.PromptText),
                SampleIndex = sampleIndex,
                Status = "failed",
                ErrorMessage = $"No collector registered for engine '{engineName}'.",
                ExecutedAt = DateTime.UtcNow
            };
            return await repo.InsertSweepResultAsync(missing, ct);
        }

        var response = await collector.CollectAsync(
            new AeoCollectRequest
            {
                PromptText = prompt.PromptText,
                SiteDomain = site.Domain,
                WebSearchEnabled = true
            },
            ct);

        var model = string.IsNullOrWhiteSpace(response.Model) ? "unknown" : response.Model;
        var hash = AeoScoringCalculator.ComputeConditionsHash(
            response.Engine.Length > 0 ? response.Engine : engineName,
            model,
            response.WebSearchEnabled,
            prompt.PromptText);

        if (!response.Success)
        {
            var failed = new AeoSweepResult
            {
                SweepRunId = runId,
                SiteId = site.Id,
                PromptId = prompt.Id,
                Engine = engineName,
                Model = model,
                WebSearchEnabled = response.WebSearchEnabled,
                ConditionsHash = hash,
                SampleIndex = sampleIndex,
                Status = "failed",
                ErrorMessage = response.ErrorMessage ?? response.ErrorCode ?? "Collector failed.",
                ExecutedAt = DateTime.UtcNow
            };
            return await repo.InsertSweepResultAsync(failed, ct);
        }

        var evaluation = AeoScoringCalculator.EvaluateAnswer(
            response.RawAnswer,
            response.CitedUrls,
            site.Domain,
            brandVariants,
            site.Competitors);

        var completed = new AeoSweepResult
        {
            SweepRunId = runId,
            SiteId = site.Id,
            PromptId = prompt.Id,
            Engine = engineName,
            Model = model,
            WebSearchEnabled = response.WebSearchEnabled,
            ConditionsHash = hash,
            SampleIndex = sampleIndex,
            RawAnswer = response.RawAnswer,
            CitedUrls = response.CitedUrls,
            Mentioned = evaluation.Mentioned,
            Cited = evaluation.Cited,
            Position = evaluation.Position,
            CompetitorMentions = [.. evaluation.CompetitorMentions],
            Status = "completed",
            ExecutedAt = DateTime.UtcNow
        };

        return await repo.InsertSweepResultAsync(completed, ct);
    }

    private Task PublishProgressAsync(AeoSweepRun run, CancellationToken ct) =>
        hubContext.Clients
            .Group(AeoRealtimeHub.SiteSweepGroup(run.SiteId))
            .SendAsync(
                "SweepProgressEvent",
                new SweepProgressEvent(
                    run.Id,
                    run.SiteId,
                    run.Status,
                    run.TotalSamples,
                    run.CompletedSamples,
                    run.FailedSamples,
                    run.ErrorMessage),
                ct);

    private static List<string> BuildBrandVariants(AeoSite site)
    {
        var variants = new List<string> { site.BrandName };
        variants.AddRange(site.BrandVariants);
        return variants;
    }

    private static string Truncate(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength];

    private sealed record SweepWorkItem(Guid SweepRunId, string OwnerUserId);

    public sealed record SweepProgressEvent(
        Guid RunId,
        Guid SiteId,
        string Status,
        int TotalSamples,
        int CompletedSamples,
        int FailedSamples,
        string? ErrorMessage);
}
