using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.Publishing.Listening;

public sealed record RawIdeaCandidate(
    string Topic,
    string RecommendedAngle,
    int SignalCount,
    decimal RelevanceScore,
    string Urgency,
    IReadOnlyList<string> EvidenceUrls,
    IReadOnlyList<string> SuggestedFormats);

public sealed record ListeningEvidenceIndex(
    IReadOnlySet<string> AllowedUrls,
    IReadOnlySet<string> PrimaryCompetitorDiffUrls);

public sealed record IdeaGuardrailOutcome(
    IReadOnlyList<SaveContentIdeaItem> Accepted,
    int DeduplicatedCount,
    int RejectedCount,
    IReadOnlyList<string> Diagnostics);

/// <summary>
/// Pure deterministic post-LLM guardrail for Trend & Social Listening Analyst candidates (zero LLM calls).
/// Enforces:
/// 1) Evidence Provenance Gate (every URL verbatim in pre-loaded signal URLs; >= 2 verified URLs OR >= 1 primary competitor CrawlRunDiff URL).
/// 2) 30-Day Deduplication Gate (exact normalized topic_fingerprint OR token/trigram TF cosine similarity >= 0.72).
/// 3) Copy Hygiene Gate (<see cref="UnifiedCopyGuardrail"/> on topic and recommended_angle, with PII & Brand Brain policy checks).
/// </summary>
public static partial class IdeaGuardrail
{
    public const double DeduplicationCosineThreshold = 0.72;

    private static readonly IReadOnlySet<string> AllowedFormats = new HashSet<string>(StringComparer.Ordinal)
    {
        "authority_post",
        "carousel_pdf",
        "carousel_images",
        "graphic",
        "short_video",
        "video_script",
    };

    [GeneratedRegex(@"[^a-z0-9\s]+")]
    private static partial Regex NonAlnumRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();

    /// <summary>Deterministic normalized SHA-256 fingerprint of a topic string.</summary>
    public static string ComputeTopicFingerprint(string topic)
    {
        var normalized = NormalizeForFingerprint(topic);
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    public static string NormalizeForFingerprint(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var lower = text.Trim().ToLowerInvariant();
        var cleaned = NonAlnumRegex().Replace(lower, " ");
        return MultiSpaceRegex().Replace(cleaned, " ").Trim();
    }

    /// <summary>
    /// Deterministic hybrid token + character-trigram term-frequency cosine similarity in [0, 1].
    /// </summary>
    public static double CosineSimilarity(string left, string right)
    {
        var vecA = BuildTfVector(left);
        var vecB = BuildTfVector(right);
        if (vecA.Count == 0 || vecB.Count == 0) return 0.0;

        double dot = 0.0;
        double normA = 0.0;
        double normB = 0.0;

        foreach (var (term, countA) in vecA)
        {
            normA += countA * countA;
            if (vecB.TryGetValue(term, out var countB))
                dot += countA * countB;
        }

        foreach (var countB in vecB.Values)
            normB += countB * countB;

        if (normA <= 0.0 || normB <= 0.0) return 0.0;
        return Math.Clamp(dot / (Math.Sqrt(normA) * Math.Sqrt(normB)), 0.0, 1.0);
    }

    public static IdeaGuardrailOutcome EvaluateCandidates(
        IReadOnlyList<RawIdeaCandidate> candidates,
        ListeningEvidenceIndex evidence,
        RecentWorkspaceCopyCorpus corpus,
        WorkspaceBrandPolicy brandPolicy,
        DateTimeOffset now)
    {
        var accepted = new List<SaveContentIdeaItem>();
        var diagnostics = new List<string>();
        var deduplicated = 0;
        var rejected = 0;

        var seenFingerprints = new HashSet<string>(
            corpus.RecentIdeas.Select(i => i.TopicFingerprint).Where(f => !string.IsNullOrWhiteSpace(f)),
            StringComparer.Ordinal);

        var comparisonTexts = new List<string>();
        foreach (var body in corpus.RecentPostBodies)
        {
            if (!string.IsNullOrWhiteSpace(body)) comparisonTexts.Add(body);
        }

        foreach (var existingIdea in corpus.RecentIdeas)
        {
            comparisonTexts.Add($"{existingIdea.Topic} {existingIdea.RecommendedAngle}");
        }

        foreach (var candidate in candidates)
        {
            var topic = (candidate.Topic ?? string.Empty).Trim();
            var angle = (candidate.RecommendedAngle ?? string.Empty).Trim();
            if (topic.Length is < 1 or > 240 || angle.Length is < 1 or > 2000)
            {
                rejected++;
                diagnostics.Add("Rejected candidate with missing or out-of-bounds topic/angle.");
                continue;
            }

            var urgency = (candidate.Urgency ?? string.Empty).Trim().ToLowerInvariant();
            if (!ContentIdeaUrgencies.All.Contains(urgency, StringComparer.Ordinal))
                urgency = ContentIdeaUrgencies.Weekly;

            // 1) Evidence Provenance Gate: every URL MUST exist verbatim in pre-loaded input signal URLs.
            var rawUrls = (candidate.EvidenceUrls ?? [])
                .Select(u => (u ?? string.Empty).Trim())
                .Where(u => u.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var hasHallucinatedUrl = rawUrls.Any(u => !evidence.AllowedUrls.Contains(u));
            if (hasHallucinatedUrl)
            {
                rejected++;
                diagnostics.Add($"Rejected '{topic}': evidence_urls contained an unverified or hallucinated URL.");
                continue;
            }

            var hasPrimaryCompetitorUrl = rawUrls.Any(u => evidence.PrimaryCompetitorDiffUrls.Contains(u));
            if (rawUrls.Count < 2 && !hasPrimaryCompetitorUrl)
            {
                rejected++;
                diagnostics.Add($"Rejected '{topic}': requires at least 2 verified evidence URLs or 1 primary competitor crawl diff URL.");
                continue;
            }

            // 2) Copy Hygiene Gate via UnifiedCopyGuardrail (no em dashes, no Markdown, no PII, no banned workspace terms).
            var topicCheck = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(PostPlatforms.LinkedIn, "authority_post", topic, EnforcePiiChecks: true),
                brandPolicy,
                now);
            var angleCheck = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(PostPlatforms.LinkedIn, "authority_post", angle, EnforcePiiChecks: true),
                brandPolicy,
                now);

            if (!topicCheck.Passed || !angleCheck.Passed)
            {
                rejected++;
                var codes = topicCheck.Violations.Concat(angleCheck.Violations)
                    .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
                    .Select(v => v.Code)
                    .Distinct(StringComparer.Ordinal);
                diagnostics.Add($"Rejected '{topic}': failed UnifiedCopyGuardrail ({string.Join(", ", codes)}).");
                continue;
            }

            // 3) 30-Day Deduplication Gate (exact normalized fingerprint OR hybrid TF cosine >= 0.72).
            var fingerprint = ComputeTopicFingerprint(topic);
            var combinedText = $"{topic} {angle}";
            var isDuplicate = seenFingerprints.Contains(fingerprint)
                || comparisonTexts.Any(prior => CosineSimilarity(combinedText, prior) >= DeduplicationCosineThreshold);

            if (isDuplicate)
            {
                deduplicated++;
                diagnostics.Add($"Deduplicated '{topic}': matched 30-day workspace post or existing idea.");
                continue;
            }

            var formats = (candidate.SuggestedFormats ?? [])
                .Select(f => (f ?? string.Empty).Trim().ToLowerInvariant())
                .Where(f => AllowedFormats.Contains(f))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (formats.Count == 0)
                formats.Add("authority_post");

            var clampedScore = Math.Clamp(Math.Round(candidate.RelevanceScore, 3, MidpointRounding.AwayFromZero), 0m, 1m);
            accepted.Add(new SaveContentIdeaItem(
                Topic: topic,
                RecommendedAngle: angle,
                SignalCount: Math.Max(1, candidate.SignalCount),
                RelevanceScore: clampedScore,
                Urgency: urgency,
                EvidenceUrls: rawUrls,
                SuggestedFormats: formats,
                TopicFingerprint: fingerprint));

            seenFingerprints.Add(fingerprint);
            comparisonTexts.Add(combinedText);
        }

        return new IdeaGuardrailOutcome(accepted, deduplicated, rejected, diagnostics);
    }

    private static Dictionary<string, double> BuildTfVector(string text)
    {
        var vector = new Dictionary<string, double>(StringComparer.Ordinal);
        var normalized = NormalizeForFingerprint(text);
        if (normalized.Length == 0) return vector;

        var tokens = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in tokens)
        {
            if (token.Length < 2) continue;
            var wordKey = "w:" + token;
            vector[wordKey] = vector.TryGetValue(wordKey, out var wc) ? wc + 2.0 : 2.0;

            if (token.Length >= 3)
            {
                for (var i = 0; i <= token.Length - 3; i++)
                {
                    var triKey = "t:" + token.Substring(i, 3);
                    vector[triKey] = vector.TryGetValue(triKey, out var tc) ? tc + 1.0 : 1.0;
                }
            }
        }

        return vector;
    }
}
