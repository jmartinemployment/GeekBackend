using System.Text.Json;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.GeekCrawler;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The RAG brief agent's tools are bound to the run's project: only its own crawls are searched, only a page a search returned is read
/// or quoted, a quote is confirmed only by the library's verify, a confirmed quote is cited only as code wrote it, and a library that
/// cannot answer fails the step rather than reading as "nothing found".
/// </summary>
public class RagLibraryToolsTests
{
    private static readonly Guid SiteRun = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid PartnerRun = Guid.Parse("11111111-0000-0000-0000-000000000002");

    internal sealed class FakeRag : IGeekCrawlerRagClient
    {
        public List<(Guid RunId, string? CrawlType, string Need)> Queries { get; } = [];
        public List<(Guid RunId, IReadOnlyList<GeekCrawlerRagQuoteCheck> Quotes)> Verified { get; } = [];
        public Func<Guid, GeekCrawlerRagQueryResult?> Answer { get; init; } = run => new GeekCrawlerRagQueryResult
        {
            RunId = run,
            Pages = [new GccQuoteablePage($"https://{run.ToString()[^4..]}.test/a", "Page A", [], ["Daily matching cut the close to 4 days."], PageId: $"p-{run.ToString()[^1..]}")],
        };
        public Func<GeekCrawlerRagQuoteCheck, GeekCrawlerRagQuoteVerdict> Verdict { get; init; } =
            q => new GeekCrawlerRagQuoteVerdict(q.PageId, q.Quote, q.Quote.StartsWith("Daily", StringComparison.Ordinal), q.Quote.StartsWith("Daily", StringComparison.Ordinal) ? null : "not_on_page");
        public GeekCrawlerRagPageText? PageText { get; init; }
        public IReadOnlyList<GeekCrawlerRagHostIndex> Hosts { get; init; } = [];

        public bool IsEnabled => true;
        public Task<GeekCrawlerRagIndexStatus?> EnqueueIndexAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagIndexStatus?>(null);
        public Task<GeekCrawlerRagIndexStatus?> GetIndexStatusAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagIndexStatus?>(null);
        public Task<IReadOnlyList<GeekCrawlerRagHostIndex>> HostsIndexedAsync(IReadOnlyList<string> urls, string crawlType, CancellationToken ct = default) =>
            Task.FromResult(Hosts);
        public Task<GeekCrawlerRagQueryResult?> QueryAsync(
            string need, Guid runId, string? crawlType = null, string? host = null, int topK = 8,
            bool? preferParent = null, bool? preferChild = null, IReadOnlyList<string>? entityNames = null, string? retrievalMode = null,
            IReadOnlyDictionary<string, string>? anchorToolLookup = null, CancellationToken ct = default)
        {
            lock (Queries) Queries.Add((runId, crawlType, need));
            return Task.FromResult(Answer(runId));
        }
        public Task<IReadOnlyList<GeekCrawlerRagQuoteVerdict>> VerifyQuotesAsync(Guid runId, IReadOnlyList<GeekCrawlerRagQuoteCheck> quotes, CancellationToken ct = default)
        {
            lock (Verified) Verified.Add((runId, quotes));
            return Task.FromResult<IReadOnlyList<GeekCrawlerRagQuoteVerdict>>(quotes.Select(Verdict).ToList());
        }
        public Task<GeekCrawlerRagTemplateIndexResult?> IndexTemplatesAsync(IReadOnlyList<GeekCrawlerRagTemplateDto> templates, CancellationToken ct = default) =>
            Task.FromResult<GeekCrawlerRagTemplateIndexResult?>(null);
        public Task<GeekCrawlerRagTemplateQueryResult?> QueryTemplatesAsync(string need, int topK = 5, string? channel = null, IReadOnlyList<string>? entityTags = null, CancellationToken ct = default) =>
            Task.FromResult<GeekCrawlerRagTemplateQueryResult?>(null);
        public Task<GeekCrawlerRagPageText?> GetPageTextAsync(string pageId, CancellationToken ct = default, string? runId = null) => Task.FromResult(PageText);
        public Task<JsonElement?> RunDiagnosticAsync(string endpoint, object? payload = null, CancellationToken ct = default) => Task.FromResult<JsonElement?>(null);
    }

    internal static ProjectCorpora Corpora() => new("Close faster", "https://site.test", [
        new CorpusRun(ProjectCorpora.Site, SiteRun, CrawlTypes.ProjectSite, "https://site.test"),
        new CorpusRun(ProjectCorpora.Partner, PartnerRun, CrawlTypes.Partner, "https://partner.test"),
    ]);

    private static (RagLibraryTools Tools, CitationLedger Ledger, FakeRag Rag) Tools(FakeRag? rag = null)
    {
        rag ??= new FakeRag();
        var ledger = new CitationLedger();
        return (new RagLibraryTools(rag, Corpora(), ledger), ledger, rag);
    }

    [Fact]
    public async Task A_search_reaches_only_the_named_corpus_of_this_project()
    {
        var (tools, ledger, rag) = Tools();

        var answer = JsonDocument.Parse(await tools.SearchPassagesAsync("closing faster", ProjectCorpora.Partner, default)).RootElement;

        var query = Assert.Single(rag.Queries);
        Assert.Equal((PartnerRun, CrawlTypes.Partner), (query.RunId, query.CrawlType));
        Assert.Equal("p-2", answer.GetProperty("pages")[0].GetProperty("pageId").GetString());
        Assert.NotNull(ledger.Page("p-2"));
    }

    [Theory]
    [InlineData("everything")]
    [InlineData("competitor")]
    public async Task A_corpus_the_project_does_not_have_is_refused(string corpus) =>
        await Assert.ThrowsAsync<ToolRefusedException>(() => Tools().Tools.SearchPassagesAsync("x", corpus, default));

    [Fact]
    public async Task A_library_that_cannot_answer_fails_the_step_rather_than_finding_nothing()
    {
        var failing = new FakeRag { Answer = run => new GeekCrawlerRagQueryResult { RunId = run, Pages = [], Failed = true, Error = "timeout" } };

        var fault = await Assert.ThrowsAsync<InvalidOperationException>(() => Tools(failing).Tools.SearchPassagesAsync("x", ProjectCorpora.Site, default));

        Assert.Contains("timeout", fault.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Tools(new FakeRag { Answer = _ => null }).Tools.SearchPassagesAsync("x", ProjectCorpora.Site, default));
    }

    [Fact]
    public async Task Only_a_page_a_search_returned_is_read_and_a_page_the_library_cannot_read_fails_the_step()
    {
        var (tools, _, _) = Tools();
        await Assert.ThrowsAsync<ToolRefusedException>(() => tools.ReadPageAsync("p-1", default));

        await tools.SearchPassagesAsync("x", ProjectCorpora.Site, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.ReadPageAsync("p-1", default));

        var reading = Tools(new FakeRag { PageText = new GeekCrawlerRagPageText { PageId = "p-1", RunId = SiteRun.ToString(), Url = "https://0001.test/a", Text = "Whole page." } });
        await reading.Tools.SearchPassagesAsync("x", ProjectCorpora.Site, default);
        var page = JsonDocument.Parse(await reading.Tools.ReadPageAsync("p-1", default)).RootElement;
        Assert.Equal("Whole page.", page.GetProperty("text").GetString());
    }

    [Fact]
    public async Task A_quote_found_by_the_library_gets_a_citation_id_and_one_it_did_not_find_gets_none()
    {
        var (tools, ledger, rag) = Tools();
        await tools.SearchPassagesAsync("x", ProjectCorpora.Site, default);

        var answer = JsonDocument.Parse(await tools.VerifyQuotesAsync(
            [new QuoteToVerify("p-1", "Daily matching cut the close to 4 days."), new QuoteToVerify("p-1", "Invented words.")], default)).RootElement;

        var results = answer.GetProperty("results");
        Assert.Equal("c1", results[0].GetProperty("citationId").GetString());
        Assert.Equal(JsonValueKind.Null, results[1].GetProperty("citationId").ValueKind);
        Assert.Equal("not_on_page", results[1].GetProperty("reason").GetString());
        Assert.Equal(SiteRun, Assert.Single(rag.Verified).RunId);
        var cited = ledger.Citation("c1")!;
        Assert.Equal(("p-1", "Daily matching cut the close to 4 days.", SiteRun.ToString()), (cited.PageId, cited.Quote, cited.RunId));
    }

    [Fact]
    public async Task A_quote_from_a_page_no_search_returned_is_refused_before_the_library_is_asked()
    {
        var (tools, _, rag) = Tools();

        await Assert.ThrowsAsync<ToolRefusedException>(() => tools.VerifyQuotesAsync([new QuoteToVerify("p-9", "Daily words.")], default));

        Assert.Empty(rag.Verified);
    }

    [Fact]
    public async Task Verdicts_answered_out_of_order_fail_the_step()
    {
        var (tools, _, _) = Tools(new FakeRag { Verdict = q => new GeekCrawlerRagQuoteVerdict("p-other", q.Quote, true, null) });
        await tools.SearchPassagesAsync("x", ProjectCorpora.Site, default);

        await Assert.ThrowsAsync<InvalidOperationException>(() => tools.VerifyQuotesAsync([new QuoteToVerify("p-1", "Daily words.")], default));
    }

    [Fact]
    public void A_brief_cites_only_what_the_library_confirmed_once_each()
    {
        var ledger = new CitationLedger();
        var page = new LedgerPage("p-1", SiteRun, ProjectCorpora.Site, "https://site.test/a", "A");
        var id = ledger.Confirm(page, "Daily matching cut the close to 4 days.");
        Assert.Equal(id, ledger.Confirm(page, "Daily matching cut the close to 4 days."));

        var brief = RepurposeOrchestrator.Cited(new BriefDraft("A", "B", ["k"], [id], []), ledger, "rag_brief_agent");
        Assert.Equal("Daily matching cut the close to 4 days.", Assert.Single(brief.Citations).Quote);

        Assert.Throws<RepurposeStepException>(() => RepurposeOrchestrator.Cited(new BriefDraft("A", "B", ["k"], ["c9"], []), ledger, "rag_brief_agent"));
        Assert.Throws<RepurposeStepException>(() => RepurposeOrchestrator.Cited(new BriefDraft("A", "B", ["k"], [id, id], []), ledger, "rag_brief_agent"));
    }

    private sealed class Projects(GccProjectDto? project) : IGccOwnProjectRepository
    {
        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default) => Task.FromResult(project);
    }

    [Fact]
    public async Task A_project_with_no_crawl_of_its_site_or_a_dropped_partner_crawl_stops_the_run()
    {
        var owner = new GccViewer(Guid.NewGuid(), null);
        await Assert.ThrowsAsync<RepurposeStepException>(() => ProjectCorpora.LoadAsync(new Projects(null), new FakeRag(), owner, Guid.NewGuid(), default));

        var project = ProjectFixture(siteRun: null, partners: []);
        var noSite = await Assert.ThrowsAsync<RepurposeStepException>(() => ProjectCorpora.LoadAsync(new Projects(project), new FakeRag(), owner, project.Id, default));
        Assert.Contains("no crawl of its site", noSite.Message, StringComparison.Ordinal);

        var withPartner = ProjectFixture(SiteRun, ["https://partner.test"]);
        await Assert.ThrowsAsync<RepurposeStepException>(() => ProjectCorpora.LoadAsync(new Projects(withPartner), new FakeRag(), owner, withPartner.Id, default));

        var indexed = new FakeRag { Hosts = [new GeekCrawlerRagHostIndex("https://partner.test", "partner.test", true, PartnerRun.ToString(), CrawlTypes.Partner)] };
        var corpora = await ProjectCorpora.LoadAsync(new Projects(withPartner), indexed, owner, withPartner.Id, default);
        Assert.Equal([(ProjectCorpora.Site, SiteRun), (ProjectCorpora.Partner, PartnerRun)], corpora.Runs.Select(r => (r.Corpus, r.RunId)));
    }

    private static GccProjectDto ProjectFixture(Guid? siteRun, IReadOnlyList<string> partners) => new(
        Guid.NewGuid(), Guid.NewGuid(), "Close faster", null, null, "active", "https://site.test", siteRun, null, partners, [],
        new DateOnly(2026, 12, 1), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow);
}
