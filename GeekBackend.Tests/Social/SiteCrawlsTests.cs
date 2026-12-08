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
/// newest finished crawl of the site's address, whatever started it, not only the one the project was made with.
/// </summary>
public class SiteCrawlsTests
{
    private static readonly Guid Jeff = Guid.Parse("6f1c1a52-6b7a-4d43-9a9a-2a3e8f9c0b11");
    private static readonly Guid OldOwner = Guid.Parse("0b3e7f52-1d2c-4e5f-8a9b-0c1d2e3f4a5b");
    private static readonly DateTimeOffset Made = new(2026, 8, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>GeekRepository's crawl store: each run by id, and a person's runs, newest first, of any type when none is asked.</summary>
    private sealed class CrawlStore(params GeekCrawlerRunDto[] runs) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            object? answer = path.EndsWith("/runs/for-user", StringComparison.Ordinal)
                ? runs.Where(r => r.OwnerUserId == query["ownerUserId"] && (query["crawlType"] is not { } type || r.CrawlType == type))
                    .OrderByDescending(r => r.CreatedAtUtc).ToList()
                : runs.FirstOrDefault(r => path.EndsWith($"/runs/{r.Id}", StringComparison.Ordinal));
            return Task.FromResult(answer is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") });
        }
    }

    private static GeekCrawlerRunDto Run(
        DateTimeOffset made, string[]? seeds = null, string type = CrawlTypes.ProjectSite, Guid? owner = null, string status = "complete", bool ready = true) =>
        new(Guid.NewGuid(), (owner ?? Jeff).ToString("D"), type, status, JsonSerializer.Serialize(seeds ?? ["https://geekatyourspot.com/"]), "seed-key",
            null, null, made, made, made.AddHours(1), ContentReadyAt: ready ? made.AddHours(2) : null);

    private static SiteCrawls Over(CrawlStore store) =>
        new(new HttpGeekCrawlerRepository(new HttpClient(store) { BaseAddress = new Uri("https://repository.test/") }, NullLogger<HttpGeekCrawlerRepository>.Instance));

    [Fact]
    public async Task The_newest_finished_crawl_of_the_sites_address_is_read_whatever_started_it()
    {
        var projects = Run(Made);
        // This morning's crawl from Geek-Crawler, filed as a partner crawl and started from a page of the site with www.
        var thisMorning = Run(Made.AddDays(129), ["https://www.geekatyourspot.com/tools/"], CrawlTypes.Partner);
        var store = new CrawlStore(projects, Run(Made.AddDays(60)), thisMorning);

        Assert.Equal(new SiteCrawl(thisMorning.Id, thisMorning.CreatedAtUtc), await Over(store).NewestAsync(projects.Id, Jeff, default));
    }

    [Fact]
    public async Task A_crawl_of_another_site_or_of_several_sites_or_not_finished_is_passed_over()
    {
        var projects = Run(Made);
        var store = new CrawlStore(
            projects,
            Run(Made.AddDays(10), ["https://cometly.com/"], CrawlTypes.Partner),
            Run(Made.AddDays(20), ["https://geekatyourspot.com/", "https://cometly.com/"], CrawlTypes.Competitors),
            Run(Made.AddDays(30), status: "running"),
            Run(Made.AddDays(40), ready: false));

        Assert.Equal(new SiteCrawl(projects.Id, projects.CreatedAtUtc), await Over(store).NewestAsync(projects.Id, Jeff, default));
    }

    [Fact]
    public async Task A_project_whose_crawl_another_account_ran_reads_the_viewers_own_newer_crawl_of_the_site()
    {
        var projects = Run(Made, owner: OldOwner);
        var mine = Run(Made.AddDays(129), owner: Jeff);
        var store = new CrawlStore(projects, mine, Run(Made.AddDays(130), ["https://elsewhere.example/"], owner: Jeff));

        Assert.Equal(new SiteCrawl(mine.Id, mine.CreatedAtUtc), await Over(store).NewestAsync(projects.Id, Jeff, default));
    }

    [Fact]
    public async Task A_crawl_the_store_does_not_have_is_answered_as_the_projects_own_with_no_date()
    {
        var gone = Guid.NewGuid();
        Assert.Equal(new SiteCrawl(gone, null), await Over(new CrawlStore()).NewestAsync(gone, Jeff, default));
    }

    [Theory]
    [InlineData("[\"https://www.geekatyourspot.com/\",\"https://geekatyourspot.com/tools\"]", "geekatyourspot.com")]
    [InlineData("[\"not an address\"]", "")]
    [InlineData("{}", "")]
    [InlineData(null, "")]
    public void A_crawls_hosts_are_read_from_its_seeds_without_www(string? seeds, string hosts) =>
        Assert.Equal(hosts, string.Join(",", SiteCrawls.HostsOf(seeds).Order()));
}
