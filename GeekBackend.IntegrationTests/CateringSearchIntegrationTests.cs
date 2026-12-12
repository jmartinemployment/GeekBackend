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

/// <summary>Sprint 2.1 against a real Postgres: a client's phone, typed any way, finds the customer, the contact and their jobs.</summary>
public sealed class CateringSearchIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'S', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "s-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<T> InBusinessAsync<T>(Guid business, Func<CateringDbContext, IServiceProvider, Task<T>> work)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => CateringTenant.For(business));
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<CateringBooksEventRepository>();
        services.AddScoped(sp => new CateringFrameRepository(sp.GetRequiredService<CateringDbContext>(), sp.GetRequiredService<ICateringTenant>(), TimeProvider.System));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await db.UseBusinessAsync(business, default);
        var result = await work(db, scope.ServiceProvider);
        await transaction.CommitAsync();
        return result;
    }

    [Fact]
    public async Task A_phone_number_typed_any_way_finds_the_customer_the_contact_and_their_jobs()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var job = Guid.NewGuid();
        await InBusinessAsync(business, async (db, sp) =>
        {
            await sp.GetRequiredService<CateringBooksEventRepository>().SeedCustomerAsync(new SeedBooksCustomerCommand("cus_acme", "Acme Corp", "ap@acme.test", null,
                [new CateringCustomerContact("cont_dana", "Dana Ruiz", "dana@acme.test", "305-555-0100", true, true)]));
            var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", CreatedAt = DateTime.UtcNow };
            db.Locations.Add(location);
            await db.SaveChangesAsync();
            var at = DateTime.UtcNow.AddDays(3);
            db.Fulfillments.Add(new CateringFulfillmentRow
            {
                Id = job, LocationId = location.Id, AccountGoCustomerId = "cus_acme", AccountGoContactId = "cont_dana", Channel = "phone",
                ServiceStyle = "drop_off", GuestCount = 40, Venue = "1200 Brickell Ave", KitchenReadyAt = at, DriverPickupAt = at,
                DeliverByAt = at, ServeEndAt = at, Status = "confirmed", Revision = 1, CreatedAt = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            return 0;
        });

        foreach (var typed in new[] { "3055550100", "(305) 555-0100", "555-0100" })
        {
            var found = (await InBusinessAsync(business, (_, sp) => sp.GetRequiredService<CateringFrameRepository>().SearchAsync(typed))).Value!;
            Assert.Equal(["cus_acme"], found.Accounts.Select(a => a.Id));
            Assert.Equal("Dana Ruiz · 305-555-0100", found.Accounts[0].Detail);
            Assert.Equal(["Dana Ruiz"], found.Contacts.Select(c => c.Title));
            Assert.Equal("Acme Corp · 305-555-0100", found.Contacts[0].Detail);
            Assert.Equal([job.ToString()], found.Jobs.Select(j => j.Id));
            Assert.Contains("40 guests", found.Jobs[0].Detail, StringComparison.Ordinal);
        }

        var byNumber = (await InBusinessAsync(business, (_, sp) => sp.GetRequiredService<CateringFrameRepository>().SearchAsync(job.ToString("N")[..8]))).Value!;
        Assert.Equal([job.ToString()], byNumber.Jobs.Select(j => j.Id));
        var nothing = (await InBusinessAsync(business, (_, sp) => sp.GetRequiredService<CateringFrameRepository>().SearchAsync("zzzz"))).Value!;
        Assert.Empty(nothing.Accounts.Concat(nothing.Contacts).Concat(nothing.Jobs).Concat(nothing.Quotes));
    }
}
