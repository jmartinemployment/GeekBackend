using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;

namespace GeekAPI.Services.Aeo;

/// <summary>
/// Audits a site's technical AEO readiness: <c>robots.txt</c> AI crawler directives,
/// target-URL direct-answer openings, FAQ sections, JSON-LD schema (<c>FAQPage</c>,
/// <c>Article</c>, <c>HowTo</c>), and manual third-party profile checklist slots.
/// </summary>
public sealed partial class AeoSiteAuditorService(
    IAeoRepository repo,
    IHttpClientFactory httpClientFactory,
    ILogger<AeoSiteAuditorService> logger)
{
    public static readonly IReadOnlyList<string> TrackedAiBots =
    [
        "GPTBot",
        "ClaudeBot",
        "PerplexityBot",
        "Google-Extended",
        "CCBot"
    ];

    public static readonly IReadOnlyList<string> ThirdPartyProfileSlots =
    [
        "Site",
        "LinkedIn",
        "Crunchbase",
        "Wikidata",
        "GBP",
        "Review Sites"
    ];

    private const int MaxTargetUrlsPerAudit = 20;

    public async Task<AeoAuditSnapshot> AuditSiteAsync(AeoSite site, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(site);

        var domain = NormalizeDomain(site.Domain);
        var client = httpClientFactory.CreateClient("aeo-audit");

        var findings = new List<AeoAuditFinding>();
        var robotsContent = await FetchTextAsync(client, $"https://{domain}/robots.txt", ct);
        var robotsMap = robotsContent is null
            ? TrackedAiBots.ToDictionary(b => b, _ => true, StringComparer.OrdinalIgnoreCase)
            : ParseRobotsTxt(robotsContent);

        foreach (var (bot, allowed) in robotsMap)
        {
            findings.Add(new AeoAuditFinding
            {
                Url = $"https://{domain}/robots.txt",
                Check = $"robots:{bot}",
                Passed = allowed,
                Detail = allowed
                    ? $"{bot} is allowed to crawl."
                    : $"{bot} is disallowed in robots.txt."
            });
        }

        var prompts = await repo.ListPromptsAsync(site.Id, activeOnly: true, ct);
        var baseUri = new Uri($"https://{domain}/");
        var targetUrls = prompts
            .Select(p => ResolveTargetUrl(p.TargetUrl, baseUri))
            .Where(u => u is not null)
            .Select(u => u!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxTargetUrlsPerAudit)
            .ToList();

        if (targetUrls.Count == 0)
            targetUrls.Add($"https://{domain}/");

        var pagesChecked = 0;
        var directAnswerCount = 0;
        var faqSchemaCount = 0;
        var articleSchemaCount = 0;
        var howToSchemaCount = 0;

        foreach (var url in targetUrls)
        {
            var html = await FetchTextAsync(client, url, ct);
            if (html is null)
            {
                findings.Add(new AeoAuditFinding
                {
                    Url = url,
                    Check = "page_fetch",
                    Passed = false,
                    Detail = "Target URL could not be fetched."
                });
                continue;
            }

            pagesChecked++;
            var analysis = AnalyzeHtmlPage(html);

            if (analysis.HasDirectAnswer) directAnswerCount++;
            if (analysis.HasFaqSchema) faqSchemaCount++;
            if (analysis.HasArticleSchema) articleSchemaCount++;
            if (analysis.HasHowToSchema) howToSchemaCount++;

            findings.Add(new AeoAuditFinding
            {
                Url = url,
                Check = "direct_answer",
                Passed = analysis.HasDirectAnswer,
                Detail = analysis.HasDirectAnswer
                    ? "Concise direct-answer opening detected."
                    : "Missing concise 1-2 sentence direct-answer opening."
            });

            findings.Add(new AeoAuditFinding
            {
                Url = url,
                Check = "faq_section",
                Passed = analysis.HasFaqSection,
                Detail = analysis.HasFaqSection
                    ? "FAQ section detected."
                    : "No FAQ section heading or accordion detected."
            });

            findings.Add(new AeoAuditFinding
            {
                Url = url,
                Check = "jsonld_faqpage",
                Passed = analysis.HasFaqSchema,
                Detail = analysis.HasFaqSchema
                    ? "FAQPage JSON-LD schema present."
                    : "Missing FAQPage JSON-LD schema."
            });

            findings.Add(new AeoAuditFinding
            {
                Url = url,
                Check = "jsonld_article",
                Passed = analysis.HasArticleSchema,
                Detail = analysis.HasArticleSchema
                    ? "Article JSON-LD schema present."
                    : "Missing Article JSON-LD schema."
            });

            findings.Add(new AeoAuditFinding
            {
                Url = url,
                Check = "jsonld_howto",
                Passed = analysis.HasHowToSchema,
                Detail = analysis.HasHowToSchema
                    ? "HowTo JSON-LD schema present."
                    : "Missing HowTo JSON-LD schema."
            });
        }

        // Manual third-party profile consistency checklist slots.
        foreach (var slot in ThirdPartyProfileSlots)
        {
            findings.Add(new AeoAuditFinding
            {
                Url = $"profile:{slot}",
                Check = "third_party_profile",
                Passed = false,
                Detail = $"Manual verification checklist: {slot}"
            });
        }

        var snapshot = await repo.InsertAuditSnapshotAsync(
            new AeoAuditSnapshot
            {
                SiteId = site.Id,
                RobotsAllowedBots = robotsMap,
                PagesChecked = pagesChecked,
                DirectAnswerCount = directAnswerCount,
                FaqSchemaCount = faqSchemaCount,
                ArticleSchemaCount = articleSchemaCount,
                HowToSchemaCount = howToSchemaCount,
                Findings = findings
            },
            ct);

        await CreateGapActionsFromFindingsAsync(site.Id, findings, ct);
        return snapshot;
    }

    /// <summary>
    /// Evaluates <c>robots.txt</c> directives for <see cref="TrackedAiBots"/>.
    /// Specific user-agent groups take precedence over <c>*</c>.
    /// </summary>
    public static Dictionary<string, bool> ParseRobotsTxt(string robotsTxt)
    {
        var result = TrackedAiBots.ToDictionary(b => b, _ => true, StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(robotsTxt))
            return result;

        var groups = new Dictionary<string, List<(bool Allow, string Path)>>(StringComparer.OrdinalIgnoreCase);
        var currentAgents = new List<string>();
        var sawDirectiveInGroup = false;

        foreach (var rawLine in robotsTxt.Split('\n'))
        {
            var commentIdx = rawLine.IndexOf('#', StringComparison.Ordinal);
            var line = (commentIdx >= 0 ? rawLine[..commentIdx] : rawLine).Trim();
            if (line.Length == 0)
            {
                currentAgents.Clear();
                sawDirectiveInGroup = false;
                continue;
            }

            var colonIdx = line.IndexOf(':', StringComparison.Ordinal);
            if (colonIdx <= 0) continue;

            var field = line[..colonIdx].Trim();
            var value = line[(colonIdx + 1)..].Trim();

            if (field.Equals("User-agent", StringComparison.OrdinalIgnoreCase))
            {
                if (sawDirectiveInGroup)
                {
                    currentAgents.Clear();
                    sawDirectiveInGroup = false;
                }

                if (!string.IsNullOrEmpty(value))
                    currentAgents.Add(value);
            }
            else if (field.Equals("Disallow", StringComparison.OrdinalIgnoreCase) ||
                     field.Equals("Allow", StringComparison.OrdinalIgnoreCase))
            {
                sawDirectiveInGroup = true;
                var isAllow = field.Equals("Allow", StringComparison.OrdinalIgnoreCase);
                foreach (var agent in currentAgents)
                {
                    if (!groups.TryGetValue(agent, out var rules))
                    {
                        rules = [];
                        groups[agent] = rules;
                    }
                    rules.Add((isAllow, value));
                }
            }
        }

        foreach (var bot in TrackedAiBots)
        {
            if (groups.TryGetValue(bot, out var specificRules))
            {
                result[bot] = IsRootAllowed(specificRules);
            }
            else if (groups.TryGetValue("*", out var wildcardRules))
            {
                result[bot] = IsRootAllowed(wildcardRules);
            }
        }

        return result;
    }

    private static bool IsRootAllowed(List<(bool Allow, string Path)> rules)
    {
        var bestLen = -1;
        var allowed = true;

        foreach (var (isAllow, path) in rules)
        {
            if (string.IsNullOrEmpty(path))
                continue;

            if (path == "/")
            {
                if (path.Length > bestLen || (path.Length == bestLen && isAllow))
                {
                    bestLen = path.Length;
                    allowed = isAllow;
                }
            }
        }

        return allowed;
    }

    /// <summary>
    /// Inspects an HTML page for direct-answer opening, FAQ section presence, and JSON-LD schema types.
    /// </summary>
    public static PageAuditAnalysis AnalyzeHtmlPage(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
            return new PageAuditAnalysis(false, false, false, false, false);

        var hasDirectAnswer = DetectDirectAnswer(html);
        var hasFaqSection = DetectFaqSection(html);
        var (hasFaqSchema, hasArticleSchema, hasHowToSchema) = DetectJsonLdSchemas(html);

        return new PageAuditAnalysis(hasDirectAnswer, hasFaqSection, hasFaqSchema, hasArticleSchema, hasHowToSchema);
    }

    private static bool DetectDirectAnswer(string html)
    {
        foreach (Match match in ParagraphRegex().Matches(html))
        {
            var text = WebUtility.HtmlDecode(StripTagsRegex().Replace(match.Groups[1].Value, " ")).Trim();
            if (text.Length is >= 40 and <= 380)
            {
                var sentenceCount = SentenceEndRegex().Matches(text).Count;
                if (sentenceCount is >= 1 and <= 3)
                    return true;
            }
        }

        return false;
    }

    private static bool DetectFaqSection(string html)
    {
        if (FaqHeadingRegex().IsMatch(html))
            return true;

        return html.Contains("<details", StringComparison.OrdinalIgnoreCase) &&
               html.Contains("<summary", StringComparison.OrdinalIgnoreCase);
    }

    private static (bool FaqPage, bool Article, bool HowTo) DetectJsonLdSchemas(string html)
    {
        var faq = false;
        var article = false;
        var howTo = false;

        foreach (Match match in JsonLdScriptRegex().Matches(html))
        {
            var rawJson = match.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(rawJson)) continue;

            try
            {
                using var doc = JsonDocument.Parse(rawJson);
                InspectJsonLdElement(doc.RootElement, ref faq, ref article, ref howTo);
            }
            catch (JsonException)
            {
                // Ignore malformed JSON-LD blocks on external pages.
            }
        }

        return (faq, article, howTo);
    }

    private static void InspectJsonLdElement(JsonElement element, ref bool faq, ref bool article, ref bool howTo)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
                InspectJsonLdElement(item, ref faq, ref article, ref howTo);
            return;
        }

        if (element.ValueKind != JsonValueKind.Object)
            return;

        if (element.TryGetProperty("@type", out var typeProp))
        {
            CheckSchemaType(typeProp, ref faq, ref article, ref howTo);
        }

        if (element.TryGetProperty("@graph", out var graphProp))
        {
            InspectJsonLdElement(graphProp, ref faq, ref article, ref howTo);
        }
    }

    private static void CheckSchemaType(JsonElement typeProp, ref bool faq, ref bool article, ref bool howTo)
    {
        if (typeProp.ValueKind == JsonValueKind.String)
        {
            var val = typeProp.GetString();
            if (string.Equals(val, "FAQPage", StringComparison.OrdinalIgnoreCase)) faq = true;
            if (string.Equals(val, "Article", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(val, "BlogPosting", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(val, "NewsArticle", StringComparison.OrdinalIgnoreCase)) article = true;
            if (string.Equals(val, "HowTo", StringComparison.OrdinalIgnoreCase)) howTo = true;
        }
        else if (typeProp.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in typeProp.EnumerateArray())
                CheckSchemaType(item, ref faq, ref article, ref howTo);
        }
    }

    private async Task CreateGapActionsFromFindingsAsync(Guid siteId, List<AeoAuditFinding> findings, CancellationToken ct)
    {
        var existingGaps = await repo.ListGapActionsAsync(siteId, status: null, ct);
        var existingByKey = new Dictionary<(string Title, string TargetUrl), AeoGapAction>();
        foreach (var gap in existingGaps)
        {
            var key = (gap.Title.Trim().ToUpperInvariant(), (gap.TargetUrl ?? string.Empty).Trim().ToUpperInvariant());
            existingByKey.TryAdd(key, gap);
        }

        foreach (var finding in findings.Where(f => !f.Passed && f.Check != "third_party_profile"))
        {
            var (title, priority) = finding.Check switch
            {
                var c when c.StartsWith("robots:", StringComparison.Ordinal) =>
                    ($"Allow {c["robots:".Length..]} in robots.txt", "high"),
                "direct_answer" => ("Add concise direct-answer opening", "medium"),
                "faq_section" => ("Add FAQ section to target page", "medium"),
                "jsonld_faqpage" => ("Add FAQPage JSON-LD schema", "medium"),
                "jsonld_article" => ("Add Article JSON-LD schema", "low"),
                "jsonld_howto" => ("Add HowTo JSON-LD schema", "low"),
                "page_fetch" => ("Fix unreachable target URL", "high"),
                _ => ($"Fix {finding.Check}", "medium")
            };

            var key = (title.Trim().ToUpperInvariant(), (finding.Url ?? string.Empty).Trim().ToUpperInvariant());
            var existingId = Guid.Empty;
            if (existingByKey.TryGetValue(key, out var existing))
            {
                if (string.Equals(existing.Status, "done", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(existing.Status, "dismissed", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                existingId = existing.Id;
            }

            var upserted = await repo.UpsertGapActionAsync(
                new AeoGapAction
                {
                    Id = existingId,
                    SiteId = siteId,
                    Title = title,
                    Description = finding.Detail,
                    TargetUrl = finding.Url,
                    Priority = priority,
                    Status = existing?.Status ?? "open"
                },
                ct);

            existingByKey[key] = upserted;
        }
    }

    internal static string? ResolveTargetUrl(string? rawTargetUrl, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(rawTargetUrl))
            return null;

        var trimmed = rawTargetUrl.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var abs) &&
            (abs.Scheme == Uri.UriSchemeHttp || abs.Scheme == Uri.UriSchemeHttps))
        {
            return abs.ToString();
        }

        return Uri.TryCreate(baseUri, trimmed, out var resolved) ? resolved.ToString() : null;
    }

    private async Task<string?> FetchTextAsync(HttpClient client, string url, CancellationToken ct)
    {
        try
        {
            using var response = await client.GetAsync(url, ct);
            if (!response.IsSuccessStatusCode)
                return null;
            return await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "AEO audit fetch failed for {Url}", url);
            return null;
        }
    }

    private static string NormalizeDomain(string domain)
    {
        var trimmed = domain.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host))
            return uri.Host;
        return trimmed.TrimStart('/');
    }

    public sealed record PageAuditAnalysis(
        bool HasDirectAnswer,
        bool HasFaqSection,
        bool HasFaqSchema,
        bool HasArticleSchema,
        bool HasHowToSchema);

    [GeneratedRegex(@"<p\b[^>]*>(.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ParagraphRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex StripTagsRegex();

    [GeneratedRegex(@"[.!?](?:\s|$)")]
    private static partial Regex SentenceEndRegex();

    [GeneratedRegex(@"<(?:h[1-4]|div|section)\b[^>]*>[^<]*(?:FAQ|Frequently\s+Asked\s+Questions)[^<]*</(?:h[1-4]|div|section)>", RegexOptions.IgnoreCase)]
    private static partial Regex FaqHeadingRegex();

    [GeneratedRegex(@"<script[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex JsonLdScriptRegex();
}
