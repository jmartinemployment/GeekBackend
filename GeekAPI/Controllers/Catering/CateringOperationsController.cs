using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

[ApiController]
[Route("api/catering")]
public sealed class CateringOperationsController(ICateringOperationsStore store) : ControllerBase
{
    [Authorize(Policy = CateringAuthConstants.KitchenOrDriverPolicy)]
    [HttpGet("jobs/{id:guid}/haccp")]
    public async Task<IActionResult> ListHaccp(Guid id, CancellationToken ct) =>
        ToAction(await store.ListHaccpLogsAsync(id, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenOrDriverPolicy)]
    [PublishCateringChange("HaccpLogged", JobIdFrom.Route, CateringLiveEvents.Kitchen, CateringLiveEvents.Drive)]
    [HttpPost("jobs/{id:guid}/haccp")]
    public async Task<IActionResult> RecordHaccp(Guid id, [FromBody] RecordHaccpLogCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A temperature log is required.");
        var actor = User.FindFirstValue("name") ?? User.FindFirstValue("email") ?? User.FindFirstValue("sub");
        var result = await store.RecordHaccpLogAsync(id, command with { RecordedBy = actor }, ct);
        return result.IsSuccess ? Created($"/api/catering/jobs/{id}/haccp/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpGet("settings/reminders")]
    public async Task<IActionResult> GetReminders(CancellationToken ct) =>
        ToAction(await store.GetReminderRulesAsync(ct));

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("settings/reminders")]
    public async Task<IActionResult> SaveReminders([FromBody] SaveCateringReminderRulesCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Reminder rules are required.");
        return ToAction(await store.SaveReminderRulesAsync(command, ct));
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The catering request failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
