namespace GeekRepository.Data.Entities.GeekCrawler;

public class GeekCrawlerRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string OwnerUserId { get; set; } = string.Empty;
    public string CrawlType { get; set; } = string.Empty;
    public string Status { get; set; } = "pending";
    public string SeedUrlsJson { get; set; } = "[]";
    public string? SeedKey { get; set; }
    public string? HostProgressJson { get; set; }
    public string? ErrorSummary { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
    /** Set only when every persisted usable page has extracted content. */
    public DateTimeOffset? ContentReadyAt { get; set; }

    /**
     * The crawl's completion report: what was stored, what was excluded by policy, what failed and
     * why. Written once at commit or abort. Null on a run that never reached either.
     */
    public string? CrawlReportJson { get; set; }

    /**
     * Geek-Crawler-Rag index status, mirrored from its index-status webhook. Null on a run that
     * was never (yet) indexed. Written only via UpdateRagIndexStatusAsync's atomic $set -- never
     * through UpdateRunAsync's read-modify-replace, which would race a concurrent crawl-progress
     * write on this same document.
     */
    public string? RagState { get; set; }
    public int? RagChunksUpserted { get; set; }
    public int? RagPagesEnglish { get; set; }

    /**
     * Pages the Library refused as not citable. Persisted, not only pushed over SignalR,
     * because the SignalR frame is live-only: nobody watching at the time means the number is
     * gone, and it is the number that explains why a run's corpus is smaller than its page
     * count. GccDeclaredUrlEvidence reads RagPagesEnglish to decide whether evidence landed
     * and has no way to tell "40 pages, the site is small" from "40 pages, 460 were error
     * pages" without it.
     */
    public int? RagPagesSkippedUnusable { get; set; }

    public DateTimeOffset? RagIndexedAtUtc { get; set; }

    /**
     * The aggregator's collection run this news run belongs to (Geek-News-Aggregator's collectionRunId). Set only on a
     * <c>news</c> run; null on every other crawl type.
     */
    public string? NewsBatchId { get; set; }

    /**
     * The verified article a <c>news</c> run crawls. Set only on a <c>news</c> run; null on every other crawl type.
     */
    public GeekCrawlerNewsSource? NewsSource { get; set; }
}
