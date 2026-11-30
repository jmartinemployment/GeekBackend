using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social.Publishing;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Social;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Social;

/// <summary>
/// A business's own articles come from its own finished crawl and nowhere else: never a partner's or competitor's crawl,
/// never another person's, never one still running. The text is the RAG Library's, whole or not at all.
/// </summary>
public class OwnSiteArticlesTests
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Tenant = Guid.NewGuid();
    private static readonly Guid RunId = Guid.NewGuid();
    private static readonly Guid PageId = Guid.NewGuid();
    private static readonly DateTimeOffset Crawled = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private static GeekCrawlerRunDto Run(
        Guid? id = null, Guid? owner = null, string type = CrawlTypes.ProjectSite, string status = GeekCrawlerRunStatuses.Complete,
        DateTimeOffset? created = null, bool ready = true, string seedKey = "site") =>
        new(id ?? RunId, (owner ?? Owner).ToString("D"), type, status, "[\"https://geekatyourspot.com/\"]", seedKey, null, null,
            created ?? Crawled, created ?? Crawled, created ?? Crawled, ready ? created ?? Crawled : null);

    private static GeekCrawlerPageDto Page(string path, string? title = "A title", int status = 200, string? failure = null, bool blocks = true, Guid? id = null) =>
        new(id ?? Guid.NewGuid(), RunId, "https://geekatyourspot.com", "https://geekatyourspot.com" + path, "https://geekatyourspot.com" + path, status, true,
            null, failure, Crawled, title, null, null,
            blocks ? JsonSerializer.SerializeToElement(new[] { new { type = "paragraph", text = "Words." } }) : null);

    private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Encoding.UTF8, "application/json") };

    /// <summary>A GeekRepository that answers with these runs and pages, honouring the page offset and limit.</summary>
    private static ScriptedModelHandler Repository(IReadOnlyList<GeekCrawlerRunDto> runs, IReadOnlyList<GeekCrawlerPageDto>? pages = null) => new((request, _) =>
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path.EndsWith("/runs/for-user", StringComparison.Ordinal)) return Json(runs);
        if (path.EndsWith("/pages/blocks", StringComparison.Ordinal))
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            return Json((pages ?? []).Skip(int.Parse(query["offset"]!)).Take(int.Parse(query["limit"]!)));
        }
        var run = runs.FirstOrDefault(r => path.EndsWith("/runs/" + r.Id, StringComparison.Ordinal));
        return run is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(run);
    });

    private static ScriptedModelHandler Library(object? page, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _) => page is null ? new HttpResponseMessage(status) : Json(page, status));

    private static object PageText(string text = "The whole article.", string? title = "Invoice automation", string? url = null, Guid? run = null) => new
    {
        pageId = PageId, runId = run ?? RunId, url = url ?? "https://geekatyourspot.com/blog/a", finalUrl = url ?? "https://geekatyourspot.com/blog/a", title, text,
    };

    private static OwnSiteArticles Articles(ScriptedModelHandler repository, ScriptedModelHandler? library = null, bool libraryOn = true)
    {
        var rag = new HttpClient(library ?? new ScriptedModelHandler((_, _) => throw new InvalidOperationException("The RAG Library must not be called.")));
        if (libraryOn) rag.BaseAddress = new Uri("https://rag.test/");
        return new OwnSiteArticles(
            new HttpGeekCrawlerRepository(new HttpClient(repository) { BaseAddress = new Uri("https://repository.test/") }, NullLogger<HttpGeekCrawlerRepository>.Instance),
            new HttpGeekCrawlerRagClient(rag, NullLogger<HttpGeekCrawlerRagClient>.Instance),
            NullLogger<OwnSiteArticles>.Instance);
    }

    [Fact]
    public async Task Only_blog_and_use_case_articles_are_listed_and_never_their_listing_pages()
    {
        var result = await Articles(Repository([Run()],
        [
            Page("/"), Page("/blog"), Page("/blog/accounting"), Page("/blog/accounting/invoice-automation", "Invoice automation"),
            Page("/use-cases/marketing"), Page("/use-cases/marketing/ads", "Ads"), Page("/tools/quickbooks"), Page("/about"),
        ])).ListAsync(Owner, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        var site = Assert.Single(result.Value!.Sites);
        Assert.Equal("geekatyourspot.com", site.Site);
        Assert.Equal(Crawled.UtcDateTime, site.CrawledAt);
        Assert.Equal(8, site.PagesCrawled);
        Assert.Equal(["Invoice automation", "Ads"], site.Articles.Select(a => a.Title));
        Assert.Equal(["blog", "use-cases"], site.Articles.Select(a => a.Section));
    }

    [Fact]
    public async Task A_page_that_failed_or_has_no_text_or_title_is_not_listed()
    {
        var result = await Articles(Repository([Run()],
        [
            Page("/blog/missing", status: 404), Page("/blog/failed", failure: "timeout"), Page("/blog/empty", blocks: false), Page("/blog/untitled", title: " "), Page("/blog/good", "Good"),
        ])).ListAsync(Owner, CancellationToken.None);

        Assert.Equal(["Good"], Assert.Single(result.Value!.Sites).Articles.Select(a => a.Title));
    }

    [Fact]
    public async Task Every_page_of_a_long_crawl_is_read()
    {
        var pages = Enumerable.Range(0, 123).Select(n => Page($"/blog/post-{n:000}", $"Post {n}")).ToList();

        var result = await Articles(Repository([Run()], pages)).ListAsync(Owner, CancellationToken.None);

        Assert.Equal(123, Assert.Single(result.Value!.Sites).Articles.Count);
    }

    [Fact]
    public async Task The_newest_finished_crawl_of_a_site_is_used_and_one_still_running_is_not()
    {
        var newest = Guid.NewGuid();
        var result = await Articles(Repository(
        [
            Run(Guid.NewGuid(), created: Crawled.AddDays(-9)),
            Run(newest, created: Crawled),
            Run(Guid.NewGuid(), status: GeekCrawlerRunStatuses.External, created: Crawled.AddDays(1), ready: false),
            Run(Guid.NewGuid(), status: GeekCrawlerRunStatuses.Failed, created: Crawled.AddDays(2)),
            Run(Guid.NewGuid(), created: Crawled.AddDays(3), ready: false),
        ], [Page("/blog/a")])).ListAsync(Owner, CancellationToken.None);

        Assert.Equal(newest, Assert.Single(result.Value!.Sites).RunId);
    }

    [Theory]
    [InlineData(CrawlTypes.Partner)]
    [InlineData(CrawlTypes.Competitors)]
    [InlineData(CrawlTypes.Local)]
    [InlineData(CrawlTypes.ConsultancyCompetitors)]
    public async Task A_crawl_that_is_not_the_business_s_own_site_is_never_listed_or_read(string type)
    {
        var articles = Articles(Repository([Run(type: type)], [Page("/blog/a")]));

        Assert.Empty((await articles.ListAsync(Owner, CancellationToken.None)).Value!.Sites);
        var read = await articles.ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);
        Assert.Equal(SocialFailureCodes.NotFound, read.ErrorCode);
    }

    [Fact]
    public async Task Another_person_s_crawl_is_never_listed_or_read()
    {
        var articles = Articles(Repository([Run(owner: Guid.NewGuid())], [Page("/blog/a")]));

        Assert.Empty((await articles.ListAsync(Owner, CancellationToken.None)).Value!.Sites);
        var read = await articles.ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);
        Assert.Equal(SocialFailureCodes.NotFound, read.ErrorCode);
    }

    [Fact]
    public async Task A_crawl_that_is_not_finished_or_does_not_exist_is_not_read()
    {
        var running = Articles(Repository([Run(status: GeekCrawlerRunStatuses.Running, ready: false)]));
        Assert.Equal(SocialFailureCodes.NotFound, (await running.ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None)).ErrorCode);

        var none = Articles(Repository([]));
        Assert.Equal(SocialFailureCodes.NotFound, (await none.ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None)).ErrorCode);
    }

    [Fact]
    public async Task A_store_that_cannot_be_read_is_a_failure_and_never_an_empty_list()
    {
        var result = await Articles(new ScriptedModelHandler((_, _) => new HttpResponseMessage(HttpStatusCode.BadGateway))).ListAsync(Owner, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
    }

    [Fact]
    public async Task An_article_is_read_whole_from_the_library_for_the_crawl_it_is_in()
    {
        var text = new string('a', 52_773);
        var library = Library(PageText(text));

        var result = await Articles(Repository([Run()]), library).ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(text, result.Value!.ExtractedText);
        Assert.Equal("Invoice automation", result.Value.Title);
        Assert.Equal("https://geekatyourspot.com/blog/a", result.Value.CanonicalUrl);
        Assert.Equal(Tenant, result.Value.TenantId);
        Assert.Equal($"/v1/pages/{PageId:D}?runId={RunId:D}", library.LastRequest!.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task An_article_over_the_limit_is_refused_and_never_cut()
    {
        var result = await Articles(Repository([Run()]), Library(PageText(new string('a', ContentSourceLimits.MaxTextCharacters + 1))))
            .ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Contains("Nothing was cut", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_the_library_refuses_or_one_from_another_crawl_writes_nothing()
    {
        var refused = await Articles(Repository([Run()]), Library(null, HttpStatusCode.NotFound)).ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, refused.ErrorCode);
        Assert.Contains("Nothing was written", refused.Error, StringComparison.Ordinal);

        var other = await Articles(Repository([Run()]), Library(PageText(run: Guid.NewGuid()))).ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, other.ErrorCode);
    }

    [Fact]
    public async Task A_library_that_is_not_connected_is_said_in_words()
    {
        var result = await Articles(Repository([Run()]), libraryOn: false).ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Contains("not connected", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_with_no_title_or_no_https_address_is_refused()
    {
        var untitled = await Articles(Repository([Run()]), Library(PageText(title: " "))).ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);
        Assert.Equal(SocialFailureCodes.InvalidRequest, untitled.ErrorCode);

        var http = await Articles(Repository([Run()]), Library(PageText(url: "http://geekatyourspot.com/blog/a"))).ReadAsync(Tenant, Owner, RunId, PageId, CancellationToken.None);
        Assert.Equal(SocialFailureCodes.InvalidRequest, http.ErrorCode);
    }
}
