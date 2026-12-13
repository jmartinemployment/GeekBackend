extern alias GeekRepo;

using System.Data;
using GeekApplication.Models.Catering;
using GeekRepo::GeekRepository.Data;
using GeekRepo::GeekRepository.Data.Entities.Catering;
using GeekRepo::GeekRepository.Infrastructure.Catering;
using GeekRepo::GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// Sprint 5.6 and 5.7 against a real Postgres, as geek_catering_app inside the business: two guests paying for a slot's last place at
/// once get one order and one "full" with the next open time; a hold that runs out frees its slot, and a late payment takes it back only
/// while the slot has room; an order over the auto-accept limit waits for Accept or Decline; a house-account code works once and only
/// five tries. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringStorefrontIntegrationTests
{
    private static readonly TimeZoneInfo Miami = CateringTime.Zone("America/New_York");

    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'F', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "f-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    /// <summary>One request's unit of work: the business active, the restricted role, committed at the end.</summary>
    private static async Task<T> InBusinessAsync<T>(Guid business, Func<CateringDbContext, CateringJobRepository, Task<T>> work)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => CateringTenant.For(business));
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<CateringJobRepository>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await db.UseBusinessAsync(business, default);
        var result = await work(db, scope.ServiceProvider.GetRequiredService<CateringJobRepository>());
        await transaction.CommitAsync();
        return result;
    }

    /// <summary>A Miami location taking <paramref name="perSlot"/> orders a slot with no notice, and a $10 fixed item.</summary>
    private static Task<(Guid Location, Guid Item)> MenuAsync(Guid business, int perSlot, int? autoAcceptCents = null) =>
        InBusinessAsync(business, async (db, _) =>
        {
            var location = new CateringLocationRow
            {
                Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow,
                LoadingBufferMinutes = 15, ServeMinutes = "{\"pickup\": 30}",
                Ordering = CateringOrderingSettings.ToJson(new CateringOrderingSettings(LeadHours: 0, CapacityKind: CateringOrderingSettings.Orders,
                    CapacityPerSlot: perSlot, AutoAcceptLimitCents: autoAcceptCents)),
            };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var item = new CateringItemRow
            {
                Id = Guid.NewGuid(), LocationId = location.Id, Name = "Lomo tray", PricingMode = CateringPricingModes.Fixed, UnitPriceCents = 10_00,
                CreatedAt = DateTime.UtcNow,
            };
            db.Items.Add(item);
            await db.SaveChangesAsync();
            return (location.Id, item.Id);
        });

    /// <summary>Noon, a week from today, in Miami: a slot on the default grid.</summary>
    private static DateTime Noon() =>
        TimeZoneInfo.ConvertTimeToUtc(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(7).ToDateTime(new TimeOnly(12, 0)), Miami);

    private static CateringStorefrontPlaceCommand Order(Guid location, Guid item, DateTime at, int quantity = 1, int? holdMinutes = CateringStorefront.HoldMinutes) =>
        new(new CateringEventCommand(location, null, "Ana", "ana@example.com", null, "Online order", null, CateringServiceStyles.Pickup, 10,
            "Pickup at Miami", null, at.AddMinutes(-15), at, at, at.AddMinutes(30), [new CateringLineInput(item, quantity)], null, "cus_test", null),
            "PO-7", "Kitchen", false, holdMinutes);

    private static async Task<(string Status, bool Waiting, DateTime? Hold)> RowAsync(Guid job)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT status, awaiting_acceptance, hold_expires_at FROM geek_catering.fulfillments WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", job);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetBoolean(1), reader.IsDBNull(2) ? null : reader.GetDateTime(2));
    }

    [Fact]
    public async Task Two_guests_paying_for_the_last_place_at_once_get_one_order_and_one_full_with_the_next_time()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (location, item) = await MenuAsync(business, perSlot: 1);
        var noon = Noon();

        var racers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, noon)))));

        Assert.All(racers, r => Assert.True(r.IsSuccess, r.Error));
        var held = Assert.Single(racers, r => r.Value!.Outcome == CateringStorefrontOutcomes.Held);
        var full = Assert.Single(racers, r => r.Value!.Outcome == CateringStorefrontOutcomes.Full);
        Assert.Null(full.Value!.Job);
        Assert.NotNull(full.Value.NextOpen);
        Assert.NotEqual(noon, full.Value.NextOpen!.StartsAt);
        Assert.Equal(CateringJobStatuses.Draft, (await RowAsync(held.Value!.Job!.Id)).Status);
        Assert.Equal(10_00, held.Value.TotalCents);
    }

    [Fact]
    public async Task A_hold_that_runs_out_frees_its_slot_and_a_late_payment_takes_it_back_only_while_there_is_room()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (location, item) = await MenuAsync(business, perSlot: 1);
        var noon = Noon();

        // The first guest's hold runs out unpaid: the order is cancelled and the slot is free.
        var first = (await InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, noon)))).Value!.Job!.Id;
        Assert.True(await InBusinessAsync(business, (_, store) => store.ReleaseHoldAsync(first, DateTime.UtcNow.AddHours(1))));
        Assert.Equal(CateringJobStatuses.Cancelled, (await RowAsync(first)).Status);

        // Paid late while the slot is still free: the order stands.
        var late = await InBusinessAsync(business, (_, store) => store.ConfirmStorefrontPaymentAsync(first));
        Assert.Equal(CateringStorefrontOutcomes.Confirmed, late.Value!.Outcome);
        Assert.Equal((CateringJobStatuses.Confirmed, false, (DateTime?)null), await RowAsync(first));

        // A second guest's hold runs out; a third guest takes the slot; the second guest's late payment finds it full.
        var later = Noon().AddMinutes(30);
        var second = (await InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, later)))).Value!.Job!.Id;
        await InBusinessAsync(business, (_, store) => store.ReleaseHoldAsync(second, DateTime.UtcNow.AddHours(1)));
        var third = await InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, later)));
        Assert.Equal(CateringStorefrontOutcomes.Held, third.Value!.Outcome);
        var tooLate = await InBusinessAsync(business, (_, store) => store.ConfirmStorefrontPaymentAsync(second));
        Assert.Equal(CateringStorefrontOutcomes.Full, tooLate.Value!.Outcome);
        Assert.NotNull(tooLate.Value.NextOpen);
        Assert.Equal(CateringJobStatuses.Cancelled, (await RowAsync(second)).Status);
    }

    [Fact]
    public async Task A_paid_order_is_never_released_and_a_hold_has_one_pending_step()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (location, item) = await MenuAsync(business, perSlot: 3);
        var job = (await InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, Noon())))).Value!.Job!.Id;

        await using (var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "SELECT count(*) FROM geek_catering.scheduled_jobs WHERE business_id = @b AND kind = 'storefront.hold' AND status = 'pending'", conn);
            cmd.Parameters.AddWithValue("b", business);
            Assert.Equal(1L, (long)(await cmd.ExecuteScalarAsync())!);
        }

        await InBusinessAsync(business, (_, store) => store.ConfirmStorefrontPaymentAsync(job));
        Assert.False(await InBusinessAsync(business, (_, store) => store.ReleaseHoldAsync(job, DateTime.UtcNow.AddHours(1))));
        Assert.Equal(CateringJobStatuses.Confirmed, (await RowAsync(job)).Status);
    }

    [Fact]
    public async Task An_order_over_the_auto_accept_limit_waits_and_is_accepted_or_declined()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (location, item) = await MenuAsync(business, perSlot: 5, autoAcceptCents: 50_00);

        // On invoice, $100 of food is over the $50 limit: it waits, and Today asks to accept it.
        var big = await InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, Noon(), quantity: 10, holdMinutes: null)));
        Assert.Equal(CateringStorefrontOutcomes.Waiting, big.Value!.Outcome);
        var job = big.Value.Job!;
        Assert.Equal((CateringJobStatuses.Draft, true, (DateTime?)null), await RowAsync(job.Id));
        var queue = await InBusinessAsync(business, (_, store) => store.ActionQueueAsync(null, null));
        Assert.Contains(queue.Value!, r => r.JobId == job.Id && r.Kind == CateringActionKinds.AcceptOrder);

        var accepted = await InBusinessAsync(business, (_, store) => store.AcceptStorefrontAsync(job.Id, job.Version));
        Assert.True(accepted.IsSuccess, accepted.Error);
        Assert.Equal((CateringJobStatuses.Confirmed, false, (DateTime?)null), await RowAsync(job.Id));

        // A small order is confirmed at once; another big one is declined with its reason.
        var small = await InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, Noon(), quantity: 2, holdMinutes: null)));
        Assert.Equal(CateringStorefrontOutcomes.Confirmed, small.Value!.Outcome);
        var other = (await InBusinessAsync(business, (_, store) => store.PlaceStorefrontOrderAsync(Order(location, item, Noon(), quantity: 10, holdMinutes: null)))).Value!.Job!;
        Assert.False((await InBusinessAsync(business, (_, store) => store.DeclineStorefrontAsync(other.Id, other.Version, " "))).IsSuccess);
        var declined = await InBusinessAsync(business, (_, store) => store.DeclineStorefrontAsync(other.Id, other.Version, "The kitchen is full that day."));
        Assert.True(declined.IsSuccess, declined.Error);
        Assert.Equal(CateringJobStatuses.Cancelled, (await RowAsync(other.Id)).Status);

        // The guest's page reads the order by its link only.
        var view = await InBusinessAsync(business, (_, store) => store.GuestOrderAsync(small.Value.GuestToken!));
        Assert.Equal(("confirmed", "PO-7", 20_00), (view.Value!.Status, view.Value.PoNumber, view.Value.TotalCents));
        Assert.False((await InBusinessAsync(business, (_, store) => store.GuestOrderAsync("not-a-token"))).IsSuccess);
    }

    [Fact]
    public async Task A_house_account_code_works_once_and_only_five_tries()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        await InBusinessAsync(business, async (db, _) =>
        {
            db.BooksCustomers.Add(new CateringBooksCustomerRow { CustomerId = "cus_house", Name = "Acme Corp", Email = "ap@acme.example", UpdatedAt = DateTime.UtcNow });
            db.BooksCustomers.Add(new CateringBooksCustomerRow { CustomerId = "cus_cash", Name = "Cash Co", Email = "pay@cash.example", UpdatedAt = DateTime.UtcNow });
            db.CustomerSettings.Add(new CateringCustomerSettingsRow { AccountGoCustomerId = "cus_house", PayLater = true, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return 0;
        });

        Assert.False((await InBusinessAsync(business, (_, store) => store.IssueHouseCodeAsync(new("pay@cash.example")))).IsSuccess);
        var issued = await InBusinessAsync(business, (_, store) => store.IssueHouseCodeAsync(new(" AP@Acme.example ")));
        Assert.True(issued.IsSuccess, issued.Error);
        var code = issued.Value!.Code;
        var wrong = code == "000000" ? "111111" : "000000";

        Assert.False((await InBusinessAsync(business, (_, store) => store.VerifyHouseCodeAsync(new("ap@acme.example", wrong)))).IsSuccess);
        var right = await InBusinessAsync(business, (_, store) => store.VerifyHouseCodeAsync(new("ap@acme.example", code)));
        Assert.Equal(("cus_house", "Acme Corp"), (right.Value!.CustomerId, right.Value.Name));
        Assert.False((await InBusinessAsync(business, (_, store) => store.VerifyHouseCodeAsync(new("ap@acme.example", code)))).IsSuccess);

        var again = (await InBusinessAsync(business, (_, store) => store.IssueHouseCodeAsync(new("ap@acme.example")))).Value!.Code;
        for (var i = 0; i < CateringStorefront.HouseCodeAttempts; i++)
            await InBusinessAsync(business, (_, store) => store.VerifyHouseCodeAsync(new("ap@acme.example", again == "000000" ? "111111" : "000000")));
        Assert.False((await InBusinessAsync(business, (_, store) => store.VerifyHouseCodeAsync(new("ap@acme.example", again)))).IsSuccess);
    }
}
