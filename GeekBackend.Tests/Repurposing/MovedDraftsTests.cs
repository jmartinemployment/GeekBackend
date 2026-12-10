using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.HttpClients;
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
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// A draft dragged to another time on the Planner's calendar (Jeff, 10 Dec 2026: "can you make the calendar drag and drop"), end to end
/// over in-memory stores: nothing here reaches a database, a network or a real draft. The in-memory store follows GeekRepository's
/// RescheduleAsync step for step, through the same <see cref="RescheduleLimits"/> rules the repository calls; the SQL around those rules
/// is held by the source tests at the end. A waiting draft moves; a scheduled one moves its own post, never making a second; an approved
/// one not yet scheduled is scheduled again for its new time; a time that has passed, a post sent or being sent, and a slot another draft
/// holds are refused with nothing moved.
/// </summary>
public sealed class MovedDraftsTests
{
    private static readonly Guid Workspace = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    private static Dictionary<string, Func<object?[], object?>> Calls(params (string Name, Func<object?[], object?> Call)[] calls) =>
        calls.ToDictionary(c => c.Name, c => c.Call, StringComparer.Ordinal);

    /// <summary>An instant in New York on <paramref name="day"/> at <paramref name="hour"/>:<paramref name="minute"/>.</summary>
    private static DateTimeOffset At(DateOnly day, int hour, int minute = 0)
    {
        var wall = day.ToDateTime(new TimeOnly(hour, minute), DateTimeKind.Unspecified);
        return new DateTimeOffset(wall, NewYork.GetUtcOffset(wall)).ToUniversalTime();
    }

    private static readonly DateOnly Friday = new(2026, 12, 11);
    private static readonly DateOnly Saturday = new(2026, 12, 12);
    private static readonly DateOnly Sunday = new(2026, 12, 13);

    /// <summary>Everything one test's GeekAPI and GeekRepository see: drafts, posts, accounts, plans, the timers armed and the clock.</summary>
    private sealed class World
    {
        public readonly Dictionary<Guid, AgentRunDraft> Drafts = [];
        public readonly List<Post> Posts = [];
        public readonly List<SocialAccount> Accounts = [];
        public readonly List<DailyPostPlan> Plans = [];
        public readonly List<ScheduledItem> Watched = [];
        public readonly List<SenderPost> PostsWatched = [];
        public readonly List<Guid> DraftsAnnounced = [];
        public readonly List<Guid> PostsAnnounced = [];
        public int StoreMoves;
        // Thursday 10 December 2026, 7:00 AM in New York.
        public readonly FakeTimeProvider Clock = new(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero));

        private static Result<T> Fail<T>(string error, string code) => Result<T>.Failure(error, code);

        /// <summary>GeekRepository's RescheduleAsync, in memory, in its order and through its rules.</summary>
        private Result<RescheduledDraft> Reschedule(Guid workspaceId, Guid draftId, RescheduleDraftCommand command)
        {
            StoreMoves++;
            if (RescheduleLimits.Problem(command) is { } problem) return Fail<RescheduledDraft>(problem, StoreFailureCodes.InvalidRequest);
            if (!Drafts.TryGetValue(draftId, out var draft) || draft.WorkspaceId != workspaceId)
                return Fail<RescheduledDraft>("No draft of yours has that id.", StoreFailureCodes.NotFound);
            if (RescheduleLimits.DraftRefusal(draft) is { } refusal) return Fail<RescheduledDraft>(refusal.Words, refusal.Code);
            if (command.PlannedAt <= Clock.GetUtcNow())
                return Fail<RescheduledDraft>("That time has passed. A draft is moved to a time still ahead.", StoreFailureCodes.InvalidRequest);
            if (Drafts.Values.Any(other => RescheduleLimits.HoldsSlot(other, draft, command.PlannedFor, command.PlannedAt)))
                return Fail<RescheduledDraft>(RescheduleLimits.SlotTaken(draft, command.PlannedFor), StoreFailureCodes.Conflict);

            Post? moved = null;
            if (draft.PublishState == DraftPublishStates.Scheduled && draft.PostId is { } postId
                && Posts.FirstOrDefault(p => p.Id == postId && p.DraftId == draftId) is { } post)
            {
                if (RescheduleLimits.PostRefusal(post) is { } cannot) return Fail<RescheduledDraft>(cannot, StoreFailureCodes.Conflict);
                moved = post with { ScheduledFor = command.PlannedAt };
                Posts[Posts.IndexOf(post)] = moved;
            }

            var (state, publishAt, newPostId, note) = RescheduleLimits.PublishingAfterMove(draft, command.PlannedAt, moved?.Id, command.MovedPostNote);
            Drafts[draftId] = draft with
            {
                PlannedFor = command.PlannedFor, PlannedAt = command.PlannedAt, PublishState = state, PublishAt = publishAt, PostId = newPostId, PublishNote = note,
            };
            return Result<RescheduledDraft>.Success(new RescheduledDraft(Drafts[draftId], moved));
        }

        /// <summary>Approving's claim and finish, with the repository's compare-and-set rules.</summary>
        private sealed class Publish(World world) : IDraftPublishStore
        {
            public Task<Result<IReadOnlyList<AgentRunDraft>>> ListUnsettledAsync(CancellationToken ct = default) => throw new NotSupportedException();

            public Task<Result<AgentRunDraft>> ClaimPublishAsync(Guid draftId, CancellationToken ct = default)
            {
                if (!world.Drafts.TryGetValue(draftId, out var draft) || draft.ReviewState != DraftReviewStates.Approved
                    || draft.PublishState is not (null or DraftPublishStates.WaitingAccount))
                    return Task.FromResult(Result<AgentRunDraft>.Failure("Not claimable.", StoreFailureCodes.Conflict));
                world.Drafts[draftId] = draft with { PublishState = DraftPublishStates.Scheduling };
                return Task.FromResult(Result<AgentRunDraft>.Success(world.Drafts[draftId]));
            }

            public Task<Result<AgentRunDraft>> FinishPublishAsync(Guid draftId, FinishDraftPublishCommand command, CancellationToken ct = default)
            {
                if (!world.Drafts.TryGetValue(draftId, out var draft) || draft.PublishState != DraftPublishStates.Scheduling)
                    return Task.FromResult(Result<AgentRunDraft>.Failure("Not being scheduled.", StoreFailureCodes.Conflict));
                world.Drafts[draftId] = draft with { PublishState = command.State, PublishAt = command.PublishAt, PostId = command.PostId, PublishNote = command.Note };
                return Task.FromResult(Result<AgentRunDraft>.Success(world.Drafts[draftId]));
            }
        }

        public (MovedDrafts Moves, ApprovedDrafts Approvals) Services()
        {
            var accounts = ApprovedDraftsTests.Stub<ISocialAccountStore>.Of(Calls(
                ("ListAsync", _ => Task.FromResult(Result<IReadOnlyList<SocialAccount>>.Success(Accounts.ToList())))));
            var posts = ApprovedDraftsTests.Stub<IPostStore>.Of(Calls(
                ("CreateAsync", args =>
                {
                    var command = (NewPostCommand)args[1]!;
                    // GeekRepository's rule: one post under way per draft and account.
                    if (Posts.Any(p => p.DraftId == command.DraftId && p.AccountId == command.AccountId && PostStatuses.UnderWay.Contains(p.Status)))
                        return Task.FromResult(Result<Post>.Failure("This draft already has a post scheduled or being sent through that account.", StoreFailureCodes.Conflict));
                    if (command.ScheduledFor <= Clock.GetUtcNow())
                        return Task.FromResult(Result<Post>.Failure("That time has passed.", StoreFailureCodes.InvalidRequest));
                    var post = new Post(Guid.NewGuid(), (Guid)args[0]!, command.DraftId, command.Platform, command.PostType, command.Title, command.BodyText,
                        command.MediaId, null, null, PostStatuses.Scheduled, command.ScheduledFor, null, null, Clock.GetUtcNow(), Clock.GetUtcNow(),
                        AccountId: command.AccountId);
                    Posts.Add(post);
                    return Task.FromResult(Result<Post>.Success(post));
                }),
                ("ListAsync", args => Task.FromResult(Result<IReadOnlyList<Post>>.Success(
                    Posts.Where(p => args[1] is not string status || p.Status == status).ToList()))),
                ("GetAsync", args => Task.FromResult(Posts.FirstOrDefault(p => p.Id == (Guid)args[1]!) is { } found
                    ? Result<Post>.Success(found)
                    : Result<Post>.Failure("No post has that id.", StoreFailureCodes.NotFound)))));
            var plans = ApprovedDraftsTests.Stub<IDailyPostPlanStore>.Of(Calls(
                ("ListAsync", _ => Task.FromResult(Result<IReadOnlyList<DailyPostPlan>>.Success(Plans.ToList())))));
            var schedule = ApprovedDraftsTests.Stub<IPublishSchedule>.Of(Calls(
                ("Sends", args => (string)args[0]! != PostPlatforms.GoogleBusiness),
                ("Watch", args =>
                {
                    PostsWatched.Add((SenderPost)args[0]!);
                    return null;
                })));
            var postNotifier = ApprovedDraftsTests.Stub<IPublishingNotifier>.Of(Calls(
                ("PostUpdatedAsync", args =>
                {
                    PostsAnnounced.Add((Guid)args[1]!);
                    return Task.CompletedTask;
                })));
            var notifier = ApprovedDraftsTests.Stub<IAgentRunNotifier>.Of(Calls(
                ("DraftUpdatedAsync", args =>
                {
                    DraftsAnnounced.Add((Guid)args[1]!);
                    return Task.CompletedTask;
                })));
            var scheduler = ApprovedDraftsTests.Stub<IScheduler>.Of(Calls(
                ("Watch", args =>
                {
                    Watched.Add((ScheduledItem)args[0]!);
                    return null;
                })));
            var drafts = ApprovedDraftsTests.Stub<IAgentRunDraftStore>.Of(Calls(
                ("GetAsync", args => Task.FromResult(Drafts.TryGetValue((Guid)args[1]!, out var found) && found.WorkspaceId == (Guid)args[0]!
                    ? Result<AgentRunDraft>.Success(found)
                    : Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound)))));
            var daily = ApprovedDraftsTests.Stub<IDailyDraftStore>.Of(Calls(
                ("RescheduleAsync", args => Task.FromResult(Reschedule((Guid)args[0]!, (Guid)args[1]!, (RescheduleDraftCommand)args[2]!)))));

            // A campaign or daily graphic is never drawn per account, so the Ad drawing is never reached.
            var draftPosts = new DraftPosts(posts, schedule, postNotifier, new AccountAds(accounts, null!, null!, null!));
            var approvals = new ApprovedDrafts(new Publish(this), accounts, plans, posts, draftPosts, notifier, scheduler, Clock, NullLogger<ApprovedDrafts>.Instance);
            var moves = new MovedDrafts(drafts, daily, plans, posts, accounts, schedule, postNotifier, notifier, approvals, Clock, NullLogger<MovedDrafts>.Instance);
            return (moves, approvals);
        }

        public MovedDrafts Moves() => Services().Moves;

        public AgentRunDraft Campaign(string place, DateTimeOffset plannedAt, string variant = CampaignVariants.A, string review = DraftReviewStates.Waiting)
        {
            var draft = new AgentRunDraft(Guid.NewGuid(), Workspace, null, AgentRunDraftMethods.CampaignPost, place, PostTypes.Graphic, "Never Miss a Lead Again",
                "Dapta answers every call.", Guid.NewGuid(), null, null, Clock.GetUtcNow(), Clock.GetUtcNow(),
                ReviewState: review, PlannedFor: RescheduleLimits.DayOf(plannedAt), PostKind: DailyPostKinds.Prize, Campaign: "test-week-1", Variant: variant,
                Callout: "Every call gets a real answer", Tool: "Dapta", UseCase: "Missed calls", PlannedAt: plannedAt);
            Drafts[draft.Id] = draft;
            return draft;
        }

        public AgentRunDraft Daily(string place, DateOnly day, string review = DraftReviewStates.Waiting)
        {
            var draft = new AgentRunDraft(Guid.NewGuid(), Workspace, null, AgentRunDraftMethods.DailyPost, place, PostTypes.Graphic, "Stop Losing Calls",
                "Every call answered.", Guid.NewGuid(), null, null, Clock.GetUtcNow(), Clock.GetUtcNow(),
                ReviewState: review, PlannedFor: day, PostKind: DailyPostKinds.On(day));
            Drafts[draft.Id] = draft;
            return draft;
        }

        public SocialAccount Connect(string platform)
        {
            var account = new SocialAccount(Guid.NewGuid(), Workspace, platform, $"{platform}-1", $"Geek @ Your Spot {platform}", false, true, null, null,
                SocialAccountStatuses.Connected, null, Clock.GetUtcNow(), Clock.GetUtcNow());
            Accounts.Add(account);
            return account;
        }

        public void Plan(bool enabled, DateOnly? lastDay, string? lastState = DailyPostPlanStates.Ready) =>
            Plans.Add(new DailyPostPlan(Guid.NewGuid(), Workspace, Guid.NewGuid(), "https://www.dapta.ai", enabled, 7, "America/New_York", null,
                lastDay, lastState, null, null, null, Clock.GetUtcNow(), Clock.GetUtcNow()));
    }

    // ----- A draft waiting for approval -----

    [Fact]
    public async Task A_waiting_campaign_draft_moves_to_its_new_day_and_time()
    {
        var world = new World();
        var draft = world.Campaign(PostPlatforms.Facebook, At(Saturday, 9));
        var to = At(Sunday, 18);

        var moved = await world.Moves().MoveAsync(Workspace, draft.Id, to, default);

        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal((to, Sunday), (moved.Value!.PlannedAt!.Value, moved.Value.PlannedFor!.Value));
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 23, 0, 0, TimeSpan.Zero), to);
        Assert.Equal(DraftReviewStates.Waiting, moved.Value.ReviewState);
        Assert.Null(moved.Value.PublishState);
        Assert.Equal(moved.Value, world.Drafts[draft.Id]);
        Assert.Empty(world.Posts);
        Assert.Empty(world.PostsWatched);
        Assert.Contains(draft.Id, world.DraftsAnnounced);
    }

    [Fact]
    public async Task A_waiting_daily_draft_takes_a_time_of_its_own_on_its_day()
    {
        var world = new World();
        var draft = world.Daily(PostPlatforms.Instagram, Friday);
        Assert.Null(draft.PlannedAt);

        var moved = await world.Moves().MoveAsync(Workspace, draft.Id, At(Friday, 12, 30), default);

        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal((At(Friday, 12, 30), Friday), (moved.Value!.PlannedAt!.Value, moved.Value.PlannedFor!.Value));
    }

    // ----- An approved draft -----

    [Fact]
    public async Task An_approved_scheduled_draft_moves_its_own_post_to_the_new_time_and_never_makes_a_second()
    {
        var world = new World();
        var facebook = world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, At(Saturday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        var scheduled = (await approvals.ScheduleAsync(Workspace, [draft], default))[0];
        var post = Assert.Single(world.Posts);
        Assert.Equal((DraftPublishStates.Scheduled, post.Id, At(Saturday, 9)), (scheduled.PublishState, scheduled.PostId, post.ScheduledFor));

        var to = At(Saturday, 18);
        var moved = await moves.MoveAsync(Workspace, draft.Id, to, default);

        Assert.True(moved.IsSuccess, moved.Error);
        // The same post, through the same account, at the new time: nothing at the old time, and no second post.
        var after = Assert.Single(world.Posts);
        Assert.Equal((post.Id, facebook.Id, PostStatuses.Scheduled, to), (after.Id, after.AccountId!.Value, after.Status, after.ScheduledFor));
        Assert.Equal((DraftPublishStates.Scheduled, post.Id, to, to), (moved.Value!.PublishState, moved.Value.PostId, moved.Value.PublishAt, moved.Value.PlannedAt));
        Assert.Equal($"Scheduled on {facebook.DisplayName} for Sat 12 Dec, 6:00 PM ET.", moved.Value.PublishNote);
        // Its send timer is armed for the new time on this instance, and the post and the draft are announced.
        Assert.Equal(new SenderPost(post.Id, Workspace, PostStatuses.Scheduled, PostPlatforms.Facebook, PostTypes.Graphic, to, null, null), world.PostsWatched[^1]);
        Assert.Contains(post.Id, world.PostsAnnounced);
        Assert.Contains(draft.Id, world.DraftsAnnounced);

        // Approving it again afterwards finds it scheduled and makes nothing.
        await approvals.ScheduleAsync(Workspace, [world.Drafts[draft.Id]], default);
        Assert.Single(world.Posts);
    }

    [Fact]
    public async Task An_approved_daily_draft_moves_its_post_from_the_plans_hour_to_its_new_time()
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Instagram);
        var draft = world.Daily(PostPlatforms.Instagram, Friday, DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        // No plan: a daily draft goes out at 7:00 AM in New York.
        Assert.Equal(At(Friday, 7), Assert.Single(world.Posts).ScheduledFor);

        var moved = await moves.MoveAsync(Workspace, draft.Id, At(Friday, 12, 30), default);

        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal(At(Friday, 12, 30), Assert.Single(world.Posts).ScheduledFor);
        Assert.Equal((At(Friday, 12, 30), Friday, DraftPublishStates.Scheduled), (moved.Value!.PublishAt!.Value, moved.Value.PlannedFor!.Value, moved.Value.PublishState));
    }

    [Fact]
    public async Task An_approved_draft_waiting_for_its_account_is_looked_at_again_for_its_new_time()
    {
        var world = new World();
        var draft = world.Campaign(PostPlatforms.LinkedIn, At(Saturday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        Assert.Equal(DraftPublishStates.WaitingAccount, (await approvals.ScheduleAsync(Workspace, [draft], default))[0].PublishState);

        // Still no account: it waits for its new time, its note names that time, and its last look is armed before it.
        var to = At(Sunday, 12, 30);
        var waiting = await moves.MoveAsync(Workspace, draft.Id, to, default);
        Assert.Equal((DraftPublishStates.WaitingAccount, to), (waiting.Value!.PublishState, waiting.Value.PublishAt!.Value));
        Assert.Contains("Sun 13 Dec, 12:30 PM ET", waiting.Value.PublishNote, StringComparison.Ordinal);
        Assert.Equal(new ScheduledItem(ApprovedDraftWork.KindName, draft.Id, to - ApprovedDrafts.FinalCheckLead), world.Watched[^1]);
        Assert.Empty(world.Posts);

        // The Page connected since: moving it schedules it for its new time, once.
        var page = world.Connect(SocialAccountPlatforms.LinkedInOrganization);
        var later = At(Sunday, 18);
        var scheduled = await moves.MoveAsync(Workspace, draft.Id, later, default);
        var post = Assert.Single(world.Posts);
        Assert.Equal((page.Id, later), (post.AccountId!.Value, post.ScheduledFor));
        Assert.Equal((DraftPublishStates.Scheduled, post.Id), (scheduled.Value!.PublishState, scheduled.Value.PostId));
    }

    [Fact]
    public async Task A_scheduled_draft_whose_post_is_gone_is_scheduled_again_at_its_new_time()
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, At(Saturday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        // Unscheduled in the Planner's list: the post is deleted and the draft still names it.
        var gone = Assert.Single(world.Posts);
        world.Posts.Clear();

        var to = At(Saturday, 12, 30);
        var moved = await moves.MoveAsync(Workspace, draft.Id, to, default);

        var post = Assert.Single(world.Posts);
        Assert.NotEqual(gone.Id, post.Id);
        Assert.Equal(to, post.ScheduledFor);
        Assert.Equal((DraftPublishStates.Scheduled, post.Id, to), (moved.Value!.PublishState, moved.Value.PostId, moved.Value.PublishAt));
    }

    // ----- Refusals: nothing moves -----

    [Fact]
    public async Task A_time_that_has_passed_or_is_under_a_minute_away_is_refused()
    {
        var world = new World();
        var draft = world.Campaign(PostPlatforms.Facebook, At(Saturday, 9));
        var moves = world.Moves();

        var past = await moves.MoveAsync(Workspace, draft.Id, world.Clock.GetUtcNow().AddHours(-1), default);
        var close = await moves.MoveAsync(Workspace, draft.Id, world.Clock.GetUtcNow().AddSeconds(30), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, past.ErrorCode);
        Assert.Contains("has passed or is less than a minute away", past.Error, StringComparison.Ordinal);
        Assert.Equal(StoreFailureCodes.InvalidRequest, close.ErrorCode);
        Assert.Equal(0, world.StoreMoves);
        Assert.Equal(draft, world.Drafts[draft.Id]);
        Assert.Empty(world.DraftsAnnounced);
    }

    [Theory]
    [InlineData(PostStatuses.Published, "Its post was already published")]
    [InlineData(PostStatuses.Publishing, "Its post is being sent right now")]
    [InlineData(PostStatuses.Failed, "Its post failed: The token expired.")]
    public async Task A_draft_whose_post_was_sent_is_being_sent_or_failed_is_not_moved(string status, string words)
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, At(Saturday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        var post = Assert.Single(world.Posts);
        world.Posts[0] = post with { Status = status, ErrorMessage = status == PostStatuses.Failed ? "The token expired." : null };
        var before = world.Drafts[draft.Id];
        var watched = world.PostsWatched.Count;

        var refused = await moves.MoveAsync(Workspace, draft.Id, At(Sunday, 18), default);

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.StartsWith(words, refused.Error, StringComparison.Ordinal);
        Assert.Equal(before, world.Drafts[draft.Id]);
        Assert.Equal(At(Saturday, 9), Assert.Single(world.Posts).ScheduledFor);
        Assert.Equal(watched, world.PostsWatched.Count);
    }

    [Theory]
    [InlineData(DraftReviewStates.Rewriting, null, "This draft is being rewritten.")]
    [InlineData(DraftReviewStates.Stopped, null, "This draft was stopped by its checks.")]
    [InlineData(DraftReviewStates.Approved, DraftPublishStates.Scheduling, "This draft is being scheduled right now.")]
    [InlineData(DraftReviewStates.Approved, DraftPublishStates.Missed, "This draft's time passed before it could be scheduled")]
    public async Task A_draft_being_rewritten_stopped_being_scheduled_or_missed_is_not_moved(string review, string? publish, string words)
    {
        var world = new World();
        var draft = world.Campaign(PostPlatforms.Instagram, At(Saturday, 9), review: review) with
        {
            PublishState = publish, PublishAt = publish is null ? null : At(Saturday, 9),
        };
        world.Drafts[draft.Id] = draft;

        var refused = await world.Moves().MoveAsync(Workspace, draft.Id, At(Sunday, 9), default);

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.StartsWith(words, refused.Error, StringComparison.Ordinal);
        Assert.Equal(draft, world.Drafts[draft.Id]);
    }

    [Fact]
    public async Task A_slot_another_draft_of_the_campaign_holds_for_that_place_is_refused()
    {
        var world = new World();
        var nine = world.Campaign(PostPlatforms.Facebook, At(Saturday, 9), CampaignVariants.A);
        world.Campaign(PostPlatforms.Facebook, At(Saturday, 12, 30), CampaignVariants.B);
        var instagram = world.Campaign(PostPlatforms.Instagram, At(Saturday, 9), CampaignVariants.A);
        var moves = world.Moves();

        var refused = await moves.MoveAsync(Workspace, nine.Id, At(Saturday, 12, 30), default);

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.Equal("Campaign test-week-1 already has a draft for this place at that time on Saturday 12 December, so this one was not moved.", refused.Error);
        Assert.Equal(At(Saturday, 9), world.Drafts[nine.Id].PlannedAt);
        // Another place at that time is its own slot.
        Assert.True((await moves.MoveAsync(Workspace, instagram.Id, At(Saturday, 12, 30), default)).IsSuccess);
    }

    [Fact]
    public async Task A_daily_draft_is_not_moved_onto_a_day_that_has_its_place_or_that_its_plan_still_writes()
    {
        var world = new World();
        world.Plan(enabled: true, lastDay: Saturday);
        var friday = world.Daily(PostPlatforms.Facebook, Friday);
        world.Daily(PostPlatforms.Facebook, Saturday);
        var moves = world.Moves();

        // Saturday already has its Facebook daily post: one daily post for each place each day.
        var taken = await moves.MoveAsync(Workspace, friday.Id, At(Saturday, 18), default);
        Assert.Equal(StoreFailureCodes.Conflict, taken.ErrorCode);
        Assert.Equal("Saturday 12 December already has its daily post for this place, and a day has one daily post for each place, so this one was not moved.", taken.Error);

        // Sunday is not written yet: writing it would replace its Facebook daily post, so the draft is not moved there.
        var over = await moves.MoveAsync(Workspace, friday.Id, At(Sunday, 9), default);
        Assert.Equal(StoreFailureCodes.Conflict, over.ErrorCode);
        Assert.Contains("Sunday 13 December's daily posts are not written yet", over.Error, StringComparison.Ordinal);
        Assert.Contains("Facebook Page daily post", over.Error, StringComparison.Ordinal);
        Assert.Equal(friday, world.Drafts[friday.Id]);

        // With the plan off, nothing writes Sunday, so it moves.
        var off = new World();
        off.Plan(enabled: false, lastDay: Saturday);
        var draft = off.Daily(PostPlatforms.Facebook, Friday);
        var moved = await off.Moves().MoveAsync(Workspace, draft.Id, At(Sunday, 9), default);
        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal(Sunday, moved.Value!.PlannedFor);
    }

    [Fact]
    public void The_day_is_read_in_new_york_and_the_store_refuses_a_day_that_is_not_the_times()
    {
        // 03:30 UTC on Saturday is still Friday evening in New York.
        var lateFriday = new DateTimeOffset(2026, 12, 12, 3, 30, 0, TimeSpan.Zero);
        Assert.Equal(Friday, RescheduleLimits.DayOf(lateFriday));
        Assert.Null(RescheduleLimits.Problem(new RescheduleDraftCommand(lateFriday, Friday)));
        // GeekRepository reads the day with no time zone: within fourteen hours of the instant's UTC date, never a day further off.
        Assert.Equal("A moved draft's day is the day its new time falls on.",
            RescheduleLimits.Problem(new RescheduleDraftCommand(lateFriday, Sunday)));
        Assert.Equal("A moved draft's day is the day its new time falls on.",
            RescheduleLimits.Problem(new RescheduleDraftCommand(lateFriday, Friday.AddDays(-1))));
        Assert.NotNull(RescheduleLimits.Problem(null));
        // Nothing GeekRepository calls for a move reads a time zone.
        var repository = RepositoryMove();
        Assert.DoesNotContain("DayOf", repository, StringComparison.Ordinal);
        Assert.DoesNotContain("TimeZoneInfo", repository, StringComparison.Ordinal);
        var problem = Regex.Match(RescheduleSource(), @"public static string\? Problem\(RescheduleDraftCommand\? command\).*?\n    \}", RegexOptions.Singleline).Value;
        Assert.NotEmpty(problem);
        Assert.DoesNotContain("DayOf", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void No_sentence_a_move_answers_carries_a_dash()
    {
        var sentences = new[] { Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "MovedDrafts.cs"), RescheduleSource(), RepositoryMove() }
            .SelectMany(text => Regex.Matches(text, "\\$?\"(?:[^\"\\\\]|\\\\.)*\"").Select(m => m.Value))
            .ToList();
        Assert.NotEmpty(sentences);
        Assert.DoesNotContain(sentences, s => s.Contains('\u2014') || s.Contains('\u2013') || s.Contains(" - ", StringComparison.Ordinal));
    }

    // ----- The repository, the routes and the migration -----

    private static string Source(params string[] path) => File.ReadAllText(Path.GetFullPath(Path.Combine(
        [AppContext.BaseDirectory, "..", "..", "..", "..", .. path])));

    private static string RescheduleSource() =>
        Regex.Match(Source("GeekApplication", "Models", "ContentCreator", "MultiAgent", "DailyPostRecords.cs"),
            @"public sealed record RescheduleDraftCommand.*?\n}\n", RegexOptions.Singleline).Value;

    private static string RepositoryMove() =>
        Regex.Match(Source("GeekRepository", "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs"),
            @"public async Task<Result<RescheduledDraft>> RescheduleAsync.*?\n    \}\n", RegexOptions.Singleline).Value;

    [Fact]
    public void The_repository_moves_the_draft_and_its_post_in_one_transaction_with_both_locked()
    {
        var move = RepositoryMove();
        Assert.NotEmpty(move);
        Assert.Contains("ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct)", move, StringComparison.Ordinal);
        Assert.Contains("RescheduleLimits.DraftRefusal(draft)", move, StringComparison.Ordinal);
        Assert.Contains("RescheduleLimits.PostRefusal(post.ToModel())", move, StringComparison.Ordinal);
        Assert.Contains("RescheduleLimits.PublishingAfterMove(draft, command.PlannedAt, moved?.Id, command.MovedPostNote)", move, StringComparison.Ordinal);
        Assert.Contains("FROM geek_publishing.posts WHERE id = @postId AND workspace_id = @workspaceId FOR UPDATE;", move, StringComparison.Ordinal);
        // The post's time is moved by a compare-and-set on its state, before the draft is written and the one commit.
        var post = move.IndexOf("SET scheduled_for = @at", StringComparison.Ordinal);
        var draft = move.IndexOf("SET planned_for = @plannedFor::date", StringComparison.Ordinal);
        var commit = move.IndexOf("await tx.CommitAsync(ct);", StringComparison.Ordinal);
        Assert.True(post > 0 && draft > post && commit > draft, "The post is moved, then the draft, then one commit.");
        Assert.Contains("AND status = 'scheduled'", move[post..draft], StringComparison.Ordinal);
        Assert.Contains("AND prepared_at IS NULL", move[post..draft], StringComparison.Ordinal);
        Assert.Single(Regex.Matches(move, @"CommitAsync"));
        Assert.Contains("SELECT @at > now();", move, StringComparison.Ordinal);
        Assert.Contains("PostgresErrorCodes.UniqueViolation", move, StringComparison.Ordinal);
    }

    [Fact]
    public void The_slot_check_reads_the_same_columns_as_the_drafts_unique_indexes()
    {
        var repository = Source("GeekRepository", "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs");
        var check = Regex.Match(repository, @"private static async Task<bool> SlotTakenAsync.*?\n    \}", RegexOptions.Singleline).Value;
        Assert.Contains("@daily AND planned_for = @plannedFor::date", check, StringComparison.Ordinal);
        Assert.Contains("NOT @daily AND campaign = @Campaign AND planned_at = @at", check, StringComparison.Ordinal);
        Assert.Contains("AND platform = @Platform", check, StringComparison.Ordinal);
        Assert.Contains("AND method = @Method", check, StringComparison.Ordinal);
        Assert.Contains("AND id <> @Id", check, StringComparison.Ordinal);

        static string OneLine(string text) => Regex.Replace(text, @"\s+", " ");
        Assert.Contains("ux_agent_run_drafts_daily_place ON content_creator.agent_run_drafts (workspace_id, planned_for, platform) WHERE method = 'daily_post';",
            OneLine(Source("GeekRepository", "Migrations", "Sql", "0127_daily_post_drafts.sql")), StringComparison.Ordinal);
        Assert.Contains("ux_agent_run_drafts_campaign_slot ON content_creator.agent_run_drafts (workspace_id, campaign, planned_at, platform) WHERE method = 'campaign_post';",
            OneLine(Source("GeekRepository", "Migrations", "Sql", "0131_campaign_drafts.sql")), StringComparison.Ordinal);
    }

    [Fact]
    public void Each_route_moves_through_the_one_path()
    {
        var api = Source("GeekAPI", "Controllers", "ContentCreator", "MultiAgent", "DailyPostsController.cs");
        var route = Regex.Match(api, @"\[HttpPost\(""drafts/\{draftId:guid\}/reschedule""\)\](.*?)\n    \}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("movedDrafts.MoveAsync(workspace!.Id, draftId, plannedAt, ct)", route, StringComparison.Ordinal);
        Assert.Contains("OperatorAsync(ct)", route, StringComparison.Ordinal);

        var repository = Source("GeekRepository", "Controllers", "ContentCreator", "MultiAgent", "AgentRunStoreControllers.cs");
        var store = Regex.Match(repository, @"\[HttpPost\(""\{draftId:guid\}/reschedule""\)\](.*?)\n    \}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("daily.RescheduleAsync(workspaceId, draftId, command, ct)", store, StringComparison.Ordinal);

        Assert.Contains("services.AddScoped<MovedDrafts>();", Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "DailyPostRegistration.cs"), StringComparison.Ordinal);
    }

    private sealed class Recording(HttpResponseMessage answer) : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, string Path, string? Workspace, string Body)> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues(HttpStoreClient.WorkspaceHeader, out var values) ? values.Single() : null,
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return answer;
        }
    }

    [Fact]
    public async Task GeekApi_asks_geek_repository_on_the_drafts_workspace_route_and_reads_the_draft_and_its_post()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var world = new World();
        var draft = world.Campaign(PostPlatforms.Facebook, At(Saturday, 18), review: DraftReviewStates.Approved) with
        {
            PublishState = DraftPublishStates.Scheduled, PublishAt = At(Saturday, 18), PostId = Guid.NewGuid(), PublishNote = "Scheduled.",
        };
        var post = new Post(draft.PostId!.Value, Workspace, draft.Id, PostPlatforms.Facebook, PostTypes.Graphic, null, "x", null, null, null,
            PostStatuses.Scheduled, At(Saturday, 18), null, null, world.Clock.GetUtcNow(), world.Clock.GetUtcNow(), AccountId: Guid.NewGuid());
        var handler = new Recording(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new RescheduledDraft(draft, post), web), Encoding.UTF8, "application/json"),
        });
        var store = (IDailyDraftStore)new HttpAgentRunStores(
            new HttpClient(handler) { BaseAddress = new Uri("http://geek-repository.test/") }, NullLogger<HttpAgentRunStores>.Instance);

        var answered = await store.RescheduleAsync(Workspace, draft.Id, new RescheduleDraftCommand(At(Saturday, 18), Saturday, "Scheduled."));

        Assert.True(answered.IsSuccess, answered.Error);
        Assert.Equal((draft.Id, post.Id, At(Saturday, 18)), (answered.Value!.Draft.Id, answered.Value.MovedPost!.Id, answered.Value.MovedPost.ScheduledFor));
        var sent = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, $"/repo/content-creator/drafts/{draft.Id}/reschedule", Workspace.ToString()), (sent.Method, sent.Path, sent.Workspace));
        Assert.Contains("\"plannedFor\":\"2026-12-12\"", sent.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void Migration_0134_only_lets_a_daily_draft_keep_a_time_of_its_own()
    {
        var script = Regex.Replace(Source("GeekRepository", "Migrations", "Sql", "0134_daily_draft_planned_at.sql"), @"--[^\n]*", string.Empty);
        Assert.DoesNotMatch(new Regex(@"\b(DROP\s+(TABLE|COLUMN|INDEX)|DELETE\s+FROM|UPDATE\s+[\w.]+\s+SET|TRUNCATE|RENAME|ALTER\s+COLUMN|ADD\s+COLUMN)\b", RegexOptions.IgnoreCase), script);
        Assert.Equal(["ck_agent_run_drafts_campaign_fields"], Regex.Matches(script, @"DROP CONSTRAINT IF EXISTS (\w+)").Select(m => m.Groups[1].Value));
        Assert.Equal(["ck_agent_run_drafts_campaign_fields"], Regex.Matches(script, @"ADD CONSTRAINT (\w+) CHECK").Select(m => m.Groups[1].Value));
        // Everything 0131's check held still holds; a daily draft may now carry planned_at, and nothing else may.
        var check = Regex.Replace(Regex.Match(script, @"CHECK \((.*)\);", RegexOptions.Singleline).Groups[1].Value, @"\s+", " ").Trim();
        Assert.Equal(
            "method = 'campaign_post' OR (campaign IS NULL AND variant IS NULL AND callout IS NULL AND tool IS NULL AND use_case IS NULL AND (planned_at IS NULL OR method = 'daily_post'))",
            check);
    }
}
