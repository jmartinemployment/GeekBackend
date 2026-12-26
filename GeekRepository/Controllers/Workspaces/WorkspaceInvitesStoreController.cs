using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Workspaces;

/// <summary>
/// Internal store endpoints for geek_workspaces.workspace_invites.
/// </summary>
[ApiController]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class WorkspaceInvitesStoreController(IWorkspaceInviteStore invites) : ControllerBase
{
    [HttpPost("repo/workspaces/{workspaceId:guid}/invites")]
    public async Task<IActionResult> Create(Guid workspaceId, [FromBody] CreateWorkspaceInviteCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "An invitation") : ToAction(this, await invites.CreateInviteAsync(workspaceId, command, ct));

    [HttpGet("repo/workspaces/{workspaceId:guid}/invites")]
    public async Task<IActionResult> List(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await invites.ListInvitesAsync(workspaceId, ct));

    [HttpDelete("repo/workspaces/{workspaceId:guid}/invites/{inviteId:guid}")]
    public async Task<IActionResult> Revoke(Guid workspaceId, Guid inviteId, CancellationToken ct) =>
        ToAction(this, await invites.RevokeInviteAsync(workspaceId, inviteId, ct));

    [HttpGet("repo/workspace-invites/by-hash/{tokenHash}")]
    public async Task<IActionResult> GetByHash(string tokenHash, CancellationToken ct) =>
        ToAction(this, await invites.GetByTokenHashAsync(tokenHash, ct));

    [HttpPost("repo/workspace-invites/by-hash/{tokenHash}/accept")]
    public async Task<IActionResult> Accept(string tokenHash, [FromBody] AcceptWorkspaceInviteCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "An acceptance request") : ToAction(this, await invites.AcceptInviteAsync(tokenHash, command, ct));
}
