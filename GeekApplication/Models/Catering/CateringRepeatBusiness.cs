using System.Globalization;
using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>
/// An account's numbers on /accounts (Sprint 10.1), from catering's own jobs: jobs and spend in the last 12 months (cancelled jobs aside),
/// the last order's local day and the days since it.
/// </summary>
public sealed record CateringAccountStats(string CustomerId, int Jobs12, int Spend12Cents, DateOnly? LastOrderOn, int? DaysSince);

/// <summary>Reorder (Sprint 10.2): the job copied to a new deliver-by, its other clocks moved the same way, as a new job at revision 1.</summary>
public sealed record CateringReorderCommand(DateTime DeliverByAt, string? OverrideReason = null);

/// <summary>
/// A standing order's template (Sprint 10.3), copied from a job when the standing order is made: what each occurrence orders, and its
/// clocks as minutes from deliver-by.
/// </summary>
public sealed record CateringStandingTemplate(
    string ServiceStyle,
    int GuestCount,
    string Venue,
    Guid? DeliveryZoneId,
    string? DietaryNotes,
    CateringEventNotes? EventNotes,
    IReadOnlyList<CateringLineInput> Lines,
    int KitchenReadyMinutesBefore,
    int DriverPickupMinutesBefore,
    int ServeEndMinutesAfter);

public sealed record CateringStandingOrder(
    Guid Id,
    Guid LocationId,
    string CustomerId,
    string? ContactId,
    string Name,
    IReadOnlyList<string> Weekdays,
    string LocalTime,
    int GenerateDaysAhead,
    DateOnly StartsOn,
    DateOnly? EndsOn,
    bool Active,
    DateOnly? NextOn,
    DateOnly? LastGeneratedOn,
    int GuestCount,
    string ServiceStyle,
    string Venue,
    int LineCount);

/// <summary>
/// A new standing order (FromJobId names the job its template is copied from), or a standing order's schedule. Weekdays are "Monday" …
/// "Sunday"; LocalTime is "HH:mm" in the location's time.
/// </summary>
public sealed record SaveCateringStandingOrderCommand(
    Guid? FromJobId,
    string Name,
    IReadOnlyList<string> Weekdays,
    string LocalTime,
    int GenerateDaysAhead,
    DateOnly StartsOn,
    DateOnly? EndsOn,
    bool Active = true);

public static class CateringStanding
{
    public const string JobKind = "standing.generate";
    public const int NameMax = 80;
    public const int MaxDaysAhead = 60;

    public sealed record Payload(Guid StandingOrderId, DateOnly Occurrence);

    /// <summary>One pending generation per standing order: a new schedule moves it.</summary>
    public static string DedupeKey(Guid standingOrderId) => standingOrderId.ToString("D");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string TemplateToJson(CateringStandingTemplate template) => JsonSerializer.Serialize(template, Json);

    public static CateringStandingTemplate? TemplateOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<CateringStandingTemplate>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static string WeekdaysToJson(IEnumerable<DayOfWeek> days) => JsonSerializer.Serialize(days.Distinct().Order().Select(d => d.ToString()).ToList(), Json);

    public static IReadOnlyList<DayOfWeek> WeekdaysOf(string? json)
    {
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json ?? "[]", Json) ?? [])
                .Select(d => Enum.TryParse<DayOfWeek>(d, true, out var day) ? (DayOfWeek?)day : null).OfType<DayOfWeek>().Distinct().Order().ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string? Check(SaveCateringStandingOrderCommand command, out IReadOnlyList<DayOfWeek> weekdays, out TimeOnly time)
    {
        weekdays = [];
        time = default;
        var name = command.Name?.Trim() ?? "";
        if (name.Length == 0) return "A standing order needs a name, like \"Tuesday lunch\".";
        if (name.Length > NameMax) return $"A standing order's name is at most {NameMax} characters.";
        var days = new List<DayOfWeek>();
        foreach (var raw in command.Weekdays ?? [])
        {
            if (!Enum.TryParse<DayOfWeek>(raw, true, out var day) || int.TryParse(raw, out _)) return $"\"{raw}\" is not a weekday.";
            days.Add(day);
        }
        if (days.Count == 0) return "Choose the weekdays the order repeats on.";
        weekdays = days.Distinct().Order().ToList();
        if (!TimeOnly.TryParseExact(command.LocalTime ?? "", "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out time))
            return "The time is HH:mm, like 11:30.";
        if (command.GenerateDaysAhead is < 1 or > MaxDaysAhead) return $"Generate from 1 to {MaxDaysAhead} days ahead.";
        if (command.EndsOn is DateOnly end && end < command.StartsOn) return "The standing order ends before it starts.";
        return null;
    }

    /// <summary>The first day on or after <paramref name="from"/> that falls on one of the weekdays, within the dates; null when none.</summary>
    public static DateOnly? NextOccurrence(DateOnly from, IReadOnlyList<DayOfWeek> weekdays, DateOnly startsOn, DateOnly? endsOn)
    {
        if (weekdays.Count == 0) return null;
        var day = from < startsOn ? startsOn : from;
        for (var i = 0; i < 7; i++, day = day.AddDays(1))
        {
            if (endsOn is DateOnly end && day > end) return null;
            if (weekdays.Contains(day.DayOfWeek)) return day;
        }
        return null;
    }

    /// <summary>When an occurrence is generated: the start of the local day <paramref name="daysAhead"/> before it, or now when that has passed.</summary>
    public static DateTime GenerateAt(DateOnly occurrence, int daysAhead, TimeZoneInfo zone, DateTime nowUtc)
    {
        var at = CateringTime.LocalDay(occurrence.AddDays(-daysAhead), zone).StartUtc;
        return at < nowUtc ? nowUtc : at;
    }

    /// <summary>The occurrence's instant: its local day at the standing order's time.</summary>
    public static DateTime DeliverBy(DateOnly occurrence, TimeOnly time, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeToUtc(occurrence.ToDateTime(time, DateTimeKind.Unspecified), zone);
}

/// <summary>Reports (Sprint 10.5): which report, the local days, a location or every location, and how Sales groups its days.</summary>
public sealed record CateringReportQuery(string Kind, DateOnly From, DateOnly To, Guid? LocationId, string Group = CateringReports.Week);

/// <summary>A headline number: money in cents, a count, or a percent (0 to 100).</summary>
public sealed record CateringReportFigure(string Label, decimal Value, string Format);

public sealed record CateringReportColumn(string Key, string Label, string Format);

public sealed record CateringReportPoint(string Label, decimal Value);

public sealed record CateringReportChart(string Title, string Format, IReadOnlyList<CateringReportPoint> Points);

/// <summary>A table: its columns, and rows of raw values (cents and counts as integers, days as yyyy-MM-dd), so a CSV matches it.</summary>
public sealed record CateringReportTable(string Title, IReadOnlyList<CateringReportColumn> Columns, IReadOnlyList<IReadOnlyDictionary<string, string?>> Rows);

public sealed record CateringReport(
    string Kind,
    DateOnly From,
    DateOnly To,
    IReadOnlyList<CateringReportFigure> Headlines,
    CateringReportChart? Chart,
    IReadOnlyList<CateringReportTable> Tables);

public static class CateringReports
{
    public const string Sales = "sales";
    public const string Pipeline = "pipeline";
    public const string Due = "due";
    public const string Items = "items";
    public const string Accounts = "accounts";
    public const string Margin = "margin";

    public static readonly string[] All = [Sales, Pipeline, Due, Items, Accounts, Margin];

    public const string Day = "day";
    public const string Week = "week";
    public const string Month = "month";

    public const string Money = "money";
    public const string Count = "count";
    public const string Percent = "percent";
    public const string Text = "text";
    public const string Date = "date";

    public const int MaxDays = 400;

    /// <summary>The job statuses that count as sales: confirmed onward, cancelled and drafts aside.</summary>
    public static readonly string[] Sold =
        [CateringJobStatuses.Confirmed, CateringJobStatuses.InProduction, CateringJobStatuses.OutForDelivery, CateringJobStatuses.Delivered, CateringJobStatuses.Completed];

    public static string? Check(CateringReportQuery query)
    {
        if (!All.Contains(query.Kind)) return "That report is unknown.";
        if (query.To < query.From) return "The report ends before it starts.";
        if (query.To.DayNumber - query.From.DayNumber + 1 > MaxDays) return $"A report covers at most {MaxDays} days.";
        if (query.Group is not (Day or Week or Month)) return "Group by day, week or month.";
        return null;
    }

    /// <summary>The first day of the period a local day falls in: the day, its week (from Sunday), or its month.</summary>
    public static DateOnly PeriodOf(DateOnly day, string group) => group switch
    {
        Day => day,
        Month => new DateOnly(day.Year, day.Month, 1),
        _ => day.AddDays(-(int)day.DayOfWeek),
    };

    public static string PeriodLabel(DateOnly start, string group) => group switch
    {
        Day => start.ToString("ddd MMM d", CultureInfo.InvariantCulture),
        Month => start.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
        _ => $"Week of {start.ToString("MMM d", CultureInfo.InvariantCulture)}",
    };

    public static string Cents(long cents) => cents.ToString(CultureInfo.InvariantCulture);

    public static string Number(long count) => count.ToString(CultureInfo.InvariantCulture);

    public static string Percent1(decimal value) => Math.Round(value, 1).ToString("0.0", CultureInfo.InvariantCulture);

    public static string Day1(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>Sprint 10.4: an account's checkout rules on the storefront.</summary>
public static class CateringCheckoutRules
{
    public static string? Refusal(bool poRequired, bool costCenterRequired, string? poNumber, string? costCenter)
    {
        if (poRequired && string.IsNullOrWhiteSpace(poNumber)) return "This account needs a PO number at checkout.";
        if (costCenterRequired && string.IsNullOrWhiteSpace(costCenter)) return "This account needs a cost center at checkout.";
        return null;
    }
}
