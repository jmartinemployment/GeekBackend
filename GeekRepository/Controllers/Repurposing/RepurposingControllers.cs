using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Repurposing.RepurposingResults;

namespace GeekRepository.Controllers.Repurposing;

/// <summary>
/// repo/repurposing/tenants: Geek-Social-v2's tenants. GeekAPI finds the signed-in person's tenant by their sub, and makes one only
/// on an explicit sign-up, never by reading.
/// </summary>
[ApiController]
[Route("repo/repurposing/tenants")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposingTenantsController(IRepurposingTenantStore tenants) : ControllerBase
{
    /// <summary>404 when the person has no tenant yet.</summary>
    [HttpGet("by-owner/{ownerUserId:guid}")]
    public async Task<IActionResult> GetByOwner(Guid ownerUserId, CancellationToken ct) =>
        ToAction(this, await tenants.GetByOwnerAsync(ownerUserId, ct));

    [HttpGet("{tenantId:guid}")]
    public async Task<IActionResult> Get(Guid tenantId, CancellationToken ct) =>
        ToAction(this, await tenants.GetAsync(tenantId, ct));

    /// <summary>409 when the person already has a tenant.</summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateRepurposingTenantCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A tenant") : ToAction(this, await tenants.CreateAsync(command, ct));
}

/// <summary>
/// repo/repurposing/workflows: one tenant's workflows, named by the X-Repurposing-Tenant-Id header on every call. The media
/// server's reports arrive here too, through GeekAPI, because they carry the tenant the file belongs to.
/// </summary>
[ApiController]
[Route("repo/repurposing/workflows")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposeWorkflowsController(IRepurposeWorkflowStore workflows, IWorkflowStepLogStore stepLogs) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateRepurposeWorkflowCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A workflow") : ToAction(this, await workflows.CreateAsync(tenantId, command, ct));
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int limit = RepurposingLimits.DefaultListLimit, CancellationToken ct = default)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await workflows.ListAsync(tenantId, limit, ct));
    }

    [HttpGet("{workflowId:guid}")]
    public async Task<IActionResult> Get(Guid workflowId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await workflows.GetAsync(tenantId, workflowId, ct));
    }

    /// <summary>The workflow's timeline, in order; only the logs after <paramref name="after"/> when a page is catching up.</summary>
    [HttpGet("{workflowId:guid}/step-logs")]
    public async Task<IActionResult> StepLogs(Guid workflowId, [FromQuery] long? after, [FromQuery] int limit = RepurposingLimits.MaxListLimit, CancellationToken ct = default)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await stepLogs.ListAsync(tenantId, workflowId, after, limit, ct));
    }

    [HttpPost("{workflowId:guid}/vps-completed")]
    public async Task<IActionResult> VpsCompleted(Guid workflowId, [FromBody] ResumeAfterVpsCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "The media server's report") : ToAction(this, await workflows.ResumeAfterVpsAsync(tenantId, workflowId, command, ct));
    }

    [HttpPost("{workflowId:guid}/vps-failed")]
    public async Task<IActionResult> VpsFailed(Guid workflowId, [FromBody] FailAfterVpsCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "The media server's report") : ToAction(this, await workflows.FailAfterVpsAsync(tenantId, workflowId, command, ct));
    }
}

/// <summary>
/// repo/repurposing/worker: GeekAPI's orchestrator worker. Its calls name a workflow by id and carry the worker's lock id, which
/// guards every write; they carry no tenant, because the worker serves every tenant and reads the tenant off the workflow it claims.
/// </summary>
[ApiController]
[Route("repo/repurposing/worker")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposeWorkerController(IRepurposeWorkflowStore workflows, IWorkflowStepLogStore stepLogs) : ControllerBase
{
    [HttpGet("recoverable")]
    public async Task<IActionResult> Recoverable(CancellationToken ct) =>
        ToAction(this, await workflows.ListRecoverableAsync(ct));

    [HttpGet("vps-waits")]
    public async Task<IActionResult> VpsWaits(CancellationToken ct) =>
        ToAction(this, await workflows.ListVpsWaitsAsync(ct));

    [HttpPost("workflows/{workflowId:guid}/expire-vps-wait")]
    public async Task<IActionResult> ExpireVpsWait(Guid workflowId, [FromBody] ExpireVpsWaitCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The wait") : ToAction(this, await workflows.ExpireVpsWaitAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/claim")]
    public async Task<IActionResult> Claim(Guid workflowId, [FromBody] ClaimWorkflowCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A claim") : ToAction(this, await workflows.ClaimAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/renew")]
    public async Task<IActionResult> Renew(Guid workflowId, [FromBody] RenewWorkflowLockCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A renewal") : ToAction(this, await workflows.RenewLockAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/advance")]
    public async Task<IActionResult> Advance(Guid workflowId, [FromBody] AdvanceWorkflowCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "An advance") : ToAction(this, await workflows.AdvanceAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/wait-for-vps")]
    public async Task<IActionResult> WaitForVps(Guid workflowId, [FromBody] WaitForVpsCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A step") : ToAction(this, await workflows.WaitForVpsAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/release")]
    public async Task<IActionResult> Release(Guid workflowId, [FromBody] ReleaseWorkflowCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A release") : ToAction(this, await workflows.ReleaseAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/fail")]
    public async Task<IActionResult> Fail(Guid workflowId, [FromBody] FailWorkflowCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A failure") : ToAction(this, await workflows.FailAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/complete")]
    public async Task<IActionResult> Complete(Guid workflowId, [FromBody] CompleteWorkflowCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A completion") : ToAction(this, await workflows.CompleteWithHeldPostsAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/step-logs")]
    public async Task<IActionResult> StartStepLog(Guid workflowId, [FromBody] StartStepLogCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A step log") : ToAction(this, await stepLogs.StartAsync(workflowId, command, ct));

    [HttpPost("workflows/{workflowId:guid}/step-logs/{stepLogId:guid}/finish")]
    public async Task<IActionResult> FinishStepLog(Guid workflowId, Guid stepLogId, [FromBody] FinishStepLogCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A finish") : ToAction(this, await stepLogs.FinishAsync(workflowId, stepLogId, command, ct));
}

/// <summary>repo/repurposing/held-posts: one tenant's planner: its drafts read, edited and deleted, and its posts scheduled and unscheduled.</summary>
[ApiController]
[Route("repo/repurposing/held-posts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposingHeldPostsController(IHeldPostStore heldPosts) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] int limit = RepurposingLimits.DefaultListLimit, CancellationToken ct = default)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await heldPosts.ListAsync(tenantId, status, limit, ct));
    }

    [HttpGet("{heldPostId:guid}")]
    public async Task<IActionResult> Get(Guid heldPostId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await heldPosts.GetAsync(tenantId, heldPostId, ct));
    }

    [HttpPatch("{heldPostId:guid}")]
    public async Task<IActionResult> UpdateDraft(Guid heldPostId, [FromBody] UpdateHeldPostDraftCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "An edit") : ToAction(this, await heldPosts.UpdateDraftAsync(tenantId, heldPostId, command, ct));
    }

    [HttpDelete("{heldPostId:guid}")]
    public async Task<IActionResult> Delete(Guid heldPostId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await heldPosts.DeleteAsync(tenantId, heldPostId, ct));
    }

    [HttpPost("{heldPostId:guid}/schedule")]
    public async Task<IActionResult> Schedule(Guid heldPostId, [FromBody] ScheduleHeldPostCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "An account and a time") : ToAction(this, await heldPosts.ScheduleAsync(tenantId, heldPostId, command, ct));
    }

    [HttpPost("{heldPostId:guid}/unschedule")]
    public async Task<IActionResult> Unschedule(Guid heldPostId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await heldPosts.UnscheduleAsync(tenantId, heldPostId, ct));
    }
}

/// <summary>repo/repurposing/accounts: one tenant's connected accounts. A list never carries tokens; only GeekAPI's revoke reads them.</summary>
[ApiController]
[Route("repo/repurposing/accounts")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposingAccountsController(ISocialAccountStore accounts) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await accounts.ListAsync(tenantId, ct));
    }

    /// <summary>409 when the platform account is another tenant's.</summary>
    [HttpPost]
    public async Task<IActionResult> Connect([FromBody] ConnectSocialAccountCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "An account") : ToAction(this, await accounts.ConnectAsync(tenantId, command, ct));
    }

    [HttpGet("{accountId:guid}/tokens")]
    public async Task<IActionResult> Tokens(Guid accountId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await accounts.GetTokensAsync(tenantId, accountId, ct));
    }

    /// <summary>The account deleted and its scheduled posts moved back to draft; 409 while one of its posts is being sent.</summary>
    [HttpDelete("{accountId:guid}")]
    public async Task<IActionResult> Disconnect(Guid accountId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await accounts.DisconnectAsync(tenantId, accountId, ct));
    }
}

/// <summary>
/// repo/repurposing/connect-choices: a sign-in's offer of several accounts, held for one tenant to choose from. The offer is GeekAPI's
/// ciphertext; this side keeps it and never reads it. Every call deletes the lapsed choices first; taking a choice deletes it.
/// </summary>
[ApiController]
[Route("repo/repurposing/connect-choices")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposingConnectChoicesController(IConnectChoiceStore choices) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Hold([FromBody] HoldConnectChoiceCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A choice") : ToAction(this, await choices.HoldAsync(tenantId, command, ct));
    }

    /// <summary>404 once the choice is made or has lapsed, and for another tenant's.</summary>
    [HttpGet("{choiceId:guid}")]
    public async Task<IActionResult> Get(Guid choiceId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await choices.GetAsync(tenantId, choiceId, ct));
    }

    /// <summary>The choice, deleted as it is read: one caller gets it, any other 404.</summary>
    [HttpPost("{choiceId:guid}/take")]
    public async Task<IActionResult> Take(Guid choiceId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await choices.TakeAsync(tenantId, choiceId, ct));
    }
}

/// <summary>
/// repo/repurposing/sender: GeekAPI's publish scheduler. Its calls name a post or an account by id and carry no tenant, because the
/// sender serves every tenant; every write is guarded by the post's state and time, or by the sender's claim.
/// </summary>
[ApiController]
[Route("repo/repurposing/sender")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposingSenderController(IHeldPostSendingStore posts, ISocialAccountStore accounts) : ControllerBase
{
    [HttpGet("held-posts")]
    public async Task<IActionResult> List(CancellationToken ct) =>
        ToAction(this, await posts.ListForSenderAsync(ct));

    [HttpPost("held-posts/{heldPostId:guid}/read")]
    public async Task<IActionResult> Read(Guid heldPostId, [FromBody] ReadScheduledHeldPostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The post's time") : ToAction(this, await posts.ReadScheduledAsync(heldPostId, command, ct));

    [HttpPost("held-posts/{heldPostId:guid}/prepare")]
    public async Task<IActionResult> Prepare(Guid heldPostId, [FromBody] PrepareHeldPostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The preparation") : ToAction(this, await posts.PrepareAsync(heldPostId, command, ct));

    [HttpPost("held-posts/{heldPostId:guid}/claim")]
    public async Task<IActionResult> Claim(Guid heldPostId, [FromBody] ClaimHeldPostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A claim") : ToAction(this, await posts.ClaimAsync(heldPostId, command, ct));

    [HttpPost("held-posts/{heldPostId:guid}/renew")]
    public async Task<IActionResult> Renew(Guid heldPostId, [FromBody] RenewHeldPostClaimCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A renewal") : ToAction(this, await posts.RenewClaimAsync(heldPostId, command, ct));

    [HttpPost("held-posts/{heldPostId:guid}/finish")]
    public async Task<IActionResult> Finish(Guid heldPostId, [FromBody] FinishHeldPostCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "An outcome") : ToAction(this, await posts.FinishAsync(heldPostId, command, ct));

    [HttpPost("held-posts/fail-stale")]
    public async Task<IActionResult> FailStale([FromBody] FailStaleHeldPostsCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A failure") : ToAction(this, await posts.FailStaleAsync(command, ct));

    [HttpGet("accounts/{accountId:guid}/tokens")]
    public async Task<IActionResult> Tokens(Guid accountId, CancellationToken ct) =>
        ToAction(this, await accounts.GetTokensForSenderAsync(accountId, ct));

    [HttpPost("accounts/{accountId:guid}/renew")]
    public async Task<IActionResult> RenewTokens(Guid accountId, [FromBody] RenewSocialAccountCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "The renewed tokens") : ToAction(this, await accounts.RenewAsync(accountId, command, ct));

    [HttpPost("accounts/{accountId:guid}/needs-reconnect")]
    public async Task<IActionResult> NeedsReconnect(Guid accountId, [FromBody] SocialAccountProblemCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Why") : ToAction(this, await accounts.MarkNeedsReconnectAsync(accountId, command, ct));
}

/// <summary>repo/repurposing/ctas: one tenant's CTA library, the addresses a long-form article may link to.</summary>
[ApiController]
[Route("repo/repurposing/ctas")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposingCtasController(IRepurposingCtaStore ctas) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] bool activeOnly = false, [FromQuery] int limit = RepurposingLimits.MaxListLimit, CancellationToken ct = default)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await ctas.ListAsync(tenantId, activeOnly, limit, ct));
    }

    [HttpGet("{ctaId:guid}")]
    public async Task<IActionResult> Get(Guid ctaId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await ctas.GetAsync(tenantId, ctaId, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SaveRepurposingCtaCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A CTA") : ToAction(this, await ctas.CreateAsync(tenantId, command, ct));
    }

    [HttpPut("{ctaId:guid}")]
    public async Task<IActionResult> Update(Guid ctaId, [FromBody] SaveRepurposingCtaCommand? command, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A CTA") : ToAction(this, await ctas.UpdateAsync(tenantId, ctaId, command, ct));
    }

    [HttpDelete("{ctaId:guid}")]
    public async Task<IActionResult> Delete(Guid ctaId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await ctas.DeleteAsync(tenantId, ctaId, ct));
    }
}

/// <summary>repo/repurposing/media: whether a file on the media server is still needed, asked before the sweep deletes it.</summary>
[ApiController]
[Route("repo/repurposing/media")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class RepurposingMediaController(IRepurposeWorkflowStore workflows) : ControllerBase
{
    [HttpGet("{mediaId:guid}/referenced")]
    public async Task<IActionResult> Referenced(Guid mediaId, CancellationToken ct)
    {
        if (!TryTenant(this, out var tenantId, out var refusal)) return refusal;
        return ToAction(this, await workflows.IsMediaReferencedAsync(tenantId, mediaId, ct));
    }
}
