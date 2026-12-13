using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>One option in a choice group (Sprint 5.3) and what picking it adds to the line's unit price (negative takes off).</summary>
public sealed record CateringChoiceOption(Guid Id, string Name, int PriceChangeCents = 0);

/// <summary>
/// A choice group on a package or item (Sprint 5.3): "Sides, choose 2" is Min 2, Max 2. Min 0 makes the group optional; Max is how many
/// options one line may pick.
/// </summary>
public sealed record CateringChoiceGroup(Guid Id, string Name, int Min, int Max, IReadOnlyList<CateringChoiceOption> Options);

/// <summary>What a line picks in one group, as the line editor or the storefront sends it.</summary>
public sealed record CateringLinePick(Guid GroupId, IReadOnlyList<Guid> OptionIds);

/// <summary>
/// A group as the line saved it (Sprint 5.3): its name and bounds then, and the options picked with their price changes then, so a later
/// menu edit never changes an order. <see cref="Text"/> reads "Sides: Arroz chaufa, Yuca frita"; <see cref="Progress"/> reads "1 of 2 picked".
/// </summary>
public sealed record CateringLineChoice(Guid GroupId, string Name, int Min, int Max, IReadOnlyList<CateringChoiceOption> Picks)
{
    public bool Complete => Picks.Count >= Min;

    public string Text => Picks.Count == 0 ? $"{Name}: still to choose" : $"{Name}: {string.Join(", ", Picks.Select(p => p.Name))}";

    public string Progress => $"{Picks.Count} of {Min} picked";
}

public static class CateringChoices
{
    public const int MaxGroups = 10;
    public const int MaxOptions = 30;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<CateringChoiceGroup> GroupsOf(string? json) => Read<CateringChoiceGroup>(json);

    public static IReadOnlyList<CateringLineChoice> LineOf(string? json) => Read<CateringLineChoice>(json);

    public static string ToJson<T>(IReadOnlyList<T>? list) => JsonSerializer.Serialize(list ?? [], Json);

    private static List<T> Read<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try { return JsonSerializer.Deserialize<List<T>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    /// <summary>Why an item's groups cannot be saved (the menu editor's Choices section); null when they can. Ids are filled in by Clean.</summary>
    public static string? Check(IReadOnlyList<CateringChoiceGroup>? groups)
    {
        if (groups is null) return null;
        if (groups.Count > MaxGroups) return $"An item has at most {MaxGroups} choice groups.";
        foreach (var g in groups)
        {
            if (string.IsNullOrWhiteSpace(g.Name) || g.Name.Trim().Length > 60) return "Each choice group needs a name of at most 60 characters.";
            var options = g.Options ?? [];
            if (options.Count == 0) return $"\"{g.Name.Trim()}\" needs at least one option.";
            if (options.Count > MaxOptions) return $"\"{g.Name.Trim()}\" has at most {MaxOptions} options.";
            if (g.Min < 0 || g.Max < 1 || g.Min > g.Max) return $"\"{g.Name.Trim()}\": pick at least 0, at most 1 or more, and the least no more than the most.";
            if (g.Max > options.Count) return $"\"{g.Name.Trim()}\" cannot ask for more picks than it has options.";
            if (options.Any(o => string.IsNullOrWhiteSpace(o.Name) || o.Name.Trim().Length > 80)) return "Each option needs a name of at most 80 characters.";
            if (options.Select(o => o.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != options.Count)
                return $"\"{g.Name.Trim()}\" lists an option twice.";
            if (options.Any(o => o.PriceChangeCents is < -1_000_000 or > 1_000_000)) return "A price change is at most $10,000 either way.";
        }
        return null;
    }

    /// <summary>Names trimmed, and an id for every group and option that has none.</summary>
    public static IReadOnlyList<CateringChoiceGroup> Clean(IReadOnlyList<CateringChoiceGroup> groups) =>
        groups.Select(g => g with
        {
            Id = g.Id == Guid.Empty ? Guid.NewGuid() : g.Id,
            Name = g.Name.Trim(),
            Options = (g.Options ?? []).Select(o => o with { Id = o.Id == Guid.Empty ? Guid.NewGuid() : o.Id, Name = o.Name.Trim() }).ToList(),
        }).ToList();

    /// <summary>
    /// The line's saved choices from its picks against the item's groups. A guest (<paramref name="strict"/>) must pick within every group's
    /// bounds; staff may save fewer than the least ("1 of 2 picked") but never more than the most or an option the group does not have.
    /// Every group the item has appears on the line, picked or not.
    /// </summary>
    public static string? Resolve(string itemName, IReadOnlyList<CateringChoiceGroup> groups, IReadOnlyList<CateringLinePick>? picks, bool strict,
        out IReadOnlyList<CateringLineChoice> choices)
    {
        choices = [];
        var given = picks ?? [];
        if (given.Any(p => groups.All(g => g.Id != p.GroupId))) return $"{itemName} has no such choice.";
        if (given.Select(p => p.GroupId).Distinct().Count() != given.Count) return $"{itemName}: a choice is sent twice.";
        var list = new List<CateringLineChoice>();
        foreach (var g in groups)
        {
            var ids = given.FirstOrDefault(p => p.GroupId == g.Id)?.OptionIds ?? [];
            if (ids.Distinct().Count() != ids.Count) return $"{itemName}: \"{g.Name}\" picks an option twice.";
            var options = ids.Select(id => g.Options.FirstOrDefault(o => o.Id == id)).ToList();
            if (options.Any(o => o is null)) return $"{itemName}: \"{g.Name}\" has no such option.";
            if (options.Count > g.Max) return $"{itemName}: choose at most {g.Max} for {g.Name}.";
            if (strict && options.Count < g.Min)
                return g.Min == g.Max ? $"{itemName}: choose {g.Min} for {g.Name}." : $"{itemName}: choose at least {g.Min} for {g.Name}.";
            list.Add(new CateringLineChoice(g.Id, g.Name, g.Min, g.Max, options!));
        }
        choices = list;
        return null;
    }

    /// <summary>What the picks add to one unit.</summary>
    public static int PriceChange(IReadOnlyList<CateringLineChoice> choices) => choices.SelectMany(c => c.Picks).Sum(p => p.PriceChangeCents);
}
