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
[Authorize(Policy = CateringAuthConstants.ManagePolicy)]
public sealed class CateringProductionController(ICateringProductionStore store, CateringDocumentIssuer documents) : ControllerBase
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
    public async Task<IActionResult> Drive([FromQuery] DateOnly date, CancellationToken ct) =>
        ToAction(await store.DriverDayAsync(date, ct));

    [HttpPost("jobs/{id:guid}/labels")]
    public async Task<IActionResult> Labels(Guid id, CancellationToken ct)
    {
        var issued = await documents.IssueLabelsAsync(id, ct);
        return issued.IsSuccess ? Ok(issued.Value) : ToAction(issued);
    }

    [HttpPost("jobs/{id:guid}/proof")]
    public async Task<IActionResult> RecordProof(Guid id, [FromBody] RecordCateringProofCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A delivery proof is required.");
        var result = await store.RecordProofAsync(id, command, ct);
        return result.IsSuccess ? Created($"/api/catering/proofs/{result.Value!.Id}", result.Value) : ToAction(result);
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
