using GeekApplication.Models.Publishing;

namespace GeekApplication.Models.ContentCreator.MultiAgent;

/// <summary>
/// The methods a draft is written by: a run's (<see cref="AgentRunMethods"/>), and the daily posts, which belong to no run. Migration
/// 0127's <c>ck_agent_run_drafts_method</c> holds the same list; a run's own check holds <see cref="AgentRunMethods.All"/> alone.
/// </summary>
public static class AgentRunDraftMethods
{
    public const string Repurpose = AgentRunMethods.Repurpose;

    /// <summary>A daily post: one graphic for each of <see cref="DailyPostPlaces.All"/>, written by a workspace's daily plan for one day.</summary>
    public const string DailyPost = "daily_post";

    /// <summary>
    /// A campaign post (migration 0131): one graphic for one place at one time slot of a test campaign's day, with one of the day's
    /// starburst callouts (<see cref="CampaignVariants"/>), waiting for approval like a daily draft.
    /// </summary>
    public const string CampaignPost = "campaign_post";

    public static readonly IReadOnlyList<string> All = [Repurpose, DailyPost, CampaignPost];

    /// <summary>The drafts planned for a day, which wait for the person's approval: the daily and the campaign drafts.</summary>
    public static readonly IReadOnlyList<string> Planned = [DailyPost, CampaignPost];
}

/// <summary>
/// How an approved daily or campaign draft stands with its publishing (migration 0133; Jeff, 9 Dec 2026: approving is the only step).
/// Null on every other draft.
/// </summary>
public static class DraftPublishStates
{
    /// <summary>Approved; its place has no connected account yet. Scheduled when one connects, if its slot has not come by then.</summary>
    public const string WaitingAccount = "waiting_account";

    /// <summary>GeekAPI is scheduling it now.</summary>
    public const string Scheduling = "scheduling";

    /// <summary>Scheduled: its post publishes it at its slot.</summary>
    public const string Scheduled = "scheduled";

    /// <summary>Its slot passed before it could be scheduled. It is never published late.</summary>
    public const string Missed = "missed";

    /// <summary>The schedule refused it; the draft's note says why.</summary>
    public const string Refused = "refused";

    public static readonly IReadOnlyList<string> All = [WaitingAccount, Scheduling, Scheduled, Missed, Refused];

    /// <summary>How a draft's scheduling can end.</summary>
    public static readonly IReadOnlyList<string> Settled = [WaitingAccount, Scheduled, Missed, Refused];
}

/// <summary>
/// A test campaign's callouts (Jeff, 9 Dec 2026): each day of a campaign has three starburst callouts, A, B and C, one for each time
/// slot, and everything else on the day's graphic and caption is the same, so results can be compared callout by callout.
/// </summary>
public static class CampaignVariants
{
    public const string A = "A";
    public const string B = "B";
    public const string C = "C";

    public static readonly IReadOnlyList<string> All = [A, B, C];

    /// <summary>The time of day each variant is planned for, in the campaign's time zone: 9:00 AM, 12:30 PM and 6:00 PM.</summary>
    public static TimeOnly SlotOf(string variant) => variant switch
    {
        A => new TimeOnly(9, 0),
        B => new TimeOnly(12, 30),
        C => new TimeOnly(18, 0),
        _ => throw new ArgumentException($"\"{variant}\" is not a campaign variant.", nameof(variant)),
    };

    /// <summary>The instant a variant of a day is planned for, in <paramref name="zone"/>.</summary>
    public static DateTimeOffset PlannedAt(DateOnly day, string variant, TimeZoneInfo zone)
    {
        var wall = day.ToDateTime(SlotOf(variant), DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall)).ToUniversalTime();
    }
}

/// <summary>
/// Where a draft stands with the person who approves it (plans/workflow-ready-to-test.md, Step 5). A daily draft is written
/// <see cref="Waiting"/>; every draft written before 0127 reads <see cref="Approved"/>, as it was treated then.
/// </summary>
public static class DraftReviewStates
{
    public const string Waiting = "waiting";
    public const string InReview = "in_review";
    public const string ChangesRequested = "changes_requested";
    public const string Rewriting = "rewriting";
    public const string Approved = "approved";
    public const string Stopped = "stopped";

    public static readonly IReadOnlyList<string> All = [Waiting, InReview, ChangesRequested, Rewriting, Approved, Stopped];
}

/// <summary>
/// The three kinds of daily post, one a day in turn: <see cref="Problem"/> (what a partner's tool solves), <see cref="Prize"/> (what a
/// small business gains by solving it with that tool) and <see cref="News"/> (news related to it, otherwise AI news). The turn is fixed
/// by the date alone (<see cref="On"/>), so a day written again is always the same kind.
/// </summary>
public static class DailyPostKinds
{
    public const string Problem = "problem";
    public const string Prize = "prize";
    public const string News = "news";

    public static readonly IReadOnlyList<string> All = [Problem, Prize, News];

    /// <summary>The first day of the turn, a Problem day: Wednesday 9 December 2026.</summary>
    public static readonly DateOnly FirstDay = new(2026, 12, 9);

    /// <summary>The kind of <paramref name="day"/>: Problem on 9 December 2026, Prize the day after, News the day after that, and again.</summary>
    public static string On(DateOnly day)
    {
        var turn = (day.DayNumber - FirstDay.DayNumber) % All.Count;
        return All[turn < 0 ? turn + All.Count : turn];
    }
}

/// <summary>The four places a daily post is written for, each a graphic: one post for each of them each day.</summary>
public static class DailyPostPlaces
{
    public static readonly IReadOnlyList<string> All = [PostPlatforms.Facebook, PostPlatforms.Instagram, PostPlatforms.LinkedIn, PostPlatforms.GoogleBusiness];
}

/// <summary>How a daily plan's last day ended. A day is <see cref="Running"/> only while it is being written, and ends ready or failed.</summary>
public static class DailyPostPlanStates
{
    public const string Running = "running";
    public const string Ready = "ready";
    public const string Failed = "failed";

    public static readonly IReadOnlyList<string> All = [Running, Ready, Failed];
}
