namespace GeekApplication.Models.Publishing;

/// <summary>
/// What is posted to one kind of account must be (Jeff, 7 Dec 2026: "different sizes and formats are required depending on Account"):
/// the Ad's size, file format and which logo it carries, null for a kind that takes no Ad; and the logo's own size and format.
/// <see cref="Edited"/> is whether the workspace changed it; otherwise it is the published default. Kept in GeekRepository, never in code
/// (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase E).
/// </summary>
public sealed record AccountRule(
    string AccountKind,
    int? AdWidth,
    int? AdHeight,
    string? AdFormat,
    string? AdLogo,
    int LogoWidth,
    int LogoHeight,
    string LogoFormat,
    bool Edited,
    DateTimeOffset UpdatedAt);

/// <summary>A workspace's own rule for one kind of account, in place of the published default.</summary>
public sealed record SetAccountRuleCommand(int? AdWidth, int? AdHeight, string? AdFormat, string? AdLogo, int LogoWidth, int LogoHeight, string LogoFormat);

/// <summary>What a rule may be: sizes the drawing can lay out, the formats it writes, and the logo colours.</summary>
public static class AccountRuleLimits
{
    public const int MinAdSide = 200;
    public const int MaxSide = 4096;
    public const int MinLogoSide = 32;

    public static IReadOnlyList<string> AdFormats { get; } = ["jpeg", "png"];
    public static IReadOnlyList<string> LogoFormats { get; } = ["png", "jpeg"];
    public static IReadOnlyList<string> LogoColours { get; } = ["white", "black"];

    /// <summary>
    /// The kinds of account a rule is kept for (migration 0124's <c>ck_account_rules_kind</c>). A Google Business Profile account takes
    /// the daily graphic as it was drawn, so it has no rule.
    /// </summary>
    public static IReadOnlyList<string> RuledKinds { get; } = SocialAccountPlatforms.All
        .Where(k => k is not (SocialAccountPlatforms.GoogleBusiness or SocialAccountPlatforms.Threads or SocialAccountPlatforms.InstagramDirect))
        .ToList();

    /// <summary>Why the rule cannot be kept, or null when it can.</summary>
    public static string? Problem(string? kind, SetAccountRuleCommand? rule)
    {
        if (kind is null || !SocialAccountPlatforms.All.Contains(kind)) return "That is not a kind of account.";
        if (!RuledKinds.Contains(kind)) return "That kind of account takes its graphic as it was drawn, so it has no rule.";
        if (rule is null) return "A rule is required.";
        var ad = new object?[] { rule.AdWidth, rule.AdHeight, rule.AdFormat, rule.AdLogo };
        if (ad.Any(part => part is null) && ad.Any(part => part is not null))
            return "An Ad's rule is its width, height, format and logo, all four, or none for an account that takes no Ad.";
        if (rule.AdWidth is { } width && rule.AdHeight is { } height)
        {
            if (width is < MinAdSide or > MaxSide || height is < MinAdSide or > MaxSide)
                return $"An Ad is {MinAdSide} to {MaxSide} pixels on each side.";
            if (width > height * 3 || height > width * 3) return "An Ad is at most three times as wide as it is tall, or as tall as it is wide.";
            if (!AdFormats.Contains(rule.AdFormat)) return "An Ad is a JPEG or a PNG.";
            if (!LogoColours.Contains(rule.AdLogo)) return "An Ad carries the white or the black logo.";
        }
        if (rule.LogoWidth is < MinLogoSide or > MaxSide || rule.LogoHeight is < MinLogoSide or > MaxSide)
            return $"A logo is {MinLogoSide} to {MaxSide} pixels on each side.";
        return LogoFormats.Contains(rule.LogoFormat) ? null : "A logo file is a PNG or a JPEG.";
    }
}
