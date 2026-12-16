using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.HttpClients;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Geek-Cater businesses (portals). Portal creation is restricted to platform SuperUsers (and the automated SaaS
/// purchase webhook in CateringSaasController). Members list their authorized portals from their token claims, while
/// SuperUsers can list and switch into every portal.
/// </summary>
[ApiController]
[Route("api/catering/businesses")]
[Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
public sealed class CateringBusinessesController(
    ICateringBusinessStore store,
    IGeekOAuthCateringMemberships memberships,
    ILogger<CateringBusinessesController> logger,
    CateringPortalProvisioner? provisioner = null,
    CateringPortalAliasService? aliasService = null,
    CateringBusinessContext? active = null) : ControllerBase
{
    public sealed record MyBusiness(Guid Id, string Name, string Slug, IReadOnlyList<string> Scopes);
    public sealed record AddAliasBody(string? Host, bool IsPrimary = false);
    public sealed record VerifyAliasBody(bool SetPrimary = false);

    /// <summary>
    /// SuperUser-only portal provisioning: runs the same scripted DNN-style setup as SaaS purchase provisioning.
    /// Grants catering.admin to the owner user or issues a GeekOAuth staff admin invitation for command.OwnerEmail.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = CateringAuthConstants.SuperUserPolicy)]
    public async Task<IActionResult> Create([FromBody] ProvisionCateringBusinessCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A business is required.");
        if (!CateringMemberships.IsSuperUser(User)) return Forbid();
        var userId = User.FindFirstValue("sub");
        if (string.IsNullOrEmpty(userId)) return Forbid();

        var runner = provisioner ?? new CateringPortalProvisioner(store, memberships,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<CateringPortalProvisioner>.Instance);
        var ownerUserId = string.IsNullOrWhiteSpace(command.OwnerEmail) ? userId : null;
        var result = await runner.ProvisionAsync(command, ownerUserId, command.OwnerEmail, idempotencyKey: null, actorUserId: userId, ct);
        if (!result.IsSuccess)
        {
            return result.ErrorCode switch
            {
                CateringFailureCodes.InvalidRequest => BadRequest(result.Error),
                CateringFailureCodes.Conflict => Conflict(result.Error),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result.Error),
            };
        }
        return Created($"/api/catering/businesses/{result.Value!.Provisioned.Business.Id}", result.Value!.Provisioned);
    }

    /// <summary>SuperUser host console: lists every caterer portal across the platform.</summary>
    [HttpGet]
    [Authorize(Policy = CateringAuthConstants.SuperUserPolicy)]
    public async Task<IActionResult> ListAll(CancellationToken ct)
    {
        if (!CateringMemberships.IsSuperUser(User)) return Forbid();
        var all = await store.ListAllAsync(ct);
        return all.IsSuccess ? Ok(all.Value) : StatusCode(StatusCodes.Status503ServiceUnavailable, all.Error);
    }

    /// <summary>The businesses in the caller's token (or all businesses for a SuperUser), for the portal switcher and nav.</summary>
    [HttpGet("mine")]
    public async Task<IActionResult> Mine(CancellationToken ct)
    {
        if (CateringMemberships.IsSuperUser(User))
        {
            var all = await store.ListAllAsync(ct);
            if (all.IsSuccess)
            {
                var heldForSuper = CateringMemberships.From(User);
                return Ok(all.Value!.Select(b => new MyBusiness(
                    b.Id,
                    b.Name,
                    b.Slug,
                    heldForSuper.TryGetValue(b.Id, out var s) && s.Count > 0
                        ? s.Append(CateringAuthConstants.AdminScope).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList()
                        : [CateringAuthConstants.AdminScope])));
            }
        }
        var held = CateringMemberships.From(User);
        if (held.Count == 0) return Ok(Array.Empty<MyBusiness>());
        var found = await store.GetManyAsync(held.Keys.ToList(), ct);
        if (!found.IsSuccess) return StatusCode(StatusCodes.Status503ServiceUnavailable, found.Error);
        return Ok(found.Value!.Select(b => new MyBusiness(b.Id, b.Name, b.Slug, held[b.Id].Order(StringComparer.Ordinal).ToList())));
    }

    /// <summary>Lists custom DNN Parent Portal Aliases (e.g. order.xyzcatering.com) for the active business.</summary>
    [HttpGet("aliases")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> ListAliases(CancellationToken ct)
    {
        if (active?.BusinessId is not { } businessId) return Forbid();
        var svc = aliasService ?? new CateringPortalAliasService(store);
        var result = await svc.ListAsync(businessId, ct);
        return result.IsSuccess ? Ok(result.Value) : StatusCode(StatusCodes.Status503ServiceUnavailable, result.Error);
    }

    /// <summary>Registers a custom Portal Alias domain for the active business and returns DNS verification records.</summary>
    [HttpPost("aliases")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> AddAlias([FromBody] AddAliasBody? body, CancellationToken ct)
    {
        if (active?.BusinessId is not { } businessId) return Forbid();
        if (string.IsNullOrWhiteSpace(body?.Host)) return BadRequest("A custom domain is required.");
        var svc = aliasService ?? new CateringPortalAliasService(store);
        var result = await svc.AddAsync(businessId, body.Host, body.IsPrimary, ct);
        if (!result.IsSuccess)
        {
            return result.ErrorCode switch
            {
                CateringFailureCodes.InvalidRequest => BadRequest(result.Error),
                CateringFailureCodes.Conflict => Conflict(result.Error),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result.Error),
            };
        }
        return Ok(result.Value);
    }

    /// <summary>Verifies DNS propagation for a custom Portal Alias (SuperUser may force-verify in controlled environments).</summary>
    [HttpPost("aliases/{host}/verify")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> VerifyAlias(string host, [FromBody] VerifyAliasBody? body, CancellationToken ct)
    {
        if (active?.BusinessId is not { } businessId) return Forbid();
        var svc = aliasService ?? new CateringPortalAliasService(store);
        var result = await svc.VerifyAsync(businessId, host, body?.SetPrimary ?? false, forceVerify: CateringMemberships.IsSuperUser(User), ct);
        if (!result.IsSuccess)
        {
            return result.ErrorCode switch
            {
                CateringFailureCodes.NotFound => NotFound(result.Error),
                CateringFailureCodes.InvalidRequest => BadRequest(result.Error),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result.Error),
            };
        }
        return Ok(result.Value);
    }

    [HttpDelete("aliases/{host}")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> RemoveAlias(string host, CancellationToken ct)
    {
        if (active?.BusinessId is not { } businessId) return Forbid();
        var svc = aliasService ?? new CateringPortalAliasService(store);
        var result = await svc.RemoveAsync(businessId, host, ct);
        if (!result.IsSuccess)
            return result.ErrorCode == CateringFailureCodes.NotFound ? NotFound(result.Error) : BadRequest(result.Error);
        return NoContent();
    }
}
