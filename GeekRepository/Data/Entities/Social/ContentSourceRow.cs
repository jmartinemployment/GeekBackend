namespace GeekRepository.Data.Entities.Social;

public sealed class ContentSourceRow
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
