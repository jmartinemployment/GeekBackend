using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.Publishing.Strategy;

/// <summary>
/// Pure deterministic statistics calculator for Performance Attribution &amp; Content Strategist (zero LLM arithmetic).
/// Computes cohort stats by <c>(platform, postType)</c>, <c>(platform, dayOfWeek, localHour)</c>, and source lineage
/// (<c>runId</c>/<c>ragPageId</c>), enforcing the hard <c>N &gt;= 5</c> sample-size gate on every cohort.
/// </summary>
public static class PerformanceStatsCalculator
{
    public const string DefaultTimeZoneId = "America/New_York";

    public static TimeZoneInfo ResolveTimeZone(string? timeZoneId)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId.Trim()); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        try { return TimeZoneInfo.FindSystemTimeZoneById(DefaultTimeZoneId); }
        catch (TimeZoneNotFoundException) { return TimeZoneInfo.Utc; }
    }

    public static PrecomputedPerformanceStats Compute(
        IReadOnlyList<PublishedPostPerformanceRow> rows,
        int windowDays,
        string? timeZoneId = null)
    {
        var tz = ResolveTimeZone(timeZoneId);
        var resolvedTzId = tz.Id;

        var allRates = rows
            .Select(EffectiveRateBps)
            .Where(r => r.HasValue)
            .Select(r => r!.Value)
            .ToList();

        var workspaceMedian = AnalyticsMath.MedianBps(allRates);

        // 1. Format cohorts: (platform, postType)
        var formatCohorts = rows
            .GroupBy(r => (Platform: NormalizePlatform(r.Platform), PostType: NormalizePostType(r.PostType)))
            .Select(g => BuildCohort(
                cohortKey: $"format:{g.Key.Platform}:{g.Key.PostType}",
                dimension: "format",
                label: $"{DisplayPlatform(g.Key.Platform)} {DisplayPostType(g.Key.PostType)}",
                platform: g.Key.Platform,
                postType: g.Key.PostType,
                dayOfWeek: null,
                localHour: null,
                runId: null,
                ragPageId: null,
                items: g.ToList(),
                workspaceMedian: workspaceMedian))
            .OrderBy(c => c.InsufficientSample)
            .ThenByDescending(c => c.MedianEngagementRateBps ?? -1)
            .ThenByDescending(c => c.SampleSize)
            .ThenBy(c => c.CohortKey, StringComparer.Ordinal)
            .ToList();

        // 2. Best-time cohorts: (platform, dayOfWeek, localHour) in workspace local time
        var bestTimeCohorts = rows
            .GroupBy(r =>
            {
                var local = TimeZoneInfo.ConvertTime(r.PublishedAt, tz);
                return (Platform: NormalizePlatform(r.Platform), DayOfWeek: (int)local.DayOfWeek, LocalHour: local.Hour);
            })
            .Select(g => BuildCohort(
                cohortKey: $"slot:{g.Key.Platform}:{g.Key.DayOfWeek}:{g.Key.LocalHour:D2}",
                dimension: "best_time",
                label: $"{DisplayPlatform(g.Key.Platform)} {DayName(g.Key.DayOfWeek)} {FormatHour(g.Key.LocalHour)}",
                platform: g.Key.Platform,
                postType: null,
                dayOfWeek: g.Key.DayOfWeek,
                localHour: g.Key.LocalHour,
                runId: null,
                ragPageId: null,
                items: g.ToList(),
                workspaceMedian: workspaceMedian))
            .OrderBy(c => c.InsufficientSample)
            .ThenByDescending(c => c.MedianEngagementRateBps ?? -1)
            .ThenByDescending(c => c.SampleSize)
            .ThenBy(c => c.CohortKey, StringComparer.Ordinal)
            .ToList();

        // 3. Source lineage cohorts: grouped by runId (or ragPageId)
        var lineageCohorts = rows
            .Where(r => r.RunId.HasValue || r.RagPageId.HasValue)
            .GroupBy(r => r.RagPageId.HasValue
                ? $"page:{r.RagPageId.Value:D}"
                : $"run:{r.RunId!.Value:D}")
            .Select(g =>
            {
                var first = g.First();
                var title = string.IsNullOrWhiteSpace(first.SourceTitle) ? "Untitled source asset" : first.SourceTitle.Trim();
                return BuildCohort(
                    cohortKey: $"lineage:{g.Key}",
                    dimension: "lineage",
                    label: title,
                    platform: null,
                    postType: null,
                    dayOfWeek: null,
                    localHour: null,
                    runId: first.RunId,
                    ragPageId: first.RagPageId,
                    items: g.ToList(),
                    workspaceMedian: workspaceMedian);
            })
            .OrderBy(c => c.InsufficientSample)
            .ThenByDescending(c => c.TotalReach)
            .ThenByDescending(c => c.TotalEngagements)
            .ThenBy(c => c.CohortKey, StringComparer.Ordinal)
            .ToList();

        var allCohorts = formatCohorts.Concat(bestTimeCohorts).Concat(lineageCohorts).ToList();
        var qualifyingCount = allCohorts.Count(c => !c.InsufficientSample);
        var suppressedCount = allCohorts.Count(c => c.InsufficientSample);

        return new PrecomputedPerformanceStats(
            WindowDays: windowDays,
            TimeZone: resolvedTzId,
            PublishedPostsCount: rows.Count,
            PostsWithMetricsCount: allRates.Count,
            WorkspaceMedianEngagementRateBps: workspaceMedian,
            QualifyingCohortCount: qualifyingCount,
            SuppressedCohortCount: suppressedCount,
            FormatCohorts: formatCohorts,
            BestTimeCohorts: bestTimeCohorts,
            LineageCohorts: lineageCohorts);
    }

    public static IReadOnlyDictionary<string, PerformanceCohortStat> QualifyingIndex(PrecomputedPerformanceStats stats)
    {
        var map = new Dictionary<string, PerformanceCohortStat>(StringComparer.Ordinal);
        foreach (var cohort in stats.FormatCohorts.Concat(stats.BestTimeCohorts).Concat(stats.LineageCohorts))
        {
            if (!cohort.InsufficientSample)
                map[cohort.CohortKey] = cohort;
        }
        return map;
    }

    private static PerformanceCohortStat BuildCohort(
        string cohortKey,
        string dimension,
        string label,
        string? platform,
        string? postType,
        int? dayOfWeek,
        int? localHour,
        Guid? runId,
        Guid? ragPageId,
        List<PublishedPostPerformanceRow> items,
        int? workspaceMedian)
    {
        var sampleSize = items.Count;
        var insufficient = AnalyticsMath.IsInsufficientSample(sampleSize);

        var rates = items
            .Select(EffectiveRateBps)
            .Where(r => r.HasValue)
            .Select(r => r!.Value)
            .ToList();

        var mean = AnalyticsMath.MeanBps(rates);
        var median = AnalyticsMath.MedianBps(rates);
        long totalReach = items.Sum(i => Math.Max(0L, i.Reach ?? i.Impressions ?? i.VideoViews ?? 0));
        long totalEngagements = items.Sum(i => AnalyticsMath.TotalEngagements(i.Likes, i.Comments, i.Shares, i.Saves));
        long totalClicks = items.Sum(i => Math.Max(0L, i.Clicks ?? 0) + Math.Max(0L, i.AttributionClicks));

        int? delta = !insufficient && median.HasValue && workspaceMedian.HasValue
            ? median.Value - workspaceMedian.Value
            : null;

        return new PerformanceCohortStat(
            CohortKey: cohortKey,
            Dimension: dimension,
            Label: label,
            Platform: platform,
            PostType: postType,
            DayOfWeek: dayOfWeek,
            LocalHour: localHour,
            RunId: runId,
            RagPageId: ragPageId,
            SampleSize: sampleSize,
            InsufficientSample: insufficient,
            MeanEngagementRateBps: mean,
            MedianEngagementRateBps: median,
            TotalReach: totalReach,
            TotalEngagements: totalEngagements,
            TotalClicks: totalClicks,
            DeltaVsWorkspaceMedianBps: delta);
    }

    internal static int? EffectiveRateBps(PublishedPostPerformanceRow row) =>
        row.EngagementRateBps
        ?? AnalyticsMath.ComputeEngagementRateBps(
            row.Impressions, row.Reach, row.Likes, row.Comments, row.Shares, row.Saves, row.VideoViews);

    internal static string NormalizePlatform(string? platform)
    {
        if (string.IsNullOrWhiteSpace(platform)) return "unknown";
        var normalized = SmartQueuePlatforms.NormalizeAccountPlatform(platform);
        return normalized ?? platform.Trim().ToLowerInvariant();
    }

    private static string NormalizePostType(string? postType) =>
        string.IsNullOrWhiteSpace(postType) ? "unknown" : postType.Trim().ToLowerInvariant();

    private static string DisplayPlatform(string platform) => platform switch
    {
        "linkedin" => "LinkedIn",
        "facebook" => "Facebook",
        "instagram" => "Instagram",
        "youtube" => "YouTube",
        _ => platform,
    };

    private static string DisplayPostType(string postType) => postType switch
    {
        "authority_post" => "Authority Post",
        "carousel_pdf" => "Carousel PDF",
        "carousel_images" => "Image Carousel",
        "short_video" => "Short Video",
        "graphic" => "Graphic",
        _ => postType,
    };

    internal static string DayName(int dayOfWeek) => dayOfWeek switch
    {
        0 => "Sunday",
        1 => "Monday",
        2 => "Tuesday",
        3 => "Wednesday",
        4 => "Thursday",
        5 => "Friday",
        6 => "Saturday",
        _ => $"Day {dayOfWeek}",
    };

    internal static string FormatHour(int hour)
    {
        var normalized = ((hour % 24) + 24) % 24;
        var suffix = normalized >= 12 ? "PM" : "AM";
        var h12 = normalized % 12;
        if (h12 == 0) h12 = 12;
        return $"{h12}:00 {suffix}";
    }
}

/// <summary>
/// Pure deterministic Best-Time-to-Post scorer built on <see cref="PerformanceStatsCalculator"/>.
/// Ranks qualifying (<c>N &gt;= 5</c>) local time slots ahead of insufficient-sample slots and never fabricates winners.
/// </summary>
public static class BestTimeScorer
{
    public static BestTimesReport Score(
        IReadOnlyList<PublishedPostPerformanceRow> rows,
        string? platformFilter,
        int? windowDays,
        string? timeZoneId = null)
    {
        var normalizedPlatform = string.IsNullOrWhiteSpace(platformFilter)
            ? null
            : PerformanceStatsCalculator.NormalizePlatform(platformFilter);

        var filtered = normalizedPlatform is null
            ? rows
            : rows.Where(r => string.Equals(
                PerformanceStatsCalculator.NormalizePlatform(r.Platform),
                normalizedPlatform,
                StringComparison.Ordinal)).ToList();

        var stats = PerformanceStatsCalculator.Compute(filtered, windowDays ?? 0, timeZoneId);
        var slots = stats.BestTimeCohorts
            .Select(c => new BestTimeSlotScore(
                CohortKey: c.CohortKey,
                Platform: c.Platform ?? normalizedPlatform ?? "unknown",
                DayOfWeek: c.DayOfWeek ?? 0,
                LocalHour: c.LocalHour ?? 0,
                SampleSize: c.SampleSize,
                InsufficientSample: c.InsufficientSample,
                MeanEngagementRateBps: c.MeanEngagementRateBps,
                MedianEngagementRateBps: c.MedianEngagementRateBps,
                TotalReach: c.TotalReach,
                TotalClicks: c.TotalClicks,
                DeltaVsWorkspaceMedianBps: c.DeltaVsWorkspaceMedianBps))
            .OrderBy(s => s.InsufficientSample)
            .ThenByDescending(s => s.DeltaVsWorkspaceMedianBps ?? int.MinValue)
            .ThenByDescending(s => s.MedianEngagementRateBps ?? -1)
            .ThenByDescending(s => s.SampleSize)
            .ThenBy(s => s.DayOfWeek)
            .ThenBy(s => s.LocalHour)
            .ToList();

        return new BestTimesReport(
            Platform: normalizedPlatform,
            WindowDays: windowDays,
            TimeZone: stats.TimeZone,
            WorkspaceMedianEngagementRateBps: stats.WorkspaceMedianEngagementRateBps,
            QualifyingSlotCount: slots.Count(s => !s.InsufficientSample),
            SuppressedSlotCount: slots.Count(s => s.InsufficientSample),
            Slots: slots);
    }
}
