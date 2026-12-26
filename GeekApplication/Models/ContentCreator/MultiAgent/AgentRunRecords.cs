using System.Text.Json;

namespace GeekApplication.Models.ContentCreator.MultiAgent;

// ----- Runs -----

/// <summary>
/// One run of a multi-agent method (<see cref="AgentRunMethods"/>). The four outputs are the agents' structured results, stored as
/// JSON: GeekRepository keeps them as given and never reads inside them, because their shapes (the article is a ContentDocument) belong
/// to GeekAPI. <see cref="Pieces"/> is what the run was asked to make and where it goes (a JSON object GeekAPI wrote at the start); null
/// is a run made before the choice existed, which makes what its source fixed.
/// </summary>
public sealed record AgentRun(
    Guid Id,
    Guid WorkspaceId,
    string Method,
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
    DateTimeOffset? CompletedAt,
    JsonElement? Pieces = null);

/// <summary>
/// A new run of <see cref="Method"/>. Exactly the source its type names is given: a project id for rag_project, a media id for video,
/// text for text. The first step is set from the type, never taken from the caller. <see cref="Pieces"/> is a JSON object GeekAPI checked
/// before it sent it; GeekRepository stores it as given.
/// </summary>
public sealed record CreateAgentRunCommand(
    string Method,
    string SourceType,
    Guid? RagProjectId,
    string? RagAngle,
    Guid? SourceMediaId,
    string? SourceText,
    string? SourceTitle,
    Guid? RagPageId = null,
    JsonElement? Pieces = null);

/// <summary>A run a worker should look at after a start: one to claim now, or one held by a lease that lapses at <see cref="LockedUntil"/>.</summary>
public sealed record RecoverableAgentRun(Guid Id, Guid WorkspaceId, string Status, string CurrentStep, DateTimeOffset? LockedUntil);

/// <summary>
/// A run waiting for the media server, at <see cref="Step"/>, unchanged since <see cref="Since"/> (its row's last write: the release
/// that began the wait).
/// </summary>
public sealed record VpsWait(Guid Id, Guid WorkspaceId, string Step, DateTimeOffset Since);

/// <summary>
/// The watchdog's failure of a wait that went on too long. It fails the run only while it is still waiting at <see cref="Step"/> and
/// its row is unchanged since <see cref="Since"/>, so a report that arrived first always wins. <see cref="Error"/> says why.
/// </summary>
public sealed record ExpireVpsWaitCommand(string Step, DateTimeOffset Since, string Error);

/// <summary>A worker asks to hold a run for <see cref="LeaseSeconds"/>. <see cref="LockId"/> is the worker's own id for this hold.</summary>
public sealed record ClaimAgentRunCommand(string LockId, int LeaseSeconds);

/// <summary>
/// How a claim came out (<see cref="AgentRunClaimOutcomes"/>). <see cref="Run"/> is set only when it was claimed;
/// <see cref="LockedUntil"/> only when another worker holds it.
/// </summary>
public sealed record AgentRunClaim(string Outcome, AgentRun? Run, DateTimeOffset? LockedUntil, string Status);

/// <summary>
/// The end of one step, written once: the run moves from <see cref="FromStep"/> to the later <see cref="ToStep"/> and keeps its
/// worker's hold, set to <see cref="LeaseSeconds"/> from now. An output left null keeps what is stored.
/// </summary>
public sealed record AdvanceAgentRunCommand(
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
/// The worker has handed <see cref="Step"/> to the media server and releases the run until the server reports. Outputs given are
/// written with the release, as an advance writes them (null keeps what is stored): a QA revision whose Shorts are cut again keeps its
/// revised pieces and its report while it waits.
/// </summary>
public sealed record WaitForVpsCommand(
    string LockId,
    string Step,
    JsonElement? EditorialOutputs = null,
    JsonElement? VideoOutputs = null,
    JsonElement? QaReport = null);

/// <summary>The worker is stopping (a deploy) and gives the run back, so the next worker claims it at once.</summary>
public sealed record ReleaseAgentRunCommand(string LockId);

/// <summary>The run failed at <see cref="FailureStep"/>. Its open steps are closed as failed with it.</summary>
public sealed record FailAgentRunCommand(string LockId, string FailureStep, string Error);

/// <summary>
/// The media server finished <see cref="FromStep"/>: the run is queued again at <see cref="ToStep"/> (the planner, when the Shorts a QA
/// revision changed were cut again), and the step's open record, <see cref="StepLogId"/>, is closed with the server's output. Derived
/// media ids given replace the stored ones: a re-cut's clips replace the first cut's, which nothing then uses.
/// </summary>
public sealed record ResumeAfterVpsCommand(
    string FromStep,
    string ToStep,
    Guid StepLogId,
    JsonElement Output,
    int? DurationMs,
    IReadOnlyList<Guid>? DerivedMediaIds);

/// <summary>The media server could not finish <see cref="Step"/>: the run fails there and the step's open record is closed as failed.</summary>
public sealed record FailAfterVpsCommand(string Step, Guid StepLogId, string Error);

/// <summary>
/// The last step: the drafts are written and the run is completed, in one transaction, so a run is never completed without its drafts
/// nor its drafts written twice.
/// </summary>
public sealed record CompleteAgentRunCommand(string LockId, IReadOnlyList<NewAgentRunDraft> Drafts);

/// <summary>
/// One draft the last step writes. Its workspace, run and method are the run's own. <see cref="LinkUrl"/> is the one link code set on it
/// (<see cref="GeekApplication.Models.Publishing.PostLinks"/>), kept apart from its words.
/// </summary>
public sealed record NewAgentRunDraft(
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? CarouselSlides,
    JsonElement? Hashtags = null,
    string? LinkUrl = null,
    JsonElement? Graphic = null,
    Guid? PictureMediaId = null,
    IReadOnlyList<Guid>? SlideMediaIds = null);

// ----- Steps -----

/// <summary>
/// One agent's (or the judge's) run within a step: what it was given, what it returned, the model and tokens, and every tool call.
/// <see cref="Seq"/> orders them and lets a page that missed events read only those after the last one it saw.
/// </summary>
public sealed record AgentRunStep(
    Guid Id,
    long Seq,
    Guid RunId,
    Guid WorkspaceId,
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

/// <summary>A worker starts a step's record while it holds the run. Attempt 2 is a QA revision, with the QA agent's instructions as the critique.</summary>
public sealed record StartAgentRunStepCommand(
    string LockId,
    string Step,
    string AgentName,
    short AttemptNumber,
    JsonElement InputPayload,
    string? QaCritique,
    string? ModelUsed);

/// <summary>
/// A worker finishes a step's record it started, while it still holds the run. <see cref="ToolCalls"/> is a JSON array; a failed record
/// carries its error.
/// </summary>
public sealed record FinishAgentRunStepCommand(
    string LockId,
    string Status,
    JsonElement? OutputPayload,
    JsonElement ToolCalls,
    string? ModelUsed,
    int? PromptTokens,
    int? CompletionTokens,
    int? DurationMs,
    string? ErrorDetails);

// ----- Drafts -----

/// <summary>
/// A piece a run wrote, kept by Content Creator. Publishing schedules a post from it by copying it, so an edit here never changes a post
/// already scheduled. <see cref="RunId"/> is null only for a draft whose run no longer exists. <see cref="LinkUrl"/> is the link code set
/// when the run wrote it, kept apart from the words as the tags are; no edit changes it. A graphic names its drawn file in
/// <see cref="MediaId"/>.
/// An Ad's draft also keeps what it is made of, <see cref="Graphic"/> (its words, shape and link) and <see cref="PictureMediaId"/> (its
/// picture), so it is drawn again to the rules of the account it is posted to (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a,
/// Phase E). Null on every other draft and on Ads drafted before that.
/// <see cref="RunId"/> is also null on a daily post (<see cref="AgentRunDraftMethods.DailyPost"/>), which no run writes: it carries the
/// day it is planned for (<see cref="PlannedFor"/>) and its kind (<see cref="PostKind"/>), and waits for the person's approval
/// (<see cref="ReviewState"/>, <see cref="DraftReviewStates"/>). Every other draft has no day and no kind, and reads approved.
/// <see cref="WrittenFor"/> is the day a daily or campaign draft was written for (migration 0135), set when it is written and never
/// changed by a move: writing or drawing that day again finds the draft by it, wherever it was moved to. Null on every other draft, and
/// on a campaign draft whose day could not be told when 0135 ran.
/// </summary>
public sealed record AgentRunDraft(
    Guid Id,
    Guid WorkspaceId,
    Guid? RunId,
    string Method,
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? CarouselSlides,
    JsonElement? Hashtags,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? LinkUrl = null,
    JsonElement? Graphic = null,
    Guid? PictureMediaId = null,
    string ReviewState = DraftReviewStates.Approved,
    DateTimeOffset? ReviewedAt = null,
    DateOnly? PlannedFor = null,
    string? PostKind = null,
    string? Campaign = null,
    string? Variant = null,
    string? Callout = null,
    string? Tool = null,
    string? UseCase = null,
    DateTimeOffset? PlannedAt = null,
    string? PublishState = null,
    DateTimeOffset? PublishAt = null,
    Guid? PostId = null,
    string? PublishNote = null,
    DateOnly? WrittenFor = null,
    JsonElement? ValidationReport = null,
    string? ValidationContentHash = null,
    JsonElement? CarouselSpecJson = null,
    JsonElement? RenderPreflightJson = null,
    Guid? SourceVideoProjectId = null,
    bool AwaitingYouTubeUrl = false,
    IReadOnlyList<Guid>? SlideMediaIds = null);

/// <summary>
/// A person's edit of a draft. The slides are given only for a carousel, the hashtags only for a LinkedIn post.
/// <see cref="PdfMediaId"/> is set by GeekAPI alone, never taken from the person: the PDF it drew from the edited slides and put on the
/// media server, recorded and not yet stored. The draft names it, and it is marked stored, in the one write.
/// When an approved draft is edited, GeekRepository atomically stores <see cref="ValidationReport"/> and
/// <see cref="ValidationContentHash"/>, reverts review_state to waiting, appends an approval_events row, and deletes any linked
/// un-sent scheduled posts.
/// </summary>
public sealed record UpdateDraftCommand(
    string? Title,
    string BodyText,
    JsonElement? CarouselSlides,
    JsonElement? Hashtags = null,
    Guid? PdfMediaId = null,
    JsonElement? ValidationReport = null,
    string? ValidationContentHash = null,
    Guid? ActorUserId = null,
    string? ActorLabel = null,
    JsonElement? CarouselSpecJson = null,
    JsonElement? RenderPreflightJson = null,
    Guid? SourceVideoProjectId = null,
    bool AwaitingYouTubeUrl = false);

/// <summary>
/// A standalone <c>repurpose</c> draft written directly from a Geek-Video project (no AI agent run): either the 16:9 YouTube
/// long-form draft or a derived 9:16 Short draft across social platforms.
/// </summary>
public sealed record CreateStandaloneDraftCommand(
    string Platform,
    string PostType,
    string? Title,
    string BodyText,
    Guid? MediaId,
    JsonElement? Hashtags = null,
    string? LinkUrl = null,
    JsonElement? Graphic = null,
    Guid? PictureMediaId = null,
    string ReviewState = DraftReviewStates.Approved,
    JsonElement? ValidationReport = null,
    string? ValidationContentHash = null,
    JsonElement? RenderPreflightJson = null,
    Guid? SourceVideoProjectId = null,
    bool AwaitingYouTubeUrl = false,
    IReadOnlyList<Guid>? SlideMediaIds = null);

/// <summary>
/// Resolves a dependent video Short draft's <c>awaiting_youtube_url</c> state once its source video project has published to YouTube,
/// updating its platform-specific URL fields and recomputing its validation hash without invalidating approval.
/// </summary>
public sealed record ResolveDraftYouTubeUrlCommand(
    string? BodyText = null,
    string? LinkUrl = null,
    JsonElement? RenderPreflightJson = null,
    JsonElement? ValidationReport = null,
    string? ValidationContentHash = null,
    bool AwaitingYouTubeUrl = false);

// ----- CTA library -----

/// <summary>One of a workspace's calls to action, an assessment being one: what a long-form article may link to.</summary>
public sealed record Cta(
    Guid Id,
    Guid WorkspaceId,
    string Label,
    string Purpose,
    string TargetUrl,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A CTA as the workspace writes it, whole, for a new one or in place of an existing one.</summary>
public sealed record SaveCtaCommand(string Label, string Purpose, string TargetUrl, bool IsActive);

// ----- A project's mark -----

/// <summary>
/// The mark a project's graphics carry when its site has no logo of its own here: a wordmark of the business's name, made once by the
/// Image Generator from <see cref="Prompt"/> and reused for every later graphic of the project. <see cref="Image"/> is the picture's
/// bytes as the Image Generator answered them, of <see cref="ContentType"/>.
/// </summary>
public sealed record ProjectMark(
    Guid ProjectId,
    Guid WorkspaceId,
    byte[] Image,
    string ContentType,
    string Prompt,
    DateTimeOffset MadeAt);

/// <summary>A mark just made for a project, to keep. The first one kept is the project's; a second save answers that one.</summary>
public sealed record SaveProjectMarkCommand(byte[] Image, string ContentType, string Prompt);

/// <summary>A project mark's limits, the columns' own.</summary>
public static class ProjectMarkLimits
{
    /// <summary>The most bytes a mark is: a wordmark from the Image Generator is a few hundred kilobytes.</summary>
    public const int MaxImageBytes = 4 * 1024 * 1024;
    public const int MaxContentTypeCharacters = 127;
    public const int MaxPromptCharacters = 4000;

    /// <summary>The picture types a mark is kept in: the Image Generator's WebP, or a PNG or JPEG.</summary>
    public static readonly IReadOnlyList<string> ContentTypes = ["image/webp", "image/png", "image/jpeg"];

    /// <summary>Why <paramref name="command"/> cannot be kept as a mark, or null when it can.</summary>
    public static string? Problem(SaveProjectMarkCommand? command)
    {
        if (command is null) return "A mark is required.";
        if (command.Image is null || command.Image.Length == 0) return "A mark's picture is required.";
        if (command.Image.Length > MaxImageBytes) return $"A mark's picture is at most {MaxImageBytes:N0} bytes.";
        if (!ContentTypes.Contains(command.ContentType)) return $"A mark's picture is one of {string.Join(", ", ContentTypes)}.";
        if (string.IsNullOrWhiteSpace(command.Prompt)) return "A mark keeps the prompt it was made from.";
        if (command.Prompt.Length > MaxPromptCharacters) return $"A mark's prompt is at most {MaxPromptCharacters} characters.";
        if (command.Prompt.Contains('\0')) return "A mark's prompt cannot hold a NUL character.";
        return null;
    }
}
