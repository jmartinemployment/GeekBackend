using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>A Geek-Accounting tax as catering's event-fed copy keeps it (Sprint 4.2). Rate is a percent, as Geek-Accounting keeps it.</summary>
public sealed record CateringBooksTax(
    string Id,
    string Name,
    decimal Rate,
    bool IsActive,
    DateOnly? EffectiveFrom = null,
    DateOnly? RetiredFrom = null,
    string? ReplacedByTaxId = null);

/// <summary>The tax a saved line or charge carries: Geek-Accounting's id and its rate (a rate never changes once a tax is used, P2.6).</summary>
public sealed record CateringTaxRef(string Id, decimal Rate);

/// <summary>
/// The taxes a job's charges were saved with (Sprint 4.2), kept like a line's: the service charge, gratuity, fees and delivery fee each
/// take the tax their category mapped to when saved, or none.
/// </summary>
public sealed record CateringChargeTaxes(
    CateringTaxRef? ServiceCharge = null,
    CateringTaxRef? Gratuity = null,
    CateringTaxRef? Fees = null,
    CateringTaxRef? Delivery = null)
{
    public static readonly CateringChargeTaxes None = new();

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ToJson(CateringChargeTaxes? taxes) => JsonSerializer.Serialize(taxes ?? None, Json);

    public static CateringChargeTaxes Of(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return None;
        try
        {
            return JsonSerializer.Deserialize<CateringChargeTaxes>(json, Json) ?? None;
        }
        catch (JsonException)
        {
            return None;
        }
    }
}

/// <summary>A tax category and the Geek-Accounting tax it maps to (null: no tax), for Settings › Tax.</summary>
public sealed record CateringTaxCategory(string Category, string Label, bool Mapped, string? TaxId);

public sealed record SetCateringTaxCategoryCommand(string Category, string? TaxId);

/// <summary>Settings › Tax (Sprint 4.2): every category to map, the mapping, and the workspace's taxes from the copy.</summary>
public sealed record CateringTaxSettings(IReadOnlyList<CateringTaxCategory> Categories, IReadOnlyList<CateringBooksTax> Taxes);

/// <summary>
/// Which tax a line or charge takes (Sprint 4.2). Each catering tax category maps to a Geek-Accounting tax of the business, or to none.
/// Food uses its item's category; an item with none, or an unmapped category, uses "default", and then the business's default tax.
/// The service charge and fees fall back the same way; the gratuity and the delivery fee take only their own mapping, or none. The
/// tax is the one in force on the tax point (the event's local date), by Geek-Accounting's own rule (P2.6): after a rate change, the
/// tax that replaced it; before, the one it replaced.
/// </summary>
public sealed class CateringTaxResolver(
    IReadOnlyList<CateringBooksTax> taxes,
    IReadOnlyDictionary<string, string?> categories,
    string? businessDefaultTaxId)
{
    public const string Default = "default";
    public const string ServiceCharge = "service_charge";
    public const string Gratuity = "gratuity";
    public const string Fees = "fees";
    public const string Delivery = "delivery";

    /// <summary>The categories that are not item categories, with their labels.</summary>
    public static readonly IReadOnlyList<(string Key, string Label)> Fixed =
    [
        (Default, "Food with no category"),
        (ServiceCharge, "Service charge"),
        (Gratuity, "Gratuity"),
        (Fees, "Fees"),
        (Delivery, "Delivery fee"),
    ];

    public static readonly CateringTaxResolver None = new([], new Dictionary<string, string?>(), null);

    private readonly Dictionary<string, CateringBooksTax> byId = taxes.ToDictionary(t => t.Id);

    /// <summary>The tax for an item category (food).</summary>
    public CateringTaxRef? ForFood(string? category, DateOnly taxPoint) =>
        At(Mapping(category, fallBack: true), taxPoint);

    public CateringChargeTaxes ForCharges(DateOnly taxPoint) => new(
        At(Mapping(ServiceCharge, fallBack: true), taxPoint),
        At(Mapping(Gratuity, fallBack: false), taxPoint),
        At(Mapping(Fees, fallBack: true), taxPoint),
        At(Mapping(Delivery, fallBack: false), taxPoint));

    private string? Mapping(string? category, bool fallBack)
    {
        var key = string.IsNullOrWhiteSpace(category) ? Default : category.Trim();
        if (categories.TryGetValue(key, out var mapped)) return mapped;
        if (!fallBack) return null;
        return categories.TryGetValue(Default, out var fallback) ? fallback : businessDefaultTaxId;
    }

    /// <summary>The tax in force on <paramref name="taxPoint"/>, starting from <paramref name="id"/>; null when it is unknown.</summary>
    public CateringTaxRef? At(string? id, DateOnly taxPoint)
    {
        if (id is null || !byId.TryGetValue(id, out var tax)) return null;
        for (var hops = 0; hops < 50; hops++)
        {
            if (tax.RetiredFrom is { } retired && taxPoint >= retired && tax.ReplacedByTaxId is { } next && byId.TryGetValue(next, out var newer))
                tax = newer;
            else if (tax.EffectiveFrom is { } starts && taxPoint < starts && taxes.FirstOrDefault(t => t.ReplacedByTaxId == tax.Id) is { } older)
                tax = older;
            else
                break;
        }
        return new CateringTaxRef(tax.Id, tax.Rate);
    }
}
