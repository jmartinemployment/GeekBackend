using System.Text.Json;
using GeekApplication.Models.Workspaces;

namespace GeekApplication.Models.Publishing;

/// <summary>Intent vocabulary for <c>geek_publishing.inbox_triage</c> (migration 0143).</summary>
public static class InboxTriageIntents
{
    public const string LeadInquiry = "lead_inquiry";
    public const string ProductQuestion = "product_question";
    public const string Praise = "praise";
    public const string Complaint = "complaint";
    public const string Spam = "spam";

    public static readonly IReadOnlyList<string> All = [LeadInquiry, ProductQuestion, Praise, Complaint, Spam];
}

/// <summary>Sentiment vocabulary for <c>geek_publishing.inbox_triage</c>.</summary>
public static class InboxTriageSentiments
{
    public const string Positive = "positive";
    public const string Neutral = "neutral";
    public const string Negative = "negative";

    public static readonly IReadOnlyList<string> All = [Positive, Neutral, Negative];
}

/// <summary>Risk level vocabulary for <c>geek_publishing.inbox_triage</c>.</summary>
public static class InboxTriageRiskLevels
{
    public const string Low = "low";
    public const string Medium = "medium";
    public const string High = "high";

    public static readonly IReadOnlyList<string> All = [Low, Medium, High];
}

/// <summary>Recommended routing role vocabulary for <c>geek_publishing.inbox_triage</c>.</summary>
public static class InboxTriageRoutes
{
    public const string Community = "community";
    public const string Sales = "sales";
    public const string Support = "support";
    public const string Owner = "owner";
    public const string Ignore = "ignore";

    public static readonly IReadOnlyList<string> All = [Community, Sales, Support, Owner, Ignore];
}

/// <summary>Status vocabulary for <c>geek_publishing.inbox_triage</c>.</summary>
public static class InboxTriageStatuses
{
    public const string Completed = "completed";
    public const string BlockedPolicy = "blocked_policy";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Completed, BlockedPolicy, Failed];
}

/// <summary>One persisted triage verdict for an inbound inbox message (<c>geek_publishing.inbox_triage</c>).</summary>
public sealed record InboxTriageRecord(
    Guid Id,
    Guid WorkspaceId,
    Guid ThreadId,
    Guid SourceMessageId,
    string Intent,
    string Sentiment,
    string RiskLevel,
    string RouteToRole,
    bool EscalationRequired,
    IReadOnlyList<string> EscalationReasons,
    string? ModelUsed,
    string Status,
    string? StatusReason,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt);

/// <summary>One Brand Brain grounded reply option (<c>geek_publishing.inbox_reply_drafts</c>).</summary>
public sealed record InboxReplyDraft(
    Guid Id,
    Guid WorkspaceId,
    Guid ThreadId,
    Guid TriageId,
    Guid SourceMessageId,
    short OptionIndex,
    string BodyText,
    IReadOnlyList<Guid> CitedFactIds,
    bool ValidationPassed,
    JsonElement ValidationReport,
    string ValidationContentHash,
    DateTimeOffset ExpiresAt,
    DateTimeOffset CreatedAt);

/// <summary>Resolved fact preview returned alongside triage drafts so operators can audit every citation.</summary>
public sealed record InboxCitedFactView(
    Guid Id,
    string Category,
    string ClaimText,
    string? SourceUrl);

/// <summary>Complete triage payload returned by <c>GET/POST /api/publishing/inbox/threads/{threadId}/triage</c>.</summary>
public sealed record InboxTriageView(
    InboxTriageRecord? Triage,
    IReadOnlyList<InboxReplyDraft> Drafts,
    IReadOnlyList<InboxCitedFactView> CitedFacts);

public sealed record SaveInboxReplyDraftItem(
    short OptionIndex,
    string BodyText,
    IReadOnlyList<Guid> CitedFactIds,
    bool ValidationPassed,
    JsonElement ValidationReport,
    string ValidationContentHash);

/// <summary>Persists one triage verdict and its 0..2 grounded reply drafts atomically (clamped to source message expiry).</summary>
public sealed record SaveInboxTriageCommand(
    Guid ThreadId,
    Guid SourceMessageId,
    string Intent,
    string Sentiment,
    string RiskLevel,
    string RouteToRole,
    bool EscalationRequired,
    IReadOnlyList<string> EscalationReasons,
    string? ModelUsed,
    string Status,
    string? StatusReason,
    DateTimeOffset ExpiresAt,
    IReadOnlyList<SaveInboxReplyDraftItem> Drafts,
    DateTimeOffset? TightenSlaDueAt = null);
