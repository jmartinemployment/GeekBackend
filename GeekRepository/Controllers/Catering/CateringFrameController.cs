using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

/// <summary>repo/catering search and notifications (Sprint 2.1), for GeekAPI only.</summary>
[ApiController]
[Route("repo/catering")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringFrameController(ICateringFrameStore store) : ControllerBase
{
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? q, CancellationToken ct) => ToAction(await store.SearchAsync(q ?? "", ct));

    [HttpPost("notifications")]
    public async Task<IActionResult> Add([FromBody] AddCateringNotificationCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A notification is required.");
        return ToAction(await store.AddNotificationAsync(command, ct));
    }

    [HttpGet("notifications")]
    public async Task<IActionResult> List([FromQuery] string? person, [FromQuery] int? limit, CancellationToken ct) =>
        ToAction(await store.NotificationsAsync(person ?? "", limit ?? 20, ct));

    [HttpPost("notifications/read")]
    public async Task<IActionResult> MarkRead([FromBody] MarkCateringNotificationsReadCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A person is required.");
        return ToAction(await store.MarkReadAsync(command, ct));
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
