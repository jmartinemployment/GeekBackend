using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Workspaces;

/// <summary>
/// repo/workspaces/{workspaceId}/brand: internal data routes for Brand Brain profiles, deterministic policy rules, and facts.
/// </summary>
[ApiController]
[Route("repo/workspaces/{workspaceId:guid}/brand")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class BrandBrainController(IBrandBrainStore brand) : ControllerBase
{
    [HttpGet("profiles")]
    public async Task<IActionResult> ListProfiles(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await brand.ListProfilesAsync(workspaceId, ct));

    [HttpGet("profile")]
    public async Task<IActionResult> GetBaseProfile(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await brand.GetBaseProfileAsync(workspaceId, ct));

    [HttpPut("profile")]
    public async Task<IActionResult> UpsertBaseProfile(
        Guid workspaceId, [FromBody] UpsertBrandProfileCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "A brand profile")
            : ToAction(this, await brand.UpsertBaseProfileAsync(workspaceId, command, ct));

    [HttpGet("rules")]
    public async Task<IActionResult> ListPolicyRules(
        Guid workspaceId, [FromQuery] Guid? brandProfileId, [FromQuery] bool activeOnly = true, CancellationToken ct = default) =>
        ToAction(this, await brand.ListPolicyRulesAsync(workspaceId, brandProfileId, activeOnly, ct));

    [HttpPost("rules")]
    public async Task<IActionResult> CreatePolicyRule(
        Guid workspaceId, [FromBody] CreateBrandPolicyRuleCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "A policy rule")
            : ToAction(this, await brand.CreatePolicyRuleAsync(workspaceId, command, ct));

    [HttpDelete("rules/{ruleId:guid}")]
    public async Task<IActionResult> DeletePolicyRule(Guid workspaceId, Guid ruleId, CancellationToken ct) =>
        ToAction(this, await brand.DeletePolicyRuleAsync(workspaceId, ruleId, ct));

    [HttpGet("facts")]
    public async Task<IActionResult> ListFacts(
        Guid workspaceId, [FromQuery] Guid? brandProfileId, [FromQuery] string? status, CancellationToken ct) =>
        ToAction(this, await brand.ListFactsAsync(workspaceId, brandProfileId, status, ct));

    [HttpPost("facts")]
    public async Task<IActionResult> CreateFact(
        Guid workspaceId, [FromBody] CreateBrandFactCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "A brand fact")
            : ToAction(this, await brand.CreateFactAsync(workspaceId, command, ct));

    [HttpPut("facts/{factId:guid}/status")]
    public async Task<IActionResult> UpdateFactStatus(
        Guid workspaceId, Guid factId, [FromBody] UpdateBrandFactStatusCommand? command, CancellationToken ct) =>
        command is null
            ? Missing(this, "A fact status")
            : ToAction(this, await brand.UpdateFactStatusAsync(workspaceId, factId, command, ct));
}
