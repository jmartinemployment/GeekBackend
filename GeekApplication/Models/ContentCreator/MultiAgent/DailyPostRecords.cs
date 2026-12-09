using System.Text.Json;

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
    string? LandingUrl = null);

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
