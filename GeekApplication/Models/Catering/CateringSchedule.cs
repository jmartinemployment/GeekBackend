using System.Text.Json;

namespace GeekApplication.Models.Catering;

/// <summary>
/// A deposit rule (Sprint 4.3), set per location: for a channel and a service style (null matches any), the deposit is a percent of the
/// booking total due at confirmation, and the balance is due a number of days before deliver-by. The most specific rule wins.
/// </summary>
public sealed record CateringDepositRule(string? Channel, string? ServiceStyle, int DepositPpm, int BalanceDaysBefore)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string ToJson(IReadOnlyList<CateringDepositRule>? rules) => JsonSerializer.Serialize(rules ?? [], Json);

    public static IReadOnlyList<CateringDepositRule> ListOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<CateringDepositRule>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string? Check(IReadOnlyList<CateringDepositRule>? rules)
    {
        foreach (var rule in rules ?? [])
        {
            if (rule.Channel is not null && !CateringChannels.IsKnown(rule.Channel)) return "A deposit rule names an unknown channel.";
            if (rule.ServiceStyle is not null && !CateringServiceStyles.IsKnown(rule.ServiceStyle)) return "A deposit rule names an unknown service style.";
            if (rule.DepositPpm is < 0 or > 1_000_000) return "A deposit is a percent from 0 to 100.";
            if (rule.BalanceDaysBefore is < 0 or > 365) return "The balance is due from 0 to 365 days before deliver-by.";
        }
        if ((rules?.Count ?? 0) > 50) return "At most 50 deposit rules.";
        return null;
    }

    /// <summary>The rule for a booking: channel and style both named first, then either, then the catch-all; none when no rule matches.</summary>
    public static CateringDepositRule? For(IReadOnlyList<CateringDepositRule> rules, string channel, string serviceStyle) =>
        rules.Where(r => (r.Channel is null || r.Channel == channel) && (r.ServiceStyle is null || r.ServiceStyle == serviceStyle))
            .OrderByDescending(r => (r.Channel is null ? 0 : 2) + (r.ServiceStyle is null ? 0 : 1))
            .FirstOrDefault();
}

public static class CateringInstallmentKinds
{
    public const string Deposit = "deposit";
    public const string Balance = "balance";
    /// <summary>A higher total after everything was paid.</summary>
    public const string Additional = "additional";
}

/// <summary>The reference's installment states (blueprint Reference: Payment installment).</summary>
public static class CateringInstallmentStates
{
    public const string Scheduled = "scheduled";
    public const string Due = "due";
    public const string PastDue = "past_due";
    /// <summary>Paid by Geek-POS, settling (Track P3).</summary>
    public const string PaidSettling = "paid_settling";
    /// <summary>Paid by a receipt in Geek-Accounting.</summary>
    public const string Settled = "settled";
    /// <summary>Paid in catering, not yet a receipt in Geek-Accounting.</summary>
    public const string Paid = "paid";
}

/// <summary>An installment as planned and stored (Sprint 4.3).</summary>
public sealed record CateringPlannedInstallment(Guid Id, int Number, string Kind, string Label, int AmountCents, DateTime DueAt);

/// <summary>An installment as the schedule table shows it: its plan, what is paid against it, and its state.</summary>
public sealed record CateringInstallment(
    Guid Id,
    int Number,
    string Kind,
    string Label,
    int AmountCents,
    DateTime DueAt,
    int PaidCents,
    string State);

/// <summary>The booking's payment schedule (Sprint 4.3): catering's promise of what is due when; the money is Geek-Accounting's.</summary>
public sealed record CateringSchedule(Guid BookingId, int TotalCents, int PaidCents, int BalanceCents, IReadOnlyList<CateringInstallment> Installments, CateringDepositRule? Rule);

/// <summary>
/// Plans and reads the schedule (Sprint 4.3). Payments are applied to installments in due order. A fully paid installment never
/// changes. Unpaid installments follow the total and the date: the deposit stays the rule's percent of the total (less nothing paid
/// against it), and the balance takes the rest. When every installment is paid and the total rises, an Additional installment covers
/// the difference.
/// </summary>
public static class CateringSchedulePlanner
{
    public static IReadOnlyList<CateringPlannedInstallment> Plan(
        IReadOnlyList<CateringPlannedInstallment> existing,
        int paidCents,
        int totalCents,
        CateringDepositRule? rule,
        DateTime confirmedAt,
        DateTime deliverByAt)
    {
        var balanceDue = deliverByAt.AddDays(-(rule?.BalanceDaysBefore ?? 0));
        var depositDue = confirmedAt < balanceDue ? confirmedAt : balanceDue;
        if (existing.Count == 0)
        {
            var deposit = rule is { DepositPpm: > 0 } ? Percent(totalCents, rule.DepositPpm) : 0;
            var plan = new List<CateringPlannedInstallment>();
            if (deposit > 0 && deposit < totalCents)
                plan.Add(new(Guid.NewGuid(), 1, CateringInstallmentKinds.Deposit, "Deposit", deposit, depositDue));
            if (totalCents - (plan.Count > 0 ? deposit : 0) > 0)
                plan.Add(new(Guid.NewGuid(), plan.Count + 1, CateringInstallmentKinds.Balance, "Balance", totalCents - (plan.Count > 0 ? deposit : 0), balanceDue));
            return plan;
        }

        // Which installments are fully paid, applying payments in due order.
        var ordered = existing.OrderBy(x => x.Number).ToList();
        var remaining = paidCents;
        var locked = new HashSet<Guid>();
        foreach (var installment in ordered)
        {
            if (remaining >= installment.AmountCents)
            {
                locked.Add(installment.Id);
                remaining -= installment.AmountCents;
            }
            else break;
        }
        var lockedTotal = ordered.Where(x => locked.Contains(x.Id)).Sum(x => x.AmountCents);
        var open = totalCents - lockedTotal;
        var result = ordered.Where(x => locked.Contains(x.Id)).ToList();
        var unpaid = ordered.Where(x => !locked.Contains(x.Id)).ToList();
        var next = ordered.Count == 0 ? 1 : ordered.Max(x => x.Number) + 1;

        if (unpaid.Count == 0)
        {
            if (open > 0)
                result.Add(new(Guid.NewGuid(), next, CateringInstallmentKinds.Additional, "Additional", open, balanceDue > DateTime.UtcNow ? balanceDue : DateTime.UtcNow));
            return result;
        }
        // Unpaid installments share what is open: an unpaid deposit keeps the rule's percent of the total; the last takes the rest.
        foreach (var installment in unpaid)
        {
            var isLast = installment == unpaid[^1];
            var amount = isLast ? open
                : installment.Kind == CateringInstallmentKinds.Deposit && rule is { DepositPpm: > 0 } ? Math.Min(open, Percent(totalCents, rule.DepositPpm))
                : Math.Min(open, installment.AmountCents);
            var due = installment.Kind switch
            {
                CateringInstallmentKinds.Deposit => installment.DueAt,
                CateringInstallmentKinds.Balance => balanceDue,
                _ => installment.DueAt,
            };
            if (amount > 0) result.Add(installment with { AmountCents = amount, DueAt = due });
            open -= Math.Max(amount, 0);
        }
        return result;
    }

    /// <summary>Each installment's paid amount and state at <paramref name="now"/>, in the location's day for "due today".</summary>
    public static IReadOnlyList<CateringInstallment> Read(
        IReadOnlyList<CateringPlannedInstallment> plan, int paidCents, int settledCents, DateTime now, Func<DateTime, DateOnly> localDay)
    {
        var remaining = paidCents;
        var settledLeft = settledCents;
        var today = localDay(now);
        var list = new List<CateringInstallment>();
        foreach (var installment in plan.OrderBy(x => x.Number))
        {
            var paid = Math.Min(remaining, installment.AmountCents);
            remaining -= paid;
            var settled = Math.Min(settledLeft, installment.AmountCents);
            settledLeft -= settled;
            var state = paid >= installment.AmountCents
                ? settled >= installment.AmountCents ? CateringInstallmentStates.Settled : CateringInstallmentStates.Paid
                : installment.DueAt <= now ? (localDay(installment.DueAt) == today ? CateringInstallmentStates.Due : CateringInstallmentStates.PastDue)
                : CateringInstallmentStates.Scheduled;
            list.Add(new CateringInstallment(installment.Id, installment.Number, installment.Kind, installment.Label, installment.AmountCents,
                installment.DueAt, paid, state));
        }
        return list;
    }

    private static int Percent(int baseCents, int ppm) => (int)Math.Round(baseCents * (decimal)ppm / 1_000_000m, 0, MidpointRounding.AwayFromZero);
}
