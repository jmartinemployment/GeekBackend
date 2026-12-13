namespace GeekApplication.Models.Catering;

public static class CateringServiceStyles
{
    public const string Pickup = "pickup";
    public const string DropOff = "drop_off";
    public const string Buffet = "buffet";
    public const string Plated = "plated";
    public const string OnSite = "on_site";
    public const string PartyRoom = "party_room";

    public static readonly string[] All = [Pickup, DropOff, Buffet, Plated, OnSite, PartyRoom];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class CateringZoneRules
{
    /// <summary>A null zone is not an error. A pickup cannot carry one. The fee is copied only when this returns null.</summary>
    public static string? Refusal(string serviceStyle, bool zoneAtLocation, int subtotalCents, int minimumSubtotalCents)
    {
        if (serviceStyle == CateringServiceStyles.Pickup)
            return "A pickup has no delivery zone.";
        if (!zoneAtLocation)
            return "That delivery zone does not exist for this location.";
        if (subtotalCents < minimumSubtotalCents)
            return "The order is under that zone's minimum.";
        return null;
    }
}

public static class CateringChannels
{
    public const string Phone = "phone";
    public const string Storefront = "storefront";
    public const string Proposal = "proposal";

    public static readonly string[] All = [Phone, Storefront, Proposal];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}

public static class CateringJobStatuses
{
    public const string Draft = "draft";
    public const string Confirmed = "confirmed";
    public const string InProduction = "in_production";
    public const string OutForDelivery = "out_for_delivery";
    public const string Delivered = "delivered";
    public const string Completed = "completed";
    public const string Cancelled = "cancelled";

    public static readonly string[] All = [Draft, Confirmed, InProduction, OutForDelivery, Delivered, Completed, Cancelled];

    /// <summary>The default /jobs board. A draft, a completed and a cancelled job stay off it; a delivered job still owes or is waiting for its next local day.</summary>
    public static readonly string[] Operations = [Confirmed, InProduction, OutForDelivery, Delivered];

    /// <summary>The kitchen board: a delivered job has left the kitchen, so it is not on it.</summary>
    public static readonly string[] Kitchen = [Confirmed, InProduction, OutForDelivery];

    /// <summary>Set only by the system (1.3): Delivered by a recorded proof, Completed by the step after delivery or the payment that clears the balance.</summary>
    public static readonly string[] SetBySystem = [Delivered, Completed];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);

    public static bool IsOperations(string value) => Operations.Contains(value);
}

public static class CateringProposalStatuses
{
    public const string Draft = "draft";
    public const string Superseded = "superseded";
    /// <summary>Sprint 6.3: the client accepted it; it becomes Confirmed when its deposit is paid or staff confirm it into a job.</summary>
    public const string Accepted = "accepted";
    public const string Confirmed = "confirmed";
    public const string Cancelled = "cancelled";

    public static readonly string[] All = [Draft, Superseded, Accepted, Confirmed, Cancelled];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}
