using System.Text.Json;
using System.Globalization;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.GeekCrawler;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Content;

/// <summary>
/// One page of the person's site as its newest crawl holds it: its id in that crawl, title, address and section, and whether it is new
/// since the crawl before (its address was not in it).
/// </summary>
public sealed record SitePage(Guid PageId, string Title, string Url, string Section, bool New = false);

/// <summary>The pages of a project's site from its newest finished crawl, that crawl, and when the one before it was made (null: none).</summary>
public sealed record SitePageList(Guid RunId, DateTimeOffset? CrawledAt, IReadOnlyList<SitePage> Pages, DateTimeOffset? PreviousCrawledAt = null);

/// <summary>A page of the site to write a batch from: its title, address and text, as the crawl read it.</summary>
public sealed record SitePageSource(string Title, string Url, string Text);

/// <summary>
/// The pages of the person's own site to start a batch from (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2c; Jeff, 8 Dec 2026,
/// having crawled his site and seen none of its pages on the Post page). Read from the newest finished crawl of the project's site,
/// whatever started it (<see cref="ISiteCrawls"/>); a page's text is the RAG Library's projection of it, as <c>OwnSiteArticles</c> reads
/// one, so nothing here turns a page into text a second way.
/// </summary>
public sealed partial class SitePages(
    IGccOwnProjectRepository own, ISiteCrawls crawls, IGccCrawlPageReader pages, IGeekCrawlerRagClient library, ILogger<SitePages>? logger = null)
{
    private const int PageBatch = 50;

    /// <summary>
    /// The site's pages: https, answered 200 with no failure; one per address, in address order. A page's title is its own, else its
    /// first heading (many crawled pages carry no title of their own, as <see cref="GccPublishedAddresses"/> found), else its address's
    /// last part; no page is left out for want of one (Jeff, 8 Dec 2026: the list came back empty).
    /// </summary>
    public async Task<Result<SitePageList>> ListAsync(GccViewer viewer, Guid projectId, CancellationToken ct)
    {
        try
        {
            var crawled = await CrawlsAsync(viewer, projectId, ct).ConfigureAwait(false);
            if (!crawled.IsSuccess) return Result<SitePageList>.Failure(crawled.Error!, crawled.ErrorCode!);
            var crawl = crawled.Value![0];
            var previous = crawled.Value.Count > 1 ? crawled.Value[1] : null;
            // The addresses the crawl before held: a page of the newest whose address is not among them is new since.
            var before = previous is null ? null : await AddressesAsync(previous.RunId, ct).ConfigureAwait(false);

            var found = new List<SitePage>();
            int read = 0, notAnswered = 0, notHttps = 0;
            for (var offset = 0; ; offset += PageBatch)
            {
                var batch = await pages.ListPageBlocksAsync(crawl.RunId, PageBatch, offset, ct).ConfigureAwait(false);
                read += batch.Count;
                foreach (var page in batch)
                {
                    var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
                    if (page.StatusCode != 200 || page.FailureReason is not null)
                    {
                        notAnswered++;
                        continue;
                    }
                    if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
                    {
                        notHttps++;
                        continue;
                    }
                    var path = url.AbsolutePath.Trim('/');
                    var title = string.IsNullOrWhiteSpace(page.Title) ? GccPublishedAddresses.FirstHeading(page.Blocks) ?? TitleOf(path) : page.Title.Trim();
                    var at = url.GetLeftPart(UriPartial.Path);
                    found.Add(new SitePage(page.Id, title, at, path.Length == 0 ? "home" : path.Split('/')[0], before is not null && !before.Contains(Key(at))));
                }

                if (batch.Count < PageBatch) break;
            }

            var listed = found
                .DistinctBy(page => page.Url.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
                .OrderBy(page => page.Url, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (logger is not null) LogListed(crawl.RunId, read, listed.Count, notAnswered, notHttps);
            return Result<SitePageList>.Success(new SitePageList(crawl.RunId, crawl.MadeAt, listed, previous?.MadeAt));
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
            var title = string.IsNullOrWhiteSpace(page.Title) ? TitleOf(url.AbsolutePath.Trim('/')) : page.Title.Trim();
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

    /// <summary>
    /// The text of the page at <paramref name="address"/> on the project's site, from the newest of its site's finished crawls that holds
    /// it, looking at most <paramref name="maxCrawls"/> crawls back (a page the newest crawl missed is still in an earlier one), with that
    /// crawl's id; or why it could not be read. The project must be the person's, as for <see cref="ReadAsync"/>.
    /// </summary>
    public async Task<Result<(SitePageSource Page, Guid RunId)>> ReadAddressAsync(
        GccViewer viewer, Guid projectId, string address, int maxCrawls, CancellationToken ct, Guid? alsoRun = null)
    {
        try
        {
            if (!Uri.TryCreate(address, UriKind.Absolute, out var wanted)) return Result<(SitePageSource, Guid)>.Failure("That is not an address.", SocialFailureCodes.InvalidRequest);
            var crawled = await CrawlsAsync(viewer, projectId, ct).ConfigureAwait(false);
            if (!crawled.IsSuccess) return Result<(SitePageSource, Guid)>.Failure(crawled.Error!, crawled.ErrorCode!);
            if (!library.IsEnabled)
                return Result<(SitePageSource, Guid)>.Failure("The RAG Library is not connected, so the page's text could not be read.", SocialFailureCodes.StoreUnavailable);

            var key = Key(wanted.GetLeftPart(UriPartial.Path));
            var looked = new List<Guid>();
            // The site's own crawls, newest first; then the crawl named, when the page is in none of them.
            var runs = crawled.Value!.Take(Math.Max(1, maxCrawls)).Select(crawl => crawl.RunId).ToList();
            if (alsoRun is { } named && named != Guid.Empty && !runs.Contains(named)) runs.Add(named);
            foreach (var runId in runs)
            {
                looked.Add(runId);
                Guid? pageId = null;
                for (var offset = 0; pageId is null; offset += PageBatch)
                {
                    var batch = await pages.ListPageBlocksAsync(runId, PageBatch, offset, ct).ConfigureAwait(false);
                    pageId = batch.FirstOrDefault(page => Uri.TryCreate(string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl, UriKind.Absolute, out var url)
                        && Key(url.GetLeftPart(UriPartial.Path)) == key && page.StatusCode == 200)?.Id;
                    if (batch.Count < PageBatch) break;
                }

                if (pageId is not { } found) continue;
                var page = await library.GetPageTextAsync(found.ToString("D"), ct, runId.ToString("D")).ConfigureAwait(false);
                if (page is null || string.IsNullOrWhiteSpace(page.Text)) continue;
                var title = string.IsNullOrWhiteSpace(page.Title) ? TitleOf(wanted.AbsolutePath.Trim('/')) : page.Title.Trim();
                return Result<(SitePageSource, Guid)>.Success((new SitePageSource(title, wanted.GetLeftPart(UriPartial.Path), page.Text), runId));
            }

            return Result<(SitePageSource, Guid)>.Failure(
                $"{address} has no text in the {looked.Count} crawl(s) looked through ({string.Join(", ", looked)}).", SocialFailureCodes.NotFound);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Result<(SitePageSource, Guid)>.Failure($"The page could not be read just now ({ex.GetType().Name}).", SocialFailureCodes.StoreUnavailable);
        }
    }

    private async Task<Result<SiteCrawl>> NewestAsync(GccViewer viewer, Guid projectId, CancellationToken ct)
    {
        var crawled = await CrawlsAsync(viewer, projectId, ct).ConfigureAwait(false);
        return crawled.IsSuccess ? Result<SiteCrawl>.Success(crawled.Value![0]) : Result<SiteCrawl>.Failure(crawled.Error!, crawled.ErrorCode!);
    }

    /// <summary>The finished crawls of the project's site, newest first.</summary>
    private async Task<Result<IReadOnlyList<SiteCrawl>>> CrawlsAsync(GccViewer viewer, Guid projectId, CancellationToken ct)
    {
        if (viewer.UserId == Guid.Empty || await own.GetAsync(projectId, viewer, ct).ConfigureAwait(false) is not { } project)
            return Result<IReadOnlyList<SiteCrawl>>.Failure("That project is not one of yours.", SocialFailureCodes.NotFound);
        if (project.ProjectSiteRunId is not Guid projectRun)
            return Result<IReadOnlyList<SiteCrawl>>.Failure("This project has no crawl of its site, so its pages cannot be listed.", SocialFailureCodes.InvalidRequest);
        return Result<IReadOnlyList<SiteCrawl>>.Success(await crawls.NewestFirstAsync(projectRun, viewer.UserId, ct).ConfigureAwait(false));
    }

    /// <summary>Every address a crawl holds, as <see cref="Key"/> compares them.</summary>
    private async Task<HashSet<string>> AddressesAsync(Guid runId, CancellationToken ct)
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        for (var offset = 0; ; offset += PageBatch)
        {
            var batch = await pages.ListPageBlocksAsync(runId, PageBatch, offset, ct).ConfigureAwait(false);
            foreach (var page in batch)
            {
                var address = string.IsNullOrWhiteSpace(page.FinalUrl) ? page.Url : page.FinalUrl;
                if (Uri.TryCreate(address, UriKind.Absolute, out var url)) addresses.Add(Key(url.GetLeftPart(UriPartial.Path)));
            }
            if (batch.Count < PageBatch) break;
        }

        return addresses;
    }

    /// <summary>An address as two crawls are compared by: no scheme, no "www.", no trailing slash, in lower case.</summary>
    private static string Key(string address)
    {
        var key = address.ToLowerInvariant();
        key = key[(key.IndexOf("://", StringComparison.Ordinal) is var at and >= 0 ? at + 3 : 0)..];
        if (key.StartsWith("www.", StringComparison.Ordinal)) key = key[4..];
        return key.TrimEnd('/');
    }

    private static Result<SitePageSource> Refused(string why) => Result<SitePageSource>.Failure(why, SocialFailureCodes.InvalidRequest);

    /// <summary>A page's address's last part as words, for a page with no title or heading: "ad-spend-optimization" is "Ad spend optimization".</summary>
    internal static string TitleOf(string path)
    {
        var last = path.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        if (string.IsNullOrWhiteSpace(last)) return "Home";
        var words = Uri.UnescapeDataString(last).Replace('-', ' ').Replace('_', ' ').Trim();
        return words.Length == 0 ? "Home" : char.ToUpper(words[0], CultureInfo.InvariantCulture) + words[1..];
    }

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Site pages from crawl {RunId}: {Read} read, {Listed} listed, {NotAnswered} not answered 200, {NotHttps} not https.")]
    private partial void LogListed(Guid runId, int read, int listed, int notAnswered, int notHttps);
}
