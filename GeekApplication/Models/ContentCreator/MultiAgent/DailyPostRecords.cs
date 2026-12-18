using System.Text.Json;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekApplication.Models.ContentCreator.MultiAgent;

/// <summary>
/// One daily draft to save: its place (one of <see cref="DailyPostPlaces.All"/>), the headline drawn on its graphic (<see cref="Title"/>),
/// its caption, and its graphic, drawn by GeekAPI and recorded on the media server not yet stored. <see cref="Graphic"/> says what the
/// graphic is made of (its words, size and art), kept for the person to read; nothing draws from it.
/// </summary>
public sealed record NewDailyDraft(string Platform, string Title, string BodyText, Guid MediaId, JsonElement? Graphic = null);

/// <summary>
/// One day's daily drafts, saved together or not at all, one for each place. A draft already written for that day and place (migration
/// 0135's written_for) is replaced where it stands, its moved time kept, and waits for approval again; a place of that day that holds a
/// draft written for another day and moved there is left to it, and nothing is saved for that place. The graphics saved are marked stored
/// in the same write.
/// </summary>
public sealed record SaveDailyDraftsCommand(DateOnly PlannedFor, string PostKind, IReadOnlyList<NewDailyDraft> Drafts);

/// <summary>
/// A workspace's daily plan (content_creator.daily_post_plans): the project and the partner of it whose crawl the posts are written
/// from, and the hour, in <see cref="TimeZone"/>, at which the next day's drafts are written. <see cref="MascotMediaId"/> is the robot
/// drawn on every graphic, a file of the workspace on the media server; null draws the robot GeekAPI holds (robot-cartoon.jpg). The last
/// day written and how it ended: <see cref="LastState"/> is one of <see cref="DailyPostPlanStates"/>, with <see cref="LastError"/> when
/// it failed.
/// </summary>
public sealed record DailyPostPlan(
    Guid Id,
    Guid WorkspaceId,
    Guid ProjectId,
    string PartnerUrl,
    bool Enabled,
    short Hour,
    string TimeZone,
    Guid? MascotMediaId,
    DateOnly? LastDay,
    string? LastState,
    string? LastError,
    DateTimeOffset? LastStartedAt,
    DateTimeOffset? LastFinishedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    string? LandingUrl = null,
    DateOnly? RotationStartsOn = null);

/// <summary>
/// One partner of a daily plan's rotation (content_creator.daily_post_partners, migration 0129): its place in the turn
/// (<see cref="Position"/>, from 0), its name as the posts say it, its own site, which its posts are grounded on through
/// <see cref="ProjectId"/> (the operator's project that lists it; null is the plan's project), and its landing page on Jeff's site.
/// </summary>
public sealed record DailyPostPartner(
    Guid Id,
    Guid WorkspaceId,
    Guid PlanId,
    short Position,
    string PartnerName,
    string PartnerUrl,
    string? LandingUrl,
    Guid? ProjectId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// A plan's rotation: from <see cref="StartsOn"/>, each day is written about the next of <see cref="Partners"/> in order, and the turn
/// repeats; a day before it, or a plan with no partners here, is written about the plan's own partner.
/// </summary>
public sealed record DailyPostRotation(Guid PlanId, DateOnly? StartsOn, IReadOnlyList<DailyPostPartner> Partners);

/// <summary>One partner of a rotation as it is saved, in its place in the list.</summary>
public sealed record NewDailyPostPartner(string PartnerName, string PartnerUrl, string? LandingUrl = null, Guid? ProjectId = null);

/// <summary>A plan's rotation as it is saved, whole: the partners in order and the day the turn starts. No partners take it away.</summary>
public sealed record SaveDailyPostRotationCommand(DateOnly? StartsOn, IReadOnlyList<NewDailyPostPartner>? Partners);

/// <summary>
/// A workspace's daily plan as it is saved: found by its project and partner, and written whole. <see cref="LandingUrl"/> is the
/// partner's landing page on Jeff's site (migration 0128), which each new daily caption names as "Learn more: " and the address; null names
/// none.
/// </summary>
public sealed record SaveDailyPostPlanCommand(Guid ProjectId, string PartnerUrl, bool Enabled, short Hour, string TimeZone, Guid? MascotMediaId, string? LandingUrl = null);

/// <summary>
/// The start of a day's writing: the plan's last day becomes <see cref="Day"/>, running. Refused (a conflict) while the plan is running,
/// when it is off, and, unless <see cref="Again"/>, when that day or a later one was already written.
/// </summary>
public sealed record StartDailyPostDayCommand(DateOnly Day, bool Again = false);

/// <summary>How a day's writing ended: <see cref="DailyPostPlanStates.Ready"/>, or <see cref="DailyPostPlanStates.Failed"/> with its reason.</summary>
public sealed record FinishDailyPostDayCommand(DateOnly Day, string State, string? Error);

/// <summary>
/// A daily draft's caption, changed while it waits for approval: the caption is not drawn on its graphic (the headline, the starburst's
/// words and the tagline are), so it can change without the graphic being drawn again.
/// </summary>
public sealed record DailyCaptionCommand(string BodyText);

/// <summary>
/// One campaign draft to save (migration 0131): its place, its variant and the callout drawn on its starburst, the instant it is planned
/// for, the headline, its caption, and its graphic, drawn by GeekAPI and recorded on the media server not yet stored.
/// </summary>
public sealed record NewCampaignDraft(
    string Platform,
    string Variant,
    string Callout,
    DateTimeOffset PlannedAt,
    string Title,
    string BodyText,
    Guid MediaId,
    JsonElement? Graphic = null,
    string PostType = PostTypes.Graphic,
    JsonElement? CarouselSlides = null,
    IReadOnlyList<Guid>? SlideMediaIds = null,
    string? LinkUrl = null,
    JsonElement? Hashtags = null);

/// <summary>
/// One day of a test campaign, saved together or not at all: the campaign, the day and its kind, the tool and the Use Case it advertises,
/// and one draft for each place and variant, each at its variant's slot. A draft already written for that campaign, day, place and
/// variant (migration 0135's written_for) is replaced where it stands, its moved time kept, and waits again; a new one is put at its slot.
/// </summary>
public sealed record SaveCampaignDraftsCommand(
    string Campaign, DateOnly PlannedFor, string PostKind, string Tool, string UseCase, IReadOnlyList<NewCampaignDraft> Drafts);

/// <summary>
/// How an approved draft's scheduling ended (<see cref="DraftPublishStates.Settled"/>): the instant it publishes or was to publish, the
/// post that publishes it when it was scheduled, and why in words when it waits, was missed or was refused.
/// </summary>
public sealed record FinishDraftPublishCommand(string State, DateTimeOffset PublishAt, Guid? PostId, string? Note);

/// <summary>Approves every draft waiting for approval that is planned for a day from <see cref="From"/> to <see cref="To"/>, both included.</summary>
public sealed record ApproveDraftsCommand(DateOnly From, DateOnly To);

/// <summary>
/// Moves a daily or campaign draft to another time (the Planner's calendar, dragged and dropped; Jeff, 10 Dec 2026):
/// <see cref="PlannedAt"/> is the instant it goes out, <see cref="PlannedFor"/> the day that instant falls on in New York. When the draft
/// is scheduled, its post is moved to the same instant in the same write, and <see cref="MovedPostNote"/> is the note the draft then
/// carries.
/// </summary>
public sealed record RescheduleDraftCommand(DateTimeOffset PlannedAt, DateOnly PlannedFor, string? MovedPostNote = null);

/// <summary>
/// A draft as a move left it, the post that was moved with it (null when it had none to move), and the post a revival took away
/// (<see cref="RemovedPostId"/>: a post still scheduled for a time that had passed, or one that ended without being sent, deleted in the
/// same write so nothing is left to send it). A draft approved and not scheduled comes back <see cref="DraftPublishStates.WaitingAccount"/>
/// at its new time, to be scheduled again by approving's own pass; a revived one comes back waiting for approval.
/// </summary>
public sealed record RescheduledDraft(AgentRunDraft Draft, Post? MovedPost, Guid? RemovedPostId = null);

/// <summary>What a move does to a draft's post, once the draft and the post are locked.</summary>
public enum MovePostStep
{
    /// <summary>The draft has no post to touch: none, or it is gone.</summary>
    None,

    /// <summary>The post moves to the new time with the draft, by a compare-and-set on its state.</summary>
    Move,

    /// <summary>The post is deleted, by a compare-and-set on its state, because the draft is revived: it never goes out.</summary>
    Delete,
}

/// <summary>
/// How a move goes (<see cref="RescheduleLimits.Decide"/>): refused with <see cref="Refusal"/> and its <see cref="Code"/>, or followed, the
/// draft <see cref="Revives"/> (back to waiting for approval) or keeps its review, and its post takes <see cref="PostStep"/>, which is
/// only ever done to a post in <see cref="PostStatus"/>.
/// </summary>
public sealed record MoveDecision(string? Refusal, string? Code, bool Revives, MovePostStep PostStep, string? PostStatus)
{
    public static MoveDecision Refused(string words, string code) => new(words, code, false, MovePostStep.None, null);

    public static MoveDecision Plain(MovePostStep step = MovePostStep.None, string? postStatus = null) => new(null, null, false, step, postStatus);

    public static MoveDecision Revive(MovePostStep step = MovePostStep.None, string? postStatus = null) => new(null, null, true, step, postStatus);
}

/// <summary>The rules a move is held to, in GeekAPI and in GeekRepository alike.</summary>
public static class RescheduleLimits
{
    /// <summary>The time zone a moved draft's day is read in: the Planner's, and the campaigns'.</summary>
    public const string TimeZone = "America/New_York";

    /// <summary>
    /// The day <paramref name="at"/> falls on in New York. GeekAPI's alone: GeekAPI's image carries the time zone data, and GeekRepository's
    /// is not relied on to.
    /// </summary>
    public static DateOnly DayOf(DateTimeOffset at) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, TimeZoneInfo.FindSystemTimeZoneById(TimeZone)).DateTime);

    /// <summary>
    /// Why <paramref name="command"/> cannot be followed as it is, or null when it can be. Read with no time zone, so GeekRepository needs
    /// none: the day is within fourteen hours of the instant's UTC date, as <see cref="CampaignLimits"/> holds a campaign draft's.
    /// </summary>
    public static string? Problem(RescheduleDraftCommand? command)
    {
        if (command is null || command.PlannedAt == default) return "A draft is moved to a time: plannedAt, an instant such as 2026-12-11T17:30:00Z.";
        if (MinuteProblem(command.PlannedAt) is { } minute) return minute;
        if (DateOnly.FromDateTime(command.PlannedAt.UtcDateTime.AddHours(-14)) > command.PlannedFor
            || DateOnly.FromDateTime(command.PlannedAt.UtcDateTime.AddHours(14)) < command.PlannedFor)
            return "A moved draft's day is the day its new time falls on.";
        if (command.MovedPostNote is { } note && (string.IsNullOrWhiteSpace(note) || note.Length > 500))
            return "A moved post's note is 1 to 500 characters.";
        return null;
    }

    /// <summary>
    /// Why <paramref name="at"/> is not a time a draft is moved to: a draft goes out on a whole minute (the Planner's week rows are half
    /// hours, and any minute is allowed), never part way through one. Null when it is a whole minute.
    /// </summary>
    public static string? MinuteProblem(DateTimeOffset at) => at.UtcTicks % TimeSpan.TicksPerMinute == 0
        ? null
        : "A draft is moved to a whole minute, such as 2026-12-11T17:30:00Z, with no seconds.";

    /// <summary>
    /// Why the draft is never moved as it stands (its method, its review, its publishing), with the code it is refused with
    /// (<c>invalid_request</c> or <c>conflict</c>), or null when it can be. A stopped or missed draft is moved: the move brings it back
    /// waiting for approval (<see cref="Decide"/>).
    /// </summary>
    public static (string Words, string Code)? DraftRefusal(AgentRunDraft draft)
    {
        if (!AgentRunDraftMethods.Planned.Contains(draft.Method))
            return ("Only a daily or a campaign draft is moved on the calendar.", StoreFailureCodes.InvalidRequest);
        if (draft.ReviewState == DraftReviewStates.Rewriting)
            return ("This draft is being rewritten. Move it once it is waiting again.", StoreFailureCodes.Conflict);
        if (draft.PublishState == DraftPublishStates.Scheduling)
            return ("This draft is being scheduled right now. Move it again in a moment.", StoreFailureCodes.Conflict);
        return null;
    }

    /// <summary>
    /// How moving <paramref name="draft"/> to a time ahead goes, read with its post as it stands (<paramref name="post"/>: the post the
    /// draft names, or null when it names none or that post is gone) at <paramref name="now"/>. Jeff, 10 Dec 2026: "Can we enable Drag and
    /// Drop of prior day or expired jobs." A draft that never published and cannot publish where it stands is revived: it comes back
    /// waiting for approval at its new time, never approved and never scheduled by the move, and Jeff approves it again.
    /// <list type="bullet">
    /// <item>Waiting for approval, its time passed or not: it moves and still waits.</item>
    /// <item>Stopped (nothing in GeekAPI or GeekRepository acts on a stopped draft, so waiting again starts nothing), missed (its slot
    /// passed before it could be scheduled) or refused by the schedule: revived.</item>
    /// <item>Approved and no longer scheduled with a note saying why (its scheduled post removed in the Planner, or settled when its post
    /// was gone): revived, as nothing else schedules it again.</item>
    /// <item>Approved and waiting for its account, or approved before approving scheduled: revived when its time has passed; otherwise it
    /// stays approved and approving's own pass schedules it for its new time, as Jeff approved it.</item>
    /// <item>Scheduled, its post still scheduled: the post moves with it, or when the post's time has passed, the post is deleted and the
    /// draft revived, so it never goes out late. A post being sent, sent, or failed in a way whose cause must be fixed refuses the move, as
    /// does a post prepared at its network for a time still ahead. A post that failed (of any kind), or that ended without being sent: it
    /// is deleted and the draft revived, waiting for approval, so it goes out again only once approved again; a failed post's account must
    /// be connected (the repository checks it). A post that is gone: as one waiting for its account.</item>
    /// </list>
    /// </summary>
    public static MoveDecision Decide(AgentRunDraft draft, Post? post, DateTimeOffset now)
    {
        if (DraftRefusal(draft) is { } refusal) return MoveDecision.Refused(refusal.Words, refusal.Code);
        if (draft.ReviewState == DraftReviewStates.Waiting) return MoveDecision.Plain();
        if (draft.ReviewState == DraftReviewStates.Stopped) return MoveDecision.Revive();
        if (draft.PublishState is DraftPublishStates.Missed or DraftPublishStates.Refused) return MoveDecision.Revive();
        // Approved, no longer scheduled, with a note: its scheduled post was removed in the Planner, or it was settled when the post it
        // named was gone (Gusto's Google draft aaec17d1, 17 Dec 2026). Nothing schedules it again on its own, so a move revives it.
        if (draft.ReviewState == DraftReviewStates.Approved && draft.PublishState is null && draft.PublishNote is not null)
            return MoveDecision.Revive();

        var passed = (draft.PublishAt ?? draft.PlannedAt) is { } due && due <= now;
        if (draft.PublishState != DraftPublishStates.Scheduled || post is null || post.DraftId != draft.Id)
            return passed ? MoveDecision.Revive() : MoveDecision.Plain();

        return post.Status switch
        {
            PostStatuses.Scheduled when post.ScheduledFor <= now => MoveDecision.Revive(MovePostStep.Delete, PostStatuses.Scheduled),
            PostStatuses.Scheduled when post.PreparedAt is null => MoveDecision.Plain(MovePostStep.Move, PostStatuses.Scheduled),
            // Any failed post, whatever its kind (Jeff, 16 Dec 2026: a LinkedIn post refused with 403 before the Page was connected again
            // could not be moved): the move deletes it and the draft comes back waiting for approval, so it goes out again only when Jeff
            // approves it. The repository refuses the move while the post's account must still be connected again.
            PostStatuses.Failed => MoveDecision.Revive(MovePostStep.Delete, PostStatuses.Failed),
            PostStatuses.NotSent => MoveDecision.Revive(MovePostStep.Delete, PostStatuses.NotSent),
            _ => MoveDecision.Refused(PostRefusal(post) ?? $"Its post is {post.Status}, so it was not moved.", StoreFailureCodes.Conflict),
        };
    }

    /// <summary>
    /// Why a draft's post is not moved with it (being sent, sent, failed in a way whose cause must be fixed, or prepared at its network), or
    /// null when it is.
    /// </summary>
    public static string? PostRefusal(Post post) => post.Status switch
    {
        PostStatuses.Scheduled when post.PreparedAt is not null =>
            $"Its post has already been prepared at {post.Platform} for its time, so it was not moved.",
        PostStatuses.Scheduled => null,
        PostStatuses.Publishing => "Its post is being sent right now, so it was not moved.",
        PostStatuses.Published => "Its post was already published, so it was not moved.",
        PostStatuses.Failed =>
            $"Its post failed: {post.ErrorMessage} Move it to a time ahead to bring it back waiting for approval.",
        PostStatuses.NotSent => "Its post was ended without being sent (a demo workspace's post), so it was not moved.",
        _ => $"Its post is {post.Status}, so it was not moved.",
    };

    /// <summary>
    /// A revived draft's review and publishing: waiting for approval, never reviewed, with no publishing state, no time to publish, no post
    /// and no note. The draft's new time is written beside it.
    /// </summary>
    public static (string Review, string? State, DateTimeOffset? PublishAt, Guid? PostId, string? Note) Revived() =>
        (DraftReviewStates.Waiting, null, null, null, null);

    /// <summary>
    /// The refusal for a slot another draft holds by the draft's own unique key: a daily draft's place on <paramref name="day"/> (one daily
    /// post for each place each day, ux_agent_run_drafts_daily_place), a campaign draft's campaign, place and instant
    /// (ux_agent_run_drafts_campaign_slot).
    /// </summary>
    public static string SlotTaken(AgentRunDraft draft, DateOnly day)
    {
        var date = day.ToString("dddd d MMMM", System.Globalization.CultureInfo.InvariantCulture);
        return draft.Method == AgentRunDraftMethods.DailyPost
            ? $"{date} already has its daily post for this place, and a day has one daily post for each place, so this one was not moved."
            : $"Campaign {draft.Campaign} already has a draft for this place at that time on {date}, so this one was not moved.";
    }

    /// <summary>
    /// Whether <paramref name="other"/> holds the slot <paramref name="draft"/> would move to, by the draft's own unique key: the same
    /// method and place, and a daily draft's day, or a campaign draft's campaign and instant.
    /// </summary>
    public static bool HoldsSlot(AgentRunDraft other, AgentRunDraft draft, DateOnly day, DateTimeOffset at) =>
        other.Id != draft.Id && other.WorkspaceId == draft.WorkspaceId && other.Method == draft.Method && other.Platform == draft.Platform
        && (draft.Method == AgentRunDraftMethods.DailyPost
            ? other.PlannedFor == day
            : other.Campaign == draft.Campaign && other.PlannedAt == at);

    /// <summary>
    /// The draft's publishing once it is moved to <paramref name="at"/>. A draft waiting for approval, or approved before approving
    /// scheduled (no publishing state), keeps it as it is. An approved one publishes at its new time: scheduled by its post when the post
    /// was moved with it (<paramref name="movedPostId"/>), with <paramref name="movedPostNote"/>; otherwise (waiting for its account,
    /// refused, or its post gone) waiting, with no note and no post, for approving's own pass to schedule it again and say how that went.
    /// </summary>
    public static (string? State, DateTimeOffset? PublishAt, Guid? PostId, string? Note) PublishingAfterMove(
        AgentRunDraft draft, DateTimeOffset at, Guid? movedPostId, string? movedPostNote)
    {
        if (draft.ReviewState != DraftReviewStates.Approved || draft.PublishState is null)
            return (draft.PublishState, draft.PublishAt, draft.PostId, draft.PublishNote);
        return movedPostId is { } post
            ? (DraftPublishStates.Scheduled, at, post, movedPostNote ?? draft.PublishNote)
            : (DraftPublishStates.WaitingAccount, at, null, null);
    }
}

/// <summary>
/// A daily or campaign draft's words changed in the Planner (Jeff, 10 Dec 2026: "Can we change the Calendar to allow edits"), checked by
/// GeekAPI against the same copy rules its writer is held to: the caption (<see cref="BodyText"/>, whole, its closing lines included), the
/// headline drawn on its graphic (<see cref="Title"/>), and a campaign draft's starburst callout (<see cref="Callout"/>; null on a daily
/// draft, whose starburst words live in its graphic's record alone). When the headline or the callout changed, GeekAPI drew the graphic
/// again: <see cref="MediaId"/> is the new file, recorded and not yet stored, and <see cref="Graphic"/> what it is made of; both or
/// neither. <see cref="ExpectedUpdatedAt"/> is the draft's <c>updated_at</c> as GeekAPI read it: a draft changed since is not written over.
/// </summary>
public sealed record EditDraftCommand(
    DateTimeOffset ExpectedUpdatedAt,
    string BodyText,
    string? Title,
    string? Callout,
    Guid? MediaId = null,
    JsonElement? Graphic = null,
    JsonElement? ValidationReport = null,
    string? ValidationContentHash = null,
    Guid? ActorUserId = null,
    string? ActorLabel = null);

/// <summary>
/// A draft as an edit left it, any scheduled post updated in place (null when approval was invalidated or none existed),
/// and any un-sent scheduled post ids cancelled/deleted atomically when editing an approved draft invalidated approval.
/// </summary>
public sealed record EditedDraft(
    AgentRunDraft Draft,
    Post? EditedPost,
    Guid? RemovedPostId = null,
    IReadOnlyList<Guid>? RemovedPostIds = null);

/// <summary>The rules an edit in the Planner is held to, in GeekAPI and in GeekRepository alike.</summary>
public static class EditLimits
{
    /// <summary>The longest caption any place takes (LinkedIn's and Facebook's 3,000); GeekAPI holds each place to its own.</summary>
    public const int MaxBodyCharacters = 3000;

    /// <summary>Why <paramref name="command"/> cannot be written as it is, or null when it can be.</summary>
    public static string? Problem(EditDraftCommand? command)
    {
        if (command is null || command.ExpectedUpdatedAt == default) return "An edit names the draft as it was read: expectedUpdatedAt.";
        if (string.IsNullOrWhiteSpace(command.BodyText)) return "A draft's caption cannot be empty.";
        if (command.BodyText.Length > MaxBodyCharacters) return $"A caption is at most {MaxBodyCharacters:N0} characters.";
        if (command.BodyText.Contains('\0')) return "A caption cannot hold a NUL character.";
        if (string.IsNullOrWhiteSpace(command.Title)) return "A graphic's headline cannot be empty.";
        if (command.Title.Trim().Length > 255 || command.Title.Any(char.IsControl)) return "A headline is one line of at most 255 characters.";
        if (command.Callout is { } callout && (string.IsNullOrWhiteSpace(callout) || callout.Trim().Length > CampaignLimits.MaxCalloutCharacters
                || callout.Any(char.IsControl)))
            return $"A callout is one line of 1 to {CampaignLimits.MaxCalloutCharacters} characters.";
        if (command.MediaId == Guid.Empty) return "A redrawn graphic's id cannot be empty.";
        if ((command.MediaId is null) != (command.Graphic is null)) return "A redrawn graphic comes with the record of what it is made of, and only then.";
        return null;
    }

    /// <summary>
    /// Why the draft's words are not changed as it stands, with the code it is refused with, or null when they can be. Editable: waiting
    /// for approval (its time passed or not), and approved and not yet published (waiting for its account, scheduled, missed, or refused
    /// by the schedule). An edit changes words alone: a missed or past draft stays where it is, and a move to a time ahead revives it.
    /// </summary>
    public static (string Words, string Code)? DraftRefusal(AgentRunDraft draft)
    {
        if (!AgentRunDraftMethods.Planned.Contains(draft.Method))
            return ("Only a daily or a campaign draft is edited in the Planner.", StoreFailureCodes.InvalidRequest);
        if (draft.PostType != PostTypes.Graphic) return ("Only a graphic's words are edited in the Planner.", StoreFailureCodes.InvalidRequest);
        if (draft.ReviewState == DraftReviewStates.Rewriting)
            return ("This draft is being rewritten. Edit it once it is waiting again.", StoreFailureCodes.Conflict);
        if (draft.ReviewState == DraftReviewStates.Stopped)
            return ("This draft was stopped by its checks. Move it to a time ahead to bring it back waiting for approval, then edit it.",
                StoreFailureCodes.Conflict);
        if (draft.PublishState == DraftPublishStates.Scheduling)
            return ("This draft is being scheduled right now. Edit it again in a moment.", StoreFailureCodes.Conflict);
        return null;
    }

    /// <summary>
    /// Why an edit cannot reach the draft's post (being sent, sent, or prepared at its network), or null when it can: a post still
    /// scheduled takes the new words and graphic in the same write, and a post that ended without being sent (a demo workspace's) is left
    /// as it is, the draft alone changing.
    /// </summary>
    public static string? PostRefusal(Post post) => post.Status switch
    {
        PostStatuses.Scheduled when post.PreparedAt is not null =>
            $"Its post has already been prepared at {post.Platform} for its time, so its words cannot change now.",
        PostStatuses.Scheduled or PostStatuses.NotSent => null,
        PostStatuses.Publishing => "Its post is being sent right now, so it was not edited.",
        PostStatuses.Published => "Its post was already published, so it was not edited.",
        // A failed post never blocks an edit (Jeff, 16 Dec 2026): an edit of an approved draft brings it back waiting for approval and
        // the failed post is deleted in the same write, as a move deletes it.
        PostStatuses.Failed => null,
        _ => $"Its post is {post.Status}, so it was not edited.",
    };
}

/// <summary>The limits a campaign day and a range approval are held to, in the code as in migration 0131.</summary>
public static class CampaignLimits
{
    public const int MaxCampaignCharacters = 64;
    public const int MaxCalloutCharacters = 64;
    public const int MaxToolCharacters = 64;
    public const int MaxUseCaseCharacters = 128;
    /// <summary>The most days one approval covers: a month, so a slip of the date cannot approve a year.</summary>
    public const int MaxApproveDays = 31;

    public static string? Problem(SaveCampaignDraftsCommand? command)
    {
        if (command is null || command.Drafts is null || command.Drafts.Count == 0) return "A campaign day's drafts are required.";
        if (Blank(command.Campaign, MaxCampaignCharacters)) return $"A campaign is named in 1 to {MaxCampaignCharacters} characters.";
        if (!DailyPostKinds.All.Contains(command.PostKind)) return $"A campaign day's kind is one of {string.Join(", ", DailyPostKinds.All)}.";
        if (Blank(command.Tool, MaxToolCharacters)) return $"A campaign day names its tool in 1 to {MaxToolCharacters} characters.";
        if (Blank(command.UseCase, MaxUseCaseCharacters)) return $"A campaign day names its Use Case in 1 to {MaxUseCaseCharacters} characters.";
        var slots = new HashSet<(string, DateTimeOffset)>();
        foreach (var draft in command.Drafts)
        {
            if (draft is null || !DailyPostPlaces.All.Contains(draft.Platform)) return $"A campaign draft's place is one of {string.Join(", ", DailyPostPlaces.All)}.";
            if (!CampaignVariants.All.Contains(draft.Variant)) return $"A campaign draft's variant is one of {string.Join(", ", CampaignVariants.All)}.";
            if (Blank(draft.Callout, MaxCalloutCharacters)) return $"A campaign draft's callout is 1 to {MaxCalloutCharacters} characters.";
            if (string.IsNullOrWhiteSpace(draft.Title) || string.IsNullOrWhiteSpace(draft.BodyText)) return "A campaign draft has a headline and a caption.";
            var postType = string.IsNullOrWhiteSpace(draft.PostType) ? PostTypes.Graphic : draft.PostType;
            if (postType is not (PostTypes.Graphic or PostTypes.CarouselPdf or PostTypes.CarouselImages))
                return "A campaign draft's post type is graphic, carousel_pdf, or carousel_images.";
            if (!PostTypes.Fits(postType, draft.Platform))
                return $"A {postType} campaign draft does not fit {draft.Platform}.";
            if (draft.MediaId == Guid.Empty) return "A campaign draft names its media file.";
            if (postType == PostTypes.CarouselImages)
            {
                var slideCount = draft.SlideMediaIds?.Count ?? 0;
                if (slideCount is > 0 and (< 2 or > 10))
                    return "A carousel_images campaign draft takes 2 to 10 slide images.";
                if (slideCount == 0 && draft.CarouselSlides is not { ValueKind: JsonValueKind.Array })
                    return "A carousel_images campaign draft requires slideMediaIds or carouselSlides.";
                if (draft.SlideMediaIds is not null && draft.SlideMediaIds.Any(id => id == Guid.Empty))
                    return "Every slide media id must be a non-empty UUID.";
            }
            if (PostLinks.Problem(draft.LinkUrl) is { } linkProblem) return linkProblem;
            if (DateOnly.FromDateTime(draft.PlannedAt.UtcDateTime.AddHours(-14)) > command.PlannedFor
                || DateOnly.FromDateTime(draft.PlannedAt.UtcDateTime.AddHours(14)) < command.PlannedFor)
                return "A campaign draft is planned for an instant of its day.";
            if (!slots.Add((draft.Platform, draft.PlannedAt))) return "A campaign day has one draft for each place at each slot.";
        }

        return null;
    }

    public static string? Problem(ApproveDraftsCommand? command)
    {
        if (command is null) return "The days to approve are required.";
        if (command.To < command.From) return "The days to approve run from the first to the last.";
        if (command.To.DayNumber - command.From.DayNumber + 1 > MaxApproveDays) return $"At most {MaxApproveDays} days are approved at once.";
        return null;
    }

    private static bool Blank(string? text, int max) => string.IsNullOrWhiteSpace(text) || text.Trim().Length > max;
}

/// <summary>The limits a plan's rotation is held to, in the code as in migration 0129.</summary>
public static partial class DailyPostRotationLimits
{
    public const int MaxPartners = 31;
    public const int MaxNameCharacters = 32;

    /// <summary>A partner's name as the posts and the graphic say it: letters, digits, spaces, "&amp;", "." and "'", and never a dash.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} &.']*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant, 1000)]
    private static partial System.Text.RegularExpressions.Regex Name();

    /// <summary>Why <paramref name="command"/> cannot be saved, or null when it can be.</summary>
    public static string? Problem(SaveDailyPostRotationCommand? command)
    {
        if (command is null) return "A rotation is required.";
        var partners = command.Partners ?? [];
        if (partners.Count > MaxPartners) return $"A rotation turns through at most {MaxPartners} partners.";
        if (partners.Count > 0 && command.StartsOn is null) return "A rotation names the day it starts.";
        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var partner in partners)
        {
            if (partner is null) return "Each partner of a rotation is named.";
            var name = partner.PartnerName?.Trim() ?? "";
            if (name.Length is 0 or > MaxNameCharacters || !Name().IsMatch(name))
                return $"A partner's name is 1 to {MaxNameCharacters} letters, digits and spaces, with no dash: \"{partner.PartnerName}\" is not.";
            if (string.IsNullOrWhiteSpace(partner.PartnerUrl) || partner.PartnerUrl.Length > DailyPostPlanLimits.MaxPartnerUrlCharacters
                || partner.PartnerUrl.Any(c => char.IsWhiteSpace(c) || char.IsControl(c))
                || !Uri.TryCreate(partner.PartnerUrl, UriKind.Absolute, out var site) || site.Scheme is not ("http" or "https") || site.Host.Length == 0)
                return $"{name} is named by the http or https address of its own site.";
            var host = site.Host.ToLowerInvariant();
            if (!hosts.Add(host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host)) return $"{name}'s site is in the rotation twice.";
            if (partner.LandingUrl is not null && DailyPostPlanLimits.LandingUrlProblem(partner.LandingUrl) is { } landing) return $"{name}: {landing}";
            if (partner.ProjectId == Guid.Empty) return $"{name}'s project id cannot be empty.";
        }

        return null;
    }
}

/// <summary>The limits a daily plan is held to, in the code as in migration 0127.</summary>
public static class DailyPostPlanLimits
{
    public const int MaxPartnerUrlCharacters = 2048;
    public const int MaxTimeZoneCharacters = 64;

    /// <summary>Why <paramref name="command"/> cannot be saved, or null when it can be.</summary>
    public static string? Problem(SaveDailyPostPlanCommand? command)
    {
        if (command is null) return "A daily plan is required.";
        if (command.ProjectId == Guid.Empty) return "A daily plan names its project.";
        if (string.IsNullOrWhiteSpace(command.PartnerUrl) || command.PartnerUrl.Length > MaxPartnerUrlCharacters
            || !Uri.TryCreate(command.PartnerUrl.Trim(), UriKind.Absolute, out var partner)
            || partner.Scheme is not ("http" or "https") || command.PartnerUrl.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return "A daily plan names its partner by the http or https address the project lists for it.";
        if (command.Hour is < 0 or > 23) return "A daily plan's hour is 0 to 23.";
        if (string.IsNullOrWhiteSpace(command.TimeZone) || command.TimeZone.Trim().Length > MaxTimeZoneCharacters)
            return "A daily plan names its time zone, such as America/New_York.";
        if (command.MascotMediaId == Guid.Empty) return "A mascot's media id cannot be empty.";
        if (command.LandingUrl is not null && LandingUrlProblem(command.LandingUrl) is { } landing) return landing;
        return null;
    }

    /// <summary>
    /// Why <paramref name="landingUrl"/> cannot be a partner's landing page in a caption, or null when it can be: one https address, no
    /// spaces, no query or fragment, at most <see cref="MaxPartnerUrlCharacters"/> characters (migration 0128 holds the https and the spaces).
    /// </summary>
    public static string? LandingUrlProblem(string? landingUrl)
    {
        if (string.IsNullOrWhiteSpace(landingUrl) || landingUrl.Length > MaxPartnerUrlCharacters || landingUrl.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return "A landing page is one https address with no spaces.";
        return Uri.TryCreate(landingUrl, UriKind.Absolute, out var address) && address.Scheme == Uri.UriSchemeHttps && address.Host.Length > 0
            && address.Query.Length == 0 && address.Fragment.Length == 0
            ? null
            : "A landing page is one https address, with no query or fragment.";
    }
}
