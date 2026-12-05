using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.GeekCrawler;
using Microsoft.SemanticKernel;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Tools;

/// <summary>One indexed crawl of a project: which corpus it is, its run, and the address the workspace entered for it.</summary>
public sealed record CorpusRun(string Corpus, Guid RunId, string CrawlType, string Name);

/// <summary>
/// A Content Creator project's indexed crawls, found by code at the start of a run, so the RAG tools can search nothing else: the
/// project's own site, and each partner and competitor it declares. Found by <see cref="GccIndexedRuns"/>, the rule Content Creator's
/// writer uses, so both refuse the same dropped crawl the same way. <paramref name="BriefJson"/> is the project's Content Creator brief
/// as it read in the same project read, which the run keeps for every later phase.
/// </summary>
public sealed record ProjectCorpora(string ProjectName, string? SiteUrl, IReadOnlyList<CorpusRun> Runs, string? BriefJson = null)
{
    public const string Site = "site";
    public const string Partner = "partner";
    public const string Competitor = "competitor";

    public static readonly IReadOnlyList<string> All = [Site, Partner, Competitor];

    public IReadOnlyList<CorpusRun> Of(string corpus) => Runs.Where(r => r.Corpus == corpus).ToList();

    /// <summary>The project's corpora, or a <see cref="RepurposeStepException"/> naming why the run cannot stand on them.</summary>
    public static async Task<ProjectCorpora> LoadAsync(
        IGccOwnProjectRepository projects, IGeekCrawlerRagClient rag, GccViewer owner, Guid projectId, CancellationToken ct)
    {
        var project = await projects.GetAsync(projectId, owner, ct).ConfigureAwait(false)
            ?? throw new RepurposeStepException("The project this run was started from is no longer one of yours.");
        if (project.ProjectSiteRunId is not { } siteRun || siteRun == Guid.Empty)
            throw new RepurposeStepException($"Project '{project.Name}' has no crawl of its site. Crawl and index the site, then start the run again.");

        var runs = new List<CorpusRun> { new(Site, siteRun, CrawlTypes.ProjectSite, string.IsNullOrWhiteSpace(project.SiteUrl) ? project.Name : project.SiteUrl) };
        foreach (var (corpus, crawlType, urls) in new[] { (Partner, CrawlTypes.Partner, project.PartnerUrls), (Competitor, CrawlTypes.Competitors, project.CompetitorUrls) })
        {
            if (urls.Count == 0) continue;
            var (answered, refusal) = await GccIndexedRuns.CheckAsync(rag, project.Name, urls, crawlType, ct).ConfigureAwait(false);
            if (refusal is not null) throw new RepurposeStepException(refusal);
            runs.AddRange(answered.GroupBy(host => Guid.Parse(host.RunId!))
                .Select(group => new CorpusRun(corpus, group.Key, crawlType, string.Join(", ", group.Select(host => host.Url)))));
        }

        return new ProjectCorpora(project.Name, project.SiteUrl, runs, project.BriefJson);
    }
}

/// <summary>A page a search returned, which may then be read and quoted.</summary>
public sealed record LedgerPage(string PageId, Guid RunId, string Corpus, string Url, string Title);

/// <summary>
/// What one run's RAG searches found and the library confirmed: the pages a search returned (the only ones that may be read or
/// quoted) and each quote <c>/v1/verify</c> found, under an id code gives it. A brief cites by that id, and code writes the citation
/// from here, so a model can neither invent a citation nor change the words of one. Shared by tools that run side by side.
/// </summary>
public sealed class CitationLedger
{
    private readonly object _gate = new();
    private readonly Dictionary<string, LedgerPage> _pages = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BriefCitation> _citations = new(StringComparer.Ordinal);
    private readonly Dictionary<(string PageId, string Quote), string> _idOf = new();

    public void AddPage(LedgerPage page)
    {
        lock (_gate) _pages.TryAdd(page.PageId, page);
    }

    public LedgerPage? Page(string pageId)
    {
        lock (_gate) return _pages.GetValueOrDefault(pageId);
    }

    /// <summary>The id of a quote the library found on its page; the same quote on the same page keeps its id.</summary>
    public string Confirm(LedgerPage page, string quote)
    {
        lock (_gate)
        {
            if (_idOf.TryGetValue((page.PageId, quote), out var id)) return id;
            id = $"c{_citations.Count + 1}";
            _citations[id] = new BriefCitation(id, page.RunId.ToString(), page.PageId, page.Url, quote);
            _idOf[(page.PageId, quote)] = id;
            return id;
        }
    }

    public BriefCitation? Citation(string id)
    {
        lock (_gate) return _citations.GetValueOrDefault(id);
    }

    public IReadOnlyCollection<string> CitationIds
    {
        get { lock (_gate) return _citations.Keys.ToList(); }
    }
}

/// <summary>A quote to check, as the model names it.</summary>
/// <remarks>Named for JSON explicitly: the kernel binds an object argument by exact name, and the model writes camelCase.</remarks>
public sealed record QuoteToVerify(
    [property: JsonPropertyName("pageId"), Description("The pageId the quote is from, as a search returned it.")] string PageId,
    [property: JsonPropertyName("quote"), Description("The quote, word for word as it appears on the page.")] string Quote);

/// <summary>
/// The RAG brief agent's tools: search this project's indexed crawls, read a page a search returned, and have the library confirm
/// quotes. Nothing outside the project's runs can be searched, nothing a search did not return can be read or quoted, and a quote is
/// confirmed only by the library's <c>/v1/verify</c>. A library that cannot answer fails the step; it is never read as "nothing found".
/// </summary>
public sealed class RagLibraryTools(IGeekCrawlerRagClient rag, ProjectCorpora corpora, CitationLedger ledger)
{
    public const string PluginName = "rag";
    public const int PassagesPerSearch = 6;
    public const int MaxPageCharacters = 20_000;
    public const int MaxQuotesPerCall = 20;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [KernelFunction("search_passages")]
    [Description("Searches one of this project's corpora for passages that answer a need. corpus is 'site' (the project's own site), 'partner' (the partner tools it declares) or 'competitor'. Returns pages with their pageId, address, title and passages.")]
    public async Task<string> SearchPassagesAsync(
        [Description("What the passages should say, in plain words.")] string need,
        [Description("site, partner or competitor.")] string corpus,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(need)) throw new ToolRefusedException("Say what the passages should be about.");
        if (!ProjectCorpora.All.Contains(corpus)) throw new ToolRefusedException($"The corpus is one of {string.Join(", ", ProjectCorpora.All)}.");
        var runs = corpora.Of(corpus);
        if (runs.Count == 0) throw new ToolRefusedException($"Project '{corpora.ProjectName}' declares no {corpus} sites.");

        var found = new List<object>();
        var warnings = new List<string>();
        foreach (var run in runs)
        {
            var answer = await rag.QueryAsync(new GeekCrawlerRagQuery(need.Trim(), run.RunId, run.CrawlType, TopK: PassagesPerSearch), ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The RAG library is not configured (GEEK_CRAWLER_RAG_URL), so the project cannot be searched.");
            if (answer.Failed)
                throw new InvalidOperationException($"The RAG library could not search {run.Name}: {answer.Error ?? "no reason given"}.");
            if (answer.Warning is { Length: > 0 } warning) warnings.Add($"{run.Name}: {warning}");

            foreach (var page in answer.Pages)
            {
                if (string.IsNullOrWhiteSpace(page.PageId)) continue;
                ledger.AddPage(new LedgerPage(page.PageId, run.RunId, corpus, page.Url, page.Title));
                found.Add(new { pageId = page.PageId, site = run.Name, url = page.Url, title = page.Title, section = page.SectionTitle, passages = page.Paragraphs });
            }
        }

        return JsonSerializer.Serialize(new { corpus, pages = found, warnings }, Json);
    }

    [KernelFunction("read_page")]
    [Description("Reads the whole text of a page a search returned, so a quote can be cut from it word for word.")]
    public async Task<string> ReadPageAsync([Description("The pageId a search returned.")] string pageId, CancellationToken ct)
    {
        var page = ledger.Page(pageId) ?? throw new ToolRefusedException("Only a page a search returned can be read. Search first.");
        var text = await rag.GetPageTextAsync(page.PageId, ct, page.RunId.ToString()).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"The RAG library could not read {page.Url}, which its own search returned.");
        var truncated = text.Text.Length > MaxPageCharacters;
        return JsonSerializer.Serialize(new
        {
            pageId = page.PageId,
            url = page.Url,
            title = text.Title ?? page.Title,
            text = truncated ? text.Text[..MaxPageCharacters] : text.Text,
            truncated,
            characters = text.Text.Length,
        }, Json);
    }

    [KernelFunction("verify_quotes")]
    [Description("Has the RAG library confirm each quote is on its page, word for word. Each quote it finds gets a citationId; only a citationId may be cited in the brief.")]
    public async Task<string> VerifyQuotesAsync([Description("The quotes, each with the pageId it is from.")] List<QuoteToVerify> quotes, CancellationToken ct)
    {
        if (quotes is null || quotes.Count == 0) throw new ToolRefusedException("Send at least one quote.");
        if (quotes.Count > MaxQuotesPerCall) throw new ToolRefusedException($"Send at most {MaxQuotesPerCall} quotes at a time.");
        var asked = quotes.Select(q => (Page: ledger.Page(q.PageId ?? ""), Quote: (q.Quote ?? "").Trim())).ToList();
        if (asked.Any(a => a.Page is null))
            throw new ToolRefusedException("Every quote must be from a page a search returned.");
        if (asked.Any(a => a.Quote.Length == 0)) throw new ToolRefusedException("A quote cannot be empty.");

        var verdicts = new List<object>();
        foreach (var run in asked.GroupBy(a => a.Page!.RunId))
        {
            var items = run.ToList();
            var answers = await rag.VerifyQuotesAsync(run.Key, items.Select(a => new GeekCrawlerRagQuoteCheck(a.Page!.PageId, a.Quote)).ToList(), ct)
                .ConfigureAwait(false);
            for (var i = 0; i < items.Count; i++)
            {
                var (page, quote) = items[i];
                var verdict = answers[i];
                if (!string.Equals(verdict.PageId, page!.PageId, StringComparison.Ordinal))
                    throw new InvalidOperationException("The RAG library answered the quotes out of order, so no verdict can be matched to its quote.");
                verdicts.Add(verdict.Found
                    ? new { pageId = page!.PageId, quote, found = true, citationId = ledger.Confirm(page, quote), reason = (string?)null }
                    : new { pageId = page!.PageId, quote, found = false, citationId = (string?)null, reason = verdict.Reason });
            }
        }

        return JsonSerializer.Serialize(new { results = verdicts }, Json);
    }
}
