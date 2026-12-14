namespace GeekApplication.Models.Catering;

/// <summary>A warning on a staff order (Sprint 2.6). Warnings never block staff: "Continue anyway" saves with a reason.</summary>
public sealed record CateringOrderWarning(string Code, string Message);

/// <summary>A location's day against its caps (Sprint 2.6): guests and jobs due that local day, and the caps (null: no cap).</summary>
/// <summary>Slots (Sprint 5.9) are the day's storefront slots, so a phone order warns on a blocked day or a full slot.</summary>
/// <summary>BlockedReason (Sprint 8.3) is the day's block, whether or not it also closes online ordering: staff are warned either way.</summary>
public sealed record CateringCapacity(Guid LocationId, DateOnly Date, int Guests, int? GuestCap, int Jobs, int? JobCap, CateringSlotDay? Slots = null,
    string? BlockedReason = null);

/// <summary>A customer's most recent order and how many they have had (Sprint 2.6), for "Reorder".</summary>
public sealed record CateringLastOrder(CateringJob Job, int JobCount);

public static class CateringOrderWarnings
{
    public const string LeadTime = "lead_time";
    public const string GuestCap = "guest_cap";
    public const string JobCap = "job_cap";
    public const string OutsideZone = "outside_zone";
    public const string ZoneMinimum = "zone_minimum";
    public const string BlockedDay = "blocked_day";
    public const string SlotFull = "slot_full";
    /// <summary>Sprint 8.4: another job in the same party room at the same time, or more guests than the room seats.</summary>
    public const string RoomTaken = "room_taken";
    public const string RoomCapacity = "room_capacity";

    public const int ReasonMax = 500;

    /// <summary>"24-hour", "90-minute", "2-day": how a lead time reads in a warning.</summary>
    public static string Duration(int minutes) =>
        minutes % 1440 == 0 && minutes > 2880 ? $"{minutes / 1440}-day"
        : minutes % 60 == 0 ? $"{minutes / 60}-hour"
        : $"{minutes}-minute";

    /// <summary>
    /// Every warning for an order: an item inside its lead time, the day over its guest or job cap (counting this order), a delivery with
    /// no zone, or a subtotal under the zone's minimum.
    /// </summary>
    public static List<CateringOrderWarning> For(
        DateTime nowUtc,
        DateTime deliverByUtc,
        IEnumerable<(string Name, int LeadTimeMinutes)> items,
        CateringCapacity? day,
        int guestCount,
        string serviceStyle,
        bool hasZone,
        int subtotalCents,
        int? zoneMinimumCents)
    {
        var warnings = new List<CateringOrderWarning>();
        var minutesAhead = (deliverByUtc - nowUtc).TotalMinutes;
        foreach (var (name, lead) in items)
            if (lead > 0 && minutesAhead < lead)
                warnings.Add(new(LeadTime, $"Inside the {Duration(lead)} lead time for {name}."));
        if (day is not null)
        {
            if (day.GuestCap is int guestCap && day.Guests + guestCount > guestCap)
                warnings.Add(new(GuestCap, $"Over the daily guest cap: {day.Guests + guestCount} of {guestCap} guests."));
            if (day.JobCap is int jobCap && day.Jobs + 1 > jobCap)
                warnings.Add(new(JobCap, $"Over the daily job cap: {day.Jobs + 1} of {jobCap} jobs."));
        }
        if (serviceStyle != CateringServiceStyles.Pickup && !hasZone)
            warnings.Add(new(OutsideZone, "Outside the delivery zones."));
        if (hasZone && zoneMinimumCents is int minimum && subtotalCents < minimum)
            warnings.Add(new(ZoneMinimum, $"Under the zone minimum of ${minimum / 100m:0.00}."));
        // Sprint 5.9: the storefront's own limits, which staff may pass with a reason.
        if (day?.BlockedReason is { } reason)
            warnings.Add(new(BlockedDay, $"A blocked day (Closed: {reason})."));
        else if (day?.Slots?.Closed is { } closed)
            warnings.Add(new(BlockedDay, $"A blocked day ({closed})."));
        else if (day?.Slots is { } slots && CateringSlots.Containing(slots, deliverByUtc) is { Full: true } slot)
            warnings.Add(new(SlotFull, $"The {CateringSlots.Clock(TimeOnly.ParseExact(slot.Time, "HH:mm"))} slot is full."));
        return warnings;
    }

    /// <summary>The refusal when warnings stand and no reason was given.</summary>
    public static string NeedsReason(IReadOnlyList<CateringOrderWarning> warnings) =>
        $"Continue anyway needs a short reason. {string.Join(" ", warnings.Select(w => w.Message))}";
}
