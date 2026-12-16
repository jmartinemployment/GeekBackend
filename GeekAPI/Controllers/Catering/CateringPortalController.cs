using GeekAPI.Auth;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

[ApiController]
[Route("api/catering/portal")]
[Authorize(Policy = CateringAuthConstants.AdminPolicy)]
public sealed class CateringPortalController(ICateringPortalStore store) : ControllerBase
{
    [HttpGet("settings")]
    public async Task<IActionResult> GetSettings(CancellationToken ct) =>
        ToAction(await store.GetSettingsAsync(ct));

    [HttpPut("settings")]
    public async Task<IActionResult> SaveSettings([FromBody] SaveCateringPortalSettingsCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Portal settings are required.");
        return ToAction(await store.SaveSettingsAsync(command, ct));
    }

    [HttpGet("pages")]
    public async Task<IActionResult> ListPages(CancellationToken ct) =>
        ToAction(await store.ListPagesAsync(ct));

    [HttpPost("pages")]
    public async Task<IActionResult> CreatePage([FromBody] SaveCateringPortalPageCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A portal page is required.");
        var result = await store.SavePageAsync(null, null, command, ct);
        return result.IsSuccess ? Created($"/api/catering/portal/pages/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpPut("pages/{id:guid}")]
    public async Task<IActionResult> UpdatePage(Guid id, [FromBody] SaveCateringPortalPageCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A portal page is required.");
        uint? expectedVersion = null;
        if (Request.Headers.TryGetValue("If-Match", out var raw) && uint.TryParse(raw.ToString().Trim().Trim('"'), out var parsed))
            expectedVersion = parsed;
        return ToAction(await store.SavePageAsync(id, expectedVersion, command, ct));
    }

    [HttpDelete("pages/{id:guid}")]
    public async Task<IActionResult> DeletePage(Guid id, CancellationToken ct) =>
        ToAction(await store.DeletePageAsync(id, ct));

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The portal request failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
