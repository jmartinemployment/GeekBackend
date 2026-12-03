using System.Security.Claims;
using GeekApplication.Interfaces.Workspaces;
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
        StoreFailureCodes.Conflict or StoreFailureCodes.LockLost => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status503ServiceUnavailable,
    };

    public static ObjectResult Failure(ControllerBase controller, string? error, string? code) =>
        controller.StatusCode(StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });

    public static IActionResult Answer<T>(ControllerBase controller, Result<T> result) =>
        result.IsSuccess ? controller.Ok(result.Value) : Failure(controller, result.Error, result.ErrorCode);

    /// <summary>The signed-in person's user id, from the token's subject; null when it is not one.</summary>
    public static Guid? OwnerId(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty ? id : null;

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
}
