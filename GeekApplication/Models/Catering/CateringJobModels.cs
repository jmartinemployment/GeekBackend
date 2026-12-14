namespace GeekApplication.Models.Catering;

/// <summary>
/// A line on a job or a proposal. Sprint 2.4: FollowsGuests is true while a per-person line's quantity is ceil(guests / servings);
/// Status is included (in the total), optional (offered, not in the total) or internal (for the kitchen only, not in the total).
/// </summary>
public sealed record CateringLine(
    Guid Id,
    Guid CateringItemId,
    string Name,
    string PricingMode,
    int? Servings,
    int Quantity,
    int UnitPriceCents,
    bool FollowsGuests = false,
    string Status = CateringLineStatuses.Included,
    string? Section = null,
    string? ClientNote = null,
    string? KitchenNote = null,
    /// <summary>Sprint 4.2: the Geek-Accounting tax and rate (percent) the line was saved with; null and 0 when untaxed.</summary>
    string? TaxId = null,
    decimal TaxRate = 0,
    /// <summary>Sprint 4.5: the unit cost snapshot from the item when the line was saved; staff-only.</summary>
    int? UnitCostCents = null,
    /// <summary>Sprint 5.3: every choice group the item had, with what this line picked ("Sides: Arroz chaufa, Yuca frita").</summary>
    IReadOnlyList<CateringLineChoice>? Choices = null);

/// <summary>
/// A line as the line editor sends it (Sprint 2.4). A per-person line with no Quantity follows the guest count; typing a Quantity
/// fixes it. UnitPriceCents, when given, reprices the line. Status defaults to included.
/// </summary>
public sealed record CateringLineInput(
    Guid CateringItemId,
    int? Quantity,
    int? UnitPriceCents = null,
    string? Status = null,
    string? Section = null,
    string? ClientNote = null,
    string? KitchenNote = null,
    /// <summary>Sprint 5.3: picks per choice group. Null keeps a saved line's picks.</summary>
    IReadOnlyList<CateringLinePick>? Choices = null);

public static class CateringLineStatuses
{
    public const string Included = "included";
    public const string Optional = "optional";
    public const string Internal = "internal";

    public static bool IsKnown(string? status) => status is Included or Optional or Internal;

    /// <summary>Only an included line counts toward the total, the invoice and the deposit.</summary>
    public static bool InTotal(string? status) => status is null or Included;

    /// <summary>The kitchen makes included and internal lines; an optional one only once the client adds it.</summary>
    public static bool Made(string? status) => status is null or Included or Internal;

    /// <summary>What a client sees: included and optional lines, without the kitchen's notes. Internal lines are the kitchen's only.</summary>
    public static List<CateringLine> ForClient(IEnumerable<CateringLine> lines) =>
        lines.Where(line => line.Status != Internal).Select(line => line with { KitchenNote = null, UnitCostCents = null }).ToList();
}

public sealed record CateringJobSummary(
    Guid Id,
    string? AccountName,
    string? ContactName,
    string Channel,
    string ServiceStyle,
    int GuestCount,
    string Venue,
    string Status,
    int Revision,
    DateTime DeliverByAt,
    uint Version,
    Guid LocationId,
    /// <summary>Sprint 2.7: the total (included lines, delivery, tax), what is still owed, whether it is past due, and when it was made.</summary>
    int TotalCents = 0,
    int BalanceCents = 0,
    bool PastDue = false,
    DateTime CreatedAt = default);

public sealed record CateringJob(
    Guid Id,
    Guid LocationId,
    string? CustomerId,
    string? ContactId,
    string? AccountName,
    string? ContactName,
    Guid? SourceProposalVersionId,
    string Channel,
    string ServiceStyle,
    int GuestCount,
    string Venue,
    string? DietaryNotes,
    DateTime KitchenReadyAt,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt,
    string Status,
    int Revision,
    uint Version,
    IReadOnlyList<CateringLine> Lines,
    Guid? DeliveryZoneId,
    string? DeliveryZoneName,
    int DeliveryFeeCents,
    CateringEventNotes? EventNotes = null,
    /// <summary>Sprint 3.5: the booking, this part's name, every part on the booking (this one too), and the client subtotal setting.</summary>
    Guid? BookingId = null,
    string? PartName = null,
    IReadOnlyList<CateringPart>? Parts = null,
    bool ShowPartSubtotals = true,
    /// <summary>Sprint 4.1: the service charge, gratuity, discount and fees on this job.</summary>
    CateringCharges? Charges = null,
    /// <summary>Sprint 4.2: the taxes the charges were saved with, and the tax point (the event's date at its location).</summary>
    CateringChargeTaxes? ChargeTaxes = null,
    DateOnly? TaxPointDate = null,
    /// <summary>Sprint 5.6 and 5.7: a storefront order's hold, whether it waits for staff, its guest link and checkout facts.</summary>
    CateringStorefrontFacts? Storefront = null,
    /// <summary>Sprint 8.4: the party room the job holds.</summary>
    Guid? RoomId = null,
    string? RoomName = null);

/// <summary>A proposal version. A short quote request's draft leaves unknown fields null until staff fill them in (1.5).</summary>
public sealed record CateringProposal(
    Guid Id,
    int VersionNumber,
    int? GuestCount,
    string? ServiceStyle,
    string? Venue,
    string? DietaryNotes,
    DateTime? KitchenReadyAt,
    DateTime? DriverPickupAt,
    DateTime? DeliverByAt,
    DateTime? ServeEndAt,
    string Status,
    uint Version,
    IReadOnlyList<CateringLine> Lines,
    Guid? DeliveryZoneId = null,
    int? DeliveryFeeCents = null,
    int? TaxRatePpm = null,
    string? Terms = null,
    DateTime? SentAt = null,
    CateringEventNotes? EventNotes = null,
    CateringCharges? Charges = null,
    CateringChargeTaxes? ChargeTaxes = null);

public sealed record CateringQuoteSummary(
    Guid Id,
    string? AccountName,
    string? ContactName,
    int VersionNumber,
    int? GuestCount,
    string? Venue,
    DateTime? DeliverByAt,
    uint Version,
    Guid LocationId = default,
    DateOnly? EventDate = null,
    /// <summary>Sprint 7.2: the stage and since when, the client's total (null while incomplete), the newest activity, the follow-up day.</summary>
    string Stage = CateringQuoteStages.New,
    DateTime? StageSince = null,
    int? ValueCents = null,
    DateTime? LastActivityAt = null,
    DateOnly? FollowUpOn = null,
    string? LostReason = null,
    string? Source = null);

public sealed record CateringQuote(
    Guid Id,
    Guid BookingId,
    Guid LocationId,
    Guid? FulfillmentId,
    string? AccountName,
    string? ContactName,
    string? Source,
    string? Notes,
    CateringProposal Current,
    CateringQuoteRequest? Request = null,
    string? CustomerId = null,
    string? ContactId = null,
    CateringRequester? Requester = null,
    /// <summary>Sprint 6: the versions, the newest link, the activity, open change requests and the acceptance.</summary>
    CateringQuoteProposalFacts? Proposal = null,
    /// <summary>Sprint 7: the stage, follow-up and the client's earlier jobs.</summary>
    CateringQuotePipelineFacts? Pipeline = null,
    /// <summary>When the request or quote came in (7.4, the Request tab's "received").</summary>
    DateTime? ReceivedAt = null);

/// <summary>
/// Who asked, as they wrote it, while a quote is still a lead (P2.3). Cleared once the customer exists in Geek-Accounting.
/// </summary>
public sealed record CateringRequester(string? Name, string? Email, string? Phone, string? Company);

/// <summary>The guest's answers on a short quote request (1.5), exactly as given. ServiceStyle is "not_sure" when the guest did not know.</summary>
public sealed record CateringQuoteRequest(DateOnly? EventDate, int? ApproximateGuests, string? ServiceStyle, string? Budget, string? Message);

/// <summary>What /quote sends (1.5): contact, event date, approximate guests, a style or "not_sure", budget and message. No menu, no clock.</summary>
public sealed record CateringQuoteRequestCommand(
    Guid LocationId,
    string? ContactName,
    string? ContactEmail,
    string? ContactPhone,
    string? Company,
    DateOnly? EventDate,
    int? ApproximateGuests,
    string? ServiceStyle,
    string? Budget,
    string? Message,
    /// <summary>Sprint 7.6: where staff say the lead came from, on /quotes/new. A guest's own request on /quote is always "Quote request".</summary>
    string? Source = null);

public sealed record CateringEventCommand(
    Guid LocationId,
    string? AccountName,
    string? ContactName,
    string? ContactEmail,
    string? ContactPhone,
    string? Source,
    string? Notes,
    string ServiceStyle,
    int GuestCount,
    string Venue,
    string? DietaryNotes,
    DateTime KitchenReadyAt,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt,
    IReadOnlyList<CateringLineInput> Lines,
    Guid? DeliveryZoneId,
    string? CustomerId = null,
    string? ContactId = null,
    CateringEventNotes? EventNotes = null,
    /// <summary>Sprint 2.6: why a staff order continues past its warnings; kept with revision 1.</summary>
    string? OverrideReason = null,
    /// <summary>Sprint 4.1: the charges. On a quote revision null keeps the previous version's; on a new job or quote, none.</summary>
    CateringCharges? Charges = null);

public sealed record UpdateCateringJobCommand(
    int GuestCount,
    string ServiceStyle,
    string Venue,
    string? DietaryNotes,
    DateTime KitchenReadyAt,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt,
    string Status,
    CateringEventNotes? EventNotes = null,
    /// <summary>Sprint 3.3: the job's lines from the Menu tab. Null keeps them; a kept line keeps its name and price unless repriced.</summary>
    IReadOnlyList<CateringLineInput>? Lines = null,
    /// <summary>Sprint 4.1: the charges. Null keeps them.</summary>
    CateringCharges? Charges = null,
    /// <summary>Sprint 8.4: why the save continues past a party room's warnings (another job in the room, too many guests).</summary>
    string? OverrideReason = null);

public sealed record CateringJobWrite(CateringJob? Job, string? Error, string? ErrorCode)
{
    public bool IsSuccess => Job is not null && ErrorCode is null;

    public static CateringJobWrite Ok(CateringJob job) => new(job, null, null);

    public static CateringJobWrite Fail(string error, string errorCode) => new(null, error, errorCode);

    public static CateringJobWrite Stale(CateringJob current) =>
        new(current, "The job changed. Reload it and try again.", CateringFailureCodes.Conflict);
}

public sealed record CateringConfirmWrite(CateringJob? Job, CateringQuote? Quote, string? Error, string? ErrorCode)
{
    public bool IsSuccess => Job is not null && ErrorCode is null;

    public static CateringConfirmWrite Ok(CateringJob job) => new(job, null, null, null);

    public static CateringConfirmWrite Fail(string error, string errorCode) => new(null, null, error, errorCode);

    public static CateringConfirmWrite Stale(CateringQuote current) =>
        new(null, current, "The quote changed. Reload it and try again.", CateringFailureCodes.Conflict);
}

public sealed record CateringQuoteWrite(CateringQuote? Quote, string? Error, string? ErrorCode)
{
    public bool IsSuccess => Quote is not null && ErrorCode is null;

    public static CateringQuoteWrite Ok(CateringQuote quote) => new(quote, null, null);

    public static CateringQuoteWrite Fail(string error, string errorCode) => new(null, error, errorCode);

    public static CateringQuoteWrite Stale(CateringQuote current) =>
        new(current, "The quote changed. Reload it and try again.", CateringFailureCodes.Conflict);
}
