using GeekAPI.HttpClients;
using GeekApplication.Models.GeekCrawler;

namespace GeekAPI.Services.Social.Content;

/// <summary>A crawl of the person's own site: the run, and when it was made (null when it could not be read).</summary>
public sealed record SiteCrawl(Guid RunId, DateTimeOffset? MadeAt);

/// <summary>
/// Which crawl of the person's own site a project's pages are found in (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2b).
/// Found 7 Dec 2026: each project was tied to the crawl made with it, so a page published since (Ad Spend Optimization, 20 Aug) was
/// never found, and Jeff was told to crawl again by hand, which "makes no sense". The newest crawl of the same site is read instead.
/// </summary>
public interface ISiteCrawls
{
    /// <summary>
    /// The newest finished crawl of the same site as <paramref name="projectRunId"/> (the crawl the project was made with): the same
    /// owner, the operator's own site, the same seeds, complete and with its content ready. That crawl itself when none is newer.
    /// </summary>
    Task<SiteCrawl> NewestAsync(Guid projectRunId, CancellationToken ct);
}

/// <summary>Reads the crawls from GeekRepository's crawl store; a crawl that cannot be read throws, and the caller says so.</summary>
public sealed class SiteCrawls(HttpGeekCrawlerRepository crawls) : ISiteCrawls
{
    public async Task<SiteCrawl> NewestAsync(Guid projectRunId, CancellationToken ct)
    {
        var tied = await crawls.GetRunAsync(projectRunId, ct).ConfigureAwait(false);
        if (tied is null) return new SiteCrawl(projectRunId, null);
        var own = new SiteCrawl(tied.Id, tied.CreatedAtUtc);
        if (tied.CrawlType != CrawlTypes.ProjectSite || string.IsNullOrWhiteSpace(tied.OwnerUserId) || string.IsNullOrWhiteSpace(tied.SeedKey))
            return own;

        var newest = await crawls.GetRunForSlotAsync(tied.OwnerUserId, tied.CrawlType, tied.SeedKey, publishedOnly: true, ct).ConfigureAwait(false);
        return newest is null || newest.Id == tied.Id || newest.ContentReadyAt is null || newest.CreatedAtUtc <= tied.CreatedAtUtc
            ? own
            : new SiteCrawl(newest.Id, newest.CreatedAtUtc);
    }
}

/// <summary>For a caller with no crawl store to ask: the project's own crawl, as before Step 2b.</summary>
public sealed class ProjectCrawlOnly : ISiteCrawls
{
    public static readonly ProjectCrawlOnly Instance = new();

    public Task<SiteCrawl> NewestAsync(Guid projectRunId, CancellationToken ct) => Task.FromResult(new SiteCrawl(projectRunId, null));
}
