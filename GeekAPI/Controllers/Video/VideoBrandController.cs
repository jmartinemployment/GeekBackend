using GeekAPI.Auth;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Video;

/// <summary>
/// Workspace tenant brand settings (<c>GET/PUT /api/geek-video/brand</c>) and unauthenticated
/// white-label host theme lookup (<c>GET /api/geek-video/public/theme?host=...</c>).
/// </summary>
[ApiController]
[Route("api/geek-video")]
[Authorize(Policy = VideoAuthConstants.ManagePolicy)]
public sealed class VideoBrandController(
    IVideoRepositoryClient repo,
    IWorkspaceStore workspaces,
    IWorkspaceMemberStore? members = null) : ControllerBase
{
    [HttpGet("brand")]
    public async Task<IActionResult> GetBrand(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await repo.GetBrandAsync(workspace!.Id, ct));
    }

    [HttpPut("brand")]
    public async Task<IActionResult> UpsertBrand([FromBody] UpsertTenantBrandCommand? command, CancellationToken ct)
    {
        if (command is null)
            return Failure(this, "A brand payload is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await repo.UpsertBrandAsync(workspace!.Id, command, ct));
    }

    /// <summary>
    /// Pre-login white-label theme lookup by request host (custom domain or <c>&lt;slug&gt;.geek-video.geekatyourspot.com</c>).
    /// Returns only safe public branding fields via <see cref="PublicTenantThemeDto"/>.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("public/theme")]
    public async Task<IActionResult> GetPublicTheme([FromQuery] string? host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            return Failure(this, "A host query parameter is required.", VideoFailureCodes.InvalidRequest);

        var canonicalHost = VideoBrandRules.CanonicalHost(host);
        if (canonicalHost is null)
            return Failure(this, "The host query parameter is not a valid hostname.", VideoFailureCodes.InvalidRequest);

        return Answer(this, await repo.ResolveBrandByHostAsync(canonicalHost, ct));
    }
}
