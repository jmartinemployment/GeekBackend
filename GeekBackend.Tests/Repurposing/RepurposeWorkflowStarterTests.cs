using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Controllers.Repurposing;
using GeekAPI.Controllers.Repurposing.Hubs;
using GeekAPI.HttpClients;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Media;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Repurposing;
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
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid Project = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000000b");
    private static readonly Guid Page = Guid.Parse("cccccccc-0000-0000-0000-00000000000c");
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private sealed class RecordingWorkflows : IRepurposeWorkflowStore
    {
        public List<CreateRepurposeWorkflowCommand> Created { get; } = new();

        public Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default)
        {
            Created.Add(command);
            return Task.FromResult(Result<RepurposeWorkflow>.Success(new RepurposeWorkflow(
                Guid.NewGuid(), tenantId, command.SourceType, command.RagProjectId, command.RagAngle, command.RagPageId, command.SourceMediaId,
                command.SourceText, command.SourceTitle, RepurposeWorkflowStatuses.Queued, RepurposeWorkflowSteps.IngestionAgent,
                null, null, null, null, [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null)));
        }

        public Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Jeff owns <see cref="Project"/>; nobody owns anything else.</summary>
    private sealed class OwnProjects : IGccOwnProjectRepository
    {
        public int Reads { get; private set; }

        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(string userId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GccOwnProjectDto>>([]);

        public Task<GccProjectDto?> GetAsync(Guid projectId, string userId, CancellationToken ct = default)
        {
            Reads++;
            return Task.FromResult(projectId == Project && userId == Jeff.ToString()
                ? new GccProjectDto(Project, Guid.NewGuid(), "Geek", null, null, "active", "https://www.geekatyourspot.com", Guid.NewGuid(), null,
                    [], [], DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow)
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

    private sealed class RecordingNotifier : IRepurposeProgressNotifier
    {
        public int Sent { get; private set; }
        public Task WorkflowProgressAsync(Guid tenantId, Guid workflowId, string status, string currentStep, long? stepLogSeq, CancellationToken ct) { Sent++; return Task.CompletedTask; }
        public Task MediaStoredAsync(Guid tenantId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;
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
        public Task<Result<TenantMedia>> ListAsync(Guid tenantId, CancellationToken ct) =>
            Task.FromResult(failure is null
                ? Result<TenantMedia>.Success(new TenantMedia(media, media.Sum(m => m.Bytes)))
                : Result<TenantMedia>.Failure("The media server could not be reached just now. Nothing was changed.", failure));

        public Task<Result<bool>> DeleteAsync(Guid tenantId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
    }

    private static readonly Guid Upload = Guid.Parse("dddddddd-0000-0000-0000-00000000000d");
    private static readonly Guid Clip = Guid.Parse("dddddddd-0000-0000-0000-0000000000c1");

    private static IReadOnlyList<MediaItem> TheUploads() =>
    [
        new(Upload, MediaKinds.Source, "video/mp4", 1_000, "Close faster talk.mp4", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(14)),
        new(Clip, MediaKinds.Derived, "video/mp4", 100, "Close faster talk.mp4 (clip 1)", DateTimeOffset.UtcNow, null),
    ];

    private sealed record Harness(
        RepurposeWorkflowStarter Starter, RecordingWorkflows Workflows, OwnProjects Projects, Addresses Addresses, RepurposeWorkQueue Queue, RecordingNotifier Notifier);

    private static Harness Build(
        Guid? ragOwner = null, GccArtifactDto? page = null, string? address = "https://www.geekatyourspot.com/cloud-costs", bool storeFails = false,
        string? agentProvider = "OpenAi", string? mediaFailure = null)
    {
        var workflows = new RecordingWorkflows();
        var projects = new OwnProjects();
        var addresses = new Addresses(address);
        var queue = new RepurposeWorkQueue();
        var notifier = new RecordingNotifier();
        var rag = RepurposingRagAccess.From(name => name == RepurposingRagAccess.OwnerVariable ? ragOwner?.ToString() : null);
        var gcc = new HttpGccRepository(new HttpClient(new ArtifactHandler(page, storeFails)) { BaseAddress = new Uri("http://geek-repository.test/") },
            NullLogger<HttpGccRepository>.Instance);
        var agents = GeekAPI.Services.Repurposing.Agents.RepurposingAgentSettings.From(_ => agentProvider);
        var starter = new RepurposeWorkflowStarter(
            workflows, rag, agents, projects, gcc, addresses, new Uploads(TheUploads(), mediaFailure), queue, notifier, NullLogger<RepurposeWorkflowStarter>.Instance);
        return new Harness(starter, workflows, projects, addresses, queue, notifier);
    }

    private static StartRepurposeRequest Rag(Guid? page = null) => new(RepurposeSourceTypes.RagProject, Project, "For accountants", page, null, null, null);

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

        var result = await h.Starter.StartAsync(Tenant, Other, new StartRepurposeRequest(RepurposeSourceTypes.Text, null, null, null, null, "A post I wrote.", "Mine"), default);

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

        var result = await h.Starter.StartAsync(Tenant, Other, new StartRepurposeRequest(RepurposeSourceTypes.Text, null, null, null, null, "A post.", null), default);

        Assert.Equal(RepurposingFailureCodes.NotConfigured, result.ErrorCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, RepurposingController.StatusFor(result.ErrorCode));
        AssertNothingStarted(h);
    }

    private static StartRepurposeRequest Video(Guid? media, string? title = null) => new(RepurposeSourceTypes.Video, null, null, null, media, null, title);

    [Fact]
    public async Task A_video_run_of_one_of_the_workspaces_uploads_is_started_and_named_by_the_file_when_untitled()
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Tenant, Other, Video(Upload), default);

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

        await h.Starter.StartAsync(Tenant, Other, Video(Upload, "Closing faster"), default);

        Assert.Equal("Closing faster", Assert.Single(h.Workflows.Created).SourceTitle);
    }

    [Fact]
    public async Task A_video_that_is_not_one_of_the_workspaces_uploads_is_refused_as_not_found()
    {
        foreach (var media in new[] { Guid.NewGuid(), Clip })
        {
            var h = Build();

            var result = await h.Starter.StartAsync(Tenant, Other, Video(media), default);

            Assert.Equal(RepurposingFailureCodes.NotFound, result.ErrorCode);
            AssertNothingStarted(h);
        }
    }

    [Fact]
    public async Task A_video_run_without_a_video_is_refused()
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Tenant, Other, Video(null), default);

        Assert.Equal(RepurposingFailureCodes.InvalidRequest, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Theory]
    [InlineData(RepurposingFailureCodes.MediaUnavailable)]
    [InlineData(RepurposingFailureCodes.NotConfigured)]
    public async Task A_media_server_that_cannot_say_which_uploads_there_are_refuses_the_run_with_its_reason(string failure)
    {
        var h = Build(mediaFailure: failure);

        var result = await h.Starter.StartAsync(Tenant, Other, Video(Upload), default);

        Assert.Equal(failure, result.ErrorCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, RepurposingController.StatusFor(result.ErrorCode));
        AssertNothingStarted(h);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("podcast")]
    public async Task An_unknown_source_type_is_refused(string? type)
    {
        var h = Build();

        var result = await h.Starter.StartAsync(Tenant, Other, new StartRepurposeRequest(type, null, null, null, null, "text", null), default);

        Assert.Equal(RepurposingFailureCodes.InvalidRequest, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task Rag_is_refused_to_every_tenant_but_the_owners_before_any_project_is_read()
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Tenant, Other, Rag(), default);

        Assert.Equal(RepurposingFailureCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, h.Projects.Reads);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task With_no_rag_owner_set_rag_is_refused_to_everyone()
    {
        var h = Build(ragOwner: null);

        var result = await h.Starter.StartAsync(Tenant, Jeff, Rag(), default);

        Assert.Equal(RepurposingFailureCodes.Forbidden, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_project_that_is_not_the_owners_is_not_found()
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Tenant, Jeff,
            new StartRepurposeRequest(RepurposeSourceTypes.RagProject, Guid.NewGuid(), null, null, null, null, null), default);

        Assert.Equal(RepurposingFailureCodes.NotFound, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_run_from_the_owners_project_with_no_page_writes_a_new_article()
    {
        var h = Build(ragOwner: Jeff);

        var result = await h.Starter.StartAsync(Tenant, Jeff, Rag(), default);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Null(Assert.Single(h.Workflows.Created).RagPageId);
        Assert.Equal(0, h.Addresses.Asked);
    }

    [Fact]
    public async Task A_page_of_another_project_is_not_found()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Guid.NewGuid()));

        var result = await h.Starter.StartAsync(Tenant, Jeff, Rag(Page), default);

        Assert.Equal(RepurposingFailureCodes.NotFound, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_page_under_another_page_is_not_a_long_form_page()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project, parent: Guid.NewGuid()));

        var result = await h.Starter.StartAsync(Tenant, Jeff, Rag(Page), default);

        Assert.Equal(RepurposingFailureCodes.NotFound, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_page_the_crawl_holds_no_address_for_is_refused_by_name()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project), address: null);

        var result = await h.Starter.StartAsync(Tenant, Jeff, Rag(Page), default);

        Assert.Equal(RepurposingFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("Cloud costs for accountants", result.Error, StringComparison.Ordinal);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_store_fault_while_reading_the_pages_is_said_as_one_and_never_as_no_such_page()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project), storeFails: true);

        var result = await h.Starter.StartAsync(Tenant, Jeff, Rag(Page), default);

        Assert.Equal(RepurposingFailureCodes.StoreUnavailable, result.ErrorCode);
        AssertNothingStarted(h);
    }

    [Fact]
    public async Task A_published_page_of_the_owners_project_starts_a_run_from_it()
    {
        var h = Build(ragOwner: Jeff, page: PageOf(Project));

        var result = await h.Starter.StartAsync(Tenant, Jeff, Rag(Page), default);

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
    [InlineData(typeof(RepurposingController))]
    [InlineData(typeof(RepurposingRagProjectsController))]
    [InlineData(typeof(RepurposeHub))]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.Hubs.PublishingHub))]
    [InlineData(typeof(GeekAPI.Controllers.Publishing.PublishingAccountsController))]
    public void Every_route_and_the_hub_need_the_geek_social_v2_scope(Type type)
    {
        var policy = Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true).Cast<AuthorizeAttribute>()).Policy;
        Assert.Equal(GeekAPI.Auth.RepurposingAuthConstants.ManagePolicy, policy);
        Assert.Empty(type.GetMethods().Where(m => m.GetCustomAttributes(typeof(AllowAnonymousAttribute), true).Length > 0));
    }

    [Theory]
    [InlineData(RepurposingFailureCodes.InvalidRequest, StatusCodes.Status400BadRequest)]
    [InlineData(RepurposingFailureCodes.Forbidden, StatusCodes.Status403Forbidden)]
    [InlineData(RepurposingFailureCodes.NotFound, StatusCodes.Status404NotFound)]
    [InlineData(RepurposingFailureCodes.Conflict, StatusCodes.Status409Conflict)]
    [InlineData(RepurposingFailureCodes.LockLost, StatusCodes.Status409Conflict)]
    [InlineData(RepurposingFailureCodes.StoreUnavailable, StatusCodes.Status503ServiceUnavailable)]
    [InlineData(null, StatusCodes.Status503ServiceUnavailable)]
    [InlineData("anything_unnamed", StatusCodes.Status503ServiceUnavailable)]
    public void A_failure_code_is_answered_with_its_status_and_an_unnamed_one_is_never_a_success(string? code, int status) =>
        Assert.Equal(status, RepurposingController.StatusFor(code));

    [Fact]
    public void A_social_failure_code_name_is_never_reused_for_another_meaning()
    {
        // ContentPageAddress answers GeekSocial's codes; the starter maps them, and the two vocabularies agree where they overlap.
        Assert.Equal(SocialFailureCodes.NotFound, RepurposingFailureCodes.NotFound);
        Assert.Equal(SocialFailureCodes.InvalidRequest, RepurposingFailureCodes.InvalidRequest);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, RepurposingFailureCodes.StoreUnavailable);
    }
}
