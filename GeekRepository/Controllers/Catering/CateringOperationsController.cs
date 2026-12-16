using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

[ApiController]
[Route("repo/catering")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringOperationsController(ICateringOperationsStore store) : ControllerBase
{
    [HttpGet("jobs/{id:guid}/haccp")]
    public async Task<IActionResult> ListHaccp(Guid id, CancellationToken ct) =>
        ToAction(await store.ListHaccpLogsAsync(id, ct));

    [HttpPost("jobs/{id:guid}/haccp")]
    public async Task<IActionResult> RecordHaccp(Guid id, [FromBody] RecordHaccpLogCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A temperature log is required.");
        var result = await store.RecordHaccpLogAsync(id, command, ct);
        return result.IsSuccess ? Created($"/repo/catering/jobs/{id}/haccp/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpGet("settings/reminders")]
    public async Task<IActionResult> GetReminders(CancellationToken ct) =>
        ToAction(await store.GetReminderRulesAsync(ct));

    [HttpPut("settings/reminders")]
    public async Task<IActionResult> SaveReminders([FromBody] SaveCateringReminderRulesCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("Reminder rules are required.");
        return ToAction(await store.SaveReminderRulesAsync(command, ct));
    }

    private IActionResult ToAction<T>(Result<T> result)
    {
        if (result.IsSuccess) return Ok(result.Value);
        var message = string.IsNullOrWhiteSpace(result.Error) ? "The catering operations store failed." : result.Error;
        return result.ErrorCode switch
        {
            CateringFailureCodes.NotFound => NotFound(message),
            CateringFailureCodes.InvalidRequest => BadRequest(message),
            CateringFailureCodes.Conflict => Conflict(message),
            _ => StatusCode(StatusCodes.Status503ServiceUnavailable, message),
        };
    }
}
