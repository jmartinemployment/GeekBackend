using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;

namespace GeekAPI.Services.Aeo;

/// <summary>
/// Discovers 15–25 unbranded buyer questions for an <see cref="AeoSite"/> using existing
/// <c>GeekCrawler</c> / <c>Geek-Crawler-Rag</c> context when available (falling back cleanly
/// to domain + description without fabricating crawl data) and an LLM provider.
/// </summary>
public sealed class AeoQuestionDiscoveryService(
    IAeoRepository repo,
    IContentProviderFactory? llmFactory,
    HttpGeekCrawlerRepository? crawlerRepo,
    IGeekCrawlerRagClient? ragClient,
    ILogger<AeoQuestionDiscoveryService> logger)
{
    private const string QuestionsJsonSchema = """
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["questions"],
          "properties": {
            "questions": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["promptText", "topic", "buyingStage", "targetUrl"],
                "properties": {
                  "promptText": { "type": "string" },
                  "topic": { "type": "string" },
                  "buyingStage": { "type": "string", "enum": ["awareness", "consideration", "decision"] },
                  "targetUrl": { "type": ["string", "null"] }
                }
              }
            }
          }
        }
        """;

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<IReadOnlyList<AeoPrompt>> DiscoverQuestionsAsync(
        AeoSite site,
        string? description = null,
        int count = 20,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(site);

        if (llmFactory is null)
            throw new InvalidOperationException("No LLM provider factory is configured for AEO question discovery.");

        var targetCount = Math.Clamp(count, 15, 25);
        var crawlContext = await TryLoadCrawlContextAsync(site, ct);

        var userPrompt = BuildDiscoveryPrompt(site, description, crawlContext, targetCount);
        var provider = llmFactory.GetDefault();

        var completion = await provider.CompleteAsync(
            new ChatCompletionRequest(
                Messages:
                [
                    new ChatMessage(
                        ChatRole.System,
                        "You are an Answer Engine Optimization (AEO) strategist. Generate unbranded buyer questions " +
                        "that real prospects ask AI assistants (ChatGPT, Gemini, Claude, Perplexity) when researching " +
                        "solutions in the site's category. NEVER include the site's brand name or domain in any question."),
                    new ChatMessage(ChatRole.User, userPrompt)
                ],
                Temperature: 0.4,
                MaxOutputTokens: 3000,
                JsonSchemaName: "aeo_discovered_questions",
                JsonSchema: QuestionsJsonSchema,
                TaskClass: LlmTaskClass.Extraction),
            ct);

        var parsed = ParseDiscoveredQuestions(completion.Content, site, targetCount, isBranded: false);
        if (parsed.Count == 0)
            return [];

        return await repo.UpsertPromptsAsync(site.Id, parsed, ct);
    }

    private async Task<string?> TryLoadCrawlContextAsync(AeoSite site, CancellationToken ct)
    {
        if (crawlerRepo is null || ragClient is null || !ragClient.IsEnabled)
            return null;

        try
        {
            var runs = await crawlerRepo.ListRunsForUserAsync(site.OwnerUserId, limit: 25, ct: ct);
            var matchingRun = runs.FirstOrDefault(r =>
                string.Equals(r.Status, "completed", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(r.SeedUrlsJson) &&
                r.SeedUrlsJson.Contains(site.Domain, StringComparison.OrdinalIgnoreCase));

            if (matchingRun is null)
                return null;

            var ragResult = await ragClient.QueryAsync(
                $"products services features pricing use cases for {site.Domain}",
                matchingRun.Id,
                host: site.Domain,
                topK: 8,
                ct: ct);

            if (ragResult is null || ragResult.Failed || ragResult.Pages.Count == 0)
                return null;

            var sb = new StringBuilder();
            foreach (var page in ragResult.Pages.Take(6))
            {
                sb.Append("- URL: ").AppendLine(page.Url);
                if (!string.IsNullOrWhiteSpace(page.Title))
                    sb.Append("  Title: ").AppendLine(page.Title);
                var snippet = string.Join(" ", page.Paragraphs.Take(2)).Trim();
                if (!string.IsNullOrWhiteSpace(snippet))
                {
                    if (snippet.Length > 400) snippet = snippet[..400];
                    sb.Append("  Summary: ").AppendLine(snippet);
                }
            }

            return sb.Length > 0 ? sb.ToString() : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not load crawl/RAG context for site {Domain}; falling back to domain + description.", site.Domain);
            return null;
        }
    }

    private static string BuildDiscoveryPrompt(AeoSite site, string? description, string? crawlContext, int targetCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Generate {targetCount} unbranded buyer questions for the following business:");
        sb.AppendLine($"- Domain: {site.Domain}");
        sb.AppendLine($"- Brand (DO NOT mention in questions): {site.BrandName}");
        if (!string.IsNullOrWhiteSpace(description))
            sb.AppendLine($"- Business Description: {description.Trim()}");

        if (!string.IsNullOrWhiteSpace(crawlContext))
        {
            sb.AppendLine();
            sb.AppendLine("Crawled site pages and topics (use for topic/targetUrl grounding):");
            sb.AppendLine(crawlContext);
        }

        sb.AppendLine();
        sb.AppendLine("Requirements:");
        sb.AppendLine("1. Every question must be unbranded (do NOT mention the brand name or domain).");
        sb.AppendLine("2. Group across relevant topics and balance buying stages: awareness, consideration, decision.");
        sb.AppendLine("3. Suggest a targetUrl on the site's domain when clear, otherwise null.");
        return sb.ToString();
    }

    internal static List<AeoPrompt> ParseDiscoveredQuestions(
        string json,
        AeoSite site,
        int maxCount,
        bool isBranded = false)
    {
        var payload = JsonSerializer.Deserialize<DiscoveryPayload>(json, JsonOpts);
        if (payload?.Questions is null || payload.Questions.Count == 0)
            return [];

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<AeoPrompt>();

        foreach (var item in payload.Questions)
        {
            if (string.IsNullOrWhiteSpace(item.PromptText))
                continue;

            var text = item.PromptText.Trim();
            if (!isBranded && ContainsBrandOrDomain(text, site.BrandName, site.Domain))
                continue;

            if (!seen.Add(text))
                continue;

            var stage = NormalizeStage(item.BuyingStage);
            var topic = string.IsNullOrWhiteSpace(item.Topic) ? "general" : item.Topic.Trim();

            results.Add(new AeoPrompt
            {
                SiteId = site.Id,
                PromptText = text,
                Topic = topic,
                BuyingStage = stage,
                TargetUrl = string.IsNullOrWhiteSpace(item.TargetUrl) ? null : item.TargetUrl.Trim(),
                Source = "discovered",
                IsActive = true
            });

            if (results.Count >= maxCount)
                break;
        }

        return results;
    }

    private static bool ContainsBrandOrDomain(string text, string brandName, string domain)
    {
        if (!string.IsNullOrWhiteSpace(brandName) &&
            text.Contains(brandName.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(domain) &&
            text.Contains(domain.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string NormalizeStage(string? stage) =>
        stage?.Trim().ToLowerInvariant() switch
        {
            "awareness" => "awareness",
            "consideration" => "consideration",
            "decision" => "decision",
            _ => "consideration"
        };

    private sealed class DiscoveryPayload
    {
        public List<DiscoveredQuestionItem> Questions { get; set; } = [];
    }

    private sealed class DiscoveredQuestionItem
    {
        public string PromptText { get; set; } = string.Empty;
        public string Topic { get; set; } = string.Empty;
        public string BuyingStage { get; set; } = string.Empty;
        public string? TargetUrl { get; set; }
    }
}
