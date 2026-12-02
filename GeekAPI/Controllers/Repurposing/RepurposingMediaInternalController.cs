using GeekAPI.Auth;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Repurposing;

/// <summary>
/// The media server's calls into GeekAPI (api/repurposing/internal/*). ApiKeyMiddleware authenticates every X-API-Key on an internal
/// path, and a caller's key opens every such route, so each route here checks that the caller is the media server's own
/// (<see cref="RepurposingMediaSettings.Caller"/>) and refuses any other with 403: the RAG library's key, on the same VPS, does not open
/// them. A store that cannot answer is said (503), never read as "not referenced", so the server's sweep deletes nothing then.
/// </summary>
[ApiController]
[Route("api/repurposing/internal")]
public sealed class RepurposingMediaInternalController(
    IRepurposingTenantStore tenants,
    IRepurposeWorkflowStore workflows,
    IRepurposeProgressNotifier notifier) : ControllerBase
{
    /// <summary>What the media server reports. Only <see cref="MediaStoredEvent"/> exists until transcription and slicing are built.</summary>
    public sealed record MediaEvent(string? Type, Guid? TenantId, Guid? MediaId);

    /// <summary>An upload finished and is on disk under its tenant.</summary>
    public const string MediaStoredEvent = "media_stored";

    [HttpPost("media-events")]
    public async Task<IActionResult> MediaEvents([FromBody] MediaEvent? report, CancellationToken ct)
    {
        if (NotTheMediaServer() is { } refusal) return refusal;
        if (report is null) return Refuse(StatusCodes.Status400BadRequest, "A report is required.", RepurposingFailureCodes.InvalidRequest);
        if (report.TenantId is not { } tenantId || tenantId == Guid.Empty)
            return Refuse(StatusCodes.Status400BadRequest, "A report names its tenant.", RepurposingFailureCodes.InvalidRequest);

        switch (report.Type)
        {
            case MediaStoredEvent:
            {
                if (report.MediaId is not { } mediaId || mediaId == Guid.Empty)
                    return Refuse(StatusCodes.Status400BadRequest, "A stored file names its id.", RepurposingFailureCodes.InvalidRequest);

                var tenant = await tenants.GetAsync(tenantId, ct);
                if (!tenant.IsSuccess) return Refuse(RepurposingController.StatusFor(tenant.ErrorCode), tenant.Error ?? "The tenant could not be read.", tenant.ErrorCode);

                await notifier.MediaStoredAsync(tenantId, mediaId, ct);
                return Accepted();
            }
            default:
                return Refuse(StatusCodes.Status400BadRequest, $"\"{report.Type}\" is not a report GeekAPI takes.", RepurposingFailureCodes.InvalidRequest);
        }
    }

    /// <summary>Whether a run that has not finished, or a post that has not been published, still uses the file. The sweep asks before every delete.</summary>
    [HttpGet("media/{tenantId:guid}/{mediaId:guid}/referenced")]
    public async Task<IActionResult> Referenced(Guid tenantId, Guid mediaId, CancellationToken ct)
    {
        if (NotTheMediaServer() is { } refusal) return refusal;
        var reference = await workflows.IsMediaReferencedAsync(tenantId, mediaId, ct);
        return reference.IsSuccess
            ? Ok(new { referenced = reference.Value!.Referenced })
            : Refuse(RepurposingController.StatusFor(reference.ErrorCode), reference.Error ?? "Whether the file is used could not be read.", reference.ErrorCode);
    }

    private IActionResult? NotTheMediaServer() =>
        HttpContext.Items[ApiCallerKeys.CallerItem] as string == RepurposingMediaSettings.Caller
            ? null
            : Refuse(StatusCodes.Status403Forbidden, "Only the media server's key opens these routes.", RepurposingFailureCodes.Forbidden);

    private ObjectResult Refuse(int status, string error, string? code) => StatusCode(status, new { error, code });
}
