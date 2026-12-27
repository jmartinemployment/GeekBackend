using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using GeekApplication.Models.Aeo;

namespace GeekApplication.Services.Aeo;

/// <summary>
/// Deterministic scoring and condition-hashing utilities for AEO sweep evaluations.
/// </summary>
public static class AeoScoringCalculator
{
    /// <summary>
    /// Computes a lowercase SHA-256 hex digest representing the exact measurement conditions
    /// so trend comparisons never blend runs with different engines, models, search modes, or prompt text.
    /// </summary>
    public static string ComputeConditionsHash(
        string engine,
        string model,
        bool webSearchEnabled,
        string promptText)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(promptText);

        var normalizedEngine = engine.Trim().ToLowerInvariant();
        var normalizedModel = model.Trim().ToLowerInvariant();
        var normalizedPrompt = promptText.Trim();
        var payload = string.Create(
            CultureInfo.InvariantCulture,
            $"{normalizedEngine}|{normalizedModel}|{webSearchEnabled}|{normalizedPrompt}");

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexStringLower(hashBytes);
    }

    /// <summary>
    /// Evaluates a single raw AI answer and its cited URLs for brand mentions, exact-host domain citations,
    /// 1-based first citation position, and competitor mentions.
    /// </summary>
    public static AeoAnswerEvaluation EvaluateAnswer(
        string rawAnswer,
        IReadOnlyList<string> citedUrls,
        string siteDomain,
        IReadOnlyList<string> brandVariants,
        IReadOnlyList<AeoCompetitor> competitors)
    {
        ArgumentNullException.ThrowIfNull(rawAnswer);
        ArgumentNullException.ThrowIfNull(citedUrls);
        ArgumentNullException.ThrowIfNull(siteDomain);
        ArgumentNullException.ThrowIfNull(brandVariants);
        ArgumentNullException.ThrowIfNull(competitors);

        var normalizedTargetHost = NormalizeDomainHost(siteDomain);
        var matchedCitedUrls = new List<string>();
        int? firstPosition = null;

        if (!string.IsNullOrEmpty(normalizedTargetHost))
        {
            for (var i = 0; i < citedUrls.Count; i++)
            {
                var candidate = citedUrls[i];
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                if (TryExtractNormalizedHost(candidate, out var candidateHost) &&
                    string.Equals(candidateHost, normalizedTargetHost, StringComparison.OrdinalIgnoreCase))
                {
                    matchedCitedUrls.Add(candidate);
                    firstPosition ??= i + 1;
                }
            }
        }

        var matchedBrandVariants = FindMatchedVariants(rawAnswer, brandVariants);
        var competitorMentions = new List<string>();
        var seenCompetitors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var competitor in competitors)
        {
            if (string.IsNullOrWhiteSpace(competitor.Name))
            {
                continue;
            }

            var variantsToCheck = new List<string>(competitor.BrandVariants.Count + 1)
            {
                competitor.Name
            };
            variantsToCheck.AddRange(competitor.BrandVariants);

            if (FindMatchedVariants(rawAnswer, variantsToCheck).Count > 0 &&
                seenCompetitors.Add(competitor.Name))
            {
                competitorMentions.Add(competitor.Name);
            }
        }

        return new AeoAnswerEvaluation
        {
            Mentioned = matchedBrandVariants.Count > 0,
            Cited = firstPosition.HasValue,
            Position = firstPosition,
            MatchedBrandVariants = matchedBrandVariants,
            MatchedCitedUrls = matchedCitedUrls,
            CompetitorMentions = competitorMentions
        };
    }

    private static List<string> FindMatchedVariants(string text, IReadOnlyList<string> variants)
    {
        var matches = new List<string>();
        if (string.IsNullOrEmpty(text) || variants.Count == 0)
        {
            return matches;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var variant in variants)
        {
            if (string.IsNullOrWhiteSpace(variant))
            {
                continue;
            }

            var trimmed = variant.Trim();
            if (!seen.Add(trimmed))
            {
                continue;
            }

            var pattern = $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(trimmed)}(?![\p{{L}}\p{{N}}])";
            if (Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                matches.Add(trimmed);
            }
        }

        return matches;
    }

    private static string NormalizeDomainHost(string domainOrUrl)
    {
        if (string.IsNullOrWhiteSpace(domainOrUrl))
        {
            return string.Empty;
        }

        var trimmed = domainOrUrl.Trim();
        if (TryExtractNormalizedHost(trimmed, out var host))
        {
            return host;
        }

        if (Uri.TryCreate($"https://{trimmed}", UriKind.Absolute, out var withScheme) &&
            !string.IsNullOrEmpty(withScheme.Host))
        {
            return StripWww(withScheme.Host).ToLowerInvariant();
        }

        return string.Empty;
    }

    private static bool TryExtractNormalizedHost(string url, out string normalizedHost)
    {
        if (Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) &&
            !string.IsNullOrEmpty(uri.Host) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            normalizedHost = StripWww(uri.Host).ToLowerInvariant();
            return true;
        }

        normalizedHost = string.Empty;
        return false;
    }

    private static string StripWww(string host) =>
        host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            ? host[4..]
            : host;
}
