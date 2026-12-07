using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.Social.Content;
using GeekApplication.Models.GeekCrawler;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Which crawl of the person's own site a project's pages are found in (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2b): the
/// newest finished crawl of the same site, not only the one the project was made with.
/// </summary>
public class SiteCrawlsTests
{
    private const string Owner = "6f1c1a52-6b7a-4d43-9a9a-2a3e8f9c0b11";
    private static readonly DateTimeOffset Made = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>GeekRepository's crawl store: each run by id, and the newest complete run of each slot.</summary>
    private sealed class CrawlStore(params GeekCrawlerRunDto[] runs) : HttpMessageHandler
    {
        public List<string> Asked { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            Asked.Add(request.RequestUri.PathAndQuery);
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            GeekCrawlerRunDto? answer = path.EndsWith("/for-slot", StringComparison.Ordinal)
                ? runs.Where(r => r.OwnerUserId == query["ownerUserId"] && r.CrawlType == query["crawlType"] && r.SeedKey == query["seedKey"]
                                  && (query["publishedOnly"] != "true" || r.Status == "complete"))
                    .OrderByDescending(r => r.CreatedAtUtc).FirstOrDefault()
                : runs.FirstOrDefault(r => path.EndsWith($"/runs/{r.Id}", StringComparison.Ordinal));
            return Task.FromResult(answer is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") });
        }
    }

    private static GeekCrawlerRunDto Run(DateTimeOffset made, string status = "complete", bool ready = true, string seedKey = "geekatyourspot.com", string type = CrawlTypes.ProjectSite) =>
        new(Guid.NewGuid(), Owner, type, status, $"[\"https://{seedKey}/\"]", seedKey, null, null, made, made, made.AddHours(1),
            ContentReadyAt: ready ? made.AddHours(2) : null);

    private static SiteCrawls Over(CrawlStore store) =>
        new(new HttpGeekCrawlerRepository(new HttpClient(store) { BaseAddress = new Uri("https://repository.test/") }, NullLogger<HttpGeekCrawlerRepository>.Instance));

    [Fact]
    public async Task A_projects_pages_are_looked_for_in_the_newest_finished_crawl_of_the_same_site()
    {
        var projects = Run(Made);
        var newer = Run(Made.AddDays(120));
        var store = new CrawlStore(projects, newer, Run(Made.AddDays(130), seedKey: "partner.example"), Run(Made.AddDays(140), type: CrawlTypes.Partner));

        Assert.Equal(new SiteCrawl(newer.Id, newer.CreatedAtUtc), await Over(store).NewestAsync(projects.Id, default));
    }

    [Theory]
    [InlineData("running", true)]
    [InlineData("complete", false)]
    public async Task A_newer_crawl_still_running_or_whose_content_is_not_ready_is_passed_over_for_the_projects_own(string status, bool ready)
    {
        var projects = Run(Made);
        var store = new CrawlStore(projects, Run(Made.AddDays(120), status, ready));

        Assert.Equal(new SiteCrawl(projects.Id, projects.CreatedAtUtc), await Over(store).NewestAsync(projects.Id, default));
    }

    [Fact]
    public async Task A_crawl_that_is_not_of_the_operators_own_site_is_read_as_it_is()
    {
        var partner = Run(Made, type: CrawlTypes.Partner);
        var store = new CrawlStore(partner, Run(Made.AddDays(120), type: CrawlTypes.Partner));

        Assert.Equal(new SiteCrawl(partner.Id, partner.CreatedAtUtc), await Over(store).NewestAsync(partner.Id, default));
        Assert.DoesNotContain(store.Asked, asked => asked.Contains("for-slot", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_crawl_the_store_does_not_have_is_answered_as_the_projects_own_with_no_date()
    {
        var gone = Guid.NewGuid();
        Assert.Equal(new SiteCrawl(gone, null), await Over(new CrawlStore()).NewestAsync(gone, default));
    }
}
