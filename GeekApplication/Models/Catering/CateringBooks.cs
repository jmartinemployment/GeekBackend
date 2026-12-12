using System.Globalization;
using GeekApplication.Results;

namespace GeekApplication.Models.Catering;

/// <summary>
/// Geek-Accounting (AccountGo) keeps the customer and the invoice. Catering keeps the job and the AccountGo ids that point at them.
/// </summary>
public static class CateringBooksKinds
{
    public const string Invoice = "invoice";
}

/// <summary>An AccountGo record catering created for one job revision.</summary>
public sealed record CateringBooksDocument(
    Guid Id,
    Guid FulfillmentId,
    int Revision,
    string Kind,
    string AccountGoId,
    string? AccountGoNumber,
    DateTime CreatedAt);


public sealed record SaveCateringBooksDocumentCommand(
    Guid FulfillmentId,
    int Revision,
    string Kind,
    string AccountGoId,
    string? AccountGoNumber);

/// <summary>What GeekAPI answers for a job: whether Geek-Accounting is connected, and what has been sent to it.</summary>
/// <summary>A job's Geek-Accounting records; Invoices are the event-fed copy of their status and balance (P2.2).</summary>
public sealed record CateringJobBooks(
    bool Connected, string? AccountGoCustomerId, IReadOnlyList<CateringBooksDocument> Documents, IReadOnlyList<CateringBooksInvoice>? Invoices = null);


/// <summary>IsGratuity (P2.5): Geek-Accounting posts the line to the workspace's Gratuities Payable liability, never revenue.</summary>
/// <summary>DiscountPercent (Sprint 4.1): the discount on a food line, as Geek-Accounting's line discount (0 to 100, two decimals).</summary>
public sealed record AccountGoInvoiceLineDraft(string Description, decimal Quantity, decimal UnitAmount, string? TaxId, bool IsGratuity = false, decimal DiscountPercent = 0);

/// <summary>A draft invoice. Staff review and issue it in Geek-Accounting; a draft does not post to the ledger.</summary>
public sealed record AccountGoInvoiceDraft(
    string CustomerId,
    DateOnly InvoiceDate,
    string ReferenceNo,
    string Notes,
    IReadOnlyList<AccountGoInvoiceLineDraft> Lines);

/// <summary>Money taken before (or without) an invoice: a receipt credited to the customer's advances (P2.4). Dollars.</summary>
public sealed record AccountGoReceiptDraft(string CustomerId, DateOnly Date, decimal Amount, string? ReferenceNo, string? Memo);

/// <summary>What one allocation applied to the invoice, and what is left on the receipt. Dollars.</summary>
public sealed record AccountGoAllocation(decimal Applied, decimal Unallocated);

public sealed record AccountGoInvoiceRef(string Id, string? Number);

public static class CateringBooksInvoices
{
    /// <summary>
    /// One invoice line per job line, at the price saved on the job. The delivery fee is its own line with no tax,
    /// as the job balance charges it. A tax-exempt account with a certificate that applies gets no tax on any line.
    /// Otherwise a job the location taxes needs the Geek-Accounting tax to put on its lines; without it nothing is sent.
    /// </summary>
    public static Result<AccountGoInvoiceDraft> Build(
        CateringJob job,
        CateringJobMoney money,
        string accountGoCustomerId,
        string? accountGoTaxId,
        DateOnly today)
    {
        if (job.Lines.Count == 0)
            return Result<AccountGoInvoiceDraft>.Failure("This job has no lines to invoice.", CateringFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(accountGoCustomerId))
            return Result<AccountGoInvoiceDraft>.Failure("This job's account is not a Geek-Accounting customer yet.", CateringFailureCodes.InvalidRequest);

        string? taxId = null;
        if (!money.TaxExemptApplies && money.TaxCents > 0)
        {
            taxId = string.IsNullOrWhiteSpace(accountGoTaxId) ? null : accountGoTaxId.Trim();
            if (taxId is null)
                return Result<AccountGoInvoiceDraft>.Failure(
                    "This job is taxed. Choose this business's Geek-Accounting tax in Settings › Geek-Accounting before sending the invoice.",
                    CateringFailureCodes.InvalidRequest);
        }

        // Sprint 4.1: the invoice carries exactly the lines catering computes (CateringMoney): included food lines with the discount
        // percent, the service charge, the gratuity (to the gratuity liability), each fee and the delivery fee, each taxed as computed.
        // Job money always carries its breakdown; without one (an older caller), a taxed job's food and taxable charges are marked taxed
        // (any positive rate marks them; the tax id says which tax Geek-Accounting applies).
        var breakdown = money.Breakdown ?? CateringMoney.Of(job.Lines, job.Charges, money.DeliveryFeeCents,
            money.TaxExemptApplies || money.TaxCents <= 0 ? null : 1, money.TaxExemptApplies);
        var lines = breakdown.Lines.Select(line =>
        {
            var description = line.Kind == CateringMoneyLineKinds.Delivery && !string.IsNullOrWhiteSpace(job.DeliveryZoneName)
                ? $"Delivery, {job.DeliveryZoneName}"
                : line.Description;
            return new AccountGoInvoiceLineDraft(description, line.Quantity, Dollars(line.UnitPriceCents), line.Taxed ? taxId : null,
                line.IsGratuity, line.DiscountPercent);
        }).ToList();

        var reference = $"Catering job {job.Id.ToString("N")[..8]} revision {job.Revision}";
        var notes = $"{job.ServiceStyle}, {job.GuestCount} guests, deliver by {job.DeliverByAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. {job.Venue}".Trim();
        if (money.TaxNote is { Length: > 0 } note)
            notes = $"{notes}\n{note}";

        return Result<AccountGoInvoiceDraft>.Success(new AccountGoInvoiceDraft(
            accountGoCustomerId.Trim(),
            today,
            reference,
            notes,
            lines));
    }

    private static decimal Dollars(int cents) => cents / 100m;
}
