using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.DailyPosts;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GeekBackend.Tests.ContentCreator;

/// <summary>
/// Pins UnifiedCopyGuardrail, DailyPostCopyRules, and BrandBrainLimits against contracts/copy-guardrails/v1.json
/// and verifies multi-tenant Brand Brain policy isolation and WorkspaceBrandController route semantics.
/// </summary>
public sealed class UnifiedCopyGuardrailTests
{
    private static readonly Guid OwnerId = Guid.Parse("dddddddd-0000-0000-0000-0000000000a1");
    private static readonly Guid WorkspaceId = Guid.Parse("dddddddd-0000-0000-0000-0000000000a2");
    private static readonly Guid ProfileId = Guid.Parse("dddddddd-0000-0000-0000-0000000000a3");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "contracts", "copy-guardrails", "v1.json")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new InvalidOperationException("contracts/copy-guardrails/v1.json was not found above test output directory.");
    }

    [Fact]
    public void Contract_limits_dashes_and_cases_match_UnifiedCopyGuardrail_and_DailyPostCopyRules()
    {
        var contractPath = Path.Combine(FindRepoRoot(), "contracts", "copy-guardrails", "v1.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(contractPath));
        var root = doc.RootElement;

        Assert.Equal(UnifiedCopyGuardrail.SchemaVersion, root.GetProperty("schemaVersion").GetString());

        var expectedDashCodePoints = root.GetProperty("bannedDashCodePoints")
            .EnumerateArray()
            .Select(el => el.GetInt32())
            .ToArray();
        var actualDashCodePoints = UnifiedCopyGuardrail.BannedDashes.Select(c => (int)c).ToArray();
        Assert.Equal(expectedDashCodePoints, actualDashCodePoints);

        foreach (var entry in root.GetProperty("captionLimits").EnumerateObject())
        {
            var expected = entry.Value.GetInt32();
            Assert.Equal(expected, DailyPostCopyRules.MaxCaptionCharacters(entry.Name));
            Assert.Equal(expected, UnifiedCopyGuardrail.MaxCharactersFor("bodyText", entry.Name));
        }

        foreach (var entry in root.GetProperty("fieldLimits").EnumerateObject())
        {
            var expectedChars = entry.Value.GetProperty("characters").GetInt32();
            var expectedWords = entry.Value.GetProperty("words").GetInt32();
            Assert.Equal(expectedChars, UnifiedCopyGuardrail.MaxCharactersFor(entry.Name, "facebook"));
            Assert.Equal(expectedWords, UnifiedCopyGuardrail.MaxWordsFor(entry.Name));
        }

        var operatorPolicy = WorkspaceBrandPolicy.OperatorDefault(WorkspaceId, ProfileId);
        Assert.Equal(root.GetProperty("operatorBrand").GetString(), operatorPolicy.CanonicalBrandName);

        foreach (var testCase in root.GetProperty("cases").EnumerateArray())
        {
            var id = testCase.GetProperty("id").GetString()!;
            var field = testCase.GetProperty("field").GetString()!;
            var platform = testCase.GetProperty("platform").GetString()!;
            var text = testCase.GetProperty("text").GetString()!;
            if (testCase.TryGetProperty("repeatChar", out var repeatChar) && testCase.TryGetProperty("repeatCount", out var repeatCount))
            {
                text += new string(repeatChar.GetString()![0], repeatCount.GetInt32());
            }

            var expectedCodes = testCase.GetProperty("expectedCodes")
                .EnumerateArray()
                .Select(el => el.GetString()!)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToArray();

            var report = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(platform, field, text, RequireCanonicalBrandName: true),
                operatorPolicy);

            var actualCodes = report.Violations
                .Select(v => v.Code)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(c => c, StringComparer.Ordinal)
                .ToArray();

            Assert.True(
                expectedCodes.SequenceEqual(actualCodes),
                $"Case '{id}': expected [{string.Join(", ", expectedCodes)}] but got [{string.Join(", ", actualCodes)}].");
            Assert.Equal(expectedCodes.Length == 0, report.Passed);
            Assert.StartsWith("sha256:", report.ContentHash, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Non_operator_tenant_uses_its_own_Brand_Brain_policy_without_operator_hardcodes()
    {
        var acmeRules = new List<BrandPolicyRule>
        {
            new(Guid.NewGuid(), WorkspaceId, ProfileId, BrandPolicyRuleTypes.BannedPhrase, null,
                "guaranteed returns", "Do not promise guaranteed returns.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), WorkspaceId, ProfileId, BrandPolicyRuleTypes.MandatoryDisclaimer, "linkedin",
                "Past performance does not guarantee future results.", "Include standard compliance footer.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), WorkspaceId, ProfileId, BrandPolicyRuleTypes.ApprovedUrlPrefix, null,
                "acme.example/blog", null, BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new(Guid.NewGuid(), WorkspaceId, ProfileId, BrandPolicyRuleTypes.BannedPhrase, null,
                "synergy", "Prefer plain words.", BrandPolicySeverities.Warning, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        };
        var policy = new WorkspaceBrandPolicy("Acme Cloud", acmeRules);

        // Tenant is free to say "SMBs" without triggering operator-only rules; warnings alone do not block passing.
        var clean = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput(
                "linkedin",
                "bodyText",
                "Acme Cloud helps SMBs build synergy. Read https://acme.example/blog/q4 today. Past performance does not guarantee future results.",
                RequireCanonicalBrandName: true,
                EnforcePiiChecks: true,
                EnforceLinkAllowlist: true),
            policy);

        Assert.True(clean.Passed);
        var warning = Assert.Single(clean.Violations);
        Assert.Equal(CopyViolationCodes.BannedPhrase, warning.Code);
        Assert.Equal(BrandPolicySeverities.Warning, warning.Severity);

        // Unapproved link, PII, banned phrase, and missing LinkedIn disclaimer all fail closed.
        var bad = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput(
                "linkedin",
                "bodyText",
                "Acme Cloud offers guaranteed returns! Call 555-234-5678 or visit https://evil.example/phish",
                RequireCanonicalBrandName: true,
                EnforcePiiChecks: true,
                EnforceLinkAllowlist: true),
            policy);

        Assert.False(bad.Passed);
        var codes = bad.Violations.Select(v => v.Code).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(CopyViolationCodes.BannedPhrase, codes);
        Assert.Contains(CopyViolationCodes.MissingDisclaimer, codes);
        Assert.Contains(CopyViolationCodes.PiiDetected, codes);
        Assert.Contains(CopyViolationCodes.UnapprovedLink, codes);

        // Instagram forbids even approved URLs inside caption text.
        var igLink = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput("instagram", "bodyText", "Acme Cloud https://acme.example/blog/q4", EnforceLinkAllowlist: true),
            policy);
        Assert.False(igLink.Passed);
        Assert.Contains(igLink.Violations, v => v.Code == CopyViolationCodes.InstagramLink);
    }

    [Fact]
    public void BrandBrainLimits_refuses_invalid_regex_control_characters_and_unknown_vocabularies()
    {
        Assert.NotNull(BrandBrainLimits.ProfileProblem(new UpsertBrandProfileCommand("", "Acme")));
        Assert.NotNull(BrandBrainLimits.ProfileProblem(new UpsertBrandProfileCommand("Acme", "Acme\0Bad")));
        Assert.Null(BrandBrainLimits.ProfileProblem(new UpsertBrandProfileCommand("Acme", "Acme")));

        Assert.Contains(
            "valid regular expression",
            BrandBrainLimits.PolicyRuleProblem(new CreateBrandPolicyRuleCommand(ProfileId, BrandPolicyRuleTypes.BannedRegex, "[unclosed")),
            StringComparison.Ordinal);
        Assert.NotNull(BrandBrainLimits.PolicyRuleProblem(new CreateBrandPolicyRuleCommand(ProfileId, "unknown_type", "foo")));
        Assert.Null(BrandBrainLimits.PolicyRuleProblem(new CreateBrandPolicyRuleCommand(ProfileId, BrandPolicyRuleTypes.BannedRegex, @"\bfoo\b")));

        Assert.NotNull(BrandBrainLimits.FactProblem(new CreateBrandFactCommand(ProfileId, "unknown", "Fact")));
        Assert.Null(BrandBrainLimits.FactProblem(new CreateBrandFactCommand(ProfileId, BrandFactCategories.Pricing, "Starts at 99 USD per month.")));

        Assert.NotNull(BrandBrainLimits.FactStatusProblem(new UpdateBrandFactStatusCommand("published")));
        Assert.Null(BrandBrainLimits.FactStatusProblem(new UpdateBrandFactStatusCommand(BrandFactStatuses.Approved, OwnerId)));
    }

    [Fact]
    public async Task WorkspaceBrandController_manages_profile_rules_and_facts_for_signed_in_workspace()
    {
        var store = new InMemoryBrandBrainStore();
        var controller = new WorkspaceBrandController(new StubWorkspaceStore(), store)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", OwnerId.ToString())], "test")),
                },
            },
        };

        var savedProfile = Assert.IsType<OkObjectResult>(await controller.UpsertBaseProfile(
            new UpsertBrandProfileCommand("Acme", "Acme Cloud", "acme.example"), default));
        var profile = Assert.IsType<BrandProfile>(savedProfile.Value);
        Assert.Equal(WorkspaceId, profile.WorkspaceId);

        var createdRule = Assert.IsType<OkObjectResult>(await controller.CreateRule(
            new CreateBrandPolicyRuleCommand(profile.Id, BrandPolicyRuleTypes.BannedPhrase, "synergy"), default));
        var rule = Assert.IsType<BrandPolicyRule>(createdRule.Value);

        var createdFact = Assert.IsType<OkObjectResult>(await controller.CreateFact(
            new CreateBrandFactCommand(profile.Id, BrandFactCategories.ProductSpec, "Supports SSO."), default));
        var fact = Assert.IsType<BrandFact>(createdFact.Value);
        Assert.Equal(BrandFactStatuses.Draft, fact.Status);

        var approvedFact = Assert.IsType<OkObjectResult>(await controller.UpdateFactStatus(
            fact.Id, new WorkspaceBrandController.FactStatusRequest(BrandFactStatuses.Approved), default));
        var approved = Assert.IsType<BrandFact>(approvedFact.Value);
        Assert.Equal(BrandFactStatuses.Approved, approved.Status);
        Assert.Equal(OwnerId, approved.ApprovedByUserId);

        var summaryResult = Assert.IsType<OkObjectResult>(await controller.GetSummary(default));
        var summary = Assert.IsType<WorkspaceBrandController.WorkspaceBrandSummary>(summaryResult.Value);
        Assert.NotNull(summary.BaseProfile);
        Assert.Single(summary.ActiveRules);
        Assert.Single(summary.Facts);

        var deleted = Assert.IsType<OkObjectResult>(await controller.DeleteRule(rule.Id, default));
        Assert.Equal(true, deleted.Value);
    }

    private sealed class StubWorkspaceStore : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(WorkspaceId, ownerUserId, "Acme", 1, DateTimeOffset.UnixEpoch, false)));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryBrandBrainStore : IBrandBrainStore
    {
        private BrandProfile? _baseProfile;
        private readonly List<BrandPolicyRule> _rules = [];
        private readonly List<BrandFact> _facts = [];

        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandProfile>>.Success(_baseProfile is null ? [] : [_baseProfile]));

        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_baseProfile is null
                ? Result<BrandProfile>.Failure("No base profile.", StoreFailureCodes.NotFound)
                : Result<BrandProfile>.Success(_baseProfile));

        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default)
        {
            using var emptyObj = JsonDocument.Parse("{}");
            _baseProfile = new BrandProfile(
                _baseProfile?.Id ?? ProfileId,
                workspaceId,
                null,
                BrandProfileKinds.BrandBase,
                command.DisplayName,
                command.CanonicalBrandName,
                command.CanonicalDomain,
                command.PrimaryCtaText,
                command.PrimaryCtaUrl,
                command.StylometricsJson ?? emptyObj.RootElement.Clone(),
                command.VoiceJson ?? emptyObj.RootElement.Clone(),
                command.BrandSiteCrawlRunId,
                command.BrandSiteCrawledAt,
                (_baseProfile?.Version ?? 0) + 1,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow);
            return Task.FromResult(Result<BrandProfile>.Success(_baseProfile));
        }

        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(
            Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success(_rules.ToList()));

        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(
            Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default)
        {
            var rule = new BrandPolicyRule(
                Guid.NewGuid(), workspaceId, command.BrandProfileId, command.RuleType, command.PlatformScope,
                command.Pattern, command.ReplacementOrHint, command.Severity, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            _rules.Add(rule);
            return Task.FromResult(Result<BrandPolicyRule>.Success(rule));
        }

        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default)
        {
            var removed = _rules.RemoveAll(r => r.WorkspaceId == workspaceId && r.Id == ruleId) > 0;
            return Task.FromResult(removed
                ? Result<bool>.Success(true)
                : Result<bool>.Failure("Not found.", StoreFailureCodes.NotFound));
        }

        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(
            Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandFact>>.Success(_facts.ToList()));

        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default)
        {
            var fact = new BrandFact(
                Guid.NewGuid(), workspaceId, command.BrandProfileId, command.Category, command.ClaimText,
                command.SourceUrl, command.SourceCrawlRunId, command.SourcePageId, command.SourceDigest,
                BrandFactStatuses.Draft, null, null, command.ExpiresAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            _facts.Add(fact);
            return Task.FromResult(Result<BrandFact>.Success(fact));
        }

        public Task<Result<BrandFact>> UpdateFactStatusAsync(
            Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default)
        {
            var idx = _facts.FindIndex(f => f.WorkspaceId == workspaceId && f.Id == factId);
            if (idx < 0) return Task.FromResult(Result<BrandFact>.Failure("Not found.", StoreFailureCodes.NotFound));
            var existing = _facts[idx];
            var updated = existing with
            {
                Status = command.Status,
                ApprovedByUserId = command.Status == BrandFactStatuses.Approved ? command.ActorUserId : existing.ApprovedByUserId,
                ApprovedAt = command.Status == BrandFactStatuses.Approved ? DateTimeOffset.UtcNow : existing.ApprovedAt,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            _facts[idx] = updated;
            return Task.FromResult(Result<BrandFact>.Success(updated));
        }
    }
}
