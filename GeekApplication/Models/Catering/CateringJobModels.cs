namespace GeekApplication.Models.Catering;

public sealed record CateringLine(
    Guid Id,
    Guid CateringItemId,
    string Name,
    string PricingMode,
    int? Servings,
    int Quantity,
    int UnitPriceCents);

public sealed record CateringLineInput(Guid CateringItemId, int? Quantity);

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
    Guid LocationId);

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
    int DeliveryFeeCents);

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
    DateTime? SentAt = null);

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
    DateOnly? EventDate = null);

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
    CateringRequester? Requester = null);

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
    string? Message);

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
    string? ContactId = null);

public sealed record UpdateCateringJobCommand(
    int GuestCount,
    string ServiceStyle,
    string Venue,
    string? DietaryNotes,
    DateTime KitchenReadyAt,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt,
    string Status);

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
