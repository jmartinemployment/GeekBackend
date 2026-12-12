using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>
/// One event from Geek-Accounting (Track P2.2), after GeekAPI verified its signature: its id (for duplicates), the workspace sequence (for
/// order), its type and its data. Types: customer.changed, contact.changed, invoice.issued, invoice.voided, invoice.balance_changed,
/// invoice.paid, receipt.recorded, receipt.reversed, allocation.created, tax.changed.
/// </summary>
public sealed record CateringBooksEvent(string EventId, long Sequence, string Type, JsonElement Data);

/// <summary>What applying an event did: nothing for a duplicate; otherwise the jobs whose Geek-Accounting invoice it touched.</summary>
public sealed record CateringBooksEventResult(bool Duplicate, IReadOnlyList<Guid> JobIds);

public static class CateringBooksEventTypes
{
    public const string CustomerChanged = "customer.changed";
    public const string ContactChanged = "contact.changed";
    public const string InvoiceIssued = "invoice.issued";
    public const string InvoiceVoided = "invoice.voided";
    public const string InvoiceBalanceChanged = "invoice.balance_changed";
    public const string InvoicePaid = "invoice.paid";
    public const string ReceiptRecorded = "receipt.recorded";
    public const string AllocationCreated = "allocation.created";
    /// <summary>A payment reversed in Geek-Accounting (a bounced check, a returned transfer): its payment here is reversed too.</summary>
    public const string ReceiptReversed = "receipt.reversed";
    public const string TaxChanged = "tax.changed";

    public static readonly string[] All =
        [CustomerChanged, ContactChanged, InvoiceIssued, InvoiceVoided, InvoiceBalanceChanged, InvoicePaid, ReceiptRecorded, ReceiptReversed, AllocationCreated, TaxChanged];

    public static bool IsInvoice(string type) => type is InvoiceIssued or InvoiceVoided or InvoiceBalanceChanged or InvoicePaid;
}

/// <summary>A job's Geek-Accounting invoice as the event-fed copy knows it (P2.2). Never the truth; Geek-Accounting is.</summary>
public sealed record CateringBooksInvoice(string InvoiceId, string? Number, string Status, long TotalCents, long BalanceCents, DateTime UpdatedAt);

/// <summary>
/// One event from Geek-POS (Track P3.4), after GeekAPI verified its Standard Webhooks signature: merchant.onboarded, payment.captured,
/// payment.failed, payment.refunded, dispute.opened, dispute.closed. Data is the CloudEvent's data.
/// </summary>
public sealed record CateringPosEvent(string EventId, string Type, JsonElement Data);

public static class CateringPosEventTypes
{
    public const string MerchantOnboarded = "merchant.onboarded";
    public const string PaymentCaptured = "payment.captured";
    public const string PaymentFailed = "payment.failed";
    public const string PaymentRefunded = "payment.refunded";
    public const string DisputeOpened = "dispute.opened";
    public const string DisputeClosed = "dispute.closed";

    /// <summary>Geek-Cater names the job a payment is for in its Geek-POS reference: "job:{fulfillment id}".</summary>
    public static string ReferenceFor(Guid fulfillmentId) => $"job:{fulfillmentId}";

    public static Guid? JobOf(string? reference) =>
        reference is { Length: > 4 } r && r.StartsWith("job:", StringComparison.Ordinal) && Guid.TryParse(r[4..], out var id) ? id : null;
}
