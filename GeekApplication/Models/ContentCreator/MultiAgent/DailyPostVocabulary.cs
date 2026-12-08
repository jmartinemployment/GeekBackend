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

    public static readonly IReadOnlyList<string> All = [Repurpose, DailyPost];
}

/// <summary>
/// Where a draft stands with the person who approves it (plans/workflow-ready-to-test.md, Step 5). A daily draft is written
/// <see cref="Waiting"/>; every draft written before 0127 reads <see cref="Approved"/>, as it was treated then.
/// </summary>
public static class DraftReviewStates
{
    public const string Waiting = "waiting";
    public const string Rewriting = "rewriting";
    public const string Approved = "approved";
    public const string Stopped = "stopped";

    public static readonly IReadOnlyList<string> All = [Waiting, Rewriting, Approved, Stopped];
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
