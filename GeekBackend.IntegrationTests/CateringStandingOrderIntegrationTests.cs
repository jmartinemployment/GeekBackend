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
/// Sprint 10 against a real Postgres, as geek_catering_app inside the business: saving a standing order stores one pending generation
/// step at the start of the local day N days before its next occurrence, pausing it removes the step, and another business cannot see
/// the standing order. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringStandingOrderIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'F', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "s-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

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

    private static async Task<List<(string Status, DateTime RunAt)>> StepsAsync(Guid business, Guid standing)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT status, run_at FROM geek_catering.scheduled_jobs WHERE business_id = @b AND kind = @k AND dedupe_key = @d", conn);
        cmd.Parameters.AddWithValue("b", business);
        cmd.Parameters.AddWithValue("k", CateringStanding.JobKind);
        cmd.Parameters.AddWithValue("d", CateringStanding.DedupeKey(standing));
        await using var reader = await cmd.ExecuteReaderAsync();
        var steps = new List<(string, DateTime)>();
        while (await reader.ReadAsync()) steps.Add((reader.GetString(0), reader.GetDateTime(1)));
        return steps;
    }

    [Fact]
    public async Task Saving_a_standing_order_schedules_its_next_generation_and_pausing_removes_it()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var other = await BusinessAsync();
        var zone = CateringTime.Zone("America/New_York");
        var today = CateringTime.LocalDate(DateTime.UtcNow, zone);
        var saved = await InBusinessAsync(business, async (db, store) =>
        {
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Lomo tray", PricingMode = "fixed", UnitPriceCents = 9000, CreatedAt = DateTime.UtcNow };
            db.Items.Add(item);
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow.Date.AddDays(-2).AddHours(16);
            var job = await store.CreatePhoneJobAsync(new CateringEventCommand(location.Id, null, null, null, null, null, null, CateringServiceStyles.DropOff, 20,
                "1200 Brickell Ave", null, at.AddHours(-1), at.AddMinutes(-30), at, at.AddHours(2), [new CateringLineInput(item.Id, 3)], null, "cus_acme",
                OverrideReason: "Earlier order"));
            Assert.True(job.IsSuccess, job.Error);
            var standing = await store.SaveStandingOrderAsync(null,
                new SaveCateringStandingOrderCommand(job.Value!.Id, "Tuesday lunch", ["Tuesday"], "11:30", 7, today, null), "user-ana");
            Assert.True(standing.IsSuccess, standing.Error);
            return standing.Value!;
        });

        var step = Assert.Single(await StepsAsync(business, saved.Id));
        Assert.Equal("pending", step.Status);
        var expected = CateringStanding.GenerateAt(saved.NextOn!.Value, 7, zone, DateTime.UtcNow);
        Assert.True(Math.Abs((DateTime.SpecifyKind(step.RunAt, DateTimeKind.Utc) - expected).TotalMinutes) < 5);

        await InBusinessAsync(business, async (_, store) =>
        {
            var paused = await store.SaveStandingOrderAsync(saved.Id,
                new SaveCateringStandingOrderCommand(null, "Tuesday lunch", ["Tuesday"], "11:30", 7, today, null, Active: false), "user-ana");
            Assert.True(paused.IsSuccess, paused.Error);
            return true;
        });
        Assert.DoesNotContain(await StepsAsync(business, saved.Id), s => s.Status == "pending");
        Assert.Equal(0, await InBusinessAsync(other, async (db, _) => await db.StandingOrders.CountAsync()));
    }
}
