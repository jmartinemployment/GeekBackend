using System.Globalization;
using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>A party room at a location (Sprint 8.4) and how many guests it seats.</summary>
public sealed record CateringRoom(Guid Id, Guid LocationId, string Name, int Capacity, bool Active);

/// <summary>Settings › Rooms: a new room, or a room's name, seats and whether it is offered.</summary>
public sealed record SaveCateringRoomCommand(Guid LocationId, string Name, int Capacity, bool Active = true);

/// <summary>
/// A room as the room picker shows it for one job (Sprint 8.4): available, held (by a job not yet confirmed: a draft, a storefront order
/// waiting for payment or for staff) or taken (by a confirmed job), with the other job's name and time.
/// </summary>
public sealed record CateringRoomChoice(Guid Id, string Name, int Capacity, bool Active, string State, Guid? OtherJobId, string? OtherJob, bool OverCapacity);

/// <summary>A job's room (Sprint 8.4). Null frees it. A conflict or too many guests needs a reason, kept with the revision.</summary>
public sealed record SetCateringJobRoomCommand(Guid? RoomId, string? OverrideReason = null);

/// <summary>Another job using a room: who, when (deliver-by to serve-end) and whether it only holds the room.</summary>
public sealed record CateringRoomUse(Guid JobId, string Name, DateTime StartUtc, DateTime EndUtc, bool Held);

public static class CateringRooms
{
    public const string Available = "available";
    public const string Held = "held";
    public const string Taken = "taken";

    public const int NameMax = 60;
    public const int CapacityMax = 10000;

    public static string? Check(SaveCateringRoomCommand command)
    {
        if (command.LocationId == Guid.Empty) return "Choose the location the room is at.";
        var name = command.Name?.Trim() ?? "";
        if (name.Length == 0) return "A room needs a name.";
        if (name.Length > NameMax) return $"A room name is at most {NameMax} characters.";
        if (command.Capacity is < 1 or > CapacityMax) return $"A room seats from 1 to {CapacityMax} guests.";
        return null;
    }

    /// <summary>Guests are in the room from deliver-by to serve-end; a job whose serve-end is not after deliver-by holds it for an hour.</summary>
    public static (DateTime StartUtc, DateTime EndUtc) Window(DateTime deliverByUtc, DateTime serveEndUtc) =>
        (deliverByUtc, serveEndUtc > deliverByUtc ? serveEndUtc : deliverByUtc.AddHours(1));

    public static bool Overlaps(DateTime aStart, DateTime aEnd, DateTime bStart, DateTime bEnd) => aStart < bEnd && bStart < aEnd;

    /// <summary>A job only holds its room while it is not yet confirmed: a draft, or a storefront order waiting for payment or for staff.</summary>
    public static bool OnlyHolds(string status, bool awaitingAcceptance, DateTime? holdExpiresAt) =>
        status == CateringJobStatuses.Draft || awaitingAcceptance || holdExpiresAt is not null;

    /// <summary>Whether a room's use stops a job from having it: a cancelled job frees its room.</summary>
    public static bool Uses(string status) => status != CateringJobStatuses.Cancelled;

    /// <summary>The first other job in the room at the same time, a confirmed one before one that only holds it.</summary>
    public static CateringRoomUse? Clash(DateTime startUtc, DateTime endUtc, IEnumerable<CateringRoomUse> others) =>
        others.Where(o => Overlaps(startUtc, endUtc, o.StartUtc, o.EndUtc)).OrderBy(o => o.Held).ThenBy(o => o.StartUtc).FirstOrDefault();

    /// <summary>
    /// The warnings for putting a job in a room: another job there at the same time ("The Patio is taken by Acme Corp, Fri Dec 18 6:00 pm
    /// to 9:00 pm."), and more guests than it seats.
    /// </summary>
    public static List<CateringOrderWarning> Warnings(
        CateringRoom room, int guests, DateTime startUtc, DateTime endUtc, IEnumerable<CateringRoomUse> others, TimeZoneInfo zone)
    {
        var warnings = new List<CateringOrderWarning>();
        if (Clash(startUtc, endUtc, others) is { } clash)
            warnings.Add(new(CateringOrderWarnings.RoomTaken,
                $"{room.Name} is {(clash.Held ? "held" : "taken")} by {clash.Name}, {Span(clash.StartUtc, clash.EndUtc, zone)}."));
        if (guests > room.Capacity)
            warnings.Add(new(CateringOrderWarnings.RoomCapacity, $"{room.Name} seats {room.Capacity}; this job has {guests} guests."));
        return warnings;
    }

    /// <summary>"Fri Dec 18 6:00 pm to 9:00 pm", in the location's time.</summary>
    public static string Span(DateTime startUtc, DateTime endUtc, TimeZoneInfo zone)
    {
        var start = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(startUtc, DateTimeKind.Utc), zone);
        var end = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(endUtc, DateTimeKind.Utc), zone);
        var day = start.ToString("ddd MMM d", CultureInfo.InvariantCulture);
        var endDay = end.Date == start.Date ? "" : end.ToString("ddd MMM d ", CultureInfo.InvariantCulture);
        return $"{day} {CateringSlots.Clock(TimeOnly.FromDateTime(start))} to {endDay}{CateringSlots.Clock(TimeOnly.FromDateTime(end))}";
    }
}

/// <summary>A job as the calendar draws it (Sprint 8.1): its card, its kitchen-ready to serve-end span on the Day view, and its room.</summary>
public sealed record CateringCalendarJob(
    Guid Id,
    Guid LocationId,
    string? AccountName,
    string? ContactName,
    string Channel,
    string ServiceStyle,
    int GuestCount,
    string Venue,
    string Status,
    int Revision,
    DateTime KitchenReadyAt,
    DateTime DeliverByAt,
    DateTime ServeEndAt,
    Guid? RoomId,
    string? RoomName);

/// <summary>An open quote's hold on its event day (Sprint 8.2), drawn as an outline. Holds never count toward a day's totals.</summary>
public sealed record CateringCalendarHold(
    Guid LeadId,
    string? AccountName,
    string? ContactName,
    int? GuestCount,
    DateOnly Date,
    DateTime? DeliverByAt,
    string Stage);

/// <summary>A day header (Sprint 8.2): jobs and guests against the caps, cancelled jobs aside, and the blocked day's reason.</summary>
public sealed record CateringCalendarDay(
    DateOnly Date,
    int Jobs,
    int Guests,
    int? JobCap,
    int? GuestCap,
    string? BlockedReason,
    bool BlockedCloseOnline);

/// <summary>The calendar for a location from one local day to another (Sprint 8.1, 8.2).</summary>
public sealed record CateringCalendar(
    Guid LocationId,
    string TimeZone,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<CateringCalendarDay> Days,
    IReadOnlyList<CateringCalendarJob> Jobs,
    IReadOnlyList<CateringCalendarHold> Holds,
    IReadOnlyList<CateringRoom> Rooms);

public static class CateringCalendarRange
{
    /// <summary>A month view with its leading and trailing weeks.</summary>
    public const int MaxDays = 42;

    public static string? Check(Guid locationId, DateOnly from, DateOnly to)
    {
        if (locationId == Guid.Empty) return "Choose a location.";
        if (to < from) return "The calendar ends before it starts.";
        if (to.DayNumber - from.DayNumber + 1 > MaxDays) return $"The calendar shows at most {MaxDays} days.";
        return null;
    }

    /// <summary>The quote stages that hold a day: a quote still open. A lost quote frees it; a confirmed one is a job.</summary>
    public static bool Holds(string stage) => stage is not (CateringQuoteStages.Lost or CateringQuoteStages.Confirmed);
}

/// <summary>What a service style always takes (Sprint 8.5): <see cref="Quantity"/> for every <see cref="PerGuests"/> guests, rounded up.</summary>
public sealed record CateringPackDefault(string Name, int Quantity, int PerGuests);

/// <summary>What an item needs packed (Sprint 8.5): <see cref="Quantity"/> for every <see cref="PerUnits"/> ordered, rounded up.</summary>
public sealed record CateringEquipment(string Name, int Quantity, int PerUnits);

/// <summary>Settings › Papers: each service style's pack defaults. A style left out takes nothing by default.</summary>
public sealed record CateringPackDefaults(IReadOnlyDictionary<string, IReadOnlyList<CateringPackDefault>> Styles);

/// <summary>One line of a pack list: what, how many, and what it is for ("Buffet", "Lomo saltado").</summary>
public sealed record CateringPackLine(string Name, int Quantity, IReadOnlyList<string> For);

public static class CateringPackList
{
    public const int NameMax = 80;
    public const int LinesMax = 40;
    public const int QuantityMax = 1000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The defaults a business starts with (0190): chafers and sterno for a buffet, plates and napkins for a drop-off.</summary>
    public static readonly CateringPackDefaults Default = new(new Dictionary<string, IReadOnlyList<CateringPackDefault>>
    {
        [CateringServiceStyles.Buffet] =
        [
            new("Chafing dish", 1, 25), new("Sterno", 2, 25), new("Serving utensils", 2, 25),
            new("Plates", 1, 1), new("Napkins", 2, 1), new("Cutlery set", 1, 1),
        ],
        [CateringServiceStyles.DropOff] = [new("Serving utensils", 1, 20), new("Plates", 1, 1), new("Napkins", 2, 1), new("Cutlery set", 1, 1)],
        [CateringServiceStyles.OnSite] = [new("Chafing dish", 1, 25), new("Sterno", 2, 25), new("Serving utensils", 2, 25), new("Table linen", 1, 50)],
        [CateringServiceStyles.Plated] = [new("Plates", 2, 1), new("Cutlery set", 1, 1), new("Napkins", 1, 1)],
    });

    /// <summary>The stored defaults; a business that never saved them ("{}") has <see cref="Default"/>.</summary>
    public static CateringPackDefaults DefaultsFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try
        {
            var styles = JsonSerializer.Deserialize<Dictionary<string, List<CateringPackDefault>>>(json, Json);
            if (styles is null || styles.Count == 0) return Default;
            return new(styles.Where(s => CateringServiceStyles.IsKnown(s.Key))
                .ToDictionary(s => s.Key, s => (IReadOnlyList<CateringPackDefault>)s.Value));
        }
        catch (JsonException)
        {
            return Default;
        }
    }

    /// <summary>Every service style is written, an empty list where it takes nothing, so a saved choice never reads back as the default.</summary>
    public static string DefaultsToJson(CateringPackDefaults defaults) => JsonSerializer.Serialize(
        CateringServiceStyles.All.ToDictionary(style => style, style => Clean(defaults.Styles.GetValueOrDefault(style) ?? [])), Json);

    public static IReadOnlyList<CateringEquipment> EquipmentFromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<CateringEquipment>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string EquipmentToJson(IEnumerable<CateringEquipment> equipment) =>
        JsonSerializer.Serialize(equipment.Select(e => e with { Name = e.Name.Trim() }).ToList(), Json);

    public static string? CheckDefaults(CateringPackDefaults? defaults)
    {
        if (defaults?.Styles is null) return "The pack defaults are required.";
        foreach (var (style, lines) in defaults.Styles)
        {
            if (!CateringServiceStyles.IsKnown(style)) return "That service style is unknown.";
            if (lines is null) return "Each service style needs a list, even an empty one.";
            if (lines.Count > LinesMax) return $"A service style takes at most {LinesMax} things.";
            foreach (var line in lines)
                if (Check(line?.Name, line?.Quantity ?? 0, line?.PerGuests ?? 0, "guests") is { } error) return error;
        }
        return null;
    }

    public static string? CheckEquipment(IReadOnlyList<CateringEquipment>? equipment)
    {
        if (equipment is null) return "The equipment list is required, even an empty one.";
        if (equipment.Count > LinesMax) return $"An item needs at most {LinesMax} things.";
        foreach (var line in equipment)
            if (Check(line?.Name, line?.Quantity ?? 0, line?.PerUnits ?? 0, "ordered") is { } error) return error;
        return null;
    }

    private static string? Check(string? name, int quantity, int per, string unit)
    {
        var trimmed = name?.Trim() ?? "";
        if (trimmed.Length == 0) return "Each thing to pack needs a name.";
        if (trimmed.Length > NameMax) return $"A thing to pack is at most {NameMax} characters.";
        if (quantity is < 1 or > QuantityMax) return $"{trimmed}: the count is from 1 to {QuantityMax}.";
        if (per is < 1 or > CateringRooms.CapacityMax) return $"{trimmed}: \"for every\" is from 1 to {CateringRooms.CapacityMax} {unit}.";
        return null;
    }

    private static List<CateringPackDefault> Clean(IEnumerable<CateringPackDefault> lines) =>
        lines.Select(l => l with { Name = l.Name.Trim() }).ToList();

    /// <summary>
    /// The pack list for a job: the service style's defaults by guest count, and each made line's equipment by how many are ordered,
    /// each rounded up. The same thing from several sources is one line with their sum.
    /// </summary>
    public static List<CateringPackLine> For(
        string serviceStyle,
        int guestCount,
        IEnumerable<(CateringLine Line, IReadOnlyList<CateringEquipment> Equipment)> lines,
        CateringPackDefaults defaults)
    {
        var totals = new List<(string Name, int Quantity, List<string> For)>();
        void Add(string name, int quantity, string source)
        {
            var at = totals.FindIndex(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            if (at < 0)
            {
                totals.Add((name, quantity, [source]));
                return;
            }
            var found = totals[at];
            if (!found.For.Contains(source)) found.For.Add(source);
            totals[at] = (found.Name, checked(found.Quantity + quantity), found.For);
        }

        var styleName = CateringServiceStyleWords.Of(serviceStyle);
        foreach (var d in defaults.Styles.GetValueOrDefault(serviceStyle) ?? [])
            Add(d.Name.Trim(), Scaled(guestCount, d.PerGuests, d.Quantity), styleName);
        foreach (var (line, equipment) in lines)
        {
            if (!CateringLineStatuses.Made(line.Status) || line.Quantity < 1) continue;
            foreach (var e in equipment)
                Add(e.Name.Trim(), Scaled(line.Quantity, e.PerUnits, e.Quantity), line.Name);
        }
        return totals.Select(t => new CateringPackLine(t.Name, t.Quantity, t.For)).ToList();
    }

    /// <summary><paramref name="quantity"/> for every <paramref name="per"/> of <paramref name="count"/>, rounded up.</summary>
    public static int Scaled(int count, int per, int quantity) =>
        count <= 0 || per <= 0 ? 0 : checked((count + per - 1) / per * quantity);
}

/// <summary>A service style in words, as a paper or a calendar card prints it.</summary>
public static class CateringServiceStyleWords
{
    public static string Of(string style) => style switch
    {
        CateringServiceStyles.Pickup => "Pickup",
        CateringServiceStyles.DropOff => "Drop-off",
        CateringServiceStyles.Buffet => "Buffet",
        CateringServiceStyles.Plated => "Plated",
        CateringServiceStyles.OnSite => "On-site",
        CateringServiceStyles.PartyRoom => "Party room",
        _ => style,
    };
}

/// <summary>Sprint 8.8: what a kitchen or driver sheet says has changed since the revision before it.</summary>
public static class CateringPaperChanges
{
    /// <summary>"Changed since revision 4: Guest count 40 → 55." Null on revision 1, or when nothing on the paper changed.</summary>
    public static string? Heading(int revision, IReadOnlyList<CateringFieldChange> changes)
    {
        if (revision <= 1) return null;
        var shown = changes.Where(c => c.Field != CateringFieldChanges.Override && CateringFieldChanges.Bumps(c)).Select(CateringFieldChanges.Text).ToList();
        return shown.Count == 0 ? null : $"Changed since revision {revision - 1}: {string.Join(" ", shown)}";
    }

    /// <summary>"Superseded by revision 6", on a paper printed for an earlier revision.</summary>
    public static string? Superseded(int paperRevision, int currentRevision) =>
        paperRevision < currentRevision ? $"Superseded by revision {currentRevision}" : null;
}

/// <summary>An item as a paper prints it (Sprint 8.5, 8.6): its allergens and dietary tags in words, and its equipment.</summary>
public sealed record CateringPaperItem(Guid Id, string Name, IReadOnlyList<string> Allergens, IReadOnlyList<string> DietaryTags, IReadOnlyList<CateringEquipment> Equipment);

/// <summary>
/// What a job's papers need beyond the job (Sprint 8.5 to 8.8): the location's time zone, the changes the current revision made, the
/// items on its lines, and the business's pack defaults.
/// </summary>
public sealed record CateringPaperFacts(
    string? TimeZone,
    IReadOnlyList<CateringFieldChange> Changes,
    IReadOnlyList<CateringPaperItem> Items,
    CateringPackDefaults PackDefaults);

public static class CateringPaperWords
{
    public static string Allergen(string key) =>
        CateringMenuLists.UsAllergens.Concat(CateringMenuLists.UkEuAllergens).Where(a => a.Key == key).Select(a => a.Label).FirstOrDefault() ?? key;

    public static string DietaryTag(string key) =>
        CateringMenuLists.DietaryTags.Where(t => t.Key == key).Select(t => t.Label).FirstOrDefault() ?? key;
}
