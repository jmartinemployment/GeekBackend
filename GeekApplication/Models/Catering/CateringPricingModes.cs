namespace GeekApplication.Models.Catering;

/// <summary>How a catering item's quantity follows the guest count. Stored as the CHECK constraint writes them.</summary>
public static class CateringPricingModes
{
    public const string PerPerson = "per_person";
    public const string Fixed = "fixed";

    public static readonly string[] All = [PerPerson, Fixed];

    public static bool IsKnown(string? mode) => mode is PerPerson or Fixed;
}
