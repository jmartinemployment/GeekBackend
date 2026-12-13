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
/// Sprint 7 against a real Postgres, as geek_catering_app inside the business: a Send stores the quote's follow-up as one pending
/// scheduled step at the start of its day, and Mark lost removes it; tasks, people and a quote's activity are written under row-level
/// security and another business cannot see them. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringQuotePipelineIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'F', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "q-" + id.ToString("N")[..12]);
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

    /// <summary>A quote for 40 guests, picked up, for a customer that exists in Geek-Accounting.</summary>
    private static Task<Guid> QuoteAsync(Guid business) =>
        InBusinessAsync(business, async (db, store) =>
        {
            var location = new CateringLocationRow
            {
                Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow, LoadingBufferMinutes = 15,
                ServeMinutes = "{\"pickup\": 30}",
            };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var item = new CateringItemRow
            {
                Id = Guid.NewGuid(), LocationId = location.Id, Name = "Lomo tray", PricingMode = CateringPricingModes.Fixed, UnitPriceCents = 85_00,
                CreatedAt = DateTime.UtcNow,
            };
            db.Items.Add(item);
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow.Date.AddDays(30).AddHours(17);
            var quote = await store.CreateQuoteAsync(new CateringEventCommand(location.Id, null, "Dana Ruiz", "dana@example.com", null, null, null,
                CateringServiceStyles.Pickup, 40, "Counter", null, at.AddMinutes(-30), at.AddMinutes(-15), at, at.AddMinutes(30), [new(item.Id, 4)], null));
            Assert.True(quote.IsSuccess, quote.Error);
            var booking = await db.Bookings.FirstAsync(x => x.Id == quote.Value!.BookingId);
            booking.AccountGoCustomerId = "cust_dana";
            await db.SaveChangesAsync();
            return quote.Value!.Id;
        });

    private static async Task<List<(string Status, DateTime RunAt)>> FollowUpStepsAsync(Guid business, Guid lead)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT status, run_at FROM geek_catering.scheduled_jobs WHERE business_id = @b AND kind = @k AND dedupe_key = @d", conn);
        cmd.Parameters.AddWithValue("b", business);
        cmd.Parameters.AddWithValue("k", CateringTodayRefresh.FollowUpKind);
        cmd.Parameters.AddWithValue("d", CateringTodayRefresh.FollowUpKey(lead));
        await using var reader = await cmd.ExecuteReaderAsync();
        var steps = new List<(string, DateTime)>();
        while (await reader.ReadAsync()) steps.Add((reader.GetString(0), reader.GetDateTime(1)));
        return steps;
    }

    [Fact]
    public async Task A_send_schedules_the_follow_up_at_the_start_of_its_day_and_mark_lost_removes_it()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var lead = await QuoteAsync(business);
        var followUp = await InBusinessAsync(business, async (_, store) =>
        {
            var link = await store.SendProposalLinkAsync(lead);
            Assert.True(link.IsSuccess, link.Error);
            return (await store.GetQuoteAsync(lead)).Value!.Pipeline!.FollowUpOn!.Value;
        });

        var step = Assert.Single(await FollowUpStepsAsync(business, lead));
        Assert.Equal("pending", step.Status);
        var zone = CateringTime.Zone("America/New_York");
        Assert.Equal(CateringTime.LocalDay(followUp, zone).StartUtc, DateTime.SpecifyKind(step.RunAt, DateTimeKind.Utc));

        var lost = await InBusinessAsync(business, (_, store) =>
            store.MarkQuoteLostAsync(lead, new CateringMarkLostCommand("Price", null), new CateringActor("user-ana", "Ana")));
        Assert.True(lost.IsSuccess, lost.Error);
        Assert.DoesNotContain(await FollowUpStepsAsync(business, lead), s => s.Status == "pending");
    }

    [Fact]
    public async Task Tasks_people_and_activity_belong_to_their_business_only()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var other = await BusinessAsync();
        var lead = await QuoteAsync(business);
        var today = CateringTime.LocalDate(DateTime.UtcNow, CateringTime.Zone("America/New_York"));
        await InBusinessAsync(business, async (_, store) =>
        {
            Assert.True((await store.SeePersonAsync(new CateringPersonCommand("user-ana", "Ana", "ana@example.com"))).IsSuccess);
            var task = await store.AddTaskAsync(new CateringAddTaskCommand(CateringTaskSubjects.Quote, lead.ToString(), "Call Dana", today, null, "user-ana", "Ana"));
            Assert.True(task.IsSuccess, task.Error);
            var logged = await store.LogQuoteActivityAsync(lead, new CateringQuoteActivityCommand(CateringQuoteActivityKinds.Call, "Left a voicemail.", "user-ana", "Ana"));
            Assert.True(logged.IsSuccess, logged.Error);
            return true;
        });

        var mine = await InBusinessAsync(business, async (_, store) => (await store.MyTasksAsync("user-ana", today)).Value!.Count);
        Assert.Equal(1, mine);
        var seen = await InBusinessAsync(other, async (db, store) => (
            await db.Tasks.CountAsync(), await db.People.CountAsync(), await db.LeadActivities.CountAsync(),
            (await store.MyTasksAsync("user-ana", today)).Value!.Count, (await store.ListPeopleAsync()).Value!.Count));
        Assert.Equal((0, 0, 0, 0, 0), seen);
    }
}
