using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Repurposing;

/// <summary>
/// Result to HTTP, one way for every repurposing controller, read off the failure's code and never off its wording: a value is 200,
/// invalid_request is 400, not_found is 404, conflict and lock_lost are 409 (the body says which), and any other code is 500 with
/// its message, so a failure the store did not name is never answered as an empty success. A database fault is not a Result at
/// all: the store raises it and the request fails with 500.
/// </summary>
internal static class RepurposingResults
{
    /// <summary>The header GeekAPI sends with every tenant-scoped call: the tenant the signed-in person owns.</summary>
    public const string TenantHeader = "X-Repurposing-Tenant-Id";

    public static IActionResult ToAction<T>(ControllerBase controller, Result<T> result) =>
        result.IsSuccess ? controller.Ok(result.Value) : Failed(controller, result.ErrorCode, result.Error);

    /// <summary>
    /// Reads the tenant a call is for. A call with no tenant, or one that is not a tenant id, is refused 400 and never answered from
    /// "every tenant", so a caller that forgot its tenant fails loudly instead of reading another tenant's rows.
    /// </summary>
    public static bool TryTenant(ControllerBase controller, out Guid tenantId, out IActionResult refusal)
    {
        tenantId = Guid.Empty;
        refusal = null!;
        var raw = controller.Request.Headers[TenantHeader].ToString();
        if (Guid.TryParse(raw, out tenantId) && tenantId != Guid.Empty) return true;

        refusal = controller.BadRequest(new RepurposingRefusal(RepurposingFailureCodes.InvalidRequest, $"{TenantHeader} is required and must be a tenant id."));
        return false;
    }

    public static IActionResult Failed(ControllerBase controller, string? errorCode, string? error)
    {
        var message = string.IsNullOrWhiteSpace(error) ? "The repurposing store refused the call without saying why." : error;
        return errorCode switch
        {
            RepurposingFailureCodes.InvalidRequest => controller.BadRequest(new RepurposingRefusal(errorCode, message)),
            RepurposingFailureCodes.NotFound => controller.NotFound(new RepurposingRefusal(errorCode, message)),
            RepurposingFailureCodes.Conflict or RepurposingFailureCodes.LockLost => controller.Conflict(new RepurposingRefusal(errorCode, message)),
            _ => controller.StatusCode(StatusCodes.Status500InternalServerError, new RepurposingRefusal(errorCode ?? "unnamed", message)),
        };
    }

    public static IActionResult Missing(ControllerBase controller, string what) =>
        controller.BadRequest(new RepurposingRefusal(RepurposingFailureCodes.InvalidRequest, $"{what} is required."));
}

/// <summary>A refusal's body: the code GeekAPI branches on and the message it reports.</summary>
public sealed record RepurposingRefusal(string Code, string Message);
