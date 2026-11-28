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

public sealed class CreateContentSourceCommand
{
    public string Url { get; set; } = string.Empty;
}
