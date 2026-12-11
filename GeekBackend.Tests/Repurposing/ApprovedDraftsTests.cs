using System.Reflection;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.DailyPosts;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Approving is scheduling (Jeff, 9 Dec 2026), end to end over in-memory stores: nothing here reaches a database, a network or a real
/// draft. Approving schedules the draft on its place's connected account for its slot through the Planner's own Schedule
/// (<see cref="DraftPosts"/>); with no account it waits and is scheduled when one connects; a slot that has passed is missed and never
/// published late; approving twice makes one post.
/// </summary>
public sealed class ApprovedDraftsTests
{
    private static readonly Guid Workspace = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    /// <summary>An interface answered by name for the calls a test makes; any other call throws.</summary>
    public class Stub<T> : DispatchProxy where T : class
    {
        private Dictionary<string, Func<object?[], object?>> _calls = new(StringComparer.Ordinal);

        public static T Of(Dictionary<string, Func<object?[], object?>> calls)
        {
            var proxy = Create<T, Stub<T>>();
            ((Stub<T>)(object)proxy)._calls = calls;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            _calls.TryGetValue(method!.Name, out var call) ? call(args ?? []) : throw new NotSupportedException($"{typeof(T).Name}.{method.Name} is not expected here.");
    }

    /// <summary>The drafts' publishing in memory, with the repository's compare-and-set rules.</summary>
    private sealed class Drafts : IDraftPublishStore
    {
        public readonly Dictionary<Guid, AgentRunDraft> All = [];

        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListUnsettledAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success(All.Values.Where(d => d.ReviewState == DraftReviewStates.Approved
                && d.PublishState is null or DraftPublishStates.WaitingAccount or DraftPublishStates.Scheduling).ToList()));

        public Task<Result<AgentRunDraft>> ClaimPublishAsync(Guid draftId, CancellationToken ct = default)
        {
            if (!All.TryGetValue(draftId, out var draft) || draft.ReviewState != DraftReviewStates.Approved
                || draft.PublishState is not (null or DraftPublishStates.WaitingAccount))
                return Task.FromResult(Result<AgentRunDraft>.Failure("Not claimable.", StoreFailureCodes.Conflict));
            All[draftId] = draft with { PublishState = DraftPublishStates.Scheduling };
            return Task.FromResult(Result<AgentRunDraft>.Success(All[draftId]));
        }

        public Task<Result<AgentRunDraft>> FinishPublishAsync(Guid draftId, FinishDraftPublishCommand command, CancellationToken ct = default)
        {
            if (!All.TryGetValue(draftId, out var draft) || draft.PublishState != DraftPublishStates.Scheduling)
                return Task.FromResult(Result<AgentRunDraft>.Failure("Not being scheduled.", StoreFailureCodes.Conflict));
            All[draftId] = draft with { PublishState = command.State, PublishAt = command.PublishAt, PostId = command.PostId, PublishNote = command.Note };
            return Task.FromResult(Result<AgentRunDraft>.Success(All[draftId]));
        }
    }

    /// <summary>Everything one test's GeekAPI sees: its drafts, its accounts, its posts, the timers armed and the clock.</summary>
    private sealed class World
    {
        public readonly Drafts Drafts = new();
        public readonly List<SocialAccount> Accounts = [];
        public readonly List<Post> Posts = [];
        public readonly List<ScheduledItem> Watched = [];
        public readonly List<Guid> Announced = [];
        public readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero));
        public short PlanHour = 7;

        public ApprovedDrafts Service()
        {
            var accounts = Stub<ISocialAccountStore>.Of(new()
            {
                ["ListAsync"] = _ => Task.FromResult(Result<IReadOnlyList<SocialAccount>>.Success(Accounts.ToList())),
            });
            var posts = Stub<IPostStore>.Of(new()
            {
                ["CreateAsync"] = args =>
                {
                    var command = (NewPostCommand)args[1]!;
                    // GeekRepository's rule: one post under way per draft and account.
                    if (Posts.Any(p => p.DraftId == command.DraftId && p.AccountId == command.AccountId && p.Status == PostStatuses.Scheduled))
                        return Task.FromResult(Result<Post>.Failure("This draft already has a post scheduled or being sent through that account.", StoreFailureCodes.Conflict));
                    if (command.ScheduledFor <= Clock.GetUtcNow())
                        return Task.FromResult(Result<Post>.Failure("A post is scheduled for a time still ahead.", StoreFailureCodes.InvalidRequest));
                    var post = new Post(Guid.NewGuid(), (Guid)args[0]!, command.DraftId, command.Platform, command.PostType, command.Title, command.BodyText,
                        command.MediaId, null, null, PostStatuses.Scheduled, command.ScheduledFor, null, null, Clock.GetUtcNow(), Clock.GetUtcNow(),
                        AccountId: command.AccountId);
                    Posts.Add(post);
                    return Task.FromResult(Result<Post>.Success(post));
                },
                ["ListAsync"] = _ => Task.FromResult(Result<IReadOnlyList<Post>>.Success(Posts.ToList())),
            });
            var plans = Stub<IDailyPostPlanStore>.Of(new()
            {
                ["ListAsync"] = _ => Task.FromResult(Result<IReadOnlyList<DailyPostPlan>>.Success([
                    new DailyPostPlan(Guid.NewGuid(), Workspace, Guid.NewGuid(), "https://www.cometly.com", false, PlanHour, "America/New_York", null,
                        null, null, null, null, null, Clock.GetUtcNow(), Clock.GetUtcNow())])),
            });
            var schedule = Stub<IPublishSchedule>.Of(new()
            {
                ["Sends"] = _ => true,
                ["Watch"] = _ => null,
            });
            var publishingNotifier = Stub<IPublishingNotifier>.Of(new() { ["PostUpdatedAsync"] = _ => Task.CompletedTask });
            var notifier = Stub<IAgentRunNotifier>.Of(new()
            {
                ["DraftUpdatedAsync"] = args =>
                {
                    Announced.Add((Guid)args[1]!);
                    return Task.CompletedTask;
                },
            });
            var scheduler = Stub<IScheduler>.Of(new()
            {
                ["Watch"] = args =>
                {
                    Watched.Add((ScheduledItem)args[0]!);
                    return null;
                },
            });
            // A campaign or daily graphic is never drawn per account, so the Ad drawing is never reached.
            var draftPosts = new DraftPosts(posts, schedule, publishingNotifier, new AccountAds(accounts, null!, null!, null!));
            return new ApprovedDrafts(Drafts, accounts, plans, posts, draftPosts, notifier, scheduler, Clock, NullLogger<ApprovedDrafts>.Instance);
        }

        public AgentRunDraft Approved(string place, DateTimeOffset? plannedAt, DateOnly? plannedFor = null, string method = "campaign_post")
        {
            var draft = new AgentRunDraft(Guid.NewGuid(), Workspace, null, method, place, PostTypes.Graphic, "Never Miss a Lead Again",
                "Dapta answers every call.\n\nGet Your Free AI Assessment\ngeekatyourspot.com", Guid.NewGuid(), null, null, Clock.GetUtcNow(), Clock.GetUtcNow(),
                ReviewState: DraftReviewStates.Approved, PlannedFor: plannedFor ?? DateOnly.FromDateTime(plannedAt!.Value.UtcDateTime), PostKind: DailyPostKinds.Prize,
                Campaign: method == AgentRunDraftMethods.CampaignPost ? "test-week-1" : null, Variant: method == AgentRunDraftMethods.CampaignPost ? "A" : null,
                Callout: method == AgentRunDraftMethods.CampaignPost ? "Every call gets a real answer" : null, PlannedAt: plannedAt);
            Drafts.All[draft.Id] = draft;
            return draft;
        }

        public SocialAccount Connect(string platform, bool demo = false)
        {
            var account = new SocialAccount(Guid.NewGuid(), Workspace, platform, $"{platform}-1", $"Geek @ Your Spot {platform}", demo, true, null, null,
                SocialAccountStatuses.Connected, null, Clock.GetUtcNow(), Clock.GetUtcNow());
            Accounts.Add(account);
            return account;
        }
    }

    [Fact]
    public async Task Approving_schedules_the_draft_on_its_places_account_for_its_slot()
    {
        var world = new World();
        var facebook = world.Connect(SocialAccountPlatforms.Facebook);
        var slot = CampaignVariants.PlannedAt(new DateOnly(2026, 12, 12), CampaignVariants.A, NewYork);
        var draft = world.Approved(PostPlatforms.Facebook, slot);

        var answered = await world.Service().ScheduleAsync(Workspace, [draft], default);

        var post = Assert.Single(world.Posts);
        Assert.Equal((draft.Id, facebook.Id, slot, PostStatuses.Scheduled), (post.DraftId!.Value, post.AccountId!.Value, post.ScheduledFor, post.Status));
        Assert.Equal(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero), slot);
        var settled = Assert.Single(answered);
        Assert.Equal((DraftPublishStates.Scheduled, post.Id, slot), (settled.PublishState, settled.PostId, settled.PublishAt));
        Assert.Contains(draft.Id, world.Announced);
        Assert.Empty(world.Watched);
    }

    [Fact]
    public async Task Approving_twice_or_again_after_a_restart_makes_one_post()
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Instagram);
        var draft = world.Approved(PostPlatforms.Instagram, CampaignVariants.PlannedAt(new DateOnly(2026, 12, 12), CampaignVariants.B, NewYork));
        var service = world.Service();

        await service.ScheduleAsync(Workspace, [draft], default);
        var again = await service.ScheduleAsync(Workspace, [world.Drafts.All[draft.Id]], default);
        await service.AttemptAsync(draft.Id, null, default);

        Assert.Single(world.Posts);
        Assert.Equal(DraftPublishStates.Scheduled, again[0].PublishState);

        // Scheduled by hand before it was approved: that post publishes it, and no second one is made.
        var other = new World();
        var account = other.Connect(SocialAccountPlatforms.Facebook);
        var byHand = other.Approved(PostPlatforms.Facebook, CampaignVariants.PlannedAt(new DateOnly(2026, 12, 13), CampaignVariants.C, NewYork));
        other.Posts.Add(new Post(Guid.NewGuid(), Workspace, byHand.Id, PostPlatforms.Facebook, PostTypes.Graphic, null, "x", null, null, null,
            PostStatuses.Scheduled, byHand.PlannedAt!.Value, null, null, other.Clock.GetUtcNow(), other.Clock.GetUtcNow(), AccountId: account.Id));
        var settled = await other.Service().ScheduleAsync(Workspace, [byHand], default);
        Assert.Single(other.Posts);
        Assert.Equal((DraftPublishStates.Scheduled, other.Posts[0].Id), (settled[0].PublishState, settled[0].PostId));
    }

    [Fact]
    public async Task With_no_account_it_waits_and_is_scheduled_once_the_account_connects()
    {
        var world = new World();
        var slot = CampaignVariants.PlannedAt(new DateOnly(2026, 12, 14), CampaignVariants.B, NewYork);
        var draft = world.Approved(PostPlatforms.LinkedIn, slot);
        // A LinkedIn member profile, or a demo account, is not the LinkedIn Page a daily or campaign draft goes to.
        world.Connect(SocialAccountPlatforms.LinkedInMember);
        world.Connect(SocialAccountPlatforms.LinkedInOrganization, demo: true);
        var service = world.Service();

        var waiting = (await service.ScheduleAsync(Workspace, [draft], default))[0];
        Assert.Equal(DraftPublishStates.WaitingAccount, waiting.PublishState);
        Assert.Contains("No LinkedIn Page account is connected yet", waiting.PublishNote, StringComparison.Ordinal);
        Assert.Empty(world.Posts);
        // Its last look is armed five minutes before its slot.
        Assert.Equal(new ScheduledItem(ApprovedDraftWork.KindName, draft.Id, slot - ApprovedDrafts.FinalCheckLead), Assert.Single(world.Watched));

        // The Planner's read with nothing connected arms nothing; once the Page connects, it is looked at now and scheduled.
        await service.WakeConnectedAsync(Workspace, [world.Drafts.All[draft.Id]], default);
        Assert.Single(world.Watched);
        var page = world.Connect(SocialAccountPlatforms.LinkedInOrganization);
        world.Clock.Advance(TimeSpan.FromDays(1));
        await service.WakeConnectedAsync(Workspace, [world.Drafts.All[draft.Id]], default);
        Assert.Equal(world.Clock.GetUtcNow(), world.Watched[^1].At);

        var scheduled = await service.AttemptAsync(world.Watched[^1].Id, null, default);
        Assert.Equal(DraftPublishStates.Scheduled, scheduled!.PublishState);
        var post = Assert.Single(world.Posts);
        Assert.Equal((page.Id, slot), (post.AccountId!.Value, post.ScheduledFor));
    }

    [Fact]
    public async Task A_slot_that_has_passed_is_missed_and_never_published_late()
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        // Approved at 12:00 UTC on 9 December, an hour after its slot.
        var past = world.Approved(PostPlatforms.Facebook, new DateTimeOffset(2026, 12, 9, 11, 0, 0, TimeSpan.Zero));
        var missed = (await world.Service().ScheduleAsync(Workspace, [past], default))[0];
        Assert.Equal(DraftPublishStates.Missed, missed.PublishState);
        Assert.Contains("is not published", missed.PublishNote, StringComparison.Ordinal);
        Assert.Empty(world.Posts);

        // A slot less than a minute away is missed too: its post could not be armed in time.
        var close = world.Approved(PostPlatforms.Facebook, world.Clock.GetUtcNow().AddSeconds(30));
        Assert.Equal(DraftPublishStates.Missed, (await world.Service().ScheduleAsync(Workspace, [close], default))[0].PublishState);
        Assert.Empty(world.Posts);
    }

    [Fact]
    public async Task A_draft_still_waiting_at_its_last_look_or_connected_after_its_slot_is_missed()
    {
        var world = new World();
        var slot = CampaignVariants.PlannedAt(new DateOnly(2026, 12, 10), CampaignVariants.C, NewYork);
        var draft = world.Approved(PostPlatforms.Instagram, slot);
        var service = world.Service();
        await service.ScheduleAsync(Workspace, [draft], default);

        // The last look, five minutes before its slot, with no account: missed.
        world.Clock.SetUtcNow(slot - ApprovedDrafts.FinalCheckLead);
        var last = await service.AttemptAsync(draft.Id, null, default);
        Assert.Equal(DraftPublishStates.Missed, last!.PublishState);
        Assert.Contains("No Instagram account was connected by its slot", last.PublishNote, StringComparison.Ordinal);

        // Connected after its slot: still missed, and nothing is published.
        world.Connect(SocialAccountPlatforms.Instagram);
        world.Clock.SetUtcNow(slot.AddHours(1));
        await service.WakeConnectedAsync(Workspace, [world.Drafts.All[draft.Id]], default);
        Assert.Null(await service.AttemptAsync(draft.Id, null, default));
        Assert.Empty(world.Posts);

        // A waiting draft whose account connects only after its slot is missed when it is looked at.
        var late = world.Approved(PostPlatforms.Facebook, slot.AddDays(1));
        world.Clock.SetUtcNow(slot.AddDays(1).AddMinutes(-30));
        await service.ScheduleAsync(Workspace, [late], default);
        world.Connect(SocialAccountPlatforms.Facebook);
        world.Clock.SetUtcNow(slot.AddDays(1).AddMinutes(10));
        Assert.Equal(DraftPublishStates.Missed, (await service.AttemptAsync(late.Id, null, default))!.PublishState);
        Assert.Empty(world.Posts);
    }

    [Fact]
    public async Task A_daily_draft_goes_out_at_its_plans_hour_in_new_york()
    {
        var world = new World { PlanHour = 7 };
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Approved(PostPlatforms.Facebook, null, new DateOnly(2026, 12, 10), AgentRunDraftMethods.DailyPost);

        var settled = (await world.Service().ScheduleAsync(Workspace, [draft], default))[0];

        Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero), settled.PublishAt);
        Assert.Equal(settled.PublishAt, Assert.Single(world.Posts).ScheduledFor);
        Assert.Equal(new DateTimeOffset(2026, 7, 10, 11, 0, 0, TimeSpan.Zero), ApprovedDrafts.DailySlot(new DateOnly(2026, 7, 10), 7, "America/New_York"));
    }

    [Fact]
    public async Task Google_business_schedules_when_connected_and_two_accounts_are_refused()
    {
        var world = new World();
        var location = world.Connect(SocialAccountPlatforms.GoogleBusiness);
        var slot = CampaignVariants.PlannedAt(new DateOnly(2026, 12, 15), CampaignVariants.A, NewYork);
        var google = world.Approved(PostPlatforms.GoogleBusiness, slot);
        var scheduled = (await world.Service().ScheduleAsync(Workspace, [google], default))[0];
        Assert.Equal(DraftPublishStates.Scheduled, scheduled.PublishState);
        var post = Assert.Single(world.Posts);
        Assert.Equal((google.Id, location.Id, PostPlatforms.GoogleBusiness, slot), (post.DraftId!.Value, post.AccountId!.Value, post.Platform, post.ScheduledFor));

        world.Connect(SocialAccountPlatforms.Facebook);
        world.Connect(SocialAccountPlatforms.Facebook);
        var two = world.Approved(PostPlatforms.Facebook, CampaignVariants.PlannedAt(new DateOnly(2026, 12, 15), CampaignVariants.B, NewYork));
        var refused = (await world.Service().ScheduleAsync(Workspace, [two], default))[0];
        Assert.Equal(DraftPublishStates.Refused, refused.PublishState);
        Assert.Contains("2 Facebook Page accounts are connected", refused.PublishNote, StringComparison.Ordinal);
        Assert.Single(world.Posts);
    }

    [Fact]
    public async Task Only_approved_daily_and_campaign_drafts_are_scheduled_by_approving()
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var waiting = world.Approved(PostPlatforms.Facebook, CampaignVariants.PlannedAt(new DateOnly(2026, 12, 16), CampaignVariants.A, NewYork)) with
        {
            ReviewState = DraftReviewStates.Waiting,
        };
        world.Drafts.All[waiting.Id] = waiting;
        var answered = await world.Service().ScheduleAsync(Workspace, [waiting], default);
        Assert.Same(waiting, answered[0]);
        Assert.Empty(world.Posts);
    }

    [Fact]
    public async Task At_start_waiting_drafts_are_loaded_one_left_being_scheduled_is_settled_and_an_older_approval_is_left_alone()
    {
        var world = new World();
        var slot = CampaignVariants.PlannedAt(new DateOnly(2026, 12, 11), CampaignVariants.A, NewYork);
        var waiting = world.Approved(PostPlatforms.Instagram, slot) with { PublishState = DraftPublishStates.WaitingAccount, PublishAt = slot };
        world.Drafts.All[waiting.Id] = waiting;
        var fresh = world.Approved(PostPlatforms.Facebook, slot);
        var left = world.Approved(PostPlatforms.LinkedIn, slot) with { PublishState = DraftPublishStates.Scheduling };
        world.Drafts.All[left.Id] = left;
        var made = new Post(Guid.NewGuid(), Workspace, left.Id, PostPlatforms.LinkedIn, PostTypes.Graphic, null, "x", null, null, null,
            PostStatuses.Scheduled, slot, null, null, world.Clock.GetUtcNow(), world.Clock.GetUtcNow(), AccountId: Guid.NewGuid());
        world.Posts.Add(made);

        var services = new ServiceCollection();
        services.AddSingleton<IDraftPublishStore>(world.Drafts);
        services.AddSingleton(Stub<IPostStore>.Of(new() { ["ListAsync"] = _ => Task.FromResult(Result<IReadOnlyList<Post>>.Success(world.Posts.ToList())) }));
        services.AddSingleton(_ => world.Service());
        await using var provider = services.BuildServiceProvider();
        var work = new ApprovedDraftWork(provider.GetRequiredService<IServiceScopeFactory>(), world.Clock, NullLogger<ApprovedDraftWork>.Instance);

        var loaded = await work.LoadAsync(default);

        Assert.True(loaded.IsSuccess);
        Assert.Contains(new ScheduledItem(ApprovedDraftWork.KindName, waiting.Id, slot - ApprovedDrafts.FinalCheckLead), loaded.Value!);
        // Approved before approving scheduled, never looked at: left alone until Jeff approves it again.
        Assert.DoesNotContain(loaded.Value!, item => item.Id == fresh.Id);
        Assert.Equal((DraftPublishStates.Scheduled, made.Id), (world.Drafts.All[left.Id].PublishState, world.Drafts.All[left.Id].PostId));
        Assert.Null(work.TooLate(TimeSpan.FromDays(3)));

        // A timer's look runs the same attempt: the fresh draft has no account, so it waits.
        var claimed = await work.ClaimAsync(new ScheduledItem(ApprovedDraftWork.KindName, fresh.Id, world.Clock.GetUtcNow()), default);
        await using (claimed.Claimed!)
        {
            Assert.True((await claimed.Claimed!.RunAsync(default)).Done);
        }

        Assert.Equal(DraftPublishStates.WaitingAccount, world.Drafts.All[fresh.Id].PublishState);
    }

    // ----- The repository and the routes -----

    private static string Source(params string[] path) => File.ReadAllText(Path.GetFullPath(Path.Combine(
        [AppContext.BaseDirectory, "..", "..", "..", "..", .. path])));

    [Fact]
    public void The_claim_is_one_compare_and_set_and_a_day_written_again_waits_afresh()
    {
        var repository = Source("GeekRepository", "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs");
        var claim = Regex.Match(repository, @"ClaimPublishAsync\(Guid draftId.*?RETURNING", RegexOptions.Singleline).Value;
        Assert.Contains("SET publish_state = '{DraftPublishStates.Scheduling}'", claim, StringComparison.Ordinal);
        Assert.Contains("AND (publish_state IS NULL OR publish_state = '{DraftPublishStates.WaitingAccount}')", claim, StringComparison.Ordinal);
        Assert.Contains("AND {Unsettled}", claim, StringComparison.Ordinal);
        var finish = Regex.Match(repository, @"FinishPublishAsync\(Guid draftId.*?RETURNING", RegexOptions.Singleline).Value;
        Assert.Contains("AND publish_state = '{DraftPublishStates.Scheduling}'", finish, StringComparison.Ordinal);
        // Both upserts (a daily day and a campaign day written or drawn again) clear the publishing with the approval.
        Assert.Equal(2, Regex.Matches(repository, @"reviewed_at = NULL,\s+publish_state = NULL,\s+publish_at = NULL,\s+post_id = NULL,\s+publish_note = NULL,").Count);
    }

    [Fact]
    public void Every_approve_route_schedules_and_the_planners_read_looks_again()
    {
        var controller = Source("GeekAPI", "Controllers", "ContentCreator", "MultiAgent", "DailyPostsController.cs");
        var one = Regex.Match(controller, @"\[HttpPost\(""drafts/\{draftId:guid\}/approve""\)\](.*?)\n    \}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("approvedDrafts.ScheduleAsync(workspace.Id, [approved.Value!], ct)", one, StringComparison.Ordinal);
        var range = Regex.Match(controller, @"\[HttpPost\(""drafts/approve-range""\)\](.*?)\n    \}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("approvedDrafts.ScheduleAsync(workspace.Id, approved.Value!, ct)", range, StringComparison.Ordinal);
        var runs = Source("GeekAPI", "Controllers", "ContentCreator", "MultiAgent", "MultiAgentRunsController.cs");
        Assert.Contains("approvedDrafts.WakeConnectedAsync(workspace.Id, listed.Value!, ct)", runs, StringComparison.Ordinal);
        // The Planner's Schedule and an approval schedule through the same code.
        var posts = Source("GeekAPI", "Controllers", "Publishing", "PostsController.cs");
        Assert.Contains("draftPosts.ScheduleAsync(workspace.Id, draft, accountId, scheduledFor, youTube, ct)", posts, StringComparison.Ordinal);
    }

    [Fact]
    public void Migration_0133_only_adds_the_publish_columns_and_their_checks()
    {
        var script = Regex.Replace(Source("GeekRepository", "Migrations", "Sql", "0133_draft_publish_state.sql"), @"--[^\n]*", string.Empty);
        Assert.DoesNotMatch(new Regex(@"\b(DROP\s+(TABLE|COLUMN|INDEX)|DELETE\s+FROM|UPDATE\s+[\w.]+\s+SET|TRUNCATE|RENAME|ALTER\s+COLUMN)\b", RegexOptions.IgnoreCase), script);
        foreach (var column in new[] { "publish_state varchar(16)", "publish_at timestamptz", "post_id uuid", "publish_note text" })
            Assert.Contains($"ADD COLUMN IF NOT EXISTS {column} NULL", script, StringComparison.Ordinal);
        foreach (Match dropped in Regex.Matches(script, @"DROP CONSTRAINT IF EXISTS (\w+)"))
            Assert.Contains($"ADD CONSTRAINT {dropped.Groups[1].Value} CHECK", script, StringComparison.Ordinal);
        var states = Regex.Match(script, @"publish_state IN \(([^)]*)\)").Groups[1].Value;
        Assert.Equal(DraftPublishStates.All.Order(StringComparer.Ordinal), Regex.Matches(states, "'([^']*)'").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
    }
}
