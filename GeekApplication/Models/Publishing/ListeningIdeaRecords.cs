namespace GeekApplication.Models.Publishing;

public static class ListeningTriggerKinds
{
    public const string CrawlDiff = "crawl_diff";
    public const string Scheduled = "scheduled";
    public const string Manual = "manual";

    public static IReadOnlyList<string> All { get; } = [CrawlDiff, Scheduled, Manual];
}

public static class ListeningDigestStatuses
{
    public const string Completed = "completed";
    public const string BlockedPolicy = "blocked_policy";
    public const string NoSignals = "no_signals";
    public const string Failed = "failed";

    public static IReadOnlyList<string> All { get; } = [Completed, BlockedPolicy, NoSignals, Failed];
}

public static class ContentIdeaUrgencies
{
    public const string Breaking = "breaking";
    public const string Weekly = "weekly";
    public const string Evergreen = "evergreen";

    public static IReadOnlyList<string> All { get; } = [Breaking, Weekly, Evergreen];
}

public static class ContentIdeaStatuses
{
    public const string New = "new";
    public const string QueuedForRun = "queued_for_run";
    public const string Dismissed = "dismissed";
    public const string Archived = "archived";

    public static IReadOnlyList<string> All { get; } = [New, QueuedForRun, Dismissed, Archived];

    public static IReadOnlyList<string> OperatorEditable { get; } = [New, Dismissed, Archived];
}

public sealed record ListeningDigest(
    Guid Id,
    Guid WorkspaceId,
    string TriggerKind,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    int InputSignalCount,
    int RawClusterCount,
    int DeduplicatedCount,
    int RejectedCount,
    string? ModelUsed,
    string Status,
    string? StatusReason,
    DateTimeOffset CreatedAt);

public sealed record ContentIdea(
    Guid Id,
    Guid WorkspaceId,
    Guid? DigestId,
    string Topic,
    string RecommendedAngle,
    int SignalCount,
    decimal RelevanceScore,
    string Urgency,
    IReadOnlyList<string> EvidenceUrls,
    IReadOnlyList<string> SuggestedFormats,
    string TopicFingerprint,
    string Status,
    Guid? PromotedRunId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record SaveContentIdeaItem(
    string Topic,
    string RecommendedAngle,
    int SignalCount,
    decimal RelevanceScore,
    string Urgency,
    IReadOnlyList<string> EvidenceUrls,
    IReadOnlyList<string> SuggestedFormats,
    string TopicFingerprint);

public sealed record SaveListeningDigestCommand(
    string TriggerKind,
    DateTimeOffset PeriodStart,
    DateTimeOffset PeriodEnd,
    int InputSignalCount,
    int RawClusterCount,
    int DeduplicatedCount,
    int RejectedCount,
    string? ModelUsed,
    string Status,
    string? StatusReason,
    IReadOnlyList<SaveContentIdeaItem> Ideas);

public sealed record SaveListeningDigestResult(
    ListeningDigest Digest,
    IReadOnlyList<ContentIdea> Ideas);

public sealed record UpdateContentIdeaStatusCommand(string Status);

public sealed record PromoteContentIdeaCommand(Guid PromotedRunId);

/// <summary>Anonymized 7-day aggregate counts from <c>geek_publishing.inbox_triage</c> (zero raw commenter text).</summary>
public sealed record InboxIntentAggregate(
    string Intent,
    string Sentiment,
    string RiskLevel,
    int Count);

public sealed record RecentIdeaFingerprint(
    Guid Id,
    string Topic,
    string RecommendedAngle,
    string TopicFingerprint);

/// <summary>Last 30 days of published workspace post texts and existing content ideas for deterministic deduplication.</summary>
public sealed record RecentWorkspaceCopyCorpus(
    IReadOnlyList<string> RecentPostBodies,
    IReadOnlyList<RecentIdeaFingerprint> RecentIdeas);

public sealed record ScheduledListeningWorkspace(
    Guid WorkspaceId,
    DateTimeOffset NextDueAt);
