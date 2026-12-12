using GeekAPI.Auth;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Catering;

/// <summary>
/// The first sign-in checklist (blueprint Sprint 4.6): Location and time zone, Connect Geek-Accounting, Tax (every category mapped),
/// Charges, Delivery zones, Terms, Menu. Each step says done or not and links to its page. Settings opens on it while a location has
/// no time zone; Today shows "Finish setup (N of 7)" until every step is done. Track P3 added "Connect payments" after step 2.
/// </summary>
[ApiController]
[Route("api/catering/setup")]
[Authorize(Policy = CateringAuthConstants.SalesOrKitchenPolicy)]
public sealed class CateringSetupController(
    ICateringBusinessStore businesses,
    ICateringMenuStore menu,
    ICateringBooksEventStore copy,
    CateringBusinessContext active) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess) return StatusCode(StatusCodes.Status503ServiceUnavailable, business.Error);
        var locations = await menu.ListLocationsAsync(ct);
        if (!locations.IsSuccess) return StatusCode(StatusCodes.Status503ServiceUnavailable, locations.Error);
        var places = locations.Value!;
        var b = business.Value!;

        var zoned = places.Count > 0 && places.All(l => !string.IsNullOrWhiteSpace(l.TimeZone));
        var connected = b.Accounting is not null;
        var taxed = false;
        if (connected)
        {
            var tax = await copy.TaxSettingsAsync(ct);
            taxed = tax.IsSuccess && tax.Value!.Categories.All(c => c.Mapped);
        }
        var zones = false;
        var items = false;
        foreach (var place in places)
        {
            zones = zones || (await menu.ListZonesAsync(place.Id, ct)) is { IsSuccess: true } z && z.Value!.Count > 0;
            items = items || (await menu.ListItemsAsync(place.Id, ct)) is { IsSuccess: true } i && i.Value!.Count > 0;
        }

        return Ok(new CateringSetup(
        [
            new("location", "Location and time zone", zoned, "/settings#locations"),
            new("accounting", "Connect Geek-Accounting", connected, "/settings#geek-accounting"),
            // Track P3.3: done when Geek-POS says merchant.onboarded (the business's PayPal account can take payments).
            new("payments", "Connect payments", b.Payments?.Ready ?? false, "/settings#payments"),
            new("tax", "Tax: map each tax category to a Geek-Accounting tax", taxed, "/settings#tax"),
            new("charges", "Charges", b.DefaultCharges is not null, "/settings#charges"),
            new("zones", "Delivery zones", zones, "/settings#zones"),
            new("terms", "Terms", !string.IsNullOrWhiteSpace(b.ProposalTerms), "/settings#terms"),
            new("menu", "Menu", items, "/menu"),
        ]));
    }
}
