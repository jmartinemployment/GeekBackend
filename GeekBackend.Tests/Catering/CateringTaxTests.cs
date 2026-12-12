using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 4.2: tax from Geek-Accounting, by category, kept by the lines it was saved on.</summary>
public class CateringTaxTests
{
    private static readonly CateringBooksTax Old = new("tax_old", "Florida sales tax", 7m, true, null, new DateOnly(2027, 1, 1), "tax_new");
    private static readonly CateringBooksTax New = new("tax_new", "Florida sales tax", 7.5m, true, new DateOnly(2027, 1, 1));
    private static readonly CateringBooksTax Liquor = new("tax_liq", "Liquor tax", 9m, true);

    [Fact]
    public void A_category_maps_to_its_tax_and_falls_back_to_the_default_and_takes_the_tax_in_force_on_the_date()
    {
        var resolver = new CateringTaxResolver([Old, New, Liquor],
            new Dictionary<string, string?> { ["default"] = "tax_old", ["Bar"] = "tax_liq", ["delivery"] = null }, null);
        Assert.Equal(new CateringTaxRef("tax_old", 7m), resolver.ForFood("Hot trays", new DateOnly(2026, 12, 18)));
        Assert.Equal(new CateringTaxRef("tax_new", 7.5m), resolver.ForFood(null, new DateOnly(2027, 1, 5)));
        Assert.Equal(new CateringTaxRef("tax_old", 7m), resolver.At("tax_new", new DateOnly(2026, 12, 31)));
        Assert.Equal(new CateringTaxRef("tax_liq", 9m), resolver.ForFood("Bar", new DateOnly(2026, 12, 18)));
        var charges = resolver.ForCharges(new DateOnly(2026, 12, 18));
        Assert.Equal("tax_old", charges.ServiceCharge!.Id);
        Assert.Null(charges.Gratuity);
        Assert.Null(charges.Delivery);
    }

    [Fact]
    public async Task A_rate_change_on_jan_1_leaves_a_december_job_unchanged_and_a_january_job_takes_the_new_rate()
    {
        var tenant = new CateringTenant { BusinessId = Guid.NewGuid() };
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        var item = new CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Tray", PricingMode = "fixed", UnitPriceCents = 10_000 };
        db.AddRange(location, item);
        db.BooksTaxes.Add(new CateringBooksTaxRow { TaxId = "tax_old", Name = "Florida sales tax", Rate = 7m });
        db.TaxCategories.Add(new CateringTaxCategoryRow { Category = CateringTaxResolver.Default, AccountGoTaxId = "tax_old" });
        db.SaveChanges();
        var store = new CateringJobRepository(db);
        CateringEventCommand Order(DateTime at) => new(location.Id, null, "Ana", null, null, null, null, CateringServiceStyles.Pickup, 10, "Counter",
            null, at, at, at, at, [new CateringLineInput(item.Id, 1)], null, "cus_acme");

        var december = (await store.CreatePhoneJobAsync(Order(new DateTime(2026, 12, 18, 17, 0, 0, DateTimeKind.Utc)))).Value!;
        Assert.Equal(700, (await new CateringLedgerRepository(db, TimeProvider.System).JobMoneyAsync(december.Id)).Value!.TaxCents);

        // Geek-Accounting changes the rate from Jan 1: a new tax replaces the old one (P2.6), and the events update the copy.
        var old = await db.BooksTaxes.FirstAsync(x => x.TaxId == "tax_old");
        old.RetiredFrom = new DateOnly(2027, 1, 1);
        old.ReplacedByTaxId = "tax_new";
        db.BooksTaxes.Add(new CateringBooksTaxRow { TaxId = "tax_new", Name = "Florida sales tax", Rate = 7.5m, EffectiveFrom = new DateOnly(2027, 1, 1) });
        await db.SaveChangesAsync();

        var ledger = new CateringLedgerRepository(db, TimeProvider.System);
        Assert.Equal(700, (await ledger.JobMoneyAsync(december.Id)).Value!.TaxCents);
        var january = (await store.CreatePhoneJobAsync(Order(new DateTime(2027, 1, 8, 17, 0, 0, DateTimeKind.Utc)))).Value!;
        Assert.Equal(750, (await ledger.JobMoneyAsync(january.Id)).Value!.TaxCents);
        Assert.Equal("tax_new", january.Lines[0].TaxId);
        Assert.Equal(new DateOnly(2027, 1, 8), january.TaxPointDate);
    }
}

public class CateringTaxSettingsTests
{
    [Fact]
    public async Task Settings_list_the_fixed_and_item_categories_and_map_one_to_an_active_tax_or_none()
    {
        var tenant = new CateringTenant { BusinessId = Guid.NewGuid() };
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        var location = Guid.NewGuid();
        db.Items.Add(new CateringItemRow { Id = Guid.NewGuid(), LocationId = location, Name = "Wine", PricingMode = "fixed", UnitPriceCents = 3000, TaxCategory = "Bar" });
        db.BooksTaxes.Add(new CateringBooksTaxRow { TaxId = "tax_liq", Name = "Liquor tax", Rate = 9m });
        db.BooksTaxes.Add(new CateringBooksTaxRow { TaxId = "tax_gone", Name = "Old tax", Rate = 5m, IsActive = false });
        db.SaveChanges();
        var store = new CateringBooksEventRepository(db, tenant);

        var settings = (await store.TaxSettingsAsync()).Value!;
        Assert.Equal(["default", "service_charge", "gratuity", "fees", "delivery", "Bar"], settings.Categories.Select(c => c.Category));
        Assert.All(settings.Categories, c => Assert.False(c.Mapped));

        Assert.False((await store.SetTaxCategoryAsync(new("Bar", "tax_gone"))).IsSuccess);
        var mapped = (await store.SetTaxCategoryAsync(new("Bar", "tax_liq"))).Value!;
        Assert.Equal("tax_liq", mapped.Categories.Single(c => c.Category == "Bar").TaxId);
        var none = (await store.SetTaxCategoryAsync(new("delivery", null))).Value!;
        Assert.True(none.Categories.Single(c => c.Category == "delivery").Mapped);
        Assert.Null(none.Categories.Single(c => c.Category == "delivery").TaxId);
    }
}
