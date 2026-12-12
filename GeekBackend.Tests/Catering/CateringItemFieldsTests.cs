using GeekApplication.Models.Catering;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 2.3: an item's category, description, allergens from the business's own list, dietary tags and where it shows.</summary>
public class CateringItemFieldsTests
{
    private static (CateringMenuRepository Store, CateringDbContext Db, Guid Location) Seeded(string allergenList = CateringMenuLists.Us)
    {
        var business = Guid.NewGuid();
        var db = new CateringDbContext(new DbContextOptionsBuilder<CateringDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            CateringTenant.For(business));
        db.Businesses.Add(new CateringBusinessRow { Id = business, Name = "Brickell Table Catering", Slug = "brickell", AllergenList = allergenList });
        var location = new CateringLocationRow { Id = Guid.NewGuid(), Name = "West Kitchen", TimeZone = "America/New_York" };
        db.Locations.Add(location);
        db.SaveChanges();
        return (new CateringMenuRepository(db), db, location.Id);
    }

    private static CreateCateringItemCommand Create(Guid location, CateringItemDetails? details) =>
        new(location, "Lomo Saltado tray", CateringPricingModes.PerPerson, 10, 1440, null, null, 8500, details);

    [Fact]
    public async Task An_item_keeps_its_details_and_allergens_come_from_the_business_list()
    {
        var (store, _, location) = Seeded();
        var created = await store.CreateItemAsync(Create(location,
            new CateringItemDetails("Hot trays", "Beef, onion, tomato, fries.", null, ["wheat", "soybeans"], ["halal"], "Prepared food", OnStorefront: false)));
        Assert.True(created.IsSuccess, created.Error);
        var item = created.Value!;
        Assert.Equal(("Hot trays", "Prepared food", false, true), (item.Category, item.TaxCategory, item.OnStorefront, item.Active));
        Assert.Equal(["wheat", "soybeans"], item.Allergens);
        Assert.Equal(["halal"], item.DietaryTags);

        // "Celery" is on the UK and EU list, not the US one this business chose.
        var refused = await store.CreateItemAsync(Create(location, new CateringItemDetails(null, null, null, ["celery"], [], null)));
        Assert.Equal(CateringFailureCodes.InvalidRequest, refused.ErrorCode);
        Assert.Contains("allergen list", refused.Error, StringComparison.Ordinal);
        var badTag = await store.CreateItemAsync(Create(location, new CateringItemDetails(null, null, null, [], ["paleo"], null)));
        Assert.Equal(CateringFailureCodes.InvalidRequest, badTag.ErrorCode);
    }

    [Fact]
    public async Task A_business_on_the_UK_and_EU_list_uses_its_allergens()
    {
        var (store, _, location) = Seeded(CateringMenuLists.UkEu);
        var created = await store.CreateItemAsync(Create(location, new CateringItemDetails(null, null, null, ["celery", "cereals_gluten"], [], null)));
        Assert.True(created.IsSuccess, created.Error);
        Assert.Equal(CateringFailureCodes.InvalidRequest,
            (await store.CreateItemAsync(Create(location, new CateringItemDetails(null, null, null, ["shellfish"], [], null)))).ErrorCode);
    }

    [Fact]
    public async Task An_update_without_details_keeps_them_and_one_with_details_replaces_them()
    {
        var (store, db, location) = Seeded();
        var item = (await store.CreateItemAsync(Create(location, new CateringItemDetails("Hot trays", null, null, ["milk"], [], null)))).Value!;

        var kept = await store.UpdateItemAsync(item.Id, item.Version,
            new UpdateCateringItemCommand("Lomo Saltado tray", CateringPricingModes.PerPerson, 12, 1440, null, null, 8800));
        Assert.True(kept.IsSuccess, kept.Error);
        Assert.Equal(("Hot trays", 12), (kept.Item!.Category, kept.Item.Servings));
        Assert.Equal(["milk"], kept.Item.Allergens);

        db.ChangeTracker.Clear();
        var replaced = await store.UpdateItemAsync(item.Id, kept.Item.Version,
            new UpdateCateringItemCommand("Lomo Saltado tray", CateringPricingModes.PerPerson, 12, 1440, null, null, 8800,
                new CateringItemDetails("Trays", null, null, [], ["gluten_free"], null, Active: false)));
        Assert.True(replaced.IsSuccess, replaced.Error);
        Assert.Equal(("Trays", false), (replaced.Item!.Category, replaced.Item.Active));
        Assert.Empty(replaced.Item.Allergens!);
    }
}
