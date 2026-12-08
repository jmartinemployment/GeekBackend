using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Content;

/// <summary>One page of the person's site as its newest crawl holds it: its id in that crawl, title, address and section.</summary>
public sealed record SitePage(Guid PageId, string Title, string Url, string Section);

/// <summary>The pages of a project's site from its newest finished crawl, and that crawl.</summary>
public sealed record SitePageList(Guid RunId, DateTimeOffset? CrawledAt, IReadOnlyList<SitePage> Pages);

/// <summary>A page of the site to write a batch from: its title, address and text, as the crawl read it.</summary>
public sealed record SitePageSource(string Title, string Url, string Text);

/// <summary>
/// The pages of the person's own site to start a batch from (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2c; Jeff, 8 Dec 2026,
/// having crawled his site and seen none of its pages on the Post page). Read from the newest finished crawl of the project's site,
/// whatever started it (<see cref="ISiteCrawls"/>); a page's text is the RAG Library's projection of it, as <c>OwnSiteArticles</c> reads
/// one, so nothing here turns a page into text a second way.
/// </summary>
public sealed class SitePages(IGccOwnProjectRepository own, ISiteCrawls crawls, IGccCrawlPageReader pages, IGeekCrawlerRagClient library)
{
    private const int PageBatch = 50;

    /// <summary>The site's pages: https, answered 200 with no failure, with a title; one per address, in address order.</summary>
    public async Task<Result<SitePageList>> ListAsync(GccViewer viewer, Guid projectId, CancellationToken ct)
    {
        try
        {
            var newest = await NewestAsync(viewer, projectId, ct).ConfigureAwait(false);
            if (!newest.IsSuccess) return Result<SitePageList>.Failure(newest.Error!, newest.ErrorCode!);
            var crawl = newest.Value!;

            var found = new List<SitePage>();
            for (var offset = 0; ; offset += PageBatch)
            {
                var batch = await pages.ListPageBlocksAsync(crawl.RunId, PageBatch, offset, ct).ConfigureAwait(false);
                foreach (var page in batch)
                {
                    var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
                    if (page.StatusCode != 200 || page.FailureReason is not null || string.IsNullOrWhiteSpace(page.Title)
                        || !Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                        continue;
                    var path = url.AbsolutePath.Trim('/');
                    found.Add(new SitePage(page.Id, page.Title.Trim(), url.GetLeftPart(UriPartial.Path), path.Length == 0 ? "home" : path.Split('/')[0]));
                }

                if (batch.Count < PageBatch) break;
            }

            var listed = found
                .DistinctBy(page => page.Url.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
                .OrderBy(page => page.Url, StringComparer.OrdinalIgnoreCase)
                .ToList();
            return Result<SitePageList>.Success(new SitePageList(crawl.RunId, crawl.MadeAt, listed));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Result<SitePageList>.Failure($"The crawl of your site could not be read just now ({ex.GetType().Name}).", SocialFailureCodes.StoreUnavailable);
        }
    }

    /// <summary>
    /// The page to write a batch from: in the newest crawl of the project's site (a newer one since the list was read is refused, to
    /// choose again), with an https address and text no longer than a source may be.
    /// </summary>
    public async Task<Result<SitePageSource>> ReadAsync(GccViewer viewer, Guid projectId, Guid runId, Guid pageId, CancellationToken ct)
    {
        try
        {
            var newest = await NewestAsync(viewer, projectId, ct).ConfigureAwait(false);
            if (!newest.IsSuccess) return Result<SitePageSource>.Failure(newest.Error!, newest.ErrorCode!);
            if (newest.Value!.RunId != runId)
                return Refused("Your site was crawled again since its pages were listed. Choose the page again.");
            if (!library.IsEnabled)
                return Result<SitePageSource>.Failure("The RAG Library is not connected, so the page's text could not be read.", SocialFailureCodes.StoreUnavailable);

            var page = await library.GetPageTextAsync(pageId.ToString("D"), ct, runId.ToString("D")).ConfigureAwait(false);
            if (page is null || !Guid.TryParse(page.RunId, out var pageRun) || pageRun != runId)
                return Refused("That page is not in the newest crawl of your site, or the RAG Library has no text for it.");
            var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
            if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                return Refused("The page's address is not an https address, so the short pieces could not link to it.");
            var title = page.Title?.Trim();
            if (string.IsNullOrEmpty(title)) return Refused("The crawl has no title for this page.");
            if (title.Length > ContentSourceLimits.MaxTitleCharacters) return Refused($"The page's title is longer than {ContentSourceLimits.MaxTitleCharacters} characters.");
            if (string.IsNullOrWhiteSpace(page.Text)) return Refused("The crawl holds no text for this page.");
            if (page.Text.Length > ContentSourceLimits.MaxTextCharacters)
                return Refused($"The page is {page.Text.Length:N0} characters, longer than {ContentSourceLimits.MaxTextCharacters:N0}. Nothing was cut.");
            return Result<SitePageSource>.Success(new SitePageSource(title, url.GetLeftPart(UriPartial.Path), page.Text));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Result<SitePageSource>.Failure($"The page could not be read just now ({ex.GetType().Name}).", SocialFailureCodes.StoreUnavailable);
        }
    }

    private async Task<Result<SiteCrawl>> NewestAsync(GccViewer viewer, Guid projectId, CancellationToken ct)
    {
        if (viewer.UserId == Guid.Empty || await own.GetAsync(projectId, viewer, ct).ConfigureAwait(false) is not { } project)
            return Result<SiteCrawl>.Failure("That project is not one of yours.", SocialFailureCodes.NotFound);
        if (project.ProjectSiteRunId is not Guid projectRun)
            return Result<SiteCrawl>.Failure("This project has no crawl of its site, so its pages cannot be listed.", SocialFailureCodes.InvalidRequest);
        return Result<SiteCrawl>.Success(await crawls.NewestAsync(projectRun, viewer.UserId, ct).ConfigureAwait(false));
    }

    private static Result<SitePageSource> Refused(string why) => Result<SitePageSource>.Failure(why, SocialFailureCodes.InvalidRequest);
}
