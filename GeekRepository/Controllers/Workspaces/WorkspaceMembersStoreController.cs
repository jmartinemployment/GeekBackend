using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Workspaces;

/// <summary>
/// repo/workspaces/members: multi-member workspace lookup and membership management.
/// </summary>
[ApiController]
[Route("repo/workspaces")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class WorkspaceMembersStoreController(IWorkspaceMemberStore members) : ControllerBase
{
    [HttpGet("by-member/{userId:guid}")]
    public async Task<IActionResult> GetByMember(Guid userId, CancellationToken ct) =>
        ToAction(this, await members.GetMembershipForUserAsync(userId, ct));

    [HttpGet("by-member/{userId:guid}/all")]
    public async Task<IActionResult> ListByMember(Guid userId, CancellationToken ct) =>
        ToAction(this, await members.ListMembershipsForUserAsync(userId, ct));

    [HttpGet("{workspaceId:guid}/by-member/{userId:guid}")]
    public async Task<IActionResult> GetByMemberInWorkspace(Guid workspaceId, Guid userId, CancellationToken ct) =>
        ToAction(this, await members.GetMembershipForUserInWorkspaceAsync(userId, workspaceId, ct));

    [HttpPost("client")]
    public async Task<IActionResult> CreateClientWorkspace([FromBody] CreateClientWorkspaceCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A client workspace") : ToAction(this, await members.CreateAdditionalWorkspaceAsync(command, ct));

    [HttpGet("{workspaceId:guid}/members")]
    public async Task<IActionResult> List(Guid workspaceId, CancellationToken ct) =>
        ToAction(this, await members.ListMembersAsync(workspaceId, ct));

    [HttpPut("{workspaceId:guid}/members")]
    public async Task<IActionResult> Upsert(Guid workspaceId, [FromBody] UpsertWorkspaceMemberCommand? command, CancellationToken ct) =>
        command is null ? Missing(this, "A workspace member") : ToAction(this, await members.UpsertMemberAsync(workspaceId, command, ct));

    [HttpDelete("{workspaceId:guid}/members/{userId:guid}")]
    public async Task<IActionResult> Remove(Guid workspaceId, Guid userId, CancellationToken ct) =>
        ToAction(this, await members.RemoveMemberAsync(workspaceId, userId, ct));
}
