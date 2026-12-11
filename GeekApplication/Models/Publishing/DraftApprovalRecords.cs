using System.Text.Json;
using GeekApplication.Models.ContentCreator.MultiAgent;

namespace GeekApplication.Models.Publishing;

/// <summary>Who triggered an approval state transition (migration 0138).</summary>
public static class ApprovalActorTypes
{
    public const string Member = "member";
    public const string ClientMagicLink = "client_magic_link";
    public const string SystemGuardrail = "system_guardrail";

    public static readonly IReadOnlyList<string> All = [Member, ClientMagicLink, SystemGuardrail];
}

/// <summary>Immutable audit log entry in geek_publishing.approval_events.</summary>
public sealed record ApprovalEvent(
    Guid Id,
    Guid WorkspaceId,
    Guid DraftId,
    string FromState,
    string ToState,
    string ActorType,
    Guid? ActorUserId,
    string ActorLabel,
    string? ValidationContentHash,
    string? Comment,
    DateTimeOffset CreatedAt);

/// <summary>Inline review comment in geek_publishing.draft_comments.</summary>
public sealed record DraftComment(
    Guid Id,
    Guid WorkspaceId,
    Guid DraftId,
    Guid? AuthorUserId,
    string AuthorDisplayName,
    string Body,
    DateTimeOffset? ResolvedAt,
    DateTimeOffset CreatedAt);

/// <summary>External review magic link metadata (never returns raw token or token_hash).</summary>
public sealed record ClientReviewLink(
    Guid Id,
    Guid WorkspaceId,
    IReadOnlyList<Guid> DraftIds,
    string RecipientLabel,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? RevokedAt,
    Guid CreatedByUserId,
    DateTimeOffset CreatedAt);

/// <summary>Result of resolving an active, unrevoked, unexpired external client review token.</summary>
public sealed record ClientReviewLinkLookup(
    ClientReviewLink Link,
    IReadOnlyList<AgentRunDraft> Drafts,
    IReadOnlyList<DraftComment> Comments);

/// <summary>Atomically transitions a draft's review_state, stores validation metadata, and appends an approval_events row.</summary>
public sealed record TransitionDraftReviewCommand(
    string ToState,
    string ActorType,
    Guid? ActorUserId,
    string ActorLabel,
    JsonElement? ValidationReport = null,
    string? ValidationContentHash = null,
    string? Comment = null,
    bool AlsoAddComment = false);

/// <summary>Creates a new inline review comment on a draft.</summary>
public sealed record CreateDraftCommentCommand(
    Guid? AuthorUserId,
    string AuthorDisplayName,
    string Body);

/// <summary>Marks a draft comment resolved or unresolved.</summary>
public sealed record ResolveDraftCommentCommand(bool Resolved);

/// <summary>Creates a hashed external client review link scoped to explicit draft ids.</summary>
public sealed record CreateClientReviewLinkCommand(
    string TokenHash,
    IReadOnlyList<Guid> DraftIds,
    string RecipientLabel,
    DateTimeOffset ExpiresAt,
    Guid CreatedByUserId);

/// <summary>Deterministic limits for approvals, comments, and client review links.</summary>
public static class DraftApprovalLimits
{
    public const int MaxCommentCharacters = 4000;
    public const int MaxActorLabelCharacters = 160;
    public const int MaxRecipientLabelCharacters = 160;
    public const int MaxDraftsPerReviewLink = 50;
    public const int MaxReviewLinkDays = 90;

    public static string? TransitionProblem(TransitionDraftReviewCommand? command)
    {
        if (command is null) return "A review transition is required.";
        if (!DraftReviewStates.All.Contains(command.ToState))
            return $"Review state must be one of: {string.Join(", ", DraftReviewStates.All)}.";
        if (!ApprovalActorTypes.All.Contains(command.ActorType))
            return $"Actor type must be one of: {string.Join(", ", ApprovalActorTypes.All)}.";
        if (string.IsNullOrWhiteSpace(command.ActorLabel) || command.ActorLabel.Trim().Length > MaxActorLabelCharacters)
            return $"Actor label must be 1 to {MaxActorLabelCharacters} characters.";
        if (command.ActorLabel.Contains('\0')) return "Actor label cannot hold a NUL character.";
        if (command.ToState == DraftReviewStates.ChangesRequested && string.IsNullOrWhiteSpace(command.Comment))
            return "Requesting changes requires a non-empty comment explaining what to revise.";
        if (command.Comment is { } comment && (comment.Length > MaxCommentCharacters || comment.Contains('\0')))
            return $"A review comment must be at most {MaxCommentCharacters} characters with no NUL character.";
        return null;
    }

    public static string? CommentProblem(CreateDraftCommentCommand? command)
    {
        if (command is null) return "A comment is required.";
        if (string.IsNullOrWhiteSpace(command.AuthorDisplayName) || command.AuthorDisplayName.Trim().Length > MaxActorLabelCharacters)
            return $"Author display name must be 1 to {MaxActorLabelCharacters} characters.";
        if (command.AuthorDisplayName.Contains('\0')) return "Author display name cannot hold a NUL character.";
        if (string.IsNullOrWhiteSpace(command.Body)) return "A comment body is required.";
        var trimmed = command.Body.Trim();
        if (trimmed.Length > MaxCommentCharacters) return $"A comment must be at most {MaxCommentCharacters} characters.";
        if (trimmed.Contains('\0')) return "A comment cannot hold a NUL character.";
        return null;
    }

    public static string? ReviewLinkProblem(CreateClientReviewLinkCommand? command, DateTimeOffset now)
    {
        if (command is null) return "A client review link request is required.";
        if (string.IsNullOrWhiteSpace(command.TokenHash) || command.TokenHash.Length != 64 || command.TokenHash.Any(c => !Uri.IsHexDigit(c)))
            return "A valid SHA-256 token hash is required.";
        if (command.DraftIds is null || command.DraftIds.Count == 0)
            return "At least one draft id is required for a client review link.";
        if (command.DraftIds.Count > MaxDraftsPerReviewLink)
            return $"A client review link can scope at most {MaxDraftsPerReviewLink} drafts.";
        if (command.DraftIds.Any(id => id == Guid.Empty))
            return "Draft ids in a client review link cannot be empty.";
        if (string.IsNullOrWhiteSpace(command.RecipientLabel) || command.RecipientLabel.Trim().Length > MaxRecipientLabelCharacters)
            return $"Recipient label must be 1 to {MaxRecipientLabelCharacters} characters.";
        if (command.RecipientLabel.Contains('\0')) return "Recipient label cannot hold a NUL character.";
        if (command.CreatedByUserId == Guid.Empty) return "A creating user id is required.";
        if (command.ExpiresAt <= now) return "Review link expiration must be in the future.";
        if (command.ExpiresAt > now.AddDays(MaxReviewLinkDays))
            return $"Review link expiration cannot exceed {MaxReviewLinkDays} days.";
        return null;
    }

    /// <summary>Validates whether a draft can move from <paramref name="fromState"/> to <paramref name="toState"/>.</summary>
    public static string? StateTransitionProblem(string fromState, string toState)
    {
        if (toState == DraftReviewStates.InReview)
        {
            return fromState is DraftReviewStates.Waiting or DraftReviewStates.ChangesRequested
                ? null
                : $"Only a draft in waiting or changes_requested can be submitted for review (current state: {fromState}).";
        }

        if (toState == DraftReviewStates.ChangesRequested)
        {
            return fromState == DraftReviewStates.InReview
                ? null
                : $"Changes can only be requested while a draft is in_review (current state: {fromState}).";
        }

        if (toState == DraftReviewStates.Approved)
        {
            return fromState is DraftReviewStates.Waiting or DraftReviewStates.InReview or DraftReviewStates.Approved
                ? null
                : $"Only a draft in waiting or in_review can be approved (current state: {fromState}).";
        }

        return $"Unsupported review state transition from {fromState} to {toState}.";
    }
}
