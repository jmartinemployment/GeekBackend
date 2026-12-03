using System.Security.Claims;
using GeekAPI.Auth;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Controllers.Publishing.Hubs;

/// <summary>
/// Publishing's live updates at <c>/hubs/publishing</c>. The server only sends: PostUpdated and PostRemoved, each one object of ids and
/// a state, never text; the app reads what changed through GeekAPI's routes. A connection joins the group of the workspace its
/// signed-in person owns, found from the token's subject when it connects; there is no join method a client can call, so a connection
/// never names a workspace. A person with no workspace yet is refused, so the screen shows the failure instead of sitting quiet. The
/// hub is mapped to close a connection when its token expires, so a connection never outlives the sign-in it was opened with.
/// </summary>
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class PublishingHub(IWorkspaceStore workspaces, ILogger<PublishingHub> logger) : Hub
{
    public const string Path = "/hubs/publishing";

    /// <summary>The SignalR group of one workspace's connections.</summary>
    public static string WorkspaceGroup(Guid workspaceId) => $"workspace:{workspaceId:N}";

    public override async Task OnConnectedAsync()
    {
        var subject = Context.User?.FindFirstValue("sub") ?? Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!Guid.TryParse(subject, out var owner) || owner == Guid.Empty)
            throw new HubException("The token's subject is not a user id.");

        var workspace = await workspaces.GetByOwnerAsync(owner, Context.ConnectionAborted).ConfigureAwait(false);
        if (!workspace.IsSuccess)
        {
            if (workspace.ErrorCode != StoreFailureCodes.NotFound)
                logger.LogError("Publishing could not find the workspace for a live connection: {Code}. {Error}", workspace.ErrorCode, workspace.Error);
            throw new HubException(workspace.ErrorCode == StoreFailureCodes.NotFound
                ? "Create your Geek-Social-v2 workspace before connecting."
                : "Geek-Social-v2 could not find your workspace just now. Try again.");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, WorkspaceGroup(workspace.Value!.Id)).ConfigureAwait(false);
        await base.OnConnectedAsync().ConfigureAwait(false);
    }
}
