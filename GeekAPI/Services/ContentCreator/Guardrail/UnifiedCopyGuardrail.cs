using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.Guardrail;

/// <summary>One field evaluated by <see cref="UnifiedCopyGuardrail"/>.</summary>
public sealed record CopyGuardrailInput(
    string Platform,
    string Field,
    string Text,
    bool RequireCanonicalBrandName = false,
    bool EnforcePiiChecks = false,
    bool EnforceLinkAllowlist = false);

/// <summary>Workspace-scoped Brand Brain rules passed into <see cref="UnifiedCopyGuardrail"/>.</summary>
public sealed record WorkspaceBrandPolicy(
    string? CanonicalBrandName,
    IReadOnlyList<BrandPolicyRule> Rules)
{
    public static WorkspaceBrandPolicy Empty { get; } = new(null, []);

    public static WorkspaceBrandPolicy FromBrandBrain(BrandProfile? profile, IReadOnlyList<BrandPolicyRule>? rules) =>
        new(profile?.CanonicalBrandName, rules ?? []);

    /// <summary>Default policy matching Geek @ Your Spot LLC's operator workspace rules seeded by migration 0136.</summary>
    public static WorkspaceBrandPolicy OperatorDefault(Guid workspaceId = default, Guid brandProfileId = default) => new(
        "Geek @ Your Spot",
        [
            new BrandPolicyRule(
                Guid.Empty, workspaceId, brandProfileId, BrandPolicyRuleTypes.BannedRegex, null,
                @"\bSMBs?\b", "Say small businesses.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new BrandPolicyRule(
                Guid.Empty, workspaceId, brandProfileId, BrandPolicyRuleTypes.BannedPhrase, null,
                "hypothetical", "Mark a made-up person as an example inside the sentence instead.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new BrandPolicyRule(
                Guid.Empty, workspaceId, brandProfileId, BrandPolicyRuleTypes.CanonicalSpelling, null,
                @"geek\s*@\s*your\s*spot|geek\s+at\s+your\s+spot|geekatyourspot(?!\.com\b)",
                "Write Geek @ Your Spot, exactly so.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new BrandPolicyRule(
                Guid.Empty, workspaceId, brandProfileId, BrandPolicyRuleTypes.ApprovedUrlPrefix, null,
                "geekatyourspot.com", "Approved brand domain.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        ]);
}

/// <summary>Machine-readable violation emitted by <see cref="UnifiedCopyGuardrail"/>.</summary>
public sealed record CopyViolation(string Code, string Severity, string Field, string Message);

/// <summary>Signed deterministic validation report persisted with drafts and verified before publishing.</summary>
public sealed record CopyValidationReport(
    string SchemaVersion,
    bool Passed,
    string ContentHash,
    DateTimeOffset EvaluatedAtUtc,
    IReadOnlyList<CopyViolation> Violations);

public static class CopyViolationCodes
{
    public const string DashCharacter = "DASH_CHARACTER";
    public const string HyphenAsDash = "HYPHEN_AS_DASH";
    public const string PlatformCharLimit = "PLATFORM_CHAR_LIMIT";
    public const string FieldWordLimit = "FIELD_WORD_LIMIT";
    public const string BannedRegex = "BANNED_REGEX";
    public const string BannedPhrase = "BANNED_PHRASE";
    public const string CanonicalSpelling = "CANONICAL_SPELLING";
    public const string MissingBrandName = "MISSING_BRAND_NAME";
    public const string MissingDisclaimer = "MISSING_DISCLAIMER";
    public const string UnapprovedLink = "UNAPPROVED_LINK";
    public const string InstagramLink = "INSTAGRAM_LINK";
    public const string PiiDetected = "PII_DETECTED";
    public const string RegexTimeout = "REGEX_TIMEOUT";
}

/// <summary>
/// Pure, synchronous, zero-LLM deterministic copy guardrail engine. Evaluates platform-universal structural checks
/// (dashes, limits, optional PII and link allowlist) combined with workspace-scoped Brand Brain policy rules.
/// Every regex runs with a bounded timeout and fails closed on <see cref="RegexMatchTimeoutException"/>.
/// </summary>
public static partial class UnifiedCopyGuardrail
{
    public const string SchemaVersion = "copy-guardrail.v1";

    public const int MaxHeadlineCharacters = 60;
    public const int MaxHeadlineWords = 8;
    public const int MaxCalloutCharacters = 28;
    public const int MaxCalloutWords = 4;
    public const int MaxYouTubeTitleCharacters = 100;
    public const int MaxYouTubeDescriptionCharacters = 5000;

    private const int BuiltInRegexTimeoutMs = 250;
    private static readonly TimeSpan PolicyRegexTimeout = TimeSpan.FromMilliseconds(250);

    /// <summary>All 12 Unicode dash codepoints plus minus sign, pinned to contracts/copy-guardrails/v1.json.</summary>
    public static readonly char[] BannedDashes =
    [
        '\u2010', '\u2011', '\u2012', '\u2013', '\u2014', '\u2015',
        '\u2E3A', '\u2E3B', '\uFE58', '\uFE63', '\uFF0D', '\u2212',
    ];

    [GeneratedRegex(@"(?:https?://|www\.)[^\s<>""')]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, BuiltInRegexTimeoutMs)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, BuiltInRegexTimeoutMs)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"(?<!\d)(?:\+?1[-.\s]?)?(?:\(\d{3}\)|\d{3})[-.\s]\d{3}[-.\s]\d{4}(?!\d)", RegexOptions.CultureInvariant, BuiltInRegexTimeoutMs)]
    private static partial Regex PhonePattern();

    [GeneratedRegex(@"\b(?:P\.?\s*O\.?\s*Box\s+\d+|\d{1,5}\s+[A-Za-z0-9.\s]{2,40}\s+(?:Street|St|Avenue|Ave|Road|Rd|Boulevard|Blvd|Drive|Dr|Lane|Ln|Court|Ct|Way|Parkway|Pkwy)\.?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, BuiltInRegexTimeoutMs)]
    private static partial Regex StreetAddressPattern();

    public static int? MaxCharactersFor(string field, string platform) => field switch
    {
        "bodyText" => platform switch
        {
            PostPlatforms.Instagram => 2200,
            PostPlatforms.GoogleBusiness => 1500,
            PostPlatforms.Threads => 500,
            PostPlatforms.LinkedIn => 3000,
            PostPlatforms.Facebook => 3000,
            PostPlatforms.YouTube => MaxYouTubeDescriptionCharacters,
            _ => null,
        },
        "headline" => MaxHeadlineCharacters,
        "callout" => MaxCalloutCharacters,
        "youtubeTitle" => MaxYouTubeTitleCharacters,
        _ => null,
    };

    public static int? MaxWordsFor(string field) => field switch
    {
        "headline" => MaxHeadlineWords,
        "callout" => MaxCalloutWords,
        _ => null,
    };

    public static string ComputeContentHash(string platform, string field, string text)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
        var payload = $"{platform}\0{field}\0{normalized}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"sha256:{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    public static CopyValidationReport Evaluate(
        CopyGuardrailInput input,
        WorkspaceBrandPolicy? policy = null,
        DateTimeOffset? evaluatedAtUtc = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var activePolicy = policy ?? WorkspaceBrandPolicy.Empty;
        var text = input.Text ?? "";
        var violations = new List<CopyViolation>();

        CheckUniversalRules(input, text, violations);
        CheckBrandPolicyRules(input, text, activePolicy, violations);

        if (input.EnforcePiiChecks)
            CheckPii(input.Field, text, violations);

        if (input.EnforceLinkAllowlist)
            CheckLinks(input.Platform, input.Field, text, activePolicy.Rules, violations);

        var passed = violations.All(v => !string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal));
        return new CopyValidationReport(
            SchemaVersion,
            passed,
            ComputeContentHash(input.Platform, input.Field, text),
            evaluatedAtUtc ?? DateTimeOffset.UtcNow,
            violations);
    }

    private static void CheckUniversalRules(CopyGuardrailInput input, string text, List<CopyViolation> violations)
    {
        if (text.IndexOfAny(BannedDashes) >= 0)
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.DashCharacter,
                BrandPolicySeverities.Blocker,
                input.Field,
                "It has a dash character. Use a comma, a colon or a full stop instead."));
        }

        if (text.Contains(" - ", StringComparison.Ordinal) || text.Contains("--", StringComparison.Ordinal))
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.HyphenAsDash,
                BrandPolicySeverities.Blocker,
                input.Field,
                "It uses a hyphen as a dash. Use a comma, a colon or a full stop instead."));
        }

        if (MaxCharactersFor(input.Field, input.Platform) is { } maxChars && text.Length > maxChars)
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.PlatformCharLimit,
                BrandPolicySeverities.Blocker,
                input.Field,
                $"It is {text.Length} characters; at most {maxChars} fit."));
        }

        if (MaxWordsFor(input.Field) is { } maxWords)
        {
            var words = CountWords(text);
            if (words > maxWords)
            {
                violations.Add(new CopyViolation(
                    CopyViolationCodes.FieldWordLimit,
                    BrandPolicySeverities.Blocker,
                    input.Field,
                    $"It is {words} words; at most {maxWords} fit."));
            }
        }
    }

    private static void CheckBrandPolicyRules(
        CopyGuardrailInput input,
        string text,
        WorkspaceBrandPolicy policy,
        List<CopyViolation> violations)
    {
        foreach (var rule in policy.Rules)
        {
            if (!rule.IsActive) continue;
            if (rule.PlatformScope is not null && !string.Equals(rule.PlatformScope, input.Platform, StringComparison.OrdinalIgnoreCase))
                continue;

            switch (rule.RuleType)
            {
                case BrandPolicyRuleTypes.BannedRegex:
                    EvaluateRegexRule(rule, input.Field, text, CopyViolationCodes.BannedRegex, violations);
                    break;

                case BrandPolicyRuleTypes.BannedPhrase:
                    if (text.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        var hint = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                            ? $"Banned phrase \"{rule.Pattern}\" is not allowed."
                            : rule.ReplacementOrHint;
                        violations.Add(new CopyViolation(CopyViolationCodes.BannedPhrase, rule.Severity, input.Field, hint));
                    }
                    break;

                case BrandPolicyRuleTypes.CanonicalSpelling:
                    EvaluateCanonicalSpelling(rule, policy.CanonicalBrandName, input.Field, text, violations);
                    break;

                case BrandPolicyRuleTypes.MandatoryDisclaimer:
                    if (!string.IsNullOrWhiteSpace(text)
                        && string.Equals(input.Field, "bodyText", StringComparison.Ordinal)
                        && !text.Contains(rule.Pattern, StringComparison.Ordinal))
                    {
                        var hint = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                            ? $"Mandatory disclaimer missing: \"{rule.Pattern}\"."
                            : rule.ReplacementOrHint;
                        violations.Add(new CopyViolation(CopyViolationCodes.MissingDisclaimer, rule.Severity, input.Field, hint));
                    }
                    break;
            }
        }

        if (input.RequireCanonicalBrandName
            && string.Equals(input.Field, "bodyText", StringComparison.Ordinal)
            && !string.IsNullOrWhiteSpace(text)
            && !string.IsNullOrWhiteSpace(policy.CanonicalBrandName)
            && !text.Contains(policy.CanonicalBrandName, StringComparison.Ordinal))
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.MissingBrandName,
                BrandPolicySeverities.Blocker,
                input.Field,
                $"The caption does not name {policy.CanonicalBrandName}."));
        }
    }

    private static void EvaluateRegexRule(
        BrandPolicyRule rule,
        string field,
        string text,
        string code,
        List<CopyViolation> violations)
    {
        try
        {
            var regex = new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PolicyRegexTimeout);
            if (regex.IsMatch(text))
            {
                var hint = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                    ? $"Text matched banned pattern \"{rule.Pattern}\"."
                    : rule.ReplacementOrHint;
                violations.Add(new CopyViolation(code, rule.Severity, field, hint));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.RegexTimeout,
                BrandPolicySeverities.Blocker,
                field,
                "A brand policy check timed out and failed closed."));
        }
        catch (ArgumentException)
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.RegexTimeout,
                BrandPolicySeverities.Blocker,
                field,
                "A stored brand policy pattern is invalid and failed closed."));
        }
    }

    private static void EvaluateCanonicalSpelling(
        BrandPolicyRule rule,
        string? canonicalBrandName,
        string field,
        string text,
        List<CopyViolation> violations)
    {
        if (string.IsNullOrWhiteSpace(canonicalBrandName)) return;

        try
        {
            var regex = new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PolicyRegexTimeout);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in regex.Matches(text))
            {
                if (!string.Equals(match.Value, canonicalBrandName, StringComparison.Ordinal) && seen.Add(match.Value))
                {
                    var hint = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                        ? $"Write {canonicalBrandName}, exactly so."
                        : rule.ReplacementOrHint;
                    violations.Add(new CopyViolation(
                        CopyViolationCodes.CanonicalSpelling,
                        rule.Severity,
                        field,
                        $"It spells the company \"{match.Value}\". {hint}"));
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.RegexTimeout,
                BrandPolicySeverities.Blocker,
                field,
                "A canonical spelling check timed out and failed closed."));
        }
        catch (ArgumentException)
        {
            violations.Add(new CopyViolation(
                CopyViolationCodes.RegexTimeout,
                BrandPolicySeverities.Blocker,
                field,
                "A stored canonical spelling pattern is invalid and failed closed."));
        }
    }

    private static void CheckPii(string field, string text, List<CopyViolation> violations)
    {
        try
        {
            if (EmailPattern().IsMatch(text))
                violations.Add(new CopyViolation(CopyViolationCodes.PiiDetected, BrandPolicySeverities.Blocker, field, "Remove email addresses from social copy."));
            if (PhonePattern().IsMatch(text))
                violations.Add(new CopyViolation(CopyViolationCodes.PiiDetected, BrandPolicySeverities.Blocker, field, "Remove phone numbers from social copy."));
            if (StreetAddressPattern().IsMatch(text))
                violations.Add(new CopyViolation(CopyViolationCodes.PiiDetected, BrandPolicySeverities.Blocker, field, "Remove street addresses from social copy."));
        }
        catch (RegexMatchTimeoutException)
        {
            violations.Add(new CopyViolation(CopyViolationCodes.RegexTimeout, BrandPolicySeverities.Blocker, field, "PII check timed out and failed closed."));
        }
    }

    private static void CheckLinks(
        string platform,
        string field,
        string text,
        IReadOnlyList<BrandPolicyRule> rules,
        List<CopyViolation> violations)
    {
        var allowedPrefixes = rules
            .Where(r => r.IsActive && string.Equals(r.RuleType, BrandPolicyRuleTypes.ApprovedUrlPrefix, StringComparison.Ordinal))
            .Select(r => NormalizeLink(r.Pattern))
            .Where(p => p.Length > 0)
            .ToList();

        try
        {
            foreach (Match match in UrlPattern().Matches(text))
            {
                if (string.Equals(platform, PostPlatforms.Instagram, StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add(new CopyViolation(
                        CopyViolationCodes.InstagramLink,
                        BrandPolicySeverities.Blocker,
                        field,
                        "Instagram captions cannot carry clickable URLs."));
                    continue;
                }

                var normalized = NormalizeLink(match.Value);
                var permitted = allowedPrefixes.Any(prefix =>
                    normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                    || normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase));
                if (!permitted)
                {
                    violations.Add(new CopyViolation(
                        CopyViolationCodes.UnapprovedLink,
                        BrandPolicySeverities.Blocker,
                        field,
                        $"Unapproved link \"{match.Value}\" is not in the workspace's approved URL allowlist."));
                }
            }
        }
        catch (RegexMatchTimeoutException)
        {
            violations.Add(new CopyViolation(CopyViolationCodes.RegexTimeout, BrandPolicySeverities.Blocker, field, "Link check timed out and failed closed."));
        }
    }

    private static string NormalizeLink(string raw)
    {
        var trimmed = raw.Trim().TrimEnd('.', ',', ';', ')', ']');
        if (trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[8..];
        else if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[7..];
        if (trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) trimmed = trimmed[4..];
        return trimmed.TrimEnd('/');
    }

    private static int CountWords(string text) =>
        string.IsNullOrWhiteSpace(text)
            ? 0
            : text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}
