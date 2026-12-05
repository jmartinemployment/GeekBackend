using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Controllers.ContentCreator.MultiAgent;
using GeekRepository.Controllers.Publishing;
using GeekRepository.Controllers.Workspaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// GeekRepository's workspace, Content Creator and Publishing routes turn a store's answer into HTTP one way, off the failure's code and never its wording, and refuses a
/// workspace-scoped call that does not name its workspace before the store is asked anything.
/// </summary>
public sealed class StoreControllerTests
{
    private static readonly Guid Workspace = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly Guid Run = Guid.Parse("88888888-8888-8888-8888-888888888888");

    /// <summary>A store whose every call answers the same failure, or, with no code, a run.</summary>
    private sealed class AnsweringStore(string? failureCode) : IAgentRunStore, IAgentRunStepStore
    {
        public int Calls { get; private set; }

        private Result<T> Answer<T>()
        {
            Calls++;
            return failureCode is null
                ? throw new InvalidOperationException("Only GetAsync answers a value in these tests.")
                : Result<T>.Failure($"refused with {failureCode}", failureCode);
        }

        public Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default)
        {
            if (failureCode is not null) return Task.FromResult(Answer<AgentRun>());
            Calls++;
            return Task.FromResult(Result<AgentRun>.Success(new AgentRun(
                runId, workspaceId, AgentRunMethods.Repurpose, AgentRunSourceTypes.Text, null, null, null, null, "text", null, AgentRunStatuses.Queued,
                AgentRunSteps.IngestionAgent, null, null, null, null, [], null, null, null, null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null)));
        }

        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<AgentRun>>());
        public Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<RecoverableAgentRun>>());
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<VpsWait>>());
        public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRunClaim>());
        public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRun>());
        public Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<AgentRunDraft>>());
        public Task<Result<AgentRunStep>> StartAsync(Guid runId, StartAgentRunStepCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRunStep>());
        public Task<Result<AgentRunStep>> FinishAsync(Guid runId, Guid stepLogId, FinishAgentRunStepCommand command, CancellationToken ct = default) => Task.FromResult(Answer<AgentRunStep>());
        public Task<Result<IReadOnlyList<AgentRunStep>>> ListAsync(Guid workspaceId, Guid runId, long? afterSeq, int limit, CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<AgentRunStep>>());
    }

    private static AgentRunsStoreController Runs(AnsweringStore store, string? workspaceHeader)
    {
        var context = new DefaultHttpContext();
        if (workspaceHeader is not null) context.Request.Headers["X-Workspace-Id"] = workspaceHeader;
        return new AgentRunsStoreController(store, store) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-workspace")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task A_call_that_does_not_name_its_workspace_is_refused_before_the_store_is_asked(string? header)
    {
        var store = new AnsweringStore(null);

        var answer = await Runs(store, header).Get(Run, CancellationToken.None);

        var refused = Assert.IsType<BadRequestObjectResult>(answer);
        Assert.Equal(StoreFailureCodes.InvalidRequest, Assert.IsType<StoreRefusal>(refused.Value).Code);
        Assert.Equal(0, store.Calls);
    }

    [Fact]
    public async Task A_value_is_200_and_is_read_for_the_named_workspace()
    {
        var answer = await Runs(new AnsweringStore(null), Workspace.ToString()).Get(Run, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(answer);
        Assert.Equal(Workspace, Assert.IsType<AgentRun>(ok.Value).WorkspaceId);
    }

    [Theory]
    [InlineData(StoreFailureCodes.InvalidRequest, StatusCodes.Status400BadRequest)]
    [InlineData(StoreFailureCodes.NotFound, StatusCodes.Status404NotFound)]
    [InlineData(StoreFailureCodes.Conflict, StatusCodes.Status409Conflict)]
    [InlineData(StoreFailureCodes.LockLost, StatusCodes.Status409Conflict)]
    [InlineData("store_unavailable", StatusCodes.Status500InternalServerError)]
    public async Task A_failure_is_answered_by_its_code_with_the_code_in_the_body(string code, int status)
    {
        var answer = await Runs(new AnsweringStore(code), Workspace.ToString()).Get(Run, CancellationToken.None);

        var result = Assert.IsAssignableFrom<ObjectResult>(answer);
        Assert.Equal(status, result.StatusCode);
        var refusal = Assert.IsType<StoreRefusal>(result.Value);
        Assert.Equal(code, refusal.Code);
        Assert.Equal($"refused with {code}", refusal.Message);
    }

    /// <summary>A project's mark store that counts what it is asked and answers not found.</summary>
    private sealed class NoMarks : IProjectMarkStore
    {
        public int Calls { get; private set; }

        public Task<Result<ProjectMark>> GetAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Result<ProjectMark>.Failure("This project has no mark yet.", StoreFailureCodes.NotFound));
        }

        public Task<Result<ProjectMark>> SaveAsync(Guid workspaceId, Guid projectId, SaveProjectMarkCommand command, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(Result<ProjectMark>.Success(new ProjectMark(projectId, workspaceId, command.Image, command.ContentType, command.Prompt, DateTimeOffset.UnixEpoch)));
        }
    }

    private static ProjectMarksStoreController Marks(NoMarks store, string? workspaceHeader)
    {
        var context = new DefaultHttpContext();
        if (workspaceHeader is not null) context.Request.Headers["X-Workspace-Id"] = workspaceHeader;
        return new ProjectMarksStoreController(store) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    [Fact]
    public async Task A_projects_mark_is_read_and_kept_only_for_a_named_workspace_and_a_missing_one_is_404()
    {
        var store = new NoMarks();

        Assert.IsType<BadRequestObjectResult>(await Marks(store, null).Get(Run, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await Marks(store, Workspace.ToString()).Save(Run, null, CancellationToken.None));
        Assert.Equal(0, store.Calls);

        var missing = Assert.IsAssignableFrom<ObjectResult>(await Marks(store, Workspace.ToString()).Get(Run, CancellationToken.None));
        Assert.Equal((StatusCodes.Status404NotFound, StoreFailureCodes.NotFound), (missing.StatusCode, Assert.IsType<StoreRefusal>(missing.Value).Code));
        var kept = Assert.IsType<OkObjectResult>(await Marks(store, Workspace.ToString()).Save(Run, new SaveProjectMarkCommand([1, 2], "image/webp", "A wordmark."), CancellationToken.None));
        Assert.Equal(Workspace, Assert.IsType<ProjectMark>(kept.Value).WorkspaceId);
    }

    [Fact]
    public async Task A_worker_call_without_a_body_is_refused_before_the_store_is_asked()
    {
        var store = new AnsweringStore(null);
        var worker = new AgentRunWorkerStoreController(store, store) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var answer = await worker.Claim(Run, null, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(answer);
        Assert.Equal(0, store.Calls);
    }

    // ----- repo/media: the Media Library -----

    private static MediaLibraryStoreController MediaRoutes(Libraries libraries, StagedFiles files, string? workspaceHeader)
    {
        var context = new DefaultHttpContext();
        if (workspaceHeader is not null) context.Request.Headers["X-Workspace-Id"] = workspaceHeader;
        return new MediaLibraryStoreController(libraries, files) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    private static IEnumerable<Func<MediaLibraryStoreController, Task<IActionResult>>> EveryWorkspaceMediaCall()
    {
        var media = Guid.NewGuid();
        yield return c => c.Library(CancellationToken.None);
        yield return c => c.SetLibrary(new SetMediaLibraryCommand("/Volumes/Seagate/library", "vol"), CancellationToken.None);
        yield return c => c.RecordUpload(new RecordUploadCommand(media, MediaFileKinds.Video, "talk.mp4", "video/mp4", null), CancellationToken.None);
        yield return c => c.RecordMade(new RecordMadeMediaCommand(Run, [new MadeMedia(media, MediaFileKinds.Video, "clip.mp4", "video/mp4")]), CancellationToken.None);
        yield return c => c.RecordDrawn(new RecordDrawnMediaCommand(media, Run, MediaFileKinds.Pdf, "Shorter close.pdf", "application/pdf"), CancellationToken.None);
        yield return c => c.DiscardDrawn(media, CancellationToken.None);
        yield return c => c.Unsaved(CancellationToken.None);
        yield return c => c.Get(media, CancellationToken.None);
        yield return c => c.Stored(media, CancellationToken.None);
        yield return c => c.Saved(media, new MarkSavedCommand("video/talk.mp4"), CancellationToken.None);
        yield return c => c.StagingDeleted(media, CancellationToken.None);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-workspace")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task Every_media_library_call_but_the_start_pass_names_its_workspace_before_a_store_is_asked(string? header)
    {
        var libraries = new Libraries();
        var files = new StagedFiles();

        foreach (var call in EveryWorkspaceMediaCall())
        {
            var refused = Assert.IsType<BadRequestObjectResult>(await call(MediaRoutes(libraries, files, header)));
            Assert.Equal(StoreFailureCodes.InvalidRequest, Assert.IsType<StoreRefusal>(refused.Value).Code);
        }

        Assert.Equal((0, 0), (libraries.Gets, libraries.Sets));
        Assert.Empty(files.Calls);
    }

    [Fact]
    public async Task A_media_library_write_without_a_body_is_refused_before_the_store_is_asked()
    {
        var libraries = new Libraries();
        var files = new StagedFiles();
        var routes = MediaRoutes(libraries, files, Workspace.ToString());

        Assert.IsType<BadRequestObjectResult>(await routes.SetLibrary(null, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await routes.RecordUpload(null, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await routes.RecordMade(null, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await routes.RecordDrawn(null, CancellationToken.None));
        Assert.IsType<BadRequestObjectResult>(await routes.Saved(Guid.NewGuid(), null, CancellationToken.None));

        Assert.Equal(0, libraries.Sets);
        Assert.Empty(files.Calls);
    }

    [Fact]
    public async Task The_start_pass_reads_every_workspaces_saved_files_on_staging_with_no_workspace_named()
    {
        var files = new StagedFiles();
        var saved = files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4"));

        var answer = await MediaRoutes(new Libraries(), files, null).SavedOnStaging(CancellationToken.None);

        Assert.Equal(saved, Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<StagedMedia>>(Assert.IsType<OkObjectResult>(answer).Value)));
    }

    [Fact]
    public async Task A_file_with_no_record_is_404_and_a_second_name_409()
    {
        var files = new StagedFiles();
        var saved = files.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;
        var routes = MediaRoutes(new Libraries(), files, Workspace.ToString());

        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<ObjectResult>(await routes.Stored(Guid.NewGuid(), CancellationToken.None)).StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict,
            Assert.IsAssignableFrom<ObjectResult>(await routes.Saved(saved, new MarkSavedCommand("video/other.mp4"), CancellationToken.None)).StatusCode);
    }

    [Fact]
    public async Task A_drawn_file_is_recorded_unstored_and_only_one_still_unstored_is_discarded()
    {
        var files = new StagedFiles();
        var routes = MediaRoutes(new Libraries(), files, Workspace.ToString());
        var drawn = Guid.NewGuid();

        var recorded = Assert.IsType<StagedMedia>(Assert.IsType<OkObjectResult>(await routes.RecordDrawn(
            new RecordDrawnMediaCommand(drawn, Run, MediaFileKinds.Pdf, "Shorter close.pdf", "application/pdf"), CancellationToken.None)).Value);
        Assert.Equal((MediaOrigins.Ai, (Guid?)Run, (DateTimeOffset?)null), (recorded.Origin, recorded.RunId, recorded.StoredAt));
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(await routes.RecordDrawn(
            new RecordDrawnMediaCommand(drawn, Run, MediaFileKinds.Pdf, "Shorter close.pdf", "application/pdf"), CancellationToken.None)).StatusCode);

        // The media server's report of a file GeekAPI drew changes nothing.
        Assert.Null(Assert.IsType<StagedMedia>(Assert.IsType<OkObjectResult>(await routes.Stored(drawn, CancellationToken.None)).Value).StoredAt);

        Assert.IsType<OkObjectResult>(await routes.DiscardDrawn(drawn, CancellationToken.None));
        Assert.Null(files.Row(drawn));
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsAssignableFrom<ObjectResult>(await routes.DiscardDrawn(drawn, CancellationToken.None)).StatusCode);

        var persons = files.Put(StagedFiles.File(Workspace, stored: false)).Id;
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsAssignableFrom<ObjectResult>(await routes.DiscardDrawn(persons, CancellationToken.None)).StatusCode);
        Assert.NotNull(files.Row(persons));
    }
}
