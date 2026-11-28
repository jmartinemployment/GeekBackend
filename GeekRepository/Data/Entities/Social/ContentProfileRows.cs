namespace GeekRepository.Data.Entities.Social;

public sealed class ContentProfileRow
{
    public Guid TenantId { get; set; }
    public string TargetAudiences { get; set; } = string.Empty;
    public string DesiredOutcomes { get; set; } = string.Empty;
    public string RecurringObstacles { get; set; } = string.Empty;
    public string Offers { get; set; } = string.Empty;
    public string Evidence { get; set; } = string.Empty;
    public string PreferredVoice { get; set; } = string.Empty;
    public DateTime UpdatedAt { get; set; }
}

public sealed class ContentCallToActionRow
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Label { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string TargetUrl { get; set; } = string.Empty;
    public bool IsActive { get; set; }
}
