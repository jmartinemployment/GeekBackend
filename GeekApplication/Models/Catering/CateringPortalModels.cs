using System.Text.RegularExpressions;

namespace GeekApplication.Models.Catering;

public static class CateringPortalVisibility
{
    public const string PublicAnonymous = "public_anonymous";
    public const string AuthenticatedClient = "authenticated_client";
    public const string StaffOnly = "staff_only";

    public static bool IsKnown(string? value) =>
        value is PublicAnonymous or AuthenticatedClient or StaffOnly;

    public static bool VisibleTo(string visibility, bool isAuthenticatedClient, bool isStaff) =>
        visibility switch
        {
            PublicAnonymous => true,
            AuthenticatedClient => isAuthenticatedClient || isStaff,
            StaffOnly => isStaff,
            _ => false,
        };
}

public static class CateringPortalModuleTypes
{
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.Ordinal)
    {
        "hero",
        "rich_text",
        "featured_menu",
        "quote_cta",
        "order_now_cta",
        "faq",
        "contact_card",
        "allergen_policy",
        "testimonial_strip",
    };

    public static bool IsKnown(string? type) => !string.IsNullOrWhiteSpace(type) && Allowed.Contains(type);
}

public sealed record CateringPortalLink(string Label, string Href);

public sealed record CateringPortalModule(
    string Type,
    string? Heading = null,
    string? Subheading = null,
    string? Body = null,
    string? CtaLabel = null,
    string? CtaHref = null,
    string? ImageUrl = null);

public sealed record CateringPortalSettings(
    string PortalTitle,
    string ThemeMode,
    string PrimaryHex,
    string AccentHex,
    string SurfaceHex,
    string FontPair,
    string? LogoUrl,
    string? FaviconUrl,
    IReadOnlyList<CateringPortalLink> HeaderLinks,
    string? FooterText,
    string? SupportEmail,
    string? SupportPhone,
    bool ShowPoweredBy,
    DateTime UpdatedAt)
{
    public static CateringPortalSettings Default(string businessName, DateTime now) => new(
        string.IsNullOrWhiteSpace(businessName) ? "Catering Portal" : businessName,
        "dark",
        "#0B162A",
        "#C83803",
        "#132340",
        "sora-figtree",
        null,
        null,
        [],
        "Catering orders, event quotes, and delivery support.",
        null,
        null,
        false,
        now);
}

public sealed record SaveCateringPortalSettingsCommand(
    string PortalTitle,
    string ThemeMode,
    string PrimaryHex,
    string AccentHex,
    string SurfaceHex,
    string FontPair,
    string? LogoUrl = null,
    string? FaviconUrl = null,
    IReadOnlyList<CateringPortalLink>? HeaderLinks = null,
    string? FooterText = null,
    string? SupportEmail = null,
    string? SupportPhone = null,
    bool ShowPoweredBy = false);

public sealed record CateringPortalPage(
    Guid Id,
    string Slug,
    string Title,
    int NavOrder,
    bool ShowInNav,
    string Visibility,
    IReadOnlyList<CateringPortalModule> Modules,
    bool Published,
    uint Version,
    DateTime UpdatedAt);

public sealed record SaveCateringPortalPageCommand(
    string Slug,
    string Title,
    int NavOrder,
    bool ShowInNav,
    string Visibility,
    IReadOnlyList<CateringPortalModule> Modules,
    bool Published);

public sealed record CateringPublicPortalPayload(
    Guid BusinessId,
    string BusinessName,
    CateringPortalSettings Settings,
    IReadOnlyList<CateringPortalPage> Pages);

public sealed record CateringClientOrderSummary(
    Guid Id,
    string Status,
    DateTime DeliverByAt,
    int GuestCount,
    string Venue,
    string ServiceStyle,
    int TotalCents,
    int BalanceCents,
    string? GuestToken);

public static partial class CateringPortalValidator
{
    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexPattern();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex SlugPattern();

    private static readonly string[] AllowedThemes = ["dark", "light"];
    private static readonly string[] AllowedFonts = ["sora-figtree", "inter-system", "playfair-lato"];

    public static bool IsSafeUrlOrPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var trimmed = value.Trim();
        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal)) return true;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        return false;
    }

    public static bool IsValidHex(string? hex) => !string.IsNullOrWhiteSpace(hex) && HexPattern().IsMatch(hex.Trim());

    public static bool IsValidSlug(string? slug) => !string.IsNullOrWhiteSpace(slug) && SlugPattern().IsMatch(slug.Trim().ToLowerInvariant());

    public static string? ValidateSettings(SaveCateringPortalSettingsCommand cmd)
    {
        if (string.IsNullOrWhiteSpace(cmd.PortalTitle) || cmd.PortalTitle.Trim().Length > 120)
            return "Portal title is required (at most 120 characters).";
        if (!AllowedThemes.Contains(cmd.ThemeMode))
            return "Theme mode must be 'dark' or 'light'.";
        if (!IsValidHex(cmd.PrimaryHex) || !IsValidHex(cmd.AccentHex) || !IsValidHex(cmd.SurfaceHex))
            return "Colors must be valid 6-digit hex values such as #0B162A or #C83803.";
        if (!AllowedFonts.Contains(cmd.FontPair))
            return "Font pair must be sora-figtree, inter-system, or playfair-lato.";
        if (!IsSafeUrlOrPath(cmd.LogoUrl))
            return "Logo URL must be a relative path or an https:// URL.";
        if (!IsSafeUrlOrPath(cmd.FaviconUrl))
            return "Favicon URL must be a relative path or an https:// URL.";
        if (cmd.FooterText is { Length: > 400 })
            return "Footer text is at most 400 characters.";
        if (cmd.HeaderLinks is { Count: > 10 })
            return "At most 10 custom header links are allowed.";
        if (cmd.HeaderLinks is not null)
        {
            foreach (var link in cmd.HeaderLinks)
            {
                if (string.IsNullOrWhiteSpace(link.Label) || link.Label.Trim().Length > 40)
                    return "Every header link needs a label (at most 40 characters).";
                if (string.IsNullOrWhiteSpace(link.Href) || !IsSafeUrlOrPath(link.Href))
                    return "Every header link URL must be a relative path or an https:// URL.";
            }
        }
        return null;
    }

    public static string? ValidatePage(SaveCateringPortalPageCommand cmd)
    {
        if (!IsValidSlug(cmd.Slug))
            return "Page slug must contain only lowercase letters, numbers, and hyphens.";
        if (string.IsNullOrWhiteSpace(cmd.Title) || cmd.Title.Trim().Length > 100)
            return "Page title is required (at most 100 characters).";
        if (!CateringPortalVisibility.IsKnown(cmd.Visibility))
            return "Visibility must be public_anonymous, authenticated_client, or staff_only.";
        if (cmd.Modules is null || cmd.Modules.Count > 20)
            return "A page can have at most 20 modules.";
        foreach (var m in cmd.Modules)
        {
            if (!CateringPortalModuleTypes.IsKnown(m.Type))
                return $"Unknown portal module type '{m.Type}'.";
            if (!IsSafeUrlOrPath(m.CtaHref))
                return "Module button links must be relative paths or https:// URLs.";
            if (!IsSafeUrlOrPath(m.ImageUrl))
                return "Module image URLs must be relative paths or https:// URLs.";
            if (m.Heading is { Length: > 160 } || m.Subheading is { Length: > 300 } || m.Body is { Length: > 6000 })
                return "Module text exceeds maximum length.";
        }
        return null;
    }
}
