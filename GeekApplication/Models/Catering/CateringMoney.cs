namespace GeekApplication.Models.Catering;

public static class CateringDocumentKinds
{
    public const string Proposal = "proposal";
    public const string BeoKitchen = "beo_kitchen";
    public const string BeoFoh = "beo_foh";
    public const string BeoDriver = "beo_driver";
    public const string Invoice = "invoice";
    public const string Label = "label";

    public static readonly string[] Fulfillment = [BeoKitchen, BeoFoh, BeoDriver, Invoice];

    public static bool IsKnown(string kind) =>
        kind is Proposal or BeoKitchen or BeoFoh or BeoDriver or Invoice or Label;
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
        foreach (var line in lines)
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

    /// <summary>A certificate applies only while the account is exempt and the expiry has not passed. No expiry means it still applies.</summary>
    public static bool CertificateApplies(bool taxExempt, DateOnly? expiresOn, DateOnly today) =>
        taxExempt && (expiresOn is null || expiresOn.Value >= today);
}

public sealed record CateringAccount(
    Guid Id,
    Guid LocationId,
    string Name,
    string? BillingEmail,
    string? Terms,
    int? CreditLimitCents,
    bool TaxExempt,
    string? TaxCertificate,
    DateOnly? TaxCertificateExpiresOn);

public sealed record UpdateCateringAccountCommand(
    string? Terms,
    int? CreditLimitCents,
    bool TaxExempt,
    string? TaxCertificate,
    DateOnly? TaxCertificateExpiresOn);

public sealed record CateringPayment(
    Guid Id,
    Guid BookingId,
    Guid? FulfillmentId,
    int AmountCents,
    string Purpose,
    DateTime? VoidedAt,
    string? VoidReason,
    DateTime CreatedAt);

public sealed record RecordCateringPaymentCommand(int AmountCents, string Purpose);

public sealed record VoidCateringPaymentCommand(string Reason);

public sealed record CateringJobMoney(
    int SubtotalCents,
    int AppliedCents,
    int BalanceDueCents,
    bool TaxExemptApplies,
    string? TaxNote,
    IReadOnlyList<CateringPayment> Payments);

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
