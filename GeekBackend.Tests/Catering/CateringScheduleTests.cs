using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 4.3: deposit rules and the payment schedule.</summary>
public class CateringScheduleTests
{
    private static readonly CateringDepositRule TwentyFive = new(null, null, 250_000, 3);
    private static readonly DateTime Confirmed = new(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Event = new(2026, 12, 18, 16, 30, 0, DateTimeKind.Utc);

    [Fact]
    public void The_most_specific_rule_wins()
    {
        var rules = new[] { TwentyFive, new CateringDepositRule("storefront", null, 1_000_000, 0), new CateringDepositRule("phone", "buffet", 500_000, 7) };
        Assert.Equal(500_000, CateringDepositRule.For(rules, "phone", "buffet")!.DepositPpm);
        Assert.Equal(1_000_000, CateringDepositRule.For(rules, "storefront", "drop_off")!.DepositPpm);
        Assert.Equal(250_000, CateringDepositRule.For(rules, "phone", "drop_off")!.DepositPpm);
        Assert.Null(CateringDepositRule.For([], "phone", "drop_off"));
    }

    [Fact]
    public void A_new_schedule_is_the_deposit_at_confirmation_and_the_balance_days_before()
    {
        var plan = CateringSchedulePlanner.Plan([], 0, 100_000, TwentyFive, Confirmed, Event);
        Assert.Equal([("deposit", 25_000, Confirmed), ("balance", 75_000, Event.AddDays(-3))], plan.Select(p => (p.Kind, p.AmountCents, p.DueAt)));
        var single = Assert.Single(CateringSchedulePlanner.Plan([], 0, 100_000, null, Confirmed, Event));
        Assert.Equal(("balance", 100_000, Event), (single.Kind, single.AmountCents, single.DueAt));
    }

    [Fact]
    public void A_paid_deposit_never_changes_and_a_higher_total_after_everything_is_paid_adds_an_installment()
    {
        var plan = CateringSchedulePlanner.Plan([], 0, 100_000, TwentyFive, Confirmed, Event);
        var afterGuests = CateringSchedulePlanner.Plan(plan, 25_000, 130_000, TwentyFive, Confirmed, Event);
        Assert.Equal([25_000, 105_000], afterGuests.Select(p => p.AmountCents));
        Assert.Equal(plan[0].Id, afterGuests[0].Id);

        var allPaid = CateringSchedulePlanner.Plan(afterGuests, 130_000, 140_000, TwentyFive, Confirmed, Event);
        Assert.Equal(["deposit", "balance", "additional"], allPaid.Select(p => p.Kind));
        Assert.Equal(10_000, allPaid[2].AmountCents);
    }

    [Fact]
    public void Reading_applies_payments_in_due_order_and_names_each_state()
    {
        var plan = CateringSchedulePlanner.Plan([], 0, 100_000, TwentyFive, Confirmed, Event);
        var now = new DateTime(2026, 12, 16, 15, 0, 0, DateTimeKind.Utc);
        var read = CateringSchedulePlanner.Read(plan, 25_000, 25_000, now, d => DateOnly.FromDateTime(d));
        Assert.Equal((CateringInstallmentStates.Settled, 25_000), (read[0].State, read[0].PaidCents));
        Assert.Equal((CateringInstallmentStates.PastDue, 0), (read[1].State, read[1].PaidCents));
        Assert.Equal(CateringInstallmentStates.Due, CateringSchedulePlanner.Read(plan, 25_000, 0, Event.AddDays(-3).AddHours(1), d => DateOnly.FromDateTime(d))[1].State);
        Assert.Equal(CateringInstallmentStates.Scheduled, CateringSchedulePlanner.Read(plan, 0, 0, Confirmed.AddHours(-1), d => DateOnly.FromDateTime(d))[0].State);
    }

    [Fact]
    public async Task A_guest_count_change_after_a_paid_deposit_leaves_the_deposit_and_changes_the_balance()
    {
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            new CateringTenant { BusinessId = Guid.NewGuid() });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York",
            DepositRules = CateringDepositRule.ToJson([TwentyFive]) };
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Box lunch", PricingMode = "per_person", Servings = 1, UnitPriceCents = 2_500 };
        db.AddRange(location, item);
        db.SaveChanges();
        var store = new CateringJobRepository(db);
        var at = DateTime.UtcNow.AddDays(20);
        var job = (await store.CreatePhoneJobAsync(new CateringEventCommand(location.Id, null, "Ana", null, null, null, null, CateringServiceStyles.Pickup, 40,
            "Counter", null, at, at, at, at, [new CateringLineInput(item.Id, null)], null, "cus_acme"))).Value!;

        var schedule = (await store.ScheduleAsync(job.BookingId!.Value)).Value!;
        Assert.Equal([25_000, 75_000], schedule.Installments.Select(i => i.AmountCents));

        var paid = await new CateringLedgerRepository(db, TimeProvider.System).RecordPaymentAsync(job.Id, new RecordCateringPaymentCommand(25_000, "deposit"));
        Assert.True(paid.IsSuccess, paid.Error);
        var more = await store.UpdateJobAsync(job.Id, (await store.GetJobAsync(job.Id)).Value!.Version,
            new UpdateCateringJobCommand(55, CateringServiceStyles.Pickup, "Counter", null, at, at, at, at, job.Status));
        Assert.True(more.IsSuccess, more.Error);

        var after = (await store.ScheduleAsync(job.BookingId!.Value)).Value!;
        Assert.Equal([25_000, 112_500], after.Installments.Select(i => i.AmountCents));
        Assert.Equal(schedule.Installments[0].Id, after.Installments[0].Id);
        Assert.Equal(CateringInstallmentStates.Paid, after.Installments[0].State);
        Assert.Equal(112_500, after.BalanceCents);
    }
}

/// <summary>Sprint 4.8: a past-due installment on Today, and a payment removes it.</summary>
public class CateringPastDueTests
{
    [Fact]
    public async Task A_past_due_deposit_is_a_today_row_until_it_is_paid()
    {
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            new CateringTenant { BusinessId = Guid.NewGuid() });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York",
            DepositRules = CateringDepositRule.ToJson([new CateringDepositRule(null, null, 250_000, 3)]) };
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Tray", PricingMode = "fixed", UnitPriceCents = 100_000 };
        db.AddRange(location, item);
        db.BooksCustomers.Add(new CateringBooksCustomerRow { CustomerId = "cus_bay", Name = "Bayview Law" });
        db.SaveChanges();
        var store = new CateringJobRepository(db);
        var at = DateTime.UtcNow.AddDays(10);
        var job = (await store.CreatePhoneJobAsync(new CateringEventCommand(location.Id, null, "Ana", null, null, null, null, CateringServiceStyles.Pickup, 10,
            "Counter", null, at, at, at, at, [new CateringLineInput(item.Id, 1)], null, "cus_bay"))).Value!;

        // The deposit fell due two days ago.
        var deposit = await db.Installments.FirstAsync(x => x.Kind == CateringInstallmentKinds.Deposit);
        deposit.DueAt = DateTime.UtcNow.AddDays(-2);
        await db.SaveChangesAsync();

        var row = Assert.Single((await store.ActionQueueAsync(location.Id, null)).Value!, r => r.Kind == CateringActionKinds.InstallmentPastDue);
        Assert.Equal(("Bayview Law", 25_000, "Deposit"), (row.ClientName, row.BalanceCents, row.Installment));

        var paid = await new CateringLedgerRepository(db, TimeProvider.System).RecordPaymentAsync(job.Id, new RecordCateringPaymentCommand(25_000, "deposit"));
        Assert.True(paid.IsSuccess, paid.Error);
        Assert.DoesNotContain((await store.ActionQueueAsync(location.Id, null)).Value!, r => r.Kind == CateringActionKinds.InstallmentPastDue);
    }
}
