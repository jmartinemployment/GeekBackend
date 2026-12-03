using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeekApplication.Models.Repurposing;

// ----- Tenants -----

/// <summary>
/// One tenant per GeekOAuth user: <see cref="OwnerUserId"/> is the token's sub. GeekAPI finds the tenant from the signed-in user
/// and sends its id with every tenant-scoped call; GeekOAuth tokens carry no tenant claim.
/// </summary>
public sealed record RepurposingTenant(Guid Id, Guid OwnerUserId, string Name, long StorageQuotaBytes, DateTimeOffset CreatedAt);

/// <summary>An explicit sign-up. A tenant is never made by reading; a second one for the same owner is a conflict.</summary>
public sealed record CreateRepurposingTenantCommand(Guid OwnerUserId, string Name);

// ----- Workflows -----

/// <summary>
/// One repurposing run. The four outputs are the agents' structured results, stored as JSON: GeekRepository keeps them as given and
/// never reads inside them, because their shapes (the article is a ContentDocument) belong to GeekAPI.
/// </summary>
public sealed record RepurposeWorkflow(
    Guid Id,
    Guid TenantId,
    string SourceType,
    Guid? RagProjectId,
    string? RagAngle,
    Guid? RagPageId,
    Guid? SourceMediaId,
    string? SourceText,
    string? SourceTitle,
    string Status,
    string CurrentStep,
    JsonElement? ContentBrief,
    JsonElement? EditorialOutputs,
    JsonElement? VideoOutputs,
    JsonElement? QaReport,
    IReadOnlyList<Guid> DerivedMediaIds,
    string? FailureStep,
    string? ErrorMessage,
    string? WorkerLockId,
    DateTimeOffset? LockedUntil,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt);

/// <summary>
/// A new workflow. Exactly the source its type names is given: a project id for rag_project, a media id for video, text for text.
/// The first step is set from the type, never taken from the caller.
/// </summary>
public sealed record CreateRepurposeWorkflowCommand(
    string SourceType,
    Guid? RagProjectId,
    string? RagAngle,
    Guid? SourceMediaId,
    string? SourceText,
    string? SourceTitle,
    Guid? RagPageId = null);

/// <summary>A workflow a worker should look at after a start: one to claim now, or one held by a lease that lapses at <see cref="LockedUntil"/>.</summary>
public sealed record RecoverableWorkflow(Guid Id, Guid TenantId, string Status, string CurrentStep, DateTimeOffset? LockedUntil);

/// <summary>
/// A workflow waiting for the media server, at <see cref="Step"/>, unchanged since <see cref="Since"/> (its row's last write: the release
/// that began the wait).
/// </summary>
public sealed record VpsWait(Guid Id, Guid TenantId, string Step, DateTimeOffset Since);

/// <summary>
/// The watchdog's failure of a wait that went on too long. It fails the workflow only while it is still waiting at <see cref="Step"/>
/// and its row is unchanged since <see cref="Since"/>, so a report that arrived first always wins. <see cref="Error"/> says why.
/// </summary>
public sealed record ExpireVpsWaitCommand(string Step, DateTimeOffset Since, string Error);

/// <summary>A worker asks to hold a workflow for <see cref="LeaseSeconds"/>. <see cref="LockId"/> is the worker's own id for this hold.</summary>
public sealed record ClaimWorkflowCommand(string LockId, int LeaseSeconds);

/// <summary>
/// How a claim came out (<see cref="WorkflowClaimOutcomes"/>). <see cref="Workflow"/> is set only when it was claimed;
/// <see cref="LockedUntil"/> only when another worker holds it.
/// </summary>
public sealed record WorkflowClaim(string Outcome, RepurposeWorkflow? Workflow, DateTimeOffset? LockedUntil, string Status);

/// <summary>A worker extends its hold. Refused with lock_lost when the hold is no longer its own.</summary>
public sealed record RenewWorkflowLockCommand(string LockId, int LeaseSeconds);

/// <summary>When the worker's hold now lapses.</summary>
public sealed record WorkflowLease(DateTimeOffset LockedUntil);

/// <summary>
/// The end of one step, written once: the workflow moves from <see cref="FromStep"/> to the later <see cref="ToStep"/> and keeps
/// its worker's hold, renewed for <see cref="LeaseSeconds"/>. An output left null keeps what is stored.
/// </summary>
public sealed record AdvanceWorkflowCommand(
    string LockId,
    string FromStep,
    string ToStep,
    int LeaseSeconds,
    JsonElement? ContentBrief,
    JsonElement? EditorialOutputs,
    JsonElement? VideoOutputs,
    JsonElement? QaReport,
    IReadOnlyList<Guid>? DerivedMediaIds);

/// <summary>
/// The worker has handed <see cref="Step"/> to the media server and releases the workflow until the server reports. Outputs given
/// are written with the release, as an advance writes them (null keeps what is stored): a QA revision whose Shorts are cut again
/// keeps its revised pieces and its report while it waits.
/// </summary>
public sealed record WaitForVpsCommand(
    string LockId,
    string Step,
    JsonElement? EditorialOutputs = null,
    JsonElement? VideoOutputs = null,
    JsonElement? QaReport = null);

/// <summary>The worker is stopping (a deploy) and gives the workflow back, so the next worker claims it at once.</summary>
public sealed record ReleaseWorkflowCommand(string LockId);

/// <summary>The workflow failed at <see cref="FailureStep"/>. Its open step logs are closed as failed with it.</summary>
public sealed record FailWorkflowCommand(string LockId, string FailureStep, string Error);

/// <summary>
/// The media server finished <see cref="FromStep"/>: the workflow is queued again at <see cref="ToStep"/> (the planner, when the Shorts
/// a QA revision changed were cut again), and the step's open log, <see cref="StepLogId"/>, is closed with the server's output. Derived
/// media ids given replace the stored ones: a re-cut's clips replace the first cut's, which nothing then uses.
/// </summary>
public sealed record ResumeAfterVpsCommand(
    string FromStep,
    string ToStep,
    Guid StepLogId,
    JsonElement Output,
    int? DurationMs,
    IReadOnlyList<Guid>? DerivedMediaIds);

/// <summary>The media server could not finish <see cref="Step"/>: the workflow fails there and the step's open log is closed as failed.</summary>
public sealed record FailAfterVpsCommand(string Step, Guid StepLogId, string Error);

/// <summary>
/// The last step: the drafts are written and the workflow is completed, in one transaction, so a workflow is never completed without
/// its drafts nor its drafts written twice.
/// </summary>
public sealed record CompleteWorkflowCommand(string LockId, IReadOnlyList<NewHeldPost> Posts);

/// <summary>One draft the planner step writes. Its tenant and workflow are the workflow's own.</summary>
public sealed record NewHeldPost(
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? CarouselSlides,
    JsonElement? Hashtags = null);

// ----- Step logs -----

/// <summary>
/// One agent's (or the judge's) run within a step: what it was given, what it returned, the model and tokens, and every tool call.
/// <see cref="Seq"/> orders the logs and lets a page that missed events read only the logs after the last one it saw.
/// </summary>
public sealed record WorkflowStepLog(
    Guid Id,
    long Seq,
    Guid WorkflowId,
    Guid TenantId,
    string Step,
    string AgentName,
    short AttemptNumber,
    string Status,
    JsonElement InputPayload,
    JsonElement? OutputPayload,
    string? QaCritique,
    JsonElement ToolCalls,
    string? ModelUsed,
    int? PromptTokens,
    int? CompletionTokens,
    int? DurationMs,
    string? ErrorDetails,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt);

/// <summary>A worker starts a log while it holds the workflow. Attempt 2 is a QA revision, with the QA agent's instructions as the critique.</summary>
public sealed record StartStepLogCommand(
    string LockId,
    string Step,
    string AgentName,
    short AttemptNumber,
    JsonElement InputPayload,
    string? QaCritique,
    string? ModelUsed);

/// <summary>
/// A worker finishes a log it started, while it still holds the workflow. <see cref="ToolCalls"/> is a JSON array; a failed log
/// carries its error.
/// </summary>
public sealed record FinishStepLogCommand(
    string LockId,
    string Status,
    JsonElement? OutputPayload,
    JsonElement ToolCalls,
    string? ModelUsed,
    int? PromptTokens,
    int? CompletionTokens,
    int? DurationMs,
    string? ErrorDetails);

// ----- Held posts -----

/// <summary>A draft in the planner, or a post on its way to or at a network.</summary>
public sealed record HeldPost(
    Guid Id,
    Guid TenantId,
    Guid? WorkflowId,
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? CarouselSlides,
    JsonElement? Hashtags,
    string Status,
    DateTimeOffset? ScheduledFor,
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
    bool? YouTubeAlteredContent = null);

/// <summary>A person's edit of a draft. Only a draft is edited; the slides are given only for a carousel.</summary>
public sealed record UpdateHeldPostDraftCommand(string? Title, string BodyText, JsonElement? CarouselSlides, JsonElement? Hashtags = null);

/// <summary>
/// A draft, a scheduled post or a failed one given its account and time. A post already scheduled is moved, and any preparation is
/// undone; a failed one is scheduled again with its failure cleared. A YouTube Short carries <see cref="YouTube"/>, its three answers;
/// any other post carries none.
/// </summary>
public sealed record ScheduleHeldPostCommand(Guid AccountId, DateTimeOffset ScheduledFor, YouTubeSettings? YouTube = null);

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
public sealed record SenderHeldPost(
    Guid Id,
    Guid TenantId,
    string Status,
    string Platform,
    string PostType,
    DateTimeOffset ScheduledFor,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? ClaimedUntil);

/// <summary>
/// A sender takes a scheduled post to send it, holding it for <see cref="ClaimSeconds"/>. Only the post still scheduled for
/// <see cref="ScheduledFor"/> is taken, so a timer armed before a reschedule takes nothing.
/// </summary>
public sealed record ClaimHeldPostCommand(string ClaimId, DateTimeOffset ScheduledFor, int ClaimSeconds);

/// <summary>A scheduled post read for preparing, only while it is still scheduled for <see cref="ScheduledFor"/>.</summary>
public sealed record ReadScheduledHeldPostCommand(DateTimeOffset ScheduledFor);

/// <summary>A sender keeps its hold on a post it is still sending.</summary>
public sealed record RenewHeldPostClaimCommand(string ClaimId, int ClaimSeconds);

/// <summary>A post and its account's tokens (ciphertext), as the sender needs them.</summary>
public sealed record HeldPostForSending(HeldPost Post, SocialAccountTokens Account);

/// <summary>Meta has been asked to prepare a scheduled Reel: its id, kept so a restart never asks again.</summary>
public sealed record PrepareHeldPostCommand(DateTimeOffset ScheduledFor, string PlatformMediaId);

/// <summary>
/// The sender's outcome: <c>published</c>, with the platform's id for the post, or <c>failed</c>, with why. Only the sender holding
/// the post writes it.
/// </summary>
public sealed record FinishHeldPostCommand(string ClaimId, string Status, string? PlatformPostId, string? Error);

/// <summary>Posts whose sender's hold lapsed are failed with <see cref="Error"/>: they may have been sent, and are never sent again.</summary>
public sealed record FailStaleHeldPostsCommand(string Error);

// ----- Connected accounts -----

/// <summary>One of a tenant's connected accounts, as the screens see it: never its tokens.</summary>
public sealed record SocialAccount(
    Guid Id,
    Guid TenantId,
    string Platform,
    string PlatformAccountId,
    string DisplayName,
    bool CanRenew,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt,
    string Status,
    string? StatusReason,
    DateTimeOffset ConnectedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// An account's tokens, as ciphertext GeekAPI wrote and alone can read. <see cref="UpdatedAt"/> is what a renewal compares against,
/// so two renewals never both write.
/// </summary>
public sealed record SocialAccountTokens(
    Guid Id,
    Guid TenantId,
    string Platform,
    string PlatformAccountId,
    string DisplayName,
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt,
    string Status,
    string? StatusReason,
    DateTimeOffset ConnectedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// An account as a connect leaves it: new, or the tenant's own connected again (its tokens replaced, its problem cleared). The
/// tokens are ciphertext.
/// </summary>
public sealed record ConnectSocialAccountCommand(
    string Platform,
    string PlatformAccountId,
    string DisplayName,
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt);

/// <summary>
/// Renewed tokens (ciphertext), written only if the account is unchanged since <see cref="ReadAt"/> (its <c>UpdatedAt</c> when they
/// were read). A refresh token left null keeps the one stored.
/// </summary>
public sealed record RenewSocialAccountCommand(
    DateTimeOffset ReadAt,
    string AccessToken,
    string? RefreshToken,
    DateTimeOffset? AccessExpiresAt,
    DateTimeOffset? RefreshExpiresAt);

/// <summary>Why an account must be connected again: a renewal the platform refused, or a token it no longer takes.</summary>
public sealed record SocialAccountProblemCommand(string Reason);

/// <summary>A disconnected account, and its scheduled posts moved back to draft with it.</summary>
public sealed record DisconnectedSocialAccount(Guid AccountId, IReadOnlyList<Guid> UnscheduledPostIds);

/// <summary>
/// The accounts a sign-in offered, held while the person chooses which to connect: GeekAPI's sealed offer (ciphertext only GeekAPI
/// opens, the accounts' tokens inside it), the platform it was offered for, and when the choice lapses. The browser is given only
/// <see cref="Id"/>.
/// </summary>
public sealed record HeldConnectChoice(Guid Id, Guid TenantId, string Platform, string SealedOffers, DateTimeOffset ExpiresAt, DateTimeOffset CreatedAt);

/// <summary>A sign-in's sealed offer to hold until <see cref="ExpiresAt"/>, at most an hour away.</summary>
public sealed record HoldConnectChoiceCommand(string Platform, string SealedOffers, DateTimeOffset ExpiresAt);

// ----- Media -----

/// <summary>Whether a media file is still needed: by a workflow that has not finished, or by a post that has not been published.</summary>
public sealed record MediaReference(Guid MediaId, bool Referenced);

// ----- CTA library -----

/// <summary>One of a tenant's calls to action, an assessment being one: what a long-form article may link to.</summary>
public sealed record RepurposingCta(
    Guid Id,
    Guid TenantId,
    string Label,
    string Purpose,
    string TargetUrl,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A CTA as the tenant writes it, whole, for a new one or in place of an existing one.</summary>
public sealed record SaveRepurposingCtaCommand(string Label, string Purpose, string TargetUrl, bool IsActive);
