using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Workspaces;

/// <summary>
/// Internal store endpoints for white-label agency portals, custom domain aliases, billing plans,
/// and workspace automated email alert / scheduled report settings.
/// </summary>
[ApiController]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class AgencyPortalStoreController(IAgencyPortalStore portals) : ControllerBase
{
    public sealed record VerifyAliasRequest(string Host, bool SetPrimary);

    [HttpGet("repo/agency-portals/by-owner/{ownerUserId:guid}")]
    public async Task<IActionResult> GetByOwner(Guid ownerUserId, CancellationToken ct) =>
        ToAction(this, await portals.GetPortalByOwnerAsync(ownerUserId, ct));

    [HttpPut("repo/agency-portals/by-owner/{ownerUserId:guid}")]
    public async Task<IActionResult> Upsert(Guid ownerUserId, [FromBody] UpsertAgencyPortalCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Agency portal settings") : ToAction(this, await portals.UpsertPortalAsync(ownerUserId, command, ct));

    [HttpPut("repo/agency-portals/by-owner/{ownerUserId:guid}/subscription")]
    public async Task<IActionResult> UpdateSubscription(Guid ownerUserId, [FromBody] UpdateAgencySubscriptionCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Subscription update") : ToAction(this, await portals.UpdateSubscriptionAsync(ownerUserId, command, ct));

    [HttpGet("repo/agency-portals/public-brand")]
    public async Task<IActionResult> GetPublicBrand([FromQuery] string host, CancellationToken ct) =>
        ToAction(this, await portals.GetPublicBrandByHostAsync(host ?? "", ct));

    [HttpGet("repo/agency-portals/{portalId:guid}/aliases")]
    public async Task<IActionResult> ListAliases(Guid portalId, CancellationToken ct) =>
        ToAction(this, await portals.ListAliasesAsync(portalId, ct));

    [HttpPost("repo/agency-portals/{portalId:guid}/aliases")]
    public async Task<IActionResult> UpsertAlias(Guid portalId, [FromBody] UpsertPortalAliasCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Custom domain") : ToAction(this, await portals.UpsertAliasAsync(portalId, command, ct));

    [HttpPost("repo/agency-portals/{portalId:guid}/aliases/verify")]
    public async Task<IActionResult> VerifyAlias(Guid portalId, [FromBody] VerifyAliasRequest? req, CancellationToken ct) =>
        req is null ? Missing(this, "Verification request") : ToAction(this, await portals.MarkAliasVerifiedAsync(portalId, req.Host, req.SetPrimary, ct));

    [HttpDelete("repo/agency-portals/{portalId:guid}/aliases/{host}")]
    public async Task<IActionResult> RemoveAlias(Guid portalId, string host, CancellationToken ct) =>
        ToAction(this, await portals.RemoveAliasAsync(portalId, host, ct));

    [HttpGet("repo/workspaces/{workspaceId:guid}/alerts")]
    public async Task<IActionResult> GetAlerts(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await portals.GetAlertSettingsAsync(workspaceId, ct));

    [HttpPut("repo/workspaces/{workspaceId:guid}/alerts")]
    public async Task<IActionResult> UpsertAlerts(Guid workspaceId, [FromBody] UpsertWorkspaceAlertSettingsCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "Alert settings") : ToAction(this, await portals.UpsertAlertSettingsAsync(workspaceId, command, ct));

    [HttpPost("repo/workspaces/{workspaceId:guid}/alerts/report-sent")]
    public async Task<IActionResult> MarkReportSent(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await portals.MarkReportSentAsync(workspaceId, ct));
}
