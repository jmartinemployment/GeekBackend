using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Drive on a desktop (blueprint Sprint 9.5): the local day's deliveries, who drives each and in which vehicle, and the order of the
/// stops. Sales and the kitchen dispatch; a driver's phone reads its own list from the production routes.
/// </summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
public sealed class CateringDispatchController(ICateringProductionStore store) : ControllerBase
{
    /// <summary>Every delivery on the local day, in stop order.</summary>
    [HttpGet("drive/board")]
    public async Task<IActionResult> Board([FromQuery] DateOnly date, CancellationToken ct) => ToAction(await store.DriverDayAsync(date, null, ct));

    /// <summary>A delivery's driver (a person of the business) and vehicle. A null driver unassigns it.</summary>
    [PublishCateringChange("DriverAssigned", JobIdFrom.Route, CateringLiveEvents.Today, CateringLiveEvents.Drive)]
    [HttpPut("jobs/{id:guid}/driver")]
    public async Task<IActionResult> AssignDriver(Guid id, [FromBody] AssignCateringDriverCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A driver is required, or none.") : ToAction(await store.AssignDriverAsync(id, command, ct));

    /// <summary>The order the stops are run in, first to last. A driver's phone lists them in this order at once.</summary>
    [PublishCateringChange("StopsOrdered", JobIdFrom.None, CateringLiveEvents.Drive)]
    [HttpPut("drive/order")]
    public async Task<IActionResult> OrderStops([FromBody] OrderCateringStopsCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("The stops are required.") : ToAction(await store.OrderStopsAsync(command, ct));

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
