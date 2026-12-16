namespace GeekApplication.Models.Catering;

/// <summary>A tenant: one catering business. Brand is the default TenantBrand JSON (display name, accent, footer).</summary>
public sealed record CateringBusiness(
    Guid Id, string Name, string Slug, string? LogoKey, string? ReplyToEmail, string Brand, DateTime CreatedAt, int? FileRetentionDays = null,
    string? ProposalTerms = null,
    CateringAccountingLink? Accounting = null,
    string AllergenList = CateringMenuLists.Us,
    /// <summary>Sprint 4.6: the charges new jobs and quotes start with; null until the business sets them.</summary>
    CateringCharges? DefaultCharges = null,
    /// <summary>Track P3: the Geek-POS merchant it takes payments as; null until an admin connects payments.</summary>
    CateringPaymentsLink? Payments = null);

/// <summary>
/// The Geek-POS merchant a business takes payments as (Track P3), and whether its payment account is ready (Status "onboarded"):
/// Geek-POS refuses charges until it is. Detail says what is left, in the provider's words.
/// </summary>
public sealed record CateringPaymentsLink(Guid MerchantId, string Status, string? Detail, DateTime ConnectedAt)
{
    public const string Onboarded = "onboarded";
    public bool Ready => Status == Onboarded;
}

/// <summary>The Geek-Accounting workspace a business admin connected (P2.1). Geek-Accounting holds the grant and enforces it.</summary>
/// <summary>
/// The Geek-Accounting workspace a business admin connected (P2.1). Geek-Accounting holds the grant and enforces it. DefaultTaxId is the
/// workspace tax a taxed job's lines carry until story 4.2 maps tax per category; a taxed job is refused while it is unset.
/// </summary>
/// SubscriptionId and SealedWebhookSecret are the workspace's event subscription (P2.2); the secret is sealed by GeekAPI and never leaves it.
public sealed record CateringAccountingLink(
    string CompanyId, string OrgSlug, string OrgName, DateTime ConnectedAt, string ConnectedBy, string? DefaultTaxId = null,
    string? SubscriptionId = null, string? SealedWebhookSecret = null);

/// <summary>A tax in the business's Geek-Accounting workspace (its id is Geek-Accounting's public id, "tax_...").</summary>
/// <summary>A Geek-Accounting tax as its list answers it. A rate change (P2.6) retires a tax from a date and names its replacement.</summary>
public sealed record AccountGoTax(string Id, string? Code, string Name, decimal Rate, bool IsActive,
    DateOnly? EffectiveFrom = null, DateOnly? RetiredFrom = null, string? ReplacedByTaxId = null);

/// <summary>
/// The business's own settings (1.6): its name and logo (Settings › Location) and its terms and cancellation text (Settings › Papers).
/// A null field is left as it is; an empty logo or terms clears it. A name cannot be cleared. A logo key must be a logo this business uploaded.
/// </summary>
/// <summary>Null leaves a field as it is. AllergenList (Sprint 2.3) is "us" or "uk_eu".</summary>
public sealed record UpdateCateringBusinessCommand(string? Name, string? LogoKey, string? ProposalTerms, string? AllergenList = null,
    /// <summary>Sprint 4.6: null keeps them; an empty set means "no charges".</summary>
    CateringCharges? DefaultCharges = null);

/// <summary>One step of the first sign-in checklist (Sprint 4.6): done or not, and the page that does it.</summary>
public sealed record CateringSetupStep(string Key, string Label, bool Done, string Href);

public sealed record CateringSetup(IReadOnlyList<CateringSetupStep> Steps)
{
    public int Done => Steps.Count(s => s.Done);
    public bool Complete => Steps.All(s => s.Done);
}

/// <summary>How long the business keeps delivery proof photos and signatures (P1.5). Null keeps them forever.</summary>
public sealed record CateringFileRetention(int? Days);

/// <summary>Records a file GeekAPI has signed an upload for, under the active business.</summary>
public sealed record RecordCateringFileCommand(string Key, string Purpose);

/// <summary>Creates a business and its first location, in its IANA time zone (required). Provisioned by SuperUser or SaaS purchase.</summary>
public sealed record ProvisionCateringBusinessCommand(string Name, string Slug, string LocationName, string? TimeZone = null, string? OwnerEmail = null);

public sealed record ProvisionedCateringBusiness(CateringBusiness Business, CateringLocation Location);

/// <summary>A verified or pending custom DNN Parent Portal Alias (e.g. order.xyzcatering.com) mapped to one catering business.</summary>
public sealed record CateringPortalAlias(
    string Host,
    Guid BusinessId,
    string Kind,
    DateTime? VerifiedAt,
    bool IsPrimary,
    string? VerificationJson,
    DateTime CreatedAt)
{
    public bool Verified => VerifiedAt is not null && Kind == "custom";
}

public sealed record CateringPortalAliasCommand(string Host, bool IsPrimary = false, string? VerificationJson = null, DateTime? VerifiedAt = null);

/// <summary>Result of scripted SaaS portal provisioning (idempotent by IdempotencyKey).</summary>
public sealed record SaasProvisionResult(
    ProvisionedCateringBusiness Provisioned,
    bool AlreadyProvisioned,
    bool OwnerGranted,
    string? InviteToken = null);

/// <summary>
/// What a guest page shows of the business (P1.3). Every guest-facing string and paper reads it, so white label later changes settings,
/// not code. Null means the page uses its own default.
/// </summary>
public sealed record TenantBrand(string DisplayName, string? LogoUrl, string? Accent, string? ReplyToEmail, string? FooterText);

/// <summary>The business a guest host names, its brand, and its locations, for the guest to pick one when there are several.</summary>
/// <summary>OrderingOpen: online orders can be taken (the business has connected Geek-Accounting, P2.3). /quote is always open.</summary>
/// <summary>CardPayments (Sprint 5.6): the business takes cards at checkout (its payment account is ready).</summary>
public sealed record CateringGuestBusiness(Guid BusinessId, TenantBrand Brand, IReadOnlyList<CateringGuestLocation> Locations, bool OrderingOpen = true,
    bool CardPayments = false);

/// <summary>QuoteReplyTime is the location's own promise on /quote (1.5); null promises no time.</summary>
/// <summary>Sprint 5.1: the services guests can order online here and the notice it needs, for the storefront's first step.</summary>
public sealed record CateringGuestLocation(Guid Id, string Name, string? TimeZone = null, string? QuoteReplyTime = null,
    IReadOnlyList<string>? OnlineStyles = null, int? LeadHours = null);

public static class CateringBusinessRules
{
    /// <summary>Every business's platform host is {slug}.{this}, served by one wildcard domain (0149_geek_catering_hosts.sql).</summary>
    public const string PlatformHostSuffix = "geek-cater.geekatyourspot.com";

    public static string PlatformHost(string slug) => $"{slug}.{PlatformHostSuffix}";

    /// <summary>Lower case, no port, no trailing dot: the form the host table stores. Null when it is not a host name at all.</summary>
    public static string? CanonicalHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return null;
        var h = host.Trim().ToLowerInvariant();
        var colon = h.IndexOf(':');
        if (colon >= 0) h = h[..colon];
        h = h.TrimEnd('.');
        return h.Length is > 0 and <= 253 && h.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '.') ? h : null;
    }

    /// <summary>Validates a custom Portal Alias hostname (rejects platform domains, localhost, IPs, ports, and paths).</summary>
    public static bool IsValidCustomPortalAlias(string? host, out string canonical)
    {
        canonical = CanonicalHost(host) ?? "";
        if (string.IsNullOrEmpty(canonical) || !canonical.Contains('.', StringComparison.Ordinal)) return false;
        if (canonical.StartsWith('.') || canonical.EndsWith('.') || canonical.Contains("..", StringComparison.Ordinal)) return false;
        if (System.Net.IPAddress.TryParse(canonical, out _)) return false;
        if (canonical == "localhost" || canonical.EndsWith(".localhost", StringComparison.Ordinal)) return false;
        if (canonical == "geekatyourspot.com" || canonical.EndsWith(".geekatyourspot.com", StringComparison.Ordinal)) return false;
        if (canonical.EndsWith(".vercel.app", StringComparison.Ordinal)) return false;
        return canonical.Split('.').All(label => label.Length is >= 1 and <= 63 && label[0] != '-' && label[^1] != '-');
    }

    /// <summary>The platform host label a business gets: 2 to 42 lowercase letters, digits, or inner hyphens.</summary>
    public static bool IsValidSlug(string? slug) =>
        !string.IsNullOrEmpty(slug)
        && slug.Length is >= 2 and <= 42
        && slug.All(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-')
        && slug[0] != '-' && slug[^1] != '-';

    /// <summary>
    /// Labels the platform keeps for itself, so a business cannot take a host that looks like the platform, sign-in, mail, an environment,
    /// or another Geek product. Checked only when a person creates a business; the platform's own demo caterer is seeded as "demo".
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedSlugs = new HashSet<string>(StringComparer.Ordinal)
    {
        "www", "api", "app", "admin", "staff", "login", "auth", "static", "assets", "cdn", "mail", "support", "status", "billing", "pos",
        "demo", "dev", "staging", "test", "sandbox", "preview", "docs", "help", "blog", "oauth", "sso", "account", "accounts",
        "accounting", "crm", "webhooks", "webhook", "hub", "hubs", "ftp", "smtp", "imap", "pop", "webmail", "security", "privacy",
        "terms", "legal", "geek", "geek-cater", "geek-pos", "geek-accounting", "geekoauth", "orderstack",
    };
}
