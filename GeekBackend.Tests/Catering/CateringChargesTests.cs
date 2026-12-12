using Microsoft.EntityFrameworkCore;
using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

/// <summary>Sprint 4.1: charges, and money computed line by line the way Geek-Accounting computes an invoice.</summary>
public class CateringChargesTests
{
    private static readonly CateringTaxRef Seven = new("tax_fl", 7m);
    private static readonly CateringChargeTaxes ChargesAtSeven = new(Seven, Seven, Seven, null);

    private static CateringLine Line(string name, int quantity, int cents) =>
        new(Guid.NewGuid(), Guid.NewGuid(), name, CateringPricingModes.Fixed, null, quantity, cents, TaxId: "tax_fl", TaxRate: 7m);

    [Fact]
    public void A_separately_stated_gratuity_paid_to_staff_is_untaxed_and_a_service_charge_is_taxed()
    {
        var charges = new CateringCharges(
            new CateringServiceCharge("Service charge", 180_000, Taxable: true),
            new CateringGratuity("Gratuity", 150_000, Taxable: true, SeparatelyStated: true, PaidToStaff: true));
        var money = CateringMoney.Of([Line("Tray", 4, 8_500)], charges, 0, ChargesAtSeven, taxExempt: false);

        var service = money.Lines.Single(l => l.Kind == CateringMoneyLineKinds.ServiceCharge);
        var gratuity = money.Lines.Single(l => l.Kind == CateringMoneyLineKinds.Gratuity);
        Assert.Equal(6_120, service.SubtotalCents);  // 18% of $340.00
        Assert.True(service.Taxed);
        Assert.Equal(428, service.TaxCents);          // 7% of $61.20 = 4.284 → 4.28
        Assert.Equal(5_100, gratuity.SubtotalCents);  // 15% of $340.00
        Assert.False(gratuity.Taxed);
        Assert.Equal(0, gratuity.TaxCents);
        Assert.True(gratuity.IsGratuity);
        Assert.Equal(34_000 + 6_120 + 5_100 + 2_380 + 428, money.TotalCents);
    }

    [Fact]
    public void A_gratuity_not_paid_to_staff_takes_its_taxable_flag()
    {
        Assert.True(new CateringGratuity("Gratuity", 100_000, Taxable: true, SeparatelyStated: true, PaidToStaff: false).IsTaxed);
        Assert.False(new CateringGratuity("Gratuity", 100_000, Taxable: false, SeparatelyStated: false, PaidToStaff: false).IsTaxed);
    }

    [Fact]
    public void A_discount_comes_off_every_food_line_before_tax_and_charges_follow_the_discounted_food()
    {
        var money = CateringMoney.Of([Line("Tray", 4, 8_500), Line("Cake", 1, 6_000)],
            new CateringCharges(new CateringServiceCharge("Service", 100_000), Discount: new CateringDiscount("Loyal client", RatePpm: 100_000),
                Fees: [new CateringFee("Setup", 5_000, Taxable: false)]),
            2_500, ChargesAtSeven, taxExempt: false);
        Assert.Equal(40_000, money.FoodGrossCents);
        Assert.Equal(4_000, money.DiscountCents);
        Assert.Equal(36_000, money.FoodCents);
        Assert.Equal(3_600, money.ServiceChargeCents);
        Assert.Equal(5_000, money.FeesCents);
        Assert.Equal(2_500, money.DeliveryCents);
        // Tax on the food lines (30,600 → 2,142; 5,400 → 378) and the service charge (3,600 → 252); none on the untaxed fee or delivery.
        Assert.Equal(2_142 + 378 + 252, money.TaxCents);
    }

    [Fact]
    public void An_amount_discount_becomes_a_two_decimal_percent_as_geek_accounting_keeps_it()
    {
        var money = CateringMoney.Of([Line("Tray", 3, 3_333)], new CateringCharges(Discount: new CateringDiscount("Comp", AmountCents: 1_000)), 0, null, true);
        var line = Assert.Single(money.Lines);
        Assert.Equal(10.00m, line.DiscountPercent);       // $10.00 of $99.99 → 10.0010% → 10.00%
        Assert.Equal(8_999, line.SubtotalCents);          // 99.99 − 9.999 = 89.991 → 89.99
        Assert.Equal(1_000, money.DiscountCents);
    }

    /// <summary>Geek-Accounting's PurchaseInvoiceLine.SubtotalOf and TaxOf, as written there, against catering's.</summary>
    [Theory]
    [InlineData(3, 3_333, 12.5, 8.25)]
    [InlineData(7, 1_995, 0, 7)]
    [InlineData(1, 12_345, 33.33, 6.625)]
    public void Each_line_rounds_like_geek_accounting(int quantity, int cents, double discount, double rate)
    {
        decimal amount = cents / 100m, d = (decimal)discount, r = (decimal)rate;
        var gross = quantity * amount;
        var subtotal = Math.Round(gross - (d > 0 ? gross * (d / 100m) : 0), 2, MidpointRounding.AwayFromZero);
        var tax = Math.Round(subtotal * r / 100m, 2, MidpointRounding.AwayFromZero);
        Assert.Equal((int)(subtotal * 100), CateringMoney.SubtotalOf(quantity, cents, d));
        Assert.Equal((int)(tax * 100), CateringMoney.TaxOf((int)(subtotal * 100), r));
    }

    [Fact]
    public void Charges_are_checked()
    {
        Assert.NotNull(CateringCharges.Check(new CateringCharges(Discount: new CateringDiscount("x", 10_000, 500))));
        Assert.NotNull(CateringCharges.Check(new CateringCharges(Fees: [new CateringFee("", 100)])));
        Assert.Null(CateringCharges.Check(new CateringCharges(new CateringServiceCharge("Service", 180_000))));
    }
}

/// <summary>Sprint 4.5: the margin line, staff-only.</summary>
public class CateringMarginTests
{
    [Fact]
    public void Margin_is_revenue_less_the_cost_of_what_the_kitchen_makes_and_the_gratuity_is_not_revenue()
    {
        CateringLine Line(int qty, int price, int? cost, string status = CateringLineStatuses.Included) =>
            new(Guid.NewGuid(), Guid.NewGuid(), "x", CateringPricingModes.Fixed, null, qty, price, Status: status, UnitCostCents: cost);
        var lines = new[] { Line(4, 8_500, 3_000), Line(1, 2_000, 800, CateringLineStatuses.Internal), Line(2, 1_000, null, CateringLineStatuses.Optional) };
        var money = CateringMoney.Of(lines, new CateringCharges(Gratuity: new CateringGratuity("Gratuity", 100_000)), 0, null, true);
        var margin = CateringMargin.Of(lines, money);
        Assert.Equal(12_800, margin.CostCents);        // 4 × 30.00 + 1 × 8.00; the optional line is not made
        Assert.Equal(34_000, margin.RevenueCents);     // food only: the gratuity is the staff's
        Assert.Equal(21_200, margin.MarginCents);
        Assert.Equal(62.4m, margin.MarginPercent);
        Assert.Equal(0, margin.LinesWithoutCost);
    }

    [Fact]
    public void A_client_never_sees_a_cost()
    {
        var line = new CateringLine(Guid.NewGuid(), Guid.NewGuid(), "Tray", CateringPricingModes.Fixed, null, 1, 8_500, UnitCostCents: 3_000);
        Assert.Null(Assert.Single(CateringLineStatuses.ForClient([line])).UnitCostCents);
    }
}

/// <summary>Sprint 4.6: a new job starts from the business's default charges unless it names its own.</summary>
public class CateringDefaultChargesTests
{
    [Fact]
    public async Task A_new_job_takes_the_business_default_charges()
    {
        var business = Guid.NewGuid();
        var db = new GeekRepository.Data.CateringDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<GeekRepository.Data.CateringDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options,
            GeekRepository.Infrastructure.Catering.CateringTenant.For(business));
        db.Businesses.Add(new GeekRepository.Data.Entities.Catering.CateringBusinessRow
        {
            Id = business, Name = "Sabor", Slug = "sabor",
            DefaultCharges = CateringCharges.ToJson(new CateringCharges(new CateringServiceCharge("Service charge", 180_000))),
        });
        var location = new GeekRepository.Data.Entities.Catering.CateringLocationRow { Id = Guid.NewGuid(), Name = "Miami", TimeZone = "America/New_York" };
        var item = new GeekRepository.Data.Entities.Catering.CateringItemRow { Id = Guid.NewGuid(), LocationId = location.Id, Name = "Tray", PricingMode = "fixed", UnitPriceCents = 10_000 };
        db.AddRange(location, item);
        db.SaveChanges();
        var store = new GeekRepository.Repositories.Catering.CateringJobRepository(db);
        var at = DateTime.UtcNow.AddDays(10);
        CateringEventCommand Order(CateringCharges? charges) => new(location.Id, null, "Ana", null, null, null, null, CateringServiceStyles.Pickup, 10,
            "Counter", null, at, at, at, at, [new CateringLineInput(item.Id, 1)], null, "cus_acme", Charges: charges);

        var defaulted = (await store.CreatePhoneJobAsync(Order(null))).Value!;
        Assert.Equal(180_000, defaulted.Charges!.ServiceCharge!.RatePpm);
        var own = (await store.CreatePhoneJobAsync(Order(CateringCharges.None))).Value!;
        Assert.Null(own.Charges!.ServiceCharge);
    }
}
