using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.Publishing.Listening;

/// <summary>Reads MongoDB <c>crawl_run_diffs</c> through GeekRepository (never Postgres).</summary>
public interface ICrawlDiffReader
{
    Task<IReadOnlyList<CrawlRunDiff>> ListDiffsForUserAsync(
        string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default);
}

public sealed class HttpCrawlDiffReader(HttpGeekCrawlerRepository crawlerRepo) : ICrawlDiffReader
{
    public Task<IReadOnlyList<CrawlRunDiff>> ListDiffsForUserAsync(
        string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default) =>
        crawlerRepo.ListDiffsForUserAsync(ownerUserId, crawlType, limit, ct);
}

/// <summary>
/// Trend & Social Listening Analyst Agent:
/// pre-loads competitor CrawlRunDiffs (MongoDB) + anonymized 7-day inbox intent aggregates (zero raw commenter text)
/// + Brand Brain context + 30-day deduplication corpus in C# code, executes at most ONE strict JSON Schema LLM call
/// (tool-calling disabled, no default provider), validates every candidate through <see cref="IdeaGuardrail"/>,
/// persists <c>listening_digests</c> + <c>content_ideas</c>, and pushes SignalR <c>IdeasUpdated</c>.
/// </summary>
public sealed class TrendAnalystAgent(
    IWorkspaceStore workspaces,
    IBrandBrainStore brandStore,
    IBrandMonitorStore monitorStore,
    IListeningIdeasStore ideasStore,
    ICrawlDiffReader diffReader,
    IOptions<LlmProvidersOptions> llmOptions,
    ISocialModelClient model,
    IPublishingNotifier notifier,
    TimeProvider clock,
    ILogger<TrendAnalystAgent> logger)
{
    public const int FreshnessWindowDays = 14;
    public const int InboxAggregateWindowDays = 7;
    public const int DeduplicationWindowDays = 30;

    private const string CandidateIdeasSchemaJson = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["ideas"],
          "properties": {
            "ideas": {
              "type": "array",
              "maxItems": 8,
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["topic", "recommended_angle", "signal_count", "relevance_score", "urgency", "evidence_urls", "suggested_formats"],
                "properties": {
                  "topic": { "type": "string", "minLength": 1, "maxLength": 240 },
                  "recommended_angle": { "type": "string", "minLength": 1, "maxLength": 2000 },
                  "signal_count": { "type": "integer", "minimum": 1, "maximum": 500 },
                  "relevance_score": { "type": "number", "minimum": 0, "maximum": 1 },
                  "urgency": { "type": "string", "enum": ["breaking", "weekly", "evergreen"] },
                  "evidence_urls": { "type": "array", "items": { "type": "string" } },
                  "suggested_formats": { "type": "array", "items": { "type": "string" } }
                }
              }
            }
          }
        }
        """;

    public async Task<Result<SaveListeningDigestResult>> GenerateDigestAsync(
        Guid workspaceId,
        string triggerKind,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Result<SaveListeningDigestResult>.Failure("A workspace id is required.", StoreFailureCodes.InvalidRequest);
        if (!ListeningTriggerKinds.All.Contains(triggerKind, StringComparer.Ordinal))
            return Result<SaveListeningDigestResult>.Failure("Invalid triggerKind.", StoreFailureCodes.InvalidRequest);

        var now = clock.GetUtcNow();
        var periodStart = now.AddDays(-FreshnessWindowDays);

        var wsResult = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        if (!wsResult.IsSuccess)
            return Result<SaveListeningDigestResult>.Failure(wsResult.Error!, wsResult.ErrorCode!);
        var workspace = wsResult.Value!;

        // 1) Pre-load signals deterministically in C# (zero autonomous web browsing).
        var monitorsRes = await monitorStore.ListAsync(workspaceId, ct).ConfigureAwait(false);
        var activeCompetitors = monitorsRes.IsSuccess
            ? monitorsRes.Value!.Where(m => m.IsActive && m.Kind == BrandMonitorKinds.Competitor).ToList()
            : [];

        var competitorSeedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var competitorSeeds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var mon in activeCompetitors)
        {
            competitorSeeds.Add(mon.SeedUrl.Trim().TrimEnd('/'));
            if (Uri.TryCreate(mon.SeedUrl, UriKind.Absolute, out var uri))
                competitorSeedHosts.Add(uri.Host);
        }

        var allDiffs = await diffReader
            .ListDiffsForUserAsync(workspace.OwnerUserId.ToString("D"), CrawlTypes.Competitors, 50, ct)
            .ConfigureAwait(false);

        var freshCompetitorDiffs = allDiffs
            .Where(d => d.HasMaterialChanges && d.ComputedAtUtc >= periodStart)
            .Where(d => MatchesCompetitorMonitor(d, competitorSeeds, competitorSeedHosts))
            .ToList();

        var aggregatesRes = await ideasStore
            .GetRecentInboxIntentAggregatesAsync(workspaceId, InboxAggregateWindowDays, ct)
            .ConfigureAwait(false);
        var inboxAggregates = aggregatesRes.IsSuccess ? aggregatesRes.Value! : [];

        var allowedUrls = new HashSet<string>(StringComparer.Ordinal);
        var primaryDiffUrls = new HashSet<string>(StringComparer.Ordinal);
        var inputSignalCount = 0;

        foreach (var diff in freshCompetitorDiffs)
        {
            if (!string.IsNullOrWhiteSpace(diff.SeedUrl))
            {
                allowedUrls.Add(diff.SeedUrl.Trim());
                primaryDiffUrls.Add(diff.SeedUrl.Trim());
            }

            foreach (var addedUrl in diff.AddedUrls)
            {
                if (string.IsNullOrWhiteSpace(addedUrl)) continue;
                var u = addedUrl.Trim();
                allowedUrls.Add(u);
                primaryDiffUrls.Add(u);
                inputSignalCount++;
            }

            foreach (var changed in diff.ChangedPages)
            {
                if (string.IsNullOrWhiteSpace(changed.Url)) continue;
                var u = changed.Url.Trim();
                allowedUrls.Add(u);
                primaryDiffUrls.Add(u);
                inputSignalCount++;
            }

            if (diff.AddedUrls.Count == 0 && diff.ChangedPages.Count == 0 && diff.RemovedUrls.Count > 0)
                inputSignalCount += diff.RemovedUrls.Count;
        }

        // Add verified Brand Brain fact source URLs as supporting allowed evidence URLs (never primary competitor diff URLs).
        var profileRes = await brandStore.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        var profile = profileRes.IsSuccess ? profileRes.Value : null;
        var rulesRes = await brandStore.ListPolicyRulesAsync(workspaceId, profile?.Id, activeOnly: true, ct).ConfigureAwait(false);
        var rules = rulesRes.IsSuccess ? rulesRes.Value! : [];
        var factsRes = await brandStore.ListFactsAsync(workspaceId, profile?.Id, BrandFactStatuses.Approved, ct).ConfigureAwait(false);
        var approvedFacts = (factsRes.IsSuccess ? factsRes.Value! : [])
            .Where(f => f.ExpiresAt is null || f.ExpiresAt > now)
            .ToList();

        foreach (var fact in approvedFacts)
        {
            if (!string.IsNullOrWhiteSpace(fact.SourceUrl))
                allowedUrls.Add(fact.SourceUrl.Trim());
        }

        var aggregateSignalCount = inboxAggregates.Sum(a => a.Count);
        inputSignalCount += aggregateSignalCount;

        // 2) Zero-signals short-circuit: persist status='no_signals' with zero LLM calls.
        if (inputSignalCount == 0)
        {
            var noSignals = await ideasStore.SaveDigestWithIdeasAsync(
                workspaceId,
                new SaveListeningDigestCommand(
                    TriggerKind: triggerKind,
                    PeriodStart: periodStart,
                    PeriodEnd: now,
                    InputSignalCount: 0,
                    RawClusterCount: 0,
                    DeduplicatedCount: 0,
                    RejectedCount: 0,
                    ModelUsed: null,
                    Status: ListeningDigestStatuses.NoSignals,
                    StatusReason: "No fresh material competitor crawl diffs or anonymized inbox intent signals were found in the active window.",
                    Ideas: []),
                ct).ConfigureAwait(false);

            if (noSignals.IsSuccess)
                await notifier.IdeasUpdatedAsync(workspaceId, noSignals.Value!.Digest.Id, 0, ct).ConfigureAwait(false);
            return noSignals;
        }

        // 3) Fail-closed AI clearance gate (LlmProviders:Enabled + configured provider + workspace AI consent).
        var blockReason = CheckAiClearance(workspace);
        if (blockReason is not null)
        {
            var blocked = await ideasStore.SaveDigestWithIdeasAsync(
                workspaceId,
                new SaveListeningDigestCommand(
                    TriggerKind: triggerKind,
                    PeriodStart: periodStart,
                    PeriodEnd: now,
                    InputSignalCount: inputSignalCount,
                    RawClusterCount: 0,
                    DeduplicatedCount: 0,
                    RejectedCount: 0,
                    ModelUsed: null,
                    Status: ListeningDigestStatuses.BlockedPolicy,
                    StatusReason: blockReason,
                    Ideas: []),
                ct).ConfigureAwait(false);

            if (blocked.IsSuccess)
                await notifier.IdeasUpdatedAsync(workspaceId, blocked.Value!.Digest.Id, 0, ct).ConfigureAwait(false);
            return blocked;
        }

        // 4) Single bounded LLM call (strict JSON schema, zero tool calling).
        var prompt = BuildSignalPrompt(workspace, profile, approvedFacts, freshCompetitorDiffs, inboxAggregates);
        var modelRequest = new SocialModelRequest
        {
            Purpose = "trend_listening_analyst",
            TenantId = workspaceId,
            SystemPrompt =
                "You are a B2B social content strategist clustering verified competitor site changes and anonymized audience intent counts into actionable content ideas. " +
                "Write plain text only: zero em dashes, zero double hyphens, zero bullet/bold syntax, and zero PII. " +
                "Every URL in evidence_urls MUST be copied verbatim from <verified_signal_urls>. Never invent or modify URLs.",
            UserMessage = prompt,
            AnswerName = "TrendListeningIdeas",
            AnswerSchemaJson = CandidateIdeasSchemaJson,
            MaxOutputTokens = 1200,
        };

        var answer = await model.AnswerAsync(modelRequest, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
        {
            var failed = await ideasStore.SaveDigestWithIdeasAsync(
                workspaceId,
                new SaveListeningDigestCommand(
                    TriggerKind: triggerKind,
                    PeriodStart: periodStart,
                    PeriodEnd: now,
                    InputSignalCount: inputSignalCount,
                    RawClusterCount: 0,
                    DeduplicatedCount: 0,
                    RejectedCount: 0,
                    ModelUsed: model.Model,
                    Status: ListeningDigestStatuses.Failed,
                    StatusReason: answer.Error ?? "Listening analyst model call failed.",
                    Ideas: []),
                ct).ConfigureAwait(false);

            if (failed.IsSuccess)
                await notifier.IdeasUpdatedAsync(workspaceId, failed.Value!.Digest.Id, 0, ct).ConfigureAwait(false);
            return failed;
        }

        var rawCandidates = ParseCandidates(answer.Value!.Answer);

        // 5) Deterministic post-LLM IdeaGuardrail (provenance + 30-day cosine dedup + UnifiedCopyGuardrail).
        var corpusRes = await ideasStore
            .GetRecentDeduplicationCorpusAsync(workspaceId, DeduplicationWindowDays, ct)
            .ConfigureAwait(false);
        var corpus = corpusRes.IsSuccess ? corpusRes.Value! : new RecentWorkspaceCopyCorpus([], []);

        var brandPolicy = WorkspaceBrandPolicy.FromBrandBrain(profile, rules);
        var evidenceIndex = new ListeningEvidenceIndex(allowedUrls, primaryDiffUrls);
        var guardrail = IdeaGuardrail.EvaluateCandidates(rawCandidates, evidenceIndex, corpus, brandPolicy, now);

        var saved = await ideasStore.SaveDigestWithIdeasAsync(
            workspaceId,
            new SaveListeningDigestCommand(
                TriggerKind: triggerKind,
                PeriodStart: periodStart,
                PeriodEnd: now,
                InputSignalCount: inputSignalCount,
                RawClusterCount: rawCandidates.Count,
                DeduplicatedCount: guardrail.DeduplicatedCount,
                RejectedCount: guardrail.RejectedCount,
                ModelUsed: answer.Value.Model,
                Status: ListeningDigestStatuses.Completed,
                StatusReason: null,
                Ideas: guardrail.Accepted),
            ct).ConfigureAwait(false);

        if (saved.IsSuccess)
        {
            await notifier.IdeasUpdatedAsync(workspaceId, saved.Value!.Digest.Id, saved.Value.Ideas.Count, ct).ConfigureAwait(false);
            logger.LogInformation(
                "Listening digest {DigestId} completed for workspace {WorkspaceId}: signals={Signals}, raw={Raw}, accepted={Accepted}, deduped={Deduped}, rejected={Rejected}.",
                saved.Value.Digest.Id, workspaceId, inputSignalCount, rawCandidates.Count,
                saved.Value.Ideas.Count, guardrail.DeduplicatedCount, guardrail.RejectedCount);
        }

        return saved;
    }

    private string? CheckAiClearance(Workspace workspace)
    {
        if (!llmOptions.Value.Enabled)
            return "LLM providers are disabled (LlmProviders:Enabled is false).";
        if (string.IsNullOrWhiteSpace(model.Provider))
            return "No LLM provider is configured for Trend & Social Listening analysis.";
        if (workspace.AiConsentAcceptedAt is null)
            return "Workspace AI consent has not been accepted yet. An owner or admin must accept AI consent before running Trend & Social Listening analysis.";
        return null;
    }

    private static bool MatchesCompetitorMonitor(
        CrawlRunDiff diff,
        HashSet<string> competitorSeeds,
        HashSet<string> competitorHosts)
    {
        if (competitorSeeds.Count == 0) return false;
        var diffSeed = (diff.SeedUrl ?? string.Empty).Trim().TrimEnd('/');
        if (competitorSeeds.Contains(diffSeed)) return true;
        if (Uri.TryCreate(diffSeed, UriKind.Absolute, out var uri) && competitorHosts.Contains(uri.Host))
            return true;
        return false;
    }

    private static string BuildSignalPrompt(
        Workspace workspace,
        BrandProfile? profile,
        IReadOnlyList<BrandFact> approvedFacts,
        IReadOnlyList<CrawlRunDiff> diffs,
        IReadOnlyList<InboxIntentAggregate> aggregates)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Brand: {profile?.CanonicalBrandName ?? workspace.Name}");
        if (!string.IsNullOrWhiteSpace(profile?.CanonicalDomain))
            sb.AppendLine($"Brand domain: {profile.CanonicalDomain}");

        sb.AppendLine("<verified_signal_urls>");
        var listedUrls = new HashSet<string>(StringComparer.Ordinal);
        foreach (var diff in diffs)
        {
            foreach (var url in diff.AddedUrls.Concat(diff.ChangedPages.Select(p => p.Url)).Append(diff.SeedUrl))
            {
                if (!string.IsNullOrWhiteSpace(url) && listedUrls.Add(url.Trim()))
                    sb.AppendLine(url.Trim());
            }
        }
        foreach (var fact in approvedFacts)
        {
            if (!string.IsNullOrWhiteSpace(fact.SourceUrl) && listedUrls.Add(fact.SourceUrl.Trim()))
                sb.AppendLine(fact.SourceUrl.Trim());
        }
        sb.AppendLine("</verified_signal_urls>");

        sb.AppendLine("<competitor_crawl_diffs>");
        foreach (var diff in diffs.Take(15))
        {
            sb.AppendLine($"Seed: {diff.SeedUrl} (computed {diff.ComputedAtUtc:yyyy-MM-dd})");
            foreach (var added in diff.AddedUrls.Take(10))
                sb.AppendLine($"  + Added page: {added}");
            foreach (var changed in diff.ChangedPages.Take(10))
            {
                var headings = changed.ChangedHeadings.Count > 0
                    ? $" | changed headings: {string.Join("; ", changed.ChangedHeadings.Take(6))}"
                    : string.Empty;
                sb.AppendLine($"  ~ Changed page: {changed.Url} (+{changed.AddedBlockHashes.Count}/-{changed.RemovedBlockHashes.Count} blocks){headings}");
            }
        }
        sb.AppendLine("</competitor_crawl_diffs>");

        sb.AppendLine("<anonymized_inbox_intent_aggregates_7d>");
        foreach (var agg in aggregates)
            sb.AppendLine($"- intent={agg.Intent}, sentiment={agg.Sentiment}, risk={agg.RiskLevel}, count={agg.Count}");
        sb.AppendLine("</anonymized_inbox_intent_aggregates_7d>");

        sb.AppendLine("<approved_brand_facts>");
        foreach (var fact in approvedFacts.Take(20))
            sb.AppendLine($"- [{fact.Category}] {fact.ClaimText}");
        sb.AppendLine("</approved_brand_facts>");

        return sb.ToString();
    }

    private static List<RawIdeaCandidate> ParseCandidates(JsonElement root)
    {
        var list = new List<RawIdeaCandidate>();
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("ideas", out var ideas)
            || ideas.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in ideas.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var topic = Str(item, "topic") ?? string.Empty;
            var angle = Str(item, "recommended_angle") ?? string.Empty;
            var urgency = Str(item, "urgency") ?? ContentIdeaUrgencies.Weekly;
            var signalCount = item.TryGetProperty("signal_count", out var sc) && sc.TryGetInt32(out var n) ? n : 1;
            var score = item.TryGetProperty("relevance_score", out var rs) && rs.TryGetDecimal(out var d) ? d : 0.5m;

            var urls = StrArray(item, "evidence_urls");
            var formats = StrArray(item, "suggested_formats");

            list.Add(new RawIdeaCandidate(topic, angle, signalCount, score, urgency, urls, formats));
        }

        return list;
    }

    private static string? Str(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static List<string> StrArray(JsonElement el, string name)
    {
        var list = new List<string>();
        if (!el.TryGetProperty(name, out var arr) || arr.ValueKind != JsonValueKind.Array) return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                list.Add(item.GetString()!.Trim());
        }

        return list;
    }
}
