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
    public const string Cancelled = "cancelled";

    public static readonly string[] All = [Draft, Confirmed, InProduction, OutForDelivery, Cancelled];

    /// <summary>The default /jobs board. A draft and a cancelled job stay off it.</summary>
    public static readonly string[] Operations = [Confirmed, InProduction, OutForDelivery];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);

    public static bool IsOperations(string value) => Operations.Contains(value);
}

public static class CateringProposalStatuses
{
    public const string Draft = "draft";
    public const string Superseded = "superseded";
    public const string Confirmed = "confirmed";
    public const string Cancelled = "cancelled";

    public static readonly string[] All = [Draft, Superseded, Confirmed, Cancelled];

    public static bool IsKnown(string? value) => value is not null && All.Contains(value);
}
