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
/// One day's daily drafts, saved together or not at all, one for each place. A draft already saved for that day and place is replaced
/// and waits for approval again; the graphics are marked stored in the same write.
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
    string Platform, string Variant, string Callout, DateTimeOffset PlannedAt, string Title, string BodyText, Guid MediaId, JsonElement? Graphic = null);

/// <summary>
/// One day of a test campaign, saved together or not at all: the campaign, the day and its kind, the tool and the Use Case it advertises,
/// and one draft for each place and variant. A draft already saved for that campaign, slot and place is replaced and waits again.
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
/// A draft as a move left it, and the post that was moved with it (null when it had none to move). A draft approved and not scheduled
/// comes back <see cref="DraftPublishStates.WaitingAccount"/> at its new time, to be scheduled again by approving's own pass.
/// </summary>
public sealed record RescheduledDraft(AgentRunDraft Draft, Post? MovedPost);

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
        if (DateOnly.FromDateTime(command.PlannedAt.UtcDateTime.AddHours(-14)) > command.PlannedFor
            || DateOnly.FromDateTime(command.PlannedAt.UtcDateTime.AddHours(14)) < command.PlannedFor)
            return "A moved draft's day is the day its new time falls on.";
        if (command.MovedPostNote is { } note && (string.IsNullOrWhiteSpace(note) || note.Length > 500))
            return "A moved post's note is 1 to 500 characters.";
        return null;
    }

    /// <summary>
    /// Why the draft is never moved as it stands (its method, its review, its publishing), with the code it is refused with
    /// (<c>invalid_request</c> or <c>conflict</c>), or null when it can be.
    /// </summary>
    public static (string Words, string Code)? DraftRefusal(AgentRunDraft draft)
    {
        if (!AgentRunDraftMethods.Planned.Contains(draft.Method))
            return ("Only a daily or a campaign draft is moved on the calendar.", StoreFailureCodes.InvalidRequest);
        if (draft.ReviewState == DraftReviewStates.Rewriting)
            return ("This draft is being rewritten. Move it once it is waiting again.", StoreFailureCodes.Conflict);
        if (draft.ReviewState == DraftReviewStates.Stopped)
            return ("This draft was stopped by its checks. Write it again before moving it.", StoreFailureCodes.Conflict);
        if (draft.PublishState == DraftPublishStates.Scheduling)
            return ("This draft is being scheduled right now. Move it again in a moment.", StoreFailureCodes.Conflict);
        if (draft.PublishState == DraftPublishStates.Missed)
            return ("This draft's time passed before it could be scheduled, so it was missed and never published. A missed draft is not moved.",
                StoreFailureCodes.Conflict);
        return null;
    }

    /// <summary>Why a draft's post is not moved with it (being sent, sent, failed, not sent, or prepared at its network), or null when it is.</summary>
    public static string? PostRefusal(Post post) => post.Status switch
    {
        PostStatuses.Scheduled when post.PreparedAt is not null =>
            $"Its post has already been prepared at {post.Platform} for its time, so it was not moved.",
        PostStatuses.Scheduled => null,
        PostStatuses.Publishing => "Its post is being sent right now, so it was not moved.",
        PostStatuses.Published => "Its post was already published, so it was not moved.",
        PostStatuses.Failed =>
            $"Its post failed: {post.ErrorMessage} Delete the failed post in the Planner's list, then move the draft again.",
        PostStatuses.NotSent => "Its post was ended without being sent (a demo workspace's post), so it was not moved.",
        _ => $"Its post is {post.Status}, so it was not moved.",
    };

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
            if (draft.MediaId == Guid.Empty) return "A campaign draft names its graphic.";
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
