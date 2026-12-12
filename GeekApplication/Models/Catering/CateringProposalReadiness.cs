namespace GeekApplication.Models.Catering;

/// <summary>
/// What a proposal version still needs before it can be sent or confirmed (blueprint 1.5). A draft may be saved with any of these
/// empty; Send and Confirm refuse it with a plain list of what is missing. A pickup needs no venue.
/// </summary>
public static class CateringProposalReadiness
{
    public static IReadOnlyList<string> Missing(
        int? guestCount,
        string? serviceStyle,
        DateTime? kitchenReadyAt,
        DateTime? driverPickupAt,
        DateTime? deliverByAt,
        DateTime? serveEndAt,
        string? venue,
        int lineCount)
    {
        var missing = new List<string>();
        if (guestCount is null or < 1) missing.Add("guest count");
        if (!CateringServiceStyles.IsKnown(serviceStyle)) missing.Add("service style");
        if (deliverByAt is null) missing.Add("deliver-by time");
        if (kitchenReadyAt is null) missing.Add("kitchen-ready time");
        if (driverPickupAt is null) missing.Add("driver-pickup time");
        if (serveEndAt is null) missing.Add("serve-end time");
        if (serviceStyle != CateringServiceStyles.Pickup && string.IsNullOrWhiteSpace(venue)) missing.Add("venue or address");
        if (lineCount < 1) missing.Add("at least one menu line");
        return missing;
    }

    public static IReadOnlyList<string> Missing(CateringProposal p) =>
        Missing(p.GuestCount, p.ServiceStyle, p.KitchenReadyAt, p.DriverPickupAt, p.DeliverByAt, p.ServeEndAt, p.Venue, p.Lines.Count);

    /// <summary>"Before sending, add: guest count, service style and at least one menu line."</summary>
    public static string Refusal(string doing, IReadOnlyList<string> missing) =>
        missing.Count == 1
            ? $"Before {doing}, add: {missing[0]}."
            : $"Before {doing}, add: {string.Join(", ", missing.Take(missing.Count - 1))} and {missing[^1]}.";
}

/// <summary>The guest's style answer on /quote: a service style, or "not_sure".</summary>
public static class CateringQuoteStyles
{
    public const string NotSure = "not_sure";

    public static bool IsKnown(string? value) => value == NotSure || CateringServiceStyles.IsKnown(value);
}
