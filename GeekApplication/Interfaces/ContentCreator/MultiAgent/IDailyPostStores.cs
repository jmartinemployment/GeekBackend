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
    /// Saves one day's daily drafts in one transaction: each is inserted, or replaces the draft already saved for that day and place,
    /// and waits for approval. Each graphic must be one GeekAPI drew and recorded not yet stored; it is marked stored in the same write,
    /// and a graphic that is not is a conflict with nothing written.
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
    /// Saves one day of a test campaign in one transaction (migration 0131): each draft is inserted, or replaces the draft already saved
    /// for its campaign, slot and place, and waits for approval. Each graphic is marked stored in the same write, as a daily draft's is.
    /// </summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> SaveCampaignAsync(Guid workspaceId, SaveCampaignDraftsCommand command, CancellationToken ct = default);

    /// <summary>
    /// The person approves every daily and campaign draft waiting for approval and planned for a day in the range, in one write, and
    /// is answered the drafts approved. A draft in any other state is left as it is. Nothing is scheduled or published by it.
    /// </summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> ApproveRangeAsync(Guid workspaceId, ApproveDraftsCommand command, CancellationToken ct = default);

    /// <summary>
    /// Moves a daily or campaign draft to another time, in one transaction with the draft locked (the Planner's calendar): its day and its
    /// instant change. Refused, with nothing written, for a draft being rewritten or stopped, one being scheduled, one missed, one whose
    /// post is being sent, was sent or failed, a time that has passed, and a slot the draft's own unique key says is another draft's (a
    /// daily draft: its place on that day; a campaign draft: its campaign, place and instant). A scheduled draft's post is moved to the
    /// same instant in the same write, so it is never left at its old time; one whose post is gone, and an approved one waiting or refused,
    /// comes back waiting for its account at the new time, to be scheduled again by approving's own pass.
    /// </summary>
    Task<Result<RescheduledDraft>> RescheduleAsync(Guid workspaceId, Guid draftId, RescheduleDraftCommand command, CancellationToken ct = default);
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
    /// <summary>Every approved daily or campaign draft, in every workspace, not yet scheduled, missed or refused (its state null, waiting or scheduling).</summary>
    Task<Result<IReadOnlyList<AgentRunDraft>>> ListUnsettledAsync(CancellationToken ct = default);

    /// <summary>
    /// Takes an approved daily or campaign draft to be scheduled: its state becomes scheduling when it was null or waiting for an account.
    /// A draft in any other state, or not approved, is a conflict: another caller has it, or it is settled.
    /// </summary>
    Task<Result<AgentRunDraft>> ClaimPublishAsync(Guid draftId, CancellationToken ct = default);

    /// <summary>Ends the scheduling of a draft taken by <see cref="ClaimPublishAsync"/>. A draft not being scheduled is a conflict.</summary>
    Task<Result<AgentRunDraft>> FinishPublishAsync(Guid draftId, FinishDraftPublishCommand command, CancellationToken ct = default);
}
