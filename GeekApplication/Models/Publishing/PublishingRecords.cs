using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeekApplication.Models.Publishing;

// ----- Posts -----

/// <summary>
/// A post on its way to or at a network: the copy of a draft as it was scheduled (<see cref="DraftId"/>, null once that draft is
/// deleted), the account it goes through (null once that account is disconnected after it was sent or failed), and its time.
/// <see cref="LinkUrl"/> is the draft's link, copied with it: each publisher sends it in its network's own way.
/// </summary>
public sealed record Post(
    Guid Id,
    Guid WorkspaceId,
    Guid? DraftId,
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? CarouselSlides,
    JsonElement? Hashtags,
    string Status,
    DateTimeOffset ScheduledFor,
    DateTimeOffset? PublishedAt,
    string? ErrorMessage,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    Guid? AccountId = null,
    string? PlatformMediaId = null,
    DateTimeOffset? PreparedAt = null,
    string? PlatformPostId = null,
    string? ClaimId = null,
    DateTimeOffset? ClaimedUntil = null,
    string? YouTubePrivacy = null,
    bool? YouTubeMadeForKids = null,
    bool? YouTubeAlteredContent = null,
    string? LinkUrl = null,
    string? FailureKind = null,
    string? FirstCommentText = null,
    string? FirstCommentPlatformId = null,
    string? FirstCommentStatus = null,
    JsonElement? UtmParamsJson = null,
    string? ValidationContentHash = null,
    JsonElement? MediaPreflightJson = null,
    IReadOnlyList<Guid>? SlideMediaIds = null);

/// <summary>
/// A new scheduled post, as Publishing writes it: the draft's content (its link with it) copied as it stood when it was read, the account
/// and the time.
/// The store checks the kind is one that is sent, the account is the workspace's own and of the post's network, the time is ahead (a
/// Reel's by its lead), a YouTube Short's answers, and that the draft has no other post under way to that account.
/// <see cref="DrawnForAccount"/>: <see cref="MediaId"/> is an Ad GeekAPI drew for this post's account from what its draft keeps, not the
/// draft's own file (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase E); the post's write marks it stored.
/// </summary>
public sealed record NewPostCommand(
    Guid DraftId,
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? CarouselSlides,
    JsonElement? Hashtags,
    Guid AccountId,
    DateTimeOffset ScheduledFor,
    YouTubeSettings? YouTube = null,
    string? LinkUrl = null,
    bool DrawnForAccount = false,
    string? FirstCommentText = null,
    JsonElement? UtmParamsJson = null,
    string? ValidationContentHash = null,
    JsonElement? MediaPreflightJson = null,
    IReadOnlyList<Guid>? SlideMediaIds = null);

/// <summary>Moves a scheduled, failed, or not-sent post to a new future time, resetting failed/not_sent back to scheduled.</summary>
public sealed record ReschedulePostCommand(DateTimeOffset ScheduledFor);

/// <summary>
/// A YouTube Short's three answers, which are the person's own declarations and never defaulted: who can see it
/// (<see cref="YouTubePrivacies"/>), whether it is made for kids (a legal declaration YouTube requires), and whether it shows realistic
/// altered or synthetic content. A body that leaves one out is refused when it is read, never filled with false.
/// </summary>
public sealed record YouTubeSettings(
    [property: JsonRequired] string Privacy,
    [property: JsonRequired] bool MadeForKids,
    [property: JsonRequired] bool AlteredContent);

/// <summary>A post the sender must look at after a start: waiting for its time, or being sent (with when its sender's hold lapses).</summary>
public sealed record SenderPost(
    Guid Id,
    Guid WorkspaceId,
    string Status,
    string Platform,
    string PostType,
    DateTimeOffset ScheduledFor,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? ClaimedUntil);

/// <summary>
/// A sender takes a scheduled post to send it, holding it for <see cref="ClaimSeconds"/>. Only the post still scheduled for
/// <see cref="ScheduledFor"/> is taken, so a timer armed before the post was deleted takes nothing. <see cref="Again"/> is a person's
/// Send now on a failed post: it also takes a failed post of a try-again kind (<see cref="PostFailureKinds.IsTryAgain"/>), at any
/// time. A timer never asks for that.
/// </summary>
public sealed record ClaimPostCommand(string ClaimId, DateTimeOffset ScheduledFor, int ClaimSeconds, bool Again = false);

/// <summary>A scheduled post read for preparing, only while it is still scheduled for <see cref="ScheduledFor"/>.</summary>
public sealed record ReadScheduledPostCommand(DateTimeOffset ScheduledFor);

/// <summary>A post and its account's tokens (ciphertext), as the sender needs them.</summary>
public sealed record PostForSending(Post Post, SocialAccountTokens Account);

/// <summary>Meta has been asked to prepare a scheduled Reel: its id, kept so a restart never asks again.</summary>
public sealed record PreparePostCommand(DateTimeOffset ScheduledFor, string PlatformMediaId);

/// <summary>
/// The sender's outcome: <c>published</c>, with the platform's id for the post; <c>failed</c>, with why in words and as a
/// <see cref="PostFailureKinds"/> kind (<see cref="PostFailureKinds.Other"/> when none is given); or <c>not_sent</c>, a demo post, with
/// neither. Only the sender holding the post writes it.
/// </summary>
public sealed record FinishPostCommand(
    string ClaimId,
    string Status,
    string? PlatformPostId,
    string? Error,
    string? FailureKind = null,
    string? FirstCommentPlatformId = null,
    string? FirstCommentStatus = null);

/// <summary>Posts whose sender's hold lapsed are failed with <see cref="Error"/>: they may have been sent, and are never sent again.</summary>
public sealed record FailStalePostsCommand(string Error);

// ----- Connected accounts -----

/// <summary>
/// One of a workspace's connected accounts, as the screens see it: never its tokens. A <see cref="Demo"/> connection is the demo
/// account's: it has no sign-in and nothing is ever sent through it.
/// </summary>
public sealed record SocialAccount(
    Guid Id,
    Guid WorkspaceId,
    string Platform,
    string PlatformAccountId,
    string DisplayName,
    bool Demo,
    bool CanRenew,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt,
    string Status,
    string? StatusReason,
    DateTimeOffset ConnectedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// An account's tokens, as ciphertext GeekAPI wrote and alone can read. <see cref="UpdatedAt"/> is what a renewal compares against, so
/// two renewals never both write. A <see cref="Demo"/> connection has no tokens at all; every other account has an access token, which
/// the database's own check holds to.
/// </summary>
public sealed record SocialAccountTokens(
    Guid Id,
    Guid WorkspaceId,
    string Platform,
    string PlatformAccountId,
    string DisplayName,
    bool Demo,
    string? AccessToken,
    string? RefreshToken,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt,
    string Status,
    string? StatusReason,
    DateTimeOffset ConnectedAt,
    DateTimeOffset UpdatedAt,
    string? TokenKeyVersion = null,
    string? PlatformUserId = null);

/// <summary>
/// An account as a connect leaves it: new, or the workspace's own connected again (its tokens replaced, its problem cleared). The
/// tokens are ciphertext.
/// </summary>
public sealed record ConnectSocialAccountCommand(
    string Platform,
    string PlatformAccountId,
    string DisplayName,
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt,
    string? TokenKeyVersion = null,
    string? PlatformUserId = null);

/// <summary>
/// Renewed tokens (ciphertext), written only if the account is unchanged since <see cref="ReadAt"/> (its <c>UpdatedAt</c> when they were
/// read). A refresh token left null keeps the one stored.
/// </summary>
public sealed record RenewSocialAccountCommand(
    DateTimeOffset ReadAt,
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt,
    string? TokenKeyVersion = null);

/// <summary>
/// A demo connection for the demo account's workspace: a network and the name it is shown by. There is no sign-in, so it carries no
/// tokens, and the store gives it a platform id of its own (<c>demo-</c> and a new uuid), so it can never hold a real account.
/// </summary>
public sealed record ConnectDemoAccountCommand(string Platform, string DisplayName);

/// <summary>Why an account must be connected again: a renewal the platform refused, or a token it no longer takes.</summary>
public sealed record SocialAccountProblemCommand(string Reason);

/// <summary>
/// A disconnected account, its scheduled posts deleted with it (their drafts stay), and the staged files those posts named, for the
/// staging rule.
/// </summary>
public sealed record DisconnectedSocialAccount(Guid AccountId, IReadOnlyList<Guid> RemovedPostIds, IReadOnlyList<Guid> RemovedMediaIds);

/// <summary>
/// The accounts a sign-in offered, held while the person chooses which to connect: GeekAPI's sealed offer (ciphertext only GeekAPI
/// opens, the accounts' tokens inside it), the platform it was offered for, and when the choice lapses. The browser is given only
/// <see cref="Id"/>.
/// </summary>
public sealed record HeldConnectChoice(Guid Id, Guid WorkspaceId, string Platform, string SealedOffers, DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt);

/// <summary>A sign-in's sealed offer to hold until <see cref="ExpiresAt"/>, at most an hour away.</summary>
public sealed record HoldConnectChoiceCommand(string Platform, string SealedOffers, DateTimeOffset ExpiresAt);

// ----- Shared YouTube daily quota ledger -----

/// <summary>
/// Atomic request to reserve YouTube upload and API unit quota on the Pacific Time <see cref="QuotaDay"/>
/// against project-wide and per-workspace daily caps.
/// </summary>
public sealed record ReserveYouTubeQuotaCommand(
    DateOnly QuotaDay,
    Guid WorkspaceId,
    int UploadsRequested,
    int UnitsRequested,
    int ProjectMaxUploads,
    int ProjectMaxUnits,
    int WorkspaceMaxUploads,
    int WorkspaceMaxUnits);

/// <summary>Result of a quota reservation attempt against <c>geek_publishing.youtube_quota_ledger</c>.</summary>
public sealed record YouTubeQuotaReservation(
    bool Reserved,
    DateOnly QuotaDay,
    int ProjectUploadsUsed,
    int ProjectUnitsUsed,
    int WorkspaceUploadsUsed,
    int WorkspaceUnitsUsed,
    string? Reason = null);

/// <summary>Daily YouTube quota usage snapshot across the shared project and one workspace.</summary>
public sealed record YouTubeQuotaUsage(
    DateOnly QuotaDay,
    int ProjectUploadsUsed,
    int ProjectUnitsUsed,
    int WorkspaceUploadsUsed,
    int WorkspaceUnitsUsed);
