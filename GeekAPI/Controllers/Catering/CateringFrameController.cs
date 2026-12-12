using System.Security.Claims;
using GeekAPI.Auth;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>The staff frame (Sprint 2.1): search across the active business, and each person's notifications.</summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.AnyStaffPolicy)]
public sealed class CateringFrameController(ICateringFrameStore store) : ControllerBase
{
    [HttpGet("search")]
    public async Task<IActionResult> Search([FromQuery] string? q, CancellationToken ct) => ToAction(await store.SearchAsync(q ?? "", ct));

    [HttpGet("notifications")]
    public async Task<IActionResult> Notifications([FromQuery] int? limit, CancellationToken ct) =>
        Person is { } person ? ToAction(await store.NotificationsAsync(person, limit ?? 20, ct)) : Forbid();

    [HttpPost("notifications/{id:guid}/read")]
    public async Task<IActionResult> MarkRead(Guid id, CancellationToken ct) =>
        Person is { } person ? ToAction(await store.MarkReadAsync(new MarkCateringNotificationsReadCommand(person, id), ct)) : Forbid();

    [HttpPost("notifications/read")]
    public async Task<IActionResult> MarkAllRead(CancellationToken ct) =>
        Person is { } person ? ToAction(await store.MarkReadAsync(new MarkCateringNotificationsReadCommand(person, null), ct)) : Forbid();

    /// <summary>The signed-in person: their GeekOAuth subject.</summary>
    private string? Person => User.FindFirstValue("sub") is { Length: > 0 } sub ? sub : null;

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
