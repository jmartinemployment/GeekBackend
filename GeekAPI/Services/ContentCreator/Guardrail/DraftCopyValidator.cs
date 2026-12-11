using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.Guardrail;

/// <summary>
/// Evaluates a draft's copy fields against <see cref="UnifiedCopyGuardrail"/> using the workspace's active Brand Brain,
/// producing a single deterministic <see cref="CopyValidationReport"/> and SHA-256 content hash covering every editable
/// content field (<c>body_text</c>, <c>title</c>, <c>callout</c>, <c>media_id</c>, <c>carousel_slides</c>, <c>link_url</c>).
/// </summary>
public sealed class DraftCopyValidator(IBrandBrainStore? brand = null)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public async Task<Result<CopyValidationReport>> ValidateAsync(
        Guid workspaceId,
        string platform,
        string? title,
        string bodyText,
        string? callout,
        Guid? mediaId,
        JsonElement? carouselSlides,
        string? linkUrl,
        CancellationToken ct = default)
    {
        var policy = WorkspaceBrandPolicy.Empty;
        if (brand is not null)
        {
            var profile = await brand.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
            if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
                return Result<CopyValidationReport>.Failure(
                    $"Brand Brain could not be read, so copy validation failed closed: {profile.Error}",
                    profile.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

            var rules = await brand.ListPolicyRulesAsync(workspaceId, profile.IsSuccess ? profile.Value!.Id : null, activeOnly: true, ct).ConfigureAwait(false);
            if (!rules.IsSuccess)
                return Result<CopyValidationReport>.Failure(
                    $"Brand policy rules could not be read, so copy validation failed closed: {rules.Error}",
                    rules.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

            policy = WorkspaceBrandPolicy.FromBrandBrain(profile.IsSuccess ? profile.Value : null, rules.Value);
        }

        return Result<CopyValidationReport>.Success(Evaluate(platform, title, bodyText, callout, mediaId, carouselSlides, linkUrl, policy));
    }

    public Task<Result<CopyValidationReport>> ValidateDraftAsync(Guid workspaceId, AgentRunDraft draft, CancellationToken ct = default) =>
        ValidateAsync(workspaceId, draft.Platform, draft.Title, draft.BodyText, draft.Callout, draft.MediaId, draft.CarouselSlides, draft.LinkUrl, ct);

    public static CopyValidationReport Evaluate(
        string platform,
        string? title,
        string bodyText,
        string? callout,
        Guid? mediaId,
        JsonElement? carouselSlides,
        string? linkUrl,
        WorkspaceBrandPolicy policy,
        DateTimeOffset? evaluatedAtUtc = null)
    {
        var at = evaluatedAtUtc ?? DateTimeOffset.UtcNow;
        var violations = new List<CopyViolation>();

        var bodyReport = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput(platform, "bodyText", bodyText ?? "", RequireCanonicalBrandName: false, EnforcePiiChecks: true, EnforceLinkAllowlist: false),
            policy,
            at);
        violations.AddRange(bodyReport.Violations);

        if (!string.IsNullOrWhiteSpace(title))
        {
            var titleField = string.Equals(platform, GeekApplication.Models.Publishing.PostPlatforms.YouTube, StringComparison.OrdinalIgnoreCase)
                ? "youtubeTitle"
                : "headline";
            var titleReport = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(platform, titleField, title, RequireCanonicalBrandName: false, EnforcePiiChecks: true, EnforceLinkAllowlist: false),
                policy,
                at);
            violations.AddRange(titleReport.Violations);
        }

        if (!string.IsNullOrWhiteSpace(callout))
        {
            var calloutReport = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(platform, "callout", callout, RequireCanonicalBrandName: false, EnforcePiiChecks: true, EnforceLinkAllowlist: false),
                policy,
                at);
            violations.AddRange(calloutReport.Violations);
        }

        var passed = violations.All(v => !string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal));
        var contentHash = ComputeDraftContentHash(platform, title, bodyText ?? "", callout, mediaId, carouselSlides, linkUrl);
        return new CopyValidationReport(UnifiedCopyGuardrail.SchemaVersion, passed, contentHash, at, violations);
    }

    public static string ComputeDraftContentHash(
        string platform,
        string? title,
        string bodyText,
        string? callout,
        Guid? mediaId,
        JsonElement? carouselSlides,
        string? linkUrl)
    {
        static string Norm(string? s) => (s ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
        var slides = carouselSlides is { ValueKind: not JsonValueKind.Undefined and not JsonValueKind.Null } s
            ? s.GetRawText()
            : "";
        var payload = string.Join('\0',
            platform ?? "",
            Norm(title),
            Norm(bodyText),
            Norm(callout),
            mediaId?.ToString("D") ?? "",
            slides,
            Norm(linkUrl));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return $"sha256:{Convert.ToHexString(bytes).ToLowerInvariant()}";
    }

    public static JsonElement ToJson(CopyValidationReport report) =>
        JsonSerializer.SerializeToElement(report, Web);
}
