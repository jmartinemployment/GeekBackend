namespace GeekApplication.Models.Social;

// The records the GeekSocial contracts pass around. They are plain classes and not records on
// purpose: a record prints every member from its generated ToString, and these carry other people's
// comment text, which is never logged. Timestamps are DateTime in UTC. A token is never a member of
// any of them; it travels beside them as a SocialToken.

public static class SocialAccountStatuses
{
    public const string Connected = "connected";

    /// <summary>The platform refused the token or it expired. The operator reconnects the account.</summary>
    public const string ReconnectRequired = "reconnect_required";

    public static readonly IReadOnlyList<string> All = new[] { Connected, ReconnectRequired };
}

/// <summary>One connected Page, Instagram account, LinkedIn organization or LinkedIn member.</summary>
public sealed class SocialAccount
{
    public Guid Id { get; set; }

    /// <summary>The tenant that owns the account.</summary>
    public Guid TenantId { get; set; }
    public string Platform { get; set; } = string.Empty;

    /// <summary>The platform's own id: a Page id, an Instagram account id, or an organization or person URN.</summary>
    public string PlatformAccountId { get; set; } = string.Empty;

    public string DisplayName { get; set; } = string.Empty;
    public string Status { get; set; } = SocialAccountStatuses.Connected;

    /// <summary>The per-account kill switch: while true, nothing is sent from this account.</summary>
    public bool SendsDisabled { get; set; }

    public DateTime? TokenExpiresAt { get; set; }
    public DateTime ConnectedAt { get; set; }
}

/// <summary>What to publish. Which fields apply depends on <see cref="Kind"/> and the platform; see <see cref="SocialPostRequestValidator"/>.</summary>
public sealed class SocialPostRequest
{
    public string Kind { get; set; } = SocialPostKinds.Link;

    /// <summary>The post's commentary or caption.</summary>
    public string Text { get; set; } = string.Empty;

    public string? LinkUrl { get; set; }
    public string? LinkTitle { get; set; }
    public string? LinkDescription { get; set; }

    /// <summary>
    /// A publicly reachable image: a link post's thumbnail, or a picture post's picture. Instagram fetches it itself;
    /// for LinkedIn, GeekSocial fetches it and uploads it.
    /// </summary>
    public string? ImageUrl { get; set; }

    /// <summary>A publicly reachable MP4 a video post carries. GeekSocial fetches it and uploads it to LinkedIn.</summary>
    public string? VideoUrl { get; set; }

    /// <summary>When to publish, in UTC, or null to publish now.</summary>
    public DateTime? ScheduledFor { get; set; }

    /// <summary>
    /// The address of the page the post is written from, which its words may carry besides <see cref="LinkUrl"/>. GeekAPI
    /// finds it; one in a request's body is never read.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ApprovedLink { get; set; }

    /// <summary>The addresses the post's words may carry.</summary>
    public List<string> LinksItMayCarry() =>
        new[] { LinkUrl, ApprovedLink }.Where(link => !string.IsNullOrWhiteSpace(link)).Select(link => link!).ToList();
}

/// <summary>What the platform confirmed about a publish.</summary>
public sealed class SocialPostResult
{
    public string PlatformPostId { get; set; } = string.Empty;
    public string? Permalink { get; set; }

    /// <summary>True when the platform accepted the post for a later time and it is not live yet.</summary>
    public bool Scheduled { get; set; }
}

/// <summary>A post the agent published, as stored.</summary>
public sealed class SocialPost
{
    public Guid Id { get; set; }
    public Guid AccountId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string PlatformPostId { get; set; } = string.Empty;
    public string Kind { get; set; } = SocialPostKinds.Link;
    public string Text { get; set; } = string.Empty;
    public string? LinkUrl { get; set; }

    /// <summary>The public address the picture was published from. Null when there was none, and on posts stored before it was kept.</summary>
    public string? ImageUrl { get; set; }
    public DateTime? ScheduledFor { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>The normalized kinds of engagement, whichever platform's spelling they arrived in.</summary>
public static class EngagementKinds
{
    public const string CommentCreated = "comment_created";
    public const string CommentEdited = "comment_edited";
    public const string CommentDeleted = "comment_deleted";
    public const string CommentHidden = "comment_hidden";
    public const string CommentUnhidden = "comment_unhidden";
    public const string ReactionAdded = "reaction_added";
    public const string ReactionRemoved = "reaction_removed";
    public const string Share = "share";
    public const string Mention = "mention";

    public static readonly IReadOnlyList<string> All = new[]
    {
        CommentCreated, CommentEdited, CommentDeleted, CommentHidden, CommentUnhidden,
        ReactionAdded, ReactionRemoved, Share, Mention,
    };

    public static bool IsKnown(string? kind) => kind is not null && All.Contains(kind);
}

/// <summary>
/// One thing that happened on a post, normalized from a webhook or a pull. Stored once per
/// (<see cref="Platform"/>, <see cref="PlatformEventId"/>): a platform redelivers, and the second
/// delivery must change nothing.
/// </summary>
public sealed class EngagementEvent
{
    public Guid Id { get; set; }

    /// <summary>The tenant that owns the account the event belongs to. The store sets it; a caller leaves it empty.</summary>
    public Guid TenantId { get; set; }

    /// <summary>The connected account the event belongs to. The store sets it from <see cref="PlatformAccountId"/>; a caller leaves it empty.</summary>
    public Guid AccountId { get; set; }

    public string Platform { get; set; } = string.Empty;

    /// <summary>The id the platform gave this event, or a value derived from its content when it gives none. The de-duplication key.</summary>
    public string PlatformEventId { get; set; } = string.Empty;

    public string PlatformAccountId { get; set; } = string.Empty;
    public string Kind { get; set; } = EngagementKinds.CommentCreated;
    public string? PlatformPostId { get; set; }
    public string? PlatformCommentId { get; set; }
    public string? ParentPlatformCommentId { get; set; }
    public string? AuthorPlatformId { get; set; }
    public string? AuthorDisplayName { get; set; }

    /// <summary>Another person's comment text. Never logged; kept no longer than the platform's retention limit.</summary>
    public string? Text { get; set; }

    public string? ReactionType { get; set; }
    public DateTime OccurredAt { get; set; }
    public DateTime ReceivedAt { get; set; }

    /// <summary>When <see cref="Text"/> must be gone, or null when the platform sets no limit. Set by the store.</summary>
    public DateTime? TextExpiresAt { get; set; }

    /// <summary>When <see cref="AuthorDisplayName"/> must be gone, or null when the platform sets no limit. Set by the store.</summary>
    public DateTime? AuthorExpiresAt { get; set; }

    /// <summary>A <see cref="TriageOutcomes"/> value, or null before Triage has run. Set only by RecordTriageOutcome; a value a caller sends with a new event is ignored.</summary>
    public string? TriageOutcome { get; set; }

    /// <summary>The <see cref="SocialFailureCodes"/> value when <see cref="TriageOutcome"/> is failed.</summary>
    public string? TriageFailureCode { get; set; }

    public DateTime? TriagedAt { get; set; }
}

/// <summary>One comment as a read call returns it.</summary>
public sealed class SocialComment
{
    public string PlatformCommentId { get; set; } = string.Empty;
    public string? ParentPlatformCommentId { get; set; }
    public string? AuthorPlatformId { get; set; }
    public string? AuthorDisplayName { get; set; }
    public string Text { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
}

/// <summary>A page of comments. <see cref="NextCursor"/> is null on the last page.</summary>
public sealed class SocialCommentPage
{
    public List<SocialComment> Comments { get; set; } = new();
    public string? NextCursor { get; set; }
}

/// <summary>A reply to a comment, sent as the account.</summary>
public sealed class SocialReplyRequest
{
    public string PlatformPostId { get; set; } = string.Empty;

    /// <summary>The comment being answered.</summary>
    public string ParentPlatformCommentId { get; set; } = string.Empty;

    public string Text { get; set; } = string.Empty;
}

public sealed class SocialReplyResult
{
    public string PlatformCommentId { get; set; } = string.Empty;
}

/// <summary>A reaction the account gives to a post or a comment.</summary>
public sealed class SocialReactionRequest
{
    public string TargetKind { get; set; } = SocialTargetKinds.Comment;
    public string PlatformTargetId { get; set; } = string.Empty;
    public string ReactionType { get; set; } = SocialReactionTypes.Like;
}

public sealed class SocialReactionResult
{
    /// <summary>The id the platform returned, or null when it confirms with a bare success.</summary>
    public string? PlatformReactionId { get; set; }
}

/// <summary>A webhook delivery as the endpoint received it: the untouched body bytes and the headers.</summary>
public sealed class SocialWebhookRequest
{
    /// <summary>The body exactly as received. A signature is checked against these bytes and never against a re-serialized copy.</summary>
    public byte[] RawBody { get; set; } = Array.Empty<byte>();

    /// <summary>Request headers, looked up case-insensitively: build it with <see cref="StringComparer.OrdinalIgnoreCase"/>.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; set; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>The query string of the GET a platform sends to prove the endpoint is ours.</summary>
public sealed class SocialHandshakeRequest
{
    public IReadOnlyDictionary<string, string> Query { get; set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>The answer to a handshake: what to write back and as which content type.</summary>
public sealed class SocialHandshakeResponse
{
    public string ContentType { get; set; } = "text/plain";
    public string Body { get; set; } = string.Empty;
}

/// <summary>An account the platform returned after a successful authorization, with its token.</summary>
public sealed class SocialConnectedAccount
{
    public string Platform { get; set; } = string.Empty;
    public string PlatformAccountId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public required SocialToken Token { get; set; }
}

/// <summary>Every account one authorization granted. One login can yield more than one.</summary>
public sealed class SocialConnection
{
    public List<SocialConnectedAccount> Accounts { get; set; } = new();

    /// <summary>
    /// The customer's business portfolio id, when the platform's login is a business login (Meta's
    /// system-user token). Null for a platform whose login belongs to a person. The ad accounts, pixels
    /// and catalogs the customer granted are listed under this id.
    /// </summary>
    public string? BusinessId { get; set; }

    /// <summary>The platform's id for the person who authorized this connection, or null when the platform did not say. Kept so the platform's deletion request can find what it names.</summary>
    public string? PlatformUserId { get; set; }

    /// <summary>The token that reaches <see cref="BusinessId"/>'s assets, with the expiry the platform gave it, or null when <see cref="BusinessId"/> is null.</summary>
    public SocialToken? BusinessToken { get; set; }

    /// <summary>
    /// What the connect could not do and the customer should know, in words: an account the login could have
    /// carried and did not (a missing permission, a link the platform would not read). The connect itself
    /// still succeeded; an empty list means nothing was left out.
    /// </summary>
    public List<string> Notices { get; set; } = new();
}

/// <summary>The kinds of business asset a business login reaches besides Pages and Instagram accounts.</summary>
public static class BusinessAssetKinds
{
    public const string AdAccount = "ad_account";
    public const string Pixel = "pixel";
    public const string Catalog = "catalog";

    public static readonly IReadOnlyList<string> All = new[] { AdAccount, Pixel, Catalog };

    public static bool IsKnown(string? kind) => kind is not null && All.Contains(kind);
}

/// <summary>How the business holds an asset, as the platform's own listing says: it owns it, holds it for a client, or can reach it.</summary>
public static class BusinessAssetRelations
{
    public const string Owned = "owned";
    public const string Client = "client";
    public const string Accessible = "accessible";

    public static readonly IReadOnlyList<string> All = new[] { Owned, Client, Accessible };

    public static bool IsKnown(string? relation) => relation is not null && All.Contains(relation);
}

/// <summary>A customer's business login as stored. The token is never a member; it stays ciphertext in the store.</summary>
public sealed class BusinessConnection
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Platform { get; set; } = string.Empty;

    /// <summary>The business portfolio's id on the platform.</summary>
    public string BusinessId { get; set; } = string.Empty;

    public string Status { get; set; } = SocialAccountStatuses.Connected;
    public DateTime? TokenExpiresAt { get; set; }
    public DateTime ConnectedAt { get; set; }
}

/// <summary>A kind of asset the platform would not list for this login, and why. The customer fixes it on the platform, then connects again.</summary>
public sealed class BusinessAssetShortfall
{
    /// <summary>A <see cref="BusinessAssetKinds"/> value.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>A <see cref="BusinessAssetRelations"/> value.</summary>
    public string Relation { get; set; } = string.Empty;

    public string Code { get; set; } = string.Empty;
    public string Error { get; set; } = string.Empty;
}

/// <summary>What the platform listed under a business: the assets, and each kind it refused.</summary>
public sealed class BusinessAssetListing
{
    public List<BusinessAssetEntry> Assets { get; set; } = new();
    public List<BusinessAssetShortfall> NotGranted { get; set; } = new();
}

/// <summary>The result of listing a business's assets and storing them: what is now stored and what the platform refused.</summary>
public sealed class BusinessAssetSync
{
    public Guid BusinessConnectionId { get; set; }
    public List<BusinessAsset> Assets { get; set; } = new();
    public List<BusinessAssetShortfall> NotGranted { get; set; } = new();
}

/// <summary>An ad account, pixel or catalog the customer's business login reaches.</summary>
public sealed class BusinessAsset
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BusinessConnectionId { get; set; }

    /// <summary>A <see cref="BusinessAssetKinds"/> value.</summary>
    public string Kind { get; set; } = BusinessAssetKinds.AdAccount;

    public string PlatformAssetId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>A <see cref="BusinessAssetRelations"/> value.</summary>
    public string Relation { get; set; } = BusinessAssetRelations.Owned;

    public DateTime ListedAt { get; set; }
}

/// <summary>What the platform says about a token right now.</summary>
public sealed class SocialTokenStatus
{
    public bool IsValid { get; set; }
    public DateTime? ExpiresAt { get; set; }

    /// <summary>The permissions or scopes the token actually carries, as the platform names them.</summary>
    public List<string> GrantedScopes { get; set; } = new();
}

/// <summary>Whether the platform will deliver events for an account to the callback address.</summary>
public sealed class SocialWebhookSubscription
{
    public bool Active { get; set; }
    public List<string> Fields { get; set; } = new();
}

public static class ReplyCategories
{
    public const string Question = "question";
    public const string Praise = "praise";
    public const string Complaint = "complaint";
    public const string Spam = "spam";
    public const string Sensitive = "sensitive";

    public static readonly IReadOnlyList<string> All = new[] { Question, Praise, Complaint, Spam, Sensitive };

    public static bool IsKnown(string? category) => category is not null && All.Contains(category);
}

/// <summary>
/// A draft's life: pending, then approved or rejected; an approved draft is sending, then sent or
/// failed. A failed draft never becomes sending again, because a send is one attempt and never
/// automatically retried. A draft the Reviewer refused is created rejected, with the rules it broke,
/// so it is never pending and never sent.
/// </summary>
public static class ReplyDraftStatuses
{
    public const string Pending = "pending";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Sending = "sending";
    public const string Sent = "sent";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = new[] { Pending, Approved, Rejected, Sending, Sent, Failed };

    private static readonly Dictionary<string, string[]> Next = new()
    {
        [Pending] = new[] { Approved, Rejected },
        [Approved] = new[] { Sending, Rejected },
        [Sending] = new[] { Sent, Failed },
        [Rejected] = Array.Empty<string>(),
        [Sent] = Array.Empty<string>(),
        [Failed] = Array.Empty<string>(),
    };

    public static bool IsKnown(string? status) => status is not null && All.Contains(status);

    public static bool CanTransition(string from, string to) =>
        Next.TryGetValue(from, out var allowed) && allowed.Contains(to);
}

/// <summary>A reply Claude drafted for one comment, waiting for a person.</summary>
public sealed class ReplyDraft
{
    public Guid Id { get; set; }

    /// <summary>The tenant the draft belongs to.</summary>
    public Guid TenantId { get; set; }
    public Guid AccountId { get; set; }
    public Guid EngagementEventId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string Category { get; set; } = ReplyCategories.Question;

    /// <summary>The drafted reply. Never edited by code after Claude wrote it; a person edits it or rejects it.</summary>
    public string DraftText { get; set; } = string.Empty;

    /// <summary>Why a person must write this, when Triage said so. The draft text is then empty.</summary>
    public string? NeedsHumanReason { get; set; }

    /// <summary>The <see cref="ReviewRules"/> the Reviewer refused this draft for, or null when it passed. A refused draft is rejected.</summary>
    public List<string>? ReviewRefusal { get; set; }

    public string Status { get; set; } = ReplyDraftStatuses.Pending;
    public string? SentPlatformCommentId { get; set; }

    /// <summary>The <see cref="SocialFailureCodes"/> value when the status is failed.</summary>
    public string? FailureCode { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }

    /// <summary>When the send began. A draft left sending across a restart has an unknown outcome.</summary>
    public DateTime? SendingStartedAt { get; set; }
}

/// <summary>What the drafter is given for one comment: only what the reply needs.</summary>
public sealed class ReplyDraftRequest
{
    public Guid TenantId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string AccountDisplayName { get; set; } = string.Empty;

    /// <summary>What Triage decided the comment is. The drafter takes it as given and does not decide it again.</summary>
    public string Category { get; set; } = ReplyCategories.Question;

    /// <summary>Another person's comment text. See <see cref="Interfaces.Social.IReplyDrafter"/> for where it may go.</summary>
    public string CommentText { get; set; } = string.Empty;

    /// <summary>The text of the post the comment is under, for context.</summary>
    public string? PostText { get; set; }

    public string? AuthorDisplayName { get; set; }

    /// <summary>The only links the reply may carry; the Reviewer refuses any other. Empty means none.</summary>
    public List<string> ApprovedLinks { get; set; } = new();
}

/// <summary>The drafter's answer for one comment: the reply text and nothing else.</summary>
public sealed class ReplyDraftSuggestion
{
    public string DraftText { get; set; } = string.Empty;
}

public static class ActionKinds
{
    public const string Connect = "connect";
    public const string RefreshToken = "refresh_token";
    public const string SubscribeWebhook = "subscribe_webhook";
    public const string Publish = "publish";
    public const string Reply = "reply";
    public const string React = "react";

    public static readonly IReadOnlyList<string> All =
        new[] { Connect, RefreshToken, SubscribeWebhook, Publish, Reply, React };
}

public static class ActionOutcomes
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";

    /// <summary>The call may have been applied and nothing confirmed it. Verify on the platform; never resend.</summary>
    public const string OutcomeUnknown = "outcome_unknown";

    public static readonly IReadOnlyList<string> All = new[] { Succeeded, Failed, OutcomeUnknown };
}

/// <summary>One row for every call the agent made to a platform that changed something there, or tried to.</summary>
public sealed class ActionAudit
{
    public Guid Id { get; set; }
    public Guid? AccountId { get; set; }
    public string Platform { get; set; } = string.Empty;
    public string Action { get; set; } = ActionKinds.Publish;
    public string Outcome { get; set; } = ActionOutcomes.Succeeded;

    /// <summary>The id the platform returned for what was created: a post, a comment or a reaction.</summary>
    public string? PlatformObjectId { get; set; }

    public Guid? ReplyDraftId { get; set; }

    /// <summary>A <see cref="SocialFailureCodes"/> value when the outcome is not succeeded.</summary>
    public string? FailureCode { get; set; }

    /// <summary>The operator-facing reason. Never a token, a comment body or a person's data.</summary>
    public string? FailureDetail { get; set; }

    /// <summary>The signed-in user who approved or started it, or null when the agent acted on its own.</summary>
    public string? ActorUserId { get; set; }

    public DateTime OccurredAt { get; set; }
}

/// <summary>A kept step failure. <see cref="TenantId"/> is null for a step that belongs to no one tenant.</summary>
public sealed class SocialStepFailure
{
    public Guid Id { get; set; }
    public Guid? TenantId { get; set; }
    public string Step { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public DateTime OccurredAt { get; set; }
}

/// <summary>How long a step failure is kept, and the code an exception is kept under.</summary>
public static class SocialStepFailures
{
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>The code for a step that threw instead of returning a failure; the log has the exception.</summary>
    public const string UnexpectedError = "unexpected_error";

    /// <summary>The code for a failure that came back without one.</summary>
    public const string Unknown = "unknown";

    /// <summary>The most failures one status read returns.</summary>
    public const int MaxListed = 50;
}

/// <summary>A tenant's comments, by what triage decided. Only comments are triaged; undecided ones wait for it.</summary>
public sealed class SocialCommentCounts
{
    public int Undecided { get; set; }
    public int ReplyNeeded { get; set; }
    public int NoReplyNeeded { get; set; }
    public int BlockedNoClearance { get; set; }
    public int Failed { get; set; }
}

/// <summary>A tenant's reply drafts, by status.</summary>
public sealed class SocialDraftCounts
{
    public int Pending { get; set; }
    public int Approved { get; set; }
    public int Sending { get; set; }
    public int Sent { get; set; }
    public int Failed { get; set; }
    public int Rejected { get; set; }
}

/// <summary>
/// What one tenant's status page reads: its comment and draft counts from the rows the store holds for it, and the most
/// recent kept failures, its own and those that belong to no one tenant, newest first.
/// </summary>
public sealed class SocialTenantStatus
{
    public SocialCommentCounts Comments { get; set; } = new();
    public SocialDraftCounts Drafts { get; set; } = new();
    public List<SocialStepFailure> Failures { get; set; } = new();
}

/// <summary>One customer of GeekSocial: the person who signed up, and the accounts and content that belong to them.</summary>
public sealed class SocialTenant
{
    public Guid Id { get; set; }

    /// <summary>The GeekOAuth user id (the token's sub) of the person who owns the tenant.</summary>
    public Guid OwnerUserId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>When the tenant accepted the AI terms, or null while they have not.</summary>
    public DateTime? AiConsentAcceptedAt { get; set; }

    public DateTime CreatedAt { get; set; }
}
