using System.Text.Json;

namespace GeekApplication.Models.Publishing;

/// <summary>Platforms supported by <c>geek_publishing.inbox_threads</c> (migration 0142).</summary>
public static class InboxPlatforms
{
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    public const string LinkedInOrganization = "linkedin_organization";
    public const string YouTube = "youtube";

    public static readonly IReadOnlyList<string> All = [Facebook, Instagram, LinkedInOrganization, YouTube];
}

/// <summary>Thread workflow states in <c>geek_publishing.inbox_threads</c>.</summary>
public static class InboxThreadStatuses
{
    public const string Open = "open";
    public const string PendingReview = "pending_review";
    public const string Resolved = "resolved";
    public const string Archived = "archived";

    public static readonly IReadOnlyList<string> All = [Open, PendingReview, Resolved, Archived];

    public static bool IsActiveForSla(string? status) =>
        status is Open or PendingReview;
}

/// <summary>Message direction vocabulary in <c>geek_publishing.inbox_messages</c>.</summary>
public static class InboxMessageDirections
{
    public const string Inbound = "inbound";
    public const string Outbound = "outbound";

    public static readonly IReadOnlyList<string> All = [Inbound, Outbound];
}

/// <summary>Immutable audit action vocabulary in <c>geek_publishing.inbox_audit_events</c>.</summary>
public static class InboxAuditActions
{
    public const string Assigned = "assigned";
    public const string Unassigned = "unassigned";
    public const string StatusChanged = "status_changed";
    public const string ReplySent = "reply_sent";
    public const string SlaBreached = "sla_breached";
    public const string RetentionPurged = "retention_purged";

    public static readonly IReadOnlyList<string> All =
        [Assigned, Unassigned, StatusChanged, ReplySent, SlaBreached, RetentionPurged];
}

/// <summary>Channel type vocabulary in <c>geek_publishing.inbox_threads</c> (migration 0144).</summary>
public static class InboxChannelTypes
{
    public const string Comment = "comment";
    public const string Dm = "dm";

    public static readonly IReadOnlyList<string> All = [Comment, Dm];
}

/// <summary>Message content kind vocabulary in <c>geek_publishing.inbox_messages</c> (migration 0144).</summary>
public static class InboxMessageKinds
{
    public const string Text = "text";
    public const string Attachment = "attachment";
    public const string Reaction = "reaction";
    public const string Unsupported = "unsupported";

    public static readonly IReadOnlyList<string> All = [Text, Attachment, Reaction, Unsupported];
}

/// <summary>Outbound delivery status vocabulary in <c>geek_publishing.inbox_messages</c> (migration 0144).</summary>
public static class InboxDeliveryStatuses
{
    public const string Sent = "sent";
    public const string Delivered = "delivered";
    public const string Read = "read";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Sent, Delivered, Read, Failed];
}

/// <summary>Platform messaging rules for Direct Messages (Meta 24-hour standard window, character caps).</summary>
public static class InboxMessagingPolicy
{
    public static readonly TimeSpan StandardWindow = TimeSpan.FromHours(24);
    public const int InstagramDmMaxChars = 1000;
    public const int DefaultMaxChars = InboxRetentionPolicy.MaxReplyChars;

    public static int MaxReplyCharsFor(string platform, string channelType) =>
        channelType == InboxChannelTypes.Dm && platform == InboxPlatforms.Instagram
            ? InstagramDmMaxChars
            : DefaultMaxChars;

    public static bool SupportsDirectMessages(string platform) =>
        platform is InboxPlatforms.Facebook or InboxPlatforms.Instagram;

    public static bool IsWindowOpen(InboxThread thread, DateTimeOffset nowUtc) =>
        thread.ChannelType != InboxChannelTypes.Dm
        || (thread.MessagingWindowExpiresAt is { } expires && expires > nowUtc);
}

/// <summary>
/// Deterministic per-platform retention bounds, collision lock lease, and default SLA window.
/// LinkedIn org messages expire text at &lt;= 48h and commenter profile fields at &lt;= 24h;
/// Meta and YouTube messages expire at &lt;= 30 days.
/// </summary>
public static class InboxRetentionPolicy
{
    public static readonly TimeSpan LinkedInTextTtl = TimeSpan.FromHours(48);
    public static readonly TimeSpan LinkedInAuthorTtl = TimeSpan.FromHours(24);
    public static readonly TimeSpan StandardTtl = TimeSpan.FromDays(30);

    public const int LockLeaseSeconds = 120;
    public static readonly TimeSpan DefaultSlaWindow = TimeSpan.FromHours(4);

    public const int MaxReplyChars = 2000;
    public const int MaxSavedReplyTitleChars = 120;
    public const int MaxSavedReplyBodyChars = 2000;

    /// <summary>Computes maximum allowed expiry timestamps for <paramref name="platform"/> relative to <paramref name="createdAt"/>.</summary>
    public static (DateTimeOffset TextExpiresAt, DateTimeOffset AuthorExpiresAt) ComputeExpiry(
        string platform,
        DateTimeOffset createdAt,
        DateTimeOffset? requestedTextExpiresAt = null,
        DateTimeOffset? requestedAuthorExpiresAt = null)
    {
        var baseUtc = createdAt.ToUniversalTime();
        var maxText = string.Equals(platform, InboxPlatforms.LinkedInOrganization, StringComparison.Ordinal)
            ? baseUtc + LinkedInTextTtl
            : baseUtc + StandardTtl;
        var maxAuthor = string.Equals(platform, InboxPlatforms.LinkedInOrganization, StringComparison.Ordinal)
            ? baseUtc + LinkedInAuthorTtl
            : baseUtc + StandardTtl;

        var text = requestedTextExpiresAt is { } rt && rt.ToUniversalTime() < maxText
            ? rt.ToUniversalTime()
            : maxText;
        var author = requestedAuthorExpiresAt is { } ra && ra.ToUniversalTime() < maxAuthor
            ? ra.ToUniversalTime()
            : maxAuthor;
        return (text, author);
    }
}

/// <summary>One social inbox conversation thread (<c>geek_publishing.inbox_threads</c>).</summary>
public sealed record InboxThread(
    Guid Id,
    Guid WorkspaceId,
    Guid AccountId,
    string Platform,
    string ExternalThreadId,
    Guid? PostId,
    string? ExternalPostId,
    string Status,
    Guid? AssignedToUserId,
    DateTimeOffset? SlaDueAt,
    DateTimeOffset? SlaBreachedAt,
    Guid? LockedByUserId,
    DateTimeOffset? LockedUntil,
    DateTimeOffset LastMessageAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? AccountDisplayName = null,
    string? LatestSnippet = null,
    string? LatestAuthorName = null,
    int MessageCount = 0,
    string ChannelType = InboxChannelTypes.Comment,
    string? ParticipantExternalId = null,
    string? ParticipantDisplayName = null,
    DateTimeOffset? MessagingWindowExpiresAt = null,
    DateTimeOffset? LastInboundAt = null,
    int UnreadCount = 0);

/// <summary>One inbound or outbound comment/message inside an inbox thread (<c>geek_publishing.inbox_messages</c>).</summary>
public sealed record InboxMessage(
    Guid Id,
    Guid WorkspaceId,
    Guid ThreadId,
    string ExternalMessageId,
    string Direction,
    string? AuthorExternalId,
    string? AuthorDisplayName,
    string? AuthorHeadline,
    string? BodyText,
    Guid? SentByUserId,
    DateTimeOffset CreatedAtPlatform,
    DateTimeOffset TextExpiresAt,
    DateTimeOffset AuthorExpiresAt,
    DateTimeOffset CreatedAt,
    string MessageKind = InboxMessageKinds.Text,
    string AttachmentsJson = "[]",
    string? DeliveryStatus = null,
    DateTimeOffset? ReadAt = null);

/// <summary>One immutable audit entry on a thread (<c>geek_publishing.inbox_audit_events</c>).</summary>
public sealed record InboxAuditEvent(
    Guid Id,
    Guid WorkspaceId,
    Guid ThreadId,
    Guid? ActorUserId,
    string Action,
    JsonElement DetailJson,
    DateTimeOffset CreatedAt);

/// <summary>Full detail for one inbox thread: thread row, chronological messages, and audit trail.</summary>
public sealed record InboxThreadDetail(
    InboxThread Thread,
    IReadOnlyList<InboxMessage> Messages,
    IReadOnlyList<InboxAuditEvent> AuditEvents);

/// <summary>One reusable workspace saved reply (<c>geek_publishing.inbox_saved_replies</c>).</summary>
public sealed record InboxSavedReply(
    Guid Id,
    Guid WorkspaceId,
    string Title,
    string BodyText,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Open thread with a pending SLA timer loaded at GeekAPI startup by <c>InboxSlaWork</c>.</summary>
public sealed record InboxSlaCandidate(Guid ThreadId, Guid WorkspaceId, DateTimeOffset SlaDueAt);

/// <summary>Connected social account resolved from a verified Meta or LinkedIn webhook delivery.</summary>
public sealed record WebhookAccountTarget(Guid WorkspaceId, Guid AccountId, string Platform, string PlatformAccountId);

/// <summary>Upserts an inbox thread + message idempotently (webhook or on-demand resync).</summary>
public sealed record UpsertInboxMessageCommand(
    Guid AccountId,
    string Platform,
    string ExternalThreadId,
    string ExternalMessageId,
    string Direction,
    string? ExternalPostId,
    string? AuthorExternalId,
    string? AuthorDisplayName,
    string? AuthorHeadline,
    string? BodyText,
    DateTimeOffset CreatedAtPlatform,
    DateTimeOffset? SlaDueAt = null,
    DateTimeOffset? TextExpiresAt = null,
    DateTimeOffset? AuthorExpiresAt = null,
    Guid? SentByUserId = null,
    string ChannelType = InboxChannelTypes.Comment,
    string? ParticipantExternalId = null,
    string? ParticipantDisplayName = null,
    string MessageKind = InboxMessageKinds.Text,
    string AttachmentsJson = "[]",
    string? DeliveryStatus = null);

public sealed record UpsertInboxMessageResult(
    InboxThread Thread,
    InboxMessage Message,
    bool MessageInserted);

public sealed record AssignInboxThreadCommand(Guid? AssignedToUserId, Guid ActorUserId);

public sealed record UpdateInboxThreadStatusCommand(string Status, Guid ActorUserId);

public sealed record AcquireInboxLockCommand(Guid UserId, int LeaseSeconds = InboxRetentionPolicy.LockLeaseSeconds);

public sealed record ReleaseInboxLockCommand(Guid UserId);

public sealed record RecordOutboundReplyCommand(
    string ExternalMessageId,
    string BodyText,
    Guid ActorUserId,
    DateTimeOffset SentAtPlatform);

public sealed record SaveInboxSavedReplyCommand(string Title, string BodyText, Guid ActorUserId);

public sealed record MarkInboxSlaBreachedCommand(DateTimeOffset AsOf);

public sealed record InboxResyncAnswer(Guid AccountId, string Platform, int MessagesScanned, int MessagesInserted, int ThreadsTouched);
