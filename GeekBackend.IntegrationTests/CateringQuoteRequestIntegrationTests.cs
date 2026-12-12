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
/// Sprint 1.5 against a real Postgres, as geek_catering_app inside the business: a short quote request stores the guest's answers on
/// the lead and an empty draft (0158 lets its style, guests, clocks and venue be null), and sending it is refused with what is missing.
/// Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringQuoteRequestIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'Q', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "q-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task InBusinessAsync(Guid business, Func<CateringDbContext, CateringJobRepository, Task> work)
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
        await work(db, scope.ServiceProvider.GetRequiredService<CateringJobRepository>());
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task A_short_request_is_a_lead_with_an_empty_draft_that_cannot_be_sent_yet()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var location = Guid.NewGuid();
        await InBusinessAsync(business, async (db, _) =>
        {
            db.Locations.Add(new CateringLocationRow { Id = location, Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        });

        Guid lead = default;
        await InBusinessAsync(business, async (_, store) =>
        {
            var saved = await store.RequestQuoteAsync(new(location, "Ana Ruiz", "ana@example.com", null, "Acme",
                new DateOnly(2027, 3, 4), 60, "not_sure", "$3,000", "Retirement lunch."));
            Assert.True(saved.IsSuccess, saved.Error);
            lead = saved.Value!.Id;
        });

        await InBusinessAsync(business, async (_, store) =>
        {
            var quote = (await store.GetQuoteAsync(lead)).Value!;
            Assert.Equal("not_sure", quote.Request!.ServiceStyle);
            Assert.Equal(60, quote.Request.ApproximateGuests);
            Assert.Null(quote.Current.ServiceStyle);
            Assert.Null(quote.Current.DeliverByAt);
            Assert.StartsWith("Before sending, add: guest count", (await store.SendProposalLinkAsync(lead)).Error, StringComparison.Ordinal);
            Assert.Empty((await store.ListJobsAsync(null, null)).Value!);
        });
    }
}
