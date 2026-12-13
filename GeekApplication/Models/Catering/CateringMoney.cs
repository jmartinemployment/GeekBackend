using System.Globalization;

namespace GeekApplication.Models.Catering;

public static class CateringDocumentKinds
{
    public const string Proposal = "proposal";
    public const string BeoKitchen = "beo_kitchen";
    public const string BeoFoh = "beo_foh";
    public const string BeoDriver = "beo_driver";
    public const string Invoice = "invoice";
    public const string Label = "label";
    /// <summary>Sprint 6.3: the accepted version, stamped with who accepted it, when, from where, and the booking row version.</summary>
    public const string Acceptance = "acceptance";

    public static readonly string[] Fulfillment = [BeoKitchen, BeoFoh, BeoDriver, Invoice];

    public static bool IsKnown(string kind) =>
        kind is Proposal or Acceptance or BeoKitchen or BeoFoh or BeoDriver or Invoice or Label;
}

public static class CateringPaymentPurposes
{
    public const string Deposit = "deposit";
    public const string Balance = "balance";
}

public static class CateringBalances
{
    public static int Subtotal(IEnumerable<CateringLine> lines)
    {
        var total = 0;
        // Optional and internal lines are on the job and not in its total (Sprint 2.4).
        foreach (var line in lines)
            if (CateringLineStatuses.InTotal(line.Status))
                total = checked(total + line.Quantity * line.UnitPriceCents);
        return total;
    }

    public static int Applied(IEnumerable<CateringPayment> payments)
    {
        var total = 0;
        foreach (var payment in payments)
        {
            if (payment.VoidedAt is null)
                total = checked(total + payment.AmountCents);
        }
        return total;
    }

    public static int Due(int subtotalCents, int appliedCents) => subtotalCents - appliedCents;

    /// <summary>Half-up. A zero rate charges nothing. Callers pass a rate only when the location has one.</summary>
    public static int TaxCents(int subtotalCents, int taxRatePpm)
    {
        if (subtotalCents <= 0 || taxRatePpm <= 0) return 0;
        var product = (long)subtotalCents * taxRatePpm;
        return (int)((product + 500_000L) / 1_000_000L);
    }

    public static string FormatTaxPercent(int taxRatePpm) =>
        (taxRatePpm / 10_000m).ToString("0.###", CultureInfo.InvariantCulture) + "%";

    /// <summary>A certificate applies only while the account is exempt and the expiry has not passed. No expiry means it still applies.</summary>
    public static bool CertificateApplies(bool taxExempt, DateOnly? expiresOn, DateOnly today) =>
        taxExempt && (expiresOn is null || expiresOn.Value >= today);
}

public sealed record CateringPayment(
    Guid Id,
    Guid BookingId,
    Guid? FulfillmentId,
    int AmountCents,
    string Purpose,
    DateTime? VoidedAt,
    string? VoidReason,
    DateTime CreatedAt,
    string? AccountGoReceiptId = null,
    int? AccountGoUnappliedCents = null,
    /// <summary>Track P3.5: taken through Geek-POS (by card or PayPal); Paid (settling) until its Geek-Accounting receipt arrives.</summary>
    Guid? PosPaymentId = null,
    string? MethodSummary = null,
    /// <summary>Track P3.6: refunded since; the payment counts for its amount less this.</summary>
    int RefundedCents = 0);

public sealed record RecordCateringPaymentCommand(int AmountCents, string Purpose);

/// <summary>
/// The payment's receipt in Geek-Accounting (P2.4) and how much of it is not applied to an invoice yet. A payment takes its receipt once;
/// the unapplied amount only goes down.
/// </summary>
public sealed record SetCateringPaymentBooksCommand(string ReceiptId, int UnappliedCents);

/// <summary>A payment catering holds that is not a receipt in Geek-Accounting yet (Sprint 4.3: earlier deposits move there).</summary>
public sealed record CateringUnsentPayment(Guid FulfillmentId, Guid PaymentId);

public sealed record VoidCateringPaymentCommand(string Reason);

public sealed record CateringJobMoney(
    int SubtotalCents,
    int AppliedCents,
    int BalanceDueCents,
    bool TaxExemptApplies,
    string? TaxNote,
    IReadOnlyList<CateringPayment> Payments,
    int TaxCents,
    int DeliveryFeeCents,
    /// <summary>Sprint 4.1: every line and charge as the invoice carries it, and the totals.</summary>
    CateringMoneyBreakdown? Breakdown = null,
    /// <summary>Sprint 4.5: cost, margin and margin percent, staff-only.</summary>
    CateringMargin? Margin = null);

/// <summary>
/// The margin line (Sprint 4.5), staff-only. Cost is every line the kitchen makes (included and internal) at the unit cost snapshot on
/// the line. Revenue is the total less tax and the gratuity (the gratuity is the staff's). Lines without a cost are counted in
/// <see cref="LinesWithoutCost"/>, so a margin is never shown as better than it is without saying so.
/// </summary>
public sealed record CateringMargin(int CostCents, int RevenueCents, int MarginCents, decimal? MarginPercent, int LinesWithoutCost)
{
    public static CateringMargin Of(IEnumerable<CateringLine> lines, CateringMoneyBreakdown money)
    {
        var made = lines.Where(l => CateringLineStatuses.Made(l.Status)).ToList();
        var cost = made.Sum(l => (l.UnitCostCents ?? 0) * l.Quantity);
        var revenue = money.TotalCents - money.TaxCents - money.GratuityCents;
        var margin = revenue - cost;
        return new CateringMargin(cost, revenue, margin, revenue > 0 ? Math.Round(margin * 100m / revenue, 1) : null,
            made.Count(l => l.UnitCostCents is null));
    }
}

public sealed record CateringDocumentInfo(
    Guid Id,
    Guid? FulfillmentId,
    Guid? ProposalVersionId,
    int Revision,
    string Kind,
    DateTime? VoidedAt,
    DateTime CreatedAt);

public sealed record CateringDocumentFile(byte[] Pdf, string Kind, int Revision);

public sealed record SaveCateringDocumentCommand(
    Guid? FulfillmentId,
    Guid? ProposalVersionId,
    int Revision,
    string Kind,
    byte[] Pdf);
