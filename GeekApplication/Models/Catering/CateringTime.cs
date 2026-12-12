namespace GeekApplication.Models.Catering;

/// <summary>
/// A location's own time (blueprint 1.1). Every time Geek-Cater shows, and every day a board covers, is in the location's IANA time
/// zone. A location with no zone has no local day: nothing assumes one, and its boards ask for the zone instead of showing times.
/// </summary>
public static class CateringTime
{
    /// <summary>An IANA zone this server knows, such as America/New_York. Windows names and offsets are not accepted.</summary>
    public static bool IsValidZone(string? zone) =>
        !string.IsNullOrWhiteSpace(zone) && zone.Length <= 64
        && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var found) && found.HasIanaId;

    public static TimeZoneInfo Zone(string zone) => TimeZoneInfo.FindSystemTimeZoneById(zone);

    /// <summary>The UTC instants a local day runs from (inclusive) and to (exclusive) in <paramref name="zone"/>.</summary>
    public static (DateTime StartUtc, DateTime EndUtc) LocalDay(DateOnly day, TimeZoneInfo zone) =>
        (StartOf(day, zone), StartOf(day.AddDays(1), zone));

    /// <summary>
    /// The first instant of a local date. Where a daylight-saving jump skips local midnight, the day starts at the first local
    /// time that exists.
    /// </summary>
    private static DateTime StartOf(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local)) local = local.AddMinutes(1);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    /// <summary>The local date an instant falls on in <paramref name="zone"/>.</summary>
    public static DateOnly LocalDate(DateTime utc, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone));

    /// <summary>The start of the local day after the one <paramref name="utc"/> falls on (1.3: when a delivered job completes).</summary>
    public static DateTime NextLocalDayStart(DateTime utc, TimeZoneInfo zone) =>
        StartOf(LocalDate(utc, zone).AddDays(1), zone);
}
