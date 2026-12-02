using System.Globalization;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Catering;

/// <summary>repo/catering/* — the geek_catering store for GeekAPI only.</summary>
[ApiController]
[Route("repo/catering")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class CateringItemsController(ICateringMenuStore store) : ControllerBase
{
    [HttpGet("locations")]
    public async Task<IActionResult> ListLocations(CancellationToken ct) =>
        ToAction(await store.ListLocationsAsync(ct));

    [HttpGet("items")]
    public async Task<IActionResult> ListItems([FromQuery] Guid locationId, CancellationToken ct) =>
        ToAction(await store.ListItemsAsync(locationId, ct));

    [HttpGet("items/{id:guid}")]
    public async Task<IActionResult> GetItem(Guid id, CancellationToken ct)
    {
        var result = await store.GetItemAsync(id, ct);
        if (result.IsSuccess) SetEtag(result.Value!.Version);
        return ToAction(result);
    }

    [HttpPost("items")]
    public async Task<IActionResult> CreateItem([FromBody] CreateCateringItemCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A menu item is required.");
        var result = await store.CreateItemAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        return Created($"/repo/catering/items/{result.Value.Id}", result.Value);
    }

    [HttpPut("items/{id:guid}")]
    public async Task<IActionResult> UpdateItem(Guid id, [FromBody] UpdateCateringItemCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A menu item is required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the item version.");

        var write = await store.UpdateItemAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Item is not null)
        {
            SetEtag(write.Item.Version);
            return Conflict(write.Item);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringItem>.Failure(write.Error ?? "The menu update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));

        SetEtag(write.Item!.Version);
        return Ok(write.Item);
    }

    private bool TryIfMatch(out uint version)
    {
        version = 0;
        var raw = Request.Headers.IfMatch.ToString().Trim().Trim('"');
        return uint.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out version);
    }

    private void SetEtag(uint version) =>
        Response.Headers.ETag = $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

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
