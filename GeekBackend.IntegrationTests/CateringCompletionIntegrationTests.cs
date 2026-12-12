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
/// Sprint 1.3 against a real Postgres, as geek_catering_app inside the business: recording a proof moves the job to Delivered and
/// schedules one completion step for the start of the next local day; that step completes a paid job and leaves an unpaid one
/// Delivered until a payment clears it. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringCompletionIntegrationTests
{
    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'C', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "c-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    /// <summary>One request's unit of work: the business active, the restricted role, committed at the end.</summary>
    private static async Task InBusinessAsync(Guid business, TimeProvider clock, Func<IServiceProvider, Task> work)
    {
        var services = new ServiceCollection();
        services.AddSingleton(clock);
        services.AddScoped(_ => CateringTenant.For(business));
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<ICateringScheduler, CateringScheduler>();
        services.AddScoped<CateringProductionRepository>();
        services.AddScoped<CateringLedgerRepository>();
        services.AddScoped<CateringJobCompletionHandler>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await db.UseBusinessAsync(business, default);
        await work(scope.ServiceProvider);
        await transaction.CommitAsync();
    }

    private static async Task<Guid> DeliveryJobAsync(Guid business, TimeProvider clock, int feeCents)
    {
        var job = Guid.NewGuid();
        await InBusinessAsync(business, clock, async sp =>
        {
            var db = sp.GetRequiredService<CateringDbContext>();
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow };
            var booking = new CateringBookingRow { Id = Guid.NewGuid(), LocationId = location.Id, CreatedAt = DateTime.UtcNow };
            var at = DateTime.UtcNow;
            // No navigations tie these rows together, so each parent is saved before the row that refers to it.
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            db.Bookings.Add(booking);
            await db.SaveChangesAsync();
            db.Fulfillments.Add(new CateringFulfillmentRow
            {
                Id = job,
                LocationId = location.Id,
                BookingId = booking.Id,
                Channel = CateringChannels.Phone,
                ServiceStyle = CateringServiceStyles.DropOff,
                GuestCount = 20,
                Venue = "Office",
                KitchenReadyAt = at,
                DriverPickupAt = at,
                DeliverByAt = at,
                ServeEndAt = at,
                Status = CateringJobStatuses.OutForDelivery,
                Revision = 1,
                DeliveryFeeCents = feeCents,
                CreatedAt = at,
            });
            await db.SaveChangesAsync();
        });
        return job;
    }

    private static async Task<(string Status, int Revision)> JobAsync(Guid job)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT status, revision FROM geek_catering.fulfillments WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", job);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        return (reader.GetString(0), reader.GetInt32(1));
    }

    private static async Task<List<DateTime>> PendingCompletionsAsync(Guid business, Guid job)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT run_at FROM geek_catering.scheduled_jobs WHERE business_id = @b AND kind = 'job.complete' AND dedupe_key = @k AND status = 'pending'", conn);
        cmd.Parameters.AddWithValue("b", business);
        cmd.Parameters.AddWithValue("k", job.ToString("D"));
        var found = new List<DateTime>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) found.Add(reader.GetDateTime(0));
        return found;
    }

    private static Task RunStepAsync(Guid business, Guid job, TimeProvider clock) =>
        InBusinessAsync(business, clock, sp => sp.GetRequiredService<CateringJobCompletionHandler>().HandleAsync(
            new CateringScheduledJob(Guid.NewGuid(), business, CateringJobCompletion.JobKind, $$"""{"FulfillmentId":"{{job}}"}""", DateTime.UtcNow, 1),
            default));

    [Fact]
    public async Task A_proof_delivers_the_job_and_the_next_local_day_completes_it_when_nothing_is_owed()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var clock = new MovableClock();
        var job = await DeliveryJobAsync(business, clock, feeCents: 0);

        await InBusinessAsync(business, clock, async sp =>
            Assert.True((await sp.GetRequiredService<CateringProductionRepository>().RecordProofAsync(job, new("Front desk", null))).IsSuccess));
        Assert.Equal((CateringJobStatuses.Delivered, 1), await JobAsync(job));
        var step = Assert.Single(await PendingCompletionsAsync(business, job));
        Assert.Equal(CateringJobCompletion.CompletesAt("America/New_York", clock.Now.UtcDateTime), DateTime.SpecifyKind(step, DateTimeKind.Utc));

        await RunStepAsync(business, job, clock);
        Assert.Equal(CateringJobStatuses.Delivered, (await JobAsync(job)).Status);

        clock.Now = new DateTimeOffset(step, TimeSpan.Zero);
        await RunStepAsync(business, job, clock);
        Assert.Equal((CateringJobStatuses.Completed, 1), await JobAsync(job));
    }

    [Fact]
    public async Task An_unpaid_job_stays_delivered_until_a_payment_clears_the_balance()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var clock = new MovableClock();
        var job = await DeliveryJobAsync(business, clock, feeCents: 2500);

        await InBusinessAsync(business, clock, async sp =>
            Assert.True((await sp.GetRequiredService<CateringProductionRepository>().RecordProofAsync(job, new("Front desk", null))).IsSuccess));
        var step = Assert.Single(await PendingCompletionsAsync(business, job));
        clock.Now = new DateTimeOffset(step, TimeSpan.Zero).AddHours(1);
        await RunStepAsync(business, job, clock);
        Assert.Equal(CateringJobStatuses.Delivered, (await JobAsync(job)).Status);

        await InBusinessAsync(business, clock, async sp =>
            Assert.True((await sp.GetRequiredService<CateringLedgerRepository>().RecordPaymentAsync(job, new(1000, CateringPaymentPurposes.Balance))).IsSuccess));
        Assert.Equal(CateringJobStatuses.Delivered, (await JobAsync(job)).Status);

        await InBusinessAsync(business, clock, async sp =>
            Assert.True((await sp.GetRequiredService<CateringLedgerRepository>().RecordPaymentAsync(job, new(1500, CateringPaymentPurposes.Balance))).IsSuccess));
        Assert.Equal((CateringJobStatuses.Completed, 1), await JobAsync(job));
    }

    [Fact]
    public async Task Voiding_the_proof_returns_the_job_to_out_for_delivery_and_a_completed_job_keeps_its_proof()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var clock = new MovableClock();
        var job = await DeliveryJobAsync(business, clock, feeCents: 0);

        Guid first = default;
        await InBusinessAsync(business, clock, async sp =>
            first = (await sp.GetRequiredService<CateringProductionRepository>().RecordProofAsync(job, new("Front desk", null))).Value!.Id);
        await InBusinessAsync(business, clock, async sp =>
        {
            var production = sp.GetRequiredService<CateringProductionRepository>();
            Assert.False((await production.VoidProofAsync(first, new("Wrong office", null))).IsSuccess);
            var voided = await production.VoidProofAsync(first, new("Wrong office", "driver-sub"));
            Assert.True(voided.IsSuccess, voided.Error);
            Assert.Equal("driver-sub", voided.Value!.VoidedBy);
        });
        Assert.Equal((CateringJobStatuses.OutForDelivery, 1), await JobAsync(job));
        Assert.Empty(await PendingCompletionsAsync(business, job));

        Guid second = default;
        await InBusinessAsync(business, clock, async sp =>
            second = (await sp.GetRequiredService<CateringProductionRepository>().RecordProofAsync(job, new("Suite 400", null))).Value!.Id);
        var step = Assert.Single(await PendingCompletionsAsync(business, job));
        clock.Now = new DateTimeOffset(step, TimeSpan.Zero);
        await RunStepAsync(business, job, clock);
        Assert.Equal((CateringJobStatuses.Completed, 1), await JobAsync(job));

        await InBusinessAsync(business, clock, async sp =>
            Assert.Equal("A completed job's proof cannot be voided.",
                (await sp.GetRequiredService<CateringProductionRepository>().VoidProofAsync(second, new("Late", "driver-sub"))).Error));
    }
}
