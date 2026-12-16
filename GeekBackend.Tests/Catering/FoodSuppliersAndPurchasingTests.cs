using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

public sealed class FoodSuppliersAndPurchasingTests
{
    [Theory]
    [InlineData("https://api.baldorfood.com/v1/orders", true)]
    [InlineData("http://api.baldorfood.com/v1/orders", false)]
    [InlineData("https://localhost/orders", false)]
    [InlineData("https://127.0.0.1/orders", false)]
    [InlineData("https://169.254.169.254/latest/meta-data", false)]
    [InlineData("https://10.0.0.5/internal", false)]
    [InlineData("https://192.168.1.10/api", false)]
    [InlineData("https://172.16.0.1/api", false)]
    [InlineData("https://db.internal/orders", false)]
    public void SupplierReadinessValidator_BlocksSsrfAndNonHttpsEndpoints(string url, bool expectedSafe)
    {
        Assert.Equal(expectedSafe, SupplierReadinessValidator.IsSafeExternalHttpsUrl(url, out _));
    }

    [Fact]
    public void SupplierReadinessValidator_ReportsExactMissingFieldsForOnlineOrdering()
    {
        var missingApi = SupplierReadinessValidator.Evaluate(
            CateringSupplierOrderingModes.Api,
            accountNumber: null,
            orderEndpointUrl: null,
            orderEmail: null,
            shipToAddress: null,
            hasCredentials: false);

        Assert.False(missingApi.Ready);
        Assert.Contains("accountNumber", missingApi.MissingFields);
        Assert.Contains("orderEndpointUrl", missingApi.MissingFields);
        Assert.Contains("apiCredentials", missingApi.MissingFields);
        Assert.Contains("shipToAddress", missingApi.MissingFields);

        var readyEmail = SupplierReadinessValidator.Evaluate(
            CateringSupplierOrderingModes.EmailPo,
            accountNumber: "SYS-99182",
            orderEndpointUrl: null,
            orderEmail: "orders@sysco.example.com",
            shipToAddress: "1200 Brickell Ave, Miami FL",
            hasCredentials: false);

        Assert.True(readyEmail.Ready);
        Assert.Empty(readyEmail.MissingFields);
        Assert.Empty(readyEmail.Errors);
    }

    [Fact]
    public void CateringCostingAndAllergens_CalculatesYieldAdjustedCostMarginAlertAndAllergenRollup()
    {
        var itemId = Guid.NewGuid();
        var ingredients = new List<CateringRecipeIngredient>
        {
            new(Guid.NewGuid(), itemId, Guid.NewGuid(), "Chicken Breast", 0.5m, "lb", 400, 80m, [], ["Soy"], null),
            new(Guid.NewGuid(), itemId, Guid.NewGuid(), "Parmesan Cream", 0.25m, "lb", 600, 100m, ["Milk", "Soy"], ["Tree Nuts"], null),
        };

        // Cost = (0.5 * 400 / 0.80) + (0.25 * 600 / 1.00) = 250 + 150 = 400 cents ($4.00)
        // Menu price = $10.00 (1000 cents) => margin = 60.0% < 65% target => MarginAlert = true
        var summary = CateringCostingAndAllergens.Compute(itemId, "Chicken Alfredo Tray", 1000, ingredients);
        Assert.Equal(400, summary.FoodCostPerServingCents);
        Assert.Equal(60.0m, summary.GrossMarginPercent);
        Assert.True(summary.MarginAlert);
        Assert.Equal(["Milk", "Soy"], summary.ContainsAllergens);
        // Soy promoted to Contains, so MayContain only keeps Tree Nuts
        Assert.Equal(["Tree Nuts"], summary.MayContainAllergens);
    }

    [Fact]
    public void OrderGuideCsvParser_ImportsStandardFoodserviceRows()
    {
        const string csv = """
            sku,name,pack_size,unit,case_price,allergens
            SYS-1001,Organic Chicken Breast,40 lb case,lb,142.50,
            SYS-2044,Aged Parmesan Wheel,10 lb,lb,89.00,Milk
            """;

        var rows = CateringCostingAndAllergens.ParseOrderGuideCsv(csv);
        Assert.Equal(2, rows.Count);
        Assert.Equal("SYS-1001", rows[0].Sku);
        Assert.Equal(14250, rows[0].CasePriceCents);
        Assert.Equal(["Milk"], rows[1].Allergens);
    }
}
