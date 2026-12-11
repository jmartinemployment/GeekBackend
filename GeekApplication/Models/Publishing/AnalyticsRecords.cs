namespace GeekApplication.Models.Publishing;

/// <summary>Normalized checkpoint vocabulary for <c>geek_publishing.post_metric_snapshots</c> and <c>metric_sync_schedules</c>.</summary>
public static class MetricCheckpoints
{
    public const string T1h = "t_1h";
    public const string T6h = "t_6h";
    public const string T24h = "t_24h";
    public const string T7d = "t_7d";
    public const string T30d = "t_30d";
    public const string Manual = "manual";

    /// <summary>The five single-shot scheduled checkpoints enqueued when a post publishes.</summary>
    public static readonly IReadOnlyList<string> Scheduled = [T1h, T6h, T24h, T7d, T30d];

    /// <summary>Every valid checkpoint value for snapshots.</summary>
    public static readonly IReadOnlyList<string> All = [T1h, T6h, T24h, T7d, T30d, Manual];

    public static TimeSpan OffsetFor(string checkpoint) => checkpoint switch
    {
        T1h => TimeSpan.FromHours(1),
        T6h => TimeSpan.FromHours(6),
        T24h => TimeSpan.FromHours(24),
        T7d => TimeSpan.FromDays(7),
        T30d => TimeSpan.FromDays(30),
        _ => throw new ArgumentOutOfRangeException(nameof(checkpoint), checkpoint, "Unsupported scheduled checkpoint."),
    };
}

/// <summary>State machine for <c>geek_publishing.metric_sync_schedules</c>.</summary>
public static class MetricSyncStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Skipped = "skipped";

    public static readonly IReadOnlyList<string> All = [Queued, Running, Completed, Failed, Skipped];
}

/// <summary>
/// Pure deterministic analytics arithmetic (zero LLM math). Engagement rates are stored and compared
/// in basis points (100 bps = 1.00%) so integer math stays exact across SQL, C#, and JSON.
/// </summary>
public static class AnalyticsMath
{
    /// <summary>Minimum number of published posts in a cohort before a format winner is treated as statistically meaningful.</summary>
    public const int MinSampleSize = 5;

    /// <summary>Supported overview/format/lineage lookback windows in days (null means all time).</summary>
    public static readonly IReadOnlyList<int> AllowedDayWindows = [7, 30, 90];

    public static long TotalEngagements(int? likes, int? comments, int? shares, int? saves) =>
        Math.Max(0L, likes ?? 0)
        + Math.Max(0L, comments ?? 0)
        + Math.Max(0L, shares ?? 0)
        + Math.Max(0L, saves ?? 0);

    public static long EffectiveDenominator(int? impressions, int? reach, int? videoViews)
    {
        if (reach is > 0) return reach.Value;
        if (impressions is > 0) return impressions.Value;
        if (videoViews is > 0) return videoViews.Value;
        return 0;
    }

    /// <summary>
    /// Engagement rate in basis points (<c>round(engagements * 10000 / denominator)</c>).
    /// Returns null when no positive reach, impressions, or video views denominator is present (never fabricates 0).
    /// </summary>
    public static int? ComputeEngagementRateBps(
        int? impressions,
        int? reach,
        int? likes,
        int? comments,
        int? shares,
        int? saves,
        int? videoViews = null)
    {
        var denominator = EffectiveDenominator(impressions, reach, videoViews);
        if (denominator <= 0) return null;
        var engagements = TotalEngagements(likes, comments, shares, saves);
        return ComputeWeightedEngagementRateBps(engagements, denominator);
    }

    public static int? ComputeWeightedEngagementRateBps(long totalEngagements, long totalDenominator)
    {
        if (totalDenominator <= 0) return null;
        var safeEngagements = Math.Max(0L, totalEngagements);
        var bps = (long)Math.Round(safeEngagements * 10_000m / totalDenominator, MidpointRounding.AwayFromZero);
        return (int)Math.Clamp(bps, 0L, 100_000L);
    }

    public static int? MeanBps(IReadOnlyList<int> rates)
    {
        if (rates.Count == 0) return null;
        long sum = 0;
        for (var i = 0; i < rates.Count; i++) sum += rates[i];
        return (int)Math.Round(sum / (decimal)rates.Count, MidpointRounding.AwayFromZero);
    }

    public static int? MedianBps(IReadOnlyList<int> rates)
    {
        if (rates.Count == 0) return null;
        var sorted = rates.OrderBy(v => v).ToArray();
        var mid = sorted.Length / 2;
        if (sorted.Length % 2 == 1) return sorted[mid];
        return (int)Math.Round((sorted[mid - 1] + sorted[mid]) / 2m, MidpointRounding.AwayFromZero);
    }

    public static bool IsInsufficientSample(int sampleSize) => sampleSize < MinSampleSize;

    public static IReadOnlyList<(string Checkpoint, DateTimeOffset DueAt)> ComputeCheckpoints(DateTimeOffset publishedAt)
    {
        var utc = publishedAt.ToUniversalTime();
        return MetricCheckpoints.Scheduled
            .Select(cp => (cp, utc + MetricCheckpoints.OffsetFor(cp)))
            .ToList();
    }

    /// <summary>Parses <c>?days=7|30|90|all</c> (default 30). Fails closed on any other value.</summary>
    public static bool TryParseDaysWindow(string? raw, out int? days, out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            days = 30;
            error = null;
            return true;
        }

        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
        {
            days = null;
            error = null;
            return true;
        }

        if (int.TryParse(trimmed, out var parsed) && AllowedDayWindows.Contains(parsed))
        {
            days = parsed;
            error = null;
            return true;
        }

        days = null;
        error = "days must be one of 7, 30, 90, or all.";
        return false;
    }

    /// <summary>Deterministic canonical public URL for a published post id where the platform has a stable address format.</summary>
    public static string? PlatformPostUrl(string? platform, string? platformPostId)
    {
        if (string.IsNullOrWhiteSpace(platform) || string.IsNullOrWhiteSpace(platformPostId)) return null;
        var id = platformPostId.Trim();
        return platform.Trim().ToLowerInvariant() switch
        {
            PostPlatforms.LinkedIn or SocialAccountPlatforms.LinkedInOrganization or SocialAccountPlatforms.LinkedInMember =>
                $"https://www.linkedin.com/feed/update/{Uri.EscapeDataString(id)}/",
            PostPlatforms.YouTube =>
                $"https://www.youtube.com/watch?v={Uri.EscapeDataString(id)}",
            PostPlatforms.Facebook =>
                $"https://www.facebook.com/{Uri.EscapeDataString(id)}",
            _ => null,
        };
    }
}

/// <summary>One normalized post metric snapshot (<c>geek_publishing.post_metric_snapshots</c>).</summary>
public sealed record PostMetricSnapshot(
    Guid Id,
    Guid WorkspaceId,
    Guid PostId,
    string Checkpoint,
    string Platform,
    string PlatformPostId,
    int? Impressions,
    int? Reach,
    int? Likes,
    int? Comments,
    int? Shares,
    int? Saves,
    int? Clicks,
    int? VideoViews,
    decimal? AvgWatchSeconds,
    int? EngagementRateBps,
    string? Note,
    DateTimeOffset FetchedAt);

/// <summary>One scheduled single-shot metric sync checkpoint (<c>geek_publishing.metric_sync_schedules</c>).</summary>
public sealed record MetricSyncSchedule(
    Guid Id,
    Guid WorkspaceId,
    Guid PostId,
    string Checkpoint,
    DateTimeOffset DueAt,
    string Status,
    string? ClaimId,
    DateTimeOffset? ClaimedUntil,
    string? ErrorMessage,
    DateTimeOffset? CompletedAt,
    DateTimeOffset CreatedAt);

/// <summary>A claimed metric sync schedule bundled with its post and account platform for execution.</summary>
public sealed record MetricSyncTarget(
    MetricSyncSchedule Schedule,
    Post Post,
    string? AccountPlatform);

/// <summary>One daily account-level metric snapshot (<c>geek_publishing.account_metric_snapshots</c>).</summary>
public sealed record AccountMetricSnapshot(
    Guid Id,
    Guid WorkspaceId,
    Guid AccountId,
    DateOnly SnapshotDay,
    string Platform,
    int? FollowersCount,
    int? FollowerDelta,
    int? ProfileViews,
    DateTimeOffset FetchedAt);

/// <summary>Deterministic UTM attribution rollup for a post (<c>geek_publishing.post_attribution</c>).</summary>
public sealed record PostAttribution(
    Guid PostId,
    Guid WorkspaceId,
    string? UtmCampaign,
    string? UtmContent,
    long Clicks,
    long Conversions,
    long RevenueCents,
    string? Source,
    DateTimeOffset UpdatedAt);

public sealed record EnqueueMetricCheckpointsCommand(Guid PostId, DateTimeOffset PublishedAt);

public sealed record ClaimMetricSyncCommand(string ClaimId, int HoldSeconds);

public sealed record CompleteMetricSyncCommand(string ClaimId, string Status, string? ErrorMessage = null);

public sealed record FailStaleMetricSyncsCommand(string ErrorMessage);

public sealed record RecordPostMetricSnapshotCommand(
    Guid PostId,
    string Checkpoint,
    string Platform,
    string PlatformPostId,
    int? Impressions,
    int? Reach,
    int? Likes,
    int? Comments,
    int? Shares,
    int? Saves,
    int? Clicks,
    int? VideoViews,
    decimal? AvgWatchSeconds,
    int? EngagementRateBps,
    string? Note = null);

public sealed record PlatformAnalyticsSummary(
    string Platform,
    int PublishedPosts,
    int PostsWithMetrics,
    long Impressions,
    long Reach,
    long Engagements,
    int? WeightedEngagementRateBps,
    long Clicks,
    long Conversions);

public sealed record AnalyticsOverview(
    int? WindowDays,
    int PublishedPosts,
    int PostsWithMetrics,
    long Impressions,
    long Reach,
    long Engagements,
    int? WeightedEngagementRateBps,
    long Clicks,
    long Conversions,
    long RevenueCents,
    IReadOnlyList<PlatformAnalyticsSummary> ByPlatform);

public sealed record FormatAnalyticsRow(
    string Platform,
    string PostType,
    int SampleSize,
    bool InsufficientSample,
    int? MeanEngagementRateBps,
    int? MedianEngagementRateBps,
    long TotalImpressions,
    long TotalReach,
    long TotalEngagements,
    long TotalClicks,
    long TotalConversions);

public sealed record FormatAnalyticsReport(
    int? WindowDays,
    int MinSampleSize,
    IReadOnlyList<FormatAnalyticsRow> Formats);

public sealed record LineageDerivedPostRow(
    Guid PostId,
    Guid? DraftId,
    string Platform,
    string PostType,
    string? Title,
    string? PlatformPostId,
    string? PlatformUrl,
    DateTimeOffset? PublishedAt,
    int? Impressions,
    int? Reach,
    int? Likes,
    int? Comments,
    int? Shares,
    int? Saves,
    long Clicks,
    long Conversions,
    int? VideoViews,
    int? EngagementRateBps,
    string? MetricNote,
    DateTimeOffset? LastSyncedAt);

public sealed record LineageAssetRow(
    Guid? RunId,
    string SourceType,
    string SourceTitle,
    Guid? RagProjectId,
    Guid? RagPageId,
    int DerivedPostCount,
    long CombinedImpressions,
    long CombinedReach,
    long CombinedEngagements,
    long CombinedClicks,
    long CombinedConversions,
    string? BestFormat,
    DateTimeOffset? LatestPublishedAt,
    IReadOnlyList<LineageDerivedPostRow> DerivedPosts);

public sealed record LineageAnalyticsReport(
    int? WindowDays,
    IReadOnlyList<LineageAssetRow> Assets);

public sealed record RefreshPostMetricsAnswer(
    Guid PostId,
    string Status,
    string? Note,
    PostMetricSnapshot? Snapshot);
