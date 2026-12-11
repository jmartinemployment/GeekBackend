using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.Publishing.Queues;

/// <summary>
/// Pure deterministic, DST-safe Smart Queue time-slot resolver.
/// Computes the next open <c>(day_of_week, local_hour, local_minute)</c> UTC instant in <c>queue.TimeZone</c>
/// that is strictly ahead of <paramref name="minStartUtc"/> and not already occupied by another scheduled post
/// on the same connected social account.
/// </summary>
public static class SmartQueueResolver
{
    /// <summary>Two posts within 5 minutes of the same slot on one account count as occupying that slot.</summary>
    private static readonly TimeSpan SlotCollisionWindow = TimeSpan.FromMinutes(5);

    /// <summary>Maximum lookahead horizon when searching for an open weekly slot (26 weeks).</summary>
    private const int MaxSearchDays = 182;

    public static DateTimeOffset? ResolveNextSlotUtc(
        IReadOnlyList<SmartQueueSlot> slots,
        string timeZoneId,
        DateTimeOffset minStartUtc,
        IReadOnlyCollection<DateTimeOffset> occupiedAccountTimesUtc)
    {
        var activeSlots = slots
            .Where(s => s.IsActive)
            .OrderBy(s => s.DayOfWeek)
            .ThenBy(s => s.LocalHour)
            .ThenBy(s => s.LocalMinute)
            .ToList();

        if (activeSlots.Count == 0) return null;

        var tz = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        var minUtc = minStartUtc.ToUniversalTime();
        var startLocal = TimeZoneInfo.ConvertTime(minUtc, tz);
        var startDate = DateOnly.FromDateTime(startLocal.DateTime);

        var slotsByDay = activeSlots
            .GroupBy(s => s.DayOfWeek)
            .ToDictionary(g => g.Key, g => g.ToList());

        for (var offsetDays = 0; offsetDays <= MaxSearchDays; offsetDays++)
        {
            var localDate = startDate.AddDays(offsetDays);
            var dow = (int)localDate.DayOfWeek;
            if (!slotsByDay.TryGetValue(dow, out var daySlots)) continue;

            foreach (var slot in daySlots)
            {
                var candidateUtc = ConvertLocalSlotToUtc(localDate, slot.LocalHour, slot.LocalMinute, tz);
                if (candidateUtc <= minUtc) continue;
                if (IsOccupied(candidateUtc, occupiedAccountTimesUtc)) continue;
                return candidateUtc;
            }
        }

        return null;
    }

    /// <summary>
    /// Converts a wall-clock <c>(localDate, localHour, localMinute)</c> in <paramref name="tz"/> to UTC cleanly across
    /// spring-forward gaps and fall-back overlaps:
    /// - Spring-forward nonexistent local time (e.g. 02:30 AM on DST start): shifts forward to the first valid local minute after the gap.
    /// - Fall-back ambiguous local time (e.g. 01:30 AM on DST end): selects the earlier daylight occurrence deterministically.
    /// </summary>
    public static DateTimeOffset ConvertLocalSlotToUtc(DateOnly localDate, int localHour, int localMinute, TimeZoneInfo tz)
    {
        var wall = new DateTime(localDate.Year, localDate.Month, localDate.Day, localHour, localMinute, 0, DateTimeKind.Unspecified);

        // Handle spring-forward nonexistent wall-clock time deterministically (advance past the gap).
        if (tz.IsInvalidTime(wall))
        {
            var shifted = wall;
            while (tz.IsInvalidTime(shifted))
                shifted = shifted.AddMinutes(15);
            wall = shifted;
        }

        // Handle fall-back ambiguous wall-clock time deterministically (pick the first / larger UTC offset occurrence).
        TimeSpan offset;
        if (tz.IsAmbiguousTime(wall))
        {
            var offsets = tz.GetAmbiguousTimeOffsets(wall);
            offset = offsets.Max();
        }
        else
        {
            offset = tz.GetUtcOffset(wall);
        }

        return new DateTimeOffset(wall, offset).ToUniversalTime();
    }

    private static bool IsOccupied(DateTimeOffset candidateUtc, IReadOnlyCollection<DateTimeOffset> occupied)
    {
        foreach (var existing in occupied)
        {
            var diff = (candidateUtc - existing.ToUniversalTime()).Duration();
            if (diff < SlotCollisionWindow) return true;
        }
        return false;
    }
}
