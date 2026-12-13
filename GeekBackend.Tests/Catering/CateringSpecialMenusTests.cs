using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 5.8: special menus with their own dates and link, adding to or replacing the default menu.</summary>
public class CateringSpecialMenusTests
{
    private static readonly Guid Location = Guid.NewGuid();
    private static readonly CateringItem Lomo = Item("Lomo tray", storefront: true);
    private static readonly CateringItem Causa = Item("Causa", storefront: true);
    private static readonly CateringItem Panetón = Item("Panetón", storefront: false);
    private static readonly CateringItem Pavo = Item("Pavo al horno", storefront: false);
    private static readonly IReadOnlyList<CateringItem> Items = [Lomo, Causa, Panetón, Pavo];
    private static readonly DateOnly Dec20 = new(2026, 12, 20);
    private static readonly DateOnly Dec31 = new(2026, 12, 31);

    private static CateringItem Item(string name, bool storefront) =>
        new(Guid.NewGuid(), Location, name, CateringPricingModes.Fixed, null, 0, null, null, 10_00, 1, OnStorefront: storefront);

    private static CateringSpecialMenu Menu(string slug, string mode, params CateringItem[] items) =>
        new(Guid.NewGuid(), Location, "Holiday", slug, Dec20, Dec31, mode, items.Select(i => i.Id).ToList(),
            new CateringSpecialMenuOverrides(LeadHours: 72, CapacityKind: CateringOrderingSettings.Orders, CapacityPerSlot: 2));

    [Fact]
    public void The_holiday_link_shows_only_that_menu_and_only_on_its_dates()
    {
        var holiday = Menu("holiday", CateringSpecialMenuModes.Add, Panetón, Pavo);
        Assert.Equal(new HashSet<Guid> { Panetón.Id, Pavo.Id }, CateringSpecialMenus.Offered(Items, [holiday], new DateOnly(2026, 12, 24), "holiday"));
        Assert.Empty(CateringSpecialMenus.Offered(Items, [holiday], new DateOnly(2026, 12, 18), "holiday"));
        Assert.Empty(CateringSpecialMenus.Offered(Items, [holiday], new DateOnly(2027, 1, 2), "HOLIDAY"));
    }

    [Fact]
    public void An_add_menu_joins_the_default_menu_on_its_dates_and_a_replace_menu_stands_alone()
    {
        var add = Menu("holiday", CateringSpecialMenuModes.Add, Panetón);
        Assert.Equal(new HashSet<Guid> { Lomo.Id, Causa.Id, Panetón.Id }, CateringSpecialMenus.Offered(Items, [add], new DateOnly(2026, 12, 24), null));
        Assert.Equal(new HashSet<Guid> { Lomo.Id, Causa.Id }, CateringSpecialMenus.Offered(Items, [add], new DateOnly(2026, 12, 18), null));

        var replace = Menu("christmas", CateringSpecialMenuModes.Replace, Pavo);
        Assert.Equal(new HashSet<Guid> { Pavo.Id }, CateringSpecialMenus.Offered(Items, [add, replace], new DateOnly(2026, 12, 24), null));
    }

    [Fact]
    public void A_special_menu_overrides_notice_and_capacity_on_its_days()
    {
        var holiday = Menu("holiday", CateringSpecialMenuModes.Add, Panetón);
        var on = CateringSpecialMenus.Apply(CateringOrderingSettings.Default, CateringSpecialMenus.For([holiday], new DateOnly(2026, 12, 24), null));
        Assert.Equal((72, CateringOrderingSettings.Orders, (int?)2), (on.LeadHours, on.CapacityKind, on.CapacityPerSlot));
        var off = CateringSpecialMenus.Apply(CateringOrderingSettings.Default, CateringSpecialMenus.For([holiday], new DateOnly(2026, 12, 18), null));
        Assert.Equal(CateringOrderingSettings.Default, off);
    }

    [Fact]
    public void A_special_menu_that_cannot_work_is_refused()
    {
        var good = new SaveCateringSpecialMenuCommand(null, Location, "Holiday", "holiday-2026", Dec20, Dec31, CateringSpecialMenuModes.Add, [Panetón.Id], null);
        Assert.Null(CateringSpecialMenus.Check(good));
        Assert.NotNull(CateringSpecialMenus.Check(good with { Slug = "Holiday Menu!" }));
        Assert.NotNull(CateringSpecialMenus.Check(good with { EndsOn = Dec20.AddDays(-1) }));
        Assert.NotNull(CateringSpecialMenus.Check(good with { Mode = "instead" }));
        Assert.NotNull(CateringSpecialMenus.Check(good with { ItemIds = [] }));
        Assert.NotNull(CateringSpecialMenus.Check(good with { Overrides = new CateringSpecialMenuOverrides(CapacityKind: "orders") }));
        Assert.Equal("Sun Dec 20 to Thu Dec 31", CateringSpecialMenus.Dates(Menu("holiday", CateringSpecialMenuModes.Add, Panetón)));
    }
}
