using GeekAPI.Services.Social.Listener;
using GeekAPI.Services.Social.Orchestration;
using GeekAPI.Services.Social.Review;
using GeekAPI.Services.Social.Sending;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GeekBackend.Tests.Social;

/// <summary>
/// What a person does from the screen: an edit or an approval the Reviewer refuses changes nothing; an
/// approval needs text and sends at once; a rejection is final; a post is checked, published once and
/// stored; a like is one audited call; complaint and sensitive can never be set to auto-send.
/// </summary>
public class SocialOperatorActionsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);
    private static readonly Guid AccountId = Guid.NewGuid();
    private static readonly Guid DraftId = Guid.NewGuid();
    private const string PostLink = "https://geekatyourspot.com/bookkeeping";

    private sealed class Rig
    {
        public required SocialOperatorActions Actions { get; init; }
        public required FakeSocialStore Store { get; init; }
        public required FakeSendStep SendStep { get; init; }
        public required SocialSendStepTests.FakeWriter Writer { get; init; }
        public required FakeRealtime Realtime { get; init; }
        public required FakeHeldPostScheduler Scheduler { get; init; }
    }

    private static ReplyDraft Draft(string status = ReplyDraftStatuses.Pending, string text = "Thanks for asking.", string? reason = null) => new()
    {
        Id = DraftId, AccountId = AccountId, EngagementEventId = Guid.NewGuid(), Platform = SocialPlatforms.Facebook,
        Category = ReplyCategories.Question, DraftText = text, NeedsHumanReason = reason, Status = status,
    };

    private static Rig Build(Action<FakeSocialStore>? script = null, FakeModelClient? model = null)
    {
        var store = new FakeSocialStore
        {
            OnGetDraft = _ => Result<ReplyDraft>.Success(Draft()),
            OnGetEvent = id => Result<EngagementEvent>.Success(new EngagementEvent
            {
                Id = id, AccountId = AccountId, Platform = SocialPlatforms.Facebook, Kind = EngagementKinds.CommentCreated,
                PlatformPostId = "PAGE1_POST1", PlatformCommentId = "COMMENT1",
            }),
            OnGetAccount = id => Result<SocialAccount>.Success(new SocialAccount
            {
                Id = id, Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1", Status = SocialAccountStatuses.Connected,
            }),
            OnTransitionDraft = (_, command) => Result<ReplyDraft>.Success(Draft(command.To)),
            OnEditDraft = (_, command) => Result<ReplyDraft>.Success(Draft(text: command.DraftText)),
            OnRecordAudit = a => Result<ActionAudit>.Success(a),
            OnRecordPost = command => Result<SocialPost>.Success(new SocialPost { AccountId = command.AccountId, PlatformPostId = command.PlatformPostId, Text = command.Text }),
            OnUpdateSettings = (id, command) => Result<SocialAccount>.Success(new SocialAccount
            {
                Id = id, SendsDisabled = command.SendsDisabled, Status = SocialAccountStatuses.Connected,
            }),
        };
        script?.Invoke(store);

        var sendStep = new FakeSendStep { OnApprovedLinks = _ => Result<List<string>>.Success(new List<string> { PostLink }) };
        var writer = new SocialSendStepTests.FakeWriter();
        var services = new ServiceCollection()
            .AddKeyedSingleton<ISocialEngagementWriter>(SocialPlatforms.Facebook, writer)
            .AddKeyedSingleton<ISocialPublisher>(SocialPlatforms.Facebook, writer)
            .BuildServiceProvider();
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var tokens = SocialSendStepTests.FakeTokens.Good();
        var realtime = new FakeRealtime();
        var sender = new SocialSender(services, store, realtime, clock, new RecordingLog<SocialSender>());
        var resync = new SocialResync(services, store, tokens, new SocialWake(), clock, new RecordingLog<SocialResync>());
        var scheduler = new FakeHeldPostScheduler();

        return new Rig
        {
            Actions = new SocialOperatorActions(store, new OutboundTextReviewer(), sendStep, tokens, sender, resync,
                new GeekAPI.Services.Social.Publishing.PostWriter(model ?? FakeModelClient.Never(), new RecordingLog<GeekAPI.Services.Social.Publishing.PostWriter>()),
                realtime, scheduler, clock, new RecordingLog<SocialOperatorActions>()),
            Store = store,
            SendStep = sendStep,
            Writer = writer,
            Realtime = realtime,
            Scheduler = scheduler,
        };
    }

    // ----- Post copy and the AI terms -----

    private static PostCopyRequest Article() => new()
    {
        ArticleUrl = PostLink,
        ArticleTitle = "Bookkeeping basics",
        ArticleSummary = "What a small business should track each month.",
        Platforms = new List<string> { SocialPlatforms.Facebook },
    };

    [Fact]
    public async Task Post_copy_for_a_tenant_that_has_not_accepted_the_ai_terms_is_refused_and_nothing_reaches_the_model()
    {
        var rig = Build(script: store => store.OnGetTenant = id =>
            Result<SocialTenant>.Success(new SocialTenant { Id = id, Name = "Test", AiConsentAcceptedAt = null }));

        var result = await rig.Actions.SuggestPostCopyAsync(TestTenant.Id, Article(), CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Forbidden, result.ErrorCode);
        Assert.Contains("AI terms", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Post_copy_for_a_tenant_that_accepted_the_ai_terms_reaches_the_post_writer()
    {
        var model = new FakeModelClient(_ => Result<System.Text.Json.JsonElement>.Failure("no answer", SocialFailureCodes.ModelFailed));
        var rig = Build(
            script: store => store.OnGetTenant = id =>
                Result<SocialTenant>.Success(new SocialTenant { Id = id, Name = "Test", AiConsentAcceptedAt = Now.UtcDateTime }),
            model: model);

        var result = await rig.Actions.SuggestPostCopyAsync(TestTenant.Id, Article(), CancellationToken.None);

        Assert.Contains("<business>", Assert.Single(model.Requests).UserMessage, StringComparison.Ordinal);
        Assert.Contains("Test", model.Requests[0].UserMessage, StringComparison.Ordinal);
        Assert.Equal(SocialFailureCodes.ModelFailed, result.ErrorCode);
    }

    [Fact]
    public async Task Post_copy_whose_tenant_cannot_be_read_fails_with_the_stores_code_and_sends_nothing()
    {
        var rig = Build(script: store => store.OnGetTenant = _ =>
            Result<SocialTenant>.Failure("down", SocialFailureCodes.StoreUnavailable));

        var result = await rig.Actions.SuggestPostCopyAsync(TestTenant.Id, Article(), CancellationToken.None);

        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
    }

    // ----- Editing -----

    [Fact]
    public async Task An_edit_the_reviewer_passes_is_saved_and_announced()
    {
        var rig = Build();

        var result = await rig.Actions.EditAsync(TestTenant.Id, DraftId, $"  Yes, see {PostLink}.  ", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Null(result.Value!.Violations);
        Assert.Equal($"Yes, see {PostLink}.", result.Value.Value!.DraftText);
        Assert.Contains(rig.Realtime.Sent, m => m.Message == "draftChanged" && m.Id == DraftId);
    }

    [Fact]
    public async Task An_edit_the_reviewer_refuses_saves_nothing_and_names_the_rules()
    {
        var rig = Build();

        var result = await rig.Actions.EditAsync(TestTenant.Id, DraftId, "Email us at owner@example.com — today.", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Contains(ReviewRules.EmDash, result.Value!.Violations!);
        Assert.Contains(ReviewRules.EmailAddress, result.Value.Violations!);
        Assert.DoesNotContain("edit", rig.Store.Writes);
    }

    [Fact]
    public async Task Only_a_pending_draft_is_edited()
    {
        var rig = Build(store => store.OnGetDraft = _ => Result<ReplyDraft>.Success(Draft(ReplyDraftStatuses.Sent)));

        var result = await rig.Actions.EditAsync(TestTenant.Id, DraftId, "New text.", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
    }

    // ----- Approving and rejecting -----

    [Fact]
    public async Task An_approval_moves_the_draft_to_approved_and_sends_it_with_the_person_named()
    {
        var rig = Build();

        var result = await rig.Actions.ApproveAsync(TestTenant.Id, DraftId, "user-1", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.True(result.Value!.Value!.Send.Sent);
        Assert.Equal(new[] { "pending->approved" }, rig.Store.Writes);
        Assert.Equal((DraftId, (string?)"user-1"), Assert.Single(rig.SendStep.Sends));
    }

    [Fact]
    public async Task A_draft_a_person_must_write_cannot_be_approved_before_its_text_is_written()
    {
        var rig = Build(store => store.OnGetDraft = _ => Result<ReplyDraft>.Success(Draft(text: string.Empty, reason: "It names an invoice.")));

        var result = await rig.Actions.ApproveAsync(TestTenant.Id, DraftId, "user-1", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Empty(rig.Store.Transitions);
        Assert.Empty(rig.SendStep.Sends);
    }

    [Fact]
    public async Task An_approval_of_text_the_reviewer_refuses_approves_and_sends_nothing()
    {
        var rig = Build(store => store.OnGetDraft = _ => Result<ReplyDraft>.Success(Draft(text: "Our SMB plan starts today.")));

        var result = await rig.Actions.ApproveAsync(TestTenant.Id, DraftId, "user-1", CancellationToken.None);

        Assert.Contains(ReviewRules.Smb, result.Value!.Violations!);
        Assert.Empty(rig.Store.Transitions);
        Assert.Empty(rig.SendStep.Sends);
    }

    [Fact]
    public async Task A_send_that_could_not_start_after_approval_is_reported_with_the_approved_draft()
    {
        var rig = Build();
        rig.SendStep.OnSend = _ => Result<SocialSendOutcome>.Failure("GeekRepository is down.", SocialFailureCodes.StoreUnavailable);

        var result = await rig.Actions.ApproveAsync(TestTenant.Id, DraftId, "user-1", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        var approval = result.Value!.Value!;
        Assert.False(approval.Send.Sent);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, approval.Send.Code);
        Assert.Equal(ReplyDraftStatuses.Approved, approval.Draft.Status);
    }

    [Theory]
    [InlineData(ReplyDraftStatuses.Pending)]
    [InlineData(ReplyDraftStatuses.Approved)]
    public async Task A_pending_or_approved_draft_is_rejected_from_where_it_is(string status)
    {
        var rig = Build(store => store.OnGetDraft = _ => Result<ReplyDraft>.Success(Draft(status)));

        var result = await rig.Actions.RejectAsync(TestTenant.Id, DraftId, "user-1", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { $"{status}->rejected" }, rig.Store.Writes);
    }

    [Fact]
    public async Task A_sent_draft_cannot_be_rejected()
    {
        var rig = Build(store => store.OnGetDraft = _ => Result<ReplyDraft>.Success(Draft(ReplyDraftStatuses.Sent)));

        var result = await rig.Actions.RejectAsync(TestTenant.Id, DraftId, "user-1", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
    }

    // ----- Publishing and liking -----

    private static SocialPostRequest Post(string text = "A new guide for small businesses.") => new()
    {
        Kind = SocialPostKinds.Link, Text = text, LinkUrl = PostLink,
    };

    [Fact]
    public async Task A_post_that_passes_is_published_once_audited_and_stored()
    {
        var rig = Build();

        var result = await rig.Actions.PublishAsync(TestTenant.Id, AccountId, Post(), "user-1", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("POST9", result.Value!.Value!.PlatformPostId);
        Assert.Single(rig.Writer.Posts);
        Assert.Equal(ActionKinds.Publish, Assert.Single(rig.Store.Audits).Action);
        Assert.Contains("post", rig.Store.Writes);
    }

    [Fact]
    public async Task A_picture_post_is_stored_with_the_address_its_picture_was_published_from()
    {
        RecordSocialPostCommand? stored = null;
        var rig = Build(store => store.OnRecordPost = command =>
        {
            stored = command;
            return Result<SocialPost>.Success(new SocialPost { AccountId = command.AccountId, PlatformPostId = command.PlatformPostId });
        });
        var picture = new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "Our new sign.", ImageUrl = "https://geekatyourspot.com/images/sign.jpg" };

        var result = await rig.Actions.PublishAsync(TestTenant.Id, AccountId, picture, "user-1", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("https://geekatyourspot.com/images/sign.jpg", stored!.ImageUrl);
    }

    [Fact]
    public async Task A_post_the_reviewer_refuses_is_not_published()
    {
        var rig = Build();

        var result = await rig.Actions.PublishAsync(TestTenant.Id, AccountId, Post("Read more at https://example.com/other."), "user-1", CancellationToken.None);

        Assert.Contains(ReviewRules.UnapprovedLink, result.Value!.Violations!);
        Assert.Empty(rig.Writer.Posts);
    }

    [Fact]
    public async Task A_post_that_went_live_and_could_not_be_stored_says_so_with_its_id()
    {
        var rig = Build(store => store.OnRecordPost = _ => Result<SocialPost>.Failure("down", SocialFailureCodes.StoreUnavailable));

        var result = await rig.Actions.PublishAsync(TestTenant.Id, AccountId, Post(), "user-1", CancellationToken.None);

        // outcome_unknown, not store_unavailable: the post is live, so nothing may offer to send it again.
        Assert.Equal(SocialFailureCodes.OutcomeUnknown, result.ErrorCode);
        Assert.Contains("POST9", result.Error, StringComparison.Ordinal);
        Assert.Contains("Do not publish it again", result.Error, StringComparison.Ordinal);
    }

    // ----- Held posts -----

    private static readonly DateTime HeldTime = Now.UtcDateTime.AddHours(3);

    private static SocialPostRequest HeldPostRequest(DateTime? at = null) => new()
    {
        Kind = SocialPostKinds.Text,
        Text = "A scheduled post. Please ignore.",
        ScheduledFor = at ?? HeldTime,
    };

    private static HeldPost Held(Guid id, string status = SocialHeldPostStatuses.Queued) => new()
    {
        Id = id, TenantId = TestTenant.Id, ActorUserId = "user-1", Text = "A scheduled post.", PublishAt = HeldTime, Status = status,
    };

    [Fact]
    public async Task A_scheduled_post_is_held_with_its_account_and_shape_and_its_timer_is_armed_after_the_store_has_it()
    {
        var heldId = Guid.NewGuid();
        HoldPostCommand? stored = null;
        var rig = Build(store => store.OnHoldPost = command =>
        {
            stored = command;
            return Result<HeldPost>.Success(Held(heldId));
        });

        var result = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, HeldPostRequest(), "user-1", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(heldId, result.Value!.Value!.Id);
        Assert.NotNull(stored);
        Assert.Equal(HeldTime, stored!.PublishAt);
        Assert.Equal("user-1", stored.ActorUserId);
        var target = Assert.Single(stored.Targets);
        Assert.Equal(AccountId, target.AccountId);
        Assert.Equal(SocialPostKinds.Text, target.Kind);
        Assert.Equal((heldId, HeldTime), Assert.Single(rig.Scheduler.Registered));
        Assert.Empty(rig.Writer.Posts);   // nothing is sent now
        Assert.Contains(rig.Realtime.Sent, m => m.Message == "heldPostChanged" && m.Id == heldId && m.State == SocialHeldPostStatuses.Queued);
    }

    [Fact]
    public async Task A_scheduled_time_outside_the_window_or_not_in_utc_is_refused_and_nothing_is_held()
    {
        var rig = Build();
        var tooSoon = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, HeldPostRequest(Now.UtcDateTime.AddSeconds(30)), "user-1", CancellationToken.None);
        var tooFar = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, HeldPostRequest(Now.UtcDateTime.AddDays(61)), "user-1", CancellationToken.None);
        var local = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, HeldPostRequest(DateTime.SpecifyKind(HeldTime, DateTimeKind.Unspecified)), "user-1", CancellationToken.None);
        var none = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, new SocialPostRequest { Kind = SocialPostKinds.Text, Text = "x" }, "user-1", CancellationToken.None);

        Assert.All(new[] { tooSoon, tooFar, local, none }, r => Assert.Equal(SocialFailureCodes.InvalidRequest, r.ErrorCode));
        Assert.Empty(rig.Store.HeldPostCalls);
        Assert.Empty(rig.Scheduler.Registered);
    }

    [Fact]
    public async Task A_scheduled_post_the_network_could_never_take_the_reviewer_refuses_or_a_paused_account_is_not_held()
    {
        var rig = Build();

        // Instagram takes only a picture post: a text post is refused as it would be if sent now.
        var instagramText = Build(store => store.OnGetAccount = id => Result<SocialAccount>.Success(new SocialAccount
        {
            Id = id, Platform = SocialPlatforms.Instagram, Status = SocialAccountStatuses.Connected,
        }));
        var notSupported = await instagramText.Actions.ScheduleAsync(TestTenant.Id, AccountId, HeldPostRequest(), "user-1", CancellationToken.None);
        Assert.Equal(SocialFailureCodes.NotSupported, notSupported.ErrorCode);

        // The Reviewer refuses a link the post does not carry.
        var unapproved = HeldPostRequest();
        unapproved.Text = "Read this: https://evil.example.test/deal";
        var refused = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, unapproved, "user-1", CancellationToken.None);
        Assert.True(refused.IsSuccess);
        Assert.Contains(ReviewRules.UnapprovedLink, refused.Value!.Violations!);

        var paused = Build(store => store.OnGetAccount = id => Result<SocialAccount>.Success(new SocialAccount
        {
            Id = id, Platform = SocialPlatforms.Facebook, Status = SocialAccountStatuses.Connected, SendsDisabled = true,
        }));
        Assert.Equal(SocialFailureCodes.Conflict, (await paused.Actions.ScheduleAsync(TestTenant.Id, AccountId, HeldPostRequest(), "user-1", CancellationToken.None)).ErrorCode);

        Assert.Empty(rig.Store.HeldPostCalls);
        Assert.Empty(instagramText.Store.HeldPostCalls);
        Assert.Empty(paused.Store.HeldPostCalls);
    }

    [Fact]
    public async Task The_words_of_a_post_may_carry_the_address_geekapi_found_for_its_page_and_no_other()
    {
        HoldPostCommand? stored = null;
        var rig = Build(store => store.OnHoldPost = command =>
        {
            stored = command;
            return Result<HeldPost>.Success(Held(Guid.NewGuid()));
        });
        var post = HeldPostRequest();
        post.Text = "See it here: https://geekatyourspot.com/tools/rippling.";
        post.ApprovedLink = "https://geekatyourspot.com/tools/rippling";

        var held = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, post, "user-1", CancellationToken.None);
        Assert.True(held.IsSuccess, held.Error);
        Assert.Null(held.Value!.Violations);
        Assert.Equal(post.ApprovedLink, stored!.ApprovedLink);

        post.Text += " And https://evil.example.test/deal";
        var refused = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, post, "user-1", CancellationToken.None);
        Assert.Equal([ReviewRules.UnapprovedLink], refused.Value!.Violations!);
    }

    [Fact]
    public async Task A_post_the_store_will_not_hold_is_not_armed_and_says_why()
    {
        var rig = Build(store => store.OnHoldPost = _ => Result<HeldPost>.Failure("down", SocialFailureCodes.StoreUnavailable));

        var result = await rig.Actions.ScheduleAsync(TestTenant.Id, AccountId, HeldPostRequest(), "user-1", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Empty(rig.Scheduler.Registered);
    }

    [Fact]
    public async Task A_cancel_stops_the_timer_only_after_the_store_has_cancelled_the_post()
    {
        var heldId = Guid.NewGuid();
        var rig = Build(store => store.OnCancelHeldPost = (id, _) => Result<HeldPost>.Success(Held(id, SocialHeldPostStatuses.Cancelled)));

        var result = await rig.Actions.CancelHeldPostAsync(TestTenant.Id, heldId, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { heldId }, rig.Scheduler.Disarmed);
        Assert.Contains(rig.Realtime.Sent, m => m.Message == "heldPostChanged" && m.Id == heldId && m.State == SocialHeldPostStatuses.Cancelled);
    }

    [Fact]
    public async Task A_cancel_that_lost_to_the_timer_is_a_conflict_and_leaves_the_timer_alone()
    {
        var heldId = Guid.NewGuid();
        var rig = Build(store => store.OnCancelHeldPost = (_, _) =>
            Result<HeldPost>.Failure("This post is already being sent and can no longer be cancelled.", SocialFailureCodes.Conflict));

        var result = await rig.Actions.CancelHeldPostAsync(TestTenant.Id, heldId, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
        Assert.Contains("already being sent", result.Error, StringComparison.Ordinal);
        Assert.Empty(rig.Scheduler.Disarmed);
        Assert.DoesNotContain(rig.Realtime.Sent, m => m.Message == "heldPostChanged");
    }

    [Fact]
    public async Task A_paused_account_publishes_nothing()
    {
        var rig = Build(store => store.OnGetAccount = id => Result<SocialAccount>.Success(new SocialAccount
        {
            Id = id, Platform = SocialPlatforms.Facebook, Status = SocialAccountStatuses.Connected, SendsDisabled = true,
        }));

        var result = await rig.Actions.PublishAsync(TestTenant.Id, AccountId, Post(), "user-1", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
        Assert.Empty(rig.Writer.Posts);
    }

    [Fact]
    public async Task A_like_is_one_audited_call_on_the_comment()
    {
        var rig = Build();

        var result = await rig.Actions.ReactAsync(TestTenant.Id, Guid.NewGuid(), SocialReactionTypes.Like, "user-1", CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("COMMENT1", Assert.Single(rig.Writer.Reactions).PlatformTargetId);
        Assert.Equal(ActionKinds.React, Assert.Single(rig.Store.Audits).Action);
    }

    // ----- Settings -----

    [Fact]
    public async Task The_pause_switch_is_saved_and_announced()
    {
        var rig = Build();

        var result = await rig.Actions.UpdateSettingsAsync(TestTenant.Id, AccountId, new UpdateSocialAccountSettingsCommand
        {
            SendsDisabled = true,
        }, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.True(result.Value!.SendsDisabled);
        Assert.Contains(rig.Realtime.Sent, m => m.Message == "accountChanged");
    }
}
