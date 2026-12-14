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
public sealed class CateringProductionController(ICateringProductionStore store) : ControllerBase
{
    [HttpGet("stations")]
    public async Task<IActionResult> ListStations([FromQuery] Guid locationId, CancellationToken ct) =>
        ToAction(await store.ListStationsAsync(locationId, ct));

    [HttpPost("stations")]
    public async Task<IActionResult> SaveStation([FromBody] SaveCateringStationCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A station is required.");
        var result = await store.SaveStationAsync(command, ct);
        return result.IsSuccess ? Ok(result.Value) : ToAction(result);
    }

    [HttpGet("recipes")]
    public async Task<IActionResult> ListRecipes([FromQuery] Guid locationId, CancellationToken ct) =>
        ToAction(await store.ListRecipesAsync(locationId, ct));

    [HttpPut("recipes")]
    public async Task<IActionResult> SaveRecipe([FromBody] SaveCateringRecipeCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A recipe is required.");
        return ToAction(await store.SaveRecipeAsync(command, ct));
    }

    [HttpGet("kitchen")]
    public async Task<IActionResult> Kitchen([FromQuery] DateOnly date, CancellationToken ct) =>
        ToAction(await store.KitchenDayAsync(date, ct));

    [HttpGet("drive")]
    public async Task<IActionResult> Drive([FromQuery] DateOnly date, [FromQuery] string? driver, CancellationToken ct) =>
        ToAction(await store.DriverDayAsync(date, string.IsNullOrWhiteSpace(driver) ? null : driver, ct));

    [HttpPut("jobs/{id:guid}/prep-checks")]
    public async Task<IActionResult> CheckPrep(Guid id, [FromBody] CheckCateringPrepCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A prep task is required.") : ToAction(await store.CheckPrepAsync(id, command, ct));

    [HttpPost("prints")]
    public async Task<IActionResult> RecordPrints([FromBody] RecordCateringPrintsCommand? command, CancellationToken ct) =>
        command?.Papers is null ? BadRequest("The printed papers are required.") : ToAction(await store.RecordPrintsAsync(command, ct));

    [HttpPut("jobs/{id:guid}/driver")]
    public async Task<IActionResult> AssignDriver(Guid id, [FromBody] AssignCateringDriverCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A driver is required, or none.") : ToAction(await store.AssignDriverAsync(id, command, ct));

    [HttpPut("drive/order")]
    public async Task<IActionResult> OrderStops([FromBody] OrderCateringStopsCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("The stops are required.") : ToAction(await store.OrderStopsAsync(command, ct));

    [HttpPost("jobs/{id:guid}/stop")]
    public async Task<IActionResult> StopStep(Guid id, [FromBody] CateringStopStepCommand? command, CancellationToken ct) =>
        command is null ? BadRequest("A stop step is required.") : ToAction(await store.StopStepAsync(id, command, ct));

    [HttpPost("jobs/{id:guid}/proof")]
    public async Task<IActionResult> RecordProof(Guid id, [FromBody] RecordCateringProofCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A delivery proof is required.");
        var result = await store.RecordProofAsync(id, command, ct);
        return result.IsSuccess ? Created($"/repo/catering/proofs/{result.Value!.Id}", result.Value) : ToAction(result);
    }

    [HttpPost("proofs/{id:guid}/void")]
    public async Task<IActionResult> VoidProof(Guid id, [FromBody] VoidCateringProofCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A void reason is required.");
        return ToAction(await store.VoidProofAsync(id, command, ct));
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
