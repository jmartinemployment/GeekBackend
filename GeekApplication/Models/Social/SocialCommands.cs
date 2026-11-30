using System.Text.Json.Serialization;

namespace GeekApplication.Models.Social;

// What GeekAPI sends to GeekRepository's repo/social/* routes and what comes back. The store keeps
// a token only as AES-256-GCM ciphertext that GeekAPI produced: GeekRepository never holds the key
// and never sees a token in the clear. Timestamps are UTC.

/// <summary>A token as stored: the ciphertext, its nonce and its authentication tag.</summary>
public sealed class SocialEncryptedToken
{
    public byte[] Cipher { get; set; } = Array.Empty<byte>();
    public byte[] Iv { get; set; } = Array.Empty<byte>();
    public byte[] Tag { get; set; } = Array.Empty<byte>();
    public DateTime? ExpiresAt { get; set; }
}

/// <summary>Records an account after its owner authorized it, or replaces the token of one already connected.</summary>
public sealed class ConnectSocialAccountCommand
{
    public string Platform { get; set; } = string.Empty;
    public string PlatformAccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public SocialEncryptedToken Token { get; set; } = new();
    public DateTime ConnectedAt { get; set; }

    /// <summary>The platform's id for the person who authorized the account, so a deletion request naming only that id can find it. Null when the platform did not give one.</summary>
    public string? PlatformUserId { get; set; }
}

/// <summary>Records a customer's business login after its owner authorized it, or replaces the token of one already connected.</summary>
public sealed class ConnectBusinessCommand
{
    public string Platform { get; set; } = string.Empty;
    public string BusinessId { get; set; } = string.Empty;
    public SocialEncryptedToken Token { get; set; } = new();
    public DateTime ConnectedAt { get; set; }
}

/// <summary>One ad account, pixel or catalog the platform listed under a business.</summary>
public sealed class BusinessAssetEntry
{
    public string Kind { get; set; } = string.Empty;
    public string PlatformAssetId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Relation { get; set; } = string.Empty;
}

/// <summary>
/// The whole set of assets the platform listed under a business at one connection. It replaces what was stored:
/// an asset the customer stopped sharing is gone from the set, so the store never holds one the platform no longer lists.
/// </summary>
public sealed class ReplaceBusinessAssetsCommand
{
    public List<BusinessAssetEntry> Assets { get; set; } = new();
    public DateTime ListedAt { get; set; }
}

/// <summary>A business login's stored token, for GeekAPI to decrypt and use.</summary>
public sealed class BusinessCredential
{
    public Guid BusinessConnectionId { get; set; }
    public SocialEncryptedToken Token { get; set; } = new();
}

/// <summary>An account's stored token, for GeekAPI to decrypt and use.</summary>
public sealed class SocialAccountCredential
{
    public Guid AccountId { get; set; }
    public SocialEncryptedToken Token { get; set; } = new();
}

/// <summary>A renewed token for an account that stays connected.</summary>
public sealed class StoreSocialTokenCommand
{
    public SocialEncryptedToken Token { get; set; } = new();
}

/// <summary>
/// The one setting an owner changes on an account: the kill switch. There is no setting to send without
/// approval; a person approves every reply. A body carrying any other field (an old screen still sending
/// autoSendCategories) is refused rather than half-applied, so no caller believes it set something it did not.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class UpdateSocialAccountSettingsCommand
{
    public bool SendsDisabled { get; set; }
}

public sealed class RecordSocialPostCommand
{
    public Guid AccountId { get; set; }
    public string PlatformPostId { get; set; } = string.Empty;
    public string Kind { get; set; } = SocialPostKinds.Link;
    public string Text { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }

    /// <summary>The public address the picture was published from, or null when the post carried none.</summary>
    public string? ImageUrl { get; set; }
    public DateTime? ScheduledFor { get; set; }
    public DateTime? PublishedAt { get; set; }
}

/// <summary>
/// A draft a person will read. The event it answers must already be stored. When the Reviewer refused
/// the text, <see cref="ReviewRefusal"/> names the rules it broke and the store records the draft as
/// rejected, so the operator sees what was refused and nothing can send it.
/// </summary>
public sealed class CreateReplyDraftCommand
{
    public Guid EngagementEventId { get; set; }
    public string Category { get; set; } = ReplyCategories.Question;
    public string DraftText { get; set; } = string.Empty;
    public string? NeedsHumanReason { get; set; }

    /// <summary>The <see cref="ReviewRules"/> the draft broke, or null when it passed.</summary>
    public List<string>? ReviewRefusal { get; set; }
}

/// <summary>A person's edit of a draft that has not been decided.</summary>
public sealed class EditReplyDraftCommand
{
    public string DraftText { get; set; } = string.Empty;
}

/// <summary>
/// One step of a draft's life. It lands only if the draft is still in <see cref="From"/>, so two
/// callers racing for the same draft have exactly one winner and the loser is told it lost.
/// </summary>
public sealed class TransitionReplyDraftCommand
{
    public string From { get; set; } = string.Empty;
    public string To { get; set; } = string.Empty;
    public DateTime At { get; set; }

    /// <summary>Required when <see cref="To"/> is sent.</summary>
    public string? SentPlatformCommentId { get; set; }

    /// <summary>Required when <see cref="To"/> is failed: a <see cref="SocialFailureCodes"/> value.</summary>
    public string? FailureCode { get; set; }
}

/// <summary>What a retention purge removed. Counts only; no text.</summary>
public sealed class SocialPurgeResult
{
    public int EventsScrubbed { get; set; }

    /// <summary>Kept step failures deleted because they were older than <see cref="SocialStepFailures.Retention"/>.</summary>
    public int FailuresDeleted { get; set; }

    /// <summary>Platform deletion-request records deleted because they were older than <see cref="SocialStepFailures.Retention"/>.</summary>
    public int DeletionRequestsDeleted { get; set; }

    /// <summary>Held posts that finished and were older than <see cref="SocialStepFailures.Retention"/>, deleted with their targets.</summary>
    public int HeldPostsDeleted { get; set; }
}

/// <summary>
/// A step GeekSocial could not complete, to keep for the status page. <see cref="TenantId"/> is the tenant whose comment
/// or draft it was working on, or null for a step that belongs to no one tenant. It carries a step name and a code,
/// never a comment, a draft or a person's data.
/// </summary>
public sealed class RecordSocialStepFailureCommand
{
    public Guid? TenantId { get; set; }

    /// <summary>What GeekSocial was doing, in words: "load the account", "send a draft".</summary>
    public string Step { get; set; } = string.Empty;

    /// <summary>A <see cref="SocialFailureCodes"/> value, or unexpected_error for an exception: lower case and underscores.</summary>
    public string Code { get; set; } = string.Empty;

    public DateTime At { get; set; }
}

/// <summary>The drafts a restart found mid-send, now failed with an unknown outcome and audited.</summary>
public sealed class SocialInterruptedSends
{
    public List<Guid> DraftIds { get; set; } = new();
}

/// <summary>Whether a recorded event was new. False is a redelivery the store already held.</summary>
public sealed class SocialEventStored
{
    public bool Inserted { get; set; }
}

/// <summary>
/// Asks the store to scrub every event whose text or author name is past its retention deadline as of <see cref="AsOf"/>,
/// and to delete every kept step failure older than <see cref="SocialStepFailures.Retention"/>.
/// </summary>
public sealed class SocialPurgeCommand
{
    public DateTime AsOf { get; set; }
}

/// <summary>Asks the store to fail every draft still sending, as of <see cref="At"/>.</summary>
public sealed class SocialFailInterruptedSendsCommand
{
    public DateTime At { get; set; }
}

public sealed class CreateSocialTenantCommand
{
    public Guid OwnerUserId { get; set; }

    public string Name { get; set; } = string.Empty;
}

public sealed class SocialAcceptAiTermsCommand
{
    public DateTime At { get; set; }
}
