using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// Sprint 1.6: a proposal link shows line totals, delivery, tax, total and per-guest price, from the fee, tax rate and terms frozen on
/// the version at Send. A settings change afterwards changes nothing already sent.
/// </summary>
public class CateringProposalMoneyTests
{
    private static readonly CateringLine Tray = new(Guid.NewGuid(), Guid.NewGuid(), "Lomo Saltado tray", "fixed", null, 4, 8500, TaxId: "tax_fl", TaxRate: 7m);

    [Fact]
    public void Money_is_food_plus_delivery_plus_tax_on_the_food_and_divided_per_guest()
    {
        var money = CateringProposalMoney.Of([Tray], 2500, null, 40);
        Assert.Equal(34000, money.SubtotalCents);
        Assert.Equal(2380, money.TaxCents);
        Assert.Equal(38880, money.TotalCents);
        Assert.Equal(972, money.PerGuestCents);
        Assert.Equal(0, CateringProposalMoney.Of([Tray with { TaxId = null, TaxRate = 0 }], 0, null, 40).TaxCents);
    }

    private sealed record World(CateringDbContext Db, CateringJobRepository Jobs, CateringBusinessRepository Businesses, Guid Business, Guid Location, Guid Zone, Guid Item);

    private static World Seeded()
    {
        var business = Guid.NewGuid();
        var tenant = CateringTenant.For(business);
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Sabor", Slug = "sabor", ProposalTerms = "Deposit 50%." });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York", TaxRatePpm = 70000 };
        var zone = new CateringDeliveryZoneRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Brickell", FeeCents = 2500 };
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Lomo Saltado tray", PricingMode = "fixed", UnitPriceCents = 8500, LeadTimeMinutes = 0 };
        db.Locations.Add(location);
        db.DeliveryZones.Add(zone);
        db.Items.Add(item);
        // Sprint 4.2: the business's Geek-Accounting tax, mapped as the default.
        db.BooksTaxes.Add(new CateringBooksTaxRow { TaxId = "tax_fl", Name = "Florida sales tax", Rate = 7m });
        db.TaxCategories.Add(new CateringTaxCategoryRow { Category = CateringTaxResolver.Default, AccountGoTaxId = "tax_fl" });
        db.SaveChanges();
        return new(db, new CateringJobRepository(db), new CateringBusinessRepository(db, tenant), business, location.Id, zone.Id, item.Id);
    }

    private static CateringEventCommand Quote(World w)
    {
        var at = new DateTime(2027, 3, 4, 17, 0, 0, DateTimeKind.Utc);
        return new(w.Location, null, "Ana", "ana@example.com", null, null, null, "drop_off", 40, "1200 Brickell Ave", null,
            at.AddMinutes(-45), at.AddMinutes(-30), at, at.AddMinutes(90), [new(w.Item, 4)], w.Zone);
    }

    [Fact]
    public async Task Send_freezes_fee_tax_rate_and_terms_and_later_settings_change_nothing_sent()
    {
        var w = Seeded();
        var quote = (await w.Jobs.CreateQuoteAsync(Quote(w))).Value!;
        Assert.Null(quote.Current.SentAt);
        Assert.Equal(w.Zone, quote.Current.DeliveryZoneId);

        var link = await w.Jobs.SendProposalLinkAsync(quote.Id);
        Assert.True(link.IsSuccess, link.Error);
        w.Db.ChangeTracker.Clear();

        // The caterer changes everything after sending.
        await w.Businesses.UpdateSettingsAsync(w.Business, new(null, null, "New terms."));
        var zone = await w.Db.DeliveryZones.FirstAsync(x => x.Id == w.Zone);
        zone.FeeCents = 9900;
        var location = await w.Db.Locations.FirstAsync(x => x.Id == w.Location);
        location.TaxRatePpm = 100000;
        var tax = await w.Db.BooksTaxes.FirstAsync(x => x.TaxId == "tax_fl");
        tax.Rate = 10m;
        await w.Db.SaveChangesAsync();

        var opened = (await w.Jobs.OpenProposalAsync(link.Value!.Token)).Value!.Options[0].Proposal;
        Assert.Equal("Deposit 50%.", opened.Terms);
        Assert.Equal(new CateringProposalMoney(34000, 2500, null, 2380, 38880, 972), opened.Money);

        // Sending the same version again keeps what was frozen.
        var again = await w.Jobs.SendProposalLinkAsync(quote.Id);
        var reopened = (await w.Jobs.OpenProposalAsync(again.Value!.Token)).Value!.Options[0].Proposal;
        Assert.Equal(2500, reopened.Money!.DeliveryFeeCents);
        Assert.Equal("Deposit 50%.", reopened.Terms);
    }

    [Fact]
    public async Task A_business_sets_its_name_logo_and_terms_and_only_its_own_logo()
    {
        var w = Seeded();
        var saved = await w.Businesses.UpdateSettingsAsync(w.Business, new(" Sabor Catering ", $"{w.Business:N}/logo/a.png", "Terms."));
        Assert.True(saved.IsSuccess, saved.Error);
        Assert.Equal("Sabor Catering", saved.Value!.Name);
        Assert.Contains("\"displayName\":\"Sabor Catering\"", saved.Value.Brand, StringComparison.Ordinal);
        Assert.Equal($"{w.Business:N}/logo/a.png", saved.Value.LogoKey);

        Assert.Equal(CateringFailureCodes.InvalidRequest, (await w.Businesses.UpdateSettingsAsync(w.Business, new(null, $"{Guid.NewGuid():N}/logo/b.png", null))).ErrorCode);
        Assert.Equal(CateringFailureCodes.InvalidRequest, (await w.Businesses.UpdateSettingsAsync(w.Business, new(null, $"{w.Business:N}/proof/c.jpg", null))).ErrorCode);
        Assert.Equal(CateringFailureCodes.InvalidRequest, (await w.Businesses.UpdateSettingsAsync(w.Business, new(" ", null, null))).ErrorCode);

        var cleared = await w.Businesses.UpdateSettingsAsync(w.Business, new(null, "", ""));
        Assert.Null(cleared.Value!.LogoKey);
        Assert.Null(cleared.Value.ProposalTerms);
        Assert.Equal("Sabor Catering", cleared.Value.Name);
    }
}
