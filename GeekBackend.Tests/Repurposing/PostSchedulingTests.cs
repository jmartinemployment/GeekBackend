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
/// The publishing sender. A release sends a scheduled post now, through the claim, the send and the finish that a timer used to run: the
/// post is claimed once and finished published or failed with why, and a second release is a conflict that sends nothing. A post in the
/// demo account's workspace reaches no publisher and ends not sent. A scheduled post is never sent at its time: no timer is set for it,
/// and a Reel is sent by its release and nothing else. A start fails the holds an earlier start left and arms nothing. A claim or finish
/// GeekRepository cannot answer is reported to the caller, not retried. Nothing is polled: each test waits only for the scheduler's own runs.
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

        public string? ClaimRefusal { get; set; }
        public string? FinishRefusal { get; set; }
        public string? StaleRefusal { get; set; }
        public List<Post> Stale { get; } = [];

        public void Put(PostForSending row)
        {
            lock (_gate) _rows[row.Post.Id] = row;
        }

        /// <summary>Moves a post to another time, as GeekRepository would if another caller had changed it.</summary>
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

        public Task<Result<PostForSending>> ClaimAsync(Guid heldPostId, ClaimPostCommand command, CancellationToken ct = default)
        {
            lock (_gate)
            {
                _calls.Add("claim");
                _claims.Add((heldPostId, command));
                if (ClaimRefusal is { } code) return Task.FromResult(Result<PostForSending>.Failure("GeekRepository did not answer.", code));
                var row = _rows[heldPostId];
                if (row.Post.Status != PostStatuses.Scheduled || row.Post.ScheduledFor != command.ScheduledFor)
                    return Task.FromResult(Result<PostForSending>.Failure("Moved.", StoreFailureCodes.Conflict));
                var claimed = row with { Post = row.Post with { Status = PostStatuses.Publishing, ClaimId = command.ClaimId } };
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
                var finished = _rows[heldPostId].Post with { Status = command.Status, PlatformPostId = command.PlatformPostId, ErrorMessage = command.Error };
                _rows[heldPostId] = _rows[heldPostId] with { Post = finished };
                return Task.FromResult(Result<Post>.Success(finished));
            }
        }

        public Task<Result<IReadOnlyList<Post>>> FailStaleAsync(FailStalePostsCommand command, CancellationToken ct = default)
        {
            lock (_gate) _calls.Add("fail-stale");
            if (StaleRefusal is { } code) return Task.FromResult(Result<IReadOnlyList<Post>>.Failure("GeekRepository did not answer.", code));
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
    private sealed class Publisher(string accountPlatform, string postType) : IPostPublisher
    {
        private readonly List<Guid> _published = [];

        public Func<PostForSending, Task<PublishOutcome>> Publish { get; set; } = _ => Task.FromResult(PublishOutcome.Done("urn:li:share:1"));

        public IReadOnlyList<Guid> Published
        {
            get { lock (_published) return _published.ToList(); }
        }

        public bool Sends(string platform, string type) => platform == accountPlatform && type == postType;

        public Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
        {
            lock (_published) _published.Add(post.Post.Id);
            return Publish(post);
        }
    }

    private sealed record Built(
        PostSendWork Sender, Scheduler Scheduler, Posts Store, RepurposingMediaTests.Heard Heard, FakeTimeProvider Clock, Stops Stops, StagingCalls Staging,
        Workspaces Workspaces);

    private static PostForSending Row(string network, string postType, string accountPlatform, DateTimeOffset at, string accountStatus = SocialAccountStatuses.Connected)
    {
        var account = Guid.NewGuid();
        var post = new Post(
            Guid.NewGuid(), Workspace, null, network, postType, null, "A post.", postType == PostTypes.ShortVideo ? Guid.NewGuid() : null, null,
            null, PostStatuses.Scheduled, at, null, null, Noon, Noon, account);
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
        var sender = new PostSendWork(scopes, new PostPublishers(publishers), NullLogger<PostSendWork>.Instance);
        // No start delay: from .NET 10 a hosted service's ExecuteAsync begins on a pool thread, so a test could not know when the delay
        // was set. That the delay is the worker's sweep delay is the registration's to show.
        var scheduler = new Scheduler([sender], new SchedulerSettings(TimeSpan.Zero), clock, stops, NullLogger<Scheduler>.Instance);
        return new Built(sender, scheduler, store, heard, clock, stops, staging, workspaces);
    }

    private static List<(Guid Post, string Status)> Told(RepurposingMediaTests.Heard heard)
    {
        lock (heard.Posts) return heard.Posts.ToList();
    }

    [Fact]
    public void The_hold_covers_the_push_of_the_largest_short_and_the_calls_around_it_and_the_store_takes_it()
    {
        Assert.Equal(VpsMediaPushClient.PushLimit(YouTubeShortPublisher.LargestShortBytes) + PublishTimes.CallsAllowance, PublishTimes.Hold);
        Assert.InRange(PublishTimes.HoldSeconds, StoreLimits.MinLeaseSeconds, StoreLimits.MaxLeaseSeconds);
    }

    [Fact]
    public async Task A_release_sends_the_post_once_now_records_the_outcome_and_tells_the_screen_as_a_timer_does()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post, default);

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

        var released = await built.Sender.ReleaseAsync(row.Post, default);
        Assert.Equal(PostStatuses.Published, released.Value!.Status);
        Assert.True(built.Clock.GetUtcNow() < Time);

        built.Clock.Advance(Time - Noon);
        await built.Scheduler.IdleAsync();
        Assert.Equal(1, built.Store.CallCount("claim"));
        Assert.Single(linkedIn.Published);
    }

    [Fact]
    public async Task A_scheduled_post_is_not_sent_at_its_time_only_its_release_sends_it()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);
        await built.Scheduler.StartAsync(CancellationToken.None);
        await built.Scheduler.Loaded;

        built.Clock.Advance(Time - Noon + TimeSpan.FromHours(1));
        await built.Scheduler.IdleAsync();

        Assert.Equal((0, 0, 0), (built.Store.CallCount("claim"), linkedIn.Published.Count, built.Scheduler.Armed));
        Assert.Equal(PostStatuses.Scheduled, built.Store.Row(row.Post.Id).Status);
        Assert.Empty(built.Store.Finished);
        await built.Scheduler.StopAsync(CancellationToken.None);
        built.Scheduler.Dispose();
    }

    [Fact]
    public async Task A_second_release_of_a_post_already_sent_is_a_conflict_and_sends_nothing()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);
        Assert.True((await built.Sender.ReleaseAsync(row.Post, default)).IsSuccess);

        // The second caller read the post before the first finished, so it still holds the post as scheduled.
        var second = await built.Sender.ReleaseAsync(row.Post, default);

        Assert.Equal(StoreFailureCodes.Conflict, second.ErrorCode);
        Assert.Single(linkedIn.Published);
        Assert.Single(built.Store.Finished);
        Assert.Equal(PostStatuses.Published, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_reel_not_ready_at_release_is_failed_with_its_reason_and_the_draft_scheduled_again_is_sent_by_its_next_release()
    {
        var answers = new Queue<PublishOutcome>(
        [
            PublishOutcome.Failed("Instagram had not finished preparing the Reel: its status was IN_PROGRESS. Nothing was published."),
            PublishOutcome.Done("17900000000000009"),
        ]);
        var reels = new Publisher(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo) { Publish = _ => Task.FromResult(answers.Dequeue()) };
        var built = Build(reels);
        var notReady = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        built.Store.Put(notReady);

        var failed = await built.Sender.ReleaseAsync(notReady.Post, default);

        Assert.Equal(
            (PostStatuses.Failed, "Instagram had not finished preparing the Reel: its status was IN_PROGRESS. Nothing was published."),
            (failed.Value!.Status, failed.Value.ErrorMessage));
        Assert.Equal(PostStatuses.Failed, built.Store.Row(notReady.Post.Id).Status);

        // A failed post is not released again (it answers a conflict); its draft is scheduled again, as a failed post always is, and that post is released.
        var again = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        built.Store.Put(again);
        var sent = await built.Sender.ReleaseAsync(again.Post, default);
        Assert.Equal((PostStatuses.Published, "17900000000000009"), (sent.Value!.Status, sent.Value.PlatformPostId));
        Assert.Equal([notReady.Post.Id, again.Post.Id], reels.Published);
    }

    [Fact]
    public async Task A_demo_release_ends_not_sent_reaches_no_publisher_and_its_file_goes_to_the_staging_rule()
    {
        var shorts = new Publisher(SocialAccountPlatforms.YouTube, PostTypes.ShortVideo);
        var built = Build(shorts);
        built.Workspaces.Demo = true;
        var row = Row(PostPlatforms.YouTube, PostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Time);
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post, default);

        Assert.Equal((PostStatuses.NotSent, (string?)null, (string?)null), (released.Value!.Status, released.Value.PlatformPostId, released.Value.ErrorMessage));
        Assert.Empty(shorts.Published);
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

        var released = await built.Sender.ReleaseAsync(row.Post, default);

        Assert.Empty(publisher.Published);
        Assert.Equal((PostStatuses.NotSent, (string?)null), (released.Value!.Status, released.Value.ErrorMessage));
    }

    [Fact]
    public async Task A_demo_reel_released_ends_not_sent_and_no_publisher_is_asked()
    {
        var reels = new Publisher(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo);
        var built = Build(reels);
        built.Workspaces.Demo = true;
        var row = Row(PostPlatforms.Instagram, PostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post, default);

        Assert.Equal(PostStatuses.NotSent, released.Value!.Status);
        Assert.Empty(reels.Published);
        Assert.Equal(PostStatuses.NotSent, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_post_released_long_after_its_time_is_sent_because_a_release_is_not_a_time()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInOrganization, PostTypes.CarouselPdf);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, SocialAccountPlatforms.LinkedInOrganization, Noon.AddDays(-3));
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post, default);

        Assert.Equal(PostStatuses.Published, released.Value!.Status);
        Assert.Equal([row.Post.Id], linkedIn.Published);
        Assert.Equal(row.Post.ScheduledFor, Assert.Single(built.Store.Claims).Command.ScheduledFor);
    }

    [Fact]
    public async Task A_release_of_a_post_moved_since_it_was_read_is_a_conflict_and_sends_nothing()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var moved = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(moved);
        built.Store.Move(moved.Post.Id, Time.AddDays(1));

        // The caller read the post before it moved, so it still holds the old time.
        var released = await built.Sender.ReleaseAsync(moved.Post, default);

        Assert.Equal(StoreFailureCodes.Conflict, released.ErrorCode);
        Assert.Equal((1, 0, PostStatuses.Scheduled), (built.Store.CallCount("claim"), linkedIn.Published.Count, built.Store.Row(moved.Post.Id).Status));
        Assert.Empty(built.Store.Finished);
    }

    [Fact]
    public async Task A_release_whose_claim_the_store_cannot_answer_is_unavailable_and_sends_nothing()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);
        built.Store.ClaimRefusal = StoreFailureCodes.StoreUnavailable;

        var released = await built.Sender.ReleaseAsync(row.Post, default);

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

        var released = await built.Sender.ReleaseAsync(row.Post, default);

        Assert.Equal(StoreFailureCodes.StoreUnavailable, released.ErrorCode);
        Assert.Single(linkedIn.Published);
        Assert.Empty(built.Store.Finished);
        Assert.Equal(PostStatuses.Publishing, built.Store.Row(row.Post.Id).Status);
    }

    [Fact]
    public async Task A_released_post_puts_its_file_to_the_staging_rule_when_published_or_not_sent_and_a_failed_one_does_not()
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
        foreach (var row in new[] { published, failed, noFile }) built.Store.Put(row);

        var statuses = new List<string>();
        foreach (var row in new[] { published, failed, noFile }) statuses.Add((await built.Sender.ReleaseAsync(row.Post, default)).Value!.Status);

        Assert.Equal([PostStatuses.Published, PostStatuses.Failed, PostStatuses.Published], statuses);
        Assert.Equal([(Workspace, published.Post.MediaId!.Value)], built.Staging.Asked);
    }

    [Fact]
    public async Task A_post_whose_workspace_cannot_be_read_is_failed_saying_why_and_reaches_no_publisher()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        built.Workspaces.Refusal = StoreFailureCodes.StoreUnavailable;
        var row = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(row);

        var released = await built.Sender.ReleaseAsync(row.Post, default);

        Assert.Empty(linkedIn.Published);
        Assert.Equal(
            (PostStatuses.Failed, "Whether this post is the demo account's could not be read, so it was not sent: GeekRepository did not answer."),
            (released.Value!.Status, released.Value.ErrorMessage));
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
        foreach (var row in new[] { reconnect, nobody, throws }) built.Store.Put(row);

        foreach (var row in new[] { reconnect, nobody, throws }) Assert.True((await built.Sender.ReleaseAsync(row.Post, default)).IsSuccess);

        string Error(PostForSending row) => built.Store.Finished.Single(f => f.Post == row.Post.Id).Command.Error!;
        Assert.Equal("The account must be connected again: LinkedIn refused the renewal.", Error(reconnect));
        Assert.Equal("GeekAPI has no way to send a short_video through a youtube account.", Error(nobody));
        Assert.Equal("Sending the post failed partway (HttpRequestException), so it may have been published. Check the account before scheduling it again.", Error(throws));
        Assert.All(built.Store.Finished, f => Assert.Equal(PostStatuses.Failed, f.Command.Status));
    }

    [Fact]
    public async Task A_start_fails_the_holds_an_earlier_start_left_and_arms_no_scheduled_post()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost);
        var built = Build(linkedIn);
        var scheduled = Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        built.Store.Put(scheduled);
        var stale = scheduled.Post with { Id = Guid.NewGuid(), Status = PostStatuses.Failed, ErrorMessage = PostSendWork.StaleError };
        built.Store.Stale.Add(stale);

        await built.Scheduler.StartAsync(CancellationToken.None);
        await built.Scheduler.Loaded;
        built.Clock.Advance(Time - Noon + TimeSpan.FromHours(1));
        await built.Scheduler.IdleAsync();

        Assert.Equal((0, 1, 0), (built.Scheduler.Armed, built.Store.CallCount("fail-stale"), built.Store.CallCount("claim")));
        Assert.Equal([(stale.Id, PostStatuses.Failed)], Told(built.Heard));
        Assert.Empty(built.Stops.Stopped);
        Assert.Empty(linkedIn.Published);

        await built.Scheduler.StopAsync(CancellationToken.None);
        built.Scheduler.Dispose();
    }

    [Fact]
    public async Task A_start_whose_hold_sweep_cannot_be_answered_stops_geekapi_and_does_not_ask_again()
    {
        var built = Build(new Publisher(SocialAccountPlatforms.LinkedInMember, PostTypes.AuthorityPost));
        built.Store.Put(Row(PostPlatforms.LinkedIn, PostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time));
        built.Store.StaleRefusal = StoreFailureCodes.StoreUnavailable;

        await built.Scheduler.StartAsync(CancellationToken.None);
        await built.Scheduler.Loaded;
        built.Clock.Advance(TimeSpan.FromHours(1));

        Assert.Equal(
            ("The scheduler's post-send items could not be loaded at GeekAPI's start", "The posts left being sent by an earlier start could not be failed: GeekRepository did not answer."),
            Assert.Single(built.Stops.Stopped));
        Assert.Equal((1, 0), (built.Store.CallCount("fail-stale"), built.Scheduler.Armed));
        await built.Scheduler.StopAsync(CancellationToken.None);
        built.Scheduler.Dispose();
    }
}
