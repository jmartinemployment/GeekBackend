using GeekApplication.Models.Catering;

namespace GeekBackend.Tests.Catering;

public sealed class PortalStudioAndWhiteLabelTests
{
    [Theory]
    [InlineData("#0B162A", true)]
    [InlineData("#c83803", true)]
    [InlineData("red", false)]
    [InlineData("#123", false)]
    [InlineData("#0B162A; background:url(x)", false)]
    public void PortalValidator_StrictlyValidatesHexColors(string hex, bool expected)
    {
        Assert.Equal(expected, CateringPortalValidator.IsValidHex(hex));
    }

    [Theory]
    [InlineData("/order", true)]
    [InlineData("https://order.xyzcatering.com/menu", true)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("data:text/html,<script>", false)]
    [InlineData("//evil.example/phish", false)]
    [InlineData("http://insecure.example/logo.png", false)]
    public void PortalValidator_BlocksUnsafeUrlsAndAllowsRelativeOrHttps(string url, bool expected)
    {
        Assert.Equal(expected, CateringPortalValidator.IsSafeUrlOrPath(url));
    }

    [Fact]
    public void PortalValidator_RejectsUnknownModuleTypesAndBadSettings()
    {
        var badSettings = new SaveCateringPortalSettingsCommand(
            "XYZ Catering", "dark", "not-hex", "#C83803", "#132340", "sora-figtree");
        Assert.NotNull(CateringPortalValidator.ValidateSettings(badSettings));

        var badLinkSettings = new SaveCateringPortalSettingsCommand(
            "XYZ Catering", "dark", "#0B162A", "#C83803", "#132340", "sora-figtree",
            HeaderLinks: [new CateringPortalLink("Click", "javascript:alert(1)")]);
        Assert.NotNull(CateringPortalValidator.ValidateSettings(badLinkSettings));

        var badPage = new SaveCateringPortalPageCommand(
            "custom-page", "Custom", 1, true, CateringPortalVisibility.PublicAnonymous,
            [new CateringPortalModule("raw_html_script", Heading: "XSS")], true);
        var err = CateringPortalValidator.ValidatePage(badPage);
        Assert.NotNull(err);
        Assert.Contains("Unknown portal module type", err);

        var okPage = new SaveCateringPortalPageCommand(
            "about-us", "About Us", 5, true, CateringPortalVisibility.PublicAnonymous,
            [new CateringPortalModule("hero", Heading: "Welcome", CtaLabel: "Order", CtaHref: "/order")], true);
        Assert.Null(CateringPortalValidator.ValidatePage(okPage));
    }

    [Fact]
    public void PortalVisibility_FiltersPagesByCallerTier()
    {
        Assert.True(CateringPortalVisibility.VisibleTo(CateringPortalVisibility.PublicAnonymous, false, false));
        Assert.False(CateringPortalVisibility.VisibleTo(CateringPortalVisibility.AuthenticatedClient, false, false));
        Assert.False(CateringPortalVisibility.VisibleTo(CateringPortalVisibility.StaffOnly, false, false));

        Assert.True(CateringPortalVisibility.VisibleTo(CateringPortalVisibility.AuthenticatedClient, true, false));
        Assert.False(CateringPortalVisibility.VisibleTo(CateringPortalVisibility.StaffOnly, true, false));

        Assert.True(CateringPortalVisibility.VisibleTo(CateringPortalVisibility.StaffOnly, true, true));
    }
}
