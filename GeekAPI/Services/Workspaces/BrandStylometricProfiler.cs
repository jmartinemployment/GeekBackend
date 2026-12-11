using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Workspaces;

public sealed record BrandStylometricBigram(string Phrase, int Count);

/// <summary>
/// Deterministic stylometric brand voice profile computed purely in C# over typed crawl Blocks (zero LLM calls, zero Markdown).
/// Persisted in <c>geek_workspaces.brand_profiles.stylometrics_json</c>.
/// </summary>
public sealed record BrandStylometricsReport(
    int PageCount,
    int WordCount,
    int SentenceCount,
    double AvgSentenceWords,
    double StdDevSentenceWords,
    double AvgParagraphWords,
    double FleschKincaidGrade,
    double ContractionRatePer100Words,
    double ExclamationRatePer100Sentences,
    double QuestionRatePer100Sentences,
    int EmojiCount,
    double FirstPersonRatio,
    IReadOnlyList<BrandStylometricBigram> TopBigrams,
    Guid ComputedFromRunId,
    DateTimeOffset ComputedAtUtc);

/// <summary>
/// Pure deterministic stylometric brand profiler over Geek-Crawler-v2's 8 typed Block kinds
/// (<c>heading</c>, <c>paragraph</c>, <c>listItem</c>, <c>quote</c>, <c>code</c>, <c>row</c>, <c>term</c>, <c>definition</c>).
/// </summary>
public sealed partial class BrandStylometricProfiler(
    HttpGeekCrawlerRepository crawlerRepo,
    IBrandBrainStore brandStore,
    IWorkspaceStore workspaceStore,
    TimeProvider clock,
    ILogger<BrandStylometricProfiler> logger)
{
    private const int MaxPagesToProfile = 2_000;
    private const int PageBatchSize = 500;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private static readonly HashSet<string> FirstPersonPronouns = new(StringComparer.OrdinalIgnoreCase)
    {
        "i", "me", "my", "mine", "myself",
        "we", "us", "our", "ours", "ourselves",
        "i'm", "i've", "i'll", "i'd",
        "we're", "we've", "we'll", "we'd",
    };

    private static readonly HashSet<string> Stopwords = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "about", "above", "after", "again", "against", "all", "am", "an", "and", "any", "are", "aren't", "as", "at",
        "be", "because", "been", "before", "being", "below", "between", "both", "but", "by",
        "can", "can't", "cannot", "could", "couldn't",
        "did", "didn't", "do", "does", "doesn't", "doing", "don't", "down", "during",
        "each", "few", "for", "from", "further",
        "get", "got",
        "had", "hadn't", "has", "hasn't", "have", "haven't", "having", "he", "he'd", "he'll", "he's", "her", "here", "here's",
        "hers", "herself", "him", "himself", "his", "how", "how's",
        "i", "i'd", "i'll", "i'm", "i've", "if", "in", "into", "is", "isn't", "it", "it's", "its", "itself",
        "just", "let's", "like", "make", "may", "me", "more", "most", "must", "mustn't", "my", "myself",
        "need", "no", "nor", "not", "now",
        "of", "off", "on", "once", "only", "or", "other", "ought", "our", "ours", "ourselves", "out", "over", "own",
        "same", "she", "she'd", "she'll", "she's", "should", "shouldn't", "so", "some", "such",
        "than", "that", "that's", "the", "their", "theirs", "them", "themselves", "then", "there", "there's", "these",
        "they", "they'd", "they'll", "they're", "they've", "this", "those", "through", "to", "too",
        "under", "until", "up", "us", "use",
        "very", "was", "wasn't", "we", "we'd", "we'll", "we're", "we've", "were", "weren't", "what", "what's",
        "when", "when's", "where", "where's", "which", "while", "who", "who's", "whom", "why", "why's", "will", "with",
        "won't", "would", "wouldn't",
        "you", "you'd", "you'll", "you're", "you've", "your", "yours", "yourself", "yourselves",
    };

    [GeneratedRegex(@"[A-Za-z]+(?:['\u2019][A-Za-z]+)*")]
    private static partial Regex WordTokenRegex();

    [GeneratedRegex(@"^[A-Za-z]+['\u2019](?:t|re|ve|ll|d|m|s)$", RegexOptions.IgnoreCase)]
    private static partial Regex ContractionRegex();

    [GeneratedRegex(@"[aeiouy]+", RegexOptions.IgnoreCase)]
    private static partial Regex VowelGroupRegex();

    /// <summary>
    /// Reads typed blocks for <paramref name="crawlRunId"/> via GeekRepository (MongoDB), computes deterministic
    /// stylometrics, saves <c>stylometrics_json</c> onto the workspace's base Brand Profile, and returns it.
    /// </summary>
    public async Task<Result<BrandProfile>> RefreshWorkspaceStylometricsAsync(
        Guid workspaceId,
        Guid crawlRunId,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || crawlRunId == Guid.Empty)
            return Result<BrandProfile>.Failure("A workspace id and crawlRunId are required.", StoreFailureCodes.InvalidRequest);

        var pages = new List<IReadOnlyList<TypedCrawlBlock>>();
        var offset = 0;
        while (pages.Count < MaxPagesToProfile)
        {
            var batch = await crawlerRepo.ListPageBlocksAsync(crawlRunId, PageBatchSize, offset, ct).ConfigureAwait(false);
            foreach (var page in batch)
            {
                if (page.StatusCode >= 400) continue;
                var blocks = ParseJsonBlocks(page.Blocks);
                if (blocks.Count > 0)
                    pages.Add(blocks);
                if (pages.Count >= MaxPagesToProfile) break;
            }

            if (batch.Count < PageBatchSize) break;
            offset += batch.Count;
        }

        if (pages.Count == 0)
        {
            return Result<BrandProfile>.Failure(
                $"Crawl run {crawlRunId:D} has no usable typed content blocks to profile.",
                StoreFailureCodes.InvalidRequest);
        }

        var now = clock.GetUtcNow();
        var report = ComputeFromPages(pages, crawlRunId, now);
        using var reportDoc = JsonDocument.Parse(JsonSerializer.Serialize(report, JsonOpts));
        var reportElement = reportDoc.RootElement.Clone();

        var existingProfile = await brandStore.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        BrandProfile? current = existingProfile.IsSuccess ? existingProfile.Value : null;

        string displayName;
        string canonicalBrandName;
        if (current is not null)
        {
            displayName = current.DisplayName;
            canonicalBrandName = current.CanonicalBrandName;
        }
        else
        {
            var ws = await workspaceStore.GetAsync(workspaceId, ct).ConfigureAwait(false);
            var fallbackName = ws.IsSuccess && !string.IsNullOrWhiteSpace(ws.Value!.Name)
                ? ws.Value.Name.Trim()
                : "Workspace Brand";
            displayName = fallbackName;
            canonicalBrandName = fallbackName;
        }

        var saved = await brandStore.UpsertBaseProfileAsync(
            workspaceId,
            new UpsertBrandProfileCommand(
                DisplayName: displayName,
                CanonicalBrandName: canonicalBrandName,
                CanonicalDomain: current?.CanonicalDomain,
                PrimaryCtaText: current?.PrimaryCtaText,
                PrimaryCtaUrl: current?.PrimaryCtaUrl,
                StylometricsJson: reportElement,
                VoiceJson: current?.VoiceJson,
                BrandSiteCrawlRunId: crawlRunId,
                BrandSiteCrawledAt: now,
                BrandDesignTokensJson: current?.BrandDesignTokensJson),
            ct).ConfigureAwait(false);

        if (saved.IsSuccess)
        {
            logger.LogInformation(
                "Refreshed Brand Brain stylometrics for workspace {WorkspaceId} from crawl {CrawlRunId} ({PageCount} pages, {WordCount} words, FK grade {Grade}).",
                workspaceId, crawlRunId, report.PageCount, report.WordCount, report.FleschKincaidGrade);
        }

        return saved;
    }

    /// <summary>Parses a JSON array of typed crawl blocks as emitted by Geek-Crawler-v2.</summary>
    public static IReadOnlyList<TypedCrawlBlock> ParseJsonBlocks(JsonElement? blocksElement)
    {
        if (blocksElement is not { ValueKind: JsonValueKind.Array } arr)
            return [];

        var list = new List<TypedCrawlBlock>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("kind", out var kProp) || kProp.ValueKind != JsonValueKind.String) continue;
            var kind = kProp.GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(kind)) continue;

            var text = item.TryGetProperty("text", out var tProp) && tProp.ValueKind == JsonValueKind.String
                ? tProp.GetString()
                : null;
            int? level = item.TryGetProperty("level", out var lProp) && lProp.ValueKind == JsonValueKind.Number
                ? lProp.GetInt32()
                : null;

            List<string>? cells = null;
            if (item.TryGetProperty("cells", out var cProp) && cProp.ValueKind == JsonValueKind.Array)
            {
                cells = [];
                foreach (var c in cProp.EnumerateArray())
                {
                    if (c.ValueKind == JsonValueKind.String && c.GetString() is { } s)
                        cells.Add(s);
                }
            }

            list.Add(new TypedCrawlBlock(kind, text, cells, level));
        }

        return list;
    }

    /// <summary>
    /// Pure deterministic stylometrics computation over pages of typed crawl blocks (zero LLM calls).
    /// </summary>
    public static BrandStylometricsReport ComputeFromPages(
        IReadOnlyList<IReadOnlyList<TypedCrawlBlock>> pages,
        Guid computedFromRunId,
        DateTimeOffset computedAtUtc)
    {
        var totalWords = 0;
        var totalSyllables = 0;
        var contractions = 0;
        var firstPerson = 0;
        var emojiCount = 0;
        var exclamationSentences = 0;
        var questionSentences = 0;

        var sentenceLengths = new List<int>();
        var paragraphLengths = new List<int>();
        var bigramCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var pageBlocks in pages)
        {
            foreach (var block in pageBlocks)
            {
                // Skip raw code blocks from natural-language voice profiling.
                if (string.Equals(block.Kind, "code", StringComparison.OrdinalIgnoreCase))
                    continue;

                var segments = ExtractBlockSegments(block);
                foreach (var rawText in segments)
                {
                    var text = rawText.Trim();
                    if (text.Length == 0) continue;

                    emojiCount += CountEmojis(text);

                    var blockWords = ExtractWords(text);
                    if (blockWords.Count == 0) continue;

                    if (string.Equals(block.Kind, "paragraph", StringComparison.OrdinalIgnoreCase))
                        paragraphLengths.Add(blockWords.Count);

                    totalWords += blockWords.Count;

                    foreach (var w in blockWords)
                    {
                        totalSyllables += CountSyllables(w);
                        if (IsContraction(w)) contractions++;
                        if (FirstPersonPronouns.Contains(w.Replace('\u2019', '\''))) firstPerson++;
                    }

                    // Split into sentences for length distribution & punctuation rates.
                    foreach (var (sentenceText, terminal) in SplitSentences(text))
                    {
                        var sWords = ExtractWords(sentenceText);
                        if (sWords.Count == 0) continue;
                        sentenceLengths.Add(sWords.Count);
                        if (terminal == '!') exclamationSentences++;
                        else if (terminal == '?') questionSentences++;

                        // Bigrams computed within sentence boundaries so unrelated sentences never merge.
                        for (var i = 0; i < sWords.Count - 1; i++)
                        {
                            var a = NormalizeBigramToken(sWords[i]);
                            var b = NormalizeBigramToken(sWords[i + 1]);
                            if (a is null || b is null) continue;
                            var phrase = $"{a} {b}";
                            bigramCounts[phrase] = bigramCounts.TryGetValue(phrase, out var c) ? c + 1 : 1;
                        }
                    }
                }
            }
        }

        var sentenceCount = sentenceLengths.Count;
        var avgSentenceWords = sentenceCount > 0 ? sentenceLengths.Average() : 0.0;
        var stdDevSentenceWords = sentenceCount > 0
            ? Math.Sqrt(sentenceLengths.Average(len => Math.Pow(len - avgSentenceWords, 2)))
            : 0.0;
        var avgParagraphWords = paragraphLengths.Count > 0 ? paragraphLengths.Average() : 0.0;

        var fleschKincaid = (totalWords > 0 && sentenceCount > 0)
            ? Math.Max(0.0, (0.39 * ((double)totalWords / sentenceCount)) + (11.8 * ((double)totalSyllables / totalWords)) - 15.59)
            : 0.0;

        var contractionRate = totalWords > 0 ? (contractions * 100.0) / totalWords : 0.0;
        var exclamationRate = sentenceCount > 0 ? (exclamationSentences * 100.0) / sentenceCount : 0.0;
        var questionRate = sentenceCount > 0 ? (questionSentences * 100.0) / sentenceCount : 0.0;
        var firstPersonRatio = totalWords > 0 ? (double)firstPerson / totalWords : 0.0;

        var topBigrams = bigramCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Take(15)
            .Select(kv => new BrandStylometricBigram(kv.Key, kv.Value))
            .ToList();

        return new BrandStylometricsReport(
            PageCount: pages.Count,
            WordCount: totalWords,
            SentenceCount: sentenceCount,
            AvgSentenceWords: Round2(avgSentenceWords),
            StdDevSentenceWords: Round2(stdDevSentenceWords),
            AvgParagraphWords: Round2(avgParagraphWords),
            FleschKincaidGrade: Round2(fleschKincaid),
            ContractionRatePer100Words: Round2(contractionRate),
            ExclamationRatePer100Sentences: Round2(exclamationRate),
            QuestionRatePer100Sentences: Round2(questionRate),
            EmojiCount: emojiCount,
            FirstPersonRatio: Round4(firstPersonRatio),
            TopBigrams: topBigrams,
            ComputedFromRunId: computedFromRunId,
            ComputedAtUtc: computedAtUtc.ToUniversalTime());
    }

    private static IEnumerable<string> ExtractBlockSegments(TypedCrawlBlock block)
    {
        if (string.Equals(block.Kind, "row", StringComparison.OrdinalIgnoreCase))
        {
            if (block.Cells is null) yield break;
            foreach (var cell in block.Cells)
            {
                if (!string.IsNullOrWhiteSpace(cell)) yield return cell;
            }

            yield break;
        }

        if (!string.IsNullOrWhiteSpace(block.Text))
            yield return block.Text;
    }

    private static List<string> ExtractWords(string text)
    {
        var list = new List<string>();
        foreach (Match m in WordTokenRegex().Matches(text))
            list.Add(m.Value);
        return list;
    }

    private static bool IsContraction(string word)
    {
        var normalized = word.Replace('\u2019', '\'');
        if (!normalized.Contains('\'')) return false;
        return ContractionRegex().IsMatch(normalized);
    }

    private static IEnumerable<(string Text, char Terminal)> SplitSentences(string text)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            sb.Append(ch);
            if (ch is '.' or '!' or '?')
            {
                // Treat punctuation as sentence end when followed by end-of-string or whitespace/closing quote.
                var nextIsBoundary = i == text.Length - 1 || char.IsWhiteSpace(text[i + 1]) || text[i + 1] is '"' or '\'' or ')' or ']';
                if (nextIsBoundary)
                {
                    var s = sb.ToString().Trim();
                    if (s.Length > 0) yield return (s, ch);
                    sb.Clear();
                }
            }
        }

        var tail = sb.ToString().Trim();
        if (tail.Length > 0) yield return (tail, '.');
    }

    private static int CountSyllables(string rawWord)
    {
        var word = rawWord.ToLowerInvariant().Replace("'", string.Empty).Replace("\u2019", string.Empty);
        if (word.Length <= 3) return 1;

        var trimmed = word.EndsWith('e') && !word.EndsWith("le", StringComparison.Ordinal)
            ? word[..^1]
            : word;
        var count = VowelGroupRegex().Matches(trimmed).Count;
        return Math.Max(1, count);
    }

    private static string? NormalizeBigramToken(string rawWord)
    {
        var lower = rawWord.ToLowerInvariant().Replace('\u2019', '\'');
        if (lower.Length < 3) return null;
        if (Stopwords.Contains(lower)) return null;
        return lower;
    }

    private static int CountEmojis(string text)
    {
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            if ((v >= 0x1F300 && v <= 0x1FAFF) || (v >= 0x2600 && v <= 0x27BF))
                count++;
        }

        return count;
    }

    private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
    private static double Round4(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);
}
