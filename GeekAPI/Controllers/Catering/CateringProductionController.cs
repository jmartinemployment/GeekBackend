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
[Authorize(Policy = CateringAuthConstants.KitchenOrDriverPolicy)]
public sealed class CateringProductionController(ICateringProductionStore store, ICateringMenuStore menu, CateringDocumentIssuer documents) : ControllerBase
{
    public sealed record LocationClock(Guid Id, string Name, string? TimeZone);

    /// <summary>
    /// Each location's name and time zone (1.1), for Kitchen and Drive to show their day and times in the location's own time. A
    /// driver may not read the menu's location settings, so this is the one location fact the production screens get.
    /// </summary>
    [HttpGet("production/locations")]
    public async Task<IActionResult> Locations(CancellationToken ct)
    {
        var result = await menu.ListLocationsAsync(ct);
        return result.IsSuccess ? Ok(result.Value!.Select(x => new LocationClock(x.Id, x.Name, x.TimeZone))) : ToAction(result);
    }

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("stations")]
    public async Task<IActionResult> ListStations([FromQuery] Guid locationId, CancellationToken ct) =>
        ToAction(await store.ListStationsAsync(locationId, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPost("stations")]
    public async Task<IActionResult> SaveStation([FromBody] SaveCateringStationCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A station is required.");
        var result = await store.SaveStationAsync(command, ct);
        return result.IsSuccess ? Ok(result.Value) : ToAction(result);
    }

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("recipes")]
    public async Task<IActionResult> ListRecipes([FromQuery] Guid locationId, CancellationToken ct) =>
        ToAction(await store.ListRecipesAsync(locationId, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpPut("recipes")]
    public async Task<IActionResult> SaveRecipe([FromBody] SaveCateringRecipeCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A recipe is required.");
        return ToAction(await store.SaveRecipeAsync(command, ct));
    }

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [HttpGet("kitchen")]
    public async Task<IActionResult> Kitchen([FromQuery] DateOnly date, CancellationToken ct) =>
        ToAction(await store.KitchenDayAsync(date, ct));

    /// <summary>
    /// The day's deliveries in stop order (9.5). With mine, only the signed-in driver's stops: their phone's list, which follows the order
    /// staff set on Drive.
    /// </summary>
    [Authorize(Policy = CateringAuthConstants.DriverPolicy)]
    [HttpGet("drive")]
    public async Task<IActionResult> Drive([FromQuery] DateOnly date, [FromQuery] bool mine, CancellationToken ct)
    {
        if (!mine) return ToAction(await store.DriverDayAsync(date, null, ct));
        var sub = User.FindFirstValue("sub");
        return string.IsNullOrWhiteSpace(sub) ? Forbid() : ToAction(await store.DriverDayAsync(date, sub, ct));
    }

    /// <summary>Tick or untick a prep task (9.2). Another tablet on Kitchen sees it at once.</summary>
    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [PublishCateringChange("PrepChecked", JobIdFrom.Route, CateringLiveEvents.Kitchen)]
    [HttpPut("jobs/{id:guid}/prep-checks")]
    public async Task<IActionResult> CheckPrep(Guid id, [FromBody] CheckCateringPrepCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A prep task is required.") : ToAction(await store.CheckPrepAsync(id, command with { CheckedBy = User.FindFirstValue("sub") }, ct));

    /// <summary>On my way or Arrived (9.6), at the time the driver tapped it on the phone.</summary>
    [Authorize(Policy = CateringAuthConstants.DriverPolicy)]
    [PublishCateringChange("StopChanged", JobIdFrom.Route, CateringLiveEvents.Today, CateringLiveEvents.Drive)]
    [HttpPost("jobs/{id:guid}/stop")]
    public async Task<IActionResult> StopStep(Guid id, [FromBody] CateringStopStepCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A stop step is required.") : ToAction(await store.StopStepAsync(id, command, ct));

    [Authorize(Policy = CateringAuthConstants.KitchenPolicy)]
    [PublishCateringChange("LabelsIssued", JobIdFrom.Route, CateringLiveEvents.Kitchen)]
    [HttpPost("jobs/{id:guid}/labels")]
    public async Task<IActionResult> Labels(Guid id, CancellationToken ct)
    {
        var issued = await documents.IssueLabelsAsync(id, ct);
        return issued.IsSuccess ? Ok(issued.Value) : ToAction(issued);
    }

    [Authorize(Policy = CateringAuthConstants.DriverPolicy)]
    [PublishCateringChange("ProofRecorded", JobIdFrom.Route, CateringLiveEvents.Today, CateringLiveEvents.Drive)]
    [HttpPost("jobs/{id:guid}/proof")]
    public async Task<IActionResult> RecordProof(Guid id, [FromBody] RecordCateringProofCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A delivery proof is required.");
        // Sprint 9.6: the proof is tied to the driver who recorded it.
        var result = await store.RecordProofAsync(id, command with { RecordedBy = User.FindFirstValue("sub") }, ct);
        return result.IsSuccess ? Created($"/api/catering/proofs/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [Authorize(Policy = CateringAuthConstants.DriverPolicy)]
    [PublishCateringChange("ProofVoided", JobIdFrom.None, CateringLiveEvents.Today, CateringLiveEvents.Drive)]
    [HttpPost("proofs/{id:guid}/void")]
    public async Task<IActionResult> VoidProof(Guid id, [FromBody] VoidCateringProofCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A void reason is required.");
        var actor = User.FindFirstValue("sub");
        if (string.IsNullOrWhiteSpace(actor)) return Forbid();
        return ToAction(await store.VoidProofAsync(id, command with { VoidedBy = actor }, ct));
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
