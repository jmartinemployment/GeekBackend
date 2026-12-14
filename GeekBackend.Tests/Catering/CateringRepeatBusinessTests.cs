using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Sprint 10: each account's numbers sorted into a call list, Reorder as a new job at revision 1 that leaves the old job alone, standing
/// orders that generate each occurrence ahead and leave their template alone, an account's required PO at checkout, and reports whose
/// totals match their rows.
/// </summary>
public class CateringRepeatBusinessTests
{
    private static readonly TimeZoneInfo Miami = CateringTime.Zone("America/New_York");

    // ---- the rules ------------------------------------------------------------------------------------------------------------------

    [Fact]
    public void A_tuesday_standing_order_finds_its_next_tuesday_and_is_generated_seven_days_ahead()
    {
        var thursday = new DateOnly(2026, 12, 17);
        var tuesday = CateringStanding.NextOccurrence(thursday, [DayOfWeek.Tuesday], thursday, null);
        Assert.Equal(new DateOnly(2026, 12, 22), tuesday);
        Assert.Null(CateringStanding.NextOccurrence(thursday, [DayOfWeek.Tuesday], thursday, new DateOnly(2026, 12, 21)));
        Assert.Equal(new DateOnly(2027, 1, 5), CateringStanding.NextOccurrence(thursday, [DayOfWeek.Tuesday], new DateOnly(2027, 1, 1), null));

        var at = CateringStanding.GenerateAt(tuesday!.Value, 7, Miami, new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc));
        Assert.Equal(new DateTime(2026, 12, 15, 5, 0, 0, DateTimeKind.Utc), at);
        var late = new DateTime(2026, 12, 20, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(late, CateringStanding.GenerateAt(tuesday.Value, 7, Miami, late));
        Assert.Equal(new DateTime(2026, 12, 22, 16, 30, 0, DateTimeKind.Utc), CateringStanding.DeliverBy(tuesday.Value, new TimeOnly(11, 30), Miami));
    }

    [Fact]
    public void A_standing_order_needs_weekdays_a_time_and_a_sensible_lead()
    {
        var ok = new SaveCateringStandingOrderCommand(null, "Tuesday lunch", ["Tuesday"], "11:30", 7, new DateOnly(2026, 12, 14), null);
        Assert.Null(CateringStanding.Check(ok, out var days, out var time));
        Assert.Equal([DayOfWeek.Tuesday], days);
        Assert.Equal(new TimeOnly(11, 30), time);
        Assert.NotNull(CateringStanding.Check(ok with { Weekdays = [] }, out _, out _));
        Assert.NotNull(CateringStanding.Check(ok with { Weekdays = ["2"] }, out _, out _));
        Assert.NotNull(CateringStanding.Check(ok with { LocalTime = "11:30 am" }, out _, out _));
        Assert.NotNull(CateringStanding.Check(ok with { GenerateDaysAhead = 0 }, out _, out _));
        Assert.NotNull(CateringStanding.Check(ok with { EndsOn = new DateOnly(2026, 12, 1) }, out _, out _));
    }

    [Fact]
    public void Reports_group_by_day_week_from_sunday_or_month_and_an_account_can_require_a_po()
    {
        var friday = new DateOnly(2026, 12, 18);
        Assert.Equal(new DateOnly(2026, 12, 13), CateringReports.PeriodOf(friday, CateringReports.Week));
        Assert.Equal(new DateOnly(2026, 12, 1), CateringReports.PeriodOf(friday, CateringReports.Month));
        Assert.Equal(friday, CateringReports.PeriodOf(friday, CateringReports.Day));
        Assert.NotNull(CateringReports.Check(new CateringReportQuery("nope", friday, friday, null)));
        Assert.NotNull(CateringReports.Check(new CateringReportQuery(CateringReports.Sales, friday, friday.AddDays(-1), null)));
        Assert.Null(CateringReports.Check(new CateringReportQuery(CateringReports.Sales, friday, friday, null)));
        Assert.Equal("This account needs a PO number at checkout.", CateringCheckoutRules.Refusal(true, false, " ", null));
        Assert.Null(CateringCheckoutRules.Refusal(true, true, "PO-1", "CC-9"));
    }

    // ---- the repository, in memory --------------------------------------------------------------------------------------------------

    private sealed record World(CateringDbContext Db, CateringJobRepository Jobs, Guid Location, Guid Tray, Guid Salad);

    private static World Seeded()
    {
        var business = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(business));
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor" });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        var tray = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Lomo tray", PricingMode = "fixed", UnitPriceCents = 9000, UnitCostCents = 4000 };
        var salad = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Quinoa salad", PricingMode = "fixed", UnitPriceCents = 5000 };
        db.Locations.Add(location);
        db.Items.AddRange(tray, salad);
        db.BooksCustomers.AddRange(
            new CateringBooksCustomerRow { CustomerId = "cus_acme", Name = "Acme Corp", UpdatedAt = DateTime.UtcNow },
            new CateringBooksCustomerRow { CustomerId = "cus_delta", Name = "Delta Dental", UpdatedAt = DateTime.UtcNow });
        db.SaveChanges();
        return new(db, new CateringJobRepository(db), location.Id, tray.Id, salad.Id);
    }

    private static async Task<CateringJob> OrderAsync(World w, string customer, DateTime deliverBy, int trays = 2, int salads = 0)
    {
        IReadOnlyList<CateringLineInput> lines = salads > 0 ? [new(w.Tray, trays), new(w.Salad, salads)] : [new(w.Tray, trays)];
        var job = await w.Jobs.CreatePhoneJobAsync(new CateringEventCommand(w.Location, null, null, null, null, null, null, CateringServiceStyles.DropOff, 20,
            "1200 Brickell Ave", "No nuts", deliverBy.AddHours(-1), deliverBy.AddMinutes(-30), deliverBy, deliverBy.AddHours(2), lines, null, customer,
            OverrideReason: "Test order"));
        Assert.True(job.IsSuccess, job.Error);
        return job.Value!;
    }

    [Fact]
    public async Task Reorder_makes_a_new_job_at_revision_1_on_the_new_date_and_leaves_the_old_job_alone()
    {
        var w = Seeded();
        var past = DateTime.UtcNow.Date.AddDays(-20).AddHours(16);
        var old = await OrderAsync(w, "cus_acme", past, trays: 3);
        var next = DateTime.UtcNow.Date.AddDays(10).AddHours(17);
        var copy = await w.Jobs.ReorderAsync(old.Id, new CateringReorderCommand(next, "Reorder"));
        Assert.True(copy.IsSuccess, copy.Error);
        Assert.NotEqual(old.Id, copy.Value!.Id);
        Assert.Equal(1, copy.Value.Revision);
        Assert.Equal(next, copy.Value.DeliverByAt);
        Assert.Equal(next.AddHours(-1), copy.Value.KitchenReadyAt);
        Assert.Equal(3, copy.Value.Lines.Single().Quantity);
        Assert.Equal("cus_acme", copy.Value.CustomerId);
        var unchanged = (await w.Jobs.GetJobAsync(old.Id)).Value!;
        Assert.Equal(old.Revision, unchanged.Revision);
        Assert.Equal(old.DeliverByAt, unchanged.DeliverByAt);
        Assert.Equal(2, (await w.Jobs.CustomerJobsAsync("cus_acme")).Value!.Count);
    }

    [Fact]
    public async Task Sorting_accounts_by_days_since_puts_the_longest_quiet_first()
    {
        var w = Seeded();
        await OrderAsync(w, "cus_acme", DateTime.UtcNow.AddDays(-5));
        await OrderAsync(w, "cus_delta", DateTime.UtcNow.AddDays(-90));
        await OrderAsync(w, "cus_delta", DateTime.UtcNow.AddDays(-400));
        var stats = (await w.Jobs.AccountStatsAsync()).Value!;
        var quiet = stats.OrderByDescending(s => s.DaysSince).First();
        Assert.Equal("cus_delta", quiet.CustomerId);
        Assert.InRange(quiet.DaysSince!.Value, 89, 91);
        Assert.Equal(1, quiet.Jobs12);
        Assert.Equal(1, stats.Single(s => s.CustomerId == "cus_acme").Jobs12);
    }

    [Fact]
    public async Task A_tuesday_standing_order_generates_its_job_and_editing_that_job_leaves_the_template_alone()
    {
        var w = Seeded();
        var source = await OrderAsync(w, "cus_acme", DateTime.UtcNow.Date.AddDays(-3).AddHours(16), trays: 4);
        var today = CateringTime.LocalDate(DateTime.UtcNow, Miami);
        var saved = await w.Jobs.SaveStandingOrderAsync(null,
            new SaveCateringStandingOrderCommand(source.Id, "Tuesday lunch", ["Tuesday"], "11:30", 7, today, null), "user-ana");
        Assert.True(saved.IsSuccess, saved.Error);
        var occurrence = saved.Value!.NextOn!.Value;
        Assert.Equal(DayOfWeek.Tuesday, occurrence.DayOfWeek);
        Assert.InRange(occurrence.DayNumber - today.DayNumber, 0, 7);

        await w.Jobs.GenerateStandingAsync(saved.Value.Id, occurrence);
        var generated = w.Db.Fulfillments.AsNoTracking().Single(x => x.StandingOrderId == saved.Value.Id);
        Assert.Equal(CateringStanding.DeliverBy(occurrence, new TimeOnly(11, 30), Miami), DateTime.SpecifyKind(generated.DeliverByAt, DateTimeKind.Utc));
        Assert.Equal(1, generated.Revision);
        var after = (await w.Jobs.ListStandingOrdersAsync("cus_acme")).Value!.Single();
        Assert.Equal(occurrence.AddDays(7), after.NextOn);

        // Run again for the same day: nothing new. Edit the generated job: the template keeps four trays.
        await w.Jobs.GenerateStandingAsync(saved.Value.Id, occurrence);
        Assert.Single(w.Db.Fulfillments.AsNoTracking().Where(x => x.StandingOrderId == saved.Value.Id));
        var line = w.Db.FulfillmentLines.Single(x => x.FulfillmentId == generated.Id);
        line.Quantity = 9;
        w.Db.SaveChanges();
        Assert.Equal(4, CateringStanding.TemplateOf(w.Db.StandingOrders.AsNoTracking().Single().Template)!.Lines.Single().Quantity);

        // Paused: nothing pending, and a late step makes nothing.
        var paused = await w.Jobs.SaveStandingOrderAsync(saved.Value.Id,
            new SaveCateringStandingOrderCommand(null, "Tuesday lunch", ["Tuesday"], "11:30", 7, today, null, Active: false), "user-ana");
        Assert.Null(paused.Value!.NextOn);
    }

    [Fact]
    public async Task An_account_that_requires_a_po_cannot_check_out_without_one()
    {
        var w = Seeded();
        w.Db.CustomerSettings.Add(new CateringCustomerSettingsRow { AccountGoCustomerId = "cus_acme", PoRequired = true, UpdatedAt = DateTime.UtcNow });
        w.Db.SaveChanges();
        var at = DateTime.UtcNow.AddDays(5);
        var order = new CateringEventCommand(w.Location, null, "Dana", "dana@example.com", null, null, null, CateringServiceStyles.Pickup, 10, "Counter", null,
            at, at, at, at, [new(w.Tray, 1)], null, "cus_acme");
        var refused = await w.Jobs.PlaceStorefrontOrderAsync(new CateringStorefrontPlaceCommand(order, null, null, false, null));
        Assert.False(refused.IsSuccess);
        Assert.Equal("This account needs a PO number at checkout.", refused.Error);
    }

    [Fact]
    public async Task The_sales_total_for_a_week_equals_the_sum_of_its_jobs_and_its_rows()
    {
        var w = Seeded();
        var monday = new DateTime(2026, 12, 14, 17, 0, 0, DateTimeKind.Utc);
        var a = await OrderAsync(w, "cus_acme", monday, trays: 2);
        var b = await OrderAsync(w, "cus_delta", monday.AddDays(3), trays: 1, salads: 4);
        await OrderAsync(w, "cus_acme", monday.AddDays(8), trays: 5);
        var week = new CateringReportQuery(CateringReports.Sales, new DateOnly(2026, 12, 13), new DateOnly(2026, 12, 19), w.Location);
        var report = (await w.Jobs.ReportAsync(week)).Value!;
        var jobs = (await w.Jobs.ListJobsAsync("confirmed", null)).Value!.Where(j => j.Id == a.Id || j.Id == b.Id).Sum(j => j.TotalCents);
        Assert.Equal(jobs, report.Headlines.Single(h => h.Label == "Revenue").Value);
        Assert.Equal(jobs, report.Tables[0].Rows.Sum(r => long.Parse(r["revenue"]!, System.Globalization.CultureInfo.InvariantCulture)));
        Assert.Equal(2, report.Headlines.Single(h => h.Label == "Jobs").Value);

        var items = (await w.Jobs.ReportAsync(week with { Kind = CateringReports.Items })).Value!;
        Assert.Equal("3", items.Tables[0].Rows.Single(r => r["item"] == "Lomo tray")["quantity"]);
        var margin = (await w.Jobs.ReportAsync(week with { Kind = CateringReports.Margin })).Value!;
        Assert.Equal("Some items have no cost", margin.Tables[0].Rows.Single(r => r["jobId"] == b.Id.ToString("D"))["costs"]);
        Assert.Equal(12000, margin.Headlines.Single(h => h.Label == "Cost").Value);
        var accounts = (await w.Jobs.ReportAsync(week with { Kind = CateringReports.Accounts })).Value!;
        Assert.Equal(2, accounts.Headlines.Single(h => h.Label == "Accounts").Value);
        Assert.True((await w.Jobs.ReportAsync(week with { Kind = CateringReports.Pipeline })).IsSuccess);
        Assert.True((await w.Jobs.ReportAsync(week with { Kind = CateringReports.Due })).IsSuccess);
    }
}
