namespace GeekRepository.Data.Entities.Social;

// One class per table of the geek_social schema (Migrations/Sql/0043_geek_social_schema.sql).
// SocialDbContext names every column as the snake_case of its property, so a property here and a
// column there are the same word. Instants are UTC.

public sealed class SocialAccountRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string PlatformAccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;

    /// <summary>The platform's id for the person who authorized the account, or null when it was connected before the id was read.</summary>
    public string? PlatformUserId { get; set; }
    public bool SendsDisabled { get; set; }
    public byte[] TokenCipher { get; set; } = Array.Empty<byte>();
    public byte[] TokenIv { get; set; } = Array.Empty<byte>();
    public byte[] TokenTag { get; set; } = Array.Empty<byte>();
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime ConnectedAt { get; set; }
    public int Version { get; set; }
}

public sealed class BusinessConnectionRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string BusinessId { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public byte[] TokenCipher { get; set; } = Array.Empty<byte>();
    public byte[] TokenIv { get; set; } = Array.Empty<byte>();
    public byte[] TokenTag { get; set; } = Array.Empty<byte>();
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime ConnectedAt { get; set; }
    public int Version { get; set; }
}

public sealed class BusinessAssetRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BusinessConnectionId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string PlatformAssetId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Relation { get; set; } = string.Empty;
    public DateTime ListedAt { get; set; }
}

public sealed class SocialPostRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid AccountId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string PlatformPostId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }
    public string? ImageUrl { get; set; }
    public DateTime? ScheduledFor { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class HeldPostRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string ActorUserId { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public string? ImageUrl { get; set; }
    public string? VideoUrl { get; set; }
    public string? LinkUrl { get; set; }
    public string? LinkTitle { get; set; }
    public string? LinkDescription { get; set; }
    public string? ApprovedLink { get; set; }
    public DateTime PublishAt { get; set; }
    public string Status { get; set; } = string.Empty;
    public DateTime? ClaimedAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public sealed class HeldPostTargetRow
{
    public Guid Id { get; set; }
    public Guid HeldPostId { get; set; }
    public Guid AccountId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? PlatformPostId { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureText { get; set; }
    public DateTime? AttemptedAt { get; set; }
}

public sealed class EngagementEventRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid AccountId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string PlatformEventId { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string? PlatformPostId { get; set; }
    public string? PlatformCommentId { get; set; }
    public string? ParentPlatformCommentId { get; set; }
    public string? AuthorPlatformId { get; set; }
    public string? AuthorDisplayName { get; set; }
    public string? Text { get; set; }
    public string? ReactionType { get; set; }
    public DateTime OccurredAt { get; set; }
    public DateTime ReceivedAt { get; set; }
    public DateTime? TextExpiresAt { get; set; }
    public DateTime? AuthorExpiresAt { get; set; }
    public string? TriageOutcome { get; set; }
    public string? TriageFailureCode { get; set; }
    public DateTime? TriagedAt { get; set; }
}

public sealed class ReplyDraftRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid AccountId { get; set; }
    public Guid EngagementEventId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string DraftText { get; set; } = string.Empty;
    public string? NeedsHumanReason { get; set; }
    public List<string>? ReviewRefusal { get; set; }
    public string Status { get; set; } = string.Empty;
    public string? SentPlatformCommentId { get; set; }
    public string? FailureCode { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public DateTime? SendingStartedAt { get; set; }
}

public sealed class ActionAuditRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? AccountId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Outcome { get; set; } = string.Empty;
    public string? PlatformObjectId { get; set; }
    public Guid? ReplyDraftId { get; set; }
    public string? FailureCode { get; set; }
    public string? FailureDetail { get; set; }
    public string? ActorUserId { get; set; }
    public DateTime OccurredAt { get; set; }
}

public sealed class SocialStepFailureRow
{
    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }
    public string Step { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public DateTime OccurredAt { get; set; }
}

public sealed class SocialTenantRow
{
    public Guid Id { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime? AiConsentAcceptedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class MetaDeletionRequestRow
{
    public string ConfirmationCode { get; set; } = string.Empty;
    public DateTime RequestedAt { get; set; }
    public string Status { get; set; } = string.Empty;
    public int AccountsRemoved { get; set; }
}
