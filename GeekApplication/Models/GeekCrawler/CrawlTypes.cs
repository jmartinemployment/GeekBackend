namespace GeekApplication.Models.GeekCrawler;

/// <summary>Why a crawl was started — stored as lowercase kebab-case in the database.</summary>
public static class CrawlTypes
{
    /// <summary>
    /// Partner competitors: rivals of the tools the operator partners with (Jeff, 2026-10-14). Not
    /// rivals of the operator's own business; those are <see cref="ConsultancyCompetitors"/>.
    /// </summary>
    public const string Competitors = "competitors";
    public const string Partner = "partner";
    /// <summary>Geography — local SEO pages. NOT the operator's own site; that is <see cref="ProjectSite"/>.</summary>
    public const string Local = "local";
    /// <summary>The operator's own site — source of the site hierarchy that grounds generation.</summary>
    public const string ProjectSite = "project-site";

    /// <summary>
    /// A rival IT consultancy (Jeff, 2026-10-14). The ones that belong in this list are in three South
    /// Florida counties, Palm Beach (West Palm Beach), Broward and Miami-Dade; no code checks where a
    /// site is. Crawled exactly like <see cref="Partner"/>.
    ///
    /// Not <see cref="Competitors"/>, which is the partners' rivals a Content Creator project
    /// researches. Content Creator resolves runs by an exact type, so a crawl of this type is never
    /// read as a project's competitor evidence.
    /// </summary>
    public const string ConsultancyCompetitors = "consultancy-competitors";

    /// <summary>
    /// A Geek-Receptionist client's own website (Jeff, 2026-11-21): the pages that client's receptionist answers callers from. It is never
    /// partner or competitor evidence and never the operator's own site (<see cref="ProjectSite"/>), and Content Creator resolves runs by
    /// an exact type, so it is never read as either. GeekAPI cannot start a crawl of this type: crawls are started on the crawler, not here.
    /// </summary>
    public const string Receptionist = "receptionist";

    /// <summary>
    /// A prospect bought from Apollo.io (Jeff, 2026-11-23): a business the operator may sell to. It is a third party's site, crawled exactly
    /// like <see cref="Partner"/>, but it is never partner or competitor evidence and never the operator's own site, and Content Creator
    /// resolves runs by an exact type, so it is never read as any of them. GeekAPI cannot start a crawl of this type: crawls are started on
    /// the crawler, not here.
    /// </summary>
    public const string Prospect = "prospect";

    /// <summary>
    /// One news article's own page, crawled from the URL a news aggregator verified (Geek-News-Aggregator, plan
    /// geek-news-aggregator.md). The crawler fetches the seed and nothing it links to. A news run is created one per article through
    /// the ingest route, which requires its <c>newsBatchId</c> and <c>newsSource</c>, and a second create for the same URL is refused
    /// with 409 naming the run that holds it. Content Creator resolves runs by an exact type, so no existing evidence gate reads a news run.
    /// </summary>
    public const string News = "news";

    private static readonly HashSet<string> Valid = new(StringComparer.Ordinal)
    {
        Competitors,
        Partner,
        Local,
        ProjectSite,
        ConsultancyCompetitors,
        Receptionist,
        Prospect,
        News,
    };

    /// <summary>
    /// The accepted values, for error text. Derived from the set so adding a type cannot leave a
    /// message listing three of four — which it did until 2026-09-17.
    /// </summary>
    public static string ValidListMessage =>
        "crawlType must be one of: " + string.Join(", ", Valid) + ".";

    public static bool IsValid(string? crawlType) =>
        !string.IsNullOrWhiteSpace(crawlType) && Valid.Contains(crawlType.Trim());
}
