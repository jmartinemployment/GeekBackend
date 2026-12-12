using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>
/// One field a revision changed (Sprint 3.1): its key, its label, and the old and new values as text. Clock values are UTC ISO-8601, so
/// a reader shows them in the location's own time. A staff order that continued past its warnings records them here too
/// (field "override": From is the warnings, To is the reason).
/// </summary>
public sealed record CateringFieldChange(string Field, string Label, string? From, string? To);

/// <summary>A job revision as History lists it (Sprint 3.1): who saved it, when, and what changed.</summary>
public sealed record CateringRevisionEntry(
    int Revision,
    string Summary,
    DateTime CreatedAt,
    string? AuthorId,
    string? AuthorName,
    IReadOnlyList<CateringFieldChange> Changes);

public static class CateringFieldChanges
{
    public const string Override = "override";

    /// <summary>A line's change is keyed "line:{itemId}"; its notes or section, "lineNotes:{itemId}" (Sprint 3.3).</summary>
    public const string LinePrefix = "line:";
    public const string LineNotesPrefix = "lineNotes:";

    /// <summary>
    /// The revision rule (plans/application.md, "What bumps a revision"): everything a job update records bumps the revision except
    /// the internal note, which no one outside the staff sees.
    /// </summary>
    public static bool Bumps(CateringFieldChange change) => change.Field != "internalNote";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ToJson(IReadOnlyList<CateringFieldChange>? changes) => JsonSerializer.Serialize(changes ?? [], Json);

    public static IReadOnlyList<CateringFieldChange> Of(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<CateringFieldChange>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// "Guest count 40 → 55". Clocks and notes read "Kitchen ready changed." (their values are long or need the location's time); an
    /// override reads "Continued anyway: reason".
    /// </summary>
    public static string Text(CateringFieldChange change)
    {
        if (change.Field == Override) return $"{change.Label}: {change.To}";
        if (change.Field.StartsWith(LineNotesPrefix, StringComparison.Ordinal)) return $"{change.Label} notes changed.";
        if (change.Field.StartsWith(LinePrefix, StringComparison.Ordinal))
        {
            if (change.From is null) return $"{change.Label} added ({change.To}).";
            if (change.To is null) return $"{change.Label} removed.";
            return $"{change.Label} {change.From} → {change.To}.";
        }
        if (change.Field.EndsWith("At", StringComparison.Ordinal) || change.Field.EndsWith("Note", StringComparison.Ordinal) || change.Field == "dietaryNeeds")
            return $"{change.Label} changed.";
        if (change.To is null) return $"{change.Label} cleared.";
        if (change.From is null) return $"{change.Label} set to {change.To}.";
        return $"{change.Label} {change.From} → {change.To}.";
    }
}
