using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Workspaces;

/// <summary>
/// Result to HTTP, one way for every workspace, Content Creator and Publishing store controller, read off the failure's code and never off its wording: a value is 200,
/// invalid_request is 400, not_found is 404, conflict and lock_lost are 409 (the body says which), and any other code is 500 with
/// its message, so a failure the store did not name is never answered as an empty success. A database fault is not a Result at
/// all: the store raises it and the request fails with 500.
/// </summary>
internal static class StoreResults
{
    /// <summary>The header GeekAPI sends with every workspace-scoped call: the workspace the signed-in person owns.</summary>
    public const string WorkspaceHeader = "X-Workspace-Id";

    public static IActionResult ToAction<T>(ControllerBase controller, Result<T> result) =>
        result.IsSuccess ? controller.Ok(result.Value) : Failed(controller, result.ErrorCode, result.Error);

    /// <summary>
    /// Reads the workspace a call is for. A call with no workspace, or one that is not a workspace id, is refused 400 and never answered from
    /// "every workspace", so a caller that forgot its workspace fails loudly instead of reading another workspace's rows.
    /// </summary>
    public static bool TryWorkspace(ControllerBase controller, out Guid workspaceId, out IActionResult refusal)
    {
        workspaceId = Guid.Empty;
        refusal = null!;
        var raw = controller.Request.Headers[WorkspaceHeader].ToString();
        if (Guid.TryParse(raw, out workspaceId) && workspaceId != Guid.Empty) return true;

        refusal = controller.BadRequest(new StoreRefusal(StoreFailureCodes.InvalidRequest, $"{WorkspaceHeader} is required and must be a workspace id."));
        return false;
    }

    public static IActionResult Failed(ControllerBase controller, string? errorCode, string? error)
    {
        var message = string.IsNullOrWhiteSpace(error) ? "The store refused the call without saying why." : error;
        return errorCode switch
        {
            StoreFailureCodes.InvalidRequest => controller.BadRequest(new StoreRefusal(errorCode, message)),
            StoreFailureCodes.NotFound => controller.NotFound(new StoreRefusal(errorCode, message)),
            StoreFailureCodes.Conflict or StoreFailureCodes.LockLost => controller.Conflict(new StoreRefusal(errorCode, message)),
            _ => controller.StatusCode(StatusCodes.Status500InternalServerError, new StoreRefusal(errorCode ?? "unnamed", message)),
        };
    }

    public static IActionResult Missing(ControllerBase controller, string what) =>
        controller.BadRequest(new StoreRefusal(StoreFailureCodes.InvalidRequest, $"{what} is required."));
}

/// <summary>A refusal's body: the code GeekAPI branches on and the message it reports.</summary>
public sealed record StoreRefusal(string Code, string Message);
