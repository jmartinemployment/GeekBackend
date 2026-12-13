using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// Guest order, guest quote, and the proposal link (P1.3). No staff session. The business comes strictly from the guest host
/// (X-Catering-Host, set by the web proxy from the verified request Host) through the host table; an unknown host is 404 and nothing
/// is guessed. A business with several locations lets the guest choose. A proposal token opened on another business's host is not found,
/// because every store call is scoped to the host's business.
/// </summary>
[ApiController]
[Route("api/catering/public")]
[AllowAnonymous]
public sealed class CateringPublicController(
    ICateringBusinessStore businesses,
    ICateringMenuStore menu,
    ICateringJobStore jobs,
    CateringDocumentIssuer documents,
    CateringBusinessContext active,
    CateringCustomers customers,
    CateringFileStorage? storage = null,
    CateringNotifications? notifications = null) : ControllerBase
{
    public const string HostHeader = "X-Catering-Host";

    private const string GuestTryAgain = "We couldn't take your order right now. Call us or try again shortly.";

    /// <summary>The business at this host: its TenantBrand and its locations.</summary>
    [HttpGet("business")]
    public async Task<IActionResult> Business(CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return guest.Error;
        var open = await customers.RequireConnectedAsync(ct);
        return Ok(guest.Business! with { OrderingOpen = open.IsSuccess });
    }

    [HttpGet("zones")]
    public async Task<IActionResult> Zones([FromQuery] Guid? locationId, CancellationToken ct)
    {
        var location = await LocationAsync(locationId, ct);
        return location.Error ?? ToAction(await menu.ListZonesAsync(location.Id, ct));
    }

    [HttpGet("menu")]
    public async Task<IActionResult> Menu([FromQuery] Guid? locationId, CancellationToken ct)
    {
        var location = await LocationAsync(locationId, ct);
        if (location.Error is not null) return location.Error;
        // Sprint 2.3: guests see only what is on the storefront and active, with its photo.
        var items = await menu.ListItemsAsync(location.Id, ct);
        if (!items.IsSuccess) return ToAction(items);
        // Sprint 4.5: a guest never sees what an item costs the business.
        return Ok(items.Value!.Where(i => i.OnStorefront && i.Active).Select(i => i with { UnitCostCents = null }).Select(i =>
            i.PhotoKey is { } key && storage is { IsConfigured: true } ? i with { PhotoUrl = storage.View(active.BusinessId!.Value, key)?.Url } : i).ToList());
    }

    /// <summary>
    /// The storefront's slots on a local day (Sprint 5.2): each open, or closed with its reason ("Full", "Needs 24 hours' notice",
    /// "Closed: holiday", "Outside delivery hours"). orderCents, when the cart is known, closes a slot this order would overfill.
    /// </summary>
    [HttpGet("slots")]
    public async Task<IActionResult> Slots([FromQuery] Guid? locationId, [FromQuery] DateOnly date, [FromQuery] bool delivery = true,
        [FromQuery] int orderCents = 0, CancellationToken ct = default)
    {
        var location = await LocationAsync(locationId, ct);
        if (location.Error is not null) return location.Error;
        if (date == default) return BadRequest("Pick a date.");
        var slots = await jobs.SlotsAsync(new CateringSlotQuery(location.Id, date, delivery, orderCents), ct);
        // A location with no time zone has no slots yet: the guest is told ordering is not open, never a setting's name.
        return slots.ErrorCode == CateringFailureCodes.InvalidRequest
            ? StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen)
            : ToAction(slots);
    }

    [PublishCateringChange("JobChanged", JobIdFrom.Result, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpPost("orders")]
    public async Task<IActionResult> Order([FromBody] CateringGuestOrderCommand? order, CancellationToken ct)
    {
        if (order is null) return BadRequest("An order is required.");
        var location = await LocationAsync(order.LocationId == Guid.Empty ? null : order.LocationId, ct);
        if (location.Error is not null) return location.Error;
        // An order needs a customer in the business's Geek-Accounting workspace (P2.3); until it is connected, ordering is closed.
        var connected = await customers.RequireConnectedAsync(ct);
        if (!connected.IsSuccess)
            return connected.ErrorCode == CateringFailureCodes.NotConnected
                ? StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen)
                : StatusCode(StatusCodes.Status503ServiceUnavailable, GuestTryAgain);
        // 1.4: the server finds the zone from the ZIP and sets the clocks from the location's rules; the guest sends neither.
        var locations = await menu.ListLocationsAsync(ct);
        if (!locations.IsSuccess) return ToAction(locations);
        var place = locations.Value!.First(l => l.Id == location.Id);
        var zones = await menu.ListZonesAsync(place.Id, ct);
        if (!zones.IsSuccess) return ToAction(zones);
        var (command, refusal) = CateringGuestOrders.ToEvent(order, place, zones.Value!);
        if (refusal is not null) return BadRequest(refusal);
        // Sprint 2.3: a guest orders only what the storefront shows.
        var offered = await menu.ListItemsAsync(place.Id, ct);
        if (!offered.IsSuccess) return ToAction(offered);
        var open = offered.Value!.Where(i => i.OnStorefront && i.Active).ToDictionary(i => i.Id);
        if (order.Lines.Any(l => !open.ContainsKey(l.CateringItemId)))
            return BadRequest("Something in the cart is not on the menu any more. Remove it and try again.");
        // Sprint 5.1 and 5.2: a style the business takes online, on a day it is open, in an open slot.
        var slotRefusal = await SlotRefusalAsync(place, command!, CateringGuestOrders.FoodCents(order, open), ct);
        if (slotRefusal is not null) return slotRefusal;
        var customer = await customers.ResolveAsync(new CateringCustomerChoice(null, null, null, order.ContactName, order.ContactEmail, order.ContactPhone), ct);
        if (!customer.IsSuccess)
        {
            // A guest never sees Geek-Accounting's own words.
            return customer.ErrorCode switch
            {
                CateringFailureCodes.NotConnected => StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen),
                CateringFailureCodes.InvalidRequest => BadRequest("Check your name, email and phone, then try again."),
                _ => StatusCode(StatusCodes.Status503ServiceUnavailable, GuestTryAgain),
            };
        }
        var result = await jobs.CreateStorefrontJobAsync(command! with { CustomerId = customer.Value.CustomerId, ContactId = customer.Value.ContactId }, ct);
        if (!result.IsSuccess) return ToAction(result);
        // Sprint 2.1: staff hear about it in their feed at once.
        if (notifications is not null && active.BusinessId is { } businessId)
            await notifications.AddAsync(businessId, CateringNotificationTypes.StorefrontOrder, "Storefront order placed",
                $"{result.Value!.GuestCount} guests · {result.Value.ContactName ?? result.Value.AccountName ?? "guest"}", result.Value.Id, null, ct);
        var issued = await documents.IssueFulfillmentAsync(result.Value!.Id, ct);
        if (!issued.IsSuccess)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, $"The order is saved. The PDF was not stored. {issued.Error}");
        return Created($"/api/catering/public/orders/{result.Value.Id}", result.Value);
    }

    [PublishCateringChange("QuoteChanged", JobIdFrom.None, CateringLiveEvents.Today)]
    [HttpPost("quotes")]
    public async Task<IActionResult> Quote([FromBody] CateringQuoteRequestCommand? command, CancellationToken ct)
    {
        if (command is null) return BadRequest("A quote request is required.");
        var location = await LocationAsync(command.LocationId == Guid.Empty ? null : command.LocationId, ct);
        if (location.Error is not null) return location.Error;
        // 1.5: a lead and an empty draft on /quotes. The proposal PDF is drawn once staff complete the draft.
        var result = await jobs.RequestQuoteAsync(command with { LocationId = location.Id }, ct);
        if (!result.IsSuccess) return ToAction(result);
        return Created($"/api/catering/public/quotes/{result.Value!.Id}", new { result.Value.Id });
    }

    [HttpGet("proposals/{token}")]
    public async Task<IActionResult> Open(string token, CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return guest.Error;
        var result = await jobs.OpenProposalAsync(token, ct);
        if (result.IsSuccess) Response.Headers.ETag = $"\"{result.Value!.BookingVersion}\"";
        return ToAction(result);
    }

    [PublishCateringChange("JobChanged", JobIdFrom.Result, CateringLiveEvents.Today, CateringLiveEvents.Kitchen)]
    [HttpPost("proposals/{token}/accept")]
    public async Task<IActionResult> Accept(string token, CancellationToken ct)
    {
        if (!uint.TryParse(Request.Headers.IfMatch.ToString().Trim().Trim('"'), out var version))
            return BadRequest("If-Match is required and must be the booking version.");
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return guest.Error;
        var write = await jobs.AcceptProposalAsync(token, version, ct);
        if (write.ErrorCode == CateringFailureCodes.Conflict && write.Current is not null)
        {
            Response.Headers.ETag = $"\"{write.Current.BookingVersion}\"";
            return Conflict(write.Current);
        }
        if (!write.IsSuccess)
            return ToAction(Result<CateringJob>.Failure(write.Error ?? "The proposal was not accepted.", write.ErrorCode ?? CateringFailureCodes.StoreUnavailable));
        var issued = await documents.IssueFulfillmentAsync(write.Job!.Id, ct);
        if (!issued.IsSuccess)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, $"The proposal is accepted. The PDF was not stored. {issued.Error}");
        return Created($"/api/catering/jobs/{write.Job.Id}", write.Job);
    }

    /// <summary>
    /// Why a guest cannot have this style, day and time (5.1, 5.2), as a 400 the guest can act on; null when the slot is open. A style the
    /// business does not take online points to /quote.
    /// </summary>
    private async Task<IActionResult?> SlotRefusalAsync(CateringLocation place, CateringEventCommand command, int foodCents, CancellationToken ct)
    {
        var settings = place.Ordering ?? CateringOrderingSettings.Default;
        if (!settings.OffersOnline(command.ServiceStyle))
            return BadRequest(CateringGuestOrders.StyleNotOnline(command.ServiceStyle));
        if (string.IsNullOrWhiteSpace(place.TimeZone))
            return StatusCode(StatusCodes.Status412PreconditionFailed, CateringGuestOrders.NotOpen);
        var day = CateringTime.LocalDate(command.DeliverByAt, CateringTime.Zone(place.TimeZone));
        var slots = await jobs.SlotsAsync(new CateringSlotQuery(place.Id, day, command.ServiceStyle != CateringServiceStyles.Pickup, foodCents), ct);
        if (!slots.IsSuccess) return ToAction(slots);
        if (slots.Value!.Closed is { } closed) return BadRequest($"{closed}. Pick another day.");
        var slot = CateringSlots.At(slots.Value, command.DeliverByAt);
        if (slot is null) return BadRequest("Pick one of the times shown.");
        return slot.Open ? null : BadRequest($"That time is closed: {slot.Reason}. Pick another time.");
    }

    /// <summary>The host's business, made the active one so every store call below is scoped to it.</summary>
    private async Task<(CateringGuestBusiness? Business, IActionResult? Error)> GuestAsync(CancellationToken ct)
    {
        var host = CateringBusinessRules.CanonicalHost(Request.Headers[HostHeader].ToString());
        if (host is null) return (null, NotFound("No business is served here."));
        var found = await businesses.FindByHostAsync(host, ct);
        if (!found.IsSuccess)
            return (null, found.ErrorCode is CateringFailureCodes.NotFound or CateringFailureCodes.InvalidRequest
                ? NotFound("No business is served here.")
                : ToAction(found));

        active.BusinessId = found.Value!.Id;
        var locations = await menu.ListLocationsAsync(ct);
        if (!locations.IsSuccess) return (null, ToAction(locations));
        // 1.6: the logo is private in the bucket; guests get a short-lived signed link to it with each page.
        var logoUrl = found.Value.LogoKey is { } logoKey && storage is { IsConfigured: true } ? storage.View(found.Value.Id, logoKey)?.Url : null;
        return (new CateringGuestBusiness(found.Value.Id, BrandOf(found.Value, logoUrl), locations.Value!.Select(l => new CateringGuestLocation(l.Id, l.Name, l.TimeZone, l.QuoteReplyTime)).ToList()), null);
    }

    /// <summary>The business's only location, or the one the guest chose. With several and no choice, the guest is asked.</summary>
    private async Task<(Guid Id, IActionResult? Error)> LocationAsync(Guid? chosen, CancellationToken ct)
    {
        var guest = await GuestAsync(ct);
        if (guest.Error is not null) return (Guid.Empty, guest.Error);
        var locations = guest.Business!.Locations;
        if (locations.Count == 0) return (Guid.Empty, StatusCode(StatusCodes.Status503ServiceUnavailable, "This business has no location yet."));
        if (locations.Count == 1) return (locations[0].Id, null);
        return chosen is { } id && locations.Any(l => l.Id == id)
            ? (id, null)
            : (Guid.Empty, BadRequest("Choose a location."));
    }

    /// <summary>TenantBrand from the business row: its stored brand JSON where set, its name otherwise. Logos arrive with file storage (P1.5).</summary>
    public static TenantBrand BrandOf(CateringBusiness business, string? logoUrl = null)
    {
        static string? Read(JsonElement root, string name) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(business.Brand) ? "{}" : business.Brand);
            var root = doc.RootElement;
            return new TenantBrand(Read(root, "displayName") ?? business.Name, logoUrl, Read(root, "accent"), business.ReplyToEmail, Read(root, "footerText"));
        }
        catch (JsonException)
        {
            return new TenantBrand(business.Name, logoUrl, null, business.ReplyToEmail, null);
        }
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
