using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Social;
using GeekBackend.Tests.ContentCreator;

namespace GeekBackend.Tests.Social;

/// <summary>
/// The pages of the person's site to start a batch from (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2c): listed from the newest
/// finished crawl of the project's site, and read with their text from the RAG Library.
/// </summary>
public class SitePagesTests
{
    internal static readonly Guid Jeff = Guid.Parse("6f1c1a52-6b7a-4d43-9a9a-2a3e8f9c0b11");
    internal static readonly Guid Project = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000c0de");
    internal static readonly Guid ProjectCrawl = Guid.Parse("8660afde-6d80-4e4e-bf68-ac6696967051");
    internal static readonly Guid ThisMorning = Guid.Parse("ac26b01a-df10-48b6-901e-1a10d28ff8ec");
    internal static readonly Guid AdSpend = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000a1");
    private static readonly DateTimeOffset Crawled = new(2026, 12, 8, 8, 40, 0, TimeSpan.Zero);

    /// <summary>The person's project, whose site was first crawled in <see cref="ProjectCrawl"/>.</summary>
    internal sealed class OneProject(Guid user, Guid project) : IGccOwnProjectRepository
    {
        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<GccOwnProjectDto>>([]);

        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default) =>
            Task.FromResult(projectId == project && viewer.UserId == user
                ? new GccProjectDto(project, Guid.NewGuid(), "Geek", null, null, "active", "https://geekatyourspot.com", ProjectCrawl, null,
                    [], [], DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow)
                : null);
    }

    /// <summary>The newest crawl of the site is this morning's.</summary>
    internal sealed class NewestIsThisMorning : ISiteCrawls
    {
        public Task<SiteCrawl> NewestAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct) =>
            Task.FromResult(projectRunId == ProjectCrawl ? new SiteCrawl(ThisMorning, Crawled) : new SiteCrawl(projectRunId, null));
    }

    private static GeekCrawlerPageDto Page(string url, string? title, int status = 200, string? failure = null, Guid? id = null, string? blocks = null) =>
        new(id ?? Guid.NewGuid(), ThisMorning, "https://geekatyourspot.com", url, url, status, true, null, failure, Crawled, title,
            Blocks: blocks is null ? null : System.Text.Json.JsonDocument.Parse(blocks).RootElement.Clone());

    internal static GccCompetitorAnalysisResolverTests.FakeRag Library(string text = "Ad spend goes where the leads are.") => new(pageText: (pageId, runId) =>
        pageId == AdSpend.ToString("D") && runId == ThisMorning.ToString("D")
            ? new GeekCrawlerRagPageText
            {
                PageId = pageId, RunId = runId, Url = "https://geekatyourspot.com/use-cases/ad-spend-optimization", Title = " Ad Spend Optimization ", Text = text,
            }
            : null);

    internal static SitePages Over(IReadOnlyList<GeekCrawlerPageDto>? pages = null, IGeekCrawlerRagClient? library = null, Guid? user = null, Guid? project = null) =>
        new(new OneProject(user ?? Jeff, project ?? Project), new NewestIsThisMorning(), new GccCompetitorAnalysisResolverTests.FakePages(pages ?? []), library ?? Library());

    private static GccViewer Viewer => GeekAPI.Services.ContentCreator.MultiAgent.RepurposingRagAccess.ViewerOf(Jeff, isOperator: true);

    [Fact]
    public async Task The_sites_pages_are_listed_from_its_newest_crawl_with_their_title_address_and_section()
    {
        var listed = await Over([
            Page("https://geekatyourspot.com/use-cases/ad-spend-optimization", "Ad Spend Optimization", id: AdSpend),
            Page("https://geekatyourspot.com/blog/close-faster/", "Close faster"),
            Page("https://geekatyourspot.com/blog/close-faster", "Close faster"),
            Page("https://geekatyourspot.com/", "Geek @ Your Spot"),
            Page("https://geekatyourspot.com/gone", "Gone", status: 404),
            Page("https://geekatyourspot.com/broken", "Broken", failure: "timeout"),
            Page("http://geekatyourspot.com/plain", "Plain"),
            Page("https://geekatyourspot.com/tools/cometly-review", null),
            Page("https://geekatyourspot.com/use-cases/lead-scoring", null, blocks: """[{"kind":"heading","level":1,"text":"Lead Scoring for Small Teams"}]"""),
        ]).ListAsync(Viewer, Project, default);

        Assert.True(listed.IsSuccess, listed.Error);
        Assert.Equal((ThisMorning, Crawled), (listed.Value!.RunId, listed.Value.CrawledAt));
        // A page with no title of its own is listed by its first heading, or by its address's last part: none is left out for want of one.
        Assert.Equal(
            [("Geek @ Your Spot", "https://geekatyourspot.com/", "home"), ("Close faster", "https://geekatyourspot.com/blog/close-faster/", "blog"),
             ("Cometly review", "https://geekatyourspot.com/tools/cometly-review", "tools"),
             ("Ad Spend Optimization", "https://geekatyourspot.com/use-cases/ad-spend-optimization", "use-cases"),
             ("Lead Scoring for Small Teams", "https://geekatyourspot.com/use-cases/lead-scoring", "use-cases")],
            listed.Value.Pages.Select(p => (p.Title, p.Url, p.Section)).ToList());
    }

    [Fact]
    public async Task A_page_is_read_with_its_text_from_the_newest_crawl_and_a_page_from_an_older_list_or_not_in_it_is_refused()
    {
        var read = await Over().ReadAsync(Viewer, Project, ThisMorning, AdSpend, default);
        Assert.True(read.IsSuccess, read.Error);
        Assert.Equal(new SitePageSource("Ad Spend Optimization", "https://geekatyourspot.com/use-cases/ad-spend-optimization", "Ad spend goes where the leads are."), read.Value);

        var stale = await Over().ReadAsync(Viewer, Project, ProjectCrawl, AdSpend, default);
        Assert.Equal(("Your site was crawled again since its pages were listed. Choose the page again.", SocialFailureCodes.InvalidRequest), (stale.Error, stale.ErrorCode));

        var missing = await Over().ReadAsync(Viewer, Project, ThisMorning, Guid.NewGuid(), default);
        Assert.Equal(SocialFailureCodes.InvalidRequest, missing.ErrorCode);

        var notMine = await Over().ReadAsync(GeekAPI.Services.ContentCreator.MultiAgent.RepurposingRagAccess.ViewerOf(Guid.NewGuid(), isOperator: false), Project, ThisMorning, AdSpend, default);
        Assert.Equal(SocialFailureCodes.NotFound, notMine.ErrorCode);
    }
}
