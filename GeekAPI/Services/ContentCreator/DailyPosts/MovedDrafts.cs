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
/// drop"). GeekRepository moves the draft, and its post when it is scheduled, in one write with both locked
/// (<see cref="IDailyDraftStore.RescheduleAsync"/>): the post keeps its id, its account and its copy, and only its time changes. The
/// sender takes a post only at the time it reads (<see cref="PostSendWork"/>), so a timer armed for the old time takes nothing, and the
/// post goes out once, at the new time. Then here: the post's timers are armed for its new time and it is announced, the draft is
/// announced, and an approved draft that is not scheduled (waiting for its account, refused, or its post gone) is scheduled again for its
/// new time by approving's own pass (<see cref="ApprovedDrafts"/>), which can never make a second post (one post under way per draft and
/// account).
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

        var read = await drafts.GetAsync(workspaceId, draftId, ct).ConfigureAwait(false);
        if (!read.IsSuccess) return Refused(read.Error, read.ErrorCode);
        var draft = read.Value!;
        if (!AgentRunDraftMethods.Planned.Contains(draft.Method))
            return Refused("Only a daily or a campaign draft is moved on the calendar.", StoreFailureCodes.InvalidRequest);
        if (draft.PlannedAt == plannedAt) return Result<AgentRunDraft>.Success(draft);

        var day = RescheduleLimits.DayOf(plannedAt);
        if (draft.Method == AgentRunDraftMethods.DailyPost && draft.PlannedFor != day
            && await WrittenOverAsync(workspaceId, draft, day, ct).ConfigureAwait(false) is { } over)
            return Refused(over, StoreFailureCodes.Conflict);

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

        await notifier.DraftUpdatedAsync(workspaceId, draftId, CancellationToken.None).ConfigureAwait(false);
        LogMoved(draftId, draft.Platform, draft.PlannedAt, plannedAt, moved.Value.MovedPost?.Id);

        if (after.ReviewState == DraftReviewStates.Approved && after.PublishState == DraftPublishStates.WaitingAccount)
            after = (await approvedDrafts.ScheduleAsync(workspaceId, [after], ct).ConfigureAwait(false))[0];
        return Result<AgentRunDraft>.Success(after);
    }

    /// <summary>
    /// Why a daily draft is not moved to another <paramref name="day"/>: a daily plan that is on still writes that day, or is writing it
    /// now, and writing a day replaces its daily post for each place, so the draft moved there would be written over. Null when no plan
    /// will write it. A plan that cannot be read refuses the move: whether the day is still to be written is then not known.
    /// </summary>
    internal async Task<string?> WrittenOverAsync(Guid workspaceId, AgentRunDraft draft, DateOnly day, CancellationToken ct)
    {
        var listed = await plans.ListAsync(workspaceId, ct).ConfigureAwait(false);
        var date = Day(day);
        if (!listed.IsSuccess)
            return $"The daily plan could not be read ({listed.Error}), so whether {date} is still to be written is not known, and the draft was not moved there.";
        var writes = listed.Value!.Any(p => p.Enabled
            && (p.LastDay is not { } last || day > last || (day == last && p.LastState == DailyPostPlanStates.Running)));
        return writes
            ? $"{date}'s daily posts are not written yet, and writing that day replaces its {DailyPostWriter.PlaceWords(draft.Platform)} daily post, so this one was not moved there. Move it to another time on {(draft.PlannedFor is { } own ? Day(own) : "its own day")}."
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Draft {DraftId} ({Platform}) moved from {From} to {To}; post moved with it: {PostId}.")]
    private partial void LogMoved(Guid draftId, string platform, DateTimeOffset? from, DateTimeOffset to, Guid? postId);
}
