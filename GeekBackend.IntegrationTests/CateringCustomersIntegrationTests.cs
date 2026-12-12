extern alias GeekRepo;

using System.Data;
using System.Text.Json;
using GeekApplication.Models.Catering;
using GeekRepo::GeekRepository.Data;
using GeekRepo::GeekRepository.Infrastructure.Catering;
using GeekRepo::GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// Track P2.3 against a real Postgres, as geek_catering_app inside the business: a customer GeekAPI just saved shows at once, the next
/// Geek-Accounting event still wins, and customers are found by their own or a contact's name, email or phone. Runs only with
/// TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringCustomersIntegrationTests
{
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

    private static async Task<T> InBusinessAsync<T>(Guid business, Func<CateringBooksEventRepository, CateringLedgerRepository, Task<T>> work)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => CateringTenant.For(business));
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<CateringBooksEventRepository>();
        services.AddScoped(sp => new CateringLedgerRepository(sp.GetRequiredService<CateringDbContext>(), TimeProvider.System));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await db.UseBusinessAsync(business, default);
        var result = await work(scope.ServiceProvider.GetRequiredService<CateringBooksEventRepository>(), scope.ServiceProvider.GetRequiredService<CateringLedgerRepository>());
        await transaction.CommitAsync();
        return result;
    }

    private static readonly SeedBooksCustomerCommand Acme = new("cus_1", "Acme Corp", "ap@acme.test", null,
        [new CateringCustomerContact("cont_1", "Ana Ruiz", "ana@acme.test", "305-555-0100", true, true)]);

    [Fact]
    public async Task A_saved_customer_shows_at_once_and_the_next_event_still_wins()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();

        await InBusinessAsync(business, (copy, _) => copy.SeedCustomerAsync(Acme));
        var seeded = await InBusinessAsync(business, (_, ledger) => ledger.GetCustomerAsync("cus_1"));
        Assert.Equal("Acme Corp", seeded.Value!.Name);
        Assert.Equal("305-555-0100", Assert.Single(seeded.Value.Contacts).Phone);

        await InBusinessAsync(business, (copy, _) => copy.ApplyAsync(new CateringBooksEvent("evt_1", 7, "contact.changed",
            JsonSerializer.SerializeToElement(new { contactId = "cont_1", customerId = "cus_1", name = "Ana Ruiz", phone = "305-555-0199", isPrimary = true }))));
        var changed = await InBusinessAsync(business, (_, ledger) => ledger.GetCustomerAsync("cus_1"));
        Assert.Equal("305-555-0199", Assert.Single(changed.Value!.Contacts).Phone);

        // An edit made in catering shows until Geek-Accounting's own event for it arrives; an older event never undoes it.
        await InBusinessAsync(business, (copy, _) => copy.SeedCustomerAsync(Acme with { Name = "Acme Corporation" }));
        await InBusinessAsync(business, (copy, _) => copy.ApplyAsync(new CateringBooksEvent("evt_0", 0, "customer.changed",
            JsonSerializer.SerializeToElement(new { customerId = "cus_1", name = "Acme" }))));
        Assert.Equal("Acme Corporation", (await InBusinessAsync(business, (_, ledger) => ledger.GetCustomerAsync("cus_1"))).Value!.Name);
    }

    [Fact]
    public async Task Customers_are_found_by_their_own_or_a_contacts_name_email_or_phone()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        await InBusinessAsync(business, (copy, _) => copy.SeedCustomerAsync(Acme));
        await InBusinessAsync(business, (copy, _) => copy.SeedCustomerAsync(new SeedBooksCustomerCommand("cus_2", "Brickell Bank", null, "786-555-0111", [])));

        foreach (var (search, expected) in new[] { ("acme", "cus_1"), ("ana@", "cus_1"), ("0100", "cus_1"), ("brickell", "cus_2"), ("786", "cus_2") })
        {
            var found = await InBusinessAsync(business, (_, ledger) => ledger.ListCustomersAsync(search));
            Assert.Equal([expected], found.Value!.Select(c => c.Id));
        }
        Assert.Equal(2, (await InBusinessAsync(business, (_, ledger) => ledger.ListCustomersAsync(null))).Value!.Count);
        Assert.Empty((await InBusinessAsync(business, (_, ledger) => ledger.ListCustomersAsync("100%"))).Value!);
    }

    [Fact]
    public async Task One_person_on_two_customers_shows_on_both_and_leaving_one_keeps_the_other()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        await InBusinessAsync(business, (copy, _) => copy.SeedCustomerAsync(Acme));
        await InBusinessAsync(business, (copy, _) => copy.SeedCustomerAsync(new SeedBooksCustomerCommand("cus_2", "Beta Bank", null, null, [])));

        await InBusinessAsync(business, (copy, _) => copy.ApplyAsync(new CateringBooksEvent("evt_b1", 8, "contact.changed",
            JsonSerializer.SerializeToElement(new { contactId = "cont_1", customerId = "cus_2", name = "Ana Ruiz", phone = "305-555-0100", role = "Board member" }))));
        var beta = (await InBusinessAsync(business, (_, ledger) => ledger.GetCustomerAsync("cus_2"))).Value!;
        Assert.Equal("Board member", Assert.Single(beta.Contacts).Role);
        Assert.Single((await InBusinessAsync(business, (_, ledger) => ledger.GetCustomerAsync("cus_1"))).Value!.Contacts);

        await InBusinessAsync(business, (copy, _) => copy.ApplyAsync(new CateringBooksEvent("evt_b2", 9, "contact.changed",
            JsonSerializer.SerializeToElement(new { contactId = "cont_1", customerId = "cus_2", name = "Ana Ruiz", deleted = true }))));
        Assert.Empty((await InBusinessAsync(business, (_, ledger) => ledger.GetCustomerAsync("cus_2"))).Value!.Contacts);
        Assert.Single((await InBusinessAsync(business, (_, ledger) => ledger.GetCustomerAsync("cus_1"))).Value!.Contacts);
    }
}
