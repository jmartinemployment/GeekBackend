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
/// long-form page and have a published address in the crawl.
/// </summary>
public class RepurposeWorkflowStarterTests
{
    private static readonly Guid Jeff = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid Other = Guid.Parse("22222222-0000-0000-0000-000000000002");
    private static readonly Guid Workspace = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid Project = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");
    private static readonly Guid Page = Guid.Parse("cccccccc-0000-0000-0000-00000000000c");
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private sealed class RecordingWorkflows : IAgentRunStore
    {
        public List<CreateAgentRunCommand> Created { get; } = new();

        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default)
        {
            Created.Add(command);
            return Task.FromResult(Result<AgentRun>.Success(new AgentRun(
                Guid.NewGuid(), workspaceId, command.Method, command.SourceType, command.RagProjectId, command.RagAngle, command.RagPageId, command.SourceMediaId,
                command.SourceText, command.SourceTitle, AgentRunStatuses.Queued, AgentRunSteps.IngestionAgent,
                null, null, null, null, [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)));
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

        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(string userId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GccOwnProjectDto>>([]);

        public Task<GccProjectDto?> GetAsync(Guid projectId, string userId, CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult(projectId == Project && userId == Jeff.ToString()
                ? new GccProjectDto(Project, Guid.NewGuid(), "Geek", null, null, "active", "https://www.geekatyourspot.com", Guid.NewGuid(), null,
                    [], [], DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow, BriefJson: Brief)
                : null);
        }
    }

    private sealed class Addresses(string? address) : IContentPageAddress
    {
        public int Asked { get; private set; }

        public Task<Result<string?>> OfAsync(string userId, Guid projectId, Guid pageId, CancellationToken ct)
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
        StagedFiles Records);

    private static Harness Build(
        Guid? ragOwner = null, GccArtifactDto? page = null, string? address = "https://www.geekatyourspot.com/cloud-costs", bool storeFails = false,
        string? agentProvider = "OpenAi", string? mediaFailure = null, bool mediaServer = true)
    {
        var records = TheRecords();
        var workflows = new RecordingWorkflows();
        var projects = new OwnProjects();
        var addresses = new Addresses(address);
        var queue = new RepurposeWorkQueue();
        var notifier = new RecordingNotifier();
        var rag = RepurposingRagAccess.From(name => name == RepurposingRagAccess.OwnerVariable ? ragOwner?.ToString() : null);
        var gcc = new HttpGccRepository(new HttpClient(new ArtifactHandler(page, storeFails)) { BaseAddress = new Uri("http://geek-repository.test/") },
            NullLogger<HttpGccRepository>.Instance);
        var agents = GeekAPI.Services.ContentCreator.MultiAgent.Agents.RepurposingAgentSettings.From(_ => agentProvider);
        var starter = new RepurposeWorkflowStarter(
            workflows, rag, agents, projects, gcc, addresses, new Uploads(TheUploads(), mediaFailure), records, MediaServer(mediaServer), queue, notifier,
            NullLogger<RepurposeWorkflowStarter>.Instance);
        return new Harness(starter, workflows, projects, addresses, queue, notifier, records);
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

    private static StartRepurposeRequest Rag(Guid? page = null) => new(AgentRunSourceTypes.RagProject, Project, "For accountants", page, null, null, null);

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

        var result = await h.Starter.StartAsync(Workspace, Other, false, new StartRepurposeRequest(AgentRunSourceTypes.Text, null, null, null, null, "A post I wrote.", "Mine"), default);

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

        var result = await h.Starter.StartAsync(Workspace, Other, false, new StartRepurposeRequest(AgentRunSourceTypes.Text, null, null, null, null, "A post.", null), default);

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
            new(AgentRunSourceTypes.Text, null, null, null, null, "A post I wrote.", "Mine"),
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

    private static StartRepurposeRequest Video(Guid? media, string? title = null) => new(AgentRunSourceTypes.Video, null, null, null, media, null, title);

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

        var result = await h.Starter.StartAsync(Workspace, Other, false, new StartRepurposeRequest(type, null, null, null, null, "text", null), default);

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
            new StartRepurposeRequest(AgentRunSourceTypes.RagProject, Guid.NewGuid(), null, null, null, null, null), default);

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

        var result = await h.Starter.StartAsync(Workspace, Jeff, false, new StartRepurposeRequest(AgentRunSourceTypes.RagProject, Project, null, null, null, null, null), default);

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

    // ----- The RAG owner setting -----

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void A_set_owner_that_is_not_a_user_id_stops_the_start(string value) =>
        Assert.Throws<InvalidOperationException>(() => RepurposingRagAccess.From(_ => value));

    [Fact]
    public void An_owner_allows_only_that_owner()
    {
        var access = RepurposingRagAccess.From(_ => $"  {Jeff}  ");

        Assert.True(access.Allows(Jeff));
        Assert.False(access.Allows(Other));
        Assert.False(access.Allows(Guid.Empty));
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
