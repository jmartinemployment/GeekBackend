namespace GeekApplication.Models.Catering;

/// <summary>
/// The lists a menu item's allergens and dietary tags come from (Sprint 2.3). Each business chooses its allergen list in Settings › Lists:
/// the nine US major allergens (the default) or the 14 UK and EU allergens.
/// </summary>
public static class CateringMenuLists
{
    public const string Us = "us";
    public const string UkEu = "uk_eu";

    public static readonly IReadOnlyList<(string Key, string Label)> UsAllergens =
    [
        ("milk", "Milk"), ("eggs", "Eggs"), ("fish", "Fish"), ("shellfish", "Crustacean shellfish"), ("tree_nuts", "Tree nuts"),
        ("peanuts", "Peanuts"), ("wheat", "Wheat"), ("soybeans", "Soybeans"), ("sesame", "Sesame"),
    ];

    public static readonly IReadOnlyList<(string Key, string Label)> UkEuAllergens =
    [
        ("celery", "Celery"), ("cereals_gluten", "Cereals containing gluten"), ("crustaceans", "Crustaceans"), ("eggs", "Eggs"),
        ("fish", "Fish"), ("lupin", "Lupin"), ("milk", "Milk"), ("molluscs", "Molluscs"), ("mustard", "Mustard"), ("tree_nuts", "Tree nuts"),
        ("peanuts", "Peanuts"), ("sesame", "Sesame"), ("soybeans", "Soya"), ("sulphites", "Sulphur dioxide and sulphites"),
    ];

    public static readonly IReadOnlyList<(string Key, string Label)> DietaryTags =
    [
        ("vegetarian", "Vegetarian"), ("vegan", "Vegan"), ("gluten_free", "Gluten-free"), ("halal", "Halal"), ("kosher", "Kosher"),
    ];

    public static bool IsKnownList(string? list) => list is Us or UkEu;

    public static IReadOnlyList<(string Key, string Label)> AllergensOf(string? list) => list == UkEu ? UkEuAllergens : UsAllergens;

    /// <summary>Whether <paramref name="key"/> is on either allergen list (a need keeps its allergen when the business changes lists).</summary>
    public static bool IsAllergen(string key) => UsAllergens.Any(a => a.Key == key) || UkEuAllergens.Any(a => a.Key == key);
}
