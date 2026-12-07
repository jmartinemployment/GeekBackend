using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The publishing schedule on GeekAPI's scheduler: a post is claimed at its time, held once for the longest send, sent, and finished
/// published or failed with why; a Reel is prepared half an hour before, and a preparation or a send for a time the post has left does
/// nothing; a late post, a disconnected account or a send that throws fails, saying so; a post in the demo account's workspace reaches
/// no publisher and ends not sent, and its Reel is never prepared; a start fails the holds an earlier start left and arms every post and
/// preparation; a start that cannot read, or a claim GeekRepository answers with an error, stops GeekAPI.
/// Nothing is retried on a timer, and nothing is polled: each test waits only for the scheduler's own runs.
/// </summary>
public sealed class PostSchedulingTests
{
    private static readonly Guid Workspace = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000e1");
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    private static readonly DateTimeOffset Time = Noon.AddHours(2);

    /// <summary>The sending store, writing as GeekRepository does: every write compare-and-set on the post's state and time.</summary>
    private sealed class Posts : IPostSendingStore
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, PostForSending> _rows = [];
        private readonly List<string> _calls = [];
        private readonly List<(Guid Post, ClaimPostCommand Command)> _claims = [];
        private readonly List<(Guid Post, FinishPostCommand Command)> _finished = [];
        private readonly List<(Guid Post, string PlatformMediaId)> _prepared = [];

        public string? ClaimRefusal { get; set; }
        public string? FinishRefusal { get; set; }
        public string? ListRefusal { get; set; }
        public List<Post> Stale { get; } = [];

        public void Put(PostForSending row)
        {
            lock (_gate) _rows[row.Post.Id] = row;
        }

        /// <summary>Moves a post to another time, as a reschedule does in GeekRepository.</summary>
        public void Move(Guid id, DateTimeOffset at)
        {
            lock (_gate) _rows[id] = _rows[id] with { Post = _rows[id].Post with { ScheduledFor = at } };
        }

        public Post Row(Guid id)
        {
            lock (_gate) return _rows[id].Post;
        }

        public int CallCount(string call)
        {
            lock (_gate) return _calls.Count(c => c == call);
        }

        public IReadOnlyList<(Guid Post, ClaimPostCommand Command)> Claims
        {
            get { lock (_gate) return _claims.ToList(); }
        }

        public IReadOnlyList<(Guid Post, FinishPostCommand Command)> Finished
        {
            get { lock (_gate) return _finished.ToList(); }
        }

        public IReadOnlyList<(Guid Post, string PlatformMediaId)> Prepared
        {
            get { lock (_gate) return _prepared.ToList(); }
        }

        public Task<Result<IReadOnlyList<SenderPost>>> ListForSenderAsync(CancellationToken ct = default)
        {
            lock (_gate)
            {
                _calls.Add("list");
                if (ListRefusal is { } code) return Task.FromResult(Result<IReadOnlyList<SenderPost>>.Failure("GeekRepository did not answer.", code));
                IReadOnlyList<SenderPost> listed = _rows.Values.Select(r => PublishSchedule.SenderOf(r.Post)).ToList();
                return Task.FromResult(Result<IReadOnlyList<SenderPost>>.Success(listed));
            }
        }

        public Task<Result<PostForSending>> ReadScheduledAsync(Guid heldPostId, ReadScheduledPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _calls.Add("read");
                return Task.FromResult(_rows.TryGetValue(heldPostId, out var row) && row.Post.Status == PostStatuses.Scheduled && row.Post.ScheduledFor == command.ScheduledFor
                    ? Result<PostForSending>.Success(row)
                    : Result<PostForSending>.Failure("Not scheduled then.", StoreFailureCodes.NotFound));
            }
        }

        public Task<Result<Post>> PrepareAsync(Guid heldPostId, PreparePostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                var row = _rows[heldPostId];
                if (row.Post.Status != PostStatuses.Scheduled || row.Post.ScheduledFor != command.ScheduledFor || row.Post.PreparedAt is not null)
                    return Task.FromResult(Result<Post>.Failure("Moved or prepared.", StoreFailureCodes.Conflict));
                _prepared.Add((heldPostId, command.PlatformMediaId));
                var prepared = row.Post with { PlatformMediaId = command.PlatformMediaId, PreparedAt = Noon };
                _rows[heldPostId] = row with { Post = prepared };
                return Task.FromResult(Result<Post>.Success(prepared));
            }
        }

        public Task<Result<PostForSending>> ClaimAsync(Guid heldPostId, ClaimPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _calls.Add("claim");
                _claims.Add((heldPostId, command));
                if (ClaimRefusal is { } code) return Task.FromResult(Result<PostForSending>.Failure("GeekRepository did not answer.", code));
                var row = _rows[heldPostId];
                var scheduled = row.Post.Status == PostStatuses.Scheduled && row.Post.ScheduledFor == command.ScheduledFor;
                var again = command.Again && row.Post.Status == PostStatuses.Failed && PostFailureKinds.IsTryAgain(row.Post.FailureKind);
                if (!scheduled && !again)
                    return Task.FromResult(Result<PostForSending>.Failure("Moved.", StoreFailureCodes.Conflict));
                var claimed = row with
                {
                    Post = row.Post with { Status = PostStatuses.Publishing, ClaimId = command.ClaimId, ErrorMessage = null, FailureKind = null },
                };
                _rows[heldPostId] = claimed;
                return Task.FromResult(Result<PostForSending>.Success(claimed));
            }
        }

        public Task<Result<Post>> FinishAsync(Guid heldPostId, FinishPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                if (FinishRefusal is { } code) return Task.FromResult(Result<Post>.Failure("GeekRepository did not answer.", code));
                _finished.Add((heldPostId, command));
                var finished = _rows[heldPostId].Post with
                {
                    Status = command.Status,
                    PlatformPostId = command.PlatformPostId,
                    ErrorMessage = command.Error,
                    FailureKind = command.Status == PostStatuses.Failed ? command.FailureKind ?? PostFailureKinds.Other : null,
                };
                _rows[heldPostId] = _rows[heldPostId] with { Post = finished };
                return Task.FromResult(Result<Post>.Success(finished));
            }
        }

        public Task<Result<IReadOnlyList<Post>>> FailStaleAsync(FailStalePostsCommand command, CancellationToken ct = default)
        {
            lock (_gate) _calls.Add("fail-stale");
            return Task.FromResult(Result<IReadOnlyList<Post>>.Success(Stale));
        }
    }

    /// <summary>Every post's workspace, as GeekRepository reads it: the demo account's or not, or a read that fails.</summary>
    private sealed class Workspaces : IWorkspaceStore
    {
        public bool Demo { get; set; }
        public string? Refusal { get; set; }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Refusal is { } code
                ? Result<Workspace>.Failure("GeekRepository did not answer.", code)
                : Result<Workspace>.Success(new Workspace(workspaceId, Guid.NewGuid(), "Geek", 1, Noon, Demo)));

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>A publisher of one kind of post through one kind of account, answering as the test says.</summary>
    private sealed class Publisher(string accountPlatform, string postType, bool needsPreparation = false) : IPostPublisher
    {
        private readonly List<Guid> _published = [];
        private readonly List<Guid> _prepared = [];

        public Func<PostForSending, Task<PublishOutcome>> Publish { get; set; } = _ => Task.FromResult(PublishOutcome.Done("urn:li:share:1"));
        public Func<PostForSending, Task<string>> Prepare { get; set; } = _ => Task.FromResult("17900000000000001");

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

        public Task<string> PrepareAsync(PostForSending post, CancellationToken ct)
        {
            lock (_prepared) _prepared.Add(post.Post.Id);
            return Prepare(post);
        }

        public Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
        {
            lock (_published) _published.Add(post.Post.Id);
            return Publish(post);
        }
    }

    private sealed record Built(
        PublishSchedule Schedule, Scheduler Scheduler, Posts Store, RepurposingMediaTests.Heard Heard, FakeTimeProvider Clock, Stops Stops, StagingCalls Staging,
        Workspaces Workspaces, PostSendWork Sender);

    private static PostForSending Row(string network, string postType, string accountPlatform, DateTimeOffset at, string accountStatus = SocialAccountStatuses.Connected, DateTimeOffset? preparedAt = null)
    {
        var account = Guid.NewGuid();
        var post = new Post(
            Guid.NewGuid(), Workspace, null, network, postType, null, "A post.", postType == PostTypes.ShortVideo ? Guid.NewGuid() : null, null,
            null, PostStatuses.Scheduled, at, null, null, Noon, Noon, account, preparedAt is null ? null : "1790", preparedAt);
        var tokens = new SocialAccountTokens(account, Workspace, accountPlatform, "acct", "An account", false, "cipher", null, null, null, accountStatus,
            accountStatus == SocialAccountStatuses.Connected ? null : "LinkedIn refused the renewal.", Noon, Noon);
        return new PostForSending(post, tokens);
    }

    private static Built Build(params IPostPublisher[] publishers)
    {
        var store = new Posts();
        var heard = new RepurposingMediaTests.Heard();
        var clock = new FakeTimeProvider(Noon);
        var stops = new Stops();
        var staging = new StagingCalls();
        var workspaces = new Workspaces();
        var services = new ServiceCollection()
            .AddSingleton<IPostSendingStore>(store)
            .AddSingleton<IWorkspaceStore>(workspaces)
            .AddSingleton<IPublishingNotifier>(heard)
            .AddSingleton<GeekAPI.Services.ContentCreator.MultiAgent.Media.IMediaStaging>(staging)
            .BuildServiceProvider();
        var scopes = services.GetRequiredService<IServiceScopeFactory>();
        var lookup = new PostPublishers(publishers);
        var sender = new PostSendWork(scopes, lookup, NullLogger<PostSendWork>.Instance);
        IScheduledWork[] works =
        [
            sender,
            new ReelPrepareWork(scopes, lookup, NullLogger<ReelPrepareWork>.Instance),
        ];
        // No start delay: from .NET 10 a hosted service's ExecuteAsync begins on a pool thread, so a test could not know when the delay
        // was set. That the delay is the worker's sweep delay is the registration's to show.
        var scheduler = new Scheduler(works, new SchedulerSettings(TimeSpan.Zero), clock, stops, NullLogger<Scheduler>.Instance);
        return new Built(new PublishSchedule(scheduler, lookup), scheduler, store, heard, clock, stops, staging, workspaces, sender);
    }

    private static List<(Guid Post, string Status)> Told(RepurposingMediaTests.Heard heard)
    {
        lock (heard.Posts) return heard.Posts.ToList();
    }

    [Fact]
    public async Task A_release_sends_the_post_once_now_records_the_outcome_and_tells_the_screen_as_a_timer_does()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post);

        Assert.Equal((PostStatuses.Published, "urn:li:share:1", (string?)null), (released.Value!.Status, released.Value.PlatformPostId, released.Value.ErrorMessage));
        var claim = Assert.Single(built.Store.Claims).Command;
        Assert.Equal((Time, PublishTimes.HoldSeconds), (claim.ScheduledFor, claim.ClaimSeconds));
        var (post, finish) = Assert.Single(built.Store.Finished);
        Assert.Equal((row.Post.Id, claim.ClaimId, PostStatuses.Published, "urn:li:share:1", (string?)null), (post, finish.ClaimId, finish.Status, finish.PlatformPostId, finish.Error));
        Assert.Equal([row.Post.Id], linkedIn.Published);
        Assert.Equal([(row.Post.Id, PostStatuses.Publishing), (row.Post.Id, PostStatuses.Published)], Told(built.Heard));
    }

    [Fact]
    public async Task A_release_sends_before_the_posts_time_and_the_time_passing_sends_nothing_more()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post);
        Assert.Equal(PostStatuses.Published, released.Value!.Status);
        Assert.True(built.Clock.GetUtcNow() < Time);

        built.Clock.Advance(Time - Noon);
        await built.Scheduler.IdleAsync();
        Assert.Equal(1, built.Store.CallCount("claim"));
        Assert.Single(linkedIn.Published);
    }

    [Fact]
    public async Task A_second_release_of_a_post_already_sent_is_a_conflict_and_sends_nothing()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);
        Assert.True((await built.Sender.ReleaseAsync(row.Post)).IsSuccess);

        // The second caller read the post before the first finished, so it still holds it as scheduled.
        var second = await built.Sender.ReleaseAsync(row.Post);

        Assert.Equal(StoreFailureCodes.Conflict, second.ErrorCode);
        Assert.Single(linkedIn.Published);
        Assert.Single(built.Store.Finished);
        Assert.Equal(PostStatuses.Published, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_reel_still_processing_fails_as_still_processing_and_send_now_on_the_failed_post_sends_it()
    {
        var answers = new Queue<PublishOutcome>(
        [
            PublishOutcome.Failed("Instagram had not finished preparing the Reel: its status was IN_PROGRESS. Nothing was published.", PostFailureKinds.StillProcessing),
            PublishOutcome.Done("17900000000000009"),
        ]);
        var reels = new Publisher(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo) { Publish = _ => Task.FromResult(answers.Dequeue()) };
        var built = Build(reels);
        var notReady = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time, preparedAt: Noon);
        built.Store.Put(notReady);

        var failed = await built.Sender.ReleaseAsync(notReady.Post);

        Assert.Equal(
            (PostStatuses.Failed, "Instagram had not finished preparing the Reel: its status was IN_PROGRESS. Nothing was published.", PostFailureKinds.StillProcessing),
            (failed.Value!.Status, failed.Value.ErrorMessage, failed.Value.FailureKind));

        // The cause has passed: Send now takes the failed post itself again, and nothing else needs scheduling.
        var sent = await built.Sender.ReleaseAsync(built.Store.Row(notReady.Post.Id));

        Assert.Equal((PostStatuses.Published, "17900000000000009", (string?)null), (sent.Value!.Status, sent.Value.PlatformPostId, sent.Value.FailureKind));
        Assert.Equal([false, true], built.Store.Claims.Select(c => c.Command.Again));
        Assert.Equal([notReady.Post.Id, notReady.Post.Id], reels.Published);
    }

    [Fact]
    public async Task A_post_that_missed_its_time_fails_as_missed_time_and_send_now_sends_it()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon.AddMinutes(-20));
        built.Store.Put(row);

        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));
        built.Clock.Advance(TimeSpan.Zero);
        await built.Scheduler.IdleAsync();
        Assert.Equal((PostStatuses.Failed, PostFailureKinds.MissedTime), (built.Store.Row(row.Post.Id).Status, built.Store.Row(row.Post.Id).FailureKind));
        Assert.Empty(linkedIn.Published);

        var sent = await built.Sender.ReleaseAsync(built.Store.Row(row.Post.Id));

        Assert.Equal(PostStatuses.Published, sent.Value!.Status);
        Assert.Equal([row.Post.Id], linkedIn.Published);
    }

    [Theory]
    [InlineData(PostFailureKinds.Rejected)]
    [InlineData(PostFailureKinds.Other)]
    [InlineData(null)]
    public async Task Send_now_on_a_post_whose_failure_must_be_fixed_first_is_a_conflict_and_sends_nothing(string? kind)
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row with { Post = row.Post with { Status = PostStatuses.Failed, ErrorMessage = "LinkedIn refused it.", FailureKind = kind } });

        var refused = await built.Sender.ReleaseAsync(built.Store.Row(row.Post.Id));

        Assert.Equal(StoreFailureCodes.Conflict, refused.ErrorCode);
        Assert.Empty(linkedIn.Published);
        Assert.Equal(PostStatuses.Failed, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_publisher_failure_that_names_no_kind_is_kept_as_other()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost)
        {
            Publish = _ => Task.FromResult(PublishOutcome.Failed("LinkedIn refused it.")),
        };
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);

        var failed = await built.Sender.ReleaseAsync(row.Post);

        Assert.Equal(PostFailureKinds.Other, Assert.Single(built.Store.Finished).Command.FailureKind);
        Assert.Equal(PostFailureKinds.Other, failed.Value!.FailureKind);
    }

    [Fact]
    public async Task A_demo_release_ends_not_sent_reaches_no_publisher_and_its_file_goes_to_the_staging_rule()
    {
        var shorts = new Publisher(SocialAccountPlatforms.YouTube, PostTypes.ShortVideo);
        var built = Build(shorts);
        built.Workspaces.Demo = true;
        var row = Row(PostPlatforms.YouTube, PostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Time);
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post);

        Assert.Equal((PostStatuses.NotSent, (string?)null, (string?)null), (released.Value!.Status, released.Value.PlatformPostId, released.Value.ErrorMessage));
        Assert.Empty(shorts.Published);
        Assert.Equal([(row.Post.Id, PostStatuses.Publishing), (row.Post.Id, PostStatuses.NotSent)], Told(built.Heard));
        Assert.Equal([(Workspace, row.Post.MediaId!.Value)], built.Staging.Asked);
    }

    [Fact]
    public async Task A_release_whose_claim_the_store_cannot_answer_is_unavailable_and_sends_nothing()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);
        built.Store.ClaimRefusal = StoreFailureCodes.StoreUnavailable;

        var released = await built.Sender.ReleaseAsync(row.Post);

        Assert.Equal(StoreFailureCodes.StoreUnavailable, released.ErrorCode);
        Assert.Empty(linkedIn.Published);
        Assert.Equal(PostStatuses.Scheduled, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_release_whose_outcome_cannot_be_written_is_unavailable_and_the_post_stays_publishing_for_its_hold()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);
        built.Store.FinishRefusal = StoreFailureCodes.StoreUnavailable;

        var released = await built.Sender.ReleaseAsync(row.Post);

        Assert.Equal(StoreFailureCodes.StoreUnavailable, released.ErrorCode);
        Assert.Single(linkedIn.Published);
        Assert.Empty(built.Store.Finished);
        Assert.Equal(PostStatuses.Publishing, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_post_is_claimed_at_its_time_held_once_for_the_longest_send_published_and_finished_with_the_networks_id()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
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
        Assert.Equal((row.Post.Id, claim.ClaimId, PostStatuses.Published, "urn:li:share:1", (string?)null), (post, finish.ClaimId, finish.Status, finish.PlatformPostId, finish.Error));
        Assert.Equal([(row.Post.Id, PostStatuses.Publishing), (row.Post.Id, PostStatuses.Published)], Told(built.Heard));
        Assert.Equal(0, built.Scheduler.Armed);
    }

    [Fact]
    public void The_hold_covers_the_push_of_the_largest_short_and_the_calls_around_it_and_the_store_takes_it()
    {
        Assert.Equal(VpsMediaPushClient.PushLimit(YouTubeShortPublisher.LargestShortBytes) + PublishTimes.CallsAllowance, PublishTimes.Hold);
        Assert.InRange(PublishTimes.HoldSeconds, StoreLimits.MinLeaseSeconds, StoreLimits.MaxLeaseSeconds);
    }

    [Fact]
    public async Task A_reel_is_prepared_half_an_hour_before_and_one_already_prepared_is_not_prepared_again()
    {
        var reels = new Publisher(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo, needsPreparation: true);
        var built = Build(reels);
        var fresh = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        var prepared = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time, preparedAt: Noon);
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
        var reels = new Publisher(SocialAccountPlatforms.Facebook, PostTypes.ShortVideo, needsPreparation: true);
        var built = Build(reels);
        var unscheduled = Row(PostPlatforms.Facebook, PostTypes.ShortVideo, SocialAccountPlatforms.Facebook, Time);
        var moved = Row(PostPlatforms.Facebook, PostTypes.ShortVideo, SocialAccountPlatforms.Facebook, Time);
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
        var reels = new Publisher(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo, needsPreparation: true)
        {
            Prepare = _ =>
            {
                started.SetResult();
                return release.Task;
            },
        };
        var built = Build(reels);
        var row = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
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
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInOrganization, PostTypes.CarouselPdf);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, SocialAccountPlatforms.LinkedInOrganization, Noon.AddMinutes(-16));
        built.Store.Put(row);

        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));
        built.Clock.Advance(TimeSpan.Zero);
        await built.Scheduler.IdleAsync();

        var finish = Assert.Single(built.Store.Finished).Command;
        Assert.Equal(PostStatuses.Failed, finish.Status);
        Assert.Equal("The post missed its time: GeekAPI reached it 16 minutes late, and a post more than 15 minutes late is not sent.", finish.Error);
        Assert.Equal(PostFailureKinds.MissedTime, finish.FailureKind);
        Assert.Empty(linkedIn.Published);
        Assert.Equal([(row.Post.Id, PostStatuses.Publishing), (row.Post.Id, PostStatuses.Failed)], Told(built.Heard));
    }

    [Fact]
    public async Task A_published_post_puts_its_file_to_the_staging_rule_and_a_failed_one_or_one_with_no_file_does_not()
    {
        var shorts = new Publisher(SocialAccountPlatforms.YouTube, PostTypes.ShortVideo);
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(shorts, linkedIn);
        var published = Row(PostPlatforms.YouTube, PostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Time);
        var failed = Row(PostPlatforms.YouTube, PostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Time);
        var noFile = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        shorts.Publish = post => Task.FromResult(post.Post.Id == failed.Post.Id
            ? PublishOutcome.Failed("YouTube refused the upload.")
            : PublishOutcome.Done("yt-1"));
        foreach (var row in new[] { published, failed, noFile })
        {
            built.Store.Put(row);
            built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));
        }

        built.Clock.Advance(Time - Noon);
        await built.Scheduler.IdleAsync();

        Assert.Equal(
            [(published.Post.Id, PostStatuses.Published), (failed.Post.Id, PostStatuses.Failed), (noFile.Post.Id, PostStatuses.Published)],
            new[] { published, failed, noFile }.Select(row => (row.Post.Id, built.Store.Row(row.Post.Id).Status)));
        Assert.Equal([(Workspace, published.Post.MediaId!.Value)], built.Staging.Asked);
    }

    [Fact]
    public async Task A_demo_post_reaches_no_publisher_ends_not_sent_is_told_to_the_screen_and_its_file_goes_to_the_staging_rule()
    {
        var shorts = new Publisher(SocialAccountPlatforms.YouTube, PostTypes.ShortVideo);
        var built = Build(shorts);
        built.Workspaces.Demo = true;
        var row = Row(PostPlatforms.YouTube, PostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Time);
        built.Store.Put(row);
        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));

        built.Clock.Advance(Time - Noon);
        await built.Scheduler.IdleAsync();

        Assert.Empty(shorts.Published);
        var (post, finish) = Assert.Single(built.Store.Finished);
        Assert.Equal((row.Post.Id, PostStatuses.NotSent, (string?)null, (string?)null), (post, finish.Status, finish.PlatformPostId, finish.Error));
        Assert.Equal([(row.Post.Id, PostStatuses.Publishing), (row.Post.Id, PostStatuses.NotSent)], Told(built.Heard));
        Assert.Equal([(Workspace, row.Post.MediaId!.Value)], built.Staging.Asked);
    }

    [Theory]
    [InlineData(PostPlatforms.Facebook, PostTypes.AuthorityPost, SocialAccountPlatforms.Facebook)]
    [InlineData(PostPlatforms.Facebook, PostTypes.Graphic, SocialAccountPlatforms.Facebook)]
    [InlineData(PostPlatforms.Instagram, PostTypes.Graphic, SocialAccountPlatforms.Instagram)]
    [InlineData(PostPlatforms.LinkedIn, PostTypes.Graphic, SocialAccountPlatforms.LinkedInOrganization)]
    [InlineData(PostPlatforms.LinkedIn, PostTypes.Graphic, SocialAccountPlatforms.LinkedInMember)]
    public async Task A_demo_post_of_each_new_kind_reaches_no_publisher_and_ends_not_sent(string network, string postType, string accountPlatform)
    {
        var publisher = new Publisher(accountPlatform, postType);
        var built = Build(publisher);
        built.Workspaces.Demo = true;
        var row = Row(network, postType, accountPlatform, Time);
        if (postType == PostTypes.Graphic) row = row with { Post = row.Post with { MediaId = Guid.NewGuid(), LinkUrl = "https://site.test/close-faster" } };
        built.Store.Put(row);
        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));

        built.Clock.Advance(Time - Noon);
        await built.Scheduler.IdleAsync();

        Assert.Empty(publisher.Published);
        Assert.Empty(publisher.PreparedPosts);
        var (post, finish) = Assert.Single(built.Store.Finished);
        Assert.Equal((row.Post.Id, PostStatuses.NotSent, (string?)null, (string?)null), (post, finish.Status, finish.PlatformPostId, finish.Error));
    }

    [Fact]
    public async Task A_demo_reel_is_never_prepared_and_at_its_time_ends_not_sent()
    {
        var reels = new Publisher(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo, needsPreparation: true);
        var built = Build(reels);
        built.Workspaces.Demo = true;
        var row = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        built.Store.Put(row);
        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));

        built.Clock.Advance(TimeSpan.FromMinutes(90));
        await built.Scheduler.IdleAsync();
        Assert.Empty(reels.PreparedPosts);
        Assert.Empty(built.Store.Prepared);

        built.Clock.Advance(TimeSpan.FromMinutes(30));
        await built.Scheduler.IdleAsync();
        Assert.Empty(reels.PreparedPosts);
        Assert.Empty(reels.Published);
        Assert.Equal(PostStatuses.NotSent, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_post_whose_workspace_cannot_be_read_is_failed_saying_why_and_reaches_no_publisher()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        built.Workspaces.Refusal = StoreFailureCodes.StoreUnavailable;
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);
        built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));

        built.Clock.Advance(Time - Noon);
        await built.Scheduler.IdleAsync();

        Assert.Empty(linkedIn.Published);
        var finish = Assert.Single(built.Store.Finished).Command;
        Assert.Equal(PostStatuses.Failed, finish.Status);
        Assert.Equal("Whether this post is the demo account's could not be read, so it was not sent: GeekRepository did not answer.", finish.Error);
    }

    [Fact]
    public async Task An_account_to_connect_again_a_kind_no_one_sends_and_a_send_that_throws_each_fail_saying_why()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost)
        {
            Publish = _ => throw new HttpRequestException("The connection was reset."),
        };
        var built = Build(linkedIn);
        var reconnect = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon, SocialAccountStatuses.NeedsReconnect);
        var nobody = Row(PostPlatforms.YouTube, PostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Noon);
        var throws = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon);
        foreach (var row in new[] { reconnect, nobody, throws })
        {
            built.Store.Put(row);
            built.Schedule.Watch(PublishSchedule.SenderOf(row.Post));
        }

        built.Clock.Advance(TimeSpan.Zero);
        await built.Scheduler.IdleAsync();

        string Error(PostForSending row) => built.Store.Finished.Single(f => f.Post == row.Post.Id).Command.Error!;
        Assert.Equal("The account must be connected again: LinkedIn refused the renewal.", Error(reconnect));
        Assert.Equal("GeekAPI has no way to send a short_video through a youtube account.", Error(nobody));
        Assert.Equal("Sending the post failed partway (HttpRequestException), so it may have been published. Check the account before scheduling it again.", Error(throws));
        Assert.All(built.Store.Finished, f => Assert.Equal(PostStatuses.Failed, f.Command.Status));
    }

    [Fact]
    public async Task A_post_moved_since_its_timer_was_armed_is_left_and_a_claim_the_store_cannot_answer_stops_geekapi()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        // Armed for a time still ahead, so the move lands before the timer fires: a timer due at once fires as it is armed, on a pool
        // thread that would race the move.
        var moved = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(moved);
        built.Schedule.Watch(PublishSchedule.SenderOf(moved.Post));
        built.Store.Move(moved.Post.Id, Time.AddDays(1));

        built.Clock.Advance(Time - Noon);
        await built.Scheduler.IdleAsync();
        Assert.Equal((1, 0), (built.Store.CallCount("claim"), built.Scheduler.Armed));
        Assert.Empty(built.Store.Finished);

        var unanswered = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time.AddMinutes(5));
        built.Store.Put(unanswered);
        built.Store.ClaimRefusal = StoreFailureCodes.StoreUnavailable;
        built.Schedule.Watch(PublishSchedule.SenderOf(unanswered.Post));
        built.Clock.Advance(TimeSpan.FromMinutes(5));
        await built.Scheduler.IdleAsync();
        built.Store.ClaimRefusal = null;
        built.Clock.Advance(TimeSpan.FromHours(1));
        await built.Scheduler.IdleAsync();

        Assert.Equal((2, 0), (built.Store.CallCount("claim"), built.Scheduler.Armed));
        Assert.Empty(linkedIn.Published);
        Assert.Equal(PostStatuses.Scheduled, built.Store.Row(unanswered.Post.Id).Status);
        Assert.Equal(
            ($"post-send {unanswered.Post.Id} could not be claimed at its time, so it did not run; GeekAPI's next start loads it again", "GeekRepository did not answer."),
            Assert.Single(built.Stops.Stopped));
    }

    [Fact]
    public async Task A_start_fails_the_holds_left_by_an_earlier_one_and_arms_every_scheduled_post_and_preparation()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var reels = new Publisher(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo, needsPreparation: true);
        var built = Build(linkedIn, reels);
        var post = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        var reel = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        built.Store.Put(post);
        built.Store.Put(reel);
        var stale = post.Post with { Id = Guid.NewGuid(), Status = PostStatuses.Failed, ErrorMessage = PostSendWork.StaleError };
        built.Store.Stale.Add(stale);

        await built.Scheduler.StartAsync(CancellationToken.None);
        await built.Scheduler.Loaded;

        Assert.Equal(3, built.Scheduler.Armed);
        Assert.Equal(1, built.Store.CallCount("fail-stale"));
        Assert.Equal([(stale.Id, PostStatuses.Failed)], Told(built.Heard));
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
        var built = Build(new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost));
        built.Store.Put(Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time));
        built.Store.ListRefusal = StoreFailureCodes.StoreUnavailable;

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
