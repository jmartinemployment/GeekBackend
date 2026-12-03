using System.Text.Json;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Publishing;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The publish scheduler: a post is claimed at its time, sent while the claim is held, and finished published or failed with why; a
/// Reel is prepared half an hour before; a late post, a disconnected account or a send that throws fails, saying so; a start fails
/// the holds an earlier start left and arms every scheduled post; nothing is retried.
/// </summary>
public sealed class RepurposingPublishSchedulerTests
{
    private static readonly Guid Tenant = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000e1");
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-03T12:00:00Z");
    private static readonly DateTimeOffset Time = Noon.AddHours(2);

    /// <summary>The sending store: a post per id, claimed and finished as GeekRepository would, every call recorded.</summary>
    private sealed class Posts : IHeldPostSendingStore
    {
        private readonly object _gate = new();
        public Dictionary<Guid, HeldPostForSending> Rows { get; } = [];
        public List<string> Calls { get; } = [];
        public List<(Guid Post, FinishHeldPostCommand Command)> Finished { get; } = [];
        public List<(Guid Post, string PlatformMediaId)> Prepared { get; } = [];
        public string? ClaimRefusal { get; set; }
        public string? ListRefusal { get; set; }
        public List<HeldPost> Stale { get; } = [];

        public int CallCount(string call)
        {
            lock (_gate) return Calls.Count(c => c == call);
        }

        private void Record(string call)
        {
            lock (_gate) Calls.Add(call);
        }

        public Task<Result<IReadOnlyList<SenderHeldPost>>> ListForSenderAsync(CancellationToken ct = default)
        {
            Record("list");
            if (ListRefusal is { } code)
            {
                ListRefusal = null;
                return Task.FromResult(Result<IReadOnlyList<SenderHeldPost>>.Failure("GeekRepository did not answer.", code));
            }

            IReadOnlyList<SenderHeldPost> listed = Rows.Values.Select(r => Sender(r.Post)).ToList();
            return Task.FromResult(Result<IReadOnlyList<SenderHeldPost>>.Success(listed));
        }

        public Task<Result<HeldPostForSending>> ReadScheduledAsync(Guid heldPostId, ReadScheduledHeldPostCommand command, CancellationToken ct = default)
        {
            Record("read");
            return Task.FromResult(Rows.TryGetValue(heldPostId, out var row) && row.Post.ScheduledFor == command.ScheduledFor
                ? Result<HeldPostForSending>.Success(row)
                : Result<HeldPostForSending>.Failure("Not scheduled then.", RepurposingFailureCodes.NotFound));
        }

        public Task<Result<HeldPost>> PrepareAsync(Guid heldPostId, PrepareHeldPostCommand command, CancellationToken ct = default)
        {
            lock (_gate) Prepared.Add((heldPostId, command.PlatformMediaId));
            return Task.FromResult(Result<HeldPost>.Success(Rows[heldPostId].Post with { PlatformMediaId = command.PlatformMediaId }));
        }

        public Task<Result<HeldPostForSending>> ClaimAsync(Guid heldPostId, ClaimHeldPostCommand command, CancellationToken ct = default)
        {
            Record("claim");
            if (ClaimRefusal is { } code) return Task.FromResult(Result<HeldPostForSending>.Failure("Refused.", code));
            var row = Rows[heldPostId];
            return Task.FromResult(row.Post.ScheduledFor == command.ScheduledFor
                ? Result<HeldPostForSending>.Success(row with { Post = row.Post with { Status = HeldPostStatuses.Publishing } })
                : Result<HeldPostForSending>.Failure("Moved.", RepurposingFailureCodes.Conflict));
        }

        public Task<Result<HeldPost>> RenewClaimAsync(Guid heldPostId, RenewHeldPostClaimCommand command, CancellationToken ct = default)
        {
            Record("renew");
            return Task.FromResult(Result<HeldPost>.Success(Rows[heldPostId].Post));
        }

        public Task<Result<HeldPost>> FinishAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default)
        {
            lock (_gate) Finished.Add((heldPostId, command));
            return Task.FromResult(Result<HeldPost>.Success(Rows[heldPostId].Post with { Status = command.Status }));
        }

        public Task<Result<IReadOnlyList<HeldPost>>> FailStaleAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default)
        {
            Record("fail-stale");
            return Task.FromResult(Result<IReadOnlyList<HeldPost>>.Success(Stale));
        }
    }

    /// <summary>A publisher of one kind of post through one kind of account, answering as the test says.</summary>
    private sealed class Publisher(string accountPlatform, string postType, bool needsPreparation = false) : IHeldPostPublisher
    {
        public Func<HeldPostForSending, Task<PublishOutcome>> Publish { get; set; } = _ => Task.FromResult(PublishOutcome.Done("urn:li:share:1"));
        public List<Guid> Published { get; } = [];
        public List<Guid> PreparedPosts { get; } = [];

        public bool Sends(string platform, string type) => platform == accountPlatform && type == postType;

        public bool NeedsPreparation => needsPreparation;

        public Task<string> PrepareAsync(HeldPostForSending post, CancellationToken ct)
        {
            lock (PreparedPosts) PreparedPosts.Add(post.Post.Id);
            return Task.FromResult("17900000000000001");
        }

        public Task<PublishOutcome> PublishAsync(HeldPostForSending post, CancellationToken ct)
        {
            lock (Published) Published.Add(post.Post.Id);
            return Publish(post);
        }
    }

    private static SenderHeldPost Sender(HeldPost post) => new(
        post.Id, post.TenantId, post.Status, post.Platform, post.PostType, post.ScheduledFor!.Value, post.PreparedAt, post.ClaimedUntil);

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

    private static (RepurposingPublishScheduler Scheduler, Posts Store, RepurposingMediaTests.Heard Heard, FakeTimeProvider Clock) Build(params IHeldPostPublisher[] publishers)
    {
        var store = new Posts();
        var heard = new RepurposingMediaTests.Heard();
        var clock = new FakeTimeProvider(Noon);
        var services = new ServiceCollection()
            .AddSingleton<IHeldPostSendingStore>(store)
            .AddSingleton<IRepurposeProgressNotifier>(heard)
            .BuildServiceProvider();
        var settings = new PublishSchedulerSettings(TimeSpan.FromMinutes(3), 90, TimeSpan.FromSeconds(30));
        var scheduler = new RepurposingPublishScheduler(services.GetRequiredService<IServiceScopeFactory>(), publishers, settings, clock, NullLogger<RepurposingPublishScheduler>.Instance);
        return (scheduler, store, heard, clock);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }

    /// <summary>
    /// Moves the clock a step at a time until <paramref name="done"/>: the service's own loop runs on the thread pool, so a delay it
    /// starts may not exist yet when the test first moves the clock.
    /// </summary>
    private static async Task StepUntil(FakeTimeProvider clock, TimeSpan step, Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++)
        {
            clock.Advance(step);
            await Task.Delay(5);
        }

        Assert.True(done());
    }

    private static int Count<T>(List<T> list)
    {
        lock (list) return list.Count;
    }

    [Fact]
    public async Task A_post_is_claimed_at_its_time_published_and_finished_with_the_networks_id()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost);
        var (scheduler, store, heard, clock) = Build(linkedIn);
        var row = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        store.Rows[row.Post.Id] = row;

        scheduler.Watch(Sender(row.Post));
        clock.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        await Task.Delay(30);
        Assert.Equal(0, store.CallCount("claim"));

        clock.Advance(TimeSpan.FromSeconds(1));
        await Until(() => Count(store.Finished) == 1);

        var (post, finish) = store.Finished.Single();
        Assert.Equal((row.Post.Id, HeldPostStatuses.Published, "urn:li:share:1", (string?)null), (post, finish.Status, finish.PlatformPostId, finish.Error));
        await Until(() => Count(heard.Posts) == 2);
        Assert.Equal([HeldPostStatuses.Publishing, HeldPostStatuses.Published], heard.Posts.Select(p => p.Status));
        Assert.Equal(0, scheduler.Armed);
    }

    [Fact]
    public async Task A_reel_is_prepared_half_an_hour_before_and_one_already_prepared_is_not_prepared_again()
    {
        var reels = new Publisher(SocialAccountPlatforms.Instagram, HeldPostTypes.ShortVideo, needsPreparation: true);
        var (scheduler, store, _, clock) = Build(reels);
        var fresh = Row(HeldPostPlatforms.Instagram, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time);
        var prepared = Row(HeldPostPlatforms.Instagram, HeldPostTypes.ShortVideo, SocialAccountPlatforms.Instagram, Time, preparedAt: Noon);
        store.Rows[fresh.Post.Id] = fresh;
        store.Rows[prepared.Post.Id] = prepared;

        scheduler.Watch(Sender(fresh.Post));
        scheduler.Watch(Sender(prepared.Post));
        Assert.Equal(3, scheduler.Armed);

        clock.Advance(TimeSpan.FromMinutes(90));
        await Until(() => Count(store.Prepared) == 1);
        Assert.Equal((fresh.Post.Id, "17900000000000001"), store.Prepared.Single());
        Assert.Equal([fresh.Post.Id], reels.PreparedPosts);
    }

    [Fact]
    public async Task A_post_more_than_fifteen_minutes_late_fails_as_having_missed_its_time_and_is_not_sent()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInOrganization, HeldPostTypes.CarouselPdf);
        var (scheduler, store, _, clock) = Build(linkedIn);
        var row = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.CarouselPdf, SocialAccountPlatforms.LinkedInOrganization, Noon.AddMinutes(-16));
        store.Rows[row.Post.Id] = row;

        scheduler.Watch(Sender(row.Post));
        clock.Advance(TimeSpan.Zero);
        await Until(() => Count(store.Finished) == 1);

        var finish = store.Finished.Single().Command;
        Assert.Equal(HeldPostStatuses.Failed, finish.Status);
        Assert.StartsWith("The post missed its time: GeekAPI reached it 16 minutes late", finish.Error, StringComparison.Ordinal);
        Assert.Empty(linkedIn.Published);
    }

    [Fact]
    public async Task An_account_to_connect_again_a_kind_no_one_sends_and_a_send_that_throws_each_fail_saying_why()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost)
        {
            Publish = _ => throw new HttpRequestException("The connection was reset."),
        };
        var (scheduler, store, _, clock) = Build(linkedIn);
        var reconnect = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon, SocialAccountStatuses.NeedsReconnect);
        var nobody = Row(HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Noon);
        var throws = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon);
        foreach (var row in new[] { reconnect, nobody, throws }) store.Rows[row.Post.Id] = row;

        foreach (var row in new[] { reconnect, nobody, throws }) scheduler.Watch(Sender(row.Post));
        clock.Advance(TimeSpan.Zero);
        await Until(() => Count(store.Finished) == 3);

        string Error(HeldPostForSending row) => store.Finished.Single(f => f.Post == row.Post.Id).Command.Error!;
        Assert.Equal("The account must be connected again: LinkedIn refused the renewal.", Error(reconnect));
        Assert.Equal("GeekAPI has no way to send a short_video through a youtube account.", Error(nobody));
        Assert.Equal("Sending the post failed partway (HttpRequestException), so it may have been published. Check the account before scheduling it again.", Error(throws));
        Assert.All(store.Finished, f => Assert.Equal(HeldPostStatuses.Failed, f.Command.Status));
    }

    [Fact]
    public async Task A_post_moved_since_its_timer_was_armed_is_left_and_a_store_that_cannot_answer_is_asked_again_later()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost);
        var (scheduler, store, _, clock) = Build(linkedIn);
        var row = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon);
        store.Rows[row.Post.Id] = row;

        store.ClaimRefusal = RepurposingFailureCodes.Conflict;
        scheduler.Watch(Sender(row.Post));
        clock.Advance(TimeSpan.Zero);
        await Until(() => store.CallCount("claim") == 1);
        await Task.Delay(30);
        Assert.Equal(0, scheduler.Armed);

        store.ClaimRefusal = RepurposingFailureCodes.StoreUnavailable;
        scheduler.Watch(Sender(row.Post));
        clock.Advance(TimeSpan.Zero);
        await Until(() => store.CallCount("claim") == 2);
        await Until(() => scheduler.Armed == 1);

        store.ClaimRefusal = null;
        clock.Advance(PublishSchedulerSettings.RetryAfter);
        await Until(() => Count(store.Finished) == 1);
        Assert.Equal(HeldPostStatuses.Published, store.Finished.Single().Command.Status);
    }

    [Fact]
    public async Task The_claim_is_renewed_while_a_long_send_runs()
    {
        var release = new TaskCompletionSource<PublishOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var youTube = new Publisher(SocialAccountPlatforms.YouTube, HeldPostTypes.ShortVideo) { Publish = _ => release.Task };
        var (scheduler, store, _, clock) = Build(youTube);
        var row = Row(HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo, SocialAccountPlatforms.YouTube, Noon);
        store.Rows[row.Post.Id] = row;

        scheduler.Watch(Sender(row.Post));
        clock.Advance(TimeSpan.Zero);
        await Until(() => Count(youTube.Published) == 1);
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(30);
            clock.Advance(TimeSpan.FromSeconds(30));
            var renewals = i + 1;
            await Until(() => store.CallCount("renew") == renewals);
        }

        release.SetResult(PublishOutcome.Done("dQw4w9WgXcQ"));
        await Until(() => Count(store.Finished) == 1);
        Assert.Equal("dQw4w9WgXcQ", store.Finished.Single().Command.PlatformPostId);
    }

    [Fact]
    public async Task A_start_fails_the_holds_left_by_an_earlier_one_and_arms_every_scheduled_post_trying_again_when_it_cannot_read()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost);
        var (scheduler, store, heard, clock) = Build(linkedIn);
        var row = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Time);
        store.Rows[row.Post.Id] = row;
        var stale = row.Post with { Id = Guid.NewGuid(), Status = HeldPostStatuses.Failed, ErrorMessage = RepurposingPublishScheduler.StaleError };
        store.Stale.Add(stale);
        store.ListRefusal = RepurposingFailureCodes.StoreUnavailable;

        await scheduler.StartAsync(CancellationToken.None);
        await StepUntil(clock, TimeSpan.FromSeconds(1), () => store.CallCount("list") == 1);
        Assert.Equal(0, scheduler.Armed);

        await StepUntil(clock, TimeSpan.FromSeconds(1), () => scheduler.Armed == 1);
        Assert.True(clock.GetUtcNow() >= Noon + TimeSpan.FromMinutes(3) + PublishSchedulerSettings.RetryAfter);
        Assert.Equal(2, store.CallCount("fail-stale"));
        Assert.Contains((stale.Id, HeldPostStatuses.Failed), heard.Posts.Select(p => (p.Post, p.Status)));

        scheduler.Forget(row.Post.Id);
        Assert.Equal(0, scheduler.Armed);
        await scheduler.StopAsync(CancellationToken.None);
        scheduler.Dispose();
    }

    [Fact]
    public async Task A_post_months_ahead_is_armed_on_the_real_clock_and_reached_in_steps()
    {
        var linkedIn = new Publisher(SocialAccountPlatforms.LinkedInMember, HeldPostTypes.AuthorityPost);
        var row = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, DateTimeOffset.UtcNow.AddDays(90));
        using (var real = new RepurposingPublishScheduler(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), [linkedIn],
            new PublishSchedulerSettings(TimeSpan.FromMinutes(3), 90, TimeSpan.FromSeconds(30)), TimeProvider.System, NullLogger<RepurposingPublishScheduler>.Instance))
        {
            real.Watch(Sender(row.Post));
            Assert.Equal(1, real.Armed);
        }

        var (scheduler, store, _, clock) = Build(linkedIn);
        var far = Row(HeldPostPlatforms.LinkedIn, HeldPostTypes.AuthorityPost, SocialAccountPlatforms.LinkedInMember, Noon.AddDays(60));
        store.Rows[far.Post.Id] = far;
        scheduler.Watch(Sender(far.Post));
        for (var week = 0; week < 8; week++) clock.Advance(RepurposingPublishScheduler.LongestTimer);
        await Task.Delay(30);
        Assert.Equal((0, 1), (store.CallCount("claim"), scheduler.Armed));

        clock.Advance(TimeSpan.FromDays(4));
        await Until(() => Count(store.Finished) == 1);
        Assert.Equal(HeldPostStatuses.Published, store.Finished.Single().Command.Status);
    }
}
