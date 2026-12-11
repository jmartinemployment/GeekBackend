using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.Publishing.Strategy;

/// <summary>
/// Performance Attribution &amp; Content Strategist Agent.
/// <para>
/// Enforces four hard invariants:
/// 1) 100% deterministic SQL/C# math (<see cref="PerformanceStatsCalculator"/>); zero LLM arithmetic.
/// 2) Hard sample-size gate (<c>N &gt;= 5</c>): if zero cohorts meet <c>N &gt;= 5</c>, persists
///    <c>status = 'insufficient_data'</c> with zero LLM calls.
/// 3) Fail-closed AI clearance gate: requires <c>LlmProviders:Enabled</c>, a configured provider (no default),
///    and <c>workspace.AiConsentAcceptedAt</c>; otherwise persists <c>status = 'blocked_policy'</c> with zero LLM calls.
/// 4) Deterministic Post-LLM Verifier: every recommendation's <c>supportingCohortKey</c> MUST exist in the
///    qualifying (<c>N &gt;= 5</c>) cohort index, its <c>supportingMetricDeltaBps</c> and <c>sampleSize</c> are
///    pinned directly from C# pre-computed stats (the LLM cannot invent numbers), and all copy must pass
///    <see cref="UnifiedCopyGuardrail"/>.
/// </para>
/// </summary>
public sealed class PerformanceStrategistAgent(
    IStrategyReportStore strategyStore,
    IWorkspaceStore workspaces,
    IBrandBrainStore brandBrain,
    ISocialModelClient model,
    IOptions<LlmProvidersOptions> llmOptions,
    IPublishingNotifier notifier,
    ILogger<PerformanceStrategistAgent> logger,
    TimeProvider? clock = null)
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string ResponseSchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["recommendations"],
          "properties": {
            "recommendations": {
              "type": "array",
              "maxItems": 6,
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["title", "action", "rationale", "supportingCohortKey", "priority"],
                "properties": {
                  "title": { "type": "string", "minLength": 5, "maxLength": 120 },
                  "action": { "type": "string", "minLength": 10, "maxLength": 400 },
                  "rationale": { "type": "string", "minLength": 10, "maxLength": 500 },
                  "supportingCohortKey": { "type": "string", "minLength": 3, "maxLength": 120 },
                  "priority": { "type": "string", "enum": ["high", "medium", "low"] }
                }
              }
            }
          }
        }
        """;

    public async Task<Result<StrategyReport>> GenerateAsync(
        Guid workspaceId,
        int windowDays = StrategyAndQueueLimits.DefaultStrategyWindowDays,
        string? timeZoneId = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Result<StrategyReport>.Failure("A workspace is required.", StoreFailureCodes.InvalidRequest);

        var safeDays = windowDays is 7 or 30 or 90 ? windowDays : StrategyAndQueueLimits.DefaultStrategyWindowDays;
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var periodEnd = DateOnly.FromDateTime(now.UtcDateTime);
        var periodStart = periodEnd.AddDays(-safeDays);

        var wsResult = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        if (!wsResult.IsSuccess)
            return Result<StrategyReport>.Failure(wsResult.Error!, wsResult.ErrorCode!);
        var workspace = wsResult.Value!;

        var perfResult = await strategyStore.ListPublishedPerformanceAsync(workspaceId, safeDays, ct).ConfigureAwait(false);
        if (!perfResult.IsSuccess)
            return Result<StrategyReport>.Failure(perfResult.Error!, perfResult.ErrorCode!);

        var stats = PerformanceStatsCalculator.Compute(perfResult.Value!, safeDays, timeZoneId);
        var qualifying = PerformanceStatsCalculator.QualifyingIndex(stats);
        var statsElement = SerializeElement(stats);
        var topLineagesElement = SerializeElement(stats.LineageCohorts.Take(10).ToList());

        // 1) Hard N >= 5 sample-size gate: zero LLM calls when no cohort qualifies.
        if (qualifying.Count == 0)
        {
            var reason = stats.PublishedPostsCount == 0
                ? $"No published posts found in the last {safeDays} days. At least {AnalyticsMath.MinSampleSize} published posts in a format, time slot, or lineage cohort are required before generating strategy recommendations."
                : $"Only {stats.PublishedPostsCount} published post(s) exist across {stats.SuppressedCohortCount} suppressed cohort(s). Each cohort requires at least {AnalyticsMath.MinSampleSize} posts before optimization claims are made.";

            var savedInsufficient = await strategyStore.SaveAsync(
                workspaceId,
                new SaveStrategyReportCommand(
                    periodStart, periodEnd, statsElement, topLineagesElement,
                    [], stats.SuppressedCohortCount, null,
                    StrategyReportStatuses.InsufficientData, reason),
                ct).ConfigureAwait(false);

            if (savedInsufficient.IsSuccess)
                await notifier.StrategyReportUpdatedAsync(workspaceId, savedInsufficient.Value!.Id, savedInsufficient.Value.Status, ct).ConfigureAwait(false);
            return savedInsufficient;
        }

        // 2) Fail-closed AI clearance and workspace consent gate: zero LLM calls when blocked.
        var blockReason = CheckAiClearance(workspace);
        if (blockReason is not null)
        {
            var savedBlocked = await strategyStore.SaveAsync(
                workspaceId,
                new SaveStrategyReportCommand(
                    periodStart, periodEnd, statsElement, topLineagesElement,
                    [], stats.SuppressedCohortCount, null,
                    StrategyReportStatuses.BlockedPolicy, blockReason),
                ct).ConfigureAwait(false);

            if (savedBlocked.IsSuccess)
                await notifier.StrategyReportUpdatedAsync(workspaceId, savedBlocked.Value!.Id, savedBlocked.Value.Status, ct).ConfigureAwait(false);
            return savedBlocked;
        }

        // 3) Load Brand Brain policy for deterministic copy guardrail verification.
        var profileRes = await brandBrain.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        var profile = profileRes.IsSuccess ? profileRes.Value : null;
        IReadOnlyList<BrandPolicyRule> rules = [];
        if (profile is not null)
        {
            var rulesRes = await brandBrain.ListPolicyRulesAsync(workspaceId, profile.Id, activeOnly: true, ct).ConfigureAwait(false);
            if (rulesRes.IsSuccess && rulesRes.Value is not null) rules = rulesRes.Value;
        }
        var brandPolicy = WorkspaceBrandPolicy.FromBrandBrain(profile, rules);

        // 4) Single bounded LLM call with strict JSON Schema, tool-calling disabled, and ONLY N >= 5 cohorts.
        var prompt = BuildStrategistPrompt(stats, qualifying.Values.ToList(), profile);
        var answer = await model.AnswerAsync(
            new SocialModelRequest
            {
                Purpose = "performance_strategist",
                TenantId = workspaceId,
                SystemPrompt = SystemInstructions,
                UserMessage = prompt,
                AnswerName = "PerformanceStrategyRecommendations",
                AnswerSchemaJson = ResponseSchemaJson,
                MaxOutputTokens = 1400,
            },
            ct).ConfigureAwait(false);

        if (!answer.IsSuccess)
        {
            logger.LogWarning("Strategy report model call failed for workspace {WorkspaceId}: {Error}", workspaceId, answer.Error);
            var savedFailed = await strategyStore.SaveAsync(
                workspaceId,
                new SaveStrategyReportCommand(
                    periodStart, periodEnd, statsElement, topLineagesElement,
                    [], stats.SuppressedCohortCount, model.Model,
                    StrategyReportStatuses.Failed, answer.Error ?? "Strategy model call failed."),
                ct).ConfigureAwait(false);

            if (savedFailed.IsSuccess)
                await notifier.StrategyReportUpdatedAsync(workspaceId, savedFailed.Value!.Id, savedFailed.Value.Status, ct).ConfigureAwait(false);
            return savedFailed;
        }

        // 5) Deterministic Post-LLM Verifier: cohort key must exist in N >= 5 index, metric delta is pinned from C#,
        //    and all text must pass UnifiedCopyGuardrail.
        var rawRecs = ParseRawRecommendations(answer.Value!.Answer);
        var verified = VerifyRecommendations(rawRecs, qualifying, brandPolicy, now, out var rejectedCount);

        var statusReason = rejectedCount > 0
            ? $"Verified {verified.Count} recommendation(s) from {qualifying.Count} qualifying cohort(s); {rejectedCount} unverified or policy-violating suggestion(s) dropped."
            : null;

        var saved = await strategyStore.SaveAsync(
            workspaceId,
            new SaveStrategyReportCommand(
                periodStart, periodEnd, statsElement, topLineagesElement,
                verified, stats.SuppressedCohortCount, answer.Value.Model,
                StrategyReportStatuses.Completed, statusReason),
            ct).ConfigureAwait(false);

        if (saved.IsSuccess)
            await notifier.StrategyReportUpdatedAsync(workspaceId, saved.Value!.Id, saved.Value.Status, ct).ConfigureAwait(false);

        return saved;
    }

    internal static IReadOnlyList<StrategyRecommendation> VerifyRecommendations(
        IReadOnlyList<RawRecommendation> raw,
        IReadOnlyDictionary<string, PerformanceCohortStat> qualifyingCohorts,
        WorkspaceBrandPolicy brandPolicy,
        DateTimeOffset now,
        out int rejectedCount)
    {
        var verified = new List<StrategyRecommendation>();
        var seenCohortKeys = new HashSet<string>(StringComparer.Ordinal);
        rejectedCount = 0;

        foreach (var candidate in raw)
        {
            var key = candidate.SupportingCohortKey?.Trim() ?? "";
            if (!qualifyingCohorts.TryGetValue(key, out var cohort))
            {
                rejectedCount++;
                continue;
            }
            if (!seenCohortKeys.Add(key))
            {
                rejectedCount++;
                continue;
            }

            var title = candidate.Title?.Trim() ?? "";
            var action = candidate.Action?.Trim() ?? "";
            var rationale = candidate.Rationale?.Trim() ?? "";
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(rationale))
            {
                rejectedCount++;
                continue;
            }

            // Validate every text field through UnifiedCopyGuardrail (no em dashes, no banned brand terms, no PII).
            var platform = cohort.Platform ?? PostPlatforms.LinkedIn;
            var titleCheck = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(platform, "title", title, EnforcePiiChecks: true), brandPolicy, now);
            var actionCheck = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(platform, "bodyText", action, EnforcePiiChecks: true), brandPolicy, now);
            var rationaleCheck = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(platform, "bodyText", rationale, EnforcePiiChecks: true), brandPolicy, now);

            if (!titleCheck.Passed || !actionCheck.Passed || !rationaleCheck.Passed)
            {
                rejectedCount++;
                continue;
            }

            var priority = candidate.Priority?.Trim().ToLowerInvariant() switch
            {
                "high" => "high",
                "low" => "low",
                _ => "medium",
            };

            // Pin SampleSize and SupportingMetricDeltaBps directly from pre-computed C# stats (never LLM-invented numbers).
            verified.Add(new StrategyRecommendation(
                Title: title,
                Action: action,
                Rationale: rationale,
                SupportingCohortKey: cohort.CohortKey,
                SupportingCohortLabel: cohort.Label,
                SampleSize: cohort.SampleSize,
                SupportingMetricDeltaBps: cohort.DeltaVsWorkspaceMedianBps ?? 0,
                Priority: priority));
        }

        return verified;
    }

    private string? CheckAiClearance(Workspace workspace)
    {
        if (!llmOptions.Value.Enabled)
            return "AI strategy generation is disabled because LlmProviders:Enabled is false.";
        if (string.IsNullOrWhiteSpace(model.Provider))
            return "No LLM provider is configured for Performance Strategist (fail closed, no default provider).";
        if (workspace.AiConsentAcceptedAt is null)
            return "Workspace owner or admin must record AI consent before generating strategy recommendations.";
        return null;
    }

    private static string BuildStrategistPrompt(
        PrecomputedPerformanceStats stats,
        IReadOnlyList<PerformanceCohortStat> qualifying,
        BrandProfile? profile)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Workspace reporting window: last {stats.WindowDays} days (time zone: {stats.TimeZone}).");
        sb.AppendLine($"Published posts: {stats.PublishedPostsCount}. Posts with metrics: {stats.PostsWithMetricsCount}.");
        sb.AppendLine($"Workspace median engagement rate (bps): {(stats.WorkspaceMedianEngagementRateBps?.ToString() ?? "unavailable")}.");
        sb.AppendLine($"Suppressed small-sample cohorts (N < {AnalyticsMath.MinSampleSize}): {stats.SuppressedCohortCount}.");
        if (profile is not null && !string.IsNullOrWhiteSpace(profile.CanonicalBrandName))
            sb.AppendLine($"Canonical brand name: {profile.CanonicalBrandName}.");

        sb.AppendLine();
        sb.AppendLine("QUALIFYING COHORTS (N >= 5 ONLY):");
        foreach (var c in qualifying)
        {
            sb.AppendLine(
                $"- key={c.CohortKey} | label={c.Label} | n={c.SampleSize} | medianBps={c.MedianEngagementRateBps?.ToString() ?? "n/a"} | deltaVsWorkspaceMedianBps={c.DeltaVsWorkspaceMedianBps?.ToString() ?? "0"} | reach={c.TotalReach} | clicks={c.TotalClicks}");
        }

        sb.AppendLine();
        sb.AppendLine("Return up to 6 concrete, plain-language content strategy recommendations grounded strictly in the qualifying cohort keys above.");
        return sb.ToString();
    }

    private const string SystemInstructions = """
        You are the Performance Attribution and Content Strategist for a multi-platform social publishing workspace.
        Rules you MUST obey:
        1. Cite ONLY supportingCohortKey values that appear verbatim in the QUALIFYING COHORTS list (N >= 5).
        2. Never invent statistics, percentages, or cohort keys.
        3. Use plain text only: no Markdown, no bullet asterisks, no em dashes, and no en dashes.
        4. Focus on actionable next steps for format mix, posting cadence, and top-performing content lineages.
        """;

    internal sealed record RawRecommendation(
        string? Title,
        string? Action,
        string? Rationale,
        string? SupportingCohortKey,
        string? Priority);

    private static List<RawRecommendation> ParseRawRecommendations(JsonElement root)
    {
        var list = new List<RawRecommendation>();
        if (root.ValueKind != JsonValueKind.Object) return list;
        if (!root.TryGetProperty("recommendations", out var arr) || arr.ValueKind != JsonValueKind.Array) return list;

        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            list.Add(new RawRecommendation(
                GetString(item, "title"),
                GetString(item, "action"),
                GetString(item, "rationale"),
                GetString(item, "supportingCohortKey"),
                GetString(item, "priority")));
        }
        return list;
    }

    private static string? GetString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static JsonElement SerializeElement<T>(T value)
    {
        var json = JsonSerializer.Serialize(value, Web);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }
}
