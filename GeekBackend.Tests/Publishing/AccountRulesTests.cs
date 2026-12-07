using GeekApplication.Models.Publishing;

namespace GeekBackend.Tests.Publishing;

/// <summary>
/// Each kind of account's rules (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase E): the Ad's size, format and logo, or
/// none for a kind that takes no Ad, and the logo's own size and format, as sizes the drawing can lay out.
/// </summary>
public sealed class AccountRulesTests
{
    private static SetAccountRuleCommand Square() => new(1080, 1080, "jpeg", "white", 300, 300, "png");

    [Fact]
    public void A_square_jpeg_ad_with_the_white_logo_and_a_png_logo_is_a_rule_and_so_is_no_ad_at_all()
    {
        Assert.Null(AccountRuleLimits.Problem(SocialAccountPlatforms.LinkedInOrganization, Square()));
        Assert.Null(AccountRuleLimits.Problem(SocialAccountPlatforms.Instagram, Square() with { AdWidth = 1080, AdHeight = 1350 }));
        Assert.Null(AccountRuleLimits.Problem(SocialAccountPlatforms.YouTube, new SetAccountRuleCommand(null, null, null, null, 800, 800, "png")));
    }

    [Theory]
    [InlineData("tiktok", "That is not a kind of account.")]
    public void A_rule_is_for_a_kind_of_account_the_workspace_connects(string kind, string says) =>
        Assert.Equal(says, AccountRuleLimits.Problem(kind, Square()));

    [Fact]
    public void An_ad_rule_is_all_four_parts_or_none_at_sizes_the_drawing_can_lay_out()
    {
        Assert.Contains("all four", AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, Square() with { AdLogo = null }), StringComparison.Ordinal);
        Assert.Contains("200 to 4096", AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, Square() with { AdWidth = 100 }), StringComparison.Ordinal);
        Assert.Contains("three times", AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, Square() with { AdWidth = 4000, AdHeight = 1000 }), StringComparison.Ordinal);
        Assert.Equal("An Ad is a JPEG or a PNG.", AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, Square() with { AdFormat = "gif" }));
        Assert.Equal("An Ad carries the white or the black logo.", AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, Square() with { AdLogo = "blue" }));
    }

    [Fact]
    public void A_logo_rule_is_a_png_or_jpeg_of_a_sensible_size()
    {
        Assert.Contains("32 to 4096", AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, Square() with { LogoWidth = 8 }), StringComparison.Ordinal);
        Assert.Equal("A logo file is a PNG or a JPEG.", AccountRuleLimits.Problem(SocialAccountPlatforms.Facebook, Square() with { LogoFormat = "svg" }));
    }
}
