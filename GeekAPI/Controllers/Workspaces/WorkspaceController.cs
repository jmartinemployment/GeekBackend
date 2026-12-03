using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// api/workspace: the signed-in person's workspace, which Content Creator's runs and Publishing's posts both belong to. Content Creator's
/// scope or Geek-Social-v2's. A workspace is made only by the explicit sign-up, never on the way past a read.
/// </summary>
[ApiController]
[Route("api/workspace")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class WorkspaceController(IWorkspaceStore workspaces, RepurposingRagAccess rag) : ControllerBase
{
    public sealed record CreateWorkspaceRequest(string? Name);

    /// <summary>The person's workspace and whether it may use the RAG library; 404 not_found before the sign-up.</summary>
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        if (OwnerId(User) is not { } owner) return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        var workspace = await workspaces.GetByOwnerAsync(owner, ct);
        return workspace.IsSuccess ? Ok(new { workspace = workspace.Value, ragAccess = rag.Allows(owner) }) : Failure(this, workspace.Error, workspace.ErrorCode);
    }

    /// <summary>The sign-up: makes the person's one workspace. 409 conflict when they already have one.</summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateWorkspaceRequest? request, CancellationToken ct)
    {
        if (OwnerId(User) is not { } owner) return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        var created = await workspaces.CreateAsync(new CreateWorkspaceCommand(owner, request?.Name ?? ""), ct);
        return created.IsSuccess ? Ok(new { workspace = created.Value, ragAccess = rag.Allows(owner) }) : Failure(this, created.Error, created.ErrorCode);
    }
}
