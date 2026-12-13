using GeekAPI.Services.Catering;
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
public sealed class CateringItemsController(
    ICateringMenuStore store,
    CateringFileStorage? storage = null,
    CateringBusinessContext? active = null,
    ICateringBusinessStore? businesses = null) : ControllerBase
{
    /// <summary>The allergen list the business chose (Settings › Lists) and the dietary tags, for the item editor (Sprint 2.3).</summary>
    [HttpGet("menu-lists")]
    public async Task<IActionResult> MenuLists(CancellationToken ct)
    {
        var list = CateringMenuLists.Us;
        if (businesses is not null && active?.BusinessId is { } businessId && await businesses.GetAsync(businessId, ct) is { IsSuccess: true } found)
            list = found.Value!.AllergenList;
        return Ok(new
        {
            allergenList = list,
            allergens = CateringMenuLists.AllergensOf(list).Select(a => new { key = a.Key, label = a.Label }),
            dietaryTags = CateringMenuLists.DietaryTags.Select(t => new { key = t.Key, label = t.Label }),
        });
    }

    /// <summary>An item's photo is a short-lived signed link to the business's own "menu" file.</summary>
    private CateringItem WithPhoto(CateringItem item) =>
        item.PhotoKey is { } key && storage is { IsConfigured: true } && active?.BusinessId is { } businessId
            ? item with { PhotoUrl = storage.View(businessId, key)?.Url }
            : item;

    /// <summary>A photo must be a menu image this business uploaded (P1.5), never another business's file.</summary>
    private string? RefusePhoto(CateringItemDetails? details) =>
        details?.PhotoKey is { Length: > 0 } key && !(active?.BusinessId is { } businessId
            && CateringFileStorage.Owns(businessId, key, out var purpose) && purpose.Name == "menu")
            ? "That photo is not one of this business's menu images."
            : null;

    [HttpGet("locations")]
    public async Task<IActionResult> ListLocations(CancellationToken ct) =>
        ToAction(await store.ListLocationsAsync(ct));

    [HttpGet("items")]
    public async Task<IActionResult> ListItems([FromQuery] Guid locationId, CancellationToken ct)
    {
        var result = await store.ListItemsAsync(locationId, ct);
        return result.IsSuccess ? Ok(result.Value!.Select(WithPhoto).ToList()) : ToAction(result);
    }

    [HttpGet("items/{id:guid}")]
    public async Task<IActionResult> GetItem(Guid id, CancellationToken ct)
    {
        var result = await store.GetItemAsync(id, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        return Ok(WithPhoto(result.Value));
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPost("items")]
    public async Task<IActionResult> CreateItem([FromBody] CreateCateringItemCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A menu item is required.");
        if (RefusePhoto(command.Details) is { } photo) return BadRequest(photo);
        var result = await store.CreateItemAsync(command, ct);
        if (!result.IsSuccess) return ToAction(result);
        SetEtag(result.Value!.Version);
        return Created($"/api/catering/items/{result.Value.Id}", WithPhoto(result.Value));
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("items/{id:guid}")]
    public async Task<IActionResult> UpdateItem(Guid id, [FromBody] UpdateCateringItemCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A menu item is required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the item version.");
        if (RefusePhoto(command.Details) is { } photo) return BadRequest(photo);

        var write = await store.UpdateItemAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict)
        {
            if (write.Item is { } current)
            {
                SetEtag(current.Version);
                return Conflict(WithPhoto(current));
            }
            return Conflict(write.Error ?? "The menu item changed. Reload it and try again.");
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringItem>.Failure(write.Error ?? "The menu update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));

        SetEtag(write.Item!.Version);
        return Ok(WithPhoto(write.Item));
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

    /// <summary>Settings › Ordering (Sprint 5.1).</summary>
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("locations/{id:guid}/ordering")]
    public async Task<IActionResult> UpdateOrdering(Guid id, [FromBody] UpdateCateringOrderingCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("The ordering settings are required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the location version.");
        var write = await store.UpdateOrderingAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Location is not null)
        {
            SetEtag(write.Location.Version);
            return Conflict(write.Location);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringLocation>.Failure(write.Error ?? "The ordering settings update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        SetEtag(write.Location!.Version);
        return Ok(write.Location);
    }

    /// <summary>Settings › Deposits (Sprint 4.3).</summary>
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("locations/{id:guid}/deposit-rules")]
    public async Task<IActionResult> UpdateDepositRules(Guid id, [FromBody] UpdateCateringDepositRulesCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("The deposit rules are required.");
        if (!TryIfMatch(out var version))
            return BadRequest("If-Match is required and must be the location version.");
        var write = await store.UpdateDepositRulesAsync(id, version, command, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Location is not null)
        {
            SetEtag(write.Location.Version);
            return Conflict(write.Location);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringLocation>.Failure(write.Error ?? "The deposit rules update failed.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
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

    /// <summary>Settings › Special menus (Sprint 5.8): a location's special menus.</summary>
    [HttpGet("special-menus")]
    public async Task<IActionResult> SpecialMenus([FromQuery] Guid locationId, CancellationToken ct) =>
        locationId == Guid.Empty ? BadRequest("A location is required.") : ToAction(await store.ListSpecialMenusAsync(locationId, ct));

    /// <summary>Creates a special menu, or replaces one under If-Match (its version).</summary>
    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpPut("special-menus")]
    public async Task<IActionResult> SaveSpecialMenu([FromBody] SaveCateringSpecialMenuCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A special menu is required.");
        uint? version = TryIfMatch(out var v) ? v : null;
        if (command.Id is not null && version is null) return BadRequest("If-Match is required and must be the special menu's version.");
        var saved = await store.SaveSpecialMenuAsync(command, version, ct);
        if (saved.IsSuccess) Response.Headers.ETag = $"\"{saved.Value!.Version}\"";
        return ToAction(saved);
    }

    [Authorize(Policy = CateringAuthConstants.AdminPolicy)]
    [HttpDelete("special-menus/{id:guid}")]
    public async Task<IActionResult> DeleteSpecialMenu(Guid id, CancellationToken ct) =>
        ToAction(await store.DeleteSpecialMenuAsync(id, ct));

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
