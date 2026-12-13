namespace GeekApplication.Models.Catering;

/// <summary>How a guest pays at checkout (Sprint 5.6): by card through Geek-POS, or on invoice as a recognized house account.</summary>
public static class CateringPaymentChoices
{
    public const string Card = "card";
    public const string Invoice = "invoice";

    public static bool IsKnown(string? value) => value is Card or Invoice;
}

/// <summary>
/// A storefront order's own facts (Sprint 5.6, 5.7): held for payment until a moment, waiting for staff to accept it, the guest's link,
/// and what the guest gave at checkout (PO, cost center, a tax-exempt request).
/// </summary>
public sealed record CateringStorefrontFacts(
    bool AwaitingAcceptance, DateTime? HoldExpiresAt, string? GuestToken, string? PoNumber, string? CostCenter, bool TaxExemptRequested);

/// <summary>
/// The checkout a guest sends (Sprint 5.6): the order from steps 1 and 2, and from step 3 the company, PO, cost center, a tax-exempt
/// request, notes for the driver, and the payment. HouseToken is the sealed proof of a house account the guest recognized by code.
/// </summary>
public sealed record CateringGuestCheckoutCommand(
    CateringGuestOrderCommand Order,
    string? Company,
    string? PoNumber,
    string? CostCenter,
    bool TaxExemptRequested,
    string? DriverNote,
    string Payment,
    string? HouseToken = null);

/// <summary>
/// What GeekAPI asks the store to place: the order as a job, the checkout facts, and how long to hold the slot for payment (null: no
/// payment is taken now, as on invoice).
/// </summary>
public sealed record CateringStorefrontPlaceCommand(
    CateringEventCommand Event, string? PoNumber, string? CostCenter, bool TaxExemptRequested, int? HoldMinutes, string? Menu = null);

public static class CateringStorefrontOutcomes
{
    /// <summary>The slot is held while the guest pays.</summary>
    public const string Held = "held";
    public const string Confirmed = "confirmed";
    /// <summary>Over the auto-accept limit: staff accept or decline it (5.7).</summary>
    public const string Waiting = "waiting";
    /// <summary>The slot filled first: nothing was placed (or, after payment, the payment is refunded).</summary>
    public const string Full = "full";
}

/// <summary>
/// The answer to placing or confirming a storefront order. Job is null when the slot was full. DueNowCents is what the guest pays now
/// (the schedule's first installment); NextOpen is the next open time when the slot filled.
/// </summary>
/// <para>Settled is true only on the call that confirmed the order or set it waiting, so its notification and email go out once.</para>
public sealed record CateringStorefrontOrder(
    CateringJob? Job, string? GuestToken, string Outcome, int TotalCents, int DueNowCents, DateTime? HoldExpiresAt, CateringSlot? NextOpen,
    bool Settled = false);

/// <summary>A line as the guest's confirmation shows it, and as "Order again" refills the cart.</summary>
public sealed record CateringGuestOrderLine(Guid CateringItemId, string Name, int Quantity, bool FollowsGuests, int UnitPriceCents,
    IReadOnlyList<CateringLineChoice> Choices);

/// <summary>
/// The guest's own view of an order (Sprint 5.6): its number, what happens next, when and where, the lines and the total. Read by its
/// guest link only, and never naming a staff field.
/// </summary>
public sealed record CateringGuestOrderView(
    string Number, string Status, string NextStep, Guid LocationId, DateTime DeliverByAt, string? TimeZone, bool Delivery, string Venue,
    int GuestCount, IReadOnlyList<CateringGuestOrderLine> Lines, int TotalCents, string? ContactName, string? PoNumber);

/// <summary>A house account (a customer the business lets pay later), found by an email on it.</summary>
public sealed record CateringHouseAccount(string CustomerId, string? ContactId, string Name, string Email);

/// <summary>A code issued to a house account's email; the code goes to GeekAPI only, which emails it.</summary>
public sealed record CateringHouseCode(string Code, CateringHouseAccount Account, int Minutes);

public sealed record CateringHouseCodeRequest(string Email);

public sealed record CateringHouseCodeCheck(string Email, string Code);

public static class CateringStorefront
{
    /// <summary>How long a slot is held while the guest pays.</summary>
    public const int HoldMinutes = 15;

    public const int HouseCodeMinutes = 10;

    public const int HouseCodeAttempts = 5;

    /// <summary>The order number a guest reads: the first eight characters of its id.</summary>
    public static string Number(Guid id) => id.ToString("N")[..8].ToUpperInvariant();

    /// <summary>What happens next, in the guest's words: confirmed, or a call within the location's own reply time.</summary>
    public static string NextStep(string outcome, string? replyTime) => outcome switch
    {
        CateringStorefrontOutcomes.Waiting => string.IsNullOrWhiteSpace(replyTime)
            ? "We'll confirm by phone shortly."
            : $"We'll confirm by phone within {replyTime.Trim()}.",
        CateringStorefrontOutcomes.Held => "Finish paying to confirm your order.",
        CateringStorefrontOutcomes.Full => "That time filled up. Pick another time.",
        "cancelled" => "This order was cancelled.",
        _ => "Confirmed. We'll see you then.",
    };

    /// <summary>A normalized email for matching a house account; null when it is not one.</summary>
    public static string? Email(string? email)
    {
        var e = email?.Trim().ToLowerInvariant();
        return e is { Length: >= 3 and <= 254 } && e.Contains('@', StringComparison.Ordinal) ? e : null;
    }
}
