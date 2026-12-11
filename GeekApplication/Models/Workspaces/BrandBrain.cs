using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Models.ContentCreator.MultiAgent;

namespace GeekApplication.Models.Workspaces;

/// <summary>
/// Workspace-scoped Brand Brain profile: identity, CTA defaults, deterministic stylometrics, qualitative voice JSON,
/// and WCAG-validated Brand Design Tokens. A workspace has at most one <see cref="BrandProfileKinds.BrandBase"/> profile
/// and optional persona overrides.
/// </summary>
public sealed record BrandProfile(
    Guid Id,
    Guid WorkspaceId,
    Guid? ParentProfileId,
    string Kind,
    string DisplayName,
    string CanonicalBrandName,
    string? CanonicalDomain,
    string? PrimaryCtaText,
    string? PrimaryCtaUrl,
    JsonElement StylometricsJson,
    JsonElement VoiceJson,
    Guid? BrandSiteCrawlRunId,
    DateTimeOffset? BrandSiteCrawledAt,
    int Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonElement? BrandDesignTokensJson = null);

/// <summary>Creates or updates the workspace's base Brand Profile (kind = brand_base).</summary>
public sealed record UpsertBrandProfileCommand(
    string DisplayName,
    string CanonicalBrandName,
    string? CanonicalDomain = null,
    string? PrimaryCtaText = null,
    string? PrimaryCtaUrl = null,
    JsonElement? StylometricsJson = null,
    JsonElement? VoiceJson = null,
    Guid? BrandSiteCrawlRunId = null,
    DateTimeOffset? BrandSiteCrawledAt = null,
    JsonElement? BrandDesignTokensJson = null);

/// <summary>One deterministic brand policy or lexicon rule enforced by UnifiedCopyGuardrail.</summary>
public sealed record BrandPolicyRule(
    Guid Id,
    Guid WorkspaceId,
    Guid BrandProfileId,
    string RuleType,
    string? PlatformScope,
    string Pattern,
    string? ReplacementOrHint,
    string Severity,
    bool IsActive,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateBrandPolicyRuleCommand(
    Guid BrandProfileId,
    string RuleType,
    string Pattern,
    string? PlatformScope = null,
    string? ReplacementOrHint = null,
    string Severity = BrandPolicySeverities.Blocker);

/// <summary>One verified or draft brand claim/fact grounded in a crawl source or manual entry.</summary>
public sealed record BrandFact(
    Guid Id,
    Guid WorkspaceId,
    Guid BrandProfileId,
    string Category,
    string ClaimText,
    string? SourceUrl,
    Guid? SourceCrawlRunId,
    string? SourcePageId,
    string? SourceDigest,
    string Status,
    Guid? ApprovedByUserId,
    DateTimeOffset? ApprovedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record CreateBrandFactCommand(
    Guid BrandProfileId,
    string Category,
    string ClaimText,
    string? SourceUrl = null,
    Guid? SourceCrawlRunId = null,
    string? SourcePageId = null,
    string? SourceDigest = null,
    DateTimeOffset? ExpiresAt = null);

public sealed record UpdateBrandFactStatusCommand(string Status, Guid? ActorUserId = null);

public static class BrandProfileKinds
{
    public const string BrandBase = "brand_base";
    public const string PersonaOverride = "persona_override";

    public static IReadOnlyList<string> All { get; } = [BrandBase, PersonaOverride];
}

public static class BrandPolicyRuleTypes
{
    public const string BannedRegex = "banned_regex";
    public const string BannedPhrase = "banned_phrase";
    public const string CanonicalSpelling = "canonical_spelling";
    public const string ApprovedUrlPrefix = "approved_url_prefix";
    public const string MandatoryDisclaimer = "mandatory_disclaimer";
    public const string StylometricBound = "stylometric_bound";

    public static IReadOnlyList<string> All { get; } =
    [
        BannedRegex,
        BannedPhrase,
        CanonicalSpelling,
        ApprovedUrlPrefix,
        MandatoryDisclaimer,
        StylometricBound,
    ];
}

public static class BrandPolicySeverities
{
    public const string Blocker = "blocker";
    public const string Warning = "warning";

    public static IReadOnlyList<string> All { get; } = [Blocker, Warning];
}

public static class BrandPolicyPlatforms
{
    public static IReadOnlyList<string> All { get; } =
    [
        "linkedin",
        "facebook",
        "instagram",
        "youtube",
        "google_business",
        "meta_ads",
        "google_ads",
    ];
}

public static class BrandFactCategories
{
    public const string ProductSpec = "product_spec";
    public const string Pricing = "pricing";
    public const string Metric = "metric";
    public const string Testimonial = "testimonial";
    public const string Faq = "faq";
    public const string Legal = "legal";

    public static IReadOnlyList<string> All { get; } =
    [
        ProductSpec,
        Pricing,
        Metric,
        Testimonial,
        Faq,
        Legal,
    ];
}

public static class BrandFactStatuses
{
    public const string Draft = "draft";
    public const string Approved = "approved";
    public const string Deprecated = "deprecated";

    public static IReadOnlyList<string> All { get; } = [Draft, Approved, Deprecated];
}

/// <summary>Deterministic bounds matching migration 0136's CHECK constraints.</summary>
public static class BrandBrainLimits
{
    public const int MaxNameCharacters = 120;
    public const int MaxDomainCharacters = 255;
    public const int MaxCtaTextCharacters = 200;
    public const int MaxCtaUrlCharacters = 255;
    public const int MaxRulePatternCharacters = 500;
    public const int MaxRuleHintCharacters = 500;
    public const int MaxFactClaimCharacters = 2000;
    public const int MaxSourceUrlCharacters = 1000;
    public const int MaxSourcePageIdCharacters = 128;
    public const int MaxSourceDigestCharacters = 128;

    private static readonly TimeSpan RegexValidationTimeout = TimeSpan.FromMilliseconds(250);

    public static string? ProfileProblem(UpsertBrandProfileCommand? command)
    {
        if (command is null) return "A brand profile is required.";
        if (RequiredTextProblem(command.DisplayName, "Display name", MaxNameCharacters) is { } display) return display;
        if (RequiredTextProblem(command.CanonicalBrandName, "Canonical brand name", MaxNameCharacters) is { } brand) return brand;
        if (OptionalTextProblem(command.CanonicalDomain, "Canonical domain", MaxDomainCharacters) is { } domain) return domain;
        if (OptionalTextProblem(command.PrimaryCtaText, "Primary CTA text", MaxCtaTextCharacters) is { } ctaText) return ctaText;
        if (OptionalTextProblem(command.PrimaryCtaUrl, "Primary CTA URL", MaxCtaUrlCharacters) is { } ctaUrl) return ctaUrl;
        if (command.StylometricsJson is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object) })
            return "Stylometrics JSON must be a JSON object.";
        if (command.VoiceJson is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object) })
            return "Voice JSON must be a JSON object.";
        if (command.BrandDesignTokensJson is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } designJson)
        {
            if (designJson.ValueKind != JsonValueKind.Object)
                return "Brand design tokens JSON must be a JSON object.";
            if (designJson.EnumerateObject().MoveNext())
            {
                if (!BrandDesignTokens.TryParse(designJson, out var tokens, out var parseError))
                    return parseError;
                var violations = WcagContrast.ValidateDesignTokens(tokens);
                if (violations.Count > 0)
                    return string.Join(" ", violations.Select(v => v.Message));
            }
        }
        return null;
    }

    public static string? PolicyRuleProblem(CreateBrandPolicyRuleCommand? command)
    {
        if (command is null) return "A policy rule is required.";
        if (command.BrandProfileId == Guid.Empty) return "A brand profile id is required.";
        if (!BrandPolicyRuleTypes.All.Contains(command.RuleType))
            return $"Rule type must be one of: {string.Join(", ", BrandPolicyRuleTypes.All)}.";
        if (command.PlatformScope is not null && !BrandPolicyPlatforms.All.Contains(command.PlatformScope))
            return $"Platform scope must be one of: {string.Join(", ", BrandPolicyPlatforms.All)}.";
        if (RequiredTextProblem(command.Pattern, "Rule pattern", MaxRulePatternCharacters) is { } pattern) return pattern;
        if (OptionalTextProblem(command.ReplacementOrHint, "Replacement or hint", MaxRuleHintCharacters) is { } hint) return hint;
        if (!BrandPolicySeverities.All.Contains(command.Severity))
            return "Severity must be blocker or warning.";

        if (command.RuleType is BrandPolicyRuleTypes.BannedRegex or BrandPolicyRuleTypes.CanonicalSpelling)
        {
            try
            {
                _ = new Regex(command.Pattern.Trim(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexValidationTimeout);
            }
            catch (ArgumentException ex)
            {
                return $"Rule pattern is not a valid regular expression: {ex.Message}";
            }
        }

        return null;
    }

    public static string? FactProblem(CreateBrandFactCommand? command)
    {
        if (command is null) return "A brand fact is required.";
        if (command.BrandProfileId == Guid.Empty) return "A brand profile id is required.";
        if (!BrandFactCategories.All.Contains(command.Category))
            return $"Category must be one of: {string.Join(", ", BrandFactCategories.All)}.";
        if (string.IsNullOrWhiteSpace(command.ClaimText)) return "Claim text is required.";
        var trimmedClaim = command.ClaimText.Trim();
        if (trimmedClaim.Length > MaxFactClaimCharacters)
            return $"Claim text is at most {MaxFactClaimCharacters} characters.";
        if (trimmedClaim.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t'))
            return "Claim text cannot hold control characters.";
        if (OptionalTextProblem(command.SourceUrl, "Source URL", MaxSourceUrlCharacters) is { } sourceUrl) return sourceUrl;
        if (OptionalTextProblem(command.SourcePageId, "Source page id", MaxSourcePageIdCharacters) is { } pageId) return pageId;
        if (OptionalTextProblem(command.SourceDigest, "Source digest", MaxSourceDigestCharacters) is { } digest) return digest;
        return null;
    }

    public static string? FactStatusProblem(UpdateBrandFactStatusCommand? command)
    {
        if (command is null) return "A fact status is required.";
        return BrandFactStatuses.All.Contains(command.Status)
            ? null
            : $"Fact status must be one of: {string.Join(", ", BrandFactStatuses.All)}.";
    }

    private static string? RequiredTextProblem(string? value, string label, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return $"{label} is required.";
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength) return $"{label} is at most {maxLength} characters.";
        if (trimmed.Any(char.IsControl)) return $"{label} cannot hold control characters.";
        return null;
    }

    private static string? OptionalTextProblem(string? value, string label, int maxLength)
    {
        if (value is null) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > maxLength) return $"{label} is at most {maxLength} characters.";
        if (trimmed.Any(char.IsControl)) return $"{label} cannot hold control characters.";
        return null;
    }
}
