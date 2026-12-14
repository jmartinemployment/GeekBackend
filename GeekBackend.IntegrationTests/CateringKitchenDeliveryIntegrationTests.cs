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
/// Sprint 9 against a real Postgres, as geek_catering_app inside the business: a prep check and a print are stored under row-level
/// security and another business cannot see them; a driver's stop runs On my way and Arrived, and the proof keeps its photo, its
/// temperatures and the time it happened. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringKitchenDeliveryIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'K', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "k-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<T> InBusinessAsync<T>(Guid business, Func<CateringDbContext, CateringProductionRepository, Task<T>> work)
    {
        var services = new ServiceCollection();
        services.AddSingleton(TimeProvider.System);
        services.AddScoped(_ => CateringTenant.For(business));
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<ICateringScheduler, CateringScheduler>();
        services.AddScoped<CateringProductionRepository>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await db.UseBusinessAsync(business, default);
        var result = await work(db, scope.ServiceProvider.GetRequiredService<CateringProductionRepository>());
        await transaction.CommitAsync();
        return result;
    }

    private static Task<(Guid Job, Guid Item)> JobAsync(Guid business, string status) =>
        InBusinessAsync(business, async (db, _) =>
        {
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            // The model names no relationship, so the location is saved before the rows that point at it.
            await db.SaveChangesAsync();
            var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Causa tray", PricingMode = "fixed", UnitPriceCents = 6000, CreatedAt = DateTime.UtcNow };
            db.Items.Add(item);
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow.AddHours(3);
            var job = new CateringFulfillmentRow
            {
                Id = Guid.NewGuid(), LocationId = location.Id, Channel = CateringChannels.Phone, ServiceStyle = CateringServiceStyles.DropOff, GuestCount = 20,
                Venue = "1200 Brickell Ave", KitchenReadyAt = at.AddHours(-1), DriverPickupAt = at.AddMinutes(-30), DeliverByAt = at, ServeEndAt = at.AddHours(2),
                Status = status, Revision = 1, CreatedAt = DateTime.UtcNow,
            };
            db.Fulfillments.Add(job);
            await db.SaveChangesAsync();
            db.FulfillmentLines.Add(new CateringFulfillmentLineRow
            {
                Id = Guid.NewGuid(), FulfillmentId = job.Id, CateringItemId = item.Id, Name = item.Name, PricingMode = "fixed", Quantity = 4, UnitPriceCents = 6000,
            });
            await db.SaveChangesAsync();
            return (job.Id, item.Id);
        });

    [Fact]
    public async Task Checks_and_prints_belong_to_their_business_only()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var other = await BusinessAsync();
        var (job, item) = await JobAsync(business, CateringJobStatuses.Confirmed);
        await InBusinessAsync(business, async (_, store) =>
        {
            var checkedOff = await store.CheckPrepAsync(job, new CheckCateringPrepCommand(CateringPrepChecks.KeyOf(item, null), true, "user-ana"));
            Assert.True(checkedOff.IsSuccess, checkedOff.Error);
            Assert.Equal(CateringPrepChecks.Checked, Assert.Single(checkedOff.Value!).State);
            Assert.Equal(1, (await store.RecordPrintsAsync(new RecordCateringPrintsCommand(CateringDocumentKinds.BeoKitchen, [new CateringPrintedPaper(job, 1)], "user-ana"))).Value);
            return true;
        });
        var seen = await InBusinessAsync(other, async (db, _) => (await db.PrepChecks.CountAsync(), await db.PaperPrints.CountAsync()));
        Assert.Equal((0, 0), seen);
    }

    [Fact]
    public async Task A_stop_records_its_times_and_a_proof_with_a_photo_and_temperatures_at_the_time_it_happened()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (job, _) = await JobAsync(business, CateringJobStatuses.OutForDelivery);
        var left = DateTime.UtcNow.AddMinutes(-30);
        var photo = $"{business:N}/proof/{Guid.NewGuid():N}.jpg";
        var proof = await InBusinessAsync(business, async (_, store) =>
        {
            Assert.True((await store.StopStepAsync(job, new CateringStopStepCommand(CateringStopSteps.OnMyWay, left))).IsSuccess);
            Assert.True((await store.StopStepAsync(job, new CateringStopStepCommand(CateringStopSteps.Arrived, left.AddMinutes(15)))).IsSuccess);
            return await store.RecordProofAsync(job, new RecordCateringProofCommand("Dana", null, left.AddMinutes(20), photo, null, 39.5m, 140m, null, "user-luis"));
        });
        Assert.True(proof.IsSuccess, proof.Error);
        Assert.Equal(left.AddMinutes(20).Ticks / TimeSpan.TicksPerMillisecond, proof.Value!.DeliveredAt.Ticks / TimeSpan.TicksPerMillisecond);
        var stored = await InBusinessAsync(business, async (db, _) =>
        {
            var row = await db.DeliveryProofs.AsNoTracking().SingleAsync(x => x.FulfillmentId == job);
            var fulfillment = await db.Fulfillments.AsNoTracking().SingleAsync(x => x.Id == job);
            return (row.PhotoKey, row.ColdTempF, row.RecordedBy, fulfillment.Status, fulfillment.OnMyWayAt.HasValue, fulfillment.ArrivedAt.HasValue);
        });
        Assert.Equal((photo, (decimal?)39.5m, "user-luis", CateringJobStatuses.Delivered, true, true), stored);
    }
}
