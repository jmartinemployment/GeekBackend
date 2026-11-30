namespace GeekApplication.Models.Social;

/// <summary>A tenant-owned long-form item that can later ground written posts and video work.</summary>
public sealed class ContentSource
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string CanonicalUrl { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? ExtractedText { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RetrievedAt { get; set; }
}

public static class ContentSourceKinds
{
    public const string Url = "url";
}

public static class ContentSourceStatuses
{
    // A source added by hand without its text. Nothing extracts it; the business's own articles come from its crawl.
    public const string PendingExtraction = "pending_extraction";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>
/// A source is a public https address. When the article's title and text are given with it, the source is ready at once;
/// without text it stays pending.
/// </summary>
public sealed class CreateContentSourceCommand
{
    public string Url { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Text { get; set; }
}

public static class ContentSourceLimits
{
    public const int MaxTitleCharacters = 300;

    /// <summary>The longest text a source keeps. A longer text is refused, never cut, so the writer never works from half an article.</summary>
    public const int MaxTextCharacters = 100_000;
}

/// <summary>The articles on a business's own site, one entry per site it has crawled.</summary>
public sealed class OwnSiteArticleList
{
    public List<OwnSite> Sites { get; set; } = new();
}

/// <summary>One site's newest finished crawl and the articles in it.</summary>
public sealed class OwnSite
{
    public Guid RunId { get; set; }
    public string Site { get; set; } = string.Empty;
    public DateTime CrawledAt { get; set; }
    public int PagesCrawled { get; set; }
    public List<OwnSiteArticle> Articles { get; set; } = new();
}

public sealed class OwnSiteArticle
{
    public Guid PageId { get; set; }
    public string Url { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;

    /// <summary>The part of the site it is in, as its address says: blog or use-cases.</summary>
    public string Section { get; set; } = string.Empty;
}

/// <summary>Which article to write short posts from, and how many.</summary>
public sealed class ArticleShortPostRequest
{
    public Guid RunId { get; set; }
    public Guid PageId { get; set; }
    public int Count { get; set; } = ShortPostLimits.DefaultCount;
}

/// <summary>How many short posts to write from one source.</summary>
public sealed class ShortPostRequest
{
    public int Count { get; set; } = ShortPostLimits.DefaultCount;
}

public static class ShortPostLimits
{
    public const int MinCount = 1;
    public const int MaxCount = 5;
    public const int DefaultCount = 3;
    public const int HookMaxCharacters = 140;
}

/// <summary>One short post proposed from a source: a hook, the body that follows it, and the whole text as it would be posted.</summary>
public sealed class ShortPostProposal
{
    public string Hook { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
}

/// <summary>The proposals for one source, each to be linked back to <see cref="LinkUrl"/>. Nothing here is stored or sent.</summary>
public sealed class ShortPostSet
{
    public Guid SourceId { get; set; }
    public string SourceTitle { get; set; } = string.Empty;
    public string LinkUrl { get; set; } = string.Empty;
    public List<ShortPostProposal> Posts { get; set; } = new();
}
