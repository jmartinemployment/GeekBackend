using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using SocialFailureCodes = GeekApplication.Models.Social.SocialFailureCodes;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Starting a run: every check that can be made before a row exists is made, and a refused run writes nothing and wakes nothing.
/// RAG is the owner's alone; a video must be one of the workspace's own uploads on the media server; a page must be the project's own
/// long-form page and have a published address in the crawl. What the run makes and where it goes (counts and places) is checked whole,
/// each refusal naming its field; the page the short pieces link to must be the project's own published long-form page; graphics need an
/// image provider and a mark; and the ads' CTA must be one of the workspace's active CTAs.
/// </summary>
public class RepurposeWorkflowStarterTests
{
    private static readonly Guid Jeff = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("22222222-0000-0000-0000-000000000002");
    private static readonly Guid Workspace = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid Project = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");
    private static readonly Guid Page = Guid.Parse("cccccccc-0000-0000-0000-00000000000c");
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);
    private static readonly Guid AdsCta = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000c1");
    private static readonly Guid PausedCta = Guid.Parse("eeeeeeee-0000-0000-0000-0000000000c2");

    /// <summary>What most runs here ask for: one text post, on LinkedIn.</summary>
    private static readonly IReadOnlyDictionary<string, int> OneTextPost = new Dictionary<string, int> { [AgentRunPieceKinds.TextPost] = 1 };
    private static readonly IReadOnlyList<string> ToLinkedIn = [AgentRunPlaces.LinkedIn];

    /// <summary>The workspace's CTA library: one active CTA for the ads and one paused; or the failure given for every read.</summary>
    private sealed class Library : ICtaStore
    {
        public int Reads { get; private set; }
        public string? Failure { get; set; }

        public Task<Result<Cta>> GetAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default)
        {
            Reads++;
            if (Failure is { } code) return Task.FromResult(Result<Cta>.Failure("GeekRepository did not answer.", code));
            return Task.FromResult(workspaceId == Workspace && (ctaId == AdsCta || ctaId == PausedCta)
                ? Result<Cta>.Success(new Cta(ctaId, workspaceId, ctaId == AdsCta ? "Book a review" : "Spring offer", "Offer a review.", "https://site.test/review",
                    ctaId == AdsCta, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow))
                : Result<Cta>.Failure("No CTA has that id.", StoreFailureCodes.NotFound));
        }

        public Task<Result<IReadOnlyList<Cta>>> ListAsync(Guid workspaceId, bool activeOnly, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Cta>> CreateAsync(Guid workspaceId, SaveCtaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Cta>> UpdateAsync(Guid workspaceId, Guid ctaId, SaveCtaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class RecordingWorkflows : IAgentRunStore
    {
        public List<CreateAgentRunCommand> Created { get; } = new();

        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default)
        {
            Created.Add(command);
            return Task.FromResult(Result<AgentRun>.Success(new AgentRun(
                Guid.NewGuid(), workspaceId, command.Method, command.SourceType, command.RagProjectId, command.RagAngle, command.RagPageId, command.SourceMediaId,
                command.SourceText, command.SourceTitle, AgentRunStatuses.Queued, AgentRunSteps.IngestionAgent,
                null, null, null, null, [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null, command.Pieces)));
        }

        public Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Jeff owns <see cref="Project"/>, whose Content Creator brief is <see cref="Brief"/> (finished unless a test says otherwise); nobody owns anything else.</summary>
    private sealed class OwnProjects : IGccOwnProjectRepository
    {
        public int Reads { get; private set; }
        public string? Brief { get; set; } = ProjectBriefTests.Finished;

        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GccOwnProjectDto>>([]);

        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult(projectId == Project && viewer.UserId == Jeff
                ? new GccProjectDto(Project, Guid.NewGuid(), "Geek", null, null, "active", "https://www.geekatyourspot.com", Guid.NewGuid(), null,
                    [], [], DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, BriefJson: Brief)
                : null);
        }
    }

    private sealed class Addresses(string? address) : IContentPageAddress
    {
        public int Asked { get; private set; }

        public Task<Result<string?>> OfAsync(GccViewer viewer, Guid projectId, Guid pageId, CancellationToken ct)
        {
            Asked++;
            return Task.FromResult(Result<string?>.Success(address));
        }
    }

    private sealed class RecordingNotifier : IAgentRunNotifier
    {
        public int Sent { get; private set; }
        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepLogSeq, CancellationToken ct) { Sent++; return Task.CompletedTask; }
        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;
        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct) => throw new NotSupportedException();
        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => throw new NotSupportedException();
        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Content Creator's project-artifact list, answered with the page given; a 500 when <paramref name="fail"/>.</summary>
    private sealed class ArtifactHandler(GccArtifactDto? page, bool fail = false) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(fail
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(page is null ? [] : new[] { page }, WebJson), Encoding.UTF8, "application/json"),
                });
    }

    private static GccArtifactDto PageOf(Guid projectId, string type = "pillar", Guid? parent = null) =>
        new(Page, Guid.NewGuid(), projectId, parent, type, "Cloud costs for accountants", "ready", DateTime.UtcNow, DateTime.UtcNow);

    /// <summary>The media server's list of the workspace's files, or the failure given.</summary>
    private sealed class Uploads(IReadOnlyList<MediaItem> media, string? failure = null) : IVpsMediaClient
    {
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) =>
            Task.FromResult(failure is null
                ? Result<WorkspaceMedia>.Success(new WorkspaceMedia(media, media.Sum(m => m.Bytes)))
                : Result<WorkspaceMedia>.Failure("The media server could not be reached just now. Nothing was changed.", failure));

        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
    }

    private static readonly Guid Upload = Guid.Parse("dddddddd-0000-0000-0000-00000000000d");
    private static readonly Guid Clip = Guid.Parse("dddddddd-0000-0000-0000-0000000000c1");
    private static readonly Guid AnAd = Guid.Parse("dddddddd-0000-0000-0000-0000000000a1");
    private static readonly Guid ADeck = Guid.Parse("dddddddd-0000-0000-0000-0000000000a2");
    private static readonly Guid Unrecorded = Guid.Parse("dddddddd-0000-0000-0000-0000000000a3");

    private static IReadOnlyList<MediaItem> TheUploads() =>
    [
        new(Upload, MediaKinds.Source, "video/mp4", 1_000, "Close faster talk.mp4", DateTimeOffset.UtcNow),
        new(Clip, MediaKinds.Derived, "video/mp4", 100, "Close faster talk.mp4 (clip 1)", DateTimeOffset.UtcNow),
        new(AnAd, MediaKinds.Source, "image/png", 100, "Spring ad.png", DateTimeOffset.UtcNow),
        new(ADeck, MediaKinds.Source, "application/pdf", 100, "Close faster.pdf", DateTimeOffset.UtcNow),
        new(Unrecorded, MediaKinds.Source, "video/mp4", 100, "Old talk.mp4", DateTimeOffset.UtcNow),
    ];

    /// <summary>The Media Library's records of the uploads: the talk a video, the ad an image, the deck a PDF; the old talk has none.</summary>
    private static StagedFiles TheRecords()
    {
        var files = new StagedFiles();
        files.Put(StagedFiles.File(Workspace, Upload, name: "Close faster talk.mp4"));
        files.Put(StagedFiles.File(Workspace, AnAd, MediaFileKinds.Image, name: "Spring ad.png", contentType: "image/png"));
        files.Put(StagedFiles.File(Workspace, ADeck, MediaFileKinds.Pdf, name: "Close faster.pdf", contentType: "application/pdf"));
        return files;
    }

    private sealed record Harness(
        RepurposeWorkflowStarter Starter, RecordingWorkflows Workflows, OwnProjects Projects, Addresses Addresses, RepurposeWorkQueue Queue, RecordingNotifier Notifier,
        StagedFiles Records, Library Ctas);

    private static Harness Build(
        Guid? ragOwner = null, GccArtifactDto? page = null, string? address = "https://www.geekatyourspot.com/cloud-costs", bool storeFails = false,
        string? agentProvider = "OpenAi", string? mediaFailure = null, bool mediaServer = true, bool imageProvider = true, bool whiteLogo = true,
        GeekAPI.Services.Social.Content.SitePages? sitePages = null)
    {
        var ctas = new Library();
        var records = TheRecords();
        var workflows = new RecordingWorkflows();
        var projects = new OwnProjects();
        var addresses = new Addresses(address);
        var queue = new RepurposeWorkQueue();
        var notifier = new RecordingNotifier();
        var rag = RagAccessKit.Of(ragOwner, isOperator: ragOwner is not null);
        var gcc = new HttpGccRepository(new HttpClient(new ArtifactHandler(page, storeFails)) { BaseAddress = new Uri("http://geek-repository.test/") },
            NullLogger<HttpGccRepository>.Instance);
        var agents = GeekAPI.Services.ContentCreator.MultiAgent.Agents.RepurposingAgentSettings.From(_ => agentProvider);
        var starter = new RepurposeWorkflowStarter(
            workflows, rag, whiteLogo ? ChosenLogos.WhiteOn(new StagingServer()) : new ChosenLogos(), agents, projects, gcc, addresses, new Uploads(TheUploads(), mediaFailure), records, ctas, MediaServer(mediaServer),
            imageProvider ? GraphicsKit.OpenAi() : GraphicsKit.NoProvider(), queue, notifier, NullLogger<RepurposeWorkflowStarter>.Instance, sitePages);
        return new Harness(starter, workflows, projects, addresses, queue, notifier, records, ctas);
    }

    private static readonly ECDsa MediaSigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    /// <summary>The media server's three settings, all set; or none, a GeekAPI with no media server.</summary>
    private static RepurposingMediaSettings MediaServer(bool setUp) => setUp
        ? RepurposingMediaSettings.From(
            name => name switch
            {
                RepurposingMediaSettings.UrlVariable => "https://media.site.test",
                RepurposingMediaSettings.ApiKeyVariable => "media-key",
                RepurposingMediaSettings.SigningKeyVariable => Convert.ToBase64String(MediaSigningKey.ExportPkcs8PrivateKey()),
                _ => null,
            },
            () => [RepurposingMediaSettings.Caller])
        : RepurposingMediaSettings.From(_ => null, () => []);

    private static StartRepurposeRequest Rag(Guid? page = null) =>
        new(AgentRunSourceTypes.RagProject, Project, "For accountants", page, null, null, null, OneTextPost, ToLinkedIn);

    [Fact]
    public async Task A_run_from_a_page_of_the_site_keeps_its_text_and_title_and_links_its_short_pieces_to_it()
    {
        var h = Build(ragOwner: Jeff, sitePages: GeekBackend.Tests.Social.SitePagesTests.Over(user: Jeff, project: Project));
        var request = Rag() with { SiteRunId = GeekBackend.Tests.Social.SitePagesTests.ThisMorning, SitePageId = GeekBackend.Tests.Social.SitePagesTests.AdSpend };

        var started = await h.Starter.StartAsync(Workspace, Jeff, demo: false, request, default);

        Assert.True(started.IsSuccess, started.Error);
        var created = Assert.Single(h.Workflows.Created);
        Assert.Equal(("Ad spend goes where the leads are.", "Ad Spend Optimization", (Guid?)null), (created.SourceText, created.SourceTitle, created.RagPageId));
        Assert.Equal("https://geekatyourspot.com/use-cases/ad-spend-optimization", created.Pieces!.Value.GetProperty("linkUrl").GetString());
        // The worker reads the link back from the kept pieces: the batch's short pieces link to the page.
        Assert.Equal("https://geekatyourspot.com/use-cases/ad-spend-optimization", RunPieces.Of(started.Value!).LinkUrl);
    }

    [Fact]
    public async Task A_page_of_the_site_with_a_content_creator_page_or_a_link_page_or_on_a_text_run_is_refused()
    {
        var h = Build(ragOwner: Jeff, sitePages: GeekBackend.Tests.Social.SitePagesTests.Over(user: Jeff, project: Project));
        var site = (Guid?)GeekBackend.Tests.Social.SitePagesTests.AdSpend;
        var crawl = (Guid?)GeekBackend.Tests.Social.SitePagesTests.ThisMorning;

        Assert.Equal(StoreFailureCodes.InvalidRequest, (await h.Starter.StartAsync(Workspace, Jeff, false, Rag(Guid.NewGuid()) with { SiteRunId = crawl, SitePageId = site }, default)).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await h.Starter.StartAsync(Workspace, Jeff, false, Rag() with { SitePageId = site }, default)).ErrorCode);
        Assert.Equal(StoreFailureCodes.InvalidRequest, (await h.Starter.StartAsync(Workspace, Jeff, false,
            new StartRepurposeRequest(AgentRunSourceTypes.Text, null, null, null, null, "Some text.", null, OneTextPost, ToLinkedIn, SiteRunId: crawl, SitePageId: site), default)).ErrorCode);
        AssertNothingStarted(h);
    }

    private static void AssertNothingStarted(Harness h)
    {
        Assert.Empty(h.Workflows.Created);
        Assert.False(h.Queue.Reader.TryRead(out _));
        Assert.Equal(0, h.Notifier.Sent);
    }

    [Fact]
    public async Task A_text_run_is_stored_the_worker_is_woken_and_the_app_is_told()
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Workspace, Other, false, new StartRepurposeRequest(AgentRunSourceTypes.Text, null, null, null, null, "A post I wrote.", "Mine", OneTextPost, ToLinkedIn), default);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Single(h.Workflows.Created);
        Assert.True(h.Queue.Reader.TryRead(out var woken));
        Assert.Equal(result.Value!.Id, woken);
        Assert.Equal(1, h.Notifier.Sent);
        Assert.Equal(0, h.Projects.Reads);
    }

    [Fact]
    public async Task With_no_agent_provider_no_run_is_started()
    {
        var h = Build(agentProvider: null);

        var result = await h.Starter.StartAsync(Workspace, Other, false, new StartRepurposeRequest(AgentRunSourceTypes.Text, null, null, null, null, "A post.", null, OneTextPost, ToLinkedIn), default);

        Assert.Equal(StoreFailureCodes.NotConfigured, result.ErrorCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, GeekAPI.Controllers.Workspaces.StoreAnswers.StatusFor(result.ErrorCode));
        AssertNothingStarted(h);
    }

    /// <summary>
    /// Every run ends by putting its carousel's PDF on the media server. Without one, a run would spend every agent's work and fail at its
    /// last step with no drafts, so none is started: text, a project or a video, each is refused before anything is written.
    /// </summary>
    [Fact]
    public async Task With_no_media_server_no_run_is_started()
    {
        StartRepurposeRequest[] requests =
        [
            new(AgentRunSourceTypes.Text, null, null, null, null, "A post I wrote.", "Mine", OneTextPost, ToLinkedIn),
            Rag(),
            Video(Upload),
        ];
        foreach (var request in requests)
        {
            var h = Build(ragOwner: Jeff, mediaServer: false);

            var result = await h.Starter.StartAsync(Workspace, Jeff, false, request, default);

            Assert.Equal(StoreFailureCodes.NotConfigured, result.ErrorCode);
            Assert.Equal(RepurposingMediaSettings.Unconfigured, result.Error);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable, GeekAPI.Controllers.Workspaces.StoreAnswers.StatusFor(result.ErrorCode));
            AssertNothingStarted(h);
            Assert.Equal(0, h.Projects.Reads);
        }
    }

    private static StartRepurposeRequest Video(Guid? media, string? title = null) =>
        new(AgentRunSourceTypes.Video, null, null, null, media, null, title, OneTextPost, ToLinkedIn);

    [Fact]
    public async Task A_video_run_of_one_of_the_workspaces_uploads_is_started_and_named_by_the_file_when_untitled()
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Workspace, Other, false, Video(Upload), default);

        Assert.True(result.IsSuccess, result.Error);
        var created = Assert.Single(h.Workflows.Created);
        Assert.Equal(Upload, created.SourceMediaId);
        Assert.Equal("Close faster talk.mp4", created.SourceTitle);
        Assert.True(h.Queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_video_run_keeps_the_title_it_was_given()
    {
        var h = Build();

        await h.Starter.StartAsync(Workspace, Other, false, Video(Upload, "Closing faster"), default);

        Assert.Equal("Closing faster", Assert.Single(h.Workflows.Created).SourceTitle);
    }

    [Fact]
    public async Task A_video_that_is_not_one_of_the_workspaces_uploads_is_refused_as_not_found()
    {
        foreach (var media in new[] { Guid.NewGuid(), Clip })
        {
            var h = Build();

            var result = await h.Starter.StartAsync(Workspace, Other, false, Video(media), default);

            Assert.Equal(StoreFailureCodes.NotFound, result.ErrorCode);
            AssertNothingStarted(h);
        }
    }

    [Theory]
    [InlineData("dddddddd-0000-0000-0000-0000000000a1", "That file is not a video: it is recorded as an image, so a video run cannot start from it.")]
    [InlineData("dddddddd-0000-0000-0000-0000000000a2", "That file is not a video: it is recorded as a PDF, so a video run cannot start from it.")]
    [InlineData("dddddddd-0000-0000-0000-0000000000a3", "That file is not a video: GeekAPI has no record of it as one, so a video run cannot start from it.")]
    public async Task A_video_run_from_a_staged_file_that_is_not_recorded_as_a_video_is_refused_as_invalid(string media, string refusal)
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Workspace, Other, false, Video(Guid.Parse(media)), default);

        Assert.Equal((StoreFailureCodes.InvalidRequest, refusal), (result.ErrorCode, result.Error));
        Assert.Equal(StatusCodes.Status400BadRequest, GeekAPI.Controllers.Workspaces.StoreAnswers.StatusFor(result.ErrorCode));
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_video_whose_record_cannot_be_read_is_refused_with_the_stores_failure()
    {
        var h = Build();
        h.Records.ReadRefusal = StoreFailureCodes.StoreUnavailable;

        var result = await h.Starter.StartAsync(Workspace, Other, false, Video(Upload), default);

        Assert.Equal(StoreFailureCodes.StoreUnavailable, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_video_run_without_a_video_is_refused()
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Workspace, Other, false, Video(null), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Theory]
    [InlineData(StoreFailureCodes.MediaUnavailable)]
    [InlineData(StoreFailureCodes.NotConfigured)]
    public async Task A_media_server_that_cannot_say_which_uploads_there_are_refuses_the_run_with_its_reason(string failure)
    {
        var h = Build(mediaFailure: failure);

        var result = await h.Starter.StartAsync(Workspace, Other, false, Video(Upload), default);

        Assert.Equal(failure, result.ErrorCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, GeekAPI.Controllers.Workspaces.StoreAnswers.StatusFor(result.ErrorCode));
        AssertNothingStarted(h);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("podcast")]
    public async Task An_unknown_source_type_is_refused(string? type)
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Workspace, Other, false, new StartRepurposeRequest(type, null, null, null, null, "text", null, OneTextPost, ToLinkedIn), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task Rag_is_refused_to_every_workspace_but_the_owners_before_any_project_is_read()
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Workspace, Other, false, Rag(), default);

        Assert.Equal(StoreFailureCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, h.Projects.Reads);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task With_no_rag_owner_set_rag_is_refused_to_everyone()
    {
        var h = Build(ragOwner: null);

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(), default);

        Assert.Equal(StoreFailureCodes.Forbidden, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task The_demo_accounts_workspace_may_start_a_run_from_its_own_project_though_it_is_not_the_rag_owner()
    {
        // No RAG owner is set at all: the demo's workspace is let through by being the demo's, and reads the project as its own.
        var h = Build(ragOwner: null);

        var result = await h.Starter.StartAsync(Workspace, Jeff, true, Rag(), default);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(AgentRunSourceTypes.RagProject, Assert.Single(h.Workflows.Created).SourceType);
        Assert.Equal(1, h.Projects.Reads);
    }

    [Fact]
    public async Task A_project_that_is_not_the_owners_is_not_found()
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Workspace, Jeff, false,
            new StartRepurposeRequest(AgentRunSourceTypes.RagProject, Guid.NewGuid(), null, null, null, null, null, OneTextPost, ToLinkedIn), default);

        Assert.Equal(StoreFailureCodes.NotFound, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_run_from_the_owners_project_with_no_page_writes_a_new_article()
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(), default);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Null(Assert.Single(h.Workflows.Created).RagPageId);
        Assert.Equal(0, h.Addresses.Asked);
    }

    [Fact]
    public async Task A_project_whose_content_creator_brief_is_unfinished_is_refused_with_its_fields_named_before_anything_is_written()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project));
        h.Projects.Brief = ProjectBriefTests.Unfinished;

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(Page), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Equal("Finish this project's brief in Content Creator: Buying stage, Tone of voice.", result.Error);
        Assert.Equal(0, h.Addresses.Asked);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_project_whose_brief_was_never_saved_is_refused_naming_every_field()
    {
        var h = Build(ragOwner: Jeff);
        h.Projects.Brief = null;

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.StartsWith("Finish this project's brief in Content Creator: Primary intent, Buying stage,", result.Error, StringComparison.Ordinal);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_project_whose_brief_cannot_be_read_is_refused_as_unreadable_and_never_as_a_store_fault()
    {
        var h = Build(ragOwner: Jeff);
        h.Projects.Brief = "{not json";

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Equal(GeekAPI.Services.ContentCreator.MultiAgent.ProjectBrief.UnreadableRefusal, result.Error);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_project_run_is_started_without_an_angle()
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, new StartRepurposeRequest(AgentRunSourceTypes.RagProject, Project, null, null, null, null, null, OneTextPost, ToLinkedIn), default);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Null(Assert.Single(h.Workflows.Created).RagAngle);
    }

    [Fact]
    public async Task A_page_of_another_project_is_not_found()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Guid.NewGuid()));

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(Page), default);

        Assert.Equal(StoreFailureCodes.NotFound, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_page_under_another_page_is_not_a_long_form_page()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project, parent: Guid.NewGuid()));

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(Page), default);

        Assert.Equal(StoreFailureCodes.NotFound, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_page_the_crawl_holds_no_address_for_is_refused_by_name()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project), address: null);

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(Page), default);

        Assert.Equal(StoreFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("Cloud costs for accountants", result.Error, StringComparison.Ordinal);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_store_fault_while_reading_the_pages_is_said_as_one_and_never_as_no_such_page()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project), storeFails: true);

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(Page), default);

        Assert.Equal(StoreFailureCodes.StoreUnavailable, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_published_page_of_the_owners_project_starts_a_run_from_it()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project));

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Rag(Page), default);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(Page, Assert.Single(h.Workflows.Created).RagPageId);
        Assert.Equal(1, h.Addresses.Asked);
    }

    // ----- What a run makes and where it goes (plans/screens.md, Stage 2 item 1) -----

    /// <summary><c>text_post=6,graphic=4</c> as counts, <c>linkedin,facebook</c> as places; empty for none.</summary>
    private static Dictionary<string, int>? CountsOf(string? counts) =>
        counts is null ? null : counts.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(c => c.Split('=')).ToDictionary(c => c[0], c => int.Parse(c[1]));

    private static string[]? PlacesOf(string? places) => places?.Split(',', StringSplitOptions.RemoveEmptyEntries);

    private static StartRepurposeRequest Text(string? counts, string? places, Guid? linkPageId = null, Guid? ctaId = null) =>
        new(AgentRunSourceTypes.Text, null, null, null, null, "A post I wrote.", "Mine", CountsOf(counts), PlacesOf(places), linkPageId, ctaId);

    private static StartRepurposeRequest Project_(string counts, string places, Guid? page = null, Guid? linkPageId = null, Guid? ctaId = null) =>
        new(AgentRunSourceTypes.RagProject, Project, null, page, null, null, null, CountsOf(counts), PlacesOf(places), linkPageId, ctaId);

    [Theory]
    [InlineData(null, "linkedin", "counts names no short piece; tick at least one of text_post, graphic, carousel, video_script and short_video.")]
    [InlineData("", "linkedin", "counts names no short piece; tick at least one of text_post, graphic, carousel, video_script and short_video.")]
    [InlineData("post=1", "linkedin", "counts.post is not a kind of short piece; the kinds are text_post, graphic, carousel, video_script and short_video.")]
    [InlineData("short_video=3", "youtube", "counts.short_video is for a run that starts from a video: Shorts are cut from the video, and this run has none.")]
    [InlineData("text_post=11", "linkedin", "counts.text_post is 11; a count is 1 to 10.")]
    [InlineData("carousel=0", "linkedin", "counts.carousel is 0; a count is 1 to 10.")]
    [InlineData("text_post=1", "linkedin,x", "places holds \"x\", which is not a place; the places are linkedin, facebook, instagram, youtube, meta_ads and google_ads.")]
    [InlineData("text_post=1", "linkedin,linkedin", "places names linkedin twice.")]
    [InlineData("text_post=1", "", "counts.text_post is ticked, but places ticks none of the places that take it: LinkedIn and Facebook.")]
    [InlineData("text_post=1", "instagram", "counts.text_post is ticked, but places ticks none of the places that take it: LinkedIn and Facebook.")]
    [InlineData("text_post=1", "linkedin,youtube", "places.youtube is ticked, but nothing ticked goes there: YouTube takes Short videos.")]
    [InlineData("carousel=1", "linkedin,meta_ads", "places.meta_ads is ticked, but nothing ticked goes there: Meta ads takes graphics.")]
    public async Task Counts_and_places_that_are_not_a_run_are_refused_naming_the_field_before_anything_is_written(string? counts, string? places, string refusal)
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, Text(counts, places), default);

        Assert.Equal((StoreFailureCodes.InvalidRequest, refusal), (result.ErrorCode, result.Error));
        AssertNothingStarted(h);
    }

    [Theory]
    [InlineData(2, "counts.short_video is 2; a video is cut into 3 to 5 Shorts.")]
    [InlineData(6, "counts.short_video is 6; a video is cut into 3 to 5 Shorts.")]
    public async Task A_video_is_cut_into_three_to_five_shorts(int shorts, string refusal)
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Workspace, Other, false,
            Video(Upload) with { Counts = new Dictionary<string, int> { [AgentRunPieceKinds.ShortVideo] = shorts }, Places = [AgentRunPlaces.YouTube] }, default);

        Assert.Equal((StoreFailureCodes.InvalidRequest, refusal), (result.ErrorCode, result.Error));
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task An_empty_link_page_or_cta_is_refused()
    {
        var h = Build(ragOwner: Jeff);

        var page = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("text_post=1", "linkedin", linkPageId: Guid.Empty), default);
        var cta = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("graphic=1", "meta_ads", ctaId: Guid.Empty), default);

        Assert.Equal("linkPageId cannot be empty.", page.Error);
        Assert.Equal("ctaId cannot be empty.", cta.Error);
        AssertNothingStarted(h);
        Assert.Equal(0, h.Projects.Reads);
    }

    [Fact]
    public async Task Ads_need_a_cta_and_a_cta_needs_ads()
    {
        var h = Build(ragOwner: Jeff);

        var none = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("graphic=1", "linkedin,google_ads"), default);
        var unneeded = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("graphic=1", "linkedin", ctaId: AdsCta), default);

        Assert.Equal("ctaId is required: graphics go to Meta ads or Google ads, and an ad points to a CTA. Choose an active CTA for the ads.", none.Error);
        Assert.Equal("ctaId is for the ads, and no graphic goes to Meta ads or Google ads in this run.", unneeded.Error);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task With_no_image_provider_a_run_with_graphics_is_refused_and_one_without_starts()
    {
        var h = Build(ragOwner: Jeff, imageProvider: false);

        var graphics = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("graphic=1", "linkedin"), default);

        Assert.Equal(StoreFailureCodes.NotConfigured, graphics.ErrorCode);
        Assert.Equal("Graphics have no image provider; set REPURPOSING_IMAGE_PROVIDER to openai. Untick Graphic to start the run without one.", graphics.Error);
        AssertNothingStarted(h);

        var posts = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("text_post=1", "linkedin"), default);
        Assert.True(posts.IsSuccess, posts.Error);
    }

    [Fact]
    public async Task Ads_from_any_start_carry_the_white_logo_and_are_refused_until_one_is_chosen()
    {
        // Every Ad carries the workspace's own white logo (Step 2a, Phase D), so a run from text makes them for anyone.
        var withLogo = await Build().Starter.StartAsync(Workspace, Other, false, Text("graphic=1", "linkedin"), default);
        Assert.True(withLogo.IsSuccess, withLogo.Error);

        var h = Build(whiteLogo: false);
        var none = await h.Starter.StartAsync(Workspace, Other, false, Text("graphic=1", "linkedin"), default);
        Assert.Equal("Ads carry your white logo, and none is chosen. Choose it in Media Library settings, then write the pieces again.", none.Error);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_link_page_is_for_a_project_run_that_does_not_start_from_a_page()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project));

        var text = await h.Starter.StartAsync(Workspace, Jeff, false, Text("text_post=1", "linkedin", linkPageId: Page), default);
        var fromPage = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("text_post=1", "linkedin", page: Page, linkPageId: Page), default);

        Assert.Equal("linkPageId is for a run from a project: it names the project's published page the short pieces link to.", text.Error);
        Assert.Equal("linkPageId is not given when the run starts from a page: its short pieces link to that page.", fromPage.Error);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_link_page_that_is_not_the_projects_published_long_form_page_is_refused_by_its_field()
    {
        var notFound = Build(ragOwner: Jeff, page: PageOf(Guid.NewGuid()));
        var unpublished = Build(ragOwner: Jeff, page: PageOf(Project), address: null);

        var other = await notFound.Starter.StartAsync(Workspace, Jeff, false, Project_("text_post=1", "linkedin", linkPageId: Page), default);
        var noAddress = await unpublished.Starter.StartAsync(Workspace, Jeff, false, Project_("text_post=1", "linkedin", linkPageId: Page), default);

        Assert.Equal((StoreFailureCodes.NotFound, "linkPageId is not one of this project's long-form pages."), (other.ErrorCode, other.Error));
        Assert.Equal(StoreFailureCodes.InvalidRequest, noAddress.ErrorCode);
        Assert.StartsWith("The newest crawl of your site holds no one page that is \"Cloud costs for accountants\"", noAddress.Error, StringComparison.Ordinal);
        AssertNothingStarted(notFound);
        AssertNothingStarted(unpublished);
    }

    [Fact]
    public async Task The_ads_cta_must_be_one_of_the_workspaces_active_ctas()
    {
        var h = Build(ragOwner: Jeff);

        var unknown = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("graphic=1", "meta_ads", ctaId: Guid.NewGuid()), default);
        var paused = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("graphic=1", "meta_ads", ctaId: PausedCta), default);
        h.Ctas.Failure = StoreFailureCodes.StoreUnavailable;
        var unread = await h.Starter.StartAsync(Workspace, Jeff, false, Project_("graphic=1", "meta_ads", ctaId: AdsCta), default);

        Assert.Equal((StoreFailureCodes.NotFound, "ctaId is not one of this workspace's CTAs."), (unknown.ErrorCode, unknown.Error));
        Assert.Equal((StoreFailureCodes.InvalidRequest, "ctaId names \"Spring offer\", which is not active. Choose an active CTA for the ads."), (paused.ErrorCode, paused.Error));
        Assert.Equal((StoreFailureCodes.StoreUnavailable, "GeekRepository did not answer."), (unread.ErrorCode, unread.Error));
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_run_keeps_what_it_was_asked_to_make_where_it_goes_its_link_page_and_its_ads_cta()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project));

        var result = await h.Starter.StartAsync(Workspace, Jeff, false,
            Project_("text_post=6,graphic=4,carousel=2,video_script=1", "linkedin,facebook,instagram,meta_ads,google_ads", linkPageId: Page, ctaId: AdsCta), default);

        Assert.True(result.IsSuccess, result.Error);
        var created = Assert.Single(h.Workflows.Created);
        Assert.Null(created.RagPageId);
        Assert.Equal(
            $$"""{"counts":{"text_post":6,"graphic":4,"carousel":2,"video_script":1},"places":["linkedin","facebook","instagram","meta_ads","google_ads"],"linkPageId":"{{Page}}","ctaId":"{{AdsCta}}"}""",
            created.Pieces!.Value.GetRawText());
        Assert.Equal(1, h.Addresses.Asked);
        Assert.Equal(1, h.Ctas.Reads);
        var pieces = RunPieces.Of(result.Value!);
        Assert.Equal((6, 4, 2, 1), (pieces.CountOf(AgentRunPieceKinds.TextPost), pieces.CountOf(AgentRunPieceKinds.Graphic), pieces.CountOf(AgentRunPieceKinds.Carousel),
            pieces.CountOf(AgentRunPieceKinds.VideoScript)));
        Assert.Equal([AgentRunPlaces.LinkedIn, AgentRunPlaces.Facebook, AgentRunPlaces.Instagram], pieces.GraphicSocialPlaces);
        Assert.Equal([AgentRunPlaces.MetaAds, AgentRunPlaces.GoogleAds], pieces.GraphicAdPlaces);
    }

    [Fact]
    public void A_run_stored_before_its_pieces_were_kept_makes_what_its_source_fixed()
    {
        var text = RunPieces.Of(new AgentRun(Guid.NewGuid(), Workspace, AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, null, "text", null,
            AgentRunStatuses.Completed, AgentRunSteps.Done, null, null, null, null, [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
        var video = RunPieces.Fixed(AgentRunSourceTypes.Video);

        Assert.True(text.FixedBySource);
        Assert.Equal([AgentRunPieceKinds.TextPost, AgentRunPieceKinds.Carousel, AgentRunPieceKinds.VideoScript], AgentRunPieceKinds.All.Where(text.Makes));
        Assert.Equal([AgentRunPlaces.LinkedIn], text.Places);
        Assert.Equal([AgentRunPieceKinds.TextPost, AgentRunPieceKinds.Carousel, AgentRunPieceKinds.ShortVideo], AgentRunPieceKinds.All.Where(video.Makes));
        Assert.Equal((3, 5), video.ShortsWanted);
    }

    // ----- The image provider setting -----

    [Fact]
    public void The_image_provider_is_one_of_the_image_generators_and_anything_else_stops_the_start()
    {
        Assert.Equal("openai", RepurposingImageSettings.From(_ => " openai ").Provider);
        Assert.Equal("google-imagen", RepurposingImageSettings.From(_ => "google-imagen").Provider);
        var unset = RepurposingImageSettings.From(_ => null);
        Assert.Null(unset.Provider);
        Assert.Equal("Graphics have no image provider; set REPURPOSING_IMAGE_PROVIDER to openai. Untick Graphic to start the run without one.", unset.Unconfigured);

        var typo = Assert.Throws<InvalidOperationException>(() => RepurposingImageSettings.From(_ => "OpenAI"));
        Assert.Equal("REPURPOSING_IMAGE_PROVIDER is \"OpenAI\"; it is one of the Image Generator's providers: openai, google-imagen, ideogram.", typo.Message);
    }

    // ----- GeekOAuth's operator role -----

    [Fact]
    public void The_operator_role_allows_only_the_person_making_the_request()
    {
        var access = RagAccessKit.Of(Jeff, isOperator: true);

        Assert.True(access.Allows(Jeff));
        Assert.False(access.Allows(Other));
        Assert.False(access.Allows(Guid.Empty));
        Assert.False(RagAccessKit.Of(Jeff, isOperator: false).Allows(Jeff));
        Assert.False(RagAccessKit.Nobody().Allows(Jeff));
    }

    [Fact]
    public void An_operators_viewer_names_themselves_as_the_operator_and_anyone_elses_names_none()
    {
        var access = RagAccessKit.Of(Jeff, isOperator: true);

        Assert.Equal(new GeekApplication.Models.ContentCreator.GccViewer(Jeff, Jeff), access.ViewerOf(Jeff));
        Assert.Equal(new GeekApplication.Models.ContentCreator.GccViewer(Other, null), access.ViewerOf(Other));
        Assert.Equal(new GeekApplication.Models.ContentCreator.GccViewer(Jeff, null), RagAccessKit.Of(Jeff, isOperator: false).ViewerOf(Jeff));
    }

    [Fact]
    public void A_role_claim_under_the_dotnet_role_type_counts_and_another_role_does_not()
    {
        Assert.True(RepurposingRagAccess.HoldsOperatorRole(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, RepurposingRagAccess.OperatorRole)], "test"))));
        Assert.False(RepurposingRagAccess.HoldsOperatorRole(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim("role", "admin")], "test"))));
        Assert.False(RepurposingRagAccess.HoldsOperatorRole(null));
    }

    // ----- Routes -----

    [Theory]
    [InlineData(typeof(MultiAgentRunsController))]
    [InlineData(typeof(MultiAgentRagProjectsController))]
    [InlineData(typeof(MultiAgentMediaController))]
    [InlineData(typeof(GeekAPI.Controllers.Workspaces.WorkspaceController))]
    public void Content_creators_multi_agent_routes_need_either_clients_scope(Type type)
    {
        var policy = Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>()).Policy;
        Assert.Equal(GeekAPI.Auth.MultiAgentAuthConstants.ManagePolicy, policy);
        Assert.Empty(type.GetMethods().Where(m => m.GetCustomAttributes(typeof(AllowAnonymousAttribute), true).Length > 0));
    }

    [Theory]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.Hubs.PublishingHub))]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.PublishingAccountsController))]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.PostsController))]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.PublishingReadinessController))]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.PublishingAnalyticsController))]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.PublishingInboxController))]
    public void Publishings_routes_and_hub_need_the_geek_social_v2_scope(Type type)
    {
        var policy = Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>()).Policy;
        Assert.Equal(GeekAPI.Auth.PublishingAuthConstants.ManagePolicy, policy);
        Assert.Empty(type.GetMethods().Where(m => m.GetCustomAttributes(typeof(AllowAnonymousAttribute), true).Length > 0));
    }

    [Theory]
    [InlineData("openid content-creator.manage", true)]
    [InlineData("geek-social-v2.manage openid", true)]
    [InlineData("content-creator.manage geek-social-v2.manage", true)]
    [InlineData("openid profile", false)]
    [InlineData("geeksocial.manage", false)]
    [InlineData("content-creator.manager", false)]
    [InlineData("", false)]
    public void The_multi_agent_methods_take_either_clients_scope_and_refuse_any_other(string scopes, bool allowed)
    {
        var user = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            [new System.Security.Claims.Claim("scope", scopes)], "test"));

        Assert.Equal(allowed, GeekAPI.Auth.MultiAgentAuthConstants.Allows(user));
    }

    [Fact]
    public void Joining_a_workspaces_runs_needs_either_clients_scope_and_the_hubs_other_joins_are_unchanged()
    {
        var hub = typeof(GeekAPI.Controllers.Workflow.Hubs.WorkflowRealtimeHub);
        var join = hub.GetMethod(nameof(GeekAPI.Controllers.Workflow.Hubs.WorkflowRealtimeHub.JoinAgentRuns))!;
        Assert.Empty(join.GetParameters());
        Assert.Equal(GeekAPI.Auth.MultiAgentAuthConstants.ManagePolicy,
            Assert.Single(join.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>()).Policy);
        foreach (var other in new[] { "JoinToolsJob", "JoinGccGenerate" })
            Assert.Empty(hub.GetMethod(other)!.GetCustomAttributes(typeof(AuthorizeAttribute), true));
        Assert.Null(hub.GetMethod("OnConnectedAsync", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly));
    }

    [Theory]
    [InlineData(StoreFailureCodes.InvalidRequest, StatusCodes.Status400BadRequest)]
    [InlineData(StoreFailureCodes.Forbidden, StatusCodes.Status403Forbidden)]
    [InlineData(StoreFailureCodes.NotFound, StatusCodes.Status404NotFound)]
    [InlineData(StoreFailureCodes.Conflict, StatusCodes.Status409Conflict)]
    [InlineData(StoreFailureCodes.LockLost, StatusCodes.Status409Conflict)]
    [InlineData(StoreFailureCodes.StoreUnavailable, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(null, StatusCodes.Status503ServiceUnavailable)]
    [InlineData("anything_unnamed", StatusCodes.Status503ServiceUnavailable)]
    public void A_failure_code_is_answered_with_its_status_and_an_unnamed_one_is_never_a_success(string? code, int status) =>
        Assert.Equal(status, GeekAPI.Controllers.Workspaces.StoreAnswers.StatusFor(code));

    [Fact]
    public void A_social_failure_code_name_is_never_reused_for_another_meaning()
    {
        // ContentPageAddress answers GeekSocial's codes; the starter maps them, and the two vocabularies agree where they overlap.
        Assert.Equal(SocialFailureCodes.NotFound, StoreFailureCodes.NotFound);
        Assert.Equal(SocialFailureCodes.InvalidRequest, StoreFailureCodes.InvalidRequest);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, StoreFailureCodes.StoreUnavailable);
    }
}
