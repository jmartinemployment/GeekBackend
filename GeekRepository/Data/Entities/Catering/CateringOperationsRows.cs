using GeekRepository.Infrastructure.Catering;

namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringHaccpTempLogRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid FulfillmentId { get; set; }
    public string Stage { get; set; } = string.Empty;
    public string ItemLabel { get; set; } = string.Empty;
    public decimal TempF { get; set; }
    public decimal? TargetMinF { get; set; }
    public decimal? TargetMaxF { get; set; }
    public bool IsInRange { get; set; }
    public string? CorrectiveAction { get; set; }
    public string? RecordedBy { get; set; }
    public DateTime RecordedAt { get; set; }
}

public sealed class CateringReminderRuleRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public bool Enabled { get; set; }
    public int HeadcountHoursBefore { get; set; } = 72;
    public int DepositDaysBefore { get; set; } = 7;
    public int EventEveHoursBefore { get; set; } = 24;
    public int PostEventHoursAfter { get; set; } = 24;
    public DateTime UpdatedAt { get; set; }
}
