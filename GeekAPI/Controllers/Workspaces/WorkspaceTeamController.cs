using GeekAPI.Auth;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// api/workspace/members: team roster and role management for the signed-in user's workspace.
/// Only owners and admins may add, update, or remove members; client guests never see team settings.
/// </summary>
[ApiController]
[Route("api/workspace/members")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class WorkspaceTeamController(IWorkspaceStore workspaces, IWorkspaceMemberStore members) : ControllerBase
{
    public sealed record UpsertMemberRequest(Guid? UserId, string? Role);

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await members.ListMembersAsync(workspace!.Id, ct));
    }

    [HttpPut]
    public async Task<IActionResult> Upsert([FromBody] UpsertMemberRequest? request, CancellationToken ct)
    {
        var (workspace, actor, actorUserId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageMembers, ct);
        if (refusal is not null) return refusal;

        if (request is null || request.UserId is not { } targetUserId || targetUserId == Guid.Empty)
            return Failure(this, "A valid member userId is required.", StoreFailureCodes.InvalidRequest);

        var role = request.Role?.Trim() ?? "";
        if (role == WorkspaceRoles.Owner && actor!.Role != WorkspaceRoles.Owner)
            return Failure(this, "Only a workspace owner can assign the owner role.", StoreFailureCodes.Forbidden);

        var command = new UpsertWorkspaceMemberCommand(targetUserId, role, actorUserId);
        if (WorkspaceMemberLimits.Problem(command) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        return Answer(this, await members.UpsertMemberAsync(workspace!.Id, command, ct));
    }

    [HttpDelete("{userId:guid}")]
    public async Task<IActionResult> Remove(Guid userId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageMembers, ct);
        if (refusal is not null) return refusal;
        if (userId == Guid.Empty) return Failure(this, "A valid userId is required.", StoreFailureCodes.InvalidRequest);

        return Answer(this, await members.RemoveMemberAsync(workspace!.Id, userId, ct));
    }
}
