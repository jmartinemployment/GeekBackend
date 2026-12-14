using System.Globalization;

namespace GeekApplication.Models.Catering;

/// <summary>
/// A prep task's check (Sprint 9.2): checked at a quantity in a revision. When a later revision changes the task's quantity the check
/// stands as <see cref="CateringPrepChecks.Changed"/>, unticked; when it does not, the task stays checked.
/// </summary>
public sealed record CateringTaskCheck(string Key, string State, decimal CheckedQuantity, int Revision, string? CheckedBy, DateTime CheckedAt);

/// <summary>Tick or untick one prep task on a job. CheckedBy is the signed-in person; GeekAPI sets it.</summary>
public sealed record CheckCateringPrepCommand(string Key, bool Done, string? CheckedBy = null);

public static class CateringPrepChecks
{
    public const string Checked = "checked";
    public const string Changed = "changed";
    public const int KeyMax = 300;

    /// <summary>A task's key: the item, and the prep item for a task from a recipe ("{item}/{prep}"), so it survives a new revision.</summary>
    public static string KeyOf(Guid itemId, string? prepName) =>
        prepName is null ? itemId.ToString("N") : $"{itemId:N}/{prepName}";

    /// <summary>Checked when the check's quantity is today's, Changed when the revision moved it, null when never checked.</summary>
    public static string? StateOf(decimal current, decimal? checkedAt) =>
        checkedAt is not decimal was ? null : was == current ? Checked : Changed;
}

/// <summary>Sprint 9.1: the papers printed together, each at the job's revision then.</summary>
public sealed record CateringPrintedPaper(Guid JobId, int Revision);

public sealed record RecordCateringPrintsCommand(string Kind, IReadOnlyList<CateringPrintedPaper> Papers, string? PrintedBy = null);

/// <summary>The words the kitchen reads on a card and a sheet (Sprint 9.1, 9.4).</summary>
public static class CateringKitchenWords
{
    /// <summary>"ALLERGENS 2 guests nut-free · 1 guest gluten-free", or null when no guest has a dietary need.</summary>
    public static string? AllergenBand(IReadOnlyList<CateringDietaryNeed>? needs)
    {
        if (needs is not { Count: > 0 }) return null;
        return "ALLERGENS " + string.Join(" · ", needs.Select(n => $"{n.Guests.ToString(CultureInfo.InvariantCulture)} {(n.Guests == 1 ? "guest" : "guests")} {n.Need.Trim()}"));
    }

    /// <summary>
    /// "Changed since printed: Guest count 40 → 55; Lomo Saltado tray added (1)": every change the revisions after the printed one made,
    /// or null when the paper is current or was never printed.
    /// </summary>
    public static string? ChangedSincePrinted(int? printedRevision, IEnumerable<CateringRevisionEntry> revisions)
    {
        if (printedRevision is not int printed) return null;
        var shown = revisions
            .Where(r => r.Revision > printed)
            .OrderBy(r => r.Revision)
            .SelectMany(r => r.Changes)
            .Where(c => c.Field != CateringFieldChanges.Override && CateringFieldChanges.Bumps(c))
            .Select(c => CateringFieldChanges.Text(c).TrimEnd('.'))
            .ToList();
        return shown.Count == 0 ? null : $"Changed since printed: {string.Join("; ", shown)}";
    }
}

/// <summary>Sprint 9.5: who drives a delivery and in which vehicle. A null driver unassigns it.</summary>
public sealed record AssignCateringDriverCommand(string? DriverId, string? Vehicle);

public sealed record CateringDriverAssignment(Guid JobId, string? DriverId, string? DriverName, string? Vehicle, int? StopOrder);

/// <summary>Sprint 9.5: the day's stops in the order the driver runs them.</summary>
public sealed record OrderCateringStopsCommand(IReadOnlyList<Guid>? JobIds);

/// <summary>Sprint 9.6: On my way or Arrived, at the moment the driver tapped it (the phone's time, even when sent later).</summary>
public sealed record CateringStopStepCommand(string Step, DateTime? At);

public sealed record CateringStopTimes(Guid JobId, DateTime? OnMyWayAt, DateTime? ArrivedAt);

public static class CateringStopSteps
{
    public const string OnMyWay = "on_my_way";
    public const string Arrived = "arrived";

    public static bool IsKnown(string? step) => step is OnMyWay or Arrived;

    /// <summary>A phone's time is believed from up to a week ago (offline in a basement for a while) to ten minutes ahead.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);
    public static readonly TimeSpan MaxAhead = TimeSpan.FromMinutes(10);

    /// <summary>When a step happened: the phone's time, or now. Refused when it is not believable.</summary>
    public static string? Happened(DateTime? at, DateTime nowUtc, out DateTime happened)
    {
        happened = nowUtc;
        if (at is not DateTime given) return null;
        var utc = given.Kind == DateTimeKind.Utc ? given : given.ToUniversalTime();
        if (utc > nowUtc + MaxAhead) return "That time is in the future. Check the phone's clock.";
        if (utc < nowUtc - MaxAge) return "That time is more than a week ago.";
        happened = utc;
        return null;
    }

    /// <summary>The steps unlock in order: On my way once the job is out for delivery, Arrived once on the way.</summary>
    public static string? Refusal(string step, string status, string serviceStyle, DateTime? onMyWayAt)
    {
        if (!IsKnown(step)) return "A stop step is on_my_way or arrived.";
        if (!CateringProduction.OnDriverRoute(serviceStyle)) return "A pickup has no stop.";
        if (status != CateringJobStatuses.OutForDelivery) return "The stop starts when the kitchen releases the job to the driver.";
        if (step == Arrived && onMyWayAt is null) return "Tap On my way before Arrived.";
        return null;
    }
}

/// <summary>Sprint 9.6: food temperatures at delivery. Cold food above 41°F or hot food below 135°F needs a note.</summary>
public static class CateringFoodSafety
{
    public const decimal ColdMaxF = 41m;
    public const decimal HotMinF = 135m;

    public static bool Unsafe(decimal? coldF, decimal? hotF) => coldF > ColdMaxF || hotF < HotMinF;

    public static string? Refusal(decimal? coldF, decimal? hotF, string? note)
    {
        if (coldF is < -40m or > 250m || hotF is < -40m or > 250m) return "A temperature is from -40°F to 250°F.";
        if (note is { Length: > 500 }) return "A temperature note is at most 500 characters.";
        if (Unsafe(coldF, hotF) && string.IsNullOrWhiteSpace(note))
            return $"Cold food above {ColdMaxF}°F or hot food below {HotMinF}°F needs a note saying what was done.";
        return null;
    }
}
