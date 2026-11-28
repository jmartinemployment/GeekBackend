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
    // A URL is kept immediately, but no crawler contract is invented. Extraction starts only when
    // the documented crawler integration is available.
    public const string PendingExtraction = "pending_extraction";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>
/// A source is a public https address. When the article's title and text are given with it, the source is ready at once;
/// without text it waits for extraction.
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
    public const int MaxTextCharacters = 30000;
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
