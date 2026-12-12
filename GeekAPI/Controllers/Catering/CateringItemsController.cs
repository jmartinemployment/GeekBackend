using System.Globalization;
using GeekAPI.Auth;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>Geek-Cater's menu. Every route needs a catering.* scope in the active business. The store is GeekRepository, reached over HTTP.</summary>
[ApiController]
[Route("api/catering")]
[Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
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

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPost("items")]
    public async Task<IActionResult> CreateItem([FromBody] CreateCateringItemCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A menu item is required.");
        var result = await store.CreateItemAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        return Created($"/api/catering/items/{result.Value.Id}", result.Value);
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("items/{id:guid}")]
    public async Task<IActionResult> UpdateItem(Guid id, [FromBody] UpdateCateringItemCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A menu item is required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the item version.");

        var write = await store.UpdateItemAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict)
        {
            if (write.Item is { } current)
            {
                SetEtag(current.Version);
                return Conflict(current);
            }
            return Conflict(write.Error ?? "The menu item changed. Reload it and try again.");
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringItem>.Failure(write.Error ?? "The menu update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));

        SetEtag(write.Item!.Version);
        return Ok(write.Item);
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("locations/{id:guid}")]
    public async Task<IActionResult> UpdateLocation(Guid id, [FromBody] UpdateCateringLocationCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A location is required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the location version.");

        var write = await store.UpdateLocationAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Location is not null)
        {
            SetEtag(write.Location.Version);
            return Conflict(write.Location);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringLocation>.Failure(write.Error ?? "The location update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));

        SetEtag(write.Location!.Version);
        return Ok(write.Location);
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("locations/{id:guid}/clocks")]
    public async Task<IActionResult> UpdateLocationClocks(Guid id, [FromBody] UpdateCateringLocationClocksCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("The clock rules are required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the location version.");
        var write = await store.UpdateLocationClocksAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Location is not null)
        {
            SetEtag(write.Location.Version);
            return Conflict(write.Location);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringLocation>.Failure(write.Error ?? "The clock rules update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Location!.Version);
        return Ok(write.Location);
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("zones/{id:guid}")]
    public async Task<IActionResult> UpdateZone(Guid id, [FromBody] UpdateCateringDeliveryZoneCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A zone is required.");
        return ToAction(await store.UpdateZoneAsync(id, command, ct));
    }

    [HttpGet("zones")]
    public async Task<IActionResult> ListZones([FromQuery] Guid locationId, CancellationToken ct) =>
        ToAction(await store.ListZonesAsync(locationId, ct));

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPost("zones")]
    public async Task<IActionResult> CreateZone([FromBody] CreateCateringDeliveryZoneCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A delivery zone is required.");
        var result = await store.CreateZoneAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        return Created($"/api/catering/zones/{result.Value!.Id}", result.Value);
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpDelete("zones/{id:guid}")]
    public async Task<IActionResult> DeleteZone(Guid id, CancellationToken ct) =>
        ToAction(await store.DeleteZoneAsync(id, ct));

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
