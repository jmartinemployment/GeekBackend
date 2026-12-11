using System.Text.Json;

namespace GeekApplication.Models.Publishing;

/// <summary>Status vocabulary for <c>geek_publishing.strategy_reports</c>.</summary>
public static class StrategyReportStatuses
{
    public const string Completed = "completed";
    public const string InsufficientData = "insufficient_data";
    public const string BlockedPolicy = "blocked_policy";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Completed, InsufficientData, BlockedPolicy, Failed];
}

/// <summary>Status vocabulary for <c>geek_publishing.smart_queue_items</c>.</summary>
public static class SmartQueueItemStatuses
{
    public const string Queued = "queued";
    public const string Scheduled = "scheduled";
    public const string Exhausted = "exhausted";
    public const string Removed = "removed";

    public static readonly IReadOnlyList<string> All = [Queued, Scheduled, Exhausted, Removed];
}

/// <summary>Platform vocabulary supported by <c>geek_publishing.smart_queues</c>.</summary>
public static class SmartQueuePlatforms
{
    public const string LinkedIn = "linkedin";
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    public const string YouTube = "youtube";

    public static readonly IReadOnlyList<string> All = [LinkedIn, Facebook, Instagram, YouTube];

    public static string? NormalizeAccountPlatform(string? accountPlatform)
    {
        if (string.IsNullOrWhiteSpace(accountPlatform)) return null;
        return accountPlatform.Trim().ToLowerInvariant() switch
        {
            "linkedin" or "linkedin_organization" or "linkedin_member" => LinkedIn,
            "facebook" => Facebook,
            "instagram" => Instagram,
            "youtube" => YouTube,
            _ => null,
        };
    }
}

/// <summary>Deterministic bounds for Smart Queues, time slots, and strategy reports.</summary>
public static class StrategyAndQueueLimits
{
    public const int MaxQueueNameLength = 120;
    public const int MaxQueueCategoryLength = 64;
    public const int MaxTimeZoneLength = 64;
    public const int MinRecycleDays = 7;
    public const int MaxRecycleDays = 365;
    public const int MaxSlotsPerQueue = 56;
    public const int MaxItemsPerQueue = 200;
    public const int MaxQueuesPerWorkspace = 25;
    public const int DefaultStrategyWindowDays = 90;
    public static readonly int[] AllowedSlotMinutes = [0, 15, 30, 45];
}

/// <summary>
/// One published post with its latest normalized metric snapshot and attribution figures, used as the
/// pure deterministic input to <c>PerformanceStatsCalculator</c> and <c>BestTimeScorer</c>.
/// </summary>
public sealed record PublishedPostPerformanceRow(
    Guid PostId,
    Guid WorkspaceId,
    string Platform,
    string PostType,
    DateTimeOffset PublishedAt,
    Guid? DraftId,
    Guid? RunId,
    string? SourceType,
    string? SourceTitle,
    Guid? RagPageId,
    int? Impressions,
    int? Reach,
    int? Likes,
    int? Comments,
    int? Shares,
    int? Saves,
    int? Clicks,
    int? VideoViews,
    int? EngagementRateBps,
    long AttributionClicks,
    long AttributionConversions);

/// <summary>One deterministic cohort statistic (by format, time slot, or lineage).</summary>
public sealed record PerformanceCohortStat(
    string CohortKey,
    string Dimension,
    string Label,
    string? Platform,
    string? PostType,
    int? DayOfWeek,
    int? LocalHour,
    Guid? RunId,
    Guid? RagPageId,
    int SampleSize,
    bool InsufficientSample,
    int? MeanEngagementRateBps,
    int? MedianEngagementRateBps,
    long TotalReach,
    long TotalEngagements,
    long TotalClicks,
    int? DeltaVsWorkspaceMedianBps);

/// <summary>Deterministic ranked time-slot recommendation for one platform.</summary>
public sealed record BestTimeSlotScore(
    string CohortKey,
    string Platform,
    int DayOfWeek,
    int LocalHour,
    int SampleSize,
    bool InsufficientSample,
    int? MeanEngagementRateBps,
    int? MedianEngagementRateBps,
    long TotalReach,
    long TotalClicks,
    int? DeltaVsWorkspaceMedianBps);

/// <summary>Response for <c>GET /api/publishing/analytics/best-times</c>.</summary>
public sealed record BestTimesReport(
    string? Platform,
    int? WindowDays,
    string TimeZone,
    int? WorkspaceMedianEngagementRateBps,
    int QualifyingSlotCount,
    int SuppressedSlotCount,
    IReadOnlyList<BestTimeSlotScore> Slots);

/// <summary>Complete pre-computed deterministic stats bundle stored on <c>geek_publishing.strategy_reports</c>.</summary>
public sealed record PrecomputedPerformanceStats(
    int WindowDays,
    string TimeZone,
    int PublishedPostsCount,
    int PostsWithMetricsCount,
    int? WorkspaceMedianEngagementRateBps,
    int QualifyingCohortCount,
    int SuppressedCohortCount,
    IReadOnlyList<PerformanceCohortStat> FormatCohorts,
    IReadOnlyList<PerformanceCohortStat> BestTimeCohorts,
    IReadOnlyList<PerformanceCohortStat> LineageCohorts);

/// <summary>One verified strategy recommendation whose cohort key and metric delta are pinned by C# code.</summary>
public sealed record StrategyRecommendation(
    string Title,
    string Action,
    string Rationale,
    string SupportingCohortKey,
    string SupportingCohortLabel,
    int SampleSize,
    int SupportingMetricDeltaBps,
    string Priority);

/// <summary>Persisted row in <c>geek_publishing.strategy_reports</c>.</summary>
public sealed record StrategyReport(
    Guid Id,
    Guid WorkspaceId,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    JsonElement PrecomputedStatsJson,
    JsonElement TopLineagesJson,
    IReadOnlyList<StrategyRecommendation> Recommendations,
    int SuppressedCohortCount,
    string? ModelUsed,
    string Status,
    string? StatusReason,
    DateTimeOffset CreatedAt);

public sealed record SaveStrategyReportCommand(
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    JsonElement PrecomputedStatsJson,
    JsonElement TopLineagesJson,
    IReadOnlyList<StrategyRecommendation> Recommendations,
    int SuppressedCohortCount,
    string? ModelUsed,
    string Status,
    string? StatusReason);

// ----- Smart Queues & Evergreen Recycling -----

public sealed record SmartQueue(
    Guid Id,
    Guid WorkspaceId,
    string Name,
    string Category,
    string Platform,
    Guid AccountId,
    bool IsPaused,
    bool EvergreenEnabled,
    int MinRecycleDays,
    string TimeZone,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record SmartQueueSlot(
    Guid Id,
    Guid WorkspaceId,
    Guid QueueId,
    int DayOfWeek,
    int LocalHour,
    int LocalMinute,
    bool IsActive);

public sealed record SmartQueueItem(
    Guid Id,
    Guid WorkspaceId,
    Guid QueueId,
    Guid DraftId,
    int Position,
    int RecycleCount,
    DateTimeOffset? LastScheduledAt,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? DraftTitle = null,
    string? DraftPostType = null,
    string? DraftReviewState = null);

public sealed record SmartQueueDetail(
    SmartQueue Queue,
    IReadOnlyList<SmartQueueSlot> Slots,
    IReadOnlyList<SmartQueueItem> Items);

public sealed record CreateSmartQueueCommand(
    string Name,
    string Category,
    string Platform,
    Guid AccountId,
    bool EvergreenEnabled,
    int MinRecycleDays,
    string TimeZone);

public sealed record UpdateSmartQueueCommand(
    string Name,
    string Category,
    bool EvergreenEnabled,
    int MinRecycleDays,
    string TimeZone);

public sealed record SetSmartQueuePausedCommand(bool IsPaused);

public sealed record SmartQueueSlotSpec(int DayOfWeek, int LocalHour, int LocalMinute, bool IsActive = true);

public sealed record ReplaceSmartQueueSlotsCommand(IReadOnlyList<SmartQueueSlotSpec> Slots);

public sealed record EnqueueSmartQueueItemCommand(Guid DraftId);

public sealed record MarkSmartQueueItemScheduledCommand(DateTimeOffset ScheduledFor);

public sealed record RecycleSmartQueueItemCommand(
    Guid QueueId,
    Guid ItemId,
    DateTimeOffset RecycledAt);

/// <summary>Result of cloning an evergreen queue item into a fresh <c>waiting</c> draft for human approval.</summary>
public sealed record RecycledDraftResult(
    Guid NewDraftId,
    Guid SourceDraftId,
    SmartQueueItem UpdatedItem);

/// <summary>Due evergreen candidate returned to the single-shot Scheduler.cs worker.</summary>
public sealed record DueEvergreenRecycle(
    Guid WorkspaceId,
    Guid QueueId,
    Guid ItemId,
    Guid DraftId,
    int MinRecycleDays,
    DateTimeOffset LastScheduledAt,
    DateTimeOffset DueAt);

/// <summary>Response for <c>POST /api/publishing/queues/{id}/advance</c>.</summary>
public sealed record AdvanceSmartQueueResult(
    string Outcome,
    Guid QueueId,
    Guid? ItemId,
    Guid? DraftId,
    Guid? PostId,
    DateTimeOffset? ScheduledFor,
    Guid? RecycledDraftId,
    string Message);
