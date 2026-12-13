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
/// Sprint 6 against a real Postgres, as geek_catering_app inside the business: two clicks on Accept at once make one acceptance and one
/// job; the acceptance, the offer and a change request are written under row-level security and another business cannot see them; a
/// paid deposit confirms the booking once even when the capture and its event arrive together. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringProposalPageIntegrationTests
{
    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug, proposal_terms) VALUES (@id, 'F', @slug, 'Deposit 25%.')", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "f-" + id.ToString("N")[..12]);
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

    /// <summary>A sent quote for 40 guests, picked up, with a 25% deposit rule; the customer exists in Geek-Accounting.</summary>
    private static Task<(Guid Quote, string Token)> SentAsync(Guid business) =>
        InBusinessAsync(business, async (db, store) =>
        {
            var location = new CateringLocationRow
            {
                Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", CreatedAt = DateTime.UtcNow, LoadingBufferMinutes = 15,
                ServeMinutes = "{\"pickup\": 30}", DepositRules = CateringDepositRule.ToJson([new CateringDepositRule(null, null, 250_000, 3)]),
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
            var link = await store.SendProposalLinkAsync(quote.Value!.Id);
            Assert.True(link.IsSuccess, link.Error);
            return (quote.Value.Id, link.Value!.Token);
        });

    private static CateringProposalAcceptCommand Accept(string token, CateringProposalPageView page) =>
        new(token, page.BookingVersion, page.Options[0].Proposal.ProposalVersionId, "Dana Ruiz", true, page.Options[0].Proposal.VersionNumber,
            null, null, "203.0.113.9", "integration");

    [Fact]
    public async Task Two_clicks_on_Accept_at_once_make_one_acceptance_and_one_job()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (quote, token) = await SentAsync(business);
        var page = await InBusinessAsync(business, async (_, store) => (await store.OpenProposalAsync(token)).Value!);
        Assert.Equal(CateringProposalLinkStates.Open, page.State);

        var racers = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            InBusinessAsync(business, (_, store) => store.AcceptProposalAsync(Accept(token, page)))));

        var won = Assert.Single(racers, r => r.IsSuccess);
        var lost = Assert.Single(racers, r => !r.IsSuccess);
        Assert.Equal("This proposal has already been accepted.", lost.Error);
        Assert.Equal(CateringJobStatuses.Draft, won.Accepted!.Job.Status);
        Assert.Equal((int)Math.Round(4 * 85_00 * 0.25m), won.Accepted.Acceptance.DepositCents);

        var counts = await InBusinessAsync(business, async (db, store) =>
        {
            var facts = (await store.GetQuoteAsync(quote)).Value!.Proposal!;
            return (await db.ProposalAcceptances.CountAsync(), await db.Fulfillments.CountAsync(), facts.Acceptance!.SignerName, facts.Link!.State);
        });
        Assert.Equal((1, 1, "Dana Ruiz", CateringProposalLinkStates.Accepted), counts);
    }

    [Fact]
    public async Task Acceptances_offers_and_change_requests_belong_to_their_business_only()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var other = await BusinessAsync();
        var (_, token) = await SentAsync(business);
        var change = await InBusinessAsync(business, (_, store) =>
            store.RequestProposalChangeAsync(new CateringChangeRequestCommand(token, null, "Dana Ruiz", "dana@example.com", "Can we add a vegan tray?")));
        Assert.True(change.IsSuccess, change.Error);
        var page = await InBusinessAsync(business, async (_, store) => (await store.OpenProposalAsync(token)).Value!);
        Assert.True((await InBusinessAsync(business, (_, store) => store.AcceptProposalAsync(Accept(token, page)))).IsSuccess);

        var seen = await InBusinessAsync(other, async (db, store) => (
            await db.ProposalOffers.CountAsync(), await db.ProposalAcceptances.CountAsync(), await db.ProposalChangeRequests.CountAsync(),
            (await store.OpenProposalAsync(token)).IsSuccess));
        Assert.Equal((0, 0, 0, false), seen);
    }

    [Fact]
    public async Task A_deposit_paid_twice_at_once_confirms_the_booking_once()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await CateringTestSchema.ApplyAsync();
        var business = await BusinessAsync();
        var (_, token) = await SentAsync(business);
        var page = await InBusinessAsync(business, async (_, store) => (await store.OpenProposalAsync(token)).Value!);
        var job = (await InBusinessAsync(business, (_, store) => store.AcceptProposalAsync(Accept(token, page)))).Accepted!.Job;

        var settled = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            InBusinessAsync(business, (_, store) => store.SettleProposalDepositAsync(job.Id, paid: true))));

        Assert.All(settled, s => Assert.True(s.IsSuccess, s.Error));
        Assert.Single(settled, s => s.Value!.Confirmed);
        var status = await InBusinessAsync(business, async (db, _) =>
            (await db.Fulfillments.FirstAsync(x => x.Id == job.Id)).Status + "/" + (await db.ProposalVersions.SingleAsync(x => x.Status != CateringProposalStatuses.Superseded)).Status);
        Assert.Equal($"{CateringJobStatuses.Confirmed}/{CateringProposalStatuses.Confirmed}", status);
    }
}
