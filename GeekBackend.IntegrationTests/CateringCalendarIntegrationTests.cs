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
/// Sprint 8 against a real Postgres, as geek_catering_app inside the business: a party room held by one job warns, naming that job, when
/// another job at the same time asks for it; the reason to continue is kept with the revision; the calendar reads both jobs; rooms and
/// a business's pack defaults belong to that business only. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringCalendarIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'F', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "r-" + id.ToString("N")[..12]);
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

    private static Task<(Guid Location, Guid First, Guid Second)> PartyRoomJobsAsync(Guid business) =>
        InBusinessAsync(business, async (db, _) =>
        {
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var at = new DateTime(2026, 12, 18, 23, 0, 0, DateTimeKind.Utc);
            Guid Add(string venue, DateTime deliverBy)
            {
                var row = new CateringFulfillmentRow
                {
                    Id = Guid.NewGuid(), LocationId = location.Id, Channel = CateringChannels.Phone, ServiceStyle = CateringServiceStyles.PartyRoom,
                    GuestCount = 30, Venue = venue, KitchenReadyAt = deliverBy.AddHours(-1), DriverPickupAt = deliverBy.AddMinutes(-30),
                    DeliverByAt = deliverBy, ServeEndAt = deliverBy.AddHours(3), Status = CateringJobStatuses.Confirmed, Revision = 1, CreatedAt = DateTime.UtcNow,
                };
                db.Fulfillments.Add(row);
                return row.Id;
            }
            var first = Add("Rivera birthday", at);
            var second = Add("Acme holiday lunch", at.AddHours(1));
            await db.SaveChangesAsync();
            return (location.Id, first, second);
        });

    [Fact]
    public async Task A_second_job_in_the_same_room_at_the_same_time_needs_a_reason_that_names_the_first()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (location, first, second) = await PartyRoomJobsAsync(business);
        var patio = await InBusinessAsync(business, async (_, store) => (await store.SaveRoomAsync(null, new SaveCateringRoomCommand(location, "Patio", 40))).Value!);

        var held = await InBusinessAsync(business, async (_, store) =>
            await store.SetJobRoomAsync(first, (await store.GetJobAsync(first)).Value!.Version, new SetCateringJobRoomCommand(patio.Id)));
        Assert.True(held.IsSuccess, held.Error);

        var refused = await InBusinessAsync(business, async (_, store) =>
            await store.SetJobRoomAsync(second, (await store.GetJobAsync(second)).Value!.Version, new SetCateringJobRoomCommand(patio.Id)));
        Assert.False(refused.IsSuccess);
        Assert.Contains("Patio is taken by Rivera birthday, Fri Dec 18 6:00 pm to 9:00 pm.", refused.Error, StringComparison.Ordinal);

        var continued = await InBusinessAsync(business, async (_, store) =>
            await store.SetJobRoomAsync(second, (await store.GetJobAsync(second)).Value!.Version, new SetCateringJobRoomCommand(patio.Id, "They share the patio")));
        Assert.True(continued.IsSuccess, continued.Error);
        Assert.Equal(2, continued.Job!.Revision);

        var calendar = await InBusinessAsync(business, async (_, store) =>
            (await store.CalendarAsync(location, new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20))).Value!);
        Assert.Equal(2, calendar.Jobs.Count(j => j.RoomName == "Patio"));
        Assert.Equal(2, calendar.Days.Single(d => d.Date == new DateOnly(2026, 12, 18)).Jobs);
    }

    [Fact]
    public async Task Rooms_and_pack_defaults_belong_to_their_business_only()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var other = await BusinessAsync();
        var (location, _, _) = await PartyRoomJobsAsync(business);
        await InBusinessAsync(business, async (_, store) =>
        {
            Assert.True((await store.SaveRoomAsync(null, new SaveCateringRoomCommand(location, "Garden", 80))).IsSuccess);
            var saved = await store.UpdatePackDefaultsAsync(new CateringPackDefaults(new Dictionary<string, IReadOnlyList<CateringPackDefault>>
            {
                [CateringServiceStyles.Buffet] = [new CateringPackDefault("Chafing dish", 1, 20)],
            }));
            Assert.True(saved.IsSuccess, saved.Error);
            return true;
        });
        var mine = await InBusinessAsync(business, async (_, store) => (await store.PackDefaultsAsync()).Value!.Styles[CateringServiceStyles.Buffet].Count);
        Assert.Equal(1, mine);
        var seen = await InBusinessAsync(other, async (db, store) => (await db.Rooms.CountAsync(), (await store.ListRoomsAsync(null)).Value!.Count,
            (await store.PackDefaultsAsync()).Value!.Styles[CateringServiceStyles.Buffet].Count));
        Assert.Equal((0, 0, CateringPackList.Default.Styles[CateringServiceStyles.Buffet].Count), seen);
    }
}
