using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Controllers.Repurposing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// repo/repurposing/* turns a store's answer into HTTP one way, off the failure's code and never its wording, and refuses a
/// tenant-scoped call that does not name its tenant before the store is asked anything.
/// </summary>
public sealed class RepurposingControllerTests
{
    private static readonly Guid Tenant = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly Guid Workflow = Guid.Parse("88888888-8888-8888-8888-888888888888");

    /// <summary>A store whose every call answers the same failure, or, with no code, a workflow.</summary>
    private sealed class AnsweringStore(string? failureCode) : IRepurposeWorkflowStore, IWorkflowStepLogStore
    {
        public int Calls { get; private set; }

        private Result<T> Answer<T>()
        {
            Calls++;
            return failureCode is null
                ? throw new InvalidOperationException("Only GetAsync answers a value in these tests.")
                : Result<T>.Failure($"refused with {failureCode}", failureCode);
        }

        public Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default)
        {
            if (failureCode is not null) return Task.FromResult(Answer<RepurposeWorkflow>());
            Calls++;
            return Task.FromResult(Result<RepurposeWorkflow>.Success(new RepurposeWorkflow(
                workflowId, tenantId, RepurposeSourceTypes.Text, null, null, null, null, "text", null, RepurposeWorkflowStatuses.Queued,
                RepurposeWorkflowSteps.IngestionAgent, null, null, null, null, [], null, null, null, null,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null)));
        }

        public Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<RepurposeWorkflow>>());
        public Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<RecoverableWorkflow>>());
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<VpsWait>>());
        public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default) => Task.FromResult(Answer<WorkflowClaim>());
        public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) => Task.FromResult(Answer<WorkflowLease>());
        public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default) => Task.FromResult(Answer<RepurposeWorkflow>());
        public Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<HeldPost>>());
        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default) => Task.FromResult(Answer<MediaReference>());
        public Task<Result<WorkflowStepLog>> StartAsync(Guid workflowId, StartStepLogCommand command, CancellationToken ct = default) => Task.FromResult(Answer<WorkflowStepLog>());
        public Task<Result<WorkflowStepLog>> FinishAsync(Guid workflowId, Guid stepLogId, FinishStepLogCommand command, CancellationToken ct = default) => Task.FromResult(Answer<WorkflowStepLog>());
        public Task<Result<IReadOnlyList<WorkflowStepLog>>> ListAsync(Guid tenantId, Guid workflowId, long? afterSeq, int limit, CancellationToken ct = default) => Task.FromResult(Answer<IReadOnlyList<WorkflowStepLog>>());
    }

    private static RepurposeWorkflowsController Workflows(AnsweringStore store, string? tenantHeader)
    {
        var context = new DefaultHttpContext();
        if (tenantHeader is not null) context.Request.Headers["X-Repurposing-Tenant-Id"] = tenantHeader;
        return new RepurposeWorkflowsController(store, store) { ControllerContext = new ControllerContext { HttpContext = context } };
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-tenant")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task A_call_that_does_not_name_its_tenant_is_refused_before_the_store_is_asked(string? header)
    {
        var store = new AnsweringStore(null);

        var answer = await Workflows(store, header).Get(Workflow, CancellationToken.None);

        var refused = Assert.IsType<BadRequestObjectResult>(answer);
        Assert.Equal(RepurposingFailureCodes.InvalidRequest, Assert.IsType<RepurposingRefusal>(refused.Value).Code);
        Assert.Equal(0, store.Calls);
    }

    [Fact]
    public async Task A_value_is_200_and_is_read_for_the_named_tenant()
    {
        var answer = await Workflows(new AnsweringStore(null), Tenant.ToString()).Get(Workflow, CancellationToken.None);

        var ok = Assert.IsType<OkObjectResult>(answer);
        Assert.Equal(Tenant, Assert.IsType<RepurposeWorkflow>(ok.Value).TenantId);
    }

    [Theory]
    [InlineData(RepurposingFailureCodes.InvalidRequest, StatusCodes.Status400BadRequest)]
    [InlineData(RepurposingFailureCodes.NotFound, StatusCodes.Status404NotFound)]
    [InlineData(RepurposingFailureCodes.Conflict, StatusCodes.Status409Conflict)]
    [InlineData(RepurposingFailureCodes.LockLost, StatusCodes.Status409Conflict)]
    [InlineData("store_unavailable", StatusCodes.Status500InternalServerError)]
    public async Task A_failure_is_answered_by_its_code_with_the_code_in_the_body(string code, int status)
    {
        var answer = await Workflows(new AnsweringStore(code), Tenant.ToString()).Get(Workflow, CancellationToken.None);

        var result = Assert.IsAssignableFrom<ObjectResult>(answer);
        Assert.Equal(status, result.StatusCode);
        var refusal = Assert.IsType<RepurposingRefusal>(result.Value);
        Assert.Equal(code, refusal.Code);
        Assert.Equal($"refused with {code}", refusal.Message);
    }

    [Fact]
    public async Task A_worker_call_without_a_body_is_refused_before_the_store_is_asked()
    {
        var store = new AnsweringStore(null);
        var worker = new RepurposeWorkerController(store, store) { ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() } };

        var answer = await worker.Claim(Workflow, null, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(answer);
        Assert.Equal(0, store.Calls);
    }
}
