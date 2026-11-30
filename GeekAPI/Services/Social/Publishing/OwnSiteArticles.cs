using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Publishing;

/// <summary>
/// The articles on a business's own site, as its own crawl has them, so nobody pastes one. A crawl belongs to the person
/// who ran it, and only a finished <see cref="CrawlTypes.ProjectSite"/> crawl owned by the caller is ever read: never a
/// partner's or a competitor's, and never another person's. An article's text is the RAG Library's one projection of the
/// page (<see cref="IGeekCrawlerRagClient.GetPageTextAsync"/>); nothing here turns a page into text a second way.
/// </summary>
public sealed class OwnSiteArticles(HttpGeekCrawlerRepository crawls, IGeekCrawlerRagClient library, ILogger<OwnSiteArticles> logger)
{
    private const int MaxRuns = 200;
    private const int PageBatch = 50;

    /// <summary>The parts of a site that hold articles. A page that has another crawled page under it is a listing, not an article.</summary>
    private static readonly string[] ArticleSections = ["blog", "use-cases"];

    public async Task<Result<OwnSiteArticleList>> ListAsync(Guid ownerUserId, CancellationToken ct)
    {
        try
        {
            var runs = await crawls.ListRunsForUserAsync(ownerUserId.ToString("D"), CrawlTypes.ProjectSite, MaxRuns, ct).ConfigureAwait(false);
            var newest = runs.Where(r => IsFinishedOwnSite(r, ownerUserId))
                .GroupBy(r => r.SeedKey ?? r.SeedUrlsJson, StringComparer.Ordinal)
                .Select(slot => slot.OrderByDescending(r => r.CreatedAtUtc).First())
                .OrderByDescending(r => r.CreatedAtUtc);

            var list = new OwnSiteArticleList();
            foreach (var run in newest)
                list.Sites.Add(await SiteAsync(run, ct).ConfigureAwait(false));
            return Result<OwnSiteArticleList>.Success(list);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogError(ex, "The crawl of a business's own site could not be listed.");
            return Result<OwnSiteArticleList>.Failure("Your site's crawl could not be read, so its articles are not listed.", SocialFailureCodes.StoreUnavailable);
        }
    }

    /// <summary>One article, whole, as a source the writer can read. It is not stored.</summary>
    public async Task<Result<ContentSource>> ReadAsync(Guid tenantId, Guid ownerUserId, Guid runId, Guid pageId, CancellationToken ct)
    {
        if (runId == Guid.Empty || pageId == Guid.Empty)
            return Fail("Name the article's crawl and page.", SocialFailureCodes.InvalidRequest);

        GeekCrawlerRunDto? run;
        try
        {
            run = await crawls.GetRunAsync(runId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger.LogError(ex, "Crawl {RunId} could not be read.", runId);
            return Fail("Your site's crawl could not be read, so nothing was written.", SocialFailureCodes.StoreUnavailable);
        }

        // Another person's crawl, a partner's and one that is not finished are all answered alike: not yours to write from.
        if (run is null || !IsFinishedOwnSite(run, ownerUserId))
            return Fail("That article is not in a finished crawl of your own site.", SocialFailureCodes.NotFound);

        if (!library.IsEnabled)
            return Fail("The RAG Library is not connected, so the article's text could not be read. Nothing was written.", SocialFailureCodes.StoreUnavailable);

        var page = await library.GetPageTextAsync(pageId.ToString("D"), ct, runId.ToString("D")).ConfigureAwait(false);
        if (page is null)
            return Fail("The RAG Library gave no text for this page. Either it refuses the page or it could not be reached. Nothing was written.", SocialFailureCodes.StoreUnavailable);
        if (!Guid.TryParse(page.RunId, out var pageRun) || pageRun != runId)
            return Fail("The RAG Library answered with a page from another crawl. Nothing was written.", SocialFailureCodes.StoreUnavailable);

        var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            return Fail("The article's address is not an https address, so a post could not link to it.", SocialFailureCodes.InvalidRequest);
        var title = page.Title?.Trim();
        if (string.IsNullOrEmpty(title))
            return Fail("The crawl has no title for this page. Nothing was written.", SocialFailureCodes.InvalidRequest);
        if (title.Length > ContentSourceLimits.MaxTitleCharacters)
            return Fail($"The article's title is longer than {ContentSourceLimits.MaxTitleCharacters} characters.", SocialFailureCodes.InvalidRequest);
        if (page.Text.Length > ContentSourceLimits.MaxTextCharacters)
            return Fail($"The article is {page.Text.Length} characters, longer than {ContentSourceLimits.MaxTextCharacters}. Nothing was cut, and nothing was written.", SocialFailureCodes.InvalidRequest);

        return Result<ContentSource>.Success(new ContentSource
        {
            Id = pageId,
            TenantId = tenantId,
            Kind = ContentSourceKinds.Url,
            CanonicalUrl = url.AbsoluteUri,
            Status = ContentSourceStatuses.Ready,
            Title = title,
            ExtractedText = page.Text,
        });
    }

    private async Task<OwnSite> SiteAsync(GeekCrawlerRunDto run, CancellationToken ct)
    {
        var pages = new List<(Uri Url, GeekCrawlerPageDto Page)>();
        for (var offset = 0; ; offset += PageBatch)
        {
            var batch = await crawls.ListPageBlocksAsync(run.Id, PageBatch, offset, ct).ConfigureAwait(false);
            foreach (var page in batch)
            {
                var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
                if (page.StatusCode == 200 && page.FailureReason is null && Uri.TryCreate(address, UriKind.Absolute, out var url))
                    pages.Add((url, page));
            }
            if (batch.Count < PageBatch) break;
        }

        var paths = pages.Select(p => PathOf(p.Url)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var articles = pages
            .Where(p => p.Url.Scheme == Uri.UriSchemeHttps && HasBlocks(p.Page) && !string.IsNullOrWhiteSpace(p.Page.Title) && IsArticle(PathOf(p.Url), paths))
            .DistinctBy(p => PathOf(p.Url), StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Url.AbsolutePath, StringComparer.OrdinalIgnoreCase)
            .Select(p => new OwnSiteArticle
            {
                PageId = p.Page.Id,
                Url = p.Url.AbsoluteUri,
                Title = p.Page.Title!.Trim(),
                Section = PathOf(p.Url).Split('/')[1],
            });

        return new OwnSite
        {
            RunId = run.Id,
            Site = pages.Count > 0 ? pages[0].Url.Host : run.SeedUrlsJson,
            CrawledAt = (run.CompletedAtUtc ?? run.CreatedAtUtc).UtcDateTime,
            PagesCrawled = pages.Count,
            Articles = articles.ToList(),
        };
    }

    private static bool IsFinishedOwnSite(GeekCrawlerRunDto run, Guid ownerUserId) =>
        string.Equals(run.OwnerUserId, ownerUserId.ToString("D"), StringComparison.Ordinal)
        && string.Equals(run.CrawlType, CrawlTypes.ProjectSite, StringComparison.Ordinal)
        && string.Equals(run.Status, GeekCrawlerRunStatuses.Complete, StringComparison.Ordinal)
        && run.ContentReadyAt is not null;

    private static bool HasBlocks(GeekCrawlerPageDto page) =>
        page.Blocks is { ValueKind: JsonValueKind.Array } blocks && blocks.GetArrayLength() > 0;

    private static string PathOf(Uri url) => url.AbsolutePath.TrimEnd('/');

    private static bool IsArticle(string path, IReadOnlySet<string> paths)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1
            && ArticleSections.Contains(parts[0], StringComparer.OrdinalIgnoreCase)
            && !paths.Any(other => other.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase));
    }

    private static Result<ContentSource> Fail(string message, string code) => Result<ContentSource>.Failure(message, code);
}
