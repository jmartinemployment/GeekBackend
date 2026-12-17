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

    private static readonly DateOnly Thursday = new(2026, 12, 10);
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
        public readonly List<Guid> PostsRemoved = [];
        public readonly List<Guid> PostsForgotten = [];
        public readonly List<Guid> GraphicsDrawn = [];
        public readonly List<Guid> GraphicsAbandoned = [];
        public readonly List<Guid> GraphicsStored = [];
        public int StoreMoves;
        public int StoreEdits;
        /// <summary>What the media server answers a redraw: null draws; otherwise the failure in words.</summary>
        public string? DrawFails;
        /// <summary>Something that happens to the draft while its new graphic is being drawn (another write landing first).</summary>
        public Action<Guid>? WhileDrawing;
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
            var now = Clock.GetUtcNow();
            if (command.PlannedAt <= now)
                return Fail<RescheduledDraft>("That time has passed. A draft is moved to a time still ahead.", StoreFailureCodes.InvalidRequest);
            if (Drafts.Values.Any(other => RescheduleLimits.HoldsSlot(other, draft, command.PlannedFor, command.PlannedAt)))
                return Fail<RescheduledDraft>(RescheduleLimits.SlotTaken(draft, command.PlannedFor), StoreFailureCodes.Conflict);

            var post = draft.PostId is { } postId ? Posts.FirstOrDefault(p => p.Id == postId && p.DraftId == draftId) : null;
            var decision = RescheduleLimits.Decide(draft, post, now);
            if (decision.Refusal is { } words) return Fail<RescheduledDraft>(words, decision.Code!);

            Post? moved = null;
            Guid? removed = null;
            if (decision.PostStep == MovePostStep.Move && post is not null)
            {
                if (post.Status != PostStatuses.Scheduled || post.PreparedAt is not null)
                    return Fail<RescheduledDraft>("Its post changed while it was being moved, so nothing was moved. Try again.", StoreFailureCodes.Conflict);
                moved = post with { ScheduledFor = command.PlannedAt };
                Posts[Posts.IndexOf(post)] = moved;
            }
            else if (decision.PostStep == MovePostStep.Delete && post is not null)
            {
                if (post.Status != decision.PostStatus)
                    return Fail<RescheduledDraft>("Its post changed while the draft was being moved, so nothing was moved. Try again.", StoreFailureCodes.Conflict);
                Posts.Remove(post);
                removed = post.Id;
            }

            var publishing = RescheduleLimits.PublishingAfterMove(draft, command.PlannedAt, moved?.Id, command.MovedPostNote);
            var (review, state, publishAt, newPostId, note) = decision.Revives
                ? RescheduleLimits.Revived()
                : (draft.ReviewState, publishing.State, publishing.PublishAt, publishing.PostId, publishing.Note);
            Drafts[draftId] = draft with
            {
                PlannedFor = command.PlannedFor, PlannedAt = command.PlannedAt, ReviewState = review, ReviewedAt = decision.Revives ? null : draft.ReviewedAt,
                PublishState = state, PublishAt = publishAt, PostId = newPostId, PublishNote = note, UpdatedAt = now,
            };
            return Result<RescheduledDraft>.Success(new RescheduledDraft(Drafts[draftId], moved, removed));
        }

        /// <summary>GeekRepository's EditAsync, in memory, enforcing Sprint 3 edit-invalidates-approval atomicity.</summary>
        private Result<EditedDraft> Edit(Guid workspaceId, Guid draftId, EditDraftCommand command)
        {
            StoreEdits++;
            if (EditLimits.Problem(command) is { } problem) return Fail<EditedDraft>(problem, StoreFailureCodes.InvalidRequest);
            if (!Drafts.TryGetValue(draftId, out var draft) || draft.WorkspaceId != workspaceId)
                return Fail<EditedDraft>("No draft of yours has that id.", StoreFailureCodes.NotFound);
            if (draft.UpdatedAt != command.ExpectedUpdatedAt)
                return Fail<EditedDraft>("The draft changed while it was being edited, so nothing was changed. Open it again and make the edit again.", StoreFailureCodes.Conflict);
            if (EditLimits.DraftRefusal(draft) is { } refusal) return Fail<EditedDraft>(refusal.Words, refusal.Code);
            if ((command.Callout is not null) != (draft.Method == AgentRunDraftMethods.CampaignPost))
                return Fail<EditedDraft>("A campaign draft is edited with its callout, and only a campaign draft has one.", StoreFailureCodes.InvalidRequest);

            var invalidatesApproval = draft.ReviewState is DraftReviewStates.Approved or DraftReviewStates.InReview;
            var removedIds = new List<Guid>();
            if (draft.PostId is { } postId && Posts.FirstOrDefault(p => p.Id == postId && p.DraftId == draftId) is { } post)
            {
                if (EditLimits.PostRefusal(post) is { } cannot) return Fail<EditedDraft>(cannot, StoreFailureCodes.Conflict);
            }

            if (invalidatesApproval)
            {
                var linked = Posts.Where(p => p.DraftId == draftId && p.WorkspaceId == workspaceId).ToList();
                foreach (var p in linked)
                {
                    if (EditLimits.PostRefusal(p) is { } cannot) return Fail<EditedDraft>(cannot, StoreFailureCodes.Conflict);
                }

                foreach (var p in linked.Where(p => p.Status == PostStatuses.Scheduled && p.PreparedAt is null).ToList())
                {
                    Posts.Remove(p);
                    removedIds.Add(p.Id);
                }
            }

            if (command.MediaId is { } stored) GraphicsStored.Add(stored);
            Drafts[draftId] = draft with
            {
                Title = command.Title!.Trim(),
                BodyText = command.BodyText,
                Callout = command.Callout?.Trim() ?? draft.Callout,
                MediaId = command.MediaId ?? draft.MediaId,
                Graphic = command.Graphic ?? draft.Graphic,
                ValidationReport = command.ValidationReport ?? draft.ValidationReport,
                ValidationContentHash = command.ValidationContentHash ?? draft.ValidationContentHash,
                ReviewState = invalidatesApproval ? DraftReviewStates.Waiting : draft.ReviewState,
                ReviewedAt = invalidatesApproval ? null : draft.ReviewedAt,
                PublishState = invalidatesApproval ? null : draft.PublishState,
                PublishAt = invalidatesApproval ? null : draft.PublishAt,
                PostId = invalidatesApproval ? null : draft.PostId,
                PublishNote = invalidatesApproval ? null : draft.PublishNote,
                UpdatedAt = Clock.GetUtcNow().AddTicks(10),
            };
            return Result<EditedDraft>.Success(new EditedDraft(Drafts[draftId], null, removedIds.Count > 0 ? removedIds[0] : null, removedIds));
        }

        /// <summary>The media server and the renderer, for an edit: a new file each time, or the failure set in <see cref="DrawFails"/>.</summary>
        private sealed class Graphics(World world) : IDraftGraphics
        {
            public Task<string?> FootAddressAsync(string toolPageUrl, CancellationToken ct) => Task.FromResult<string?>(null);

            public Task<Result<RedrawnGraphic>> DrawAsync(Guid workspaceId, AgentRunDraft draft, DailyPostWords words, CancellationToken ct)
            {
                if (world.DrawFails is { } fails) return Task.FromResult(Result<RedrawnGraphic>.Failure(fails, StoreFailureCodes.MediaUnavailable));
                world.WhileDrawing?.Invoke(draft.Id);
                var mediaId = Guid.NewGuid();
                world.GraphicsDrawn.Add(mediaId);
                return Task.FromResult(Result<RedrawnGraphic>.Success(new RedrawnGraphic(mediaId, EditedDrafts.GraphicAfter(draft, words, 0.46, "white.png", "robot"))));
            }

            public Task AbandonAsync(Guid workspaceId, Guid mediaId)
            {
                world.GraphicsAbandoned.Add(mediaId);
                return Task.CompletedTask;
            }
        }

        /// <summary>Approving's claim and finish, with the repository's compare-and-set rules.</summary>
        private sealed class Publish(World world) : IDraftPublishStore
        {
            public Task<Result<IReadOnlyList<AgentRunDraft>>> ListUnsettledAsync(CancellationToken ct = default) => throw new NotSupportedException();

            public Task<Result<AgentRunDraft>> SettlePostGoneAsync(Guid draftId, CancellationToken ct = default) =>
                Task.FromResult(Result<AgentRunDraft>.Failure("Not scheduled with its post gone.", StoreFailureCodes.Conflict));

            public Task<Result<AgentRunDraft>> ClaimPublishAsync(Guid draftId, CancellationToken ct = default)
            {
                if (!world.Drafts.TryGetValue(draftId, out var draft) || draft.ReviewState != DraftReviewStates.Approved
                    || !((draft.PublishState is null && draft.PublishNote is null)
                        || draft.PublishState is DraftPublishStates.WaitingAccount or DraftPublishStates.Refused))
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
                ("Sends", _ => true),
                ("Watch", args =>
                {
                    PostsWatched.Add((SenderPost)args[0]!);
                    return null;
                }),
                ("Forget", args =>
                {
                    PostsForgotten.Add((Guid)args[0]!);
                    return null;
                })));
            var postNotifier = ApprovedDraftsTests.Stub<IPublishingNotifier>.Of(Calls(
                ("PostUpdatedAsync", args =>
                {
                    PostsAnnounced.Add((Guid)args[1]!);
                    return Task.CompletedTask;
                }),
                ("PostRemovedAsync", args =>
                {
                    PostsRemoved.Add((Guid)args[1]!);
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
                ("RescheduleAsync", args => Task.FromResult(Reschedule((Guid)args[0]!, (Guid)args[1]!, (RescheduleDraftCommand)args[2]!))),
                ("EditAsync", args => Task.FromResult(Edit((Guid)args[0]!, (Guid)args[1]!, (EditDraftCommand)args[2]!)))));

            // A campaign or daily graphic is never drawn per account, so the Ad drawing is never reached.
            var draftPosts = new DraftPosts(posts, schedule, postNotifier, new AccountAds(accounts, null!, null!, null!));
            var approvals = new ApprovedDrafts(new Publish(this), accounts, plans, posts, draftPosts, notifier, scheduler, Clock, NullLogger<ApprovedDrafts>.Instance);
            var moves = new MovedDrafts(drafts, daily, plans, posts, accounts, schedule, postNotifier, notifier, approvals, Clock, NullLogger<MovedDrafts>.Instance);
            Edits = new EditedDrafts(drafts, daily, new Graphics(this), postNotifier, notifier, NullLogger<EditedDrafts>.Instance, null, schedule);
            return (moves, approvals);
        }

        public MovedDrafts Moves() => Services().Moves;

        /// <summary>The edit's path over the same stores, made with <see cref="Services"/>.</summary>
        public EditedDrafts Edits { get; private set; } = null!;

        public EditedDrafts Editor()
        {
            Services();
            return Edits;
        }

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

        /// <summary>
        /// A campaign draft as the campaign writer saves one, its words keeping every rule (CampaignPostTests' good Problem day): its
        /// caption's four blocks with the tool page's Learn more line, its headline, its line and its callout, and its graphic's record.
        /// </summary>
        public AgentRunDraft GoodCampaign(string place, DateTimeOffset plannedAt, string variant = CampaignVariants.A, string review = DraftReviewStates.Waiting)
        {
            var index = CampaignVariants.All.ToList().IndexOf(variant);
            var graphic = JsonSerializer.SerializeToElement(new
            {
                headline = "Payroll Night", orangeLine = "Fix It With Gusto", burst = DayCallouts[index], line = "Run payroll and file taxes in minutes.",
                address = DailyPostGraphics.Address, campaign = "test-week-1", variant, callouts = DayCallouts,
            });
            var draft = Campaign(place, plannedAt, variant, review) with
            {
                Title = "Payroll Night", BodyText = DailyPostCopyRules.WithClosing(GoodCampaignWords, ToolPage), Callout = DayCallouts[index],
                PostKind = DailyPostKinds.Problem, Tool = "Gusto", UseCase = "AI Payroll Tax", Graphic = graphic, WrittenFor = RescheduleLimits.DayOf(plannedAt),
            };
            Drafts[draft.Id] = draft;
            return draft;
        }

        /// <summary>A daily draft as the daily writer saves one, its words keeping every rule (DailyPostTests' good post).</summary>
        public AgentRunDraft GoodDaily(string place, DateOnly day, string review = DraftReviewStates.Waiting)
        {
            var graphic = JsonSerializer.SerializeToElement(new
            {
                headline = "Know Which Ads Pay", orangeLine = "Problem Solved by Cometly", burst = "Stop Guessing", line = "See every sale your ads bring in.",
                address = DailyPostGraphics.Address, partner = "Cometly",
            });
            var draft = Daily(place, day, review) with
            {
                Title = "Know Which Ads Pay", BodyText = DailyPostCopyRules.WithClosing(GoodDailyWords), Graphic = graphic, WrittenFor = day,
            };
            Drafts[draft.Id] = draft;
            return draft;
        }
    }

    private const string ToolPage = "https://geekatyourspot.com/tools/accounting/tax-compliance-regulations/ai-payroll-tax/gusto";

    private const string GoodCampaignWords =
        "Sunday night, and payroll is still not done. You keep checking the forms twice.\n\nGusto files payroll taxes for small businesses, and Geek @ Your Spot sets it up for you.";

    private const string GoodDailyWords =
        "Most small businesses spend on ads without knowing which ones bring in sales.\nGeek @ Your Spot sets up Cometly so you can see it.";

    private static readonly string[] DayCallouts = ["Still filing payroll taxes by hand?", "Dreading payroll again this Sunday?", "Ready to stop doing payroll alone?"];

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
    public async Task A_draft_whose_post_was_sent_or_is_being_sent_is_not_moved(string status, string words)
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
    [InlineData(DraftReviewStates.Approved, DraftPublishStates.Scheduling, "This draft is being scheduled right now.")]
    public async Task A_draft_being_rewritten_or_being_scheduled_is_not_moved(string review, string? publish, string words)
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
    public async Task A_daily_draft_is_not_moved_onto_a_day_that_has_its_place_or_that_its_plan_is_writing_right_now()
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
        Assert.Equal(friday, world.Drafts[friday.Id]);

        // Sunday is not written yet: its writing leaves the Facebook place to the moved draft (SaveDailyAsync), so it moves there.
        var moved = await moves.MoveAsync(Workspace, friday.Id, At(Sunday, 9), default);
        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal((Sunday, At(Sunday, 9)), (moved.Value!.PlannedFor!.Value, moved.Value.PlannedAt!.Value));

        // A day the plan is writing at this moment refuses the move, naming why: its save would meet the draft half way.
        var writing = new World();
        writing.Plan(enabled: true, lastDay: Sunday, lastState: DailyPostPlanStates.Running);
        var draft = writing.Daily(PostPlatforms.Facebook, Friday);
        var refused = await writing.Moves().MoveAsync(Workspace, draft.Id, At(Sunday, 9), default);
        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.Equal("Sunday 13 December's daily posts are being written right now, so this one was not moved there. Move it again once they are written.", refused.Error);
        Assert.Equal(draft, writing.Drafts[draft.Id]);
    }

    // ----- Any time (Jeff, 10 Dec 2026: the Planner's week rows are half hours, 6 AM to 10 PM New York) -----

    [Fact]
    public async Task A_campaign_draft_moves_to_any_whole_minute_and_only_a_true_clash_is_refused()
    {
        var world = new World();
        var a = world.Campaign(PostPlatforms.Facebook, At(Saturday, 9), CampaignVariants.A);
        var b = world.Campaign(PostPlatforms.Facebook, At(Saturday, 12, 30), CampaignVariants.B);
        var moves = world.Moves();

        // Off its variant's slot, to a half hour of the week view, then to a minute of no row at all.
        foreach (var to in new[] { At(Saturday, 6, 30), At(Saturday, 21, 30), At(Sunday, 14, 7) })
        {
            var moved = await moves.MoveAsync(Workspace, a.Id, to, default);
            Assert.True(moved.IsSuccess, moved.Error);
            Assert.Equal((to, RescheduleLimits.DayOf(to)), (moved.Value!.PlannedAt!.Value, moved.Value.PlannedFor!.Value));
        }

        // Its sibling's very instant is the one clash: the same campaign, place and instant.
        var clash = await moves.MoveAsync(Workspace, a.Id, At(Saturday, 12, 30), default);
        Assert.Equal(StoreFailureCodes.Conflict, clash.ErrorCode);
        Assert.Equal("Campaign test-week-1 already has a draft for this place at that time on Saturday 12 December, so this one was not moved.", clash.Error);
        Assert.Equal(At(Saturday, 12, 30), world.Drafts[b.Id].PlannedAt);

        // Part way through a minute is no time a draft goes out at.
        var seconds = await moves.MoveAsync(Workspace, a.Id, At(Sunday, 15).AddSeconds(20), default);
        Assert.Equal(StoreFailureCodes.InvalidRequest, seconds.ErrorCode);
        Assert.Contains("whole minute", seconds.Error, StringComparison.Ordinal);
        Assert.Equal(At(Sunday, 14, 7), world.Drafts[a.Id].PlannedAt);
        Assert.NotNull(RescheduleLimits.Problem(new RescheduleDraftCommand(At(Sunday, 15).AddMilliseconds(1), Sunday)));
    }

    // ----- Reviving a draft whose time passed (Jeff, 10 Dec 2026: "Can we enable Drag and Drop of prior day or expired jobs.") -----

    /// <summary>A draft whose slot passed: the clock is moved past it.</summary>
    private static World Past(out DateTimeOffset slot)
    {
        var world = new World();
        slot = At(Friday, 9);
        world.Clock.SetUtcNow(At(Friday, 10));
        return world;
    }

    [Fact]
    public async Task A_missed_draft_is_revived_to_waiting_for_approval_at_its_new_time_and_is_never_scheduled_by_the_move()
    {
        var world = Past(out var slot);
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, slot, review: DraftReviewStates.Approved) with
        {
            ReviewedAt = slot.AddDays(-1), PublishState = DraftPublishStates.Missed, PublishAt = slot,
            PublishNote = "Its slot, Fri 11 Dec, 9:00 AM ET, had passed when it was to be scheduled, so it is not published.",
        };
        world.Drafts[draft.Id] = draft;

        var to = At(Saturday, 9);
        var moved = await world.Moves().MoveAsync(Workspace, draft.Id, to, default);

        Assert.True(moved.IsSuccess, moved.Error);
        var after = moved.Value!;
        Assert.Equal((DraftReviewStates.Waiting, (DateTimeOffset?)null), (after.ReviewState, after.ReviewedAt));
        Assert.Equal(((string?)null, (DateTimeOffset?)null, (Guid?)null, (string?)null), (after.PublishState, after.PublishAt, after.PostId, after.PublishNote));
        Assert.Equal((to, Saturday), (after.PlannedAt!.Value, after.PlannedFor!.Value));
        Assert.Equal(after, world.Drafts[draft.Id]);
        // The account is connected, and still nothing is scheduled: Jeff approves it again.
        Assert.Empty(world.Posts);
        Assert.Empty(world.Watched);
        Assert.Contains(draft.Id, world.DraftsAnnounced);
    }

    [Fact]
    public async Task A_waiting_draft_whose_time_passed_is_moved_ahead_and_still_waits()
    {
        var world = Past(out var slot);
        var campaign = world.Campaign(PostPlatforms.Instagram, slot);
        var daily = world.Daily(PostPlatforms.LinkedIn, Thursday);
        var moves = world.Moves();

        var a = await moves.MoveAsync(Workspace, campaign.Id, At(Friday, 17, 30), default);
        var b = await moves.MoveAsync(Workspace, daily.Id, At(Saturday, 8), default);

        Assert.True(a.IsSuccess, a.Error);
        Assert.True(b.IsSuccess, b.Error);
        Assert.Equal((DraftReviewStates.Waiting, At(Friday, 17, 30)), (a.Value!.ReviewState, a.Value.PlannedAt!.Value));
        Assert.Equal((DraftReviewStates.Waiting, At(Saturday, 8), Saturday), (b.Value!.ReviewState, b.Value.PlannedAt!.Value, b.Value.PlannedFor!.Value));
        Assert.Empty(world.Posts);
    }

    [Theory]
    [InlineData(DraftReviewStates.Stopped, null)]
    [InlineData(DraftReviewStates.Approved, DraftPublishStates.Refused)]
    [InlineData(DraftReviewStates.Approved, DraftPublishStates.WaitingAccount)]
    public async Task A_stopped_refused_or_past_waiting_for_its_account_draft_is_revived_and_its_note_cleared(string review, string? publish)
    {
        var world = Past(out var slot);
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, slot, review: review) with
        {
            PublishState = publish, PublishAt = publish is null ? null : slot, PublishNote = publish is null ? null : "2 Facebook accounts are connected.",
        };
        world.Drafts[draft.Id] = draft;

        var moved = await world.Moves().MoveAsync(Workspace, draft.Id, At(Sunday, 12), default);

        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal((DraftReviewStates.Waiting, (string?)null, (string?)null), (moved.Value!.ReviewState, moved.Value.PublishState, moved.Value.PublishNote));
        Assert.Empty(world.Posts);
    }

    [Fact]
    public async Task A_post_still_scheduled_for_a_passed_time_is_deleted_with_the_move_and_the_draft_waits_for_approval()
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, At(Friday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        var post = Assert.Single(world.Posts);
        // GeekAPI was not running at 9:00: the post is still scheduled, and its time has passed.
        world.Clock.SetUtcNow(At(Friday, 9, 5));

        var moved = await moves.MoveAsync(Workspace, draft.Id, At(Saturday, 18), default);

        Assert.True(moved.IsSuccess, moved.Error);
        // Nothing is left that could send it: the post is gone, its timers forgotten, and it is announced gone.
        Assert.Empty(world.Posts);
        Assert.Equal([post.Id], world.PostsForgotten);
        Assert.Equal([post.Id], world.PostsRemoved);
        Assert.Equal((DraftReviewStates.Waiting, (string?)null, (Guid?)null), (moved.Value!.ReviewState, moved.Value.PublishState, moved.Value.PostId));
        Assert.Equal(At(Saturday, 18), moved.Value.PlannedAt);
    }

    [Theory]
    [InlineData(PostFailureKinds.MissedTime)]
    [InlineData(PostFailureKinds.StillProcessing)]
    [InlineData(PostFailureKinds.Rejected)]
    [InlineData(PostFailureKinds.Other)]
    [InlineData(null)]
    public async Task A_draft_whose_post_failed_of_any_kind_is_revived_waiting_for_approval_and_the_failed_post_deleted(string? kind)
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, At(Friday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        var post = Assert.Single(world.Posts);
        world.Posts[0] = post with { Status = PostStatuses.Failed, FailureKind = kind, ErrorMessage = "Not sent in time." };
        world.Clock.SetUtcNow(At(Friday, 10));

        var moved = await moves.MoveAsync(Workspace, draft.Id, At(Saturday, 9), default);

        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Empty(world.Posts);
        Assert.Equal(DraftReviewStates.Waiting, moved.Value!.ReviewState);
        Assert.Null(moved.Value.PostId);
    }

    [Fact]
    public async Task A_scheduled_draft_whose_post_failed_moves_to_a_future_time_waits_for_approval_and_once_approved_schedules_one_new_post()
    {
        // LinkedIn 1f383bda and a33a2e10 (16 Dec 2026): approved and scheduled, naming posts refused with 403 before the Page was
        // connected again. Jeff moves the draft to a time ahead: the failed post goes with the move (nothing for him to delete first),
        // the draft waits for his approval, and approving it schedules one new post at the new time.
        var world = new World();
        world.Connect(SocialAccountPlatforms.LinkedInOrganization);
        var draft = world.Campaign(PostPlatforms.LinkedIn, At(Saturday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        var failed = Assert.Single(world.Posts);
        world.Posts[0] = failed with { Status = PostStatuses.Failed, FailureKind = PostFailureKinds.Rejected, ErrorMessage = "HTTP 403" };
        Assert.Equal((DraftPublishStates.Scheduled, failed.Id), (world.Drafts[draft.Id].PublishState, world.Drafts[draft.Id].PostId));

        var to = At(Sunday, 12, 30);
        var moved = await moves.MoveAsync(Workspace, draft.Id, to, default);

        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal((DraftReviewStates.Waiting, (string?)null, (Guid?)null, to), (moved.Value!.ReviewState, moved.Value.PublishState, moved.Value.PostId, moved.Value.PlannedAt!.Value));
        Assert.Empty(world.Posts);
        Assert.Equal([failed.Id], world.PostsRemoved);

        world.Drafts[draft.Id] = world.Drafts[draft.Id] with { ReviewState = DraftReviewStates.Approved };
        var scheduled = (await approvals.ScheduleAsync(Workspace, [world.Drafts[draft.Id]], default))[0];
        var post = Assert.Single(world.Posts);
        Assert.Equal((DraftPublishStates.Scheduled, post.Id, to), (scheduled.PublishState, scheduled.PostId, post.ScheduledFor));
    }

    [Theory]
    [InlineData("It was already published Sun 13 Dec, 6:15 AM ET. Its scheduled post was removed, so it is not scheduled again.")]
    [InlineData("Its post was removed in the Planner, so it is not scheduled. Schedule it in the Planner to post it.")]
    public async Task An_approved_draft_no_longer_scheduled_is_revived_by_a_move_and_nothing_is_scheduled_until_approved(string note)
    {
        // Gusto's Google draft aaec17d1 once settled (17 Dec 2026), or a draft whose post Jeff removed in the Planner: nothing
        // schedules it on its own, so moving it brings it back waiting for approval.
        var world = new World();
        world.Connect(SocialAccountPlatforms.GoogleBusiness);
        var draft = world.Campaign(PostPlatforms.GoogleBusiness, At(Saturday, 9), review: DraftReviewStates.Approved) with { PublishNote = note };
        world.Drafts[draft.Id] = draft;
        var (moves, approvals) = world.Services();
        Assert.Null((await approvals.ScheduleAsync(Workspace, [draft], default))[0].PublishState);
        Assert.Empty(world.Posts);

        var to = At(Sunday, 9);
        var moved = await moves.MoveAsync(Workspace, draft.Id, to, default);

        Assert.True(moved.IsSuccess, moved.Error);
        Assert.Equal((DraftReviewStates.Waiting, (string?)null, (string?)null), (moved.Value!.ReviewState, moved.Value.PublishState, moved.Value.PublishNote));
        Assert.Empty(world.Posts);

        world.Drafts[draft.Id] = world.Drafts[draft.Id] with { ReviewState = DraftReviewStates.Approved };
        var scheduled = (await approvals.ScheduleAsync(Workspace, [world.Drafts[draft.Id]], default))[0];
        Assert.Equal((DraftPublishStates.Scheduled, to), (scheduled.PublishState, Assert.Single(world.Posts).ScheduledFor));
    }

    [Theory]
    [InlineData(PostStatuses.Published, null, "Its post was already published")]
    [InlineData(PostStatuses.Publishing, null, "Its post is being sent right now")]
    public async Task A_past_draft_whose_post_went_out_or_is_going_out_is_never_revived(string status, string? kind, string words)
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.Campaign(PostPlatforms.Facebook, At(Friday, 9), review: DraftReviewStates.Approved);
        var (moves, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        var post = Assert.Single(world.Posts);
        world.Posts[0] = post with { Status = status, FailureKind = kind, ErrorMessage = kind is null ? null : "The send may have reached Facebook." };
        world.Clock.SetUtcNow(At(Friday, 10));
        var before = world.Drafts[draft.Id];

        var refused = await moves.MoveAsync(Workspace, draft.Id, At(Saturday, 9), default);

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.StartsWith(words, refused.Error, StringComparison.Ordinal);
        Assert.Equal(before, world.Drafts[draft.Id]);
        Assert.Equal(status, Assert.Single(world.Posts).Status);
        Assert.Empty(world.PostsRemoved);
    }

    [Fact]
    public void Revival_is_decided_by_the_state_alone_and_never_approves_or_schedules()
    {
        var now = At(Friday, 10);
        var future = At(Saturday, 9);
        var draft = new World().Campaign(PostPlatforms.Facebook, future, review: DraftReviewStates.Approved);
        // Approved and waiting for its account, its time ahead: it stays approved, and approving's pass looks at it again.
        Assert.False(RescheduleLimits.Decide(draft with { PublishState = DraftPublishStates.WaitingAccount, PublishAt = future }, null, now).Revives);
        // The same, its time passed: revived.
        Assert.True(RescheduleLimits.Decide(draft with { PublishState = DraftPublishStates.WaitingAccount, PublishAt = At(Friday, 9) }, null, now).Revives);
        Assert.Equal((DraftReviewStates.Waiting, (string?)null, (DateTimeOffset?)null, (Guid?)null, (string?)null), RescheduleLimits.Revived());
        Assert.DoesNotContain(DraftReviewStates.Approved, RescheduleLimits.Revived().Review, StringComparison.Ordinal);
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
        var sentences = new[]
            {
                Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "MovedDrafts.cs"), Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "EditedDrafts.cs"),
                RescheduleSource(), RepositoryMove(), RepositoryEdit(),
            }
            .SelectMany(text => Regex.Matches(text, "\\$?\"(?:[^\"\\\\]|\\\\.)*\"").Select(m => m.Value))
            .ToList();
        Assert.NotEmpty(sentences);
        Assert.DoesNotContain(sentences, s => s.Contains('\u2014') || s.Contains('\u2013') || s.Contains(" - ", StringComparison.Ordinal));
    }

    // ----- Editing a draft's words in the Planner (Jeff, 10 Dec 2026: "Can we change the Calendar to allow edits") -----

    [Fact]
    public async Task A_campaign_headline_edit_draws_a_new_graphic_and_keeps_the_time_review_and_caption()
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9));
        var editor = world.Editor();

        var edited = await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: "Payroll Panic"), default);

        Assert.True(edited.IsSuccess, edited.Error);
        var after = edited.Value!;
        var drawn = Assert.Single(world.GraphicsDrawn);
        Assert.Equal((drawn, "Payroll Panic"), (after.MediaId!.Value, after.Title));
        Assert.NotEqual(draft.MediaId, after.MediaId);
        Assert.Equal([drawn], world.GraphicsStored);
        Assert.Equal("Payroll Panic", after.Graphic!.Value.GetProperty("headline").GetString());
        Assert.Equal((draft.PlannedAt, draft.PlannedFor, draft.ReviewState, draft.BodyText, draft.Callout),
            (after.PlannedAt, after.PlannedFor, after.ReviewState, after.BodyText, after.Callout));
        Assert.Contains(draft.Id, world.DraftsAnnounced);
        Assert.Empty(world.GraphicsAbandoned);
    }

    [Fact]
    public async Task A_caption_edit_alone_draws_nothing_and_code_keeps_the_learn_more_and_closing_lines()
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.LinkedIn, At(Saturday, 12, 30), CampaignVariants.B);
        const string words = "Friday night, and payroll is still open on the desk. You check every number twice.\n\nGusto files payroll taxes for small businesses, and Geek @ Your Spot sets it up for you.";

        // Given back without the lines code adds, or whole as the Planner shows it: the same caption is saved.
        var bare = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(BodyText: words), default);
        Assert.True(bare.IsSuccess, bare.Error);
        Assert.Equal(DailyPostCopyRules.WithClosing(words, ToolPage), bare.Value!.BodyText);
        var whole = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(BodyText: bare.Value.BodyText + "\n"), default);
        Assert.True(whole.IsSuccess, whole.Error);
        Assert.Equal(bare.Value.BodyText, whole.Value!.BodyText);

        Assert.Empty(world.GraphicsDrawn);
        Assert.Equal((draft.MediaId, draft.Title, draft.PlannedAt), (whole.Value.MediaId, whole.Value.Title, whole.Value.PlannedAt));
        Assert.Equal(1, world.StoreEdits);
    }

    [Theory]
    [InlineData("—", "dash")]
    [InlineData("–", "dash")]
    [InlineData(" SMBs ", "SMB")]
    [InlineData(" Geek at Your Spot ", "\"Geek at Your Spot\"")]
    [InlineData(" 12 hours ", "states 12")]
    public async Task A_caption_that_breaks_a_copy_rule_is_refused_naming_it_and_nothing_changes(string inserted, string named)
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9));
        var words = $"Sunday night, and payroll is still not done.{inserted}You keep checking the forms twice.\n\nGusto files payroll taxes for small businesses, and Geek @ Your Spot sets it up for you.";

        var refused = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(BodyText: words, Headline: "Payroll Panic"), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, refused.ErrorCode);
        Assert.Contains(named, refused.Error, StringComparison.Ordinal);
        Assert.Equal(draft, world.Drafts[draft.Id]);
        Assert.Empty(world.GraphicsDrawn);
        Assert.Equal(0, world.StoreEdits);
    }

    [Theory]
    [InlineData("Payroll — Done", null, "dash")]
    [InlineData("Payroll – Done", null, "dash")]
    [InlineData(null, "Still filing SMB payroll by hand?", "SMB")]
    [InlineData(null, "Dreading payroll again this Sunday?", "is the same as callout B")]
    [InlineData(null, "Payroll again?", "Callout A (\"Payroll again?\") is 2 words")]
    public async Task A_headline_or_callout_that_breaks_a_rule_is_refused_before_anything_is_drawn(string? headline, string? callout, string named)
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Instagram, At(Saturday, 9));

        var refused = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: headline, Callout: callout), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, refused.ErrorCode);
        Assert.Contains(named, refused.Error, StringComparison.Ordinal);
        Assert.Empty(world.GraphicsDrawn);
        Assert.Equal(draft, world.Drafts[draft.Id]);
    }

    [Fact]
    public async Task A_callout_edit_names_its_own_variant_and_is_kept_in_the_days_record()
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 18), CampaignVariants.C);

        var refused = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(Callout: "Payroll again?"), default);
        Assert.Contains("Callout C (\"Payroll again?\") is 2 words", refused.Error, StringComparison.Ordinal);

        var edited = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(Callout: "Want your Sunday nights back?"), default);
        Assert.True(edited.IsSuccess, edited.Error);
        Assert.Equal("Want your Sunday nights back?", edited.Value!.Callout);
        var graphic = edited.Value.Graphic!.Value;
        Assert.Equal("Want your Sunday nights back?", graphic.GetProperty("burst").GetString());
        Assert.Equal([DayCallouts[0], DayCallouts[1], "Want your Sunday nights back?"], graphic.GetProperty("callouts").EnumerateArray().Select(c => c.GetString()));
        Assert.Single(world.GraphicsDrawn);
    }

    [Fact]
    public async Task An_edit_of_a_scheduled_draft_invalidates_approval_cancels_the_scheduled_post_and_revalidates_copy()
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9), review: DraftReviewStates.Approved);
        var (_, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        var post = Assert.Single(world.Posts);
        Assert.Equal((draft.BodyText, draft.MediaId), (post.BodyText, post.MediaId));
        var scheduled = world.Drafts[draft.Id];
        const string words = "Sunday night, and payroll is still not filed. You keep checking every form twice.\n\nGusto files payroll taxes for small businesses, and Geek @ Your Spot sets it up for you.";

        var edited = await world.Edits.EditAsync(Workspace, draft.Id, new DraftEditRequest(BodyText: words, Headline: "Payroll Panic"), default);

        Assert.True(edited.IsSuccess, edited.Error);
        var after = edited.Value!;
        // Edit-Invalidates-Approval invariant: un-sent scheduled post is cancelled/deleted atomically so unapproved text never publishes.
        Assert.Empty(world.Posts);
        Assert.Contains(post.Id, world.PostsRemoved);
        Assert.Contains(post.Id, world.PostsForgotten);
        Assert.Equal((DraftReviewStates.Waiting, (string?)null, (Guid?)null, scheduled.PlannedAt),
            (after.ReviewState, after.PublishState, after.PostId, after.PlannedAt));
        Assert.NotNull(after.ValidationContentHash);
        Assert.NotNull(after.ValidationReport);
        Assert.NotEqual(post.MediaId, after.MediaId);
    }

    [Theory]
    [InlineData(PostStatuses.Published, "Its post was already published, so it was not edited.")]
    [InlineData(PostStatuses.Publishing, "Its post is being sent right now, so it was not edited.")]
    public async Task An_edit_is_refused_when_its_post_was_sent_or_is_being_sent_and_its_new_graphic_is_taken_back(string status, string words)
    {
        var world = new World();
        world.Connect(SocialAccountPlatforms.Facebook);
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9), review: DraftReviewStates.Approved);
        var (_, approvals) = world.Services();
        await approvals.ScheduleAsync(Workspace, [draft], default);
        world.Posts[0] = world.Posts[0] with { Status = status };
        var before = (world.Drafts[draft.Id], world.Posts[0]);

        var refused = await world.Edits.EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: "Payroll Panic"), default);

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.Equal(words, refused.Error);
        Assert.Equal(before, (world.Drafts[draft.Id], world.Posts[0]));
        Assert.Equal(world.GraphicsDrawn, world.GraphicsAbandoned);
        Assert.Empty(world.GraphicsStored);
    }

    [Fact]
    public async Task A_redraw_the_media_server_refuses_changes_nothing_and_says_why()
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9));
        world.DrawFails = "The Facebook Page graphic could not be put on the media server: it did not answer.";

        var refused = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: "Payroll Panic"), default);

        Assert.Equal(StoreFailureCodes.MediaUnavailable, refused.ErrorCode);
        Assert.Equal(
            "The new graphic could not be drawn and put on the media server, so nothing was changed: The Facebook Page graphic could not be put on the media server: it did not answer.",
            refused.Error);
        Assert.Equal(0, world.StoreEdits);
        Assert.Equal(draft, world.Drafts[draft.Id]);
    }

    [Fact]
    public async Task A_draft_changed_while_its_graphic_was_drawn_is_not_written_over_and_the_graphic_is_taken_back()
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9));
        world.WhileDrawing = id => world.Drafts[id] = world.Drafts[id] with { UpdatedAt = world.Drafts[id].UpdatedAt.AddSeconds(1) };

        var refused = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: "Payroll Panic"), default);

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.StartsWith("The draft changed while it was being edited", refused.Error, StringComparison.Ordinal);
        Assert.Equal("Payroll Night", world.Drafts[draft.Id].Title);
        Assert.Equal(world.GraphicsDrawn, world.GraphicsAbandoned);
    }

    [Fact]
    public async Task A_daily_draft_takes_a_caption_a_headline_and_starburst_words_under_the_daily_rules()
    {
        var world = new World();
        var draft = world.GoodDaily(PostPlatforms.Instagram, Saturday);
        var editor = world.Editor();

        const string words = "Most small businesses buy ads without knowing which ones bring in sales.\nGeek @ Your Spot sets up Cometly so you can see it.";
        var caption = await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(BodyText: words), default);
        Assert.True(caption.IsSuccess, caption.Error);
        Assert.Equal(DailyPostCopyRules.WithClosing(words), caption.Value!.BodyText);
        Assert.Empty(world.GraphicsDrawn);

        var drawn = await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: "See Which Ads Pay", Callout: "No More Guessing"), default);
        Assert.True(drawn.IsSuccess, drawn.Error);
        Assert.Equal(("See Which Ads Pay", (string?)null), (drawn.Value!.Title, drawn.Value.Callout));
        Assert.Equal("No More Guessing", drawn.Value.Graphic!.Value.GetProperty("burst").GetString());
        Assert.Equal(Assert.Single(world.GraphicsDrawn), drawn.Value.MediaId);

        // The daily rules: a dash, and starburst words longer than a daily starburst takes.
        var dash = await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(BodyText: words.Replace("ads without", "ads — without", StringComparison.Ordinal)), default);
        Assert.Equal(StoreFailureCodes.InvalidRequest, dash.ErrorCode);
        Assert.Contains("dash", dash.Error, StringComparison.Ordinal);
        var longBurst = await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(Callout: "Stop guessing which ads really pay"), default);
        Assert.Equal(StoreFailureCodes.InvalidRequest, longBurst.ErrorCode);
        Assert.Equal(drawn.Value, world.Drafts[draft.Id]);
    }

    [Fact]
    public async Task An_edit_of_a_missed_draft_changes_its_words_and_invalidates_its_prior_approval()
    {
        var world = Past(out var slot);
        var draft = world.GoodCampaign(PostPlatforms.Facebook, slot, review: DraftReviewStates.Approved) with
        {
            PublishState = DraftPublishStates.Missed, PublishAt = slot, PublishNote = "Its slot had passed.",
        };
        world.Drafts[draft.Id] = draft;

        var edited = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: "Payroll Panic"), default);

        Assert.True(edited.IsSuccess, edited.Error);
        Assert.Equal("Payroll Panic", edited.Value!.Title);
        Assert.Equal((DraftReviewStates.Waiting, (string?)null, slot), (edited.Value.ReviewState, edited.Value.PublishState, edited.Value.PlannedAt!.Value));
        Assert.Empty(world.Posts);
    }

    [Theory]
    [InlineData(DraftReviewStates.Stopped, null, "This draft was stopped by its checks. Move it to a time ahead")]
    [InlineData(DraftReviewStates.Rewriting, null, "This draft is being rewritten.")]
    [InlineData(DraftReviewStates.Approved, DraftPublishStates.Scheduling, "This draft is being scheduled right now.")]
    public async Task An_edit_is_refused_for_a_draft_stopped_being_rewritten_or_being_scheduled(string review, string? publish, string words)
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9), review: review) with { PublishState = publish };
        world.Drafts[draft.Id] = draft;

        var refused = await world.Editor().EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: "Payroll Panic"), default);

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.StartsWith(words, refused.Error, StringComparison.Ordinal);
        Assert.Empty(world.GraphicsDrawn);
        Assert.Equal(0, world.StoreEdits);
    }

    [Fact]
    public async Task An_edit_that_asks_nothing_or_empties_a_part_is_refused_and_one_that_changes_nothing_writes_nothing()
    {
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9));
        var editor = world.Editor();

        Assert.Equal(StoreFailureCodes.InvalidRequest, (await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(), default)).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await editor.EditAsync(Workspace, draft.Id, null, default)).ErrorCode);
        Assert.Equal("A headline cannot be empty.", (await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(Headline: " "), default)).Error);
        Assert.Equal(StoreFailureCodes.NotFound, (await editor.EditAsync(Workspace, Guid.NewGuid(), new DraftEditRequest(Headline: "Payroll Panic"), default)).ErrorCode);

        var same = await editor.EditAsync(Workspace, draft.Id, new DraftEditRequest(BodyText: draft.BodyText, Headline: draft.Title), default);
        Assert.True(same.IsSuccess, same.Error);
        Assert.Equal(draft, same.Value);
        Assert.Equal(0, world.StoreEdits);
    }

    [Fact]
    public void An_edit_of_one_campaign_draft_is_checked_with_its_own_callout_by_the_writers_own_rules()
    {
        // The writer's rules, given one place and one callout, say exactly this of the count; the edit sets it aside and checks the rest.
        var (day, _) = DailyPostWriter.ReadCampaign(
            "{\"posts\":[" + string.Join(",", DailyPostPlaces.All.Select(p => $"{{\"place\":\"{p}\",\"headline\":\"Payroll Night\",\"line\":\"Run payroll and file taxes in minutes.\",\"caption\":\"x\"}}")) + "],\"callouts\":[]}",
            ToolPage);
        var one = new CampaignDayWords([day!.Places[0] with { Caption = DailyPostCopyRules.WithClosing(GoodCampaignWords, ToolPage) }], [DayCallouts[0]]);
        Assert.Equal([EditedDrafts.OneCalloutOfThree], DailyPostWriter.CampaignProblems(one, "", ToolPage, null, DailyPostKinds.Problem, "Gusto"));

        var edits = Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "EditedDrafts.cs");
        Assert.Contains("DailyPostWriter.CampaignProblems(day, figureSource, toolPage, words.Address, draft.PostKind, draft.Tool)", edits, StringComparison.Ordinal);
        Assert.Contains("DailyPostWriter.ProblemsOf(words, figures, edit.ToolPage)", edits, StringComparison.Ordinal);
    }

    // ----- The repository, the routes and the migration -----

    private static string Source(params string[] path) => File.ReadAllText(Path.GetFullPath(Path.Combine(
        [AppContext.BaseDirectory, "..", "..", "..", "..", .. path])));

    /// <summary>The move's and the edit's records and rules, from RescheduleDraftCommand to the end of EditLimits.</summary>
    private static string RescheduleSource() =>
        Regex.Match(Source("GeekApplication", "Models", "ContentCreator", "MultiAgent", "DailyPostRecords.cs"),
            @"public sealed record RescheduleDraftCommand.*?\npublic static class EditLimits.*?\n}\n", RegexOptions.Singleline).Value;

    private static string RepositoryEdit() =>
        Regex.Match(Source("GeekRepository", "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs"),
            @"public async Task<Result<EditedDraft>> EditAsync.*?\n    \}\n", RegexOptions.Singleline).Value;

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
        Assert.Contains("RescheduleLimits.Decide(draft, post?.ToModel(), now)", move, StringComparison.Ordinal);
        Assert.Contains("RescheduleLimits.PublishingAfterMove(draft, command.PlannedAt, moved?.Id, command.MovedPostNote)", move, StringComparison.Ordinal);
        Assert.Contains("RescheduleLimits.Revived()", move, StringComparison.Ordinal);
        // A revived draft's post is deleted by a compare-and-set on the state it was read in, in the same transaction.
        var delete = move.IndexOf("DELETE FROM geek_publishing.posts", StringComparison.Ordinal);
        Assert.True(delete > 0 && delete < move.IndexOf("SET planned_for = @plannedFor::date", StringComparison.Ordinal));
        Assert.Contains("AND status = @PostStatus", move[delete..], StringComparison.Ordinal);
        Assert.Contains("reviewed_at = CASE WHEN @revives THEN NULL ELSE reviewed_at END", move, StringComparison.Ordinal);
        Assert.Contains("review_state = @review", move, StringComparison.Ordinal);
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
        // A failed post's draft is revived only while its account is connected: one that must be connected again is refused first.
        var reconnect = move.IndexOf("NeedsReconnectAsync(conn, tx, workspaceId, failedAccountId, ct)", StringComparison.Ordinal);
        Assert.True(reconnect > 0 && reconnect < delete, "The account is checked before the failed post is deleted.");
        Assert.Contains("Reconnect the {PlatformWords(platform)} account in Accounts first, then move the draft.", move, StringComparison.Ordinal);
    }

    [Fact]
    public void Scheduling_a_draft_again_replaces_its_failed_post_of_any_kind_to_a_connected_account()
    {
        // Jeff, 16 Dec 2026: a Google post's draft approved at 3:40 PM was refused by a failed send from 11 Dec ("delete the failed post").
        var repository = Source("GeekRepository", "Repositories", "Publishing", "PostRepository.cs");
        var create = Regex.Match(repository, @"public async Task<Result<Post>> CreateAsync.*?\n    \}\n", RegexOptions.Singleline).Value;
        Assert.NotEmpty(create);
        var connected = create.IndexOf("account.Status != SocialAccountStatuses.Connected", StringComparison.Ordinal);
        var replaced = create.IndexOf("WHERE id = ANY(@Ids) AND status = 'failed';", StringComparison.Ordinal);
        Assert.True(connected > 0 && replaced > connected, "The account is checked connected, then its failed posts of the draft are replaced.");
        Assert.DoesNotContain("IsTryAgain", create, StringComparison.Ordinal);
        Assert.DoesNotContain("delete the failed post", create, StringComparison.OrdinalIgnoreCase);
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

    // ----- The identity a move never changes (migration 0135) -----

    private static string Script0135() => Regex.Replace(Source("GeekRepository", "Migrations", "Sql", "0135_draft_written_for.sql"), @"--[^\n]*", string.Empty);

    [Fact]
    public void Migration_0135_only_adds_written_for_fills_it_without_a_clash_and_indexes_it()
    {
        var script = Script0135();
        static string OneLine(string text) => Regex.Replace(text, @"\s+", " ").Trim();
        // Additive: nothing dropped, deleted, renamed or retyped; the one column added is nullable.
        Assert.DoesNotMatch(new Regex(@"\b(DROP\s+(TABLE|COLUMN|INDEX)|DELETE\s+FROM|TRUNCATE|RENAME|ALTER\s+COLUMN|SET\s+NOT\s+NULL)\b", RegexOptions.IgnoreCase), script);
        Assert.Equal(["written_for"], Regex.Matches(script, @"ADD COLUMN IF NOT EXISTS (\w+) date NULL;").Select(m => m.Groups[1].Value));
        Assert.Equal(["ck_agent_run_drafts_written_for"], Regex.Matches(script, @"DROP CONSTRAINT IF EXISTS (\w+)").Select(m => m.Groups[1].Value));
        Assert.Contains("CHECK (written_for IS NULL OR method IN ('daily_post', 'campaign_post'))", OneLine(script), StringComparison.Ordinal);

        // The only rows written are the two fills, each setting written_for alone and only where it is still empty, and never onto a key
        // another draft holds.
        var updates = Regex.Matches(script, @"UPDATE content_creator\.agent_run_drafts d\s+SET (\w+) =").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(["written_for", "written_for"], updates);
        Assert.Equal(2, Regex.Matches(script, @"written_for IS NULL\s+AND d\.planned_for IS NOT NULL").Count);
        Assert.Equal(2, Regex.Matches(script, @"AND NOT EXISTS \(").Count);
        Assert.Contains("SET written_for = d.planned_for WHERE d.method = 'daily_post'", OneLine(script), StringComparison.Ordinal);
        // A campaign draft's day: its graphic's file name, compared as text and never cast, else planned_for; one draft a key, ranked.
        Assert.Contains("left(m.name, 11) = to_char((d.planned_for + k)::timestamp, 'YYYY-MM-DD') || ' '", script, StringComparison.Ordinal);
        Assert.Contains("d.planned_for) AS day", script, StringComparison.Ordinal);
        Assert.Contains("PARTITION BY n.workspace_id, n.campaign, n.day, n.platform, n.variant", script, StringComparison.Ordinal);
        Assert.Contains("AND r.pick = 1", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"::\s*date|\bCAST\s*\(", RegexOptions.IgnoreCase), Regex.Match(script, @"WITH named AS.*", RegexOptions.Singleline).Value);

        // Both identity indexes are made after the fills, partial on each method, written_for in place of the moved slot.
        Assert.Contains("CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_run_drafts_daily_written ON content_creator.agent_run_drafts (workspace_id, written_for, platform) WHERE method = 'daily_post';",
            OneLine(script), StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_run_drafts_campaign_written ON content_creator.agent_run_drafts (workspace_id, campaign, written_for, platform, variant) WHERE method = 'campaign_post';",
            OneLine(script), StringComparison.Ordinal);
        Assert.True(script.IndexOf("CREATE UNIQUE INDEX", StringComparison.Ordinal) > script.LastIndexOf("UPDATE content_creator", StringComparison.Ordinal));
        // The slot indexes of 0127 and 0131 stay: a true clash is still refused by them.
        Assert.DoesNotContain("ux_agent_run_drafts_campaign_slot", script, StringComparison.Ordinal);
        Assert.DoesNotContain("ux_agent_run_drafts_daily_place", script, StringComparison.Ordinal);
    }

    private static string RepositoryMethod(string signature) =>
        Regex.Match(Source("GeekRepository", "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs"),
            Regex.Escape(signature) + @".*?\n    \}\n", RegexOptions.Singleline).Value;

    [Fact]
    public void Writing_a_campaign_day_again_replaces_the_drafts_written_for_it_where_they_stand_and_never_adds_beside_a_moved_one()
    {
        var save = RepositoryMethod("public async Task<Result<IReadOnlyList<AgentRunDraft>>> SaveCampaignAsync");
        Assert.NotEmpty(save);
        Assert.DoesNotContain("ON CONFLICT", save, StringComparison.Ordinal);
        // Found by its identity, which a move never changes: campaign, day written for, place and variant.
        Assert.Contains("AND campaign = @campaign", save, StringComparison.Ordinal);
        Assert.Contains("AND platform = @Platform", save, StringComparison.Ordinal);
        Assert.Contains("AND variant = @Variant", save, StringComparison.Ordinal);
        Assert.Contains("AND (written_for = @day::date", save, StringComparison.Ordinal);
        // Its words and graphic are replaced; its time and day, where Jeff moved it, are not touched.
        var set = Regex.Match(save, @"UPDATE content_creator\.agent_run_drafts\s+SET(.*?)WHERE id =", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("body_text = @BodyText", set, StringComparison.Ordinal);
        Assert.Contains("media_id = @MediaId", set, StringComparison.Ordinal);
        Assert.DoesNotContain("planned_for", set, StringComparison.Ordinal);
        Assert.DoesNotContain("planned_at", set, StringComparison.Ordinal);
        // A new one is put at its slot, written for its day; a slot another draft was moved onto refuses the day, with nothing written.
        Assert.Contains("planned_for, post_kind, campaign, variant, callout, tool, use_case, planned_at, written_for)", save, StringComparison.Ordinal);
        Assert.Contains("PostgresErrorCodes.UniqueViolation", save, StringComparison.Ordinal);

        // GeekAPI's redraw takes the drafts written for the day, and hands the slots only for a draft not found.
        var days = Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "CampaignDays.cs");
        Assert.Contains("d.Campaign == campaign && d.WrittenFor == day", days, StringComparison.Ordinal);
        Assert.Contains("CampaignVariants.PlannedAt(day, draft.Variant!, zone)", days, StringComparison.Ordinal);
        Assert.DoesNotContain("draft.PlannedAt!.Value, post.Headline", days, StringComparison.Ordinal);
        Assert.Contains("(d.WrittenFor ?? d.PlannedFor) == day", Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "DailyPostDays.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_redraw_of_a_campaign_day_is_saved_at_the_slots_campaign_limits_accept_wherever_its_drafts_were_moved()
    {
        // The redraw's command names each variant's slot of the day written for, so a draft moved to another day is still saved, onto itself.
        var zone = TimeZoneInfo.FindSystemTimeZoneById(CampaignDays.TimeZone);
        var command = new SaveCampaignDraftsCommand("test-week-1", Saturday, DailyPostKinds.Problem, "Gusto", "AI Payroll Tax",
            DailyPostPlaces.All.SelectMany(place => CampaignVariants.All.Select(v =>
                new NewCampaignDraft(place, v, $"Callout {v}", CampaignVariants.PlannedAt(Saturday, v, zone), "Payroll Night", "Caption.", Guid.NewGuid()))).ToList());
        Assert.Null(CampaignLimits.Problem(command));
        // A moved instant two days off, as the redraw sent before 0135, is what the limits refuse.
        Assert.NotNull(CampaignLimits.Problem(command with { Drafts = [command.Drafts[0] with { PlannedAt = At(Sunday, 9).AddDays(1) }] }));
    }

    [Fact]
    public void Writing_a_daily_day_leaves_a_place_a_moved_draft_holds_and_takes_back_the_graphic_drawn_for_it()
    {
        var save = RepositoryMethod("public async Task<Result<IReadOnlyList<AgentRunDraft>>> SaveDailyAsync");
        var skip = save.IndexOf("continue;", StringComparison.Ordinal);
        var insert = save.IndexOf("INSERT INTO content_creator.agent_run_drafts", StringComparison.Ordinal);
        Assert.True(skip > 0 && insert > skip, "A place a moved draft holds is left before anything is inserted.");
        Assert.True(save.IndexOf("MarkDrawnFileStoredAsync", StringComparison.Ordinal) > insert, "A place left saves no graphic.");

        var days = Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "DailyPostDays.cs");
        var written = Regex.Match(days, @"private async Task<IReadOnlyList<AgentRunDraft>> WriteStartedAsync.*?\n    \}\n", RegexOptions.Singleline).Value;
        Assert.Contains("var unused = staged.Where(mediaId => !kept.Contains(mediaId)).ToList();", written, StringComparison.Ordinal);
        Assert.Contains("await graphics.AbandonAsync(plan.WorkspaceId, mediaId)", written, StringComparison.Ordinal);
    }

    [Fact]
    public void The_repository_edits_the_draft_and_invalidates_approval_in_one_transaction_with_both_locked()
    {
        var edit = RepositoryEdit();
        Assert.NotEmpty(edit);
        Assert.Contains("ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct)", edit, StringComparison.Ordinal);
        Assert.Contains("draft.UpdatedAt != command.ExpectedUpdatedAt", edit, StringComparison.Ordinal);
        Assert.Contains("EditLimits.DraftRefusal(draft)", edit, StringComparison.Ordinal);
        Assert.Contains("EditLimits.PostRefusal(post.ToModel())", edit, StringComparison.Ordinal);
        Assert.Contains("FROM geek_publishing.posts WHERE id = @postId AND workspace_id = @workspaceId FOR UPDATE;", edit, StringComparison.Ordinal);
        // Edit-Invalidates-Approval: un-sent scheduled posts are deleted, then draft is updated with waiting + validation_report, then approval_events logged, then new graphic stored, then one commit.
        var delete = edit.IndexOf("DELETE FROM geek_publishing.posts", StringComparison.Ordinal);
        var draft = edit.IndexOf("UPDATE content_creator.agent_run_drafts", StringComparison.Ordinal);
        var audit = edit.IndexOf("INSERT INTO geek_publishing.approval_events", StringComparison.Ordinal);
        var stored = edit.IndexOf("MarkDrawnFileStoredAsync", StringComparison.Ordinal);
        var commit = edit.IndexOf("await tx.CommitAsync(ct);", StringComparison.Ordinal);
        Assert.True(delete > 0 && draft > delete && audit > draft && stored > audit && commit > stored,
            "Scheduled post cancelled, draft updated, approval_events appended, new graphic stored, then one commit.");
        // A failed post goes with it, as a move deletes it when it revives the draft (Jeff, 16 Dec 2026).
        Assert.Contains("AND ((status = 'scheduled' AND prepared_at IS NULL) OR status = 'failed')", edit[delete..draft], StringComparison.Ordinal);
        Assert.Single(Regex.Matches(edit, @"CommitAsync"));
        var set = Regex.Match(edit[draft..], @"SET(.*?)WHERE", RegexOptions.Singleline).Groups[1].Value;
        foreach (var kept in new[] { "planned_at", "planned_for", "written_for" })
            Assert.DoesNotContain(kept, set, StringComparison.Ordinal);
        Assert.Contains("validation_report", set, StringComparison.Ordinal);
        Assert.Contains("validation_content_hash", set, StringComparison.Ordinal);
        Assert.Contains("review_state = CASE WHEN @invalidatesApproval THEN", set, StringComparison.Ordinal);
    }

    [Fact]
    public void The_edit_and_the_internal_mirrors_run_the_one_path()
    {
        var api = Source("GeekAPI", "Controllers", "ContentCreator", "MultiAgent", "DailyPostsController.cs");
        var route = Regex.Match(api, @"\[HttpPost\(""drafts/\{draftId:guid\}/edit""\)\](.*?)\n    \}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("OperatorAsync(ct)", route, StringComparison.Ordinal);
        Assert.Contains("editedDrafts.EditAsync(workspace!.Id, draftId, request, ct)", route, StringComparison.Ordinal);

        var mirrors = Regex.Match(api, @"\[Route\(""api/geek-content-creator/internal/drafts""\)\].*?\n}\n", RegexOptions.Singleline).Value;
        Assert.Contains("operators.GetOperatorAsync(ct)", mirrors, StringComparison.Ordinal);
        Assert.Contains("[HttpPost(\"{draftId:guid}/reschedule\")]", mirrors, StringComparison.Ordinal);
        Assert.Contains("movedDrafts.MoveAsync(workspace.Value!.Id, draftId, plannedAt, ct)", mirrors, StringComparison.Ordinal);
        Assert.Contains("[HttpPost(\"{draftId:guid}/edit\")]", mirrors, StringComparison.Ordinal);
        Assert.Contains("editedDrafts.EditAsync(workspace.Value!.Id, draftId, request, ct)", mirrors, StringComparison.Ordinal);
        Assert.DoesNotContain("Approve", mirrors, StringComparison.Ordinal);

        var repository = Source("GeekRepository", "Controllers", "ContentCreator", "MultiAgent", "AgentRunStoreControllers.cs");
        var store = Regex.Match(repository, @"\[HttpPost\(""\{draftId:guid\}/edit""\)\](.*?)\n    \}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("daily.EditAsync(workspaceId, draftId, command, ct)", store, StringComparison.Ordinal);

        var registration = Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "DailyPostRegistration.cs");
        Assert.Contains("services.AddScoped<IDraftGraphics, DraftGraphics>();", registration, StringComparison.Ordinal);
        Assert.Contains("services.AddScoped<EditedDrafts>();", registration, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeekApi_sends_an_edit_to_geek_repository_on_the_drafts_workspace_route_and_reads_the_draft_and_its_post()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var world = new World();
        var draft = world.GoodCampaign(PostPlatforms.Facebook, At(Saturday, 9));
        var post = new Post(Guid.NewGuid(), Workspace, draft.Id, PostPlatforms.Facebook, PostTypes.Graphic, "Payroll Panic", draft.BodyText, Guid.NewGuid(), null, null,
            PostStatuses.Scheduled, At(Saturday, 9), null, null, world.Clock.GetUtcNow(), world.Clock.GetUtcNow(), AccountId: Guid.NewGuid());
        var handler = new Recording(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new EditedDraft(draft with { Title = "Payroll Panic" }, post), web), Encoding.UTF8, "application/json"),
        });
        var store = (IDailyDraftStore)new HttpAgentRunStores(
            new HttpClient(handler) { BaseAddress = new Uri("http://geek-repository.test/") }, NullLogger<HttpAgentRunStores>.Instance);

        var answered = await store.EditAsync(Workspace, draft.Id,
            new EditDraftCommand(draft.UpdatedAt, draft.BodyText, "Payroll Panic", draft.Callout, post.MediaId, draft.Graphic));

        Assert.True(answered.IsSuccess, answered.Error);
        Assert.Equal(("Payroll Panic", draft.WrittenFor, post.Id), (answered.Value!.Draft.Title, answered.Value.Draft.WrittenFor, answered.Value.EditedPost!.Id));
        var sent = Assert.Single(handler.Requests);
        Assert.Equal((HttpMethod.Post, $"/repo/content-creator/drafts/{draft.Id}/edit", Workspace.ToString()), (sent.Method, sent.Path, sent.Workspace));
        Assert.Contains("\"expectedUpdatedAt\":", sent.Body, StringComparison.Ordinal);
        Assert.Contains("\"callout\":\"Still filing payroll taxes by hand?\"", sent.Body, StringComparison.Ordinal);
    }
}
