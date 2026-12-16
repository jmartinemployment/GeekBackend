using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Queues;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Publishing.Strategy;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using Xunit;

namespace GeekBackend.Tests.Publishing;

public sealed class StrategistAndSmartQueuesTests
{
    private static readonly Guid WorkspaceA = Guid.Parse("11111111-1200-4000-8000-000000000001");
    private static readonly Guid WorkspaceB = Guid.Parse("22222222-1200-4000-8000-000000000002");
    private static readonly Guid OwnerUser = Guid.Parse("33333333-1200-4000-8000-000000000003");
    private static readonly Guid ReviewerUser = Guid.Parse("44444444-1200-4000-8000-000000000004");
    private static readonly Guid GuestUser = Guid.Parse("55555555-1200-4000-8000-000000000005");
    private static readonly Guid LinkedInAccountId = Guid.Parse("66666666-1200-4000-8000-000000000006");
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Strategist_InsufficientSample_ShortCircuitsWithZeroLlmCalls()
    {
        var store = new InMemoryStrategyStore();
        // Only 4 posts -> below hard N >= 5 threshold.
        for (var i = 0; i < 4; i++)
            store.PerformanceRows.Add(MakePerfRow(WorkspaceA, "linkedin", "carousel_pdf", Now.AddDays(-(i + 1)), reach: 1000, likes: 60));

        var llm = new FakeLlmClient();
        var agent = BuildStrategist(store, MakeWorkspace(WorkspaceA, aiConsent: Now.AddDays(-5)), llm);

        var result = await agent.GenerateAsync(WorkspaceA, 90, "America/New_York");

        Assert.True(result.IsSuccess);
        Assert.Equal(StrategyReportStatuses.InsufficientData, result.Value!.Status);
        Assert.Empty(result.Value.Recommendations);
        Assert.True(result.Value.SuppressedCohortCount > 0);
        Assert.Equal(0, llm.CallCount);
    }

    [Fact]
    public async Task Strategist_MissingAiConsent_FailsClosedWithBlockedPolicyAndZeroLlmCalls()
    {
        var store = new InMemoryStrategyStore();
        for (var i = 0; i < 6; i++)
            store.PerformanceRows.Add(MakePerfRow(WorkspaceA, "linkedin", "carousel_pdf", Now.AddDays(-(i + 1)), reach: 1000, likes: 75));

        var llm = new FakeLlmClient();
        var agent = BuildStrategist(store, MakeWorkspace(WorkspaceA, aiConsent: null), llm);

        var result = await agent.GenerateAsync(WorkspaceA, 90, "America/New_York");

        Assert.True(result.IsSuccess);
        Assert.Equal(StrategyReportStatuses.BlockedPolicy, result.Value!.Status);
        Assert.Contains("consent", result.Value.StatusReason ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, llm.CallCount);
    }

    [Fact]
    public async Task Strategist_PostLlmVerifier_PinsMetricDeltaFromCSharpAndDropsUnverifiedOrPolicyViolatingRecs()
    {
        var store = new InMemoryStrategyStore();
        // 5 LinkedIn carousel_pdf posts at 800 bps (8.00%), 5 Facebook authority_post posts at 200 bps (2.00%),
        // plus 2 Instagram graphics at 400 bps (N < 5 -> suppressed).
        // Workspace median across all 12 posts = 400 bps -> LinkedIn carousel delta = 800 - 400 = +400 bps.
        for (var i = 0; i < 5; i++)
            store.PerformanceRows.Add(MakePerfRow(WorkspaceA, "linkedin", "carousel_pdf", Now.AddDays(-(i + 1)), reach: 1000, likes: 80));
        for (var i = 0; i < 5; i++)
            store.PerformanceRows.Add(MakePerfRow(WorkspaceA, "facebook", "authority_post", Now.AddDays(-(i + 6)), reach: 1000, likes: 20));
        for (var i = 0; i < 2; i++)
            store.PerformanceRows.Add(MakePerfRow(WorkspaceA, "instagram", "graphic", Now.AddDays(-(i + 12)), reach: 1000, likes: 40));

        var llm = new FakeLlmClient();
        llm.EnqueueJson("""
            {
              "recommendations": [
                {
                  "title": "Prioritize LinkedIn Carousel PDFs",
                  "action": "Publish two LinkedIn document carousels per week focused on practical small business workflows.",
                  "rationale": "LinkedIn carousel PDFs consistently outperformed the workspace baseline across five published posts.",
                  "supportingCohortKey": "format:linkedin:carousel_pdf",
                  "priority": "high"
                },
                {
                  "title": "Scale Instagram Graphics Immediately",
                  "action": "Double Instagram graphic volume next week.",
                  "rationale": "This cohort only has two posts and must be rejected by the N >= 5 verifier.",
                  "supportingCohortKey": "format:instagram:graphic",
                  "priority": "high"
                },
                {
                  "title": "Hallucinated Cohort Recommendation",
                  "action": "Post more threads.",
                  "rationale": "Fake cohort key must be rejected.",
                  "supportingCohortKey": "format:tiktok:dance",
                  "priority": "low"
                },
                {
                  "title": "Facebook Copy \u2014 Em Dash Violation",
                  "action": "Use synergy to boost Facebook posts.",
                  "rationale": "Contains an em dash and banned workspace phrase so UnifiedCopyGuardrail must drop it.",
                  "supportingCohortKey": "format:facebook:authority_post",
                  "priority": "medium"
                }
              ]
            }
            """);

        var bannedRule = new BrandPolicyRule(
            Guid.NewGuid(), WorkspaceA, Guid.NewGuid(), BrandPolicyRuleTypes.BannedPhrase,
            null, "synergy", "Use plain partnership language.", BrandPolicySeverities.Blocker, true, Now, Now);

        var agent = BuildStrategist(store, MakeWorkspace(WorkspaceA, aiConsent: Now.AddDays(-2)), llm, rules: [bannedRule]);
        var result = await agent.GenerateAsync(WorkspaceA, 90, "America/New_York");

        Assert.True(result.IsSuccess);
        Assert.Equal(StrategyReportStatuses.Completed, result.Value!.Status);
        Assert.Equal(1, llm.CallCount);

        var rec = Assert.Single(result.Value.Recommendations);
        Assert.Equal("format:linkedin:carousel_pdf", rec.SupportingCohortKey);
        Assert.Equal(5, rec.SampleSize);
        Assert.Equal(400, rec.SupportingMetricDeltaBps); // Pinned deterministically from C# (800 - 400 = +400 bps)
        Assert.Equal("high", rec.Priority);
    }

    [Fact]
    public void BestTimeScorer_RanksQualifyingSlotsAboveInsufficientSampleCohorts()
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var rows = new List<PublishedPostPerformanceRow>();

        // 5 Tuesday 10:00 AM New York LinkedIn posts at 900 bps (9%)
        var tuesday = new DateOnly(2026, 11, 3); // Tuesday
        for (var i = 0; i < 5; i++)
        {
            var utc = SmartQueueResolver.ConvertLocalSlotToUtc(tuesday.AddDays(i * 7), 10, 0, tz);
            rows.Add(MakePerfRow(WorkspaceA, "linkedin", "authority_post", utc, reach: 1000, likes: 90));
        }

        // 5 Thursday 2:00 PM New York LinkedIn posts at 300 bps (3%)
        var thursday = new DateOnly(2026, 11, 5); // Thursday
        for (var i = 0; i < 5; i++)
        {
            var utc = SmartQueueResolver.ConvertLocalSlotToUtc(thursday.AddDays(i * 7), 14, 0, tz);
            rows.Add(MakePerfRow(WorkspaceA, "linkedin", "authority_post", utc, reach: 1000, likes: 30));
        }

        // 2 Monday 9:00 AM posts at 2500 bps (25%, but N < 5 so MUST be flagged insufficientSample and ranked last)
        var monday = new DateOnly(2026, 11, 2);
        for (var i = 0; i < 2; i++)
        {
            var utc = SmartQueueResolver.ConvertLocalSlotToUtc(monday.AddDays(i * 7), 9, 0, tz);
            rows.Add(MakePerfRow(WorkspaceA, "linkedin", "authority_post", utc, reach: 1000, likes: 250));
        }

        var report = BestTimeScorer.Score(rows, "linkedin", 90, "America/New_York");

        Assert.Equal(2, report.QualifyingSlotCount);
        Assert.Equal(1, report.SuppressedSlotCount);
        Assert.Equal(3, report.Slots.Count);

        // Qualifying slots first, ranked by delta/median
        Assert.False(report.Slots[0].InsufficientSample);
        Assert.Equal((int)DayOfWeek.Tuesday, report.Slots[0].DayOfWeek);
        Assert.Equal(10, report.Slots[0].LocalHour);
        Assert.Equal(900, report.Slots[0].MedianEngagementRateBps);

        Assert.False(report.Slots[1].InsufficientSample);
        Assert.Equal((int)DayOfWeek.Thursday, report.Slots[1].DayOfWeek);
        Assert.Equal(14, report.Slots[1].LocalHour);

        // Low-sample 25% outlier MUST stay flagged insufficientSample and never beat N >= 5 slots
        Assert.True(report.Slots[2].InsufficientSample);
        Assert.Equal(2, report.Slots[2].SampleSize);
    }

    [Fact]
    public void SmartQueueResolver_HandlesDstSpringForwardFallBackAndSkipsOccupiedSlots()
    {
        var ny = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        // 1) Spring-forward nonexistent local time: Sunday 2026-03-08 02:30 AM EDT does not exist (jumps 02:00 -> 03:00).
        var springUtc = SmartQueueResolver.ConvertLocalSlotToUtc(new DateOnly(2026, 3, 8), 2, 30, ny);
        var springLocal = TimeZoneInfo.ConvertTime(springUtc, ny);
        Assert.Equal(3, springLocal.Hour);
        Assert.Equal(0, springLocal.Minute);

        // 2) Fall-back ambiguous local time: Sunday 2026-11-01 01:30 AM occurs twice; picks earlier EDT (-04:00) occurrence.
        var fallUtc = SmartQueueResolver.ConvertLocalSlotToUtc(new DateOnly(2026, 11, 1), 1, 30, ny);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero), fallUtc);

        // 3) Skips an occupied slot on Tuesday 10:00 AM and picks Thursday 10:00 AM instead.
        var slots = new List<SmartQueueSlot>
        {
            new(Guid.NewGuid(), WorkspaceA, Guid.NewGuid(), (int)DayOfWeek.Tuesday, 10, 0, true),
            new(Guid.NewGuid(), WorkspaceA, Guid.NewGuid(), (int)DayOfWeek.Thursday, 10, 0, true),
        };
        var startUtc = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero); // Monday Dec 14, 2026
        var occupiedTuesday = SmartQueueResolver.ConvertLocalSlotToUtc(new DateOnly(2026, 12, 15), 10, 0, ny);
        var expectedThursday = SmartQueueResolver.ConvertLocalSlotToUtc(new DateOnly(2026, 12, 17), 10, 0, ny);

        var resolved = SmartQueueResolver.ResolveNextSlotUtc(slots, "America/New_York", startUtc, [occupiedTuesday]);
        Assert.Equal(expectedThursday, resolved);
    }

    [Fact]
    public async Task SmartQueueService_EnforcesHumanApprovalAndEvergreenRecyclesToWaitingDraftNeverAutoSend()
    {
        var queueStore = new InMemorySmartQueueStore();
        var draftStore = new InMemoryDraftStore();
        var postStore = new RecordingPostStore();
        var schedule = new StubPublishSchedule();
        var notifier = new RecordingNotifier();
        var brandBrain = new FakeBrandBrainStore(null, []);

        var createdQueue = (await queueStore.CreateAsync(WorkspaceA, new CreateSmartQueueCommand(
            "LinkedIn Authority", "authority", "linkedin", LinkedInAccountId, true, 30, "America/New_York"))).Value!;
        var queueId = createdQueue.Queue.Id;
        await queueStore.ReplaceSlotsAsync(WorkspaceA, queueId, new ReplaceSmartQueueSlotsCommand(
            [new SmartQueueSlotSpec((int)DayOfWeek.Tuesday, 10, 0, true)]));

        // 1) Enqueue a 'waiting' draft -> AdvanceNext MUST NOT schedule it (human approval required).
        var waitingDraft = MakeDraft(WorkspaceA, "linkedin", "authority_post", DraftReviewStates.Waiting, "Unapproved text waiting for human review.");
        draftStore.Drafts[waitingDraft.Id] = waitingDraft;
        await queueStore.EnqueueItemAsync(WorkspaceA, queueId, new EnqueueSmartQueueItemCommand(waitingDraft.Id));

        var draftPosts = new DraftPosts(postStore, schedule, notifier, new AccountAds(null!, null!, null!, null!), brandBrain, new FixedTimeProvider(Now));
        var service = new SmartQueueService(queueStore, draftStore, brandBrain, draftPosts, notifier, new FixedTimeProvider(Now));

        var waitingAttempt = await service.AdvanceNextAsync(WorkspaceA, queueId);
        Assert.True(waitingAttempt.IsSuccess);
        Assert.Equal("nothing_ready", waitingAttempt.Value!.Outcome);
        Assert.Empty(postStore.CreatedPosts);

        // 2) Approve the draft -> AdvanceNext schedules it into the next open slot.
        var approvedText = "Clear small business security checklist for Q1 operations.";
        var approvedDraft = waitingDraft with
        {
            ReviewState = DraftReviewStates.Approved,
            BodyText = approvedText,
            ValidationContentHash = UnifiedCopyGuardrail.ComputeContentHash("linkedin", "bodyText", approvedText),
        };
        draftStore.Drafts[approvedDraft.Id] = approvedDraft;

        var scheduledAttempt = await service.AdvanceNextAsync(WorkspaceA, queueId);
        Assert.True(scheduledAttempt.IsSuccess);
        Assert.Equal("scheduled", scheduledAttempt.Value!.Outcome);
        Assert.Single(postStore.CreatedPosts);
        Assert.NotNull(scheduledAttempt.Value.ScheduledFor);

        // 3) Advance time by 31 days (> min_recycle_days = 30) -> Evergreen recycling creates a NEW 'waiting' draft, NEVER auto-sends!
        var laterService = new SmartQueueService(
            queueStore, draftStore, brandBrain, draftPosts, notifier, new FixedTimeProvider(scheduledAttempt.Value.ScheduledFor!.Value.AddDays(31)));

        var recycledAttempt = await laterService.AdvanceNextAsync(WorkspaceA, queueId);
        Assert.True(recycledAttempt.IsSuccess);
        Assert.Equal("recycled_waiting_approval", recycledAttempt.Value!.Outcome);
        Assert.NotNull(recycledAttempt.Value.RecycledDraftId);
        Assert.NotEqual(approvedDraft.Id, recycledAttempt.Value.RecycledDraftId);
        Assert.Null(recycledAttempt.Value.PostId);
        Assert.Single(postStore.CreatedPosts); // Still 1 post; recycled draft was NOT auto-scheduled!

        var recycledDraft = queueStore.RecycledDraftStates[recycledAttempt.Value.RecycledDraftId!.Value];
        Assert.Equal(DraftReviewStates.Waiting, recycledDraft);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DraftPosts_RefusesAFileAlreadyClearedFromTheMediaServer_AndSchedulesOneStillThere(bool cleared)
    {
        // Gusto's Google post 58ee9155 (13 Dec 2026): scheduled 15 seconds after its file was cleared, refused by Google at its time.
        var mediaId = Guid.NewGuid();
        var draft = MakeDraft(WorkspaceA, "linkedin", "graphic", DraftReviewStates.Approved, "A calm month end with fewer spreadsheets.") with { MediaId = mediaId };
        var staged = GeekBackend.Tests.Repurposing.ApprovedDraftsTests.Stub<IStagedMediaStore>.Of(new Dictionary<string, Func<object?[], object?>>(StringComparer.Ordinal)
        {
            ["GetAsync"] = args => Task.FromResult(Result<StagedMedia>.Success(new StagedMedia(
                mediaId, WorkspaceA, MediaFileKinds.Image, MediaOrigins.Ai, null, "graphic.jpg", "image/jpeg", Now, Now, "Images/graphic.jpg", Now,
                cleared ? Now.AddHours(-1) : null))),
        });
        var postStore = new RecordingPostStore();
        var draftPosts = new DraftPosts(postStore, new StubPublishSchedule(), new RecordingNotifier(), new AccountAds(null!, null!, null!, null!),
            null, new FixedTimeProvider(Now), staged);

        var scheduled = await draftPosts.ScheduleAsync(WorkspaceA, draft, LinkedInAccountId, Now.AddHours(3), null, CancellationToken.None);

        if (cleared)
        {
            Assert.False(scheduled.IsSuccess);
            Assert.Equal(StoreFailureCodes.InvalidRequest, scheduled.ErrorCode);
            Assert.Contains("removed from the media server", scheduled.Error, StringComparison.Ordinal);
            Assert.Empty(postStore.CreatedPosts);
        }
        else
        {
            Assert.True(scheduled.IsSuccess, scheduled.Error);
            Assert.Equal(mediaId, Assert.Single(postStore.CreatedPosts).MediaId);
        }
    }

    [Fact]
    public void WhiteLabelReportPdfRenderer_ProducesValidPdfWithBrandTokensKpisAndLowSampleFlags()
    {
        var overview = new AnalyticsOverview(
            WindowDays: 30,
            PublishedPosts: 12,
            PostsWithMetrics: 10,
            Impressions: 24500,
            Reach: 18200,
            Engagements: 910,
            WeightedEngagementRateBps: 500,
            Clicks: 184,
            Conversions: 9,
            RevenueCents: 0,
            ByPlatform: [new PlatformAnalyticsSummary("linkedin", 12, 10, 24500, 18200, 910, 500, 184, 9)]);

        var formats = new FormatAnalyticsReport(30, AnalyticsMath.MinSampleSize, [
            new FormatAnalyticsRow("linkedin", "carousel_pdf", 8, false, 620, 600, 18000, 14000, 740, 140, 6),
            new FormatAnalyticsRow("instagram", "graphic", 2, true, 310, 310, 5200, 4200, 170, 44, 3),
        ]);

        var lineage = new LineageAnalyticsReport(30, [
            new LineageAssetRow(
                Guid.NewGuid(), "text", "Small Business Backup Guide", null, null, 1,
                18000, 14000, 740, 140, 6, "linkedin:carousel_pdf", Now.AddDays(-3),
                [new LineageDerivedPostRow(Guid.NewGuid(), Guid.NewGuid(), "linkedin", "carousel_pdf", "Small Business Backup Guide", "urn:li:share:1", "https://linkedin.com/feed/update/1", Now.AddDays(-3), 18000, 14000, 600, 80, 40, 20, 140, 6, null, 600, null, Now)]),
        ]);

        var strategy = new StrategyReport(
            Guid.NewGuid(), WorkspaceA, new DateOnly(2026, 11, 11), new DateOnly(2026, 12, 11),
            JsonDocument.Parse("{}").RootElement.Clone(), JsonDocument.Parse("[]").RootElement.Clone(),
            [new StrategyRecommendation(
                "Prioritize LinkedIn Carousels",
                "Keep two weekly LinkedIn carousel PDFs in the Smart Queue.",
                "Consistent lift over workspace median across 8 posts.",
                "format:linkedin:carousel_pdf", "LinkedIn Carousel PDF", 8, 120, "high")],
            SuppressedCohortCount: 1, ModelUsed: "claude-test", Status: StrategyReportStatuses.Completed, StatusReason: null, CreatedAt: Now);

        var pdfBytes = WhiteLabelReportPdfRenderer.Render(new WhiteLabelReportInput(
            ReportTitle: "Acme Agency Q4 Social Review",
            BrandDisplayName: "Acme Client Services",
            WindowLabel: "Last 30 days",
            GeneratedAtUtc: Now,
            Tokens: BrandDesignTokens.OperatorDefault,
            Overview: overview,
            Formats: formats,
            Lineage: lineage,
            LatestStrategy: strategy,
            CustomFooter: "Prepared by Acme Digital Agency",
            IncludeLogo: false));

        Assert.NotNull(pdfBytes);
        Assert.True(pdfBytes.Length > 1000);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));

        using var parsed = PdfDocument.Open(pdfBytes);
        Assert.True(parsed.NumberOfPages >= 1);
        var fullText = string.Join("\n", parsed.GetPages().Select(p => p.Text));
        Assert.Contains("Acme Agency Q4 Social Review", fullText);
        Assert.Contains("Prepared by Acme Digital Agency", fullText);
        Assert.Contains("Low sample (N < 5)", fullText);
        Assert.Contains("Prioritize LinkedIn Carousels", fullText);
        Assert.Contains("Small Business Backup Guide", fullText);
    }

    [Fact]
    public async Task RbacAndCrossWorkspaceIsolation_RefusesGuestWritesReviewerDeletesAndOtherWorkspaceReads()
    {
        var otherOwner = Guid.NewGuid();
        var workspaceStore = new InMemoryWorkspaceStore(MakeWorkspace(WorkspaceA, Now), MakeWorkspace(WorkspaceB, Now, otherOwner));
        var memberStore = new InMemoryMemberStore(
            new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, null, Now),
            new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ReviewerUser, WorkspaceRoles.Reviewer, OwnerUser, Now),
            new WorkspaceMember(Guid.NewGuid(), WorkspaceA, GuestUser, WorkspaceRoles.ClientGuest, OwnerUser, Now),
            new WorkspaceMember(Guid.NewGuid(), WorkspaceB, otherOwner, WorkspaceRoles.Owner, null, Now));

        var queueStore = new InMemorySmartQueueStore();
        var queueA = (await queueStore.CreateAsync(WorkspaceA, new CreateSmartQueueCommand(
            "Workspace A Queue", "general", "linkedin", LinkedInAccountId, false, 30, "America/New_York"))).Value!.Queue;

        var queueService = new SmartQueueService(
            queueStore, new InMemoryDraftStore(), new FakeBrandBrainStore(null, []),
            new DraftPosts(new RecordingPostStore(), new StubPublishSchedule(), new RecordingNotifier(), new AccountAds(null!, null!, null!, null!)),
            new RecordingNotifier(), new FixedTimeProvider(Now));

        // 1) client_guest refused on POST /api/publishing/queues
        var guestController = new SmartQueuesController(workspaceStore, queueStore, queueService, new RecordingNotifier(), memberStore);
        SetUser(guestController, GuestUser);
        var guestCreate = await guestController.Create(
            new SmartQueuesController.CreateQueueRequest("Guest Queue", "general", "linkedin", LinkedInAccountId), CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, (guestCreate as ObjectResult)?.StatusCode);

        // 2) reviewer refused on DELETE /api/publishing/queues/{id} (ManageAccounts required)
        var reviewerController = new SmartQueuesController(workspaceStore, queueStore, queueService, new RecordingNotifier(), memberStore);
        SetUser(reviewerController, ReviewerUser);
        var reviewerDelete = await reviewerController.Delete(queueA.Id, CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, (reviewerDelete as ObjectResult)?.StatusCode);

        // 3) Workspace B owner cannot read Workspace A's queue (404)
        var otherController = new SmartQueuesController(workspaceStore, queueStore, queueService, new RecordingNotifier(), memberStore);
        SetUser(otherController, otherOwner);
        var crossGet = await otherController.Get(queueA.Id, CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, (crossGet as ObjectResult)?.StatusCode);

        // 4) client_guest refused on POST /api/publishing/analytics/strategy/generate
        var strategyStore = new InMemoryStrategyStore();
        var strategist = BuildStrategist(strategyStore, MakeWorkspace(WorkspaceA, Now), new FakeLlmClient());
        var strategyController = new PublishingStrategyController(
            workspaceStore, strategyStore, new StubAnalyticsStore(), new FakeBrandBrainStore(null, []), strategist, memberStore);
        SetUser(strategyController, GuestUser);
        var guestGen = await strategyController.GenerateStrategy(new PublishingStrategyController.GenerateStrategyRequest(90), CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, (guestGen as ObjectResult)?.StatusCode);
    }

    // ----- Helpers & In-Memory Test Doubles -----

    private static PerformanceStrategistAgent BuildStrategist(
        IStrategyReportStore store,
        Workspace workspace,
        ISocialModelClient llm,
        IReadOnlyList<BrandPolicyRule>? rules = null)
    {
        var llmOpts = Options.Create(new LlmProvidersOptions { Enabled = true });
        return new PerformanceStrategistAgent(
            store,
            new InMemoryWorkspaceStore(workspace),
            new FakeBrandBrainStore(null, rules ?? []),
            llm,
            llmOpts,
            new RecordingNotifier(),
            NullLogger<PerformanceStrategistAgent>.Instance,
            new FixedTimeProvider(Now));
    }

    private static Workspace MakeWorkspace(Guid id, DateTimeOffset? aiConsent, Guid? ownerId = null) => new(
        id, ownerId ?? OwnerUser, "Test Workspace", 1_000_000, Now, false, null, null, aiConsent);

    private static PublishedPostPerformanceRow MakePerfRow(
        Guid workspaceId, string platform, string postType, DateTimeOffset publishedAt, int reach, int likes) => new(
        Guid.NewGuid(), workspaceId, platform, postType, publishedAt, Guid.NewGuid(), null, null, null, null,
        reach, reach, likes, 0, 0, 0, 10, null, AnalyticsMath.ComputeEngagementRateBps(reach, reach, likes, 0, 0, 0), 0, 0);

    private static AgentRunDraft MakeDraft(Guid workspaceId, string platform, string postType, string reviewState, string bodyText) => new(
        Guid.NewGuid(), workspaceId, null, AgentRunMethods.Repurpose, platform, postType, "Draft Title", bodyText,
        null, null, null, Now, Now, null, null, null, reviewState, null, null, null, null, null, null, null, null, null,
        null, null, null, null, null, null, null, null, null);

    private static void SetUser(ControllerBase controller, Guid userId)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString("D"))], "test")),
            },
        };
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeLlmClient : ISocialModelClient
    {
        private readonly Queue<string> _responses = new();
        public string? Provider => "anthropic";
        public string? Model => "claude-test";
        public int CallCount { get; private set; }
        public void EnqueueJson(string json) => _responses.Enqueue(json);

        public Task<Result<SocialModelAnswer>> AnswerAsync(SocialModelRequest request, CancellationToken ct = default)
        {
            CallCount++;
            using var doc = JsonDocument.Parse(_responses.Dequeue());
            return Task.FromResult(Result<SocialModelAnswer>.Success(new SocialModelAnswer
            {
                Provider = Provider!,
                Model = Model!,
                Answer = doc.RootElement.Clone(),
            }));
        }
    }

    private sealed class InMemoryStrategyStore : IStrategyReportStore
    {
        public List<PublishedPostPerformanceRow> PerformanceRows { get; } = [];
        public List<StrategyReport> Reports { get; } = [];

        public Task<Result<IReadOnlyList<PublishedPostPerformanceRow>>> ListPublishedPerformanceAsync(Guid workspaceId, int? days, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishedPostPerformanceRow>>.Success(
                PerformanceRows.Where(r => r.WorkspaceId == workspaceId).ToList()));

        public Task<Result<StrategyReport>> SaveAsync(Guid workspaceId, SaveStrategyReportCommand command, CancellationToken ct = default)
        {
            var report = new StrategyReport(
                Guid.NewGuid(), workspaceId, command.PeriodStart, command.PeriodEnd,
                command.PrecomputedStatsJson, command.TopLineagesJson, command.Recommendations,
                command.SuppressedCohortCount, command.ModelUsed, command.Status, command.StatusReason, Now);
            Reports.Insert(0, report);
            return Task.FromResult(Result<StrategyReport>.Success(report));
        }

        public Task<Result<StrategyReport>> GetLatestAsync(Guid workspaceId, CancellationToken ct = default)
        {
            var latest = Reports.FirstOrDefault(r => r.WorkspaceId == workspaceId);
            return Task.FromResult(latest is null
                ? Result<StrategyReport>.Failure("Not found.", StoreFailureCodes.NotFound)
                : Result<StrategyReport>.Success(latest));
        }

        public Task<Result<IReadOnlyList<StrategyReport>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<StrategyReport>>.Success(
                Reports.Where(r => r.WorkspaceId == workspaceId).Take(limit).ToList()));
    }

    private sealed class InMemorySmartQueueStore : ISmartQueueStore
    {
        private readonly Dictionary<Guid, SmartQueue> _queues = new();
        private readonly Dictionary<Guid, List<SmartQueueSlot>> _slots = new();
        private readonly Dictionary<Guid, List<SmartQueueItem>> _items = new();
        public Dictionary<Guid, string> RecycledDraftStates { get; } = new();

        public Task<Result<IReadOnlyList<SmartQueueDetail>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<SmartQueueDetail>>.Success(
                _queues.Values.Where(q => q.WorkspaceId == workspaceId)
                    .Select(q => new SmartQueueDetail(q, _slots[q.Id], _items[q.Id])).ToList()));

        public Task<Result<SmartQueueDetail>> GetAsync(Guid workspaceId, Guid queueId, CancellationToken ct = default)
        {
            if (!_queues.TryGetValue(queueId, out var q) || q.WorkspaceId != workspaceId)
                return Task.FromResult(Result<SmartQueueDetail>.Failure("Not found.", StoreFailureCodes.NotFound));
            return Task.FromResult(Result<SmartQueueDetail>.Success(new SmartQueueDetail(q, _slots[queueId], _items[queueId])));
        }

        public Task<Result<SmartQueueDetail>> CreateAsync(Guid workspaceId, CreateSmartQueueCommand command, CancellationToken ct = default)
        {
            var q = new SmartQueue(Guid.NewGuid(), workspaceId, command.Name, command.Category, command.Platform, command.AccountId,
                false, command.EvergreenEnabled, command.MinRecycleDays, command.TimeZone, Now, Now);
            _queues[q.Id] = q;
            _slots[q.Id] = [];
            _items[q.Id] = [];
            return Task.FromResult(Result<SmartQueueDetail>.Success(new SmartQueueDetail(q, [], [])));
        }

        public Task<Result<SmartQueueDetail>> UpdateAsync(Guid workspaceId, Guid queueId, UpdateSmartQueueCommand command, CancellationToken ct = default)
        {
            if (!_queues.TryGetValue(queueId, out var q) || q.WorkspaceId != workspaceId)
                return Task.FromResult(Result<SmartQueueDetail>.Failure("Not found.", StoreFailureCodes.NotFound));
            var updated = q with { Name = command.Name, Category = command.Category, EvergreenEnabled = command.EvergreenEnabled, MinRecycleDays = command.MinRecycleDays, TimeZone = command.TimeZone };
            _queues[queueId] = updated;
            return Task.FromResult(Result<SmartQueueDetail>.Success(new SmartQueueDetail(updated, _slots[queueId], _items[queueId])));
        }

        public Task<Result<SmartQueue>> SetPausedAsync(Guid workspaceId, Guid queueId, SetSmartQueuePausedCommand command, CancellationToken ct = default)
        {
            if (!_queues.TryGetValue(queueId, out var q) || q.WorkspaceId != workspaceId)
                return Task.FromResult(Result<SmartQueue>.Failure("Not found.", StoreFailureCodes.NotFound));
            var updated = q with { IsPaused = command.IsPaused };
            _queues[queueId] = updated;
            return Task.FromResult(Result<SmartQueue>.Success(updated));
        }

        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid queueId, CancellationToken ct = default)
        {
            if (!_queues.TryGetValue(queueId, out var q) || q.WorkspaceId != workspaceId)
                return Task.FromResult(Result<bool>.Failure("Not found.", StoreFailureCodes.NotFound));
            _queues.Remove(queueId);
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<IReadOnlyList<SmartQueueSlot>>> ReplaceSlotsAsync(Guid workspaceId, Guid queueId, ReplaceSmartQueueSlotsCommand command, CancellationToken ct = default)
        {
            var list = command.Slots.Select(s => new SmartQueueSlot(Guid.NewGuid(), workspaceId, queueId, s.DayOfWeek, s.LocalHour, s.LocalMinute, s.IsActive)).ToList();
            _slots[queueId] = list;
            return Task.FromResult(Result<IReadOnlyList<SmartQueueSlot>>.Success(list));
        }

        public Task<Result<SmartQueueItem>> EnqueueItemAsync(Guid workspaceId, Guid queueId, EnqueueSmartQueueItemCommand command, CancellationToken ct = default)
        {
            var item = new SmartQueueItem(Guid.NewGuid(), workspaceId, queueId, command.DraftId, _items[queueId].Count, 0, null, SmartQueueItemStatuses.Queued, Now, Now);
            _items[queueId].Add(item);
            return Task.FromResult(Result<SmartQueueItem>.Success(item));
        }

        public Task<Result<bool>> RemoveItemAsync(Guid workspaceId, Guid queueId, Guid itemId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(_items[queueId].RemoveAll(i => i.Id == itemId) > 0));

        public Task<Result<SmartQueueItem>> MarkItemScheduledAsync(Guid workspaceId, Guid queueId, Guid itemId, MarkSmartQueueItemScheduledCommand command, CancellationToken ct = default)
        {
            var idx = _items[queueId].FindIndex(i => i.Id == itemId);
            var updated = _items[queueId][idx] with { Status = SmartQueueItemStatuses.Scheduled, LastScheduledAt = command.ScheduledFor };
            _items[queueId][idx] = updated;
            return Task.FromResult(Result<SmartQueueItem>.Success(updated));
        }

        public Task<Result<RecycledDraftResult>> RecycleItemToWaitingDraftAsync(Guid workspaceId, RecycleSmartQueueItemCommand command, CancellationToken ct = default)
        {
            var idx = _items[command.QueueId].FindIndex(i => i.Id == command.ItemId);
            var existing = _items[command.QueueId][idx];
            var newDraftId = Guid.NewGuid();
            RecycledDraftStates[newDraftId] = DraftReviewStates.Waiting;
            var updated = existing with
            {
                DraftId = newDraftId,
                RecycleCount = existing.RecycleCount + 1,
                Status = SmartQueueItemStatuses.Queued,
                DraftReviewState = DraftReviewStates.Waiting,
            };
            _items[command.QueueId][idx] = updated;
            return Task.FromResult(Result<RecycledDraftResult>.Success(new RecycledDraftResult(newDraftId, existing.DraftId, updated)));
        }

        public Task<Result<IReadOnlyList<DueEvergreenRecycle>>> ListPendingEvergreenRecyclesAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<DueEvergreenRecycle>>.Success([]));

        public Task<Result<IReadOnlyList<DateTimeOffset>>> ListOccupiedAccountTimesAsync(Guid workspaceId, Guid accountId, DateTimeOffset fromUtc, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<DateTimeOffset>>.Success([]));
    }

    private sealed class InMemoryDraftStore : IAgentRunDraftStore
    {
        public Dictionary<Guid, AgentRunDraft> Drafts { get; } = new();
        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success(Drafts.Values.Where(d => d.WorkspaceId == workspaceId).ToList()));
        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Drafts.TryGetValue(draftId, out var d) && d.WorkspaceId == workspaceId
                ? Result<AgentRunDraft>.Success(d)
                : Result<AgentRunDraft>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class RecordingPostStore : IPostStore
    {
        public List<Post> CreatedPosts { get; } = [];
        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Post>>.Success(CreatedPosts));
        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default)
        {
            var post = new Post(
                Id: Guid.NewGuid(),
                WorkspaceId: workspaceId,
                DraftId: command.DraftId,
                Platform: command.Platform,
                PostType: command.PostType,
                Title: command.Title,
                BodyText: command.BodyText,
                MediaId: command.MediaId,
                CarouselSlides: command.CarouselSlides,
                Hashtags: command.Hashtags,
                Status: PostStatuses.Scheduled,
                ScheduledFor: command.ScheduledFor,
                PublishedAt: null,
                ErrorMessage: null,
                CreatedAt: Now,
                UpdatedAt: Now,
                AccountId: command.AccountId,
                LinkUrl: command.LinkUrl,
                FirstCommentText: command.FirstCommentText,
                UtmParamsJson: command.UtmParamsJson,
                ValidationContentHash: command.ValidationContentHash,
                MediaPreflightJson: command.MediaPreflightJson);
            CreatedPosts.Add(post);
            return Task.FromResult(Result<Post>.Success(post));
        }
        public Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubPublishSchedule : IPublishSchedule
    {
        public bool Sends(string platform, string postType) => true;
        public bool NeedsPreparation(string platform, string postType) => false;
        public void Watch(SenderPost post) { }
        public void Forget(Guid postId) { }
    }

    private sealed class RecordingNotifier : IPublishingNotifier
    {
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct) => Task.CompletedTask;
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class InMemoryWorkspaceStore(params Workspace[] initial) : IWorkspaceStore
    {
        private readonly List<Workspace> _items = [.. initial];
        public void Add(Workspace ws) => _items.Add(ws);
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default)
        {
            var ws = _items.FirstOrDefault(w => w.Id == workspaceId);
            return Task.FromResult(ws is null ? Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound) : Result<Workspace>.Success(ws));
        }
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default)
        {
            var ws = _items.FirstOrDefault(w => w.OwnerUserId == ownerUserId);
            return Task.FromResult(ws is null ? Result<Workspace>.Failure("Not found.", StoreFailureCodes.NotFound) : Result<Workspace>.Success(ws));
        }
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> AcceptAiConsentAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryMemberStore(params WorkspaceMember[] members) : IWorkspaceMemberStore
    {
        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            var m = members.FirstOrDefault(x => x.UserId == userId);
            if (m is null) return Task.FromResult(Result<WorkspaceMembership>.Failure("Not found.", StoreFailureCodes.NotFound));
            return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(
                MakeWorkspace(m.WorkspaceId, Now), m)));
        }
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceMember>>.Success(members.Where(m => m.WorkspaceId == workspaceId).ToList()));
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeBrandBrainStore(BrandProfile? profile, IReadOnlyList<BrandPolicyRule> rules) : IBrandBrainStore
    {
        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(profile is null
                ? Result<BrandProfile>.Failure("Not found.", StoreFailureCodes.NotFound)
                : Result<BrandProfile>.Success(profile));
        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success(rules));
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubAnalyticsStore : IAnalyticsStore
    {
        public Task<Result<IReadOnlyList<MetricSyncSchedule>>> EnqueueCheckpointsAsync(Guid workspaceId, EnqueueMetricCheckpointsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<MetricSyncSchedule>>> ListPendingSchedulesAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<int>> FailStaleSchedulesAsync(FailStaleMetricSyncsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<MetricSyncTarget>> ClaimScheduleAsync(Guid scheduleId, ClaimMetricSyncCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<MetricSyncSchedule>> CompleteScheduleAsync(Guid scheduleId, CompleteMetricSyncCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<PostMetricSnapshot>> RecordSnapshotAsync(Guid workspaceId, RecordPostMetricSnapshotCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AnalyticsOverview>> GetOverviewAsync(Guid workspaceId, int? days, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<FormatAnalyticsReport>> GetFormatsAsync(Guid workspaceId, int? days, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<LineageAnalyticsReport>> GetLineageAsync(Guid workspaceId, int? days, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
