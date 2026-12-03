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

    /// <summary>
    /// Schedules a draft, or moves a scheduled post, to one of the tenant's connected accounts of the post's network, at a time still
    /// ahead. Only a kind that is published can be scheduled. A post already scheduled loses any preparation it had.
    /// </summary>
    Task<Result<HeldPost>> ScheduleAsync(Guid tenantId, Guid heldPostId, ScheduleHeldPostCommand command, CancellationToken ct = default);

    /// <summary>Moves a scheduled post back to draft, without its account, time or preparation.</summary>
    Task<Result<HeldPost>> UnscheduleAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default);

    /// <summary>Deletes a draft or a failed post; conflict for one that is scheduled, being published or published.</summary>
    Task<Result<bool>> DeleteAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default);
}

/// <summary>
/// The sender's side of geek_repurposing.held_posts (GeekAPI's publish scheduler). Its calls name a post by id and carry no tenant:
/// the sender serves every tenant and reads the tenant off the post. Every write is compare-and-set on the post's state, its time and
/// the sender's claim, so a post is sent once.
/// </summary>
public interface IHeldPostSendingStore
{
    /// <summary>Every post waiting for its time or being sent, soonest first.</summary>
    Task<Result<IReadOnlyList<SenderHeldPost>>> ListForSenderAsync(CancellationToken ct = default);

    /// <summary>A scheduled post and its account's tokens, for preparing it before its time. Not found unless still scheduled for that time.</summary>
    Task<Result<HeldPostForSending>> ReadScheduledAsync(Guid heldPostId, ReadScheduledHeldPostCommand command, CancellationToken ct = default);

    /// <summary>Keeps Meta's id for a Reel it was asked to prepare. A conflict when the post moved or was prepared already.</summary>
    Task<Result<HeldPost>> PrepareAsync(Guid heldPostId, PrepareHeldPostCommand command, CancellationToken ct = default);

    /// <summary>One atomic move from scheduled to publishing; a conflict when the post is not scheduled for that time.</summary>
    Task<Result<HeldPostForSending>> ClaimAsync(Guid heldPostId, ClaimHeldPostCommand command, CancellationToken ct = default);

    Task<Result<HeldPost>> RenewClaimAsync(Guid heldPostId, RenewHeldPostClaimCommand command, CancellationToken ct = default);

    /// <summary>Publishing to published or failed, by the sender holding the post; a conflict for any other.</summary>
    Task<Result<HeldPost>> FinishAsync(Guid heldPostId, FinishHeldPostCommand command, CancellationToken ct = default);

    /// <summary>Fails every post whose sender's hold has lapsed; answers the posts failed.</summary>
    Task<Result<IReadOnlyList<HeldPost>>> FailStaleAsync(FailStaleHeldPostsCommand command, CancellationToken ct = default);
}

/// <summary>
/// geek_repurposing.connect_choices: a sign-in's offer of several accounts, held for its tenant to choose from. Every call first
/// deletes the choices that have lapsed, so a lapsed one is not found; taking a choice deletes it, so one is made once.
/// </summary>
public interface IConnectChoiceStore
{
    /// <summary>Holds a sealed offer for the tenant and answers it with its id.</summary>
    Task<Result<HeldConnectChoice>> HoldAsync(Guid tenantId, HoldConnectChoiceCommand command, CancellationToken ct = default);

    /// <summary>The tenant's choice, still waiting; not found once it is made or has lapsed, or when it is another tenant's.</summary>
    Task<Result<HeldConnectChoice>> GetAsync(Guid tenantId, Guid choiceId, CancellationToken ct = default);

    /// <summary>The tenant's choice, deleted as it is read, so only one caller gets it; not found as <see cref="GetAsync"/> is.</summary>
    Task<Result<HeldConnectChoice>> TakeAsync(Guid tenantId, Guid choiceId, CancellationToken ct = default);
}

/// <summary>
/// geek_repurposing.social_accounts. Tenant calls list, connect and disconnect one tenant's accounts and never carry tokens back.
/// The sender's calls read an account's tokens (ciphertext) by id, write renewed ones, and mark an account to be connected again.
/// </summary>
public interface ISocialAccountStore
{
    Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Stores a connected account, or connects the tenant's own again. A conflict when the platform account is another tenant's:
    /// one platform account belongs to one tenant.
    /// </summary>
    Task<Result<SocialAccount>> ConnectAsync(Guid tenantId, ConnectSocialAccountCommand command, CancellationToken ct = default);

    /// <summary>
    /// Deletes the account and moves its scheduled posts back to draft, in one transaction. A conflict while one of its posts is being
    /// sent.
    /// </summary>
    Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid tenantId, Guid accountId, CancellationToken ct = default);

    /// <summary>The tenant's account with its tokens (ciphertext), for revoking them at the platform before a disconnect.</summary>
    Task<Result<SocialAccountTokens>> GetTokensAsync(Guid tenantId, Guid accountId, CancellationToken ct = default);

    /// <summary>The account's tokens (ciphertext), by id, for the sender.</summary>
    Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default);

    /// <summary>Writes renewed tokens if the account is unchanged since they were read; a conflict otherwise.</summary>
    Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default);

    /// <summary>Marks the account to be connected again, saying why.</summary>
    Task<Result<SocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default);
}
