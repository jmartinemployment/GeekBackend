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

    [Fact]
    public async Task A_worker_call_without_a_body_is_refused_before_the_store_is_asked()
    {
        var store = new AnsweringStore(null);
        var worker = new AgentRunWorkerStoreController(store, store) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var answer = await worker.Claim(Run, null, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(answer);
        Assert.Equal(0, store.Calls);
    }
}
