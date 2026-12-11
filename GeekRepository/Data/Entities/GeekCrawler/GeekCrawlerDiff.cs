using GeekApplication.Models.GeekCrawler;

namespace GeekRepository.Data.Entities.GeekCrawler;

/// <summary>
/// MongoDB document stored in the <c>crawl_run_diffs</c> collection of the <c>geek_crawler</c> database. Never stored in PostgreSQL.
/// </summary>
public sealed class GeekCrawlerRunDiff
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? PreviousRunId { get; set; }
    public Guid CurrentRunId { get; set; }
    public string OwnerUserId { get; set; } = string.Empty;
    public string CrawlType { get; set; } = string.Empty;
    public string SeedKey { get; set; } = string.Empty;
    public string SeedUrl { get; set; } = string.Empty;
    public List<string> AddedUrls { get; set; } = [];
    public List<string> RemovedUrls { get; set; } = [];
    public List<GeekCrawlerChangedPageDiff> ChangedPages { get; set; } = [];
    public int UnchangedPageCount { get; set; }
    public bool HasMaterialChanges { get; set; }
    public DateTimeOffset ComputedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public CrawlRunDiff ToModel() => new(
        Id,
        PreviousRunId,
        CurrentRunId,
        OwnerUserId,
        CrawlType,
        SeedKey,
        SeedUrl,
        AddedUrls ?? [],
        RemovedUrls ?? [],
        (ChangedPages ?? []).Select(p => p.ToModel()).ToList(),
        UnchangedPageCount,
        HasMaterialChanges,
        ComputedAtUtc);

    public static GeekCrawlerRunDiff FromModel(CrawlRunDiff model) => new()
    {
        Id = model.Id,
        PreviousRunId = model.PreviousRunId,
        CurrentRunId = model.CurrentRunId,
        OwnerUserId = model.OwnerUserId,
        CrawlType = model.CrawlType,
        SeedKey = model.SeedKey,
        SeedUrl = model.SeedUrl,
        AddedUrls = [.. model.AddedUrls],
        RemovedUrls = [.. model.RemovedUrls],
        ChangedPages = model.ChangedPages.Select(GeekCrawlerChangedPageDiff.FromModel).ToList(),
        UnchangedPageCount = model.UnchangedPageCount,
        HasMaterialChanges = model.HasMaterialChanges,
        ComputedAtUtc = model.ComputedAtUtc,
    };
}

public sealed class GeekCrawlerChangedPageDiff
{
    public string Url { get; set; } = string.Empty;
    public Guid PageId { get; set; }
    public List<string> AddedBlockHashes { get; set; } = [];
    public List<string> RemovedBlockHashes { get; set; } = [];
    public List<string> ChangedHeadings { get; set; } = [];

    public ChangedPageDiff ToModel() => new(
        Url,
        PageId,
        AddedBlockHashes ?? [],
        RemovedBlockHashes ?? [],
        ChangedHeadings ?? []);

    public static GeekCrawlerChangedPageDiff FromModel(ChangedPageDiff model) => new()
    {
        Url = model.Url,
        PageId = model.PageId,
        AddedBlockHashes = [.. model.AddedBlockHashes],
        RemovedBlockHashes = [.. model.RemovedBlockHashes],
        ChangedHeadings = [.. model.ChangedHeadings],
    };
}
