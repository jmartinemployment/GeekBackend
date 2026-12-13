namespace GeekApplication.Models.Catering;

/// <summary>
/// What a guest sends from /order (blueprint 1.4): pickup or delivery, the address and its ZIP, the time, the guests, the menu lines
/// and a contact. The guest never sends a kitchen, driver or serve clock or a delivery zone; the server sets them.
/// </summary>
public sealed record CateringGuestOrderCommand(
    Guid LocationId,
    bool Delivery,
    string? Address,
    string? PostalCode,
    DateTime DeliverByAt,
    int GuestCount,
    IReadOnlyList<CateringLineInput> Lines,
    string? ContactName,
    string? ContactEmail,
    string? ContactPhone,
    string? DietaryNotes,
    /// <summary>Sprint 5.8: the special menu's link the guest ordered from, or null for the default storefront.</summary>
    string? Menu = null);

/// <summary>
/// Turns a guest order into the job it becomes (1.4). The guest's time is deliver-by (the pickup time for a pickup). Driver pickup is
/// deliver-by minus the matched zone's travel minutes (a pickup has no drive), kitchen ready is driver pickup minus the location's
/// loading buffer, and serve end is deliver-by plus the style's serve duration. A rule the order needs that the business has not set
/// (null; an explicit 0 is a rule) refuses the order: nothing assumes a number.
/// </summary>
public static class CateringGuestOrders
{
    public const string NotOpen = "Online ordering isn't open yet. Call us or request a quote.";
    public const string NoZone = "We don't deliver to that ZIP yet. Choose pickup or request a quote.";

    /// <summary>The zone that serves <paramref name="postalCode"/> at the location, or null.</summary>
    public static CateringDeliveryZone? ZoneFor(IReadOnlyList<CateringDeliveryZone> zones, string? postalCode)
    {
        var code = CateringPostalCodes.Normalize(postalCode);
        return code is null ? null : zones.FirstOrDefault(zone => (zone.PostalCodes ?? []).Contains(code));
    }

    public static (CateringEventCommand? Command, string? Refusal) ToEvent(
        CateringGuestOrderCommand order,
        CateringLocation location,
        IReadOnlyList<CateringDeliveryZone> zones)
    {
        if (order.GuestCount < 1) return (null, "Tell us how many guests.");
        if (order.DeliverByAt == default) return (null, "Pick a date and time.");
        if (string.IsNullOrWhiteSpace(order.ContactName)) return (null, "Tell us your name.");
        if (string.IsNullOrWhiteSpace(order.ContactEmail) && string.IsNullOrWhiteSpace(order.ContactPhone))
            return (null, "Leave a phone number or an email so we can confirm the order.");
        if (order.Lines is not { Count: > 0 }) return (null, "Choose at least one menu item.");

        var style = order.Delivery ? CateringServiceStyles.DropOff : CateringServiceStyles.Pickup;
        CateringDeliveryZone? zone = null;
        string venue;
        if (order.Delivery)
        {
            if (string.IsNullOrWhiteSpace(order.Address)) return (null, "Enter the delivery address.");
            var code = CateringPostalCodes.Normalize(order.PostalCode);
            if (code is null) return (null, "Enter the delivery ZIP code.");
            zone = ZoneFor(zones, code);
            if (zone is null) return (null, NoZone);
            var address = order.Address.Trim();
            venue = address.EndsWith(code, StringComparison.OrdinalIgnoreCase) ? address : $"{address}, {code}";
        }
        else
        {
            venue = $"Pickup at {location.Name}";
        }

        int? travel = order.Delivery ? zone!.TravelMinutes : 0;
        int? buffer = location.LoadingBufferMinutes;
        int? serve = location.ServeMinutes is { } minutes && minutes.TryGetValue(style, out var m) ? m : null;
        if (travel is null || buffer is null || serve is null) return (null, NotOpen);

        var deliverBy = DateTime.SpecifyKind(order.DeliverByAt.ToUniversalTime(), DateTimeKind.Utc);
        var driverPickup = deliverBy.AddMinutes(-travel.Value);
        var kitchenReady = driverPickup.AddMinutes(-buffer.Value);
        var serveEnd = deliverBy.AddMinutes(serve.Value);

        return (new CateringEventCommand(
            location.Id,
            AccountName: null,
            ContactName: order.ContactName.Trim(),
            ContactEmail: Blank(order.ContactEmail),
            ContactPhone: Blank(order.ContactPhone),
            Source: "Online order",
            Notes: null,
            ServiceStyle: style,
            GuestCount: order.GuestCount,
            Venue: venue,
            DietaryNotes: Blank(order.DietaryNotes),
            KitchenReadyAt: kitchenReady,
            DriverPickupAt: driverPickup,
            DeliverByAt: deliverBy,
            ServeEndAt: serveEnd,
            // A guest chooses items and quantities only; price, status and notes are the caterer's (Sprint 2.4).
            Lines: order.Lines.Select(line => new CateringLineInput(line.CateringItemId, line.Quantity, Choices: line.Choices)).ToList(),
            DeliveryZoneId: zone?.Id), null);
    }

    /// <summary>Sprint 5.1: a style the business has not turned on for guests is requested as a quote.</summary>
    public static string StyleNotOnline(string serviceStyle) => serviceStyle switch
    {
        CateringServiceStyles.Pickup => "Pickup isn't offered online. Choose delivery, or request a quote.",
        CateringServiceStyles.DropOff => "Delivery isn't offered online. Choose pickup, or request a quote.",
        _ => "That service is arranged by quote. Request a quote and we'll be in touch.",
    };

    /// <summary>The cart's food at menu prices, as the guest saw it: per-person items by the servings the guests need, fixed items by count.</summary>
    public static int FoodCents(CateringGuestOrderCommand order, IReadOnlyDictionary<Guid, CateringItem> items)
    {
        long total = 0;
        foreach (var line in order.Lines)
        {
            if (!items.TryGetValue(line.CateringItemId, out var item)) continue;
            var quantity = item.PricingMode == CateringPricingModes.PerPerson
                ? (int)Math.Ceiling(order.GuestCount / (double)Math.Max(1, item.Servings ?? 1))
                : Math.Max(0, line.Quantity ?? 0);
            var change = line.Choices is { Count: > 0 } picks
                ? picks.SelectMany(p => (item.ChoiceGroups ?? []).Where(g => g.Id == p.GroupId).SelectMany(g => g.Options.Where(o => p.OptionIds.Contains(o.Id))))
                    .Sum(o => o.PriceChangeCents)
                : 0;
            total += (long)quantity * (item.UnitPriceCents + change);
        }
        return (int)Math.Min(total, int.MaxValue);
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
