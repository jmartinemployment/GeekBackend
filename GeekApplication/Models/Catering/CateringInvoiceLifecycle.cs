using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>What a Geek-Accounting document does for a booking (Sprint 4.7).</summary>
public static class CateringInvoiceKinds
{
    /// <summary>The booking's invoice.</summary>
    public const string Invoice = "invoice";
    /// <summary>An increase after something was allocated to the invoice.</summary>
    public const string Delta = "delta";
    /// <summary>A decrease after something was allocated: a credit note against the invoice.</summary>
    public const string Credit = "credit";
}

/// <summary>Money on a document by its tax (and whether it is the gratuity, which posts to its liability): the subtotal before tax.</summary>
public sealed record CateringInvoiceGroup(string? TaxId, bool IsGratuity, int SubtotalCents);

/// <summary>
/// A Geek-Accounting document of a booking (Sprint 4.7): the invoice, a delta invoice or a credit note, what it covers (a credit counts
/// negative), its money by tax, the part revisions it was made for, and when catering voided it.
/// </summary>
public sealed record CateringBookingInvoice(
    Guid Id,
    Guid BookingId,
    string AccountGoId,
    string? Number,
    string Kind,
    int CoveredCents,
    IReadOnlyList<CateringInvoiceGroup> Groups,
    string Revisions,
    DateTime CreatedAt,
    DateTime? VoidedAt);

public sealed record RecordCateringBookingInvoiceCommand(
    Guid BookingId,
    Guid FulfillmentId,
    int Revision,
    string AccountGoId,
    string? Number,
    string Kind,
    int CoveredCents,
    IReadOnlyList<CateringInvoiceGroup> Groups,
    string Revisions);

/// <summary>Replaces what a draft invoice covers after its lines were replaced, or marks a document voided.</summary>
public sealed record UpdateCateringBookingInvoiceCommand(int? CoveredCents, IReadOnlyList<CateringInvoiceGroup>? Groups, string? Revisions, bool Voided);

/// <summary>A Geek-Accounting invoice as Geek-Accounting reads it now: status, total, what was paid or credited against it, balance.</summary>
public sealed record AccountGoInvoiceState(string Id, string? Number, string Status, decimal Total, decimal Paid, decimal Credited, decimal Balance)
{
    public bool IsDraft => Status.Equals("Draft", StringComparison.OrdinalIgnoreCase);
    public bool IsVoid => Status.Equals("Void", StringComparison.OrdinalIgnoreCase);
    /// <summary>Anything allocated: paid or credited.</summary>
    public bool Allocated => Paid > 0 || Credited > 0;
}

/// <summary>What the business's Geek-Accounting owner approved (Sprint 4.7): the invoice lifecycle needs consent version 2.</summary>
public sealed record AccountGoGrantState(int ConsentVersion, int CurrentConsentVersion, bool CanRunInvoiceLifecycle);

public sealed record AccountGoCreditLine(string Description, decimal Amount, string? TaxId);

/// <summary>A credit note against an invoice, posted and applied to it as far as its balance allows.</summary>
public sealed record AccountGoCreditDraft(string CustomerId, string SourceInvoiceId, DateOnly Date, string Reason, IReadOnlyList<AccountGoCreditLine> Lines);

/// <summary>What sending the booking's invoice did (Sprint 4.7), in words, and the documents it made or changed.</summary>
public sealed record CateringInvoiceOutcome(string Message, IReadOnlyList<CateringBookingInvoice> Documents);

/// <summary>A booking's Geek-Accounting documents, and the owner's consent (null when Geek-Accounting did not answer).</summary>
public sealed record CateringBookingBooks(IReadOnlyList<CateringBookingInvoice> Documents, AccountGoGrantState? Grant);

public static class CateringInvoiceLifecycle
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string GroupsJson(IReadOnlyList<CateringInvoiceGroup>? groups) => JsonSerializer.Serialize(groups ?? [], Json);

    public static IReadOnlyList<CateringInvoiceGroup> GroupsOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<CateringInvoiceGroup>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The money of a set of lines by tax and gratuity.</summary>
    public static IReadOnlyList<CateringInvoiceGroup> GroupsOf(IEnumerable<CateringMoneyLine> lines) =>
        lines.GroupBy(l => (l.Taxed ? l.TaxId : null, l.IsGratuity))
            .Select(g => new CateringInvoiceGroup(g.Key.Item1, g.Key.IsGratuity, g.Sum(l => l.SubtotalCents)))
            .Where(g => g.SubtotalCents != 0)
            .OrderBy(g => g.TaxId ?? "").ThenBy(g => g.IsGratuity)
            .ToList();

    /// <summary>
    /// What the booking still needs by tax: the target, less every live invoice and delta, plus every credit. Positive groups go on a
    /// delta invoice; negative ones on a credit note.
    /// </summary>
    public static IReadOnlyList<CateringInvoiceGroup> Difference(IReadOnlyList<CateringInvoiceGroup> target, IEnumerable<CateringBookingInvoice> live)
    {
        var sums = new Dictionary<(string?, bool), int>();
        foreach (var group in target) sums[(group.TaxId, group.IsGratuity)] = sums.GetValueOrDefault((group.TaxId, group.IsGratuity)) + group.SubtotalCents;
        foreach (var doc in live)
        {
            var sign = doc.Kind == CateringInvoiceKinds.Credit ? 1 : -1;
            foreach (var group in doc.Groups)
                sums[(group.TaxId, group.IsGratuity)] = sums.GetValueOrDefault((group.TaxId, group.IsGratuity)) + sign * group.SubtotalCents;
        }
        return sums.Where(s => s.Value != 0).Select(s => new CateringInvoiceGroup(s.Key.Item1, s.Key.Item2, s.Value))
            .OrderBy(g => g.TaxId ?? "").ThenBy(g => g.IsGratuity).ToList();
    }
}
