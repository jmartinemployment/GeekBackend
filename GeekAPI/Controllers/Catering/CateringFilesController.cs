using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Signed upload and view links for the active business's files (P1.5). Drivers upload proof photos and signatures; admins upload
/// menu photos and logos; any staff member may view their own business's files. GeekAPI never carries the bytes. Every upload is
/// recorded before its link is handed out, so the business's retention reaches it; admins set that retention.
/// </summary>
[ApiController]
[Route("api/catering/files")]
[Authorize(Policy = CateringAuthConstants.AnyStaffPolicy)]
public sealed class CateringFilesController(
    CateringFileStorage storage,
    ICateringFileStore files,
    CateringBusinessContext active,
    IAuthorizationService authorization) : ControllerBase
{
    public sealed record UploadRequest(string? Purpose, string? ContentType);

    [HttpPost("uploads")]
    public async Task<IActionResult> StartUpload([FromBody] UploadRequest? request, CancellationToken ct)
    {
        if (!storage.IsConfigured) return StatusCode(StatusCodes.Status503ServiceUnavailable, "File storage is not set up.");
        if (request?.Purpose is null || !CateringFileStorage.Purposes.TryGetValue(request.Purpose, out var purpose))
            return BadRequest($"Purpose must be one of: {string.Join(", ", CateringFileStorage.Purposes.Keys)}.");
        if (request.ContentType is null || !purpose.ContentTypes.Contains(request.ContentType, StringComparer.Ordinal))
            return BadRequest($"A {purpose.Name} must be one of: {string.Join(", ", purpose.ContentTypes)}.");

        var policy = purpose.GuestVisible ? CateringAuthConstants.AdminPolicy : CateringAuthConstants.DriverPolicy;
        if (!(await authorization.AuthorizeAsync(User, null, policy)).Succeeded) return Forbid();

        var upload = storage.StartUpload(active.BusinessId!.Value, purpose, request.ContentType)!;
        var recorded = await files.RecordAsync(new RecordCateringFileCommand(upload.Key, purpose.Name), ct);
        if (!recorded.IsSuccess)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "The upload could not be recorded, so no link was issued. Try again.");
        return Ok(upload);
    }

    [HttpGet("view")]
    public IActionResult View([FromQuery] string? key)
    {
        if (!storage.IsConfigured) return StatusCode(StatusCodes.Status503ServiceUnavailable, "File storage is not set up.");
        var view = storage.View(active.BusinessId!.Value, key);
        return view is { } v ? Ok(new { url = v.Url, expiresAt = v.ExpiresAt }) : NotFound("That file does not exist.");
    }

    /// <summary>How long delivery proof photos and signatures are kept. <c>days</c> is null when they are kept forever.</summary>
    [HttpGet("retention")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> GetRetention(CancellationToken ct) => ToAction(await files.GetRetentionAsync(ct));

    /// <summary>Sets the retention in days, or clears it with null to keep files forever. Menu photos and logos are never affected.</summary>
    [HttpPut("retention")]
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    public async Task<IActionResult> SetRetention([FromBody] CateringFileRetention? retention, CancellationToken ct)
    {
        if (retention is null) return BadRequest("A retention is required.");
        return ToAction(await files.SetRetentionAsync(retention, ct));
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(result.Error),
            CateringFailureCodes.InvalidRequest => BadRequest(result.Error),
            CateringFailureCodes.Conflict => Conflict(result.Error),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, result.Error),
        };
    }
}
