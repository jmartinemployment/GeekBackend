using System.Net;
using System.Text.RegularExpressions;

namespace GeekApplication.Models.Workspaces;

/// <summary>White-label agency portal configuration and billing plan state (migration 0204).</summary>
public sealed record AgencyPortal(
    Guid Id,
    Guid OwnerUserId,
    string Slug,
    string AppName,
    string CompanyLegalName,
    string Tagline,
    string? LogoLightUrl,
    string? LogoDarkUrl,
    string? FaviconUrl,
    string PrimaryColor,
    string AccentColor,
    string GroundColor,
    string SupportEmail,
    string? MarketingUrl,
    string? PrivacyUrl,
    string? TermsUrl,
    bool HidePoweredBy,
    string PlanCode,
    string? StripeCustomerId,
    string? StripeSubscriptionId,
    string SubscriptionStatus,
    DateTimeOffset? CurrentPeriodEnd,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>Custom domain alias bound to an agency white-label portal (e.g. social.acmeagency.com).</summary>
public sealed record AgencyPortalAlias(
    Guid Id,
    Guid PortalId,
    string Host,
    bool IsPrimary,
    DateTimeOffset? VerifiedAt,
    string VerificationJson,
    DateTimeOffset CreatedAt);

/// <summary>Public unauthenticated brand projection served for verified custom agency hosts.</summary>
public sealed record PublicPortalBrand(
    string Slug,
    string AppName,
    string CompanyLegalName,
    string Tagline,
    string? LogoLightUrl,
    string? LogoDarkUrl,
    string? FaviconUrl,
    string PrimaryColor,
    string AccentColor,
    string GroundColor,
    string SupportEmail,
    string? MarketingUrl,
    string? PrivacyUrl,
    string? TermsUrl,
    bool HidePoweredBy);

public sealed record UpsertAgencyPortalCommand(
    string Slug,
    string AppName,
    string CompanyLegalName,
    string Tagline,
    string? LogoLightUrl,
    string? LogoDarkUrl,
    string? FaviconUrl,
    string PrimaryColor,
    string AccentColor,
    string GroundColor,
    string SupportEmail,
    string? MarketingUrl,
    string? PrivacyUrl,
    string? TermsUrl,
    bool HidePoweredBy);

public sealed record UpsertPortalAliasCommand(
    string Host,
    bool IsPrimary,
    string VerificationJson,
    DateTimeOffset? VerifiedAt);

public sealed record UpdateAgencySubscriptionCommand(
    string PlanCode,
    string SubscriptionStatus,
    string? StripeCustomerId = null,
    string? StripeSubscriptionId = null,
    DateTimeOffset? CurrentPeriodEnd = null);

/// <summary>Per-workspace automated email alerts and recurring client report settings.</summary>
public sealed record WorkspaceAlertSettings(
    Guid WorkspaceId,
    IReadOnlyList<string> AlertEmails,
    bool NotifyPostFailed,
    bool NotifyNeedsReconnect,
    bool NotifyClientReviewAction,
    bool ReportEnabled,
    string ReportCadence,
    IReadOnlyList<string> ReportRecipients,
    int ReportWindowDays,
    DateTimeOffset? ReportLastSentAt,
    DateTimeOffset UpdatedAt);

public sealed record UpsertWorkspaceAlertSettingsCommand(
    IReadOnlyList<string> AlertEmails,
    bool NotifyPostFailed,
    bool NotifyNeedsReconnect,
    bool NotifyClientReviewAction,
    bool ReportEnabled,
    string ReportCadence,
    IReadOnlyList<string> ReportRecipients,
    int ReportWindowDays);

/// <summary>Plan tier definition enforced deterministically by PlanQuotaGuard.</summary>
public sealed record AgencyPlanTier(
    string PlanCode,
    string DisplayName,
    int MonthlyPriceUsd,
    int MaxWorkspaces,
    int MaxAccountsPerWorkspace,
    int MaxTeamMembers,
    bool AllowCustomDomain,
    bool AllowHidePoweredBy);

public static class AgencyPlanCodes
{
    public const string Solo = "solo";
    public const string Growth = "growth";
    public const string AgencyWhiteLabel = "agency_whitelabel";
    public const string Enterprise = "enterprise";

    public static readonly IReadOnlyList<string> All = [Solo, Growth, AgencyWhiteLabel, Enterprise];
}

public static class AgencyPlanCatalog
{
    public static readonly IReadOnlyList<AgencyPlanTier> Tiers =
    [
        new(AgencyPlanCodes.Solo, "Solo", 29, MaxWorkspaces: 1, MaxAccountsPerWorkspace: 6, MaxTeamMembers: 2, AllowCustomDomain: false, AllowHidePoweredBy: false),
        new(AgencyPlanCodes.Growth, "Growth", 79, MaxWorkspaces: 5, MaxAccountsPerWorkspace: 12, MaxTeamMembers: 10, AllowCustomDomain: false, AllowHidePoweredBy: true),
        new(AgencyPlanCodes.AgencyWhiteLabel, "Agency White-Label", 199, MaxWorkspaces: 25, MaxAccountsPerWorkspace: 20, MaxTeamMembers: 50, AllowCustomDomain: true, AllowHidePoweredBy: true),
        new(AgencyPlanCodes.Enterprise, "Enterprise", 499, MaxWorkspaces: 250, MaxAccountsPerWorkspace: 50, MaxTeamMembers: 500, AllowCustomDomain: true, AllowHidePoweredBy: true),
    ];

    public static AgencyPlanTier For(string? planCode) =>
        Tiers.FirstOrDefault(t => string.Equals(t.PlanCode, planCode, StringComparison.OrdinalIgnoreCase))
        ?? Tiers[2]; // default Agency White-Label for operator/existing deployments
}

public static partial class AgencyPortalLimits
{
    private static readonly Regex SlugPattern = SlugRegex();
    private static readonly Regex HexPattern = HexRegex();
    private static readonly Regex HostPattern = HostRegex();

    private static readonly string[] BlockedHostSuffixes =
    [
        "localhost",
        "local",
        "internal",
        "vercel.app",
        "geekatyourspot.com",
    ];

    public static bool IsValidCustomHost(string? raw, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var host = raw.Trim().ToLowerInvariant();
        if (host.StartsWith("https://", StringComparison.Ordinal)) host = host[8..];
        else if (host.StartsWith("http://", StringComparison.Ordinal)) host = host[7..];
        var slash = host.IndexOf('/');
        if (slash >= 0) host = host[..slash];
        var colon = host.IndexOf(':');
        if (colon >= 0) host = host[..colon];
        host = host.TrimEnd('.');

        if (host.Length < 4 || host.Length > 253) return false;
        if (IPAddress.TryParse(host, out _)) return false;
        if (!HostPattern.IsMatch(host)) return false;
        if (BlockedHostSuffixes.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal))) return false;

        canonical = host;
        return true;
    }

    public static string? PortalProblem(UpsertAgencyPortalCommand? cmd)
    {
        if (cmd is null) return "Portal branding settings are required.";
        var slug = cmd.Slug?.Trim().ToLowerInvariant() ?? "";
        if (!SlugPattern.IsMatch(slug)) return "Slug must be 2 to 80 lowercase letters, digits, or hyphens.";
        if (string.IsNullOrWhiteSpace(cmd.AppName) || cmd.AppName.Trim().Length > 120) return "App name must be 1 to 120 characters.";
        if (string.IsNullOrWhiteSpace(cmd.CompanyLegalName) || cmd.CompanyLegalName.Trim().Length > 160) return "Company legal name must be 1 to 160 characters.";
        if ((cmd.Tagline?.Trim().Length ?? 0) > 240) return "Tagline is at most 240 characters.";
        if (!HexPattern.IsMatch(cmd.PrimaryColor?.Trim() ?? "")) return "Primary color must be a #RRGGBB hex value.";
        if (!HexPattern.IsMatch(cmd.AccentColor?.Trim() ?? "")) return "Accent color must be a #RRGGBB hex value.";
        if (!HexPattern.IsMatch(cmd.GroundColor?.Trim() ?? "")) return "Ground color must be a #RRGGBB hex value.";
        if (!string.IsNullOrWhiteSpace(cmd.SupportEmail) && WorkspaceInviteLimits.EmailProblem(cmd.SupportEmail) is { } mailErr)
            return $"Support email: {mailErr}";
        if (SafeUrlProblem(cmd.LogoLightUrl, "Light logo URL") is { } u1) return u1;
        if (SafeUrlProblem(cmd.LogoDarkUrl, "Dark logo URL") is { } u2) return u2;
        if (SafeUrlProblem(cmd.FaviconUrl, "Favicon URL") is { } u3) return u3;
        if (SafeUrlProblem(cmd.MarketingUrl, "Marketing URL") is { } u4) return u4;
        if (SafeUrlProblem(cmd.PrivacyUrl, "Privacy URL") is { } u5) return u5;
        if (SafeUrlProblem(cmd.TermsUrl, "Terms URL") is { } u6) return u6;
        return null;
    }

    public static string? AlertSettingsProblem(UpsertWorkspaceAlertSettingsCommand? cmd)
    {
        if (cmd is null) return "Alert settings are required.";
        if (cmd.AlertEmails.Count > 20) return "At most 20 alert recipient emails are allowed.";
        foreach (var email in cmd.AlertEmails)
        {
            if (WorkspaceInviteLimits.EmailProblem(email) is { } err) return $"Alert email \"{email}\": {err}";
        }
        if (cmd.ReportRecipients.Count > 20) return "At most 20 report recipient emails are allowed.";
        foreach (var email in cmd.ReportRecipients)
        {
            if (WorkspaceInviteLimits.EmailProblem(email) is { } err) return $"Report recipient \"{email}\": {err}";
        }
        if (cmd.ReportCadence is not ("weekly" or "monthly")) return "Report cadence must be weekly or monthly.";
        if (cmd.ReportWindowDays is not (7 or 30)) return "Report window must be 7 or 30 days.";
        return null;
    }

    private static string? SafeUrlProblem(string? raw, string label)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length > 1000) return $"{label} is too long.";
        if (trimmed.StartsWith('/')) return null;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            return null;
        return $"{label} must be an https:// URL or a root-relative /path.";
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,79}$")]
    private static partial Regex SlugRegex();

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex HexRegex();

    [GeneratedRegex("^(?=.{4,253}$)(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\\.)+[a-z]{2,63}$")]
    private static partial Regex HostRegex();
}
