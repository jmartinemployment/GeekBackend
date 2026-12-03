using GeekApplication.Models.Repurposing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Repurposing;

/// <summary>
/// geek_repurposing's tenants. Every method answers a Result: a request that cannot be right is refused (invalid_request) before
/// the database is touched, a missing row is not_found, and a database fault that is not one of those is raised, not hidden.
/// </summary>
public interface IRepurposingTenantStore
{
    Task<Result<RepurposingTenant>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);

    Task<Result<RepurposingTenant>> GetAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>Conflict when the owner already has a tenant.</summary>
    Task<Result<RepurposingTenant>> CreateAsync(CreateRepurposingTenantCommand command, CancellationToken ct = default);
}

/// <summary>
/// geek_repurposing.repurpose_workflows. Tenant-scoped calls read and write only the given tenant's rows. Worker calls name the
/// workflow by id and are guarded by the worker's lock id: a write whose lock is no longer the workflow's writes nothing and is
/// refused lock_lost.
/// </summary>
public interface IRepurposeWorkflowStore
{
    /// <summary>Stores a queued workflow at the first step its source type runs.</summary>
    Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default);

    Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default);

    /// <summary>The tenant's workflows, newest first.</summary>
    Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default);

    /// <summary>Every workflow a worker should claim or watch after a start: queued, or held (with when the hold lapses).</summary>
    Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default);

    /// <summary>
    /// One atomic claim. A held row whose lease has lapsed is claimed too (its worker stopped), and its open step logs are closed as
    /// interrupted in the same transaction.
    /// </summary>
    Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default);

    Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default);

    Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default);

    Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default);

    /// <summary>Gives a held workflow back as queued and closes its open step logs as interrupted.</summary>
    Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default);

    Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default);

    Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default);

    Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default);

    /// <summary>Every workflow waiting for the media server, oldest wait first.</summary>
    Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default);

    /// <summary>
    /// Fails a workflow whose wait for the media server went on too long, and closes the step's open logs as failed, in one transaction.
    /// A workflow that has moved on (no longer waiting, at another step, or written since the wait began) is a conflict: nothing is written.
    /// </summary>
    Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default);

    /// <summary>Writes the drafts and completes the workflow in one transaction; answers the drafts written.</summary>
    Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default);

    /// <summary>
    /// Whether a media file is still needed: a workflow that has not finished names it as its source or among its cuts, or a post
    /// that has not been published holds it.
    /// </summary>
    Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default);
}

/// <summary>geek_repurposing.workflow_step_logs. A log is started and finished only by the worker holding its workflow.</summary>
public interface IWorkflowStepLogStore
{
    Task<Result<WorkflowStepLog>> StartAsync(Guid workflowId, StartStepLogCommand command, CancellationToken ct = default);

    Task<Result<WorkflowStepLog>> FinishAsync(Guid workflowId, Guid stepLogId, FinishStepLogCommand command, CancellationToken ct = default);

    /// <summary>One tenant's logs for a workflow, in order; only those after <paramref name="afterSeq"/> when it is given.</summary>
    Task<Result<IReadOnlyList<WorkflowStepLog>>> ListAsync(Guid tenantId, Guid workflowId, long? afterSeq, int limit, CancellationToken ct = default);
}

/// <summary>geek_repurposing.ctas: one tenant's CTA library, the addresses a long-form article may link to.</summary>
public interface IRepurposingCtaStore
{
    /// <summary>The tenant's CTAs by label; only those offered now when <paramref name="activeOnly"/>.</summary>
    Task<Result<IReadOnlyList<RepurposingCta>>> ListAsync(Guid tenantId, bool activeOnly, int limit, CancellationToken ct = default);

    Task<Result<RepurposingCta>> GetAsync(Guid tenantId, Guid ctaId, CancellationToken ct = default);

    Task<Result<RepurposingCta>> CreateAsync(Guid tenantId, SaveRepurposingCtaCommand command, CancellationToken ct = default);

    /// <summary>Replaces the CTA whole. not_found for another tenant's.</summary>
    Task<Result<RepurposingCta>> UpdateAsync(Guid tenantId, Guid ctaId, SaveRepurposingCtaCommand command, CancellationToken ct = default);

    /// <summary>Deletes it. Nothing references a CTA by id, so an article that carries its address keeps it.</summary>
    Task<Result<bool>> DeleteAsync(Guid tenantId, Guid ctaId, CancellationToken ct = default);
}

/// <summary>geek_repurposing.held_posts, one tenant at a time. Step 1 edits and deletes drafts; Step 6 adds scheduling.</summary>
public interface IHeldPostStore
{
    /// <summary>The tenant's posts, newest first; only those in <paramref name="status"/> when it is given.</summary>
    Task<Result<IReadOnlyList<HeldPost>>> ListAsync(Guid tenantId, string? status, int limit, CancellationToken ct = default);

    Task<Result<HeldPost>> GetAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default);

    /// <summary>Conflict when the post is no longer a draft.</summary>
    Task<Result<HeldPost>> UpdateDraftAsync(Guid tenantId, Guid heldPostId, UpdateHeldPostDraftCommand command, CancellationToken ct = default);

    /// <summary>Deletes a draft or a failed post; conflict for one that is scheduled, being published or published.</summary>
    Task<Result<bool>> DeleteAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default);
}
