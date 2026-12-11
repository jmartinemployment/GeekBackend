using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace GeekApplication.Models.GeekCrawler;

/// <summary>
/// Per-page diff across two crawl runs in the same (ownerUserId, crawlType, seedKey) slot.
/// Computed deterministically over typed Blocks (heading, paragraph, listItem, quote, code, row, term, definition).
/// </summary>
public sealed record ChangedPageDiff(
    string Url,
    Guid PageId,
    IReadOnlyList<string> AddedBlockHashes,
    IReadOnlyList<string> RemovedBlockHashes,
    IReadOnlyList<string> ChangedHeadings);

/// <summary>
/// Cross-run block-hash diff persisted in MongoDB (<c>crawl_run_diffs</c> collection in the <c>geek_crawler</c> database). Never stored in PostgreSQL.
/// </summary>
public sealed record CrawlRunDiff(
    Guid Id,
    Guid? PreviousRunId,
    Guid CurrentRunId,
    string OwnerUserId,
    string CrawlType,
    string SeedKey,
    string SeedUrl,
    IReadOnlyList<string> AddedUrls,
    IReadOnlyList<string> RemovedUrls,
    IReadOnlyList<ChangedPageDiff> ChangedPages,
    int UnchangedPageCount,
    bool HasMaterialChanges,
    DateTimeOffset ComputedAtUtc);

/// <summary>
/// Server-pushed SignalR event sent over <c>/hubs/geek-crawler-realtime</c> (<c>WakeCrawlSchedule</c>)
/// to wake an external Geek-Crawler-v2 instance with zero polling.
/// </summary>
public sealed record WakeCrawlScheduleEvent(
    Guid ScheduleId,
    string OwnerUserId,
    string CrawlType,
    string SeedUrl,
    int? MaxPages,
    DateTimeOffset TriggeredAtUtc);

/// <summary>One typed content block extracted by Geek-Crawler-v2.</summary>
public sealed record TypedCrawlBlock(
    string Kind,
    string? Text,
    IReadOnlyList<string>? Cells = null,
    int? Level = null);

/// <summary>Minimal per-page block snapshot fed into <see cref="CrawlRunDiffEngine"/>.</summary>
public sealed record CrawlPageBlocksSnapshot(
    Guid PageId,
    string Url,
    string? FinalUrl,
    IReadOnlyList<TypedCrawlBlock> Blocks);

/// <summary>
/// Pure deterministic block-hash diff engine operating directly on the 8 typed Block kinds.
/// Never converts to Markdown and never invokes an LLM.
/// </summary>
public static partial class CrawlRunDiffEngine
{
    public static readonly IReadOnlySet<string> KnownBlockKinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "heading",
        "paragraph",
        "listItem",
        "quote",
        "code",
        "row",
        "term",
        "definition",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespace();

    /// <summary>Normalizes text by trimming and collapsing whitespace runs into a single ASCII space.</summary>
    public static string NormalizeText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        return MultiWhitespace().Replace(value.Trim(), " ");
    }

    /// <summary>
    /// Computes a deterministic SHA-256 hex digest over a typed block's kind and normalized text/cells.
    /// </summary>
    public static string ComputeBlockHash(TypedCrawlBlock block)
    {
        var kind = string.IsNullOrWhiteSpace(block.Kind) ? "unknown" : block.Kind.Trim();
        string body;
        if (string.Equals(kind, "row", StringComparison.OrdinalIgnoreCase))
        {
            var cells = block.Cells is null
                ? string.Empty
                : string.Join(" | ", block.Cells.Select(NormalizeText));
            body = cells;
        }
        else
        {
            body = NormalizeText(block.Text);
        }

        var canonical = $"{kind.ToLowerInvariant()}\n{body}";
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>Canonical URL key for matching the same page across two runs.</summary>
    public static string CanonicalPageUrl(string url, string? finalUrl)
    {
        var raw = !string.IsNullOrWhiteSpace(finalUrl) ? finalUrl.Trim() : (url ?? string.Empty).Trim();
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            var builder = new UriBuilder(uri)
            {
                Scheme = uri.Scheme.ToLowerInvariant(),
                Host = uri.Host.ToLowerInvariant(),
                Fragment = string.Empty,
            };
            if ((builder.Scheme == "https" && builder.Port == 443) || (builder.Scheme == "http" && builder.Port == 80))
                builder.Port = -1;
            var path = builder.Path;
            if (path.Length > 1 && path.EndsWith('/'))
                builder.Path = path.TrimEnd('/');
            return builder.Uri.AbsoluteUri;
        }

        return raw;
    }

    /// <summary>
    /// Computes a deterministic <see cref="CrawlRunDiff"/> comparing <paramref name="previousPages"/>
    /// against <paramref name="currentPages"/>.
    /// </summary>
    public static CrawlRunDiff Compute(
        Guid? previousRunId,
        Guid currentRunId,
        string ownerUserId,
        string crawlType,
        string seedKey,
        string seedUrl,
        IReadOnlyList<CrawlPageBlocksSnapshot> previousPages,
        IReadOnlyList<CrawlPageBlocksSnapshot> currentPages,
        DateTimeOffset computedAtUtc)
    {
        var prevByUrl = new Dictionary<string, CrawlPageBlocksSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in previousPages)
        {
            var key = CanonicalPageUrl(page.Url, page.FinalUrl);
            if (!string.IsNullOrEmpty(key) && !prevByUrl.ContainsKey(key))
                prevByUrl[key] = page;
        }

        var currByUrl = new Dictionary<string, CrawlPageBlocksSnapshot>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in currentPages)
        {
            var key = CanonicalPageUrl(page.Url, page.FinalUrl);
            if (!string.IsNullOrEmpty(key) && !currByUrl.ContainsKey(key))
                currByUrl[key] = page;
        }

        var addedUrls = currByUrl.Keys
            .Where(u => !prevByUrl.ContainsKey(u))
            .OrderBy(u => u, StringComparer.Ordinal)
            .ToList();

        var removedUrls = prevByUrl.Keys
            .Where(u => !currByUrl.ContainsKey(u))
            .OrderBy(u => u, StringComparer.Ordinal)
            .ToList();

        var changedPages = new List<ChangedPageDiff>();
        var unchangedCount = 0;

        foreach (var (url, currPage) in currByUrl.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!prevByUrl.TryGetValue(url, out var prevPage))
                continue;

            var prevHashes = BuildHashSet(prevPage.Blocks);
            var currHashes = BuildHashSet(currPage.Blocks);

            var addedHashes = currHashes.Except(prevHashes, StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal).ToList();
            var removedHashes = prevHashes.Except(currHashes, StringComparer.Ordinal).OrderBy(h => h, StringComparer.Ordinal).ToList();

            var prevHeadings = ExtractHeadings(prevPage.Blocks);
            var currHeadings = ExtractHeadings(currPage.Blocks);
            var changedHeadings = currHeadings
                .Except(prevHeadings, StringComparer.Ordinal)
                .Concat(prevHeadings.Except(currHeadings, StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(h => h, StringComparer.Ordinal)
                .ToList();

            if (addedHashes.Count > 0 || removedHashes.Count > 0 || changedHeadings.Count > 0)
            {
                changedPages.Add(new ChangedPageDiff(
                    url,
                    currPage.PageId,
                    addedHashes,
                    removedHashes,
                    changedHeadings));
            }
            else
            {
                unchangedCount++;
            }
        }

        var hasMaterialChanges = addedUrls.Count > 0 || removedUrls.Count > 0 || changedPages.Count > 0;

        return new CrawlRunDiff(
            Id: Guid.NewGuid(),
            PreviousRunId: previousRunId,
            CurrentRunId: currentRunId,
            OwnerUserId: ownerUserId,
            CrawlType: crawlType,
            SeedKey: seedKey,
            SeedUrl: seedUrl,
            AddedUrls: addedUrls,
            RemovedUrls: removedUrls,
            ChangedPages: changedPages,
            UnchangedPageCount: unchangedCount,
            HasMaterialChanges: hasMaterialChanges,
            ComputedAtUtc: computedAtUtc.ToUniversalTime());
    }

    private static HashSet<string> BuildHashSet(IReadOnlyList<TypedCrawlBlock> blocks)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks)
            set.Add(ComputeBlockHash(block));
        return set;
    }

    private static HashSet<string> ExtractHeadings(IReadOnlyList<TypedCrawlBlock> blocks)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var block in blocks)
        {
            if (!string.Equals(block.Kind, "heading", StringComparison.OrdinalIgnoreCase)) continue;
            var normalized = NormalizeText(block.Text);
            if (normalized.Length > 0) set.Add(normalized);
        }

        return set;
    }
}
