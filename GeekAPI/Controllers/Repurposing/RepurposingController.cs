using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Controllers.Social;
using GeekAPI.HttpClients;
using GeekAPI.Services.Repurposing;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Repurposing;

/// <summary>
/// Geek-Social-v2's routes (api/repurposing/*). Every one needs geek-social-v2.manage. The tenant is always the one the signed-in
/// person owns, found from the token's subject and never taken from the request, so one tenant can never name another's rows; a
/// tenant is made only by the explicit sign-up, never on the way past a read. A failure is answered with its message and its code.
/// </summary>
[ApiController]
[Route("api/repurposing")]
[Authorize(Policy = RepurposingAuthConstants.ManagePolicy)]
public sealed class RepurposingController(
    IRepurposingTenantStore tenants,
    IRepurposeWorkflowStore workflows,
    IWorkflowStepLogStore stepLogs,
    IRepurposingCtaStore ctas,
    IHeldPostStore heldPosts,
    RepurposeWorkflowStarter starter,
    RepurposingRagAccess rag) : ControllerBase
{
    // ----- Tenant -----

    public sealed record CreateTenantRequest(string? Name);

    /// <summary>The person's workspace and whether it may use the RAG library; 404 not_found before the sign-up.</summary>
    [HttpGet("tenant")]
    public async Task<IActionResult> GetTenant(CancellationToken ct)
    {
        if (OwnerId() is not { } owner) return NoSubject();
        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        return tenant.IsSuccess ? Ok(new { tenant = tenant.Value, ragAccess = rag.Allows(owner) }) : Failure(tenant.Error, tenant.ErrorCode);
    }

    /// <summary>The sign-up: makes the person's one workspace. 409 conflict when they already have one.</summary>
    [HttpPost("tenant")]
    public async Task<IActionResult> CreateTenant([FromBody] CreateTenantRequest? request, CancellationToken ct)
    {
        if (OwnerId() is not { } owner) return NoSubject();
        var created = await tenants.CreateAsync(new CreateRepurposingTenantCommand(owner, request?.Name ?? ""), ct);
        return created.IsSuccess ? Ok(new { tenant = created.Value, ragAccess = rag.Allows(owner) }) : Failure(created.Error, created.ErrorCode);
    }

    // ----- Workflows -----

    [HttpPost("workflows")]
    public async Task<IActionResult> StartWorkflow([FromBody] StartRepurposeRequest? request, CancellationToken ct)
    {
        var (tenantId, owner, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await starter.StartAsync(tenantId, owner, request, ct));
    }

    [HttpGet("workflows")]
    public async Task<IActionResult> ListWorkflows([FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await workflows.ListAsync(tenantId, Limit(limit), ct));
    }

    [HttpGet("workflows/{workflowId:guid}")]
    public async Task<IActionResult> GetWorkflow(Guid workflowId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await workflows.GetAsync(tenantId, workflowId, ct));
    }

    /// <summary>The workflow's timeline in order; only the logs after <paramref name="after"/> when a page is catching up.</summary>
    [HttpGet("workflows/{workflowId:guid}/step-logs")]
    public async Task<IActionResult> StepLogs(Guid workflowId, [FromQuery] long? after, [FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await stepLogs.ListAsync(tenantId, workflowId, after, limit ?? RepurposingLimits.MaxListLimit, ct));
    }

    // ----- CTA library -----

    [HttpGet("ctas")]
    public async Task<IActionResult> ListCtas([FromQuery] bool activeOnly, [FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await ctas.ListAsync(tenantId, activeOnly, limit ?? RepurposingLimits.MaxListLimit, ct));
    }

    [HttpGet("ctas/{ctaId:guid}")]
    public async Task<IActionResult> GetCta(Guid ctaId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await ctas.GetAsync(tenantId, ctaId, ct));
    }

    [HttpPost("ctas")]
    public async Task<IActionResult> CreateCta([FromBody] SaveRepurposingCtaCommand? command, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure("A CTA is required.", RepurposingFailureCodes.InvalidRequest) : Answer(await ctas.CreateAsync(tenantId, command, ct));
    }

    [HttpPut("ctas/{ctaId:guid}")]
    public async Task<IActionResult> UpdateCta(Guid ctaId, [FromBody] SaveRepurposingCtaCommand? command, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure("A CTA is required.", RepurposingFailureCodes.InvalidRequest) : Answer(await ctas.UpdateAsync(tenantId, ctaId, command, ct));
    }

    [HttpDelete("ctas/{ctaId:guid}")]
    public async Task<IActionResult> DeleteCta(Guid ctaId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await ctas.DeleteAsync(tenantId, ctaId, ct));
    }

    // ----- Held posts -----

    [HttpGet("held-posts")]
    public async Task<IActionResult> ListHeldPosts([FromQuery] string? status, [FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await heldPosts.ListAsync(tenantId, status, Limit(limit), ct));
    }

    [HttpGet("held-posts/{heldPostId:guid}")]
    public async Task<IActionResult> GetHeldPost(Guid heldPostId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await heldPosts.GetAsync(tenantId, heldPostId, ct));
    }

    [HttpPatch("held-posts/{heldPostId:guid}")]
    public async Task<IActionResult> UpdateHeldPost(Guid heldPostId, [FromBody] UpdateHeldPostDraftCommand? command, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return command is null
            ? Failure("A draft is required.", RepurposingFailureCodes.InvalidRequest)
            : Answer(await heldPosts.UpdateDraftAsync(tenantId, heldPostId, command, ct));
    }

    [HttpDelete("held-posts/{heldPostId:guid}")]
    public async Task<IActionResult> DeleteHeldPost(Guid heldPostId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await heldPosts.DeleteAsync(tenantId, heldPostId, ct));
    }

    // ----- Shared -----

    private Guid? OwnerId() =>
        Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty ? id : null;

    /// <summary>The tenant the signed-in person owns, or the refusal to answer with. No tenant yet is 403 with the sign-up named.</summary>
    private async Task<(Guid TenantId, Guid Owner, IActionResult? Refusal)> TenantAsync(CancellationToken ct)
    {
        if (OwnerId() is not { } owner) return (Guid.Empty, Guid.Empty, NoSubject());
        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        if (tenant.IsSuccess) return (tenant.Value!.Id, owner, null);
        return tenant.ErrorCode == RepurposingFailureCodes.NotFound
            ? (Guid.Empty, owner, Failure("Create your Geek-Social-v2 workspace first.", RepurposingFailureCodes.Forbidden))
            : (Guid.Empty, owner, Failure(tenant.Error, tenant.ErrorCode));
    }

    private IActionResult NoSubject() => Failure("The token's subject is not a user id.", RepurposingFailureCodes.Forbidden);

    private static int Limit(int? limit) => limit ?? RepurposingLimits.DefaultListLimit;

    private IActionResult Answer<T>(Result<T> result) => result.IsSuccess ? Ok(result.Value) : Failure(result.Error, result.ErrorCode);

    private ObjectResult Failure(string? error, string? code) =>
        StatusCode(StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });

    /// <summary>The HTTP status a failure code is answered with. A code nobody named is 503, never a quiet success.</summary>
    internal static int StatusFor(string? code) => code switch
    {
        RepurposingFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
        RepurposingFailureCodes.Forbidden => StatusCodes.Status403Forbidden,
        RepurposingFailureCodes.NotFound => StatusCodes.Status404NotFound,
        RepurposingFailureCodes.Conflict or RepurposingFailureCodes.LockLost => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status503ServiceUnavailable,
    };
}

/// <summary>
/// The RAG owner's Content Creator projects, to start a run from (api/repurposing/rag-projects). 403 for every other workspace. The
/// project reads are Content Creator's own and raise on a store fault, which <see cref="StoreFailureIsSaidAttribute"/> answers 503.
/// </summary>
[ApiController]
[Route("api/repurposing/rag-projects")]
[Authorize(Policy = RepurposingAuthConstants.ManagePolicy)]
[StoreFailureIsSaid]
public sealed class RepurposingRagProjectsController(
    IRepurposingTenantStore tenants,
    RepurposingRagAccess rag,
    IGccOwnProjectRepository ownProjects,
    HttpGccRepository projects) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        return Ok(new { projects = await ownProjects.ListAsync(owner.ToString(), ct) });
    }

    /// <summary>The project's long-form pages a run may start from. Each page's address is checked when a run is started from it.</summary>
    [HttpGet("{projectId:guid}/pages")]
    public async Task<IActionResult> Pages(Guid projectId, CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        if (await ownProjects.GetAsync(projectId, owner.ToString(), ct) is null)
            return StatusCode(StatusCodes.Status404NotFound, new { error = "That project is not one of yours.", code = RepurposingFailureCodes.NotFound });

        var pages = (await projects.ListProjectArtifactsAsync(projectId, ct))
            .Where(RepurposeWorkflowStarter.IsLongFormPage)
            .OrderBy(page => page.Name, StringComparer.OrdinalIgnoreCase)
            .Select(page => new { page.Id, page.Type, page.Name, WrittenAt = page.LatestVersionAtUtc ?? page.CreatedAtUtc });
        return Ok(new { pages });
    }

    private async Task<(Guid Owner, IActionResult? Refusal)> RagOwnerAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var owner) || owner == Guid.Empty)
            return (Guid.Empty, Refuse(StatusCodes.Status403Forbidden, "The token's subject is not a user id.", RepurposingFailureCodes.Forbidden));
        if (!rag.Allows(owner))
            return (owner, Refuse(StatusCodes.Status403Forbidden, "The RAG library is not available to this workspace.", RepurposingFailureCodes.Forbidden));

        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        if (tenant.IsSuccess) return (owner, null);
        return tenant.ErrorCode == RepurposingFailureCodes.NotFound
            ? (owner, Refuse(StatusCodes.Status403Forbidden, "Create your Geek-Social-v2 workspace first.", RepurposingFailureCodes.Forbidden))
            : (owner, Refuse(RepurposingController.StatusFor(tenant.ErrorCode), tenant.Error ?? "Your workspace could not be read.", tenant.ErrorCode));
    }

    private ObjectResult Refuse(int status, string error, string? code) => StatusCode(status, new { error, code });
}
