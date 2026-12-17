using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.ContentCreator.MultiAgent;

/// <summary>
/// The daily drafts in content_creator.agent_run_drafts (<see cref="AgentRunDraftMethods.DailyPost"/>), and the person's approval of a
/// draft. Kept apart from <see cref="IAgentRunDraftStore"/>, whose drafts only a run writes.
/// </summary>
public interface IDailyDraftStore
{
    /// <summary>
    /// Saves one day's daily drafts in one transaction: each replaces the draft already written for that day and place wherever it was
    /// moved (its time kept), or is inserted on that day, and waits for approval. A place of that day held by a draft written for another
    /// day and moved there is left to it: nothing is saved for it, and its draft is not among those answered. Each graphic saved must be
    /// one GeekAPI drew and recorded not yet stored; it is marked stored in the same write, and a graphic that is not is a conflict with
    /// nothing written.
    /// </summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> SaveDailyAsync(Guid workspaceId, SaveDailyDraftsCommand command, CancellationToken ct = default);

    /// <summary>
    /// The person approves a draft: it reads approved from now. A draft already approved is answered as it is; one being rewritten or
    /// stopped is a conflict. Nothing is scheduled or published by it.
    /// </summary>
    Task<Result<AgentRunDraft>> ApproveAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default);

    /// <summary>
    /// Changes a daily draft's caption and nothing else, while it waits for approval: its headline, its graphic and its state are kept. A
    /// draft that is not a daily post, or not waiting, is a conflict with nothing written.
    /// </summary>
    Task<Result<AgentRunDraft>> UpdateCaptionAsync(Guid workspaceId, Guid draftId, DailyCaptionCommand command, CancellationToken ct = default);

    /// <summary>
    /// Saves one day of a test campaign in one transaction (migration 0131): each draft replaces the draft already written for its
    /// campaign, day, place and variant wherever it was moved (its time kept; migration 0135), or is inserted at its slot, and waits for
    /// approval. A slot another draft of the campaign was moved onto is a conflict with nothing written. Each graphic is marked stored in
    /// the same write, as a daily draft's is.
    /// </summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> SaveCampaignAsync(Guid workspaceId, SaveCampaignDraftsCommand command, CancellationToken ct = default);

    /// <summary>
    /// The person approves every daily and campaign draft waiting for approval and planned for a day in the range, in one write, and
    /// is answered the drafts approved. A draft in any other state is left as it is. Nothing is scheduled or published by it.
    /// </summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> ApproveRangeAsync(Guid workspaceId, ApproveDraftsCommand command, CancellationToken ct = default);

    /// <summary>
    /// Moves a daily or campaign draft to another time, in one transaction with the draft and its post locked (the Planner's calendar):
    /// its day and its instant change, never the day it was written for. What happens to its review and its post is
    /// <see cref="RescheduleLimits.Decide"/>'s: a scheduled draft's post is moved to the same instant in the same write, so it is never left
    /// at its old time; a draft that never published and cannot where it stands (stopped, missed, refused, or its time passed) is revived,
    /// waiting for approval again, and a post of it that is still scheduled for a passed time, or ended unsent, is deleted in the same
    /// write. Refused, with nothing written, for a draft being rewritten or being scheduled, one whose post is being sent, was sent or
    /// failed in a way whose cause must be fixed, a time that has passed, and a slot the draft's own unique key says is another draft's (a
    /// daily draft: its place on that day; a campaign draft: its campaign, place and instant).
    /// </summary>
    Task<Result<RescheduledDraft>> RescheduleAsync(Guid workspaceId, Guid draftId, RescheduleDraftCommand command, CancellationToken ct = default);

    /// <summary>
    /// Changes a daily or campaign draft's words, and its graphic when GeekAPI drew it again, in one transaction with the draft and its
    /// post locked (<see cref="EditLimits"/>). Its time, its day, its review and its approval are kept. When it is scheduled, its post takes
    /// the same words and graphic in the same write, by a compare-and-set on the post's state, so it goes out as edited. Refused, with
    /// nothing written, for a draft changed since GeekAPI read it, one <see cref="EditLimits.DraftRefusal"/> refuses, and one whose post is
    /// being sent, was sent, failed or was prepared at its network. A new graphic is marked stored in the same write.
    /// </summary>
    Task<Result<EditedDraft>> EditAsync(Guid workspaceId, Guid draftId, EditDraftCommand command, CancellationToken ct = default);
}

/// <summary>
/// content_creator.daily_post_plans: what each workspace's daily posts are written from and when. Workspace calls read and write only
/// that workspace's plans; the worker's calls serve every workspace, as the run worker's do.
/// </summary>
public interface IDailyPostPlanStore
{
    /// <summary>The workspace's plans.</summary>
    Task<Result<IReadOnlyList<DailyPostPlan>>> ListAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>
    /// Saves the plan for its project and partner, made or written whole. A second plan turned on in one workspace is a conflict: one
    /// plan writes a workspace's day.
    /// </summary>
    Task<Result<DailyPostPlan>> SaveAsync(Guid workspaceId, SaveDailyPostPlanCommand command, CancellationToken ct = default);

    /// <summary>The plan's rotation: the day it starts and its partners in order (none when it has no rotation).</summary>
    Task<Result<DailyPostRotation>> GetRotationAsync(Guid workspaceId, Guid planId, CancellationToken ct = default);

    /// <summary>
    /// Saves the plan's rotation whole, in one write: its partners in the order given and the day it starts. Refused (a conflict) while
    /// the plan is writing a day. No partners take the rotation away, and the plan's own partner writes every day again.
    /// </summary>
    Task<Result<DailyPostRotation>> SaveRotationAsync(Guid workspaceId, Guid planId, SaveDailyPostRotationCommand command, CancellationToken ct = default);

    /// <summary>Every plan that is on, in every workspace, for the daily writing.</summary>
    Task<Result<IReadOnlyList<DailyPostPlan>>> ListEnabledAsync(CancellationToken ct = default);

    /// <summary>Starts writing a day (<see cref="StartDailyPostDayCommand"/>), or answers a conflict naming why it is not started.</summary>
    Task<Result<DailyPostPlan>> StartDayAsync(Guid planId, StartDailyPostDayCommand command, CancellationToken ct = default);

    /// <summary>Ends the day the plan is writing, ready or failed. A plan not running that day is a conflict.</summary>
    Task<Result<DailyPostPlan>> FinishDayAsync(Guid planId, FinishDailyPostDayCommand command, CancellationToken ct = default);

    /// <summary>
    /// Fails every day still running, with <paramref name="reason"/>: GeekAPI's start, when nothing can still be writing one. Answers
    /// how many.
    /// </summary>
    Task<Result<int>> FailInterruptedAsync(string reason, CancellationToken ct = default);
}

/// <summary>
/// The publishing of approved daily and campaign drafts (migration 0133), for GeekAPI's scheduling, which serves every workspace: the
/// drafts not settled, a draft taken to be scheduled by one compare-and-set, and how it ended.
/// </summary>
public interface IDraftPublishStore
{
    /// <summary>
    /// Every approved daily or campaign draft, in every workspace, GeekAPI still has to look at: its state null, waiting, refused or
    /// scheduling, or scheduled while the post it names is gone.
    /// </summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> ListUnsettledAsync(CancellationToken ct = default);

    /// <summary>
    /// Takes an approved daily or campaign draft to be scheduled: its state becomes scheduling when it was null, waiting for an account,
    /// or refused.
    /// A draft in any other state, or not approved, is a conflict: another caller has it, or it is settled.
    /// </summary>
    Task<Result<AgentRunDraft>> ClaimPublishAsync(Guid draftId, CancellationToken ct = default);

    /// <summary>
    /// Settles an approved draft scheduled while the post it names is gone as not scheduled (state and post null), with a plain note that
    /// says when a post of it was published, if one was. It is never scheduled again by this, and no post is made, sent or deleted. A
    /// draft in any other state is a conflict.
    /// </summary>
    Task<Result<AgentRunDraft>> SettlePostGoneAsync(Guid draftId, CancellationToken ct = default);

    /// <summary>Ends the scheduling of a draft taken by <see cref="ClaimPublishAsync"/>. A draft not being scheduled is a conflict.</summary>
    Task<Result<AgentRunDraft>> FinishPublishAsync(Guid draftId, FinishDraftPublishCommand command, CancellationToken ct = default);
}
