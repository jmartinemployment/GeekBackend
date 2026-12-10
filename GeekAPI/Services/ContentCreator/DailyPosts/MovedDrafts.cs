using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// A daily or campaign draft moved to another time on the Planner's calendar (Jeff, 10 Dec 2026: "can you make the calendar drag and
/// drop", then "Can we change the Calendar to allow edits and drag and drop scheduling?" and "Can we enable Drag and Drop of prior day or
/// expired jobs."). Any whole minute ahead; a campaign draft to any time no other draft of its campaign holds for its place, a daily draft
/// to any day whose place it does not find taken. GeekRepository moves the draft, and its post when it is scheduled, in one write with both
/// locked (<see cref="IDailyDraftStore.RescheduleAsync"/>, by <see cref="RescheduleLimits.Decide"/>): the post keeps its id, its account
/// and its copy, and only its time changes. The sender takes a post only at the time it reads (<see cref="PostSendWork"/>), so a timer
/// armed for the old time takes nothing, and the post goes out once, at the new time. A draft that never published and cannot where it
/// stands (stopped, missed, refused, or its time passed) is revived: it comes back waiting for approval at its new time, never approved or
/// scheduled by the move, and a post of it that could still go out is deleted in the same write, so nothing posts twice. Then here: a
/// moved post's timers are armed for its new time and it is announced, a deleted one is forgotten and announced gone, the draft is
/// announced, and an approved draft that is not scheduled (waiting for its account, or its post gone) is scheduled again for its new time
/// by approving's own pass (<see cref="ApprovedDrafts"/>), which can never make a second post (one post under way per draft and account).
/// </summary>
public sealed partial class MovedDrafts(
    IAgentRunDraftStore drafts,
    IDailyDraftStore daily,
    IDailyPostPlanStore plans,
    IPostStore posts,
    ISocialAccountStore accounts,
    IPublishSchedule publishing,
    IPublishingNotifier postNotifier,
    IAgentRunNotifier notifier,
    ApprovedDrafts approvedDrafts,
    TimeProvider clock,
    ILogger<MovedDrafts> logger)
{
    /// <summary>Moves the draft to <paramref name="plannedAt"/> and answers it as it then stands, or why it was not moved.</summary>
    public async Task<Result<AgentRunDraft>> MoveAsync(Guid workspaceId, Guid draftId, DateTimeOffset plannedAt, CancellationToken ct)
    {
        plannedAt = plannedAt.ToUniversalTime();
        if (plannedAt - clock.GetUtcNow() < ApprovedDrafts.MinLead)
            return Refused($"{ApprovedDrafts.Words(plannedAt)} has passed or is less than a minute away. A draft is moved to a time still ahead.",
                StoreFailureCodes.InvalidRequest);
        if (RescheduleLimits.MinuteProblem(plannedAt) is { } minute) return Refused(minute, StoreFailureCodes.InvalidRequest);

        var read = await drafts.GetAsync(workspaceId, draftId, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return Refused(read.Error, read.ErrorCode);
        var draft = read.Value!;
        if (!AgentRunDraftMethods.Planned.Contains(draft.Method))
            return Refused("Only a daily or a campaign draft is moved on the calendar.", StoreFailureCodes.InvalidRequest);
        if (draft.PlannedAt == plannedAt) return Result<AgentRunDraft>.Success(draft);

        var day = RescheduleLimits.DayOf(plannedAt);
        if (draft.Method == AgentRunDraftMethods.DailyPost && draft.PlannedFor != day
            && await BeingWrittenAsync(workspaceId, day, ct).ConfigureAwait(false) is { } writing)
            return Refused(writing, StoreFailureCodes.Conflict);

        var note = await MovedPostNoteAsync(workspaceId, draft, plannedAt, ct).ConfigureAwait(false);
        var moved = await daily.RescheduleAsync(workspaceId, draftId, new RescheduleDraftCommand(plannedAt, day, note), ct).ConfigureAwait(false);
        if (!moved.IsSuccess) return Refused(moved.Error, moved.ErrorCode);
        var after = moved.Value!.Draft;

        if (moved.Value.MovedPost is { } post)
        {
            // Watching the post again moves its timers on this instance; another instance's old timer finds the time changed and takes nothing.
            publishing.Watch(PublishSchedule.SenderOf(post));
            await postNotifier.PostUpdatedAsync(workspaceId, post.Id, post.Status, CancellationToken.None).ConfigureAwait(false);
        }

        if (moved.Value.RemovedPostId is { } removed)
        {
            // The revived draft's post was deleted with the move: its timers are dropped here, and another instance's find it gone.
            publishing.Forget(removed);
            await postNotifier.PostRemovedAsync(workspaceId, removed, CancellationToken.None).ConfigureAwait(false);
        }

        await notifier.DraftUpdatedAsync(workspaceId, draftId, CancellationToken.None).ConfigureAwait(false);
        var revived = after.ReviewState == DraftReviewStates.Waiting && draft.ReviewState != DraftReviewStates.Waiting;
        LogMoved(draftId, draft.Platform, draft.PlannedAt, plannedAt, moved.Value.MovedPost?.Id, revived, moved.Value.RemovedPostId);

        // Only a draft Jeff approved and that is still approved: a revived draft waits for his approval and is never scheduled here.
        if (after.ReviewState == DraftReviewStates.Approved && after.PublishState == DraftPublishStates.WaitingAccount)
            after = (await approvedDrafts.ScheduleAsync(workspaceId, [after], ct).ConfigureAwait(false))[0];
        return Result<AgentRunDraft>.Success(after);
    }

    /// <summary>
    /// Why a daily draft is not moved to another <paramref name="day"/> now: a daily plan is writing that day at this moment, and its save
    /// would meet the draft half way. A day the plan has still to write is no reason: its writing leaves a place a moved draft holds to it
    /// (<see cref="IDailyDraftStore.SaveDailyAsync"/>). Null when no plan is writing it. A plan that cannot be read refuses the move:
    /// whether the day is being written is then not known.
    /// </summary>
    internal async Task<string?> BeingWrittenAsync(Guid workspaceId, DateOnly day, CancellationToken ct)
    {
        var listed = await plans.ListAsync(workspaceId, ct).ConfigureAwait(false);
        var date = Day(day);
        if (!listed.IsSuccess)
            return $"The daily plan could not be read ({listed.Error}), so whether {date} is being written right now is not known, and the draft was not moved there.";
        return listed.Value!.Any(p => p.LastState == DailyPostPlanStates.Running && p.LastDay == day)
            ? $"{date}'s daily posts are being written right now, so this one was not moved there. Move it again once they are written."
            : null;
    }

    /// <summary>
    /// The note a scheduled draft carries once its post is moved, worded as approving words it ("Scheduled on {account} for {time}."), or
    /// null when it is not scheduled. Read before the move from its post and the post's account; GeekRepository writes it only when it
    /// moves that same post, so it never names an account the post does not go through.
    /// </summary>
    internal async Task<string?> MovedPostNoteAsync(Guid workspaceId, AgentRunDraft draft, DateTimeOffset at, CancellationToken ct)
    {
        if (draft.PublishState != DraftPublishStates.Scheduled || draft.PostId is not { } postId) return null;
        var post = await posts.GetAsync(workspaceId, postId, ct).ConfigureAwait(false);
        if (!post.IsSuccess || post.Value!.AccountId is not { } accountId) return $"Scheduled for {ApprovedDrafts.Words(at)}.";
        var listed = await accounts.ListAsync(workspaceId, ct).ConfigureAwait(false);
        var account = listed.IsSuccess ? listed.Value!.FirstOrDefault(a => a.Id == accountId) : null;
        return account is null
            ? $"Scheduled for {ApprovedDrafts.Words(at)}."
            : $"Scheduled on {account.DisplayName} for {ApprovedDrafts.Words(at)}.";
    }

    private static string Day(DateOnly day) => day.ToString("dddd d MMMM", System.Globalization.CultureInfo.InvariantCulture);

    private static Result<AgentRunDraft> Refused(string? error, string? code) => Result<AgentRunDraft>.Failure(
        string.IsNullOrWhiteSpace(error) ? "The draft could not be moved, and nothing said why." : error,
        code ?? StoreFailureCodes.StoreUnavailable);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Draft {DraftId} ({Platform}) moved from {From} to {To}; post moved with it: {PostId}; revived to waiting: {Revived}; post deleted: {RemovedPostId}.")]
    private partial void LogMoved(Guid draftId, string platform, DateTimeOffset? from, DateTimeOffset to, Guid? postId, bool revived, Guid? removedPostId);
}
