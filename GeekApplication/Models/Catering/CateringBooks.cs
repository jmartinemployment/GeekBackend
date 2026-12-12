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
    IReadOnlyList<AccountGoInvoiceLineDraft> Lines,
    /// <summary>Sprint 4.2: the event's date. Geek-Accounting gives new lines the tax in force on it, as catering did.</summary>
    DateOnly? TaxPointDate = null);

/// <summary>Money taken before (or without) an invoice: a receipt credited to the customer's advances (P2.4). Dollars.</summary>
public sealed record AccountGoReceiptDraft(string CustomerId, DateOnly Date, decimal Amount, string? ReferenceNo, string? Memo);

/// <summary>What one allocation applied to the invoice, and what is left on the receipt. Dollars.</summary>
public sealed record AccountGoAllocation(decimal Applied, decimal Unallocated);

public sealed record AccountGoInvoiceRef(string Id, string? Number);

public static class CateringBooksInvoices
{
    /// <summary>
    /// The invoice carries exactly the lines catering computes (Sprint 4.1): included food lines with the discount percent, the service
    /// charge, the gratuity (to the gratuity liability), each fee and the delivery fee. Each line names the Geek-Accounting tax it was
    /// saved with (Sprint 4.2), and the invoice names the event's date as its tax point, so Geek-Accounting's tax equals catering's to
    /// the cent. A tax-exempt account with a certificate that applies gets no tax on any line. <paramref name="accountGoTaxId"/> is
    /// only for a taxed line saved before lines kept their tax, with no tax of its own.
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

        var fallbackTax = string.IsNullOrWhiteSpace(accountGoTaxId) ? null : accountGoTaxId.Trim();
        var breakdown = money.Breakdown ?? CateringMoney.Of(job.Lines, job.Charges, money.DeliveryFeeCents, job.ChargeTaxes, money.TaxExemptApplies);
        if (breakdown.Lines.Any(line => line.Taxed && line.TaxId is null) && fallbackTax is null)
            return Result<AccountGoInvoiceDraft>.Failure(
                "A taxed line has no Geek-Accounting tax. Map the tax categories in Settings › Tax, then save the job again.",
                CateringFailureCodes.InvalidRequest);
        var lines = breakdown.Lines.Select(line =>
        {
            var description = line.Kind == CateringMoneyLineKinds.Delivery && !string.IsNullOrWhiteSpace(job.DeliveryZoneName)
                ? $"Delivery, {job.DeliveryZoneName}"
                : line.Description;
            return new AccountGoInvoiceLineDraft(description, line.Quantity, Dollars(line.UnitPriceCents), line.Taxed ? line.TaxId ?? fallbackTax : null,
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
            lines,
            job.TaxPointDate ?? DateOnly.FromDateTime(job.DeliverByAt)));
    }

    /// <summary>
    /// The booking's invoice (Sprint 4.7): every live part's lines and charges as its money carries them, each part's lines named by the
    /// part when the booking has more than one, at the tax each was saved with. The tax point is the earliest part's.
    /// </summary>
    public static Result<AccountGoInvoiceDraft> BuildBooking(
        IReadOnlyList<(CateringJob Job, CateringJobMoney Money)> parts,
        string accountGoCustomerId,
        DateOnly today)
    {
        if (parts.Count == 0) return Result<AccountGoInvoiceDraft>.Failure("This booking has no part to invoice.", CateringFailureCodes.InvalidRequest);
        var named = parts.Count > 1;
        var lines = new List<AccountGoInvoiceLineDraft>();
        foreach (var (job, money) in parts)
        {
            var built = Build(job, money, accountGoCustomerId, null, today);
            if (!built.IsSuccess) return built;
            var label = job.PartName ?? job.DeliverByAt.ToString("MMM d", CultureInfo.InvariantCulture);
            lines.AddRange(built.Value!.Lines.Select(line => named ? line with { Description = $"{label}: {line.Description}" } : line));
        }
        var first = parts.OrderBy(p => p.Job.DeliverByAt).First().Job;
        var bookingId = first.BookingId ?? first.Id;
        var notes = string.Join("\n", parts.Select(p =>
            $"{(named ? $"{p.Job.PartName ?? "Part"}: " : "")}{p.Job.ServiceStyle}, {p.Job.GuestCount} guests, deliver by {p.Job.DeliverByAt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC. {p.Job.Venue}".Trim()));
        return Result<AccountGoInvoiceDraft>.Success(new AccountGoInvoiceDraft(
            accountGoCustomerId.Trim(), today, $"Catering booking {bookingId.ToString("N")[..8]}", notes, lines,
            parts.Select(p => p.Job.TaxPointDate ?? DateOnly.FromDateTime(p.Job.DeliverByAt)).Min()));
    }

    private static decimal Dollars(int cents) => cents / 100m;
}
