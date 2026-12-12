using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

/// <summary>repo/catering/files — the active business's file records and retention (P1.5).</summary>
[ApiController]
[Route("repo/catering/files")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringFilesController(ICateringFileStore store) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Record([FromBody] RecordCateringFileCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A file is required.");
        return ToAction(await store.RecordAsync(command, ct));
    }

    [HttpGet("retention")]
    public async Task<IActionResult> GetRetention(CancellationToken ct) => ToAction(await store.GetRetentionAsync(ct));

    [HttpPut("retention")]
    public async Task<IActionResult> SetRetention([FromBody] CateringFileRetention? retention, CancellationToken ct)
    {
        if (retention is null) return BadRequest("A retention is required.");
        return ToAction(await store.SetRetentionAsync(retention, ct));
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The catering store failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
