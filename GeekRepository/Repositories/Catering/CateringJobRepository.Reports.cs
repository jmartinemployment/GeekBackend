using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// Reports (Sprint 10.5): Sales, Pipeline, Due, Items, Accounts and Margin, over local days at one location or every location. Each is
/// up to four headline numbers, one chart and its tables; the tables' rows carry raw values, so a CSV of them matches the screen.
/// Sales and every job count on the deliver-by's local day.
/// </summary>
public sealed partial class CateringJobRepository
{
    private static readonly IReadOnlyDictionary<string, string> ChannelWords = new Dictionary<string, string>
    {
        [CateringChannels.Phone] = "Phone",
        [CateringChannels.Storefront] = "Storefront",
        [CateringChannels.Proposal] = "Quote",
    };

    public async Task<Result<CateringReport>> ReportAsync(CateringReportQuery query, CancellationToken ct = default)
    {
        if (CateringReports.Check(query) is { } refusal) return Result<CateringReport>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var zones = await ZonesAsync(ct);
        if (query.LocationId is Guid only)
        {
            if (!zones.TryGetValue(only, out var zone))
                return Result<CateringReport>.Failure("That location does not exist, or has no time zone yet.", CateringFailureCodes.InvalidRequest);
            zones = new Dictionary<Guid, TimeZoneInfo> { [only] = zone };
        }
        if (zones.Count == 0) return Result<CateringReport>.Failure("Set a location's time zone in Settings first.", CateringFailureCodes.InvalidRequest);
        var report = query.Kind switch
        {
            CateringReports.Sales => await SalesAsync(query, zones, ct),
            CateringReports.Pipeline => await PipelineAsync(query, zones, ct),
            CateringReports.Due => await DueAsync(query, zones, ct),
            CateringReports.Items => await ItemsAsync(query, zones, ct),
            CateringReports.Accounts => await AccountsReportAsync(query, zones, ct),
            _ => await MarginAsync(query, zones, ct),
        };
        return Result<CateringReport>.Success(report);
    }

    /// <summary>The sold jobs whose deliver-by falls on the local days, each with its local day.</summary>
    private async Task<List<(CateringFulfillmentRow Job, DateOnly Day)>> SoldAsync(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones, CancellationToken ct)
    {
        var (start, end) = Span(query, zones);
        var ids = zones.Keys.ToList();
        var rows = await db.Fulfillments.AsNoTracking()
            .Where(x => ids.Contains(x.LocationId) && x.DeliverByAt >= start && x.DeliverByAt < end && CateringReports.Sold.Contains(x.Status))
            .OrderBy(x => x.DeliverByAt)
            .ToListAsync(ct);
        return rows.Select(x => (x, CateringTime.LocalDate(Utc(x.DeliverByAt), zones[x.LocationId])))
            .Where(x => x.Item2 >= query.From && x.Item2 <= query.To)
            .ToList();
    }

    /// <summary>The widest UTC span the local days cover at any of the locations.</summary>
    private static (DateTime Start, DateTime End) Span(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones) =>
        (zones.Values.Min(z => CateringTime.LocalDay(query.From, z).StartUtc), zones.Values.Max(z => CateringTime.LocalDay(query.To, z).EndUtc));

    private static IReadOnlyDictionary<string, string?> Row(params (string Key, string? Value)[] cells) => cells.ToDictionary(c => c.Key, c => c.Value);

    private async Task<CateringReport> SalesAsync(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones, CancellationToken ct)
    {
        var sold = await SoldAsync(query, zones, ct);
        var money = await MoneyOfAsync(sold.Select(s => s.Job).ToList(), ct);
        var revenue = sold.Sum(s => (long)money[s.Job.Id].Total);
        var guests = sold.Sum(s => (long)s.Job.GuestCount);
        var periods = sold.GroupBy(s => CateringReports.PeriodOf(s.Day, query.Group)).OrderBy(g => g.Key)
            .Select(g => (Start: g.Key, Revenue: g.Sum(s => (long)money[s.Job.Id].Total), Jobs: g.Count(), Guests: g.Sum(s => (long)s.Job.GuestCount)))
            .ToList();
        IReadOnlyList<CateringReportColumn> split(string first) =>
        [
            new("name", first, CateringReports.Text), new("revenue", "Revenue", CateringReports.Money), new("jobs", "Jobs", CateringReports.Count),
            new("guests", "Guests", CateringReports.Count),
        ];
        IReadOnlyList<IReadOnlyDictionary<string, string?>> by(Func<CateringFulfillmentRow, string> key) => sold
            .GroupBy(s => key(s.Job)).OrderByDescending(g => g.Sum(s => money[s.Job.Id].Total))
            .Select(g => Row(("name", g.Key), ("revenue", CateringReports.Cents(g.Sum(s => (long)money[s.Job.Id].Total))),
                ("jobs", CateringReports.Number(g.Count())), ("guests", CateringReports.Number(g.Sum(s => (long)s.Job.GuestCount)))))
            .ToList();
        var period = query.Group switch { CateringReports.Day => "Day", CateringReports.Month => "Month", _ => "Week" };
        return new CateringReport(CateringReports.Sales, query.From, query.To,
            [
                new("Revenue", revenue, CateringReports.Money),
                new("Jobs", sold.Count, CateringReports.Count),
                new("Guests", guests, CateringReports.Count),
                new("Per guest", guests == 0 ? 0 : Math.Round((decimal)revenue / guests), CateringReports.Money),
            ],
            new CateringReportChart($"Revenue by {period.ToLowerInvariant()}", CateringReports.Money,
                periods.Select(p => new CateringReportPoint(CateringReports.PeriodLabel(p.Start, query.Group), p.Revenue)).ToList()),
            [
                new CateringReportTable($"By {period.ToLowerInvariant()}",
                    [
                        new("period", period, CateringReports.Date), new("revenue", "Revenue", CateringReports.Money), new("jobs", "Jobs", CateringReports.Count),
                        new("guests", "Guests", CateringReports.Count), new("perGuest", "Per guest", CateringReports.Money),
                    ],
                    periods.Select(p => Row(("period", CateringReports.Day1(p.Start)), ("revenue", CateringReports.Cents(p.Revenue)),
                        ("jobs", CateringReports.Number(p.Jobs)), ("guests", CateringReports.Number(p.Guests)),
                        ("perGuest", CateringReports.Cents(p.Guests == 0 ? 0 : (long)Math.Round((decimal)p.Revenue / p.Guests))))).ToList()),
                new CateringReportTable("By channel", split("Channel"), by(j => ChannelWords.GetValueOrDefault(j.Channel) ?? j.Channel)),
                new CateringReportTable("By service style", split("Service style"), by(j => CateringServiceStyleWords.Of(j.ServiceStyle))),
            ]);
    }

    private async Task<CateringReport> PipelineAsync(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones, CancellationToken ct)
    {
        var (start, end) = Span(query, zones);
        var ids = zones.Keys.ToList();
        var leads = (await db.Leads.AsNoTracking().Where(x => ids.Contains(x.LocationId) && x.CreatedAt >= start && x.CreatedAt < end).ToListAsync(ct))
            .Where(x => CateringTime.LocalDate(Utc(x.CreatedAt), zones[x.LocationId]) is var day && day >= query.From && day <= query.To)
            .ToList();
        var bookingIds = leads.Select(x => x.BookingId).ToList();
        var versions = await db.ProposalVersions.AsNoTracking().Where(x => bookingIds.Contains(x.BookingId)).ToListAsync(ct);
        var current = leads.ToDictionary(x => x.Id, x => CurrentOf(versions.Where(v => v.BookingId == x.BookingId).ToList()));
        var currentIds = current.Values.OfType<CateringProposalVersionRow>().Select(v => v.Id).ToList();
        var lines = await db.ProposalLines.AsNoTracking().Where(x => currentIds.Contains(x.ProposalVersionId)).ToListAsync(ct);
        var facts = await StageFactsAsync(leads, versions, ct);
        var quotes = leads.Select(lead =>
        {
            var version = current[lead.Id];
            var value = version is null ? 0 : TotalOf(version, lines.Where(l => l.ProposalVersionId == version.Id).ToList()) ?? 0;
            return (Lead: lead, Stage: CateringQuotePipeline.StageOf(facts[lead.Id]).Stage, Value: (long)value);
        }).ToList();
        var won = quotes.Count(q => q.Stage == CateringQuoteStages.Confirmed);
        var lost = quotes.Count(q => q.Stage == CateringQuoteStages.Lost);
        var conversion = won + lost == 0 ? 0 : 100m * won / (won + lost);
        var stages = CateringQuoteStages.All.Select(stage => (Stage: stage, Quotes: quotes.Where(q => q.Stage == stage).ToList())).ToList();
        var openValue = quotes.Where(q => CateringQuoteStages.Open.Contains(q.Stage)).Sum(q => q.Value);
        return new CateringReport(CateringReports.Pipeline, query.From, query.To,
            [
                new("Quotes", quotes.Count, CateringReports.Count),
                new("Open value", openValue, CateringReports.Money),
                new("Conversion", Math.Round(conversion, 1), CateringReports.Percent),
                new("Lost", lost, CateringReports.Count),
            ],
            new CateringReportChart("Quote value by stage", CateringReports.Money, stages.Select(s => new CateringReportPoint(s.Stage, s.Quotes.Sum(q => q.Value))).ToList()),
            [
                new CateringReportTable("By stage",
                    [new("stage", "Stage", CateringReports.Text), new("quotes", "Quotes", CateringReports.Count), new("value", "Value", CateringReports.Money)],
                    stages.Select(s => Row(("stage", s.Stage), ("quotes", CateringReports.Number(s.Quotes.Count)), ("value", CateringReports.Cents(s.Quotes.Sum(q => q.Value))))).ToList()),
                new CateringReportTable("Lost reasons",
                    [new("reason", "Reason", CateringReports.Text), new("quotes", "Quotes", CateringReports.Count), new("value", "Value", CateringReports.Money)],
                    quotes.Where(q => q.Stage == CateringQuoteStages.Lost).GroupBy(q => q.Lead.LostReason ?? "No reason").OrderByDescending(g => g.Count())
                        .Select(g => Row(("reason", g.Key), ("quotes", CateringReports.Number(g.Count())), ("value", CateringReports.Cents(g.Sum(q => q.Value))))).ToList()),
                new CateringReportTable("Lead sources",
                    [
                        new("source", "Source", CateringReports.Text), new("quotes", "Quotes", CateringReports.Count), new("won", "Confirmed", CateringReports.Count),
                        new("conversion", "Conversion", CateringReports.Percent),
                    ],
                    quotes.GroupBy(q => q.Lead.Source ?? "Not recorded").OrderByDescending(g => g.Count()).Select(g =>
                    {
                        var gw = g.Count(q => q.Stage == CateringQuoteStages.Confirmed);
                        var gl = g.Count(q => q.Stage == CateringQuoteStages.Lost);
                        return Row(("source", g.Key), ("quotes", CateringReports.Number(g.Count())), ("won", CateringReports.Number(gw)),
                            ("conversion", CateringReports.Percent1(gw + gl == 0 ? 0 : 100m * gw / (gw + gl))));
                    }).ToList()),
            ]);
    }

    private async Task<CateringReport> DueAsync(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones, CancellationToken ct)
    {
        var (start, end) = Span(query, zones);
        var ids = zones.Keys.ToList();
        var bookingIds = await db.Installments.AsNoTracking().Where(x => x.DueAt >= start && x.DueAt < end).Select(x => x.BookingId).Distinct().ToListAsync(ct);
        var bookings = await db.Bookings.AsNoTracking().Where(x => bookingIds.Contains(x.Id) && ids.Contains(x.LocationId)).ToListAsync(ct);
        var names = await NamesAsync(bookings.Select(x => x.AccountGoCustomerId), bookings.Select(x => x.AccountGoContactId), ct);
        var rows = new List<(DateOnly Day, Guid JobId, string Client, CateringInstallment Installment)>();
        foreach (var booking in bookings)
        {
            var schedule = await ScheduleAsync(booking.Id, ct);
            if (!schedule.IsSuccess) continue;
            var first = await db.Fulfillments.AsNoTracking().Where(x => x.BookingId == booking.Id).OrderBy(x => x.DeliverByAt).FirstOrDefaultAsync(ct);
            if (first is null || first.Status == CateringJobStatuses.Cancelled) continue;
            var client = NameOf(names.Customers, booking.AccountGoCustomerId) ?? NameOf(names.Contacts, booking.AccountGoContactId) ?? first.Venue;
            foreach (var installment in schedule.Value!.Installments)
            {
                var day = CateringTime.LocalDate(Utc(installment.DueAt), zones[booking.LocationId]);
                if (day >= query.From && day <= query.To) rows.Add((day, first.Id, client, installment));
            }
        }
        rows = rows.OrderBy(r => r.Day).ThenBy(r => r.Client, StringComparer.Ordinal).ToList();
        long due = rows.Sum(r => (long)r.Installment.AmountCents);
        long paid = rows.Sum(r => (long)r.Installment.PaidCents);
        return new CateringReport(CateringReports.Due, query.From, query.To,
            [
                new("Due", due, CateringReports.Money),
                new("Paid", paid, CateringReports.Money),
                new("Still owed", due - paid, CateringReports.Money),
                new("Past due", rows.Count(r => r.Installment.State == CateringInstallmentStates.PastDue), CateringReports.Count),
            ],
            new CateringReportChart("Still owed by due day", CateringReports.Money,
                rows.GroupBy(r => r.Day).Select(g => new CateringReportPoint(g.Key.ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture),
                    g.Sum(r => (long)(r.Installment.AmountCents - r.Installment.PaidCents)))).ToList()),
            [
                new CateringReportTable("Deposits and balances",
                    [
                        new("due", "Due", CateringReports.Date), new("client", "Client", CateringReports.Text), new("installment", "Installment", CateringReports.Text),
                        new("amount", "Amount", CateringReports.Money), new("paid", "Paid", CateringReports.Money), new("state", "State", CateringReports.Text),
                        new("jobId", "Job", CateringReports.Text),
                    ],
                    rows.Select(r => Row(("due", CateringReports.Day1(r.Day)), ("client", r.Client), ("installment", r.Installment.Label),
                        ("amount", CateringReports.Cents(r.Installment.AmountCents)), ("paid", CateringReports.Cents(r.Installment.PaidCents)),
                        ("state", r.Installment.State.Replace('_', ' ')), ("jobId", r.JobId.ToString("D")))).ToList()),
            ]);
    }

    private async Task<CateringReport> ItemsAsync(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones, CancellationToken ct)
    {
        var sold = await SoldAsync(query, zones, ct);
        var ids = sold.Select(s => s.Job.Id).ToList();
        var lines = await db.FulfillmentLines.AsNoTracking().Where(x => ids.Contains(x.FulfillmentId) && x.Status != CateringLineStatuses.Optional).ToListAsync(ct);
        var items = lines.GroupBy(x => x.CateringItemId).Select(g => (
                Name: g.OrderByDescending(x => x.FulfillmentId).First().Name,
                Quantity: g.Sum(x => (long)x.Quantity),
                Revenue: g.Where(x => CateringLineStatuses.InTotal(x.Status)).Sum(x => (long)x.Quantity * x.UnitPriceCents),
                Jobs: g.Select(x => x.FulfillmentId).Distinct().Count()))
            .OrderByDescending(x => x.Revenue).ThenBy(x => x.Name, StringComparer.Ordinal).ToList();
        return new CateringReport(CateringReports.Items, query.From, query.To,
            [
                new("Items", items.Count, CateringReports.Count),
                new("Quantity", items.Sum(x => x.Quantity), CateringReports.Count),
                new("Revenue", items.Sum(x => x.Revenue), CateringReports.Money),
            ],
            new CateringReportChart("Revenue by item (top 10)", CateringReports.Money, items.Take(10).Select(x => new CateringReportPoint(x.Name, x.Revenue)).ToList()),
            [
                new CateringReportTable("Items",
                    [
                        new("item", "Item", CateringReports.Text), new("quantity", "Quantity", CateringReports.Count), new("revenue", "Revenue", CateringReports.Money),
                        new("jobs", "Jobs", CateringReports.Count),
                    ],
                    items.Select(x => Row(("item", x.Name), ("quantity", CateringReports.Number(x.Quantity)), ("revenue", CateringReports.Cents(x.Revenue)),
                        ("jobs", CateringReports.Number(x.Jobs)))).ToList()),
            ]);
    }

    private async Task<CateringReport> AccountsReportAsync(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones, CancellationToken ct)
    {
        var sold = (await SoldAsync(query, zones, ct)).Where(s => s.Job.AccountGoCustomerId is not null).ToList();
        var money = await MoneyOfAsync(sold.Select(s => s.Job).ToList(), ct);
        var names = await NamesAsync(sold.Select(s => s.Job.AccountGoCustomerId), [], ct);
        var stats = (await AccountStatsAsync(ct)).Value!.ToDictionary(s => s.CustomerId);
        var accounts = sold.GroupBy(s => s.Job.AccountGoCustomerId!).Select(g => (
                Id: g.Key,
                Name: NameOf(names.Customers, g.Key) ?? g.Key,
                Jobs: g.Count(),
                Spend: g.Sum(s => (long)money[s.Job.Id].Total),
                Stats: stats.GetValueOrDefault(g.Key)))
            .OrderByDescending(a => a.Spend).ThenBy(a => a.Name, StringComparer.Ordinal).ToList();
        var repeat = accounts.Count(a => a.Jobs >= 2);
        var spend = accounts.Sum(a => a.Spend);
        return new CateringReport(CateringReports.Accounts, query.From, query.To,
            [
                new("Accounts", accounts.Count, CateringReports.Count),
                new("Repeat rate", accounts.Count == 0 ? 0 : Math.Round(100m * repeat / accounts.Count, 1), CateringReports.Percent),
                new("Spend", spend, CateringReports.Money),
                new("Per account", accounts.Count == 0 ? 0 : Math.Round((decimal)spend / accounts.Count), CateringReports.Money),
            ],
            new CateringReportChart("Top accounts by spend", CateringReports.Money, accounts.Take(10).Select(a => new CateringReportPoint(a.Name, a.Spend)).ToList()),
            [
                new CateringReportTable("Accounts",
                    [
                        new("account", "Account", CateringReports.Text), new("jobs", "Jobs", CateringReports.Count), new("spend", "Spend", CateringReports.Money),
                        new("lastOrder", "Last order", CateringReports.Date), new("daysSince", "Days since", CateringReports.Count),
                        new("customerId", "Customer", CateringReports.Text),
                    ],
                    accounts.Select(a => Row(("account", a.Name), ("jobs", CateringReports.Number(a.Jobs)), ("spend", CateringReports.Cents(a.Spend)),
                        ("lastOrder", a.Stats?.LastOrderOn is DateOnly d ? CateringReports.Day1(d) : null),
                        ("daysSince", a.Stats?.DaysSince is int n ? CateringReports.Number(n) : null), ("customerId", a.Id))).ToList()),
            ]);
    }

    private async Task<CateringReport> MarginAsync(CateringReportQuery query, Dictionary<Guid, TimeZoneInfo> zones, CancellationToken ct)
    {
        var sold = await SoldAsync(query, zones, ct);
        var ids = sold.Select(s => s.Job.Id).ToList();
        var lines = (await db.FulfillmentLines.AsNoTracking().Where(x => ids.Contains(x.FulfillmentId)).ToListAsync(ct)).GroupBy(x => x.FulfillmentId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var names = await NamesAsync(sold.Select(s => s.Job.AccountGoCustomerId), sold.Select(s => s.Job.AccountGoContactId), ct);
        var jobs = sold.Select(s =>
        {
            var own = lines.GetValueOrDefault(s.Job.Id) ?? [];
            var revenue = own.Where(x => CateringLineStatuses.InTotal(x.Status)).Sum(x => (long)x.Quantity * x.UnitPriceCents);
            var made = own.Where(x => CateringLineStatuses.Made(x.Status)).ToList();
            var cost = made.Sum(x => (long)x.Quantity * (x.UnitCostCents ?? 0));
            var client = NameOf(names.Customers, s.Job.AccountGoCustomerId) ?? NameOf(names.Contacts, s.Job.AccountGoContactId) ?? s.Job.Venue;
            return (s.Day, s.Job.Id, Client: client, Revenue: revenue, Cost: cost, Missing: made.Any(x => x.UnitCostCents is null));
        }).ToList();
        var revenueTotal = jobs.Sum(j => j.Revenue);
        var costTotal = jobs.Sum(j => j.Cost);
        string? percent(long revenue, long cost) => revenue == 0 ? null : CateringReports.Percent1(100m * (revenue - cost) / revenue);
        return new CateringReport(CateringReports.Margin, query.From, query.To,
            [
                new("Food revenue", revenueTotal, CateringReports.Money),
                new("Cost", costTotal, CateringReports.Money),
                new("Margin", revenueTotal - costTotal, CateringReports.Money),
                new("Margin %", revenueTotal == 0 ? 0 : Math.Round(100m * (revenueTotal - costTotal) / revenueTotal, 1), CateringReports.Percent),
            ],
            new CateringReportChart("Margin by job", CateringReports.Money, jobs.Select(j => new CateringReportPoint($"{j.Day:MMM d} {j.Client}", j.Revenue - j.Cost)).ToList()),
            [
                new CateringReportTable("Jobs",
                    [
                        new("day", "Deliver by", CateringReports.Date), new("client", "Client", CateringReports.Text), new("revenue", "Food revenue", CateringReports.Money),
                        new("cost", "Cost", CateringReports.Money), new("margin", "Margin", CateringReports.Money), new("marginPercent", "Margin %", CateringReports.Percent),
                        new("costs", "Costs", CateringReports.Text), new("jobId", "Job", CateringReports.Text),
                    ],
                    jobs.Select(j => Row(("day", CateringReports.Day1(j.Day)), ("client", j.Client), ("revenue", CateringReports.Cents(j.Revenue)),
                        ("cost", CateringReports.Cents(j.Cost)), ("margin", CateringReports.Cents(j.Revenue - j.Cost)), ("marginPercent", percent(j.Revenue, j.Cost)),
                        ("costs", j.Missing ? "Some items have no cost" : "All costed"), ("jobId", j.Id.ToString("D")))).ToList()),
            ]);
    }
}
