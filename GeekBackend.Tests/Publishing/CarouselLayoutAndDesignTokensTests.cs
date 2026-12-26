using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Publishing;

public sealed class CarouselLayoutAndDesignTokensTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Guid UserId = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid WorkspaceId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid DraftId = Guid.Parse("cccccccc-cccc-cccc-cccc-cccccccccccc");

    private static string ContractPath() => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "contracts", "carousel-layout", "v1.json"));

    private static CarouselBlueprint SampleSixSlideBlueprint(string aspectRatio = CarouselAspectRatios.FourByFive) => new(
        Title: "Three billing checks for small businesses",
        AspectRatio: aspectRatio,
        Slides:
        [
            new(
                LayoutType: CarouselLayoutTypes.Cover,
                Headline: "Stop chasing unpaid invoices every Friday",
                Body: "Three workflow checks that keep receivables on time.",
                AltText: "Cover slide: Stop chasing unpaid invoices every Friday."),
            new(
                LayoutType: CarouselLayoutTypes.StatCallout,
                Headline: "Invoice handling time",
                StatValue: "75% faster",
                StatLabel: "Average approval turnaround after matching purchase orders",
                Body: "Measured across recurring monthly invoices.",
                AltText: "Stat slide highlighting 75 percent faster invoice approvals."),
            new(
                LayoutType: CarouselLayoutTypes.Comparison,
                Headline: "Manual inbox vs automated review",
                ComparisonLeftLabel: "Manual",
                ComparisonRightLabel: "Automated",
                ComparisonRows:
                [
                    new("Typed by hand", "Matched to PO automatically"),
                    new("Missed duplicates", "Flagged before payment"),
                ],
                AltText: "Comparison table contrasting manual billing with automated review."),
            new(
                LayoutType: CarouselLayoutTypes.BulletList,
                Headline: "Four steps to roll it out",
                Bullets:
                [
                    "Connect your invoice intake inbox",
                    "Match vendor totals against purchase orders",
                    "Route exceptions to an approver",
                    "Schedule weekly batch reviews",
                ],
                AltText: "Bullet list of four rollout steps."),
            new(
                LayoutType: CarouselLayoutTypes.Quote,
                Headline: "Operations lead note",
                QuoteText: "We caught two duplicate vendor bills in the first week without adding headcount.",
                QuoteAttribution: "Operations Director, Midwest Plumbing Co.",
                AltText: "Customer quote from Operations Director at Midwest Plumbing Co."),
            new(
                LayoutType: CarouselLayoutTypes.Cta,
                Headline: "Get Your Free AI Assessment",
                Body: "Review your billing workflow at geekatyourspot.com.",
                CtaLabel: "Visit geekatyourspot.com",
                AltText: "Call to action slide for Geek @ Your Spot free AI assessment."),
        ],
        FooterBrandName: "Geek @ Your Spot");

    [Fact]
    public void Carousel_layout_v1_contract_golden_cases_match_csharp_validators()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(ContractPath()));
        var root = doc.RootElement;

        Assert.Equal("carousel-layout.v1", root.GetProperty("schemaVersion").GetString());
        Assert.Equal(CarouselLayoutTypes.All, root.GetProperty("layoutTypes").EnumerateArray().Select(e => e.GetString()!).ToList());
        Assert.Equal(CarouselAspectRatios.All, root.GetProperty("aspectRatios").EnumerateArray().Select(e => e.GetString()!).ToList());
        Assert.Equal(CarouselLogoPlacements.All, root.GetProperty("logoPlacements").EnumerateArray().Select(e => e.GetString()!).ToList());

        foreach (var c in root.GetProperty("contrastCases").EnumerateArray())
        {
            var fg = c.GetProperty("foreground").GetString()!;
            var bg = c.GetProperty("background").GetString()!;
            var minExpected = c.GetProperty("minExpectedRatio").GetDouble();
            var ratio = WcagContrast.ContrastRatio(fg, bg);
            Assert.True(ratio >= minExpected, $"{c.GetProperty("id").GetString()}: expected >= {minExpected}, got {ratio:0.00}");
            Assert.Equal(c.GetProperty("passesBodyAA").GetBoolean(), WcagContrast.MeetsBodyAA(ratio));
            Assert.Equal(c.GetProperty("passesHeadlineAA").GetBoolean(), WcagContrast.MeetsHeadlineAA(ratio));
        }

        foreach (var c in root.GetProperty("slideCases").EnumerateArray())
        {
            var id = c.GetProperty("id").GetString()!;
            var slide = c.GetProperty("slide").Deserialize<CarouselBlueprintSlide>(Web)!;
            var expected = c.GetProperty("expectedCodes").EnumerateArray().Select(e => e.GetString()!).OrderBy(x => x).ToList();
            var actual = CarouselBlueprintLimits.ValidateSlide(slide, 0).Select(v => v.Code).Distinct().OrderBy(x => x).ToList();
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void BrandBrainLimits_accepts_aa_design_tokens_and_rejects_low_contrast_or_invalid_values()
    {
        var validCommand = new UpsertBrandProfileCommand(
            DisplayName: "Geek @ Your Spot",
            CanonicalBrandName: "Geek @ Your Spot",
            BrandDesignTokensJson: BrandDesignTokens.OperatorDefault.ToJsonElement());
        Assert.Null(BrandBrainLimits.ProfileProblem(validCommand));

        var lowContrastTokens = BrandDesignTokens.OperatorDefault with { TextHex = "#B0B7C3", BackgroundHex = "#FFFFFF" };
        var lowContrastProblem = BrandBrainLimits.ProfileProblem(validCommand with { BrandDesignTokensJson = lowContrastTokens.ToJsonElement() });
        Assert.NotNull(lowContrastProblem);
        Assert.Contains("WCAG AA", lowContrastProblem, StringComparison.Ordinal);

        var badHexTokens = BrandDesignTokens.OperatorDefault with { PrimaryHex = "navy" };
        var badHexProblem = BrandBrainLimits.ProfileProblem(validCommand with { BrandDesignTokensJson = badHexTokens.ToJsonElement() });
        Assert.NotNull(badHexProblem);
        Assert.Contains("hex", badHexProblem, StringComparison.OrdinalIgnoreCase);

        var badAspectTokens = BrandDesignTokens.OperatorDefault with { DefaultCarouselAspectRatio = "16:9" };
        var badAspectProblem = BrandBrainLimits.ProfileProblem(validCommand with { BrandDesignTokensJson = badAspectTokens.ToJsonElement() });
        Assert.NotNull(badAspectProblem);
        Assert.Contains("defaultCarouselAspectRatio", badAspectProblem, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(CarouselAspectRatios.FourByFive)]
    [InlineData(CarouselAspectRatios.Square)]
    public void UnifiedCarouselRenderer_renders_linkedin_pdf_and_instagram_jpegs_with_preflight(string aspectRatio)
    {
        var renderer = new UnifiedCarouselRenderer(clock: new FakeTimeProvider(new DateTimeOffset(2026, 12, 11, 15, 0, 0, TimeSpan.Zero)));
        var blueprint = SampleSixSlideBlueprint(aspectRatio);

        var pdfResult = renderer.RenderAndValidate(
            blueprint,
            PostPlatforms.LinkedIn,
            PostTypes.CarouselPdf,
            BrandDesignTokens.OperatorDefault,
            canonicalBrandName: "Geek @ Your Spot");

        Assert.True(pdfResult.Preflight.Passed, string.Join("; ", pdfResult.Preflight.Violations.Select(v => v.Message)));
        Assert.Equal("linkedin_pdf", pdfResult.Preflight.Format);
        Assert.Equal(aspectRatio, pdfResult.Preflight.AspectRatio);
        Assert.Equal(6, pdfResult.Preflight.SlideCount);
        Assert.True(pdfResult.Preflight.ZeroOverflow);
        Assert.True(pdfResult.Preflight.BodyContrastRatio >= WcagContrast.BodyMinimumRatio);
        Assert.True(pdfResult.Preflight.HeadlineContrastRatio >= WcagContrast.HeadlineMinimumRatio);
        Assert.NotNull(pdfResult.PdfBytes);
        Assert.True(pdfResult.PdfBytes!.Length > 1000);
        Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(pdfResult.PdfBytes, 0, 5));

        var igResult = renderer.RenderAndValidate(
            blueprint,
            PostPlatforms.Instagram,
            PostTypes.CarouselImages,
            BrandDesignTokens.OperatorDefault,
            canonicalBrandName: "Geek @ Your Spot");

        Assert.True(igResult.Preflight.Passed, string.Join("; ", igResult.Preflight.Violations.Select(v => v.Message)));
        Assert.Equal("instagram_jpeg", igResult.Preflight.Format);
        Assert.Equal(6, igResult.Preflight.SlideCount);
        Assert.NotNull(igResult.JpegSlides);
        Assert.Equal(6, igResult.JpegSlides!.Count);
        foreach (var slideBytes in igResult.JpegSlides)
        {
            Assert.True(slideBytes.Length > 500 && slideBytes.Length <= CarouselBlueprintLimits.InstagramMaxSlideBytes);
            Assert.Equal(0xFF, slideBytes[0]);
            Assert.Equal(0xD8, slideBytes[1]);
        }
    }

    [Fact]
    public void UnifiedCarouselRenderer_fails_closed_on_em_dash_and_low_contrast()
    {
        var renderer = new UnifiedCarouselRenderer();
        var badDashSlide = new CarouselBlueprintSlide(
            LayoutType: CarouselLayoutTypes.Cover,
            Headline: "Stop billing \u2014 today",
            Body: "Short line.",
            AltText: "Cover slide.");
        var badBlueprint = SampleSixSlideBlueprint() with { Slides = [badDashSlide, .. SampleSixSlideBlueprint().Slides.Skip(1)] };

        var dashResult = renderer.RenderAndValidate(badBlueprint, PostPlatforms.LinkedIn, PostTypes.CarouselPdf, BrandDesignTokens.OperatorDefault);
        Assert.False(dashResult.Preflight.Passed);
        Assert.Null(dashResult.PdfBytes);
        Assert.Contains(dashResult.Preflight.Violations, v => v.SlideIndex == 0 && v.Code == CarouselViolationCodes.CopyGuardrailViolation);

        var lowContrastTokens = BrandDesignTokens.OperatorDefault with { TextHex = "#D1D5DB", BackgroundHex = "#FFFFFF" };
        var contrastResult = renderer.RenderAndValidate(SampleSixSlideBlueprint(), PostPlatforms.LinkedIn, PostTypes.CarouselPdf, lowContrastTokens);
        Assert.False(contrastResult.Preflight.Passed);
        Assert.Null(contrastResult.PdfBytes);
        Assert.Contains(contrastResult.Preflight.Violations, v => v.Code == CarouselViolationCodes.ContrastBodyBelowAA);
    }

    [Fact]
    public void ChannelQaJudge_enforces_structured_carousel_blueprint_limits()
    {
        var judge = new ChannelQaJudge(new NoOverflowFitter());
        var badCarousel = new CarouselOutput("Deck",
        [
            new("Slide 1 headline that is deliberately way longer than fifty five characters total", "Body.", CarouselLayoutTypes.Cover, ""),
            new("Slide 2", "Body.", CarouselLayoutTypes.Quote, "Quote alt text."),
            new("Slide 3", "Body.", CarouselLayoutTypes.BulletList, "Bullets alt text."),
            new("Slide 4", "Body.", CarouselLayoutTypes.StatCallout, "Stat alt text.", StatValue: "10x", StatLabel: "Faster"),
            new("Slide 5", "Body.", CarouselLayoutTypes.BulletList, "Bullets alt text 2.", Bullets: ["One"]),
            new("Slide 6", "Body.", CarouselLayoutTypes.Cta, "CTA alt text."),
        ]);
        var input = new JudgeInput(
            SourceType: AgentRunSourceTypes.Text,
            RagOwnerWorkspace: false,
            Brief: new ContentBrief("Angle", "Audience", ["Point"], [], []),
            SourceText: "Source text with 10x.",
            OperatorsWords: null,
            VerifiedCitationIds: new HashSet<string>(),
            ActiveCtaIds: [],
            Article: null,
            Pieces: RunPieces.Fixed(AgentRunSourceTypes.Text),
            Carousels: [badCarousel]);

        var report = judge.Judge(input);
        Assert.False(report.Passed);
        Assert.Contains(report.Violations, v => v.Agent == ChannelQaJudge.AgentCarousel && v.Rule == "headline_too_long");
        Assert.Contains(report.Violations, v => v.Agent == ChannelQaJudge.AgentCarousel && v.Rule == "alt_text_required");
        Assert.Contains(report.Violations, v => v.Agent == ChannelQaJudge.AgentCarousel && v.Rule == "quote_attribution_required");
    }

    [Fact]
    public async Task EditCarousel_renders_stages_invalidates_approval_cancels_post_and_pushes_signalr()
    {
        var removedPostId = Guid.NewGuid();
        var oldMediaId = Guid.NewGuid();
        var workspace = new Workspace(WorkspaceId, UserId, "Geek @ Your Spot", 1024L * 1024 * 1024, DateTimeOffset.UtcNow, Demo: false);
        var existingDraft = new AgentRunDraft(
            Id: DraftId,
            WorkspaceId: WorkspaceId,
            RunId: null,
            Method: AgentRunDraftMethods.Repurpose,
            Platform: PostPlatforms.LinkedIn,
            PostType: PostTypes.CarouselPdf,
            Title: "Old title",
            BodyText: "Old caption.",
            MediaId: oldMediaId,
            CarouselSlides: null,
            Hashtags: null,
            CreatedAt: DateTimeOffset.UtcNow.AddHours(-2),
            UpdatedAt: DateTimeOffset.UtcNow.AddHours(-1),
            ReviewState: DraftReviewStates.Approved);

        var draftStore = new StubDraftStore(existingDraft, removedPostId);
        var notifier = new RecordingAgentRunNotifier();
        var postNotifier = new RecordingPublishingNotifier();
        var schedule = new RecordingSchedule();
        var staging = new RecordingStaging();
        var mediaSettings = ConfiguredMediaSettings();
        var drawnMedia = new DrawnMedia(
            new StubStagedMediaStore(),
            new StubWorkspaceStore(workspace),
            new StubVpsMediaClient(),
            mediaSettings,
            NullLogger<DrawnMedia>.Instance);
        var renderer = new UnifiedCarouselRenderer(drawnMedia);

        var controller = new MultiAgentRunsController(
            workspaces: new StubWorkspaceStore(workspace),
            runs: null!,
            steps: null!,
            drafts: draftStore,
            ctas: null!,
            starter: null!,
            carouselPdfs: new CarouselPdfs(drawnMedia, Options.Create(new CompanyProfileOptions()), NullLogger<CarouselPdfs>.Instance),
            drawnMedia: drawnMedia,
            notifier: notifier,
            staging: staging,
            approvedDrafts: null!,
            members: null,
            validator: new DraftCopyValidator(),
            publishSchedule: schedule,
            postNotifier: postNotifier,
            carouselRenderer: renderer);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", UserId.ToString("D"))], "test")),
            },
        };

        var request = new MultiAgentRunsController.CarouselEditRequest(
            Title: "Three billing checks for small businesses",
            BodyText: "Three practical billing checks for small businesses from Geek @ Your Spot.",
            Blueprint: SampleSixSlideBlueprint());

        var result = await controller.EditCarousel(DraftId, request, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        var view = Assert.IsType<MultiAgentRunsController.CarouselEditView>(ok.Value);

        Assert.True(view.Preflight.Passed);
        Assert.Equal(DraftReviewStates.Waiting, view.Draft.ReviewState);
        Assert.NotNull(view.Draft.MediaId);
        Assert.NotEqual(oldMediaId, view.Draft.MediaId);
        Assert.NotNull(view.Draft.CarouselSpecJson);
        Assert.NotNull(view.Draft.RenderPreflightJson);
        Assert.NotNull(view.Draft.ValidationContentHash);
        Assert.Equal([removedPostId], schedule.Forgotten);
        Assert.Equal([removedPostId], postNotifier.Removed);
        Assert.Contains(DraftId, notifier.UpdatedDrafts);
        Assert.Contains(view.Draft.MediaId!.Value, notifier.MadeMedia);
        Assert.Contains(oldMediaId, staging.Cleared);

        // Em dash in caption is refused 400 and does not touch draft or staging.
        var badResult = await controller.EditCarousel(
            DraftId,
            request with { BodyText = "Em dash \u2014 fails closed." },
            CancellationToken.None);
        var bad = Assert.IsType<BadRequestObjectResult>(badResult);
        Assert.Equal(StatusCodes.Status400BadRequest, bad.StatusCode);
    }

    private static RepurposingMediaSettings ConfiguredMediaSettings()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [RepurposingMediaSettings.UrlVariable] = "https://media.geekatyourspot.com",
            [RepurposingMediaSettings.ApiKeyVariable] = "test-key",
            [RepurposingMediaSettings.SigningKeyVariable] = Convert.ToBase64String(ecdsa.ExportPkcs8PrivateKey()),
        };
        return RepurposingMediaSettings.From(name => env.TryGetValue(name, out var v) ? v : null, () => [RepurposingMediaSettings.Caller]);
    }

    private sealed class NoOverflowFitter : ICarouselFitter
    {
        public IReadOnlyList<int> SlidesUnderLegibleSize(CarouselOutput carousel) => [];
    }

    private sealed class StubWorkspaceStore(Workspace workspace) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(workspace));
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(workspace));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubDraftStore(AgentRunDraft draft, Guid removedPostId) : IAgentRunDraftStore
    {
        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success([draft]));

        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Result<AgentRunDraft>.Success(draft));

        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<EditedDraft>> UpdateWithAuditAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default)
        {
            var updated = draft with
            {
                Title = command.Title,
                BodyText = command.BodyText,
                CarouselSlides = command.CarouselSlides,
                MediaId = command.PdfMediaId ?? draft.MediaId,
                ReviewState = DraftReviewStates.Waiting,
                ValidationReport = command.ValidationReport,
                ValidationContentHash = command.ValidationContentHash,
                CarouselSpecJson = command.CarouselSpecJson,
                RenderPreflightJson = command.RenderPreflightJson,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            return Task.FromResult(Result<EditedDraft>.Success(new EditedDraft(updated, null, removedPostId, [removedPostId])));
        }

        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class StubStagedMediaStore : IStagedMediaStore
    {
        public Task<Result<StagedMedia>> GetAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> RecordUploadAsync(Guid workspaceId, RecordUploadCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<StagedMedia>>> RecordMadeAsync(Guid workspaceId, RecordMadeMediaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> RecordDrawnAsync(Guid workspaceId, RecordDrawnMediaCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<StagedMedia>.Success(new StagedMedia(command.MediaId, workspaceId, command.Kind, MediaOrigins.Ai, command.RunId, command.Name, command.ContentType, DateTimeOffset.UtcNow, null, null, null, null)));
        public Task<Result<StagedMedia>> DiscardDrawnAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
            Task.FromResult(Result<StagedMedia>.Failure("gone", StoreFailureCodes.NotFound));
        public Task<Result<StagedMedia>> MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> RenameAsync(Guid workspaceId, Guid mediaId, RenameMediaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> MarkStagingDeletedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<StagedMedia>>> ListUnsavedAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<StagedMedia>>> ListSavedOnStagingAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubVpsMediaClient : IVpsMediaClient
    {
        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => Task.FromResult(Result<bool>.Success(true));
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) =>
            Task.FromResult(Result<bool>.Success(true));
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class RecordingAgentRunNotifier : IAgentRunNotifier
    {
        public List<Guid> UpdatedDrafts { get; } = [];
        public List<Guid> MadeMedia { get; } = [];
        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string step, long? seq = null, CancellationToken ct = default) => Task.CompletedTask;
        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) { UpdatedDrafts.Add(draftId); return Task.CompletedTask; }
        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) => Task.CompletedTask;
        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct = default) { MadeMedia.Add(mediaId); return Task.CompletedTask; }
        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class RecordingPublishingNotifier : IPublishingNotifier
    {
        public List<Guid> Removed { get; } = [];
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct = default) => Task.CompletedTask;
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) { Removed.Add(postId); return Task.CompletedTask; }
    }

    private sealed class RecordingSchedule : IPublishSchedule
    {
        public List<Guid> Forgotten { get; } = [];
        public bool Sends(string accountPlatform, string postType) => true;
        public bool NeedsPreparation(string accountPlatform, string postType) => false;
        public void Watch(SenderPost post) { }
        public void Forget(Guid postId) => Forgotten.Add(postId);
    }

    private sealed class RecordingStaging : IMediaStaging
    {
        public List<Guid> Cleared { get; } = [];
        public Task<MediaStagingOutcome> ClearIfDoneAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
        {
            Cleared.Add(mediaId);
            return Task.FromResult(MediaStagingOutcome.Deleted);
        }
        public Task ClearIfDoneAsync(Guid workspaceId, IEnumerable<Guid?> mediaIds, CancellationToken ct = default) { foreach (var id in mediaIds.OfType<Guid>()) Cleared.Add(id); return Task.CompletedTask; }
    }
}
