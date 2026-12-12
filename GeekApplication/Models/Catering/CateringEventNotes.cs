using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>
/// One allergen or dietary need (Sprint 2.5): how many guests, what they need, and the allergen from the business's list when it is one.
/// </summary>
public sealed record CateringDietaryNeed(int Guests, string Need, string? Allergen = null);

/// <summary>
/// A job's or a quote's notes by destination (Sprint 2.5). The kitchen note is the existing DietaryNotes field (kitchen sheet and labels).
/// Client prints on the proposal and invoice; Driver (driver and setup) on the driver sheet; Internal prints nowhere.
/// </summary>
public sealed record CateringEventNotes(string? Client, string? Driver, string? Internal, IReadOnlyList<CateringDietaryNeed>? DietaryNeeds)
{
    public static readonly CateringEventNotes None = new(null, null, null, []);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The checked, trimmed notes, or why they are refused.</summary>
    public static string? Check(CateringEventNotes? notes, out CateringEventNotes clean)
    {
        clean = None;
        if (notes is null) return null;
        string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var client = Text(notes.Client);
        var driver = Text(notes.Driver);
        var @internal = Text(notes.Internal);
        if (client is { Length: > 2000 } || driver is { Length: > 2000 } || @internal is { Length: > 2000 })
            return "A note is at most 2,000 characters.";
        var needs = new List<CateringDietaryNeed>();
        foreach (var need in notes.DietaryNeeds ?? [])
        {
            var text = Text(need.Need);
            if (text is null) continue;
            if (need.Guests is < 1 or > 100_000) return "A dietary need is for at least one guest.";
            if (text.Length > 200) return "A dietary need is at most 200 characters.";
            var allergen = Text(need.Allergen);
            if (allergen is not null && !CateringMenuLists.IsAllergen(allergen)) return "That allergen is not on the allergen list.";
            needs.Add(new CateringDietaryNeed(need.Guests, text, allergen));
        }
        if (needs.Count > 100) return "At most 100 dietary needs.";
        clean = new CateringEventNotes(client, driver, @internal, needs);
        return null;
    }

    public static string NeedsJson(IReadOnlyList<CateringDietaryNeed>? needs) => JsonSerializer.Serialize(needs ?? [], Json);

    public static IReadOnlyList<CateringDietaryNeed> NeedsOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<CateringDietaryNeed>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The notes a paper prints (Sprint 2.5, Reference: Note destinations). Client: proposal and invoice. Kitchen: kitchen sheet and
    /// labels. Driver and setup: driver sheet. Dietary needs: proposal, invoice, kitchen sheet, front of house and labels. Internal: none.
    /// </summary>
    public static IReadOnlyList<string> ForPaper(string kind, string? kitchenNote, CateringEventNotes? notes)
    {
        notes ??= None;
        var printed = new List<string>();
        void Add(string label, string? text)
        {
            if (!string.IsNullOrWhiteSpace(text)) printed.Add($"{label}: {text.Trim()}");
        }
        var clientPaper = kind is CateringDocumentKinds.Proposal or CateringDocumentKinds.Invoice;
        var kitchenPaper = kind is CateringDocumentKinds.BeoKitchen or CateringDocumentKinds.Label;
        if (clientPaper) Add("Note", notes.Client);
        if (kitchenPaper) Add("Kitchen", kitchenNote);
        if (kind == CateringDocumentKinds.BeoDriver) Add("Driver and setup", notes.Driver);
        if (clientPaper || kitchenPaper || kind == CateringDocumentKinds.BeoFoh)
            foreach (var need in Describe(notes.DietaryNeeds)) printed.Add($"Dietary: {need}");
        return printed;
    }

    /// <summary>"2 guests: nut-free" lines, as the papers print them.</summary>
    public static IEnumerable<string> Describe(IReadOnlyList<CateringDietaryNeed>? needs) =>
        (needs ?? []).Select(need => $"{need.Guests} {(need.Guests == 1 ? "guest" : "guests")}: {need.Need}");
}
