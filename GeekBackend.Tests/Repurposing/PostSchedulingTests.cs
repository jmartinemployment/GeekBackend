using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Media;
using GeekAPI.Services.Repurposing.Publishing;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekBackend.Tests.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The publishing schedule on GeekAPI's scheduler: a post is claimed at its time, held once for the longest send, sent, and finished
/// published or failed with why; a Reel is prepared half an hour before, and a preparation or a send for a time the post has left does
/// nothing; a late post, a disconnected account or a send that throws fails, saying so; a start fails the holds an earlier start left
/// and arms every post and preparation; a start that cannot read, or a claim GeekRepository answers with an error, stops GeekAPI.
/// Nothing is retried on a timer, and nothing is polled: each test waits only for the scheduler's own runs.
/// </summary>
public sealed class PostSchedulingTests
{
    private static readonly Guid Tenant = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000e1");
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    private static readonly DateTimeOffset Time = Noon.AddHours(2);

    /// <summary>The sending store, writing as GeekRepository does: every write compare-and-set on the post's state and time.</summary>
    private sealed class Posts : IHeldPostSendingStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, HeldPostForSending> _rows = [];
        private readonly List<string> _calls = [];
        private readonly List<(Guid Post, ClaimHeldPostCommand Command)> _claims = [];
        private readonly List<(Guid Post, FinishHeldPostCommand Command)> _finished = [];
        private readonly List<(Guid Post, string PlatformMediaId)> _prepared = [];

        public string? ClaimRefusal { get; set; }
        public string? ListRefusal { get; set; }
        public List<HeldPost> Stale { get; } = [];

        public void Put(HeldPostForSending row)
        {
            lock (_gate) _rows[row.Post.Id] = row;
        }

        /// <summary>Moves a post to another time, as a reschedule does in GeekRepository.</summary>
        public void Move(Guid id, DateTimeOffset at)
        {
            lock (_gate) _rows[id] = _rows[id] with { Post = _rows[id].Post with { ScheduledFor = at } };
        }

        public HeldPost Row(Guid id)
        {
            lock (_gate) return _rows[id].Post;
        }

        public int CallCount(string call)
        {
            lock (_gate) return _calls.Count(c => c == call);
        }

        public IReadOnlyList<(Guid Post, ClaimHeldPostCommand Command)> Claims
        {
            get { lock (_gate) return _claims.ToList(); }
        }

        public IReadOnlyList<(Guid Post, FinishHeldPostCommand Command)> Finished
        {
            get { lock (_gate) return _finished.ToList(); }
        }

        public IReadOnlyList<(Guid Post, string PlatformMediaId)> Prepared
        {
            get { lock (_gate) return _prepared.ToList(); }
        }

        public Task<Result<IReadOnlyList<SenderHeldPost>>> ListForSenderAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                _calls.Add("list");
                if (ListRefusal is { } code) return Task.FromResult(Result<IReadOnlyList<SenderHeldPost>>.Failure("GeekRepository did not answer.", code));
                IReadOnlyList<SenderHeldPost> listed = _rows.Values.Select(r => PublishSchedule.SenderOf(r.Post)).ToList();
                return Task.FromResult(Result<IReadOnlyList<SenderHeldPost>>.Success(listed));
            }
        }

        public Task<Result<HeldPostForSending>> ReadScheduledAsync(Guid heldPostId, ReadScheduledHeldPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _calls.Add("read");
                return Task.FromResult(_rows.TryGetValue(heldPostId, out var row) && row.Post.Status == HeldPostStatuses.Scheduled && row.Post.ScheduledFor == command.ScheduledFor
                    ? Result<HeldPostForSending>.Success(row)
                    : Result<HeldPostForSending>.Failure("Not scheduled then.", RepurposingFailureCodes.NotFound));
            }
        }

        public Task<Result<HeldPost>> PrepareAsync(Guid heldPostId, PrepareHeldPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                var row = _rows[heldPostId];
                if (row.Post.Status != HeldPostStatuses.Scheduled || row.Post.ScheduledFor != command.ScheduledFor || row.Post.PreparedAt is not null)
                    return Task.FromResult(Result<HeldPost>.Failure("Moved or prepared.", RepurposingFailureCodes.Conflict));
                _prepared.Add((heldPostId, command.PlatformMediaId));
                var prepared = row.Post with { PlatformMediaId = command.PlatformMediaId, PreparedAt = Noon };
                _rows[heldPostId] = row with { Post = prepared };
                return Task.FromResult(Result<HeldPost>.Success(prepared));
            }
        }

        public Task<Result<HeldPostForSending>> ClaimAsync(Guid heldPostId, ClaimHeldPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _calls.Add("claim");
                _claims.Add((heldPostId, command));
                if (ClaimRefusal is { } code) return Task.FromResult(Result<HeldPostForSending>.Failure("GeekRepository did not answer.", code));
                var row = _rows[heldPostId];
                if (row.Post.Status != HeldPostStatuses.Scheduled || row.Post.ScheduledFor != command.ScheduledFor)
                    return Task.FromResult(Result<HeldPostForSending>.Failure("Moved.", RepurposingFailureCodes.Conflict));
                var claimed = row with { Post = row.Post with { Status = HeldPostStatuses.Publishing, ClaimId = command.ClaimId } };
                _rows[heldPostId] = claimed;
                return Task.FromResult(Result<HeldPostForSending>.Success(claimed));
            }
        }

        public Task<Result<HeldPost>> FinishAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _finished.Add((heldPostId, command));
                var finished = _rows[heldPostId].Post with { Status = command.Status };
                _rows[heldPostId] = _rows[heldPostId] with { Post = finished };
                return Task.FromResult(Result<HeldPost>.Success(finished));
            }
        }

        public Task<Result<IReadOnlyList<HeldPost>>> FailStaleAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default)
        {
            lock (_gate) _calls.Add("fail-stale");
            return Task.FromResult(Result<IReadOnlyList<HeldPost>>.Success(Stale));
        }
    }

    /// <summary>A publisher of one kind of post through one kind of account, answering as the test says.</summary>
    private sealed class Publisher(string accountPlatform, string postType, bool needsPreparation = false) : IHeldPostPublisher
    {
        private readonly List<Guid> _published = [];
        private readonly List<Guid> _prepared = [];

        public Func<HeldPostForSending, Task<PublishOutcome>> Publish { get; set; } = _ => Task.FromResult(PublishOutcome.Done("urn:li:share:1"));
        public Func<HeldPostForSending, Task<string>> Prepare { get; set; } = _ => Task.FromResult("17900000000000001");

        public IReadOnlyList<Guid> Published
        {
            get { lock (_published) return _published.ToList(); }
        }

        public IReadOnlyList<Guid> PreparedPosts
        {
            get { lock (_prepared) return _prepared.ToList(); }
        }

        public bool Sends(string platform, string type) => platform == accountPlatform && type == postType;

        public bool NeedsPreparation => needsPreparation;

        public Task<string> PrepareAsync(HeldPostForSending post, CancellationToken ct)
        {
            lock (_prepared) _prepared.Add(post.Post.Id);
            return Prepare(post);
        }

        public Task<PublishOutcome> PublishAsync(HeldPostForSending post, CancellationToken ct)
        {
            lock (_published) _published.Add(post.Post.Id);
            return Publish(post);
        }
    }

    private sealed record Built(PublishSchedule Schedule, Scheduler Scheduler, Posts Store, RepurposingMediaTests.Heard Heard, FakeTimeProvider Clock, Stops Stops);

    private static HeldPostForSending Row(string network, string postType, string accountPlatform, DateTimeOffset at, string accountStatus = SocialAccountStatuses.Connected, DateTimeOffset? preparedAt = null)
    {
        var account = Guid.NewGuid();
        var post = new HeldPost(
            Guid.NewGuid(), Tenant, null, network, postType, null, "A post.", postType == HeldPostTypes.ShortVideo ? Guid.NewGuid() : null, null,
            null, HeldPostStatuses.Scheduled, at, null, null, Noon, Noon, account, preparedAt is null ? null : "1790", preparedAt);
        var tokens = new SocialAccountTokens(account, Tenant, accountPlatform, "acct", "An account", "cipher", null, null, null, accountStatus,
            accountStatus == SocialAccountStatuses.Connected ? null : "LinkedIn refused the renewal.", Noon, Noon);
        return new HeldPostForSending(post, tokens);
    }

    private static Built Build(params IHeldPostPublisher[] publishers)
    {
        var store = new Posts();
        var heard = new RepurposingMediaTests.Heard();
        var clock = new FakeTimeProvider(Noon);
        var stops = new Stops();
        var services = new ServiceCollection()
            .AddSingleton<IHeldPostSendingStore>(store)
            .AddSingleton<IRepurposeProgressNotifier>(heard)
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var lookup = new HeldPostPublishers(publishers);
        IScheduledWork[] works =
        [
            new PostSendWork(scopes, lookup, NullLogger<PostSendWork>.Instance),
            new ReelPrepareWork(scopes, lookup, NullLogger<ReelPrepareWork>.Instance),
        ];
        // No start delay: from .NET 10 a hosted service's ExecuteAsync begins on a pool thread, so a test could not know when the delay
        // was set. That the delay is the worker's sweep delay is the registration's to show.
        var scheduler = new Scheduler(works, new SchedulerSettings(TimeSpan.Zero), clock, stops, NullLogger<Scheduler>.Instance);
        return new Built(new PublishSchedule(scheduler, lookup), scheduler, store, heard, clock, stops);
    }

    private static List<(Guid Post, string Status)> Told(RepurposingMediaTests.Heard heard)
    {
        lock (heard.Posts) return heard.Posts.ToList();
    }

    [Fact]
    public async Task A_post_is_claimed_at_its_time_held_once_for_the_longest_send_published_and_finished_with_the_networks_id()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);

        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));
        built.Clock.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        await built.Scheduler.IdleAsync();
        Assert.Equal(0, built.Store.CallCount("claim"));

        built.Clock.Advance(TimeSpan.FromSeconds(1));
        await built.Scheduler.IdleAsync();

        var claim = Assert.Single(built.Store.Claims).Command;
        Assert.Equal((Time, PublishTimes.HoldSeconds), (claim.ScheduledFor, claim.ClaimSeconds));
        var (post, finish) = Assert.Single(built.Store.Finished);
        Assert.Equal((row.Post.Id, claim.ClaimId, HeldPostStatuses.Published, "urn:li:share:1", (string?)null), (post, finish.ClaimId, finish.Status, finish.PlatformPostId, finish.Error));
        Assert.Equal([(row.Post.Id, HeldPostStatuses.Publishing), (row.Post.Id, HeldPostStatuses.Published)], Told(built.Heard));
        Assert.Equal(0, built.Scheduler.Armed);
    }

    [Fact]
    public void The_hold_covers_the_push_of_the_largest_short_and_the_calls_around_it_and_the_store_takes_it()
    {
        Assert.Equal(VpsMediaPushClient.PushLimit(YouTubeShortPublisher.LargestShortBytes) + PublishTimes.CallsAllowance, PublishTimes.Hold);
        Assert.InRange(PublishTimes.HoldSeconds, RepurposingLimits.MinLeaseSeconds, RepurposingLimits.MaxLeaseSeconds);
    }

    [Fact]
    public async Task A_reel_is_prepared_half_an_hour_before_and_one_already_prepared_is_not_prepared_again()
    {
        var reels = new Publisher(SocialAccountPlatforms.Instagram, HeldPostTypes.ShortVideo, needsPreparation: true);
        var built = Build(reels);
        var fresh = Row(HeldPostPlatforms.Instagram, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        var prepared = Row(HeldPostPlatforms.Instagram, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time, preparedAt: Noon);
        built.Store.Put(fresh);
        built.Store.Put(prepared);

        built.Schedule.Watch(PublishSchedule.SenderOf(fresh.Post));
        built.Schedule.Watch(PublishSchedule.SenderOf(prepared.Post));
        Assert.Equal(3, built.Scheduler.Armed);

        built.Clock.Advance(TimeSpan.FromMinutes(89));
        await built.Scheduler.IdleAsync();
        Assert.Empty(built.Store.Prepared);

        built.Clock.Advance(TimeSpan.FromMinutes(1));
        await built.Scheduler.IdleAsync();
        Assert.Equal((fresh.Post.Id, "17900000000000001"), Assert.Single(built.Store.Prepared));
        Assert.Equal([fresh.Post.Id], reels.PreparedPosts);
        Assert.Equal(2, built.Scheduler.Armed);
    }

    [Fact]
    public async Task A_reel_unscheduled_or_moved_before_its_preparation_is_not_prepared_for_its_old_time()
    {
        var reels = new Publisher(SocialAccountPlatforms.Facebook, HeldPostTypes.ShortVideo, needsPreparation: true);
        var built = Build(reels);
        var unscheduled = Row(HeldPostPlatforms.Facebook, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Facebook, Time);
        var moved = Row(HeldPostPlatforms.Facebook, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Facebook, Time);
        built.Store.Put(unscheduled);
        built.Store.Put(moved);
        built.Schedule.Watch(PublishSchedule.SenderOf(unscheduled.Post));
        built.Schedule.Watch(PublishSchedule.SenderOf(moved.Post));

        built.Schedule.Forget(unscheduled.Post.Id);
        // Moved in GeekRepository by another instance, so this one's timers still hold the old time.
        built.Store.Move(moved.Post.Id, Time.AddDays(1));
        built.Clock.Advance(TimeSpan.FromHours(2));
        await built.Scheduler.IdleAsync();

        Assert.Empty(reels.PreparedPosts);
        Assert.Empty(built.Store.Prepared);
        Assert.Empty(reels.Published);
        Assert.Empty(built.Store.Finished);
        Assert.Equal(1, built.Store.CallCount("claim"));
    }

    [Fact]
    public async Task A_preparation_that_finishes_after_its_reel_moved_keeps_nothing_and_the_send_for_the_old_time_takes_nothing()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reels = new Publisher(SocialAccountPlatforms.Instagram, HeldPostTypes.ShortVideo, needsPreparation: true)
        {
            Prepare = _ =>
            {
                started.SetResult();
                return release.Task;
            },
        };
        var built = Build(reels);
        var row = Row(HeldPostPlatforms.Instagram, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        built.Store.Put(row);
        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));

        built.Clock.Advance(TimeSpan.FromMinutes(90));
        var preparing = built.Scheduler.IdleAsync();
        await started.Task;
        built.Store.Move(row.Post.Id, Time.AddHours(3));
        release.SetResult("17900000000000002");
        await preparing;

        Assert.Equal([row.Post.Id], reels.PreparedPosts);
        Assert.Empty(built.Store.Prepared);
        Assert.Null(built.Store.Row(row.Post.Id).PreparedAt);

        built.Clock.Advance(TimeSpan.FromMinutes(30));
        await built.Scheduler.IdleAsync();
        Assert.Empty(reels.Published);
        Assert.Empty(built.Store.Finished);
    }

    [Fact]
    public async Task A_post_more_than_fifteen_minutes_late_is_claimed_and_fails_as_having_missed_its_time_without_being_sent()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInOrganization, HeldPostTypes.CarouselPdf);
        var built = Build(linkedIn);
        var row = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.CarouselPdf, SocialAccountPlatforms.LinkedInOrganization, Noon.AddMinutes(-16));
        built.Store.Put(row);

        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));
        built.Clock.Advance(TimeSpan.Zero);
        await built.Scheduler.IdleAsync();

        var finish = Assert.Single(built.Store.Finished).Command;
        Assert.Equal(HeldPostStatuses.Failed, finish.Status);
        Assert.Equal("The post missed its time: GeekAPI reached it 16 minutes late, and a post more than 15 minutes late is not sent.", finish.Error);
        Assert.Empty(linkedIn.Published);
        Assert.Equal([(row.Post.Id, HeldPostStatuses.Publishing), (row.Post.Id, HeldPostStatuses.Failed)], Told(built.Heard));
    }

    [Fact]
    public async Task An_account_to_connect_again_a_kind_no_one_sends_and_a_send_that_throws_each_fail_saying_why()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost)
        {
            Publish = _ => throw new HttpRequestException("The connection was reset."),
        };
        var built = Build(linkedIn);
        var reconnect = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon, SocialAccountStatuses.NeedsReconnect);
        var nobody = Row(HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Noon);
        var throws = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon);
        foreach (var row in new[] { reconnect, nobody, throws })
        {
            built.Store.Put(row);
            built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));
        }

        built.Clock.Advance(TimeSpan.Zero);
        await built.Scheduler.IdleAsync();

        string Error(HeldPostForSending row) => built.Store.Finished.Single(f => f.Post == row.Post.Id).Command.Error!;
        Assert.Equal("The account must be connected again: LinkedIn refused the renewal.", Error(reconnect));
        Assert.Equal("GeekAPI has no way to send a short_video through a youtube account.", Error(nobody));
        Assert.Equal("Sending the post failed partway (HttpRequestException), so it may have been published. Check the account before scheduling it again.", Error(throws));
        Assert.All(built.Store.Finished, f => Assert.Equal(HeldPostStatuses.Failed, f.Command.Status));
    }

    [Fact]
    public async Task A_post_moved_since_its_timer_was_armed_is_left_and_a_claim_the_store_cannot_answer_stops_geekapi()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var moved = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon);
        built.Store.Put(moved);
        built.Schedule.Watch(PublishSchedule.SenderOf(moved.Post));
        built.Store.Move(moved.Post.Id, Noon.AddDays(1));

        built.Clock.Advance(TimeSpan.Zero);
        await built.Scheduler.IdleAsync();
        Assert.Equal((1, 0), (built.Store.CallCount("claim"), built.Scheduler.Armed));
        Assert.Empty(built.Store.Finished);

        var unanswered = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon.AddMinutes(5));
        built.Store.Put(unanswered);
        built.Store.ClaimRefusal = RepurposingFailureCodes.StoreUnavailable;
        built.Schedule.Watch(PublishSchedule.SenderOf(unanswered.Post));
        built.Clock.Advance(TimeSpan.FromMinutes(5));
        await built.Scheduler.IdleAsync();
        built.Store.ClaimRefusal = null;
        built.Clock.Advance(TimeSpan.FromHours(1));
        await built.Scheduler.IdleAsync();

        Assert.Equal((2, 0), (built.Store.CallCount("claim"), built.Scheduler.Armed));
        Assert.Empty(linkedIn.Published);
        Assert.Equal(HeldPostStatuses.Scheduled, built.Store.Row(unanswered.Post.Id).Status);
        Assert.Equal(
            ($"post-send {unanswered.Post.Id} could not be claimed at its time, so it did not run; GeekAPI's next start loads it again", "GeekRepository did not answer."),
            Assert.Single(built.Stops.Stopped));
    }

    [Fact]
    public async Task A_start_fails_the_holds_left_by_an_earlier_one_and_arms_every_scheduled_post_and_preparation()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost);
        var reels = new Publisher(SocialAccountPlatforms.Instagram, HeldPostTypes.ShortVideo, needsPreparation: true);
        var built = Build(linkedIn, reels);
        var post = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        var reel = Row(HeldPostPlatforms.Instagram, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        built.Store.Put(post);
        built.Store.Put(reel);
        var stale = post.Post with { Id = Guid.NewGuid(), Status = HeldPostStatuses.Failed, ErrorMessage = PostSendWork.StaleError };
        built.Store.Stale.Add(stale);

        await built.Scheduler.StartAsync(CancellationToken.None);
        await built.Scheduler.Loaded;

        Assert.Equal(3, built.Scheduler.Armed);
        Assert.Equal(1, built.Store.CallCount("fail-stale"));
        Assert.Equal([(stale.Id, HeldPostStatuses.Failed)], Told(built.Heard));
        Assert.Empty(built.Stops.Stopped);

        built.Schedule.Forget(reel.Post.Id);
        Assert.Equal(1, built.Scheduler.Armed);
        await built.Scheduler.StopAsync(CancellationToken.None);
        built.Scheduler.Dispose();
        Assert.Equal(0, built.Scheduler.Armed);
    }

    [Fact]
    public async Task A_start_that_cannot_read_the_posts_stops_geekapi_and_does_not_ask_again()
    {
        var built = Build(new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost));
        built.Store.Put(Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time));
        built.Store.ListRefusal = RepurposingFailureCodes.StoreUnavailable;

        await built.Scheduler.StartAsync(CancellationToken.None);
        await built.Scheduler.Loaded;
        built.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(
            ("The scheduler's post-send items could not be loaded at GeekAPI's start", "The scheduled posts could not be read: GeekRepository did not answer."),
            Assert.Single(built.Stops.Stopped));
        Assert.Equal((1, 0), (built.Store.CallCount("list"), built.Scheduler.Armed));
        await built.Scheduler.StopAsync(CancellationToken.None);
        built.Scheduler.Dispose();
    }
}
