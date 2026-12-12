using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Video;

/// <summary>
/// Deterministic storyboard copy validator: checks built-in standing copy rules (all Unicode em/en/banned dashes,
/// hyphen-as-dash, and whole-word SMB/SMBs) via <see cref="UnifiedCopyGuardrail"/> together with the workspace's
/// active <see cref="BrandPolicyRule"/> items, emitting exact field paths for immediate editor feedback and render gating.
/// </summary>
public sealed class VideoGuardrailValidator(IBrandBrainStore? brand = null)
{
    private const string SmbPattern = @"\bSMBs?\b";
    private static readonly TimeSpan PolicyRegexTimeout = TimeSpan.FromMilliseconds(250);

    private static readonly BrandPolicyRule BuiltInSmbRule = new(
        Guid.Empty,
        Guid.Empty,
        Guid.Empty,
        BrandPolicyRuleTypes.BannedRegex,
        null,
        SmbPattern,
        "Say \"small businesses\" instead of \"SMB\" or \"SMBs\".",
        BrandPolicySeverities.Blocker,
        true,
        DateTimeOffset.UnixEpoch,
        DateTimeOffset.UnixEpoch);

    public async Task<Result<GuardrailReportDto>> ValidateForWorkspaceAsync(
        Guid workspaceId,
        VideoStoryboardDto storyboard,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(storyboard);
        var loaded = await LoadWorkspacePolicyAsync(workspaceId, ct).ConfigureAwait(false);
        if (!loaded.IsSuccess)
            return Result<GuardrailReportDto>.Failure(loaded.Error!, loaded.ErrorCode!);

        var (activeProfile, activeRules) = loaded.Value;
        return Result<GuardrailReportDto>.Success(ValidateStoryboard(storyboard, activeProfile, activeRules));
    }

    public async Task<Result<GuardrailReportDto>> ValidateFieldsAsync(
        Guid workspaceId,
        IReadOnlyList<(string FieldPath, string Text)> fields,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fields);
        var loaded = await LoadWorkspacePolicyAsync(workspaceId, ct).ConfigureAwait(false);
        if (!loaded.IsSuccess)
            return Result<GuardrailReportDto>.Failure(loaded.Error!, loaded.ErrorCode!);

        var (activeProfile, rules) = loaded.Value;
        var activeRules = PrepareRules(rules);
        var canonicalBrandName = activeProfile?.CanonicalBrandName;
        var issues = new List<GuardrailIssueDto>();

        foreach (var (fieldPath, text) in fields)
        {
            if (string.IsNullOrEmpty(text)) continue;
            EvaluateField(fieldPath, text, canonicalBrandName, activeRules, issues);
        }

        var errorCount = issues.Count(i => !string.Equals(i.Severity, BrandPolicySeverities.Warning, StringComparison.OrdinalIgnoreCase));
        var warningCount = issues.Count - errorCount;
        return Result<GuardrailReportDto>.Success(new GuardrailReportDto(errorCount == 0, errorCount, warningCount, issues));
    }

    private async Task<Result<(BrandProfile? Profile, IReadOnlyList<BrandPolicyRule> Rules)>> LoadWorkspacePolicyAsync(
        Guid workspaceId,
        CancellationToken ct)
    {
        if (brand is null)
            return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Success((null, []));

        var profile = await brand.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
        {
            return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Failure(
                $"Brand Brain could not be read, so copy validation failed closed: {profile.Error}",
                profile.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        }

        var activeProfile = profile.IsSuccess ? profile.Value : null;
        var rules = await brand.ListPolicyRulesAsync(workspaceId, activeProfile?.Id, activeOnly: true, ct).ConfigureAwait(false);
        if (!rules.IsSuccess)
        {
            return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Failure(
                $"Brand policy rules could not be read, so copy validation failed closed: {rules.Error}",
                rules.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
        }

        return Result<(BrandProfile?, IReadOnlyList<BrandPolicyRule>)>.Success((activeProfile, rules.Value ?? []));
    }

    public static GuardrailReportDto ValidateStoryboard(
        VideoStoryboardDto storyboard,
        IReadOnlyList<BrandPolicyRule> rules) =>
        ValidateStoryboard(storyboard, profile: null, rules);

    public static GuardrailReportDto ValidateStoryboard(
        VideoStoryboardDto storyboard,
        BrandProfile? profile,
        IReadOnlyList<BrandPolicyRule> rules)
    {
        ArgumentNullException.ThrowIfNull(storyboard);
        var activeRules = PrepareRules(rules ?? []);
        var canonicalBrandName = profile?.CanonicalBrandName;
        var issues = new List<GuardrailIssueDto>();

        foreach (var (fieldPath, text) in ExtractFields(storyboard))
        {
            if (string.IsNullOrEmpty(text)) continue;
            EvaluateField(fieldPath, text, canonicalBrandName, activeRules, issues);
        }

        var errorCount = issues.Count(i => !string.Equals(i.Severity, BrandPolicySeverities.Warning, StringComparison.OrdinalIgnoreCase));
        var warningCount = issues.Count - errorCount;
        return new GuardrailReportDto(errorCount == 0, errorCount, warningCount, issues);
    }

    private static List<BrandPolicyRule> PrepareRules(IReadOnlyList<BrandPolicyRule> rules)
    {
        var applicable = rules
            .Where(r => r.IsActive
                && (r.PlatformScope is null || string.Equals(r.PlatformScope, PostPlatforms.YouTube, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        var hasSmbRule = applicable.Any(r =>
            string.Equals(r.RuleType, BrandPolicyRuleTypes.BannedRegex, StringComparison.Ordinal)
            && string.Equals(r.Pattern.Trim(), SmbPattern, StringComparison.Ordinal)
            && string.Equals(r.Severity, BrandPolicySeverities.Blocker, StringComparison.OrdinalIgnoreCase));

        if (!hasSmbRule)
            applicable.Add(BuiltInSmbRule);

        return applicable;
    }

    private static IEnumerable<(string FieldPath, string Text)> ExtractFields(VideoStoryboardDto storyboard)
    {
        yield return ("title", storyboard.Title);
        yield return ("description", storyboard.Description);

        var tags = storyboard.Tags;
        if (tags is not null)
        {
            for (var i = 0; i < tags.Count; i++)
            {
                if (!string.IsNullOrEmpty(tags[i]))
                    yield return ($"tags[{i}]", tags[i]);
            }
        }

        var scenes = storyboard.Scenes;
        if (scenes is null) yield break;

        for (var i = 0; i < scenes.Count; i++)
        {
            var scene = scenes[i];
            if (scene is null) continue;
            if (!string.IsNullOrEmpty(scene.ChapterTitle))
                yield return ($"scenes[{i}].chapterTitle", scene.ChapterTitle);
            if (!string.IsNullOrEmpty(scene.NarrationText))
                yield return ($"scenes[{i}].narrationText", scene.NarrationText);
            if (!string.IsNullOrEmpty(scene.TitleOverlay))
                yield return ($"scenes[{i}].titleOverlay", scene.TitleOverlay);
            if (!string.IsNullOrEmpty(scene.ShortHookHint))
                yield return ($"scenes[{i}].shortHookHint", scene.ShortHookHint);

            if (scene.Layers is null) continue;
            for (var j = 0; j < scene.Layers.Count; j++)
            {
                var layer = scene.Layers[j];
                if (layer is null) continue;
                var layerText = layer.Text;
                if (!string.IsNullOrEmpty(layerText))
                    yield return ($"scenes[{i}].layers[{j}].text", layerText);
            }
        }
    }

    private static void EvaluateField(
        string fieldPath,
        string text,
        string? canonicalBrandName,
        IReadOnlyList<BrandPolicyRule> rules,
        List<GuardrailIssueDto> issues)
    {
        // Reuse UnifiedCopyGuardrail's universal dash and hyphen-as-dash checks without duplicating dash tables.
        var universal = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput(PostPlatforms.YouTube, fieldPath, text),
            WorkspaceBrandPolicy.Empty);

        foreach (var violation in universal.Violations)
        {
            issues.Add(new GuardrailIssueDto(
                Field: violation.Field,
                Severity: NormalizeSeverity(violation.Severity),
                Code: violation.Code,
                Message: violation.Message,
                RuleId: null,
                Suggestion: "Use a comma, a colon, or a full stop instead."));
        }

        foreach (var rule in rules)
        {
            switch (rule.RuleType)
            {
                case BrandPolicyRuleTypes.BannedRegex:
                    EvaluateRegexRule(rule, fieldPath, text, issues);
                    break;

                case BrandPolicyRuleTypes.BannedPhrase:
                    if (text.Contains(rule.Pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        var message = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                            ? $"Banned phrase \"{rule.Pattern}\" is not allowed."
                            : rule.ReplacementOrHint;
                        issues.Add(new GuardrailIssueDto(
                            Field: fieldPath,
                            Severity: NormalizeSeverity(rule.Severity),
                            Code: CopyViolationCodes.BannedPhrase,
                            Message: message,
                            RuleId: RuleIdOrNull(rule.Id),
                            Suggestion: rule.ReplacementOrHint));
                    }
                    break;

                case BrandPolicyRuleTypes.CanonicalSpelling:
                    EvaluateCanonicalSpellingRule(rule, canonicalBrandName, fieldPath, text, issues);
                    break;

                case BrandPolicyRuleTypes.MandatoryDisclaimer:
                    if (string.Equals(fieldPath, "description", StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(text)
                        && !text.Contains(rule.Pattern, StringComparison.Ordinal))
                    {
                        var message = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                            ? $"Mandatory disclaimer missing: \"{rule.Pattern}\"."
                            : rule.ReplacementOrHint;
                        issues.Add(new GuardrailIssueDto(
                            Field: fieldPath,
                            Severity: NormalizeSeverity(rule.Severity),
                            Code: CopyViolationCodes.MissingDisclaimer,
                            Message: message,
                            RuleId: RuleIdOrNull(rule.Id),
                            Suggestion: rule.ReplacementOrHint ?? rule.Pattern));
                    }
                    break;
            }
        }
    }

    private static void EvaluateRegexRule(
        BrandPolicyRule rule,
        string fieldPath,
        string text,
        List<GuardrailIssueDto> issues)
    {
        try
        {
            var regex = new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PolicyRegexTimeout);
            if (!regex.IsMatch(text)) return;

            var message = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                ? $"Text matched banned pattern \"{rule.Pattern}\"."
                : rule.ReplacementOrHint;
            issues.Add(new GuardrailIssueDto(
                Field: fieldPath,
                Severity: NormalizeSeverity(rule.Severity),
                Code: CopyViolationCodes.BannedRegex,
                Message: message,
                RuleId: RuleIdOrNull(rule.Id),
                Suggestion: rule.ReplacementOrHint));
        }
        catch (RegexMatchTimeoutException)
        {
            issues.Add(new GuardrailIssueDto(
                Field: fieldPath,
                Severity: BrandPolicySeverities.Blocker,
                Code: CopyViolationCodes.RegexTimeout,
                Message: "A brand policy check timed out and failed closed.",
                RuleId: RuleIdOrNull(rule.Id)));
        }
        catch (ArgumentException)
        {
            issues.Add(new GuardrailIssueDto(
                Field: fieldPath,
                Severity: BrandPolicySeverities.Blocker,
                Code: CopyViolationCodes.RegexTimeout,
                Message: "A stored brand policy pattern is invalid and failed closed.",
                RuleId: RuleIdOrNull(rule.Id)));
        }
    }

    private static void EvaluateCanonicalSpellingRule(
        BrandPolicyRule rule,
        string? canonicalBrandName,
        string fieldPath,
        string text,
        List<GuardrailIssueDto> issues)
    {
        if (string.IsNullOrWhiteSpace(canonicalBrandName)) return;

        try
        {
            var regex = new Regex(rule.Pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PolicyRegexTimeout);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (Match match in regex.Matches(text))
            {
                if (string.Equals(match.Value, canonicalBrandName, StringComparison.Ordinal) || !seen.Add(match.Value))
                    continue;

                var hint = string.IsNullOrWhiteSpace(rule.ReplacementOrHint)
                    ? $"Write {canonicalBrandName}, exactly so."
                    : rule.ReplacementOrHint;
                issues.Add(new GuardrailIssueDto(
                    Field: fieldPath,
                    Severity: NormalizeSeverity(rule.Severity),
                    Code: CopyViolationCodes.CanonicalSpelling,
                    Message: $"It spells the company \"{match.Value}\". {hint}",
                    RuleId: RuleIdOrNull(rule.Id),
                    Suggestion: canonicalBrandName));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            issues.Add(new GuardrailIssueDto(
                Field: fieldPath,
                Severity: BrandPolicySeverities.Blocker,
                Code: CopyViolationCodes.RegexTimeout,
                Message: "A canonical spelling check timed out and failed closed.",
                RuleId: RuleIdOrNull(rule.Id)));
        }
        catch (ArgumentException)
        {
            issues.Add(new GuardrailIssueDto(
                Field: fieldPath,
                Severity: BrandPolicySeverities.Blocker,
                Code: CopyViolationCodes.RegexTimeout,
                Message: "A stored canonical spelling pattern is invalid and failed closed.",
                RuleId: RuleIdOrNull(rule.Id)));
        }
    }

    private static string NormalizeSeverity(string? severity) =>
        string.Equals(severity, BrandPolicySeverities.Warning, StringComparison.OrdinalIgnoreCase)
            ? BrandPolicySeverities.Warning
            : BrandPolicySeverities.Blocker;

    private static Guid? RuleIdOrNull(Guid id) => id == Guid.Empty ? null : id;
}
