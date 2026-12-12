namespace GeekApplication.Models.Catering;

/// <summary>One part of a booking as its siblings see it (Sprint 3.5): its name, when it delivers, its status and revision.</summary>
public sealed record CateringPart(Guid Id, string? PartName, DateTime DeliverByAt, string Status, int Revision);

/// <summary>
/// "Add a part" (Sprint 3.5): the next fulfillment on the booking, named, with its own four clocks. It starts from the current part's
/// service, guests, venue, zone and notes, with no lines; staff add its menu. CurrentPartName names the current part when it has none.
/// </summary>
public sealed record AddCateringPartCommand(
    string PartName,
    string? CurrentPartName,
    DateTime KitchenReadyAt,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt);

/// <summary>A part's total on the booking (cancelled parts are listed, at zero).</summary>
public sealed record CateringPartMoney(Guid Id, string? PartName, string Status, int TotalCents);

/// <summary>
/// The whole booking's money (Sprint 3.5): every part's total, what was paid across the booking, and the balance. One invoice and one
/// payment schedule cover the booking (4.3, 4.7). A cancelled part counts nothing.
/// </summary>
public sealed record CateringBookingMoney(Guid BookingId, IReadOnlyList<CateringPartMoney> Parts, int TotalCents, int AppliedCents, int BalanceCents, bool ShowPartSubtotals);

public sealed record UpdateCateringBookingCommand(bool ShowPartSubtotals);
