using GeekAPI.Services.Social.Listener;
using GeekAPI.Services.Social.Orchestration;
using GeekAPI.Services.Social.Publishing;
using GeekAPI.Services.Social.Review;
using GeekAPI.Services.Social.Scheduling;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Social;

/// <summary>
/// What happens when a held post's time comes: the store's atomic claim decides who sends; a post whose chosen time passed
/// more than the grace window ago is missed and sends nothing; each account is marked as being sent before anything is sent
/// to it, then sent once through the same publish path as a post sent now; only a failure proven to be before anything
/// reached the platform is tried again; an unknown outcome is final; one account's refusal never stops the others; and a
/// store that fails after a post went live is shouted about and never answered with a second send.
/// </summary>
public class HeldPostRunnerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid HeldId = Guid.NewGuid();

    private sealed class Rig
    {
        public required HeldPostRunner Runner { get; init; }
        public required FakeSocialStore Store { get; init; }
        public required SocialSendStepTests.FakeWriter Platform { get; init; }
        public required FakeRealtime Realtime { get; init; }
        public required FakeTimeProvider Clock { get; init; }
        public required RecordingLog<HeldPostRunner> Log { get; init; }

        /// <summary>The state each recorded outcome moved a target to, in order, as "target-index:status".</summary>
        public List<string> Recorded { get; } = new();

        public List<string> Finished { get; } = new();

        public Task RunAsync(DateTime? publishAt = null) =>
            Runner.RunAsync(HeldId, publishAt ?? T0.UtcDateTime, CancellationToken.None);

        /// <summary>Runs the post, moving the clock past each backoff the runner waits on.</summary>
        public async Task RunWithBackoffAsync()
        {
            var run = RunAsync();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (!run.IsCompleted)
            {
                if (DateTime.UtcNow > deadline) Assert.Fail("The run did not finish.");
                Clock.Advance(TimeSpan.FromSeconds(10));
                await Task.Delay(5);
            }
            await run;
        }
    }

    private static HeldPostTarget Target(Guid accountId, string kind = SocialPostKinds.Text) => new()
    {
        Id = Guid.NewGuid(), HeldPostId = HeldId, AccountId = accountId, Platform = SocialPlatforms.Facebook, Kind = kind,
        Status = SocialHeldTargetStatuses.Queued,
    };

    private static HeldPost Held(IReadOnlyList<HeldPostTarget> targets, DateTime? publishAt = null, string text = "A held post. Please ignore.") => new()
    {
        Id = HeldId, TenantId = TestTenant.Id, ActorUserId = "user-1", Text = text,
        PublishAt = publishAt ?? T0.UtcDateTime, Status = SocialHeldPostStatuses.Processing, ClaimedAt = T0.UtcDateTime, Targets = targets,
    };

    private static Rig Build(HeldPost claimed, Action<FakeSocialStore>? script = null, Action<SocialSendStepTests.FakeWriter>? platform = null)
    {
        Rig? rig = null;
        var store = new FakeSocialStore
        {
            OnClaimHeldPost = (_, _) => Result<HeldPost>.Success(claimed),
            OnRecordHeldTarget = (_, targetId, command) =>
            {
                var index = claimed.Targets.ToList().FindIndex(t => t.Id == targetId);
                rig!.Recorded.Add($"{index}:{command.Status}");
                return Result<HeldPostTarget>.Success(new HeldPostTarget { Id = targetId, HeldPostId = HeldId, Status = command.Status });
            },
            OnFinishHeldPost = (_, command) =>
            {
                rig!.Finished.Add(command.Status);
                return Result<HeldPost>.Success(Held(claimed.Targets, claimed.PublishAt));
            },
            OnGetAccount = id => Result<SocialAccount>.Success(new SocialAccount
            {
                Id = id, Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1", Status = SocialAccountStatuses.Connected,
            }),
            OnRecordPost = command => Result<SocialPost>.Success(new SocialPost { AccountId = command.AccountId, PlatformPostId = command.PlatformPostId, Text = command.Text }),
            OnRecordAudit = a => Result<ActionAudit>.Success(a),
        };
        script?.Invoke(store);

        var writer = new SocialSendStepTests.FakeWriter();
        platform?.Invoke(writer);
        var services = new ServiceCollection()
            .AddKeyedSingleton<ISocialEngagementWriter>(SocialPlatforms.Facebook, writer)
            .AddKeyedSingleton<ISocialPublisher>(SocialPlatforms.Facebook, writer)
            .BuildServiceProvider();
        var clock = new FakeTimeProvider(T0);
        var tokens = SocialSendStepTests.FakeTokens.Good();
        var realtime = new FakeRealtime();
        var sender = new SocialSender(services, store, realtime, clock, new RecordingLog<SocialSender>());
        var resync = new SocialResync(services, store, tokens, new SocialWake(), clock, new RecordingLog<SocialResync>());
        var actions = new SocialOperatorActions(store, new OutboundTextReviewer(), new FakeSendStep(), tokens, sender, resync,
            new PostWriter(FakeModelClient.Never(), new RecordingLog<PostWriter>()), realtime, new FakeHeldPostScheduler(), clock,
            new RecordingLog<SocialOperatorActions>());
        var log = new RecordingLog<HeldPostRunner>();

        rig = new Rig
        {
            Runner = new HeldPostRunner(store, actions, realtime, clock, log),
            Store = store,
            Platform = writer,
            Realtime = realtime,
            Clock = clock,
            Log = log,
        };
        return rig;
    }

    [Fact]
    public async Task Each_account_is_marked_as_being_sent_before_anything_is_sent_to_it_and_every_one_is_sent_once_in_order()
    {
        var first = Target(Guid.NewGuid());
        var second = Target(Guid.NewGuid());
        var rig = Build(Held(new[] { first, second }), platform: writer =>
        {
            var calls = 0;
            writer.OnPublish = _ =>
            {
                calls++;
                return Result<SocialPostResult>.Success(new SocialPostResult { PlatformPostId = $"POST{calls}" });
            };
        });
        // At the moment each account is published to, the store must already hold "processing" for it.
        var beforeSend = new List<string>();
        var publish = rig.Platform.OnPublish;
        rig.Platform.OnPublish = request =>
        {
            beforeSend.Add(rig.Recorded[^1]);
            return publish(request);
        };

        await rig.RunAsync();

        Assert.Equal(new[] { "0:processing", "1:processing" }, beforeSend);
        Assert.Equal(new[] { "0:processing", "0:published", "1:processing", "1:published" }, rig.Recorded);
        Assert.Equal(new[] { "POST1", "POST2" }, rig.Store.HeldTargetOutcomes.Where(o => o.Command.Status == SocialHeldTargetStatuses.Published).Select(o => o.Command.PlatformPostId).ToArray());
        Assert.Equal(new[] { SocialHeldPostStatuses.Published }, rig.Finished);
        Assert.Equal(2, rig.Platform.Posts.Count);
        Assert.All(rig.Platform.Posts, p => Assert.Null(p.ScheduledFor));   // the network is asked to publish now, never to schedule
        Assert.Contains(rig.Realtime.Sent, m => m.Message == "heldPostChanged" && m.State == SocialHeldPostStatuses.Published);
    }

    [Fact]
    public async Task A_post_someone_else_claimed_or_that_was_cancelled_sends_nothing_and_records_nothing()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), store =>
            store.OnClaimHeldPost = (_, _) => Result<HeldPost>.Failure("The post is cancelled, not queued.", SocialFailureCodes.Conflict));

        await rig.RunAsync();

        Assert.Empty(rig.Platform.Posts);
        Assert.Empty(rig.Recorded);
        Assert.Empty(rig.Finished);
        Assert.Empty(rig.Store.StepFailures);
        Assert.DoesNotContain(rig.Log.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task A_post_that_no_longer_exists_sends_nothing_and_says_so()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), store =>
            store.OnClaimHeldPost = (_, _) => Result<HeldPost>.Failure("No such post.", SocialFailureCodes.NotFound));

        await rig.RunAsync();

        Assert.Empty(rig.Platform.Posts);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_store_that_cannot_claim_leaves_the_post_queued_and_is_kept_as_a_failure()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), store =>
            store.OnClaimHeldPost = (_, _) => Result<HeldPost>.Failure("down", SocialFailureCodes.StoreUnavailable));

        await rig.RunAsync();

        Assert.Empty(rig.Platform.Posts);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Error);
        var kept = Assert.Single(rig.Store.StepFailures);
        Assert.Equal("claim a held post", kept.Step);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, kept.Code);
    }

    [Fact]
    public async Task A_post_claimed_more_than_the_grace_window_after_its_chosen_time_is_missed_and_nothing_is_sent()
    {
        var late = T0.UtcDateTime - HeldPostScheduler.LateGrace - TimeSpan.FromMinutes(1);
        var rig = Build(Held(new[] { Target(Guid.NewGuid()), Target(Guid.NewGuid()) }, late));

        await rig.RunAsync(late);

        Assert.Empty(rig.Platform.Posts);
        Assert.Equal(new[] { "0:missed", "1:missed" }, rig.Recorded);
        Assert.All(rig.Store.HeldTargetOutcomes, o => Assert.Equal(SocialHeldFailureCodes.MissedWindow, o.Command.FailureCode));
        Assert.Equal(new[] { SocialHeldPostStatuses.Missed }, rig.Finished);
    }

    [Fact]
    public async Task A_post_claimed_just_inside_the_grace_window_is_still_sent()
    {
        var late = T0.UtcDateTime - HeldPostScheduler.LateGrace + TimeSpan.FromMinutes(1);
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }, late));

        await rig.RunAsync(late);

        Assert.Single(rig.Platform.Posts);
        Assert.Equal(new[] { SocialHeldPostStatuses.Published }, rig.Finished);
    }

    [Fact]
    public async Task A_post_whose_accounts_were_all_removed_is_cancelled_and_nothing_is_sent()
    {
        var rig = Build(Held(Array.Empty<HeldPostTarget>()));

        await rig.RunAsync();

        Assert.Empty(rig.Platform.Posts);
        Assert.Equal(new[] { SocialHeldPostStatuses.Cancelled }, rig.Finished);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task One_accounts_refusal_never_stops_the_others_and_the_post_is_partly_published()
    {
        var refused = Target(Guid.NewGuid());
        var fine = Target(Guid.NewGuid());
        var calls = 0;
        var rig = Build(Held(new[] { refused, fine }), platform: writer => writer.OnPublish = _ =>
            ++calls == 1
                ? Result<SocialPostResult>.Failure("Meta said no.", SocialFailureCodes.PlatformRejected)
                : Result<SocialPostResult>.Success(new SocialPostResult { PlatformPostId = "POST2" }));

        await rig.RunAsync();

        Assert.Equal(new[] { "0:processing", "0:refused", "1:processing", "1:published" }, rig.Recorded);
        var refusal = rig.Store.HeldTargetOutcomes.Single(o => o.Command.Status == SocialHeldTargetStatuses.Refused).Command;
        Assert.Equal(SocialFailureCodes.PlatformRejected, refusal.FailureCode);
        Assert.Equal("Meta said no.", refusal.FailureText);
        Assert.Null(refusal.PlatformPostId);
        Assert.Equal(new[] { SocialHeldPostStatuses.PartlyPublished }, rig.Finished);
    }

    [Fact]
    public async Task A_failure_proven_to_be_before_anything_was_sent_is_tried_again_and_then_succeeds()
    {
        var calls = 0;
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), platform: writer => writer.OnPublish = _ =>
            ++calls < 3
                ? Result<SocialPostResult>.Failure("Meta could not be reached.", SocialFailureCodes.PlatformUnavailable)
                : Result<SocialPostResult>.Success(new SocialPostResult { PlatformPostId = "POST3" }));

        await rig.RunWithBackoffAsync();

        Assert.Equal(3, rig.Platform.Posts.Count);
        Assert.Equal(new[] { "0:processing", "0:published" }, rig.Recorded);   // one account, marked once, recorded once
        Assert.Equal(new[] { SocialHeldPostStatuses.Published }, rig.Finished);
    }

    [Fact]
    public async Task A_platform_that_stays_unreachable_is_tried_three_times_and_then_refused_not_sent_again()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), platform: writer => writer.OnPublish = _ =>
            Result<SocialPostResult>.Failure("Meta could not be reached.", SocialFailureCodes.PlatformUnavailable));

        await rig.RunWithBackoffAsync();

        Assert.Equal(HeldPostRunner.MaxAttempts, rig.Platform.Posts.Count);
        var outcome = rig.Store.HeldTargetOutcomes.Last().Command;
        Assert.Equal(SocialHeldTargetStatuses.Refused, outcome.Status);
        Assert.Equal(SocialFailureCodes.PlatformUnavailable, outcome.FailureCode);
        Assert.Equal(new[] { SocialHeldPostStatuses.Failed }, rig.Finished);
    }

    [Fact]
    public async Task An_unknown_outcome_is_final_it_is_never_sent_again_and_the_post_is_failed()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), platform: writer => writer.OnPublish = _ =>
            Result<SocialPostResult>.Failure("The answer was lost.", SocialFailureCodes.OutcomeUnknown));

        await rig.RunAsync();

        Assert.Single(rig.Platform.Posts);
        Assert.Equal(new[] { "0:processing", "0:outcome_unknown" }, rig.Recorded);
        Assert.Equal(new[] { SocialHeldPostStatuses.Failed }, rig.Finished);
    }

    [Fact]
    public async Task A_rate_limit_is_refused_and_not_tried_again()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), platform: writer => writer.OnPublish = _ =>
            Result<SocialPostResult>.Failure("Slow down.", SocialFailureCodes.RateLimited));

        await rig.RunAsync();

        Assert.Single(rig.Platform.Posts);
        Assert.Equal(SocialHeldTargetStatuses.Refused, rig.Store.HeldTargetOutcomes.Last().Command.Status);
    }

    [Fact]
    public async Task The_reviewer_runs_again_at_the_chosen_time_and_a_refused_text_sends_nothing()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }, text: "Read this: https://evil.example.test/deal"));

        await rig.RunAsync();

        Assert.Empty(rig.Platform.Posts);
        var outcome = rig.Store.HeldTargetOutcomes.Last().Command;
        Assert.Equal(SocialHeldTargetStatuses.Refused, outcome.Status);
        Assert.Equal(SocialHeldFailureCodes.ReviewRefused, outcome.FailureCode);
        Assert.Contains(ReviewRules.UnapprovedLink, outcome.FailureText, StringComparison.Ordinal);
        Assert.Equal(new[] { SocialHeldPostStatuses.Failed }, rig.Finished);
    }

    [Fact]
    public async Task An_account_paused_or_disconnected_since_the_post_was_held_is_refused_with_the_reason()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), store =>
            store.OnGetAccount = id => Result<SocialAccount>.Success(new SocialAccount
            {
                Id = id, Platform = SocialPlatforms.Facebook, Status = SocialAccountStatuses.Connected, SendsDisabled = true,
            }));

        await rig.RunAsync();

        Assert.Empty(rig.Platform.Posts);
        var outcome = rig.Store.HeldTargetOutcomes.Last().Command;
        Assert.Equal(SocialHeldTargetStatuses.Refused, outcome.Status);
        Assert.Contains("paused", outcome.FailureText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_that_cannot_be_marked_as_being_sent_is_not_sent_to_and_the_failure_is_kept()
    {
        var first = Target(Guid.NewGuid());
        var second = Target(Guid.NewGuid());
        var claimed = Held(new[] { first, second });
        var rig = Build(claimed, store =>
        {
            var inner = store.OnRecordHeldTarget!;
            store.OnRecordHeldTarget = (post, target, command) =>
                target == first.Id && command.Status == SocialHeldTargetStatuses.Processing
                    ? Result<HeldPostTarget>.Failure("down", SocialFailureCodes.StoreUnavailable)
                    : inner(post, target, command);
        });

        await rig.RunAsync();

        // Nothing went to the first account; the second was sent as normal.
        Assert.Single(rig.Platform.Posts);
        Assert.Equal(new[] { "1:processing", "1:published" }, rig.Recorded);
        Assert.Contains(rig.Store.StepFailures, f => f.Step == "begin a held post's send" && f.Code == SocialFailureCodes.StoreUnavailable);
        Assert.Equal(new[] { SocialHeldPostStatuses.PartlyPublished }, rig.Finished);
    }

    [Fact]
    public async Task A_post_that_went_live_and_whose_outcome_could_not_be_stored_is_shouted_about_with_its_id_and_never_sent_again()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), store =>
        {
            var inner = store.OnRecordHeldTarget!;
            store.OnRecordHeldTarget = (post, target, command) =>
                command.Status == SocialHeldTargetStatuses.Published
                    ? Result<HeldPostTarget>.Failure("down", SocialFailureCodes.StoreUnavailable)
                    : inner(post, target, command);
        });

        await rig.RunAsync();

        Assert.Single(rig.Platform.Posts);   // never sent again
        var critical = Assert.Single(rig.Log.Entries, e => e.Level == LogLevel.Critical);
        Assert.Contains("POST9", critical.Message, StringComparison.Ordinal);
        Assert.Contains(rig.Store.StepFailures, f => f.Step == "record a held post's outcome");
    }

    [Fact]
    public async Task A_post_that_went_live_and_could_not_be_recorded_as_a_post_is_an_unknown_outcome_never_a_refusal()
    {
        var rig = Build(Held(new[] { Target(Guid.NewGuid()) }), store =>
            store.OnRecordPost = _ => Result<SocialPost>.Failure("down", SocialFailureCodes.StoreUnavailable));

        await rig.RunAsync();

        Assert.Single(rig.Platform.Posts);
        var outcome = rig.Store.HeldTargetOutcomes.Last().Command;
        Assert.Equal(SocialHeldTargetStatuses.OutcomeUnknown, outcome.Status);
        Assert.Contains("POST9", outcome.FailureText, StringComparison.Ordinal);
        Assert.Contains("Do not publish it again", outcome.FailureText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Each_kind_sends_only_the_parts_it_carries()
    {
        var link = Target(Guid.NewGuid(), SocialPostKinds.Link);
        var picture = Target(Guid.NewGuid(), SocialPostKinds.Image);
        var text = Target(Guid.NewGuid(), SocialPostKinds.Text);
        var video = Target(Guid.NewGuid(), SocialPostKinds.Video);
        var claimed = Held(new[] { link, picture, text, video });
        claimed.LinkUrl = "https://example.test/guide";
        claimed.LinkTitle = "A guide";
        claimed.LinkDescription = "What to track.";
        claimed.ImageUrl = "https://example.test/robot.jpg";
        claimed.VideoUrl = "https://example.test/tour.mp4";
        claimed.ApprovedLink = "https://example.test/page";
        var rig = Build(claimed);

        await rig.RunAsync();

        Assert.Equal(4, rig.Platform.Posts.Count);
        var sent = rig.Platform.Posts;
        Assert.Equal((SocialPostKinds.Link, "https://example.test/guide", "A guide", "https://example.test/robot.jpg"), (sent[0].Kind, sent[0].LinkUrl, sent[0].LinkTitle, sent[0].ImageUrl));
        Assert.Equal((SocialPostKinds.Image, (string?)null, (string?)null, "https://example.test/robot.jpg"), (sent[1].Kind, sent[1].LinkUrl, sent[1].LinkTitle, sent[1].ImageUrl));
        Assert.Equal((SocialPostKinds.Text, (string?)null, (string?)null, (string?)null), (sent[2].Kind, sent[2].LinkUrl, sent[2].LinkTitle, sent[2].ImageUrl));
        Assert.Equal((SocialPostKinds.Video, (string?)null, (string?)null, "https://example.test/tour.mp4"), (sent[3].Kind, sent[3].LinkUrl, sent[3].ImageUrl, sent[3].VideoUrl));
        Assert.All(sent.Take(3), p => Assert.Null(p.VideoUrl));
        // The address its words may carry goes with every one, so what passed when it was scheduled passes when it is sent.
        Assert.All(sent, p => Assert.Equal("https://example.test/page", p.ApprovedLink));
    }

    [Fact]
    public void A_post_is_published_when_every_account_published_partly_when_some_did_and_failed_when_none_did()
    {
        Assert.Equal(SocialHeldPostStatuses.Published, HeldPostRunner.Summarise(new[] { "published", "published" }));
        Assert.Equal(SocialHeldPostStatuses.PartlyPublished, HeldPostRunner.Summarise(new[] { "published", "outcome_unknown" }));
        Assert.Equal(SocialHeldPostStatuses.Failed, HeldPostRunner.Summarise(new[] { "refused", "outcome_unknown" }));
        Assert.Equal(SocialHeldPostStatuses.Failed, HeldPostRunner.Summarise(new[] { "queued" }));
    }
}
