using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeekApplication.Models.Catering;

/// <summary>
/// A blocked day and why ("Christmas Day"). Staff are warned and may continue with a reason. With <see cref="CloseOnline"/> (the
/// default, Sprint 8.3) the storefront takes no orders that day either, and guests read "Closed: {Reason}".
/// </summary>
public sealed record CateringBlockedDay(DateOnly Date, string Reason, bool CloseOnline = true);

/// <summary>"Orders for Monday close Friday 2:00 pm": orders for <see cref="ForDay"/> close at <see cref="ClosesAt"/> on the latest
/// <see cref="ClosesDay"/> on or before it (the same day when the two are the same weekday).</summary>
public sealed record CateringCutoff(
    [property: JsonConverter(typeof(JsonStringEnumConverter<DayOfWeek>))] DayOfWeek ForDay,
    [property: JsonConverter(typeof(JsonStringEnumConverter<DayOfWeek>))] DayOfWeek ClosesDay,
    TimeOnly ClosesAt);

/// <summary>
/// Settings › Ordering (blueprint Sprint 5.1): how a location's storefront takes orders. Every field has a stated default, so a location
/// that never opened the page still has slots: 30-minute slots from 10:00 am to 7:00 pm, 24 hours' notice, no per-slot cap, no cut-off,
/// no auto-accept limit (every order is confirmed), pickup and drop-off online, no blocked days.
/// <para>
/// <see cref="CapacityKind"/> is "orders" (orders per slot) or "dollars" (food subtotal per slot, <see cref="CapacityPerSlot"/> in cents);
/// null is no cap. Delivery hours narrow the slot hours for a delivery; null uses the slot hours.
/// </para>
/// </summary>
public sealed record CateringOrderingSettings(
    int SlotMinutes = CateringOrderingSettings.DefaultSlotMinutes,
    TimeOnly? OpensAt = null,
    TimeOnly? ClosesAt = null,
    TimeOnly? DeliveryFrom = null,
    TimeOnly? DeliveryUntil = null,
    int LeadHours = CateringOrderingSettings.DefaultLeadHours,
    string? CapacityKind = null,
    int? CapacityPerSlot = null,
    IReadOnlyList<CateringCutoff>? Cutoffs = null,
    int? AutoAcceptLimitCents = null,
    IReadOnlyList<string>? OnlineStyles = null,
    IReadOnlyList<CateringBlockedDay>? BlockedDays = null)
{
    public const int DefaultSlotMinutes = 30;
    public const int DefaultLeadHours = 24;
    public static readonly TimeOnly DefaultOpensAt = new(10, 0);
    public static readonly TimeOnly DefaultClosesAt = new(19, 0);
    public static readonly string[] DefaultOnlineStyles = [CateringServiceStyles.Pickup, CateringServiceStyles.DropOff];

    public const string Orders = "orders";
    public const string Dollars = "dollars";

    public static readonly CateringOrderingSettings Default = new();

    public TimeOnly FirstSlot => OpensAt ?? DefaultOpensAt;
    public TimeOnly LastSlot => ClosesAt ?? DefaultClosesAt;
    public IReadOnlyList<string> Styles => OnlineStyles ?? DefaultOnlineStyles;
    public IReadOnlyList<CateringBlockedDay> Blocked => BlockedDays ?? [];
    public IReadOnlyList<CateringCutoff> CutoffRules => Cutoffs ?? [];

    public bool OffersOnline(string serviceStyle) => Styles.Contains(serviceStyle);

    public CateringBlockedDay? BlockedOn(DateOnly day) => Blocked.FirstOrDefault(b => b.Date == day);

    /// <summary>The blocked day that also closes online ordering (Sprint 8.3).</summary>
    public CateringBlockedDay? ClosedOnlineOn(DateOnly day) => Blocked.FirstOrDefault(b => b.Date == day && b.CloseOnline);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static CateringOrderingSettings FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Default;
        try { return JsonSerializer.Deserialize<CateringOrderingSettings>(json, Json) ?? Default; }
        catch (JsonException) { return Default; }
    }

    public static string ToJson(CateringOrderingSettings settings) => JsonSerializer.Serialize(settings, Json);

    /// <summary>The first thing wrong with the settings, in words for Settings › Ordering; null when they can be saved.</summary>
    public static string? Check(CateringOrderingSettings? s)
    {
        if (s is null) return "Ordering settings are required.";
        if (s.SlotMinutes is < 10 or > 240 || 1440 % s.SlotMinutes != 0) return "A slot is 10 to 240 minutes and divides the day evenly (15, 30, 60…).";
        if (s.FirstSlot > s.LastSlot) return "The first slot must be before the last.";
        if ((s.DeliveryFrom is null) != (s.DeliveryUntil is null)) return "Delivery hours need both a start and an end, or neither.";
        if (s.DeliveryFrom is { } from && s.DeliveryUntil is { } until && from > until) return "Delivery hours must start before they end.";
        if (s.LeadHours is < 0 or > 24 * 60) return "Notice is 0 to 1,440 hours.";
        if (s.CapacityKind is not (null or Orders or Dollars)) return "Capacity is counted in orders or dollars.";
        if ((s.CapacityKind is null) != (s.CapacityPerSlot is null)) return "Give the capacity per slot with how it is counted, or neither.";
        if (s.CapacityPerSlot is < 1) return "Capacity per slot must be at least 1.";
        if (s.AutoAcceptLimitCents is < 0) return "The auto-accept limit cannot be negative.";
        if (s.Styles.Count == 0) return "Offer at least one service style online, or guests can only request quotes.";
        if (s.Styles.Any(x => !CateringServiceStyles.IsKnown(x))) return "That is not a service style.";
        if (s.Styles.Distinct().Count() != s.Styles.Count) return "A service style is listed twice.";
        if (s.CutoffRules.Count > 7 || s.CutoffRules.Select(c => c.ForDay).Distinct().Count() != s.CutoffRules.Count)
            return "A weekday has at most one cut-off.";
        if (s.Blocked.Count > 366) return "At most 366 blocked days.";
        if (s.Blocked.Select(b => b.Date).Distinct().Count() != s.Blocked.Count) return "A day is blocked twice.";
        if (s.Blocked.Any(b => string.IsNullOrWhiteSpace(b.Reason) || b.Reason.Trim().Length > 80))
            return "Each blocked day needs a reason of at most 80 characters.";
        return null;
    }

    /// <summary>Saved form: reasons trimmed, days and cut-offs sorted.</summary>
    public static CateringOrderingSettings Clean(CateringOrderingSettings s) => s with
    {
        BlockedDays = s.Blocked.Select(b => b with { Reason = b.Reason.Trim() }).OrderBy(b => b.Date).ToList(),
        Cutoffs = s.CutoffRules.OrderBy(c => c.ForDay).ToList(),
        OnlineStyles = s.Styles.ToList(),
    };
}

/// <summary>Settings › Ordering, replaced as a whole under the location's If-Match version.</summary>
public sealed record UpdateCateringOrderingCommand(CateringOrderingSettings Settings);

/// <summary>
/// One storefront slot (5.2): its local start ("11:30"), the instant, whether it is open, and why not. <see cref="Full"/> is the capacity
/// alone, whatever closed the slot first, so a phone order inside the notice still hears that the slot is full (5.9).
/// </summary>
public sealed record CateringSlot(string Time, DateTime StartsAt, bool Open, string? Reason, string? Code = null, bool Full = false);

/// <summary>
/// A location's slots on one local day (5.2): <see cref="Closed"/> names a blocked day's reason; <see cref="OrderBy"/> is the cut-off for
/// that day when one applies ("Order by Wed 2:00 pm"), as an instant.
/// </summary>
public sealed record CateringSlotDay(Guid LocationId, DateOnly Date, IReadOnlyList<CateringSlot> Slots, string? Closed, DateTime? OrderBy,
    int LeadHours, int SlotMinutes);

/// <summary>Which slots to read (5.2): the location, its local day, delivery or pickup, and this order's food subtotal when known.</summary>
/// <summary>Menu (Sprint 5.8) is a special menu's link: its overrides apply, and outside its dates the day is closed.</summary>
public sealed record CateringSlotQuery(Guid LocationId, DateOnly Date, bool Delivery, int OrderCents = 0, string? Menu = null);

/// <summary>What one slot already holds: orders and their food subtotals, confirmed and held.</summary>
public sealed record CateringSlotLoad(DateTime StartsAt, int SubtotalCents);

/// <summary>
/// The storefront's slots (blueprint 5.2). A closed slot says why, in the order a guest can act on: a blocked day ("Closed: holiday"),
/// outside delivery hours, inside the notice or past the cut-off ("Needs 24 hours' notice"), or full.
/// </summary>
public static class CateringSlots
{
    public const string Blocked = "blocked";
    public const string Hours = "hours";
    public const string Notice = "notice";
    public const string Cutoff = "cutoff";
    public const string Full = "full";

    public const string OutsideHours = "Outside delivery hours";
    public const string FullWords = "Full";

    public static string NoticeWords(int hours) => hours % 24 == 0 && hours >= 48 ? $"Needs {hours / 24} days' notice"
        : hours == 1 ? "Needs 1 hour's notice" : $"Needs {hours} hours' notice";

    /// <summary>"Fri 2:00 pm".</summary>
    public static string Moment(DateTime utc, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        return $"{local.ToString("ddd", CultureInfo.InvariantCulture)} {Clock(TimeOnly.FromDateTime(local))}";
    }

    /// <summary>"11:30 am".</summary>
    public static string Clock(TimeOnly t) =>
        $"{(t.Hour % 12 == 0 ? 12 : t.Hour % 12)}:{t.Minute:00} {(t.Hour < 12 ? "am" : "pm")}";

    /// <summary>The cut-off instant for orders on <paramref name="day"/>, or null when no rule names its weekday.</summary>
    public static DateTime? CutoffFor(CateringOrderingSettings settings, DateOnly day, TimeZoneInfo zone)
    {
        var rule = settings.CutoffRules.FirstOrDefault(c => c.ForDay == day.DayOfWeek);
        if (rule is null) return null;
        var back = ((int)day.DayOfWeek - (int)rule.ClosesDay + 7) % 7;
        var local = day.AddDays(-back).ToDateTime(rule.ClosesAt, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>
    /// Every slot on <paramref name="day"/>. <paramref name="loads"/> are the orders and holds already on that day; <paramref name="orderCents"/>
    /// is this order's food subtotal (0 when not yet known) so a dollars cap closes a slot this order would overfill.
    /// </summary>
    public static CateringSlotDay For(
        Guid locationId, CateringOrderingSettings settings, DateOnly day, TimeZoneInfo zone, DateTime nowUtc, bool delivery,
        IReadOnlyList<CateringSlotLoad> loads, int orderCents = 0)
    {
        var blocked = settings.ClosedOnlineOn(day);
        var cutoff = CutoffFor(settings, day, zone);
        var slots = new List<CateringSlot>();
        for (var t = settings.FirstSlot; ; t = t.AddMinutes(settings.SlotMinutes))
        {
            var local = day.ToDateTime(t, DateTimeKind.Unspecified);
            if (!zone.IsInvalidTime(local))
            {
                var start = TimeZoneInfo.ConvertTimeToUtc(local, zone);
                var full = IsFull(settings, start, loads, orderCents);
                var (code, reason) = Closed(settings, start, t, nowUtc, delivery, blocked, cutoff, zone, full);
                slots.Add(new CateringSlot($"{t.Hour:00}:{t.Minute:00}", start, code is null, reason, code, full));
            }
            if (t >= settings.LastSlot || t.AddMinutes(settings.SlotMinutes) <= t) break;
        }
        return new CateringSlotDay(locationId, day, slots, blocked is null ? null : $"Closed: {blocked.Reason}", cutoff,
            settings.LeadHours, settings.SlotMinutes);
    }

    private static (string? Code, string? Reason) Closed(
        CateringOrderingSettings s, DateTime start, TimeOnly local, DateTime now, bool delivery, CateringBlockedDay? blocked, DateTime? cutoff,
        TimeZoneInfo zone, bool full)
    {
        if (blocked is not null) return (Blocked, $"Closed: {blocked.Reason}");
        if (delivery && s.DeliveryFrom is { } from && s.DeliveryUntil is { } until && (local < from || local > until)) return (Hours, OutsideHours);
        if (start - now < TimeSpan.FromHours(s.LeadHours) || start <= now) return (Notice, NoticeWords(s.LeadHours));
        if (cutoff is { } c && now >= c) return (Cutoff, $"Orders closed {Moment(c, zone)}");
        if (full) return (Full, FullWords);
        return (null, null);
    }

    /// <summary>Whether this order would pass the slot's cap: one order too many, or food past the dollars cap (reached, with no cart yet).</summary>
    public static bool IsFull(CateringOrderingSettings s, DateTime start, IReadOnlyList<CateringSlotLoad> loads, int orderCents)
    {
        if (s.CapacityKind is not { } kind || s.CapacityPerSlot is not { } cap) return false;
        var end = start.AddMinutes(s.SlotMinutes);
        var here = loads.Where(l => l.StartsAt >= start && l.StartsAt < end).ToList();
        if (kind == CateringOrderingSettings.Orders) return here.Count + 1 > cap;
        var used = here.Sum(l => (long)l.SubtotalCents);
        return orderCents > 0 ? used + orderCents > cap : used >= cap;
    }

    /// <summary>The slot <paramref name="deliverByUtc"/> starts, or null when it is not on the day's grid (a guest picks only these).</summary>
    public static CateringSlot? At(CateringSlotDay day, DateTime deliverByUtc) =>
        day.Slots.FirstOrDefault(s => s.StartsAt == DateTime.SpecifyKind(deliverByUtc, DateTimeKind.Utc));

    /// <summary>The slot <paramref name="utc"/> falls in (staff may type any minute).</summary>
    public static CateringSlot? Containing(CateringSlotDay day, DateTime utc)
    {
        var t = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
        return day.Slots.LastOrDefault(s => s.StartsAt <= t && t < s.StartsAt.AddMinutes(day.SlotMinutes));
    }

    /// <summary>The first open slot from <paramref name="days"/> (in order), for "the next open time".</summary>
    public static CateringSlot? NextOpen(IEnumerable<CateringSlotDay> days) => days.SelectMany(d => d.Slots).FirstOrDefault(s => s.Open);
}
