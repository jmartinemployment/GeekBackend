namespace GeekApplication.Models.Social;

/// <summary>Tenant-owned grounding for Prize, Problem, News and Idea work.</summary>
public sealed class ContentProfile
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

public static class ContentProfileLimits
{
    /// <summary>The longest any one profile field may be. A longer one is refused, never cut.</summary>
    public const int MaxFieldCharacters = 4000;

    public const int MaxCtaLabelCharacters = 120;
    public const int MaxCtaPurposeCharacters = 500;
    public const int MaxCtaUrlCharacters = 2048;
}

public sealed class SaveContentProfileCommand
{
    public string TargetAudiences { get; set; } = string.Empty;
    public string DesiredOutcomes { get; set; } = string.Empty;
    public string RecurringObstacles { get; set; } = string.Empty;
    public string Offers { get; set; } = string.Empty;
    public string Evidence { get; set; } = string.Empty;
    public string PreferredVoice { get; set; } = string.Empty;
}

public sealed class ContentCallToAction
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Label { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string TargetUrl { get; set; } = string.Empty;
    public bool IsActive { get; set; }
}

public sealed class CreateContentCallToActionCommand
{
    public string Label { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string TargetUrl { get; set; } = string.Empty;
}
