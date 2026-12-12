namespace GeekApplication.Models.Catering;

/// <summary>
/// One priced line on a job or a proposal. Per-person quantity follows the guest count.
/// A fixed line keeps the quantity and the price that were saved onto it.
/// </summary>
public readonly record struct CateringPricedLine(string PricingMode, int? Servings, int Quantity, int UnitPriceCents, bool FollowsGuests = true);

public static class CateringQuantities
{
    /// <summary>
    /// The quantity a line should hold for <paramref name="guestCount"/>.
    /// A per-person line is <c>ceil(guestCount / servings)</c>. A fixed line is unchanged.
    /// </summary>
    public static string? WithGuestCount(IReadOnlyList<CateringPricedLine> lines, int guestCount, out List<CateringPricedLine> next)
    {
        next = [];
        if (guestCount < 1) return "Guest count must be at least 1.";
        foreach (var line in lines)
        {
            if (line.PricingMode == CateringPricingModes.PerPerson && !line.FollowsGuests)
            {
                // Someone typed this quantity (Sprint 2.4): it stays when guests change.
                next.Add(line);
            }
            else if (line.PricingMode == CateringPricingModes.PerPerson)
            {
                if (line.Servings is null or < 1)
                    return "A per-person line has no servings, so its quantity cannot be computed.";
                var quantity = (int)Math.Ceiling(guestCount / (double)line.Servings.Value);
                next.Add(line with { Quantity = quantity });
            }
            else if (line.PricingMode == CateringPricingModes.Fixed)
            {
                next.Add(line);
            }
            else
            {
                return "A line has an unknown pricing mode.";
            }
        }
        return null;
    }
}
