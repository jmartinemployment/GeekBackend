using System.Security.Claims;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// What the workspace, Content Creator multi-agent and Publishing routes share: the caller's workspace, found from the token's subject
/// and never taken from the request, so one workspace can never name another's rows; and a failure answered with its message and its
/// code, read off the code alone. A code nobody named is 503, never a quiet success.
/// </summary>
internal static class StoreAnswers
{
    /// <summary>The HTTP status a failure code is answered with.</summary>
    public static int StatusFor(string? code) => code switch
    {
        StoreFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
        StoreFailureCodes.Forbidden => StatusCodes.Status403Forbidden,
        StoreFailureCodes.NotFound => StatusCodes.Status404NotFound,
        StoreFailureCodes.Conflict
            or StoreFailureCodes.LockLost
            or PublishingFailureCodes.AwaitingYouTubeUrl => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status503ServiceUnavailable,
    };

    public static ObjectResult Failure(ControllerBase controller, string? error, string? code) =>
        controller.StatusCode(StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });

    public static IActionResult Answer<T>(ControllerBase controller, Result<T> result) =>
        result.IsSuccess ? controller.Ok(result.Value) : Failure(controller, result.Error, result.ErrorCode);

    /// <summary>The signed-in person's user id, from the token's subject; null when it is not one.</summary>
    public static Guid? OwnerId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty ? id : null;

    /// <summary>Optional request header naming the active workspace when a user belongs to multiple workspaces.</summary>
    public const string WorkspaceIdHeader = "X-Workspace-Id";

    /// <summary>Human-readable actor label from JWT claims, never empty.</summary>
    public static string ActorDisplayName(ClaimsPrincipal user, Guid userId)
    {
        var label = user.FindFirstValue("name")
            ?? user.FindFirstValue("preferred_username")
            ?? user.FindFirstValue("email")
            ?? user.FindFirstValue(ClaimTypes.Email)
            ?? user.FindFirstValue(ClaimTypes.Name);
        if (!string.IsNullOrWhiteSpace(label))
        {
            var trimmed = label.Trim();
            return trimmed.Length > 160 ? trimmed[..160] : trimmed;
        }

        return $"User {userId.ToString("D")[..8]}";
    }

    /// <summary>Signed-in user's email claim when present.</summary>
    public static string? ActorEmail(ClaimsPrincipal user)
    {
        var raw = user.FindFirstValue("email") ?? user.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return trimmed.Length > 256 ? trimmed[..256] : trimmed;
    }

    /// <summary>
    /// Parses the optional <see cref="WorkspaceIdHeader"/> header. Missing or empty header yields <c>null</c> (default workspace);
    /// a malformed non-UUID value fails closed with 400 InvalidRequest.
    /// </summary>
    public static bool TryRequestedWorkspaceId(ControllerBase controller, out Guid? workspaceId, out IActionResult? refusal)
    {
        workspaceId = null;
        refusal = null;
        var raw = controller.Request?.Headers[WorkspaceIdHeader].ToString();
        if (string.IsNullOrWhiteSpace(raw)) return true;

        if (!Guid.TryParse(raw.Trim(), out var parsed) || parsed == Guid.Empty)
        {
            refusal = Failure(controller, "The X-Workspace-Id header must be a valid workspace UUID.", StoreFailureCodes.InvalidRequest);
            return false;
        }

        workspaceId = parsed;
        return true;
    }

    /// <summary>
    /// The workspace the signed-in person owns, or the refusal to answer with: 403 when the token's subject is not a user id, 403 with
    /// the sign-up named when the person has no workspace yet, and the store's own failure otherwise.
    /// </summary>
    public static async Task<(Workspace? Workspace, Guid Owner, IActionResult? Refusal)> WorkspaceOfAsync(
        ControllerBase controller, IWorkspaceStore workspaces, CancellationToken ct)
    {
        if (OwnerId(controller.User) is not { } owner)
            return (null, Guid.Empty, Failure(controller, "The token's subject is not a user id.", StoreFailureCodes.Forbidden));
        var workspace = await workspaces.GetByOwnerAsync(owner, ct);
        if (workspace.IsSuccess) return (workspace.Value!, owner, null);
        return workspace.ErrorCode == StoreFailureCodes.NotFound
            ? (null, owner, Failure(controller, "Create your workspace first.", StoreFailureCodes.Forbidden))
            : (null, owner, Failure(controller, workspace.Error, workspace.ErrorCode));
    }

    /// <summary>
    /// Resolves the signed-in user's workspace and membership role (multi-member RBAC) and verifies <paramref name="permission"/>.
    /// Honors an explicit <see cref="WorkspaceIdHeader"/> only after proving the user is a member of that workspace (fail closed 403 otherwise).
    /// Falls back to owner lookup only when <paramref name="members"/> is omitted by legacy unit tests.
    /// </summary>
    public static async Task<(Workspace? Workspace, WorkspaceMember? Member, Guid UserId, IActionResult? Refusal)> WorkspaceMemberOfAsync(
        ControllerBase controller,
        IWorkspaceStore workspaces,
        IWorkspaceMemberStore? members,
        WorkspacePermission permission,
        CancellationToken ct)
    {
        if (OwnerId(controller.User) is not { } userId)
            return (null, null, Guid.Empty, Failure(controller, "The token's subject is not a user id.", StoreFailureCodes.Forbidden));

        if (!TryRequestedWorkspaceId(controller, out var requestedWorkspaceId, out var headerRefusal))
            return (null, null, userId, headerRefusal);

        if (members is not null)
        {
            var membership = requestedWorkspaceId is { } explicitWorkspaceId
                ? await members.GetMembershipForUserInWorkspaceAsync(userId, explicitWorkspaceId, ct)
                : await members.GetMembershipForUserAsync(userId, ct);
            if (!membership.IsSuccess)
            {
                if (membership.ErrorCode == StoreFailureCodes.NotFound)
                {
                    var message = requestedWorkspaceId is not null
                        ? "You do not have access to the requested workspace."
                        : "Create your workspace first.";
                    return (null, null, userId, Failure(controller, message, StoreFailureCodes.Forbidden));
                }
                return (null, null, userId, Failure(controller, membership.Error, membership.ErrorCode));
            }

            var member = membership.Value!.Member;
            if (!WorkspaceRbac.Allows(member.Role, permission))
                return (null, member, userId, Failure(controller, WorkspaceRbac.RefusalFor(member.Role, permission), StoreFailureCodes.Forbidden));

            return (membership.Value.Workspace, member, userId, null);
        }

        var owned = await workspaces.GetByOwnerAsync(userId, ct);
        if (!owned.IsSuccess)
        {
            return owned.ErrorCode == StoreFailureCodes.NotFound
                ? (null, null, userId, Failure(controller, "Create your workspace first.", StoreFailureCodes.Forbidden))
                : (null, null, userId, Failure(controller, owned.Error, owned.ErrorCode));
        }

        if (requestedWorkspaceId is { } targetId && owned.Value!.Id != targetId)
            return (null, null, userId, Failure(controller, "You do not have access to the requested workspace.", StoreFailureCodes.Forbidden));

        var syntheticOwner = new WorkspaceMember(Guid.Empty, owned.Value!.Id, userId, WorkspaceRoles.Owner, userId, owned.Value.CreatedAt);
        return (owned.Value, syntheticOwner, userId, null);
    }
}
