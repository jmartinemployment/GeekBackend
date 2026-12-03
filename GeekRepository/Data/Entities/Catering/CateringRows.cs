namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringLocationRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public int? TaxRatePpm { get; set; }
    public int? DailyGuestCap { get; set; }

    /// <summary>Postgres xmin. Not a column in 0111. Every update's WHERE names the xmin the caller read.</summary>
    public uint Version { get; set; }
}

public sealed class CateringDeliveryZoneRow
{
    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public int MinimumSubtotalCents { get; set; }
    public int FeeCents { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringItemRow
{
    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public string PricingMode { get; set; } = "";
    public int? Servings { get; set; }
    public int LeadTimeMinutes { get; set; }
    public int? MinQty { get; set; }
    public int? MaxQty { get; set; }
    public int UnitPriceCents { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Postgres xmin. Not a column in 0103. Every update's WHERE names the xmin the caller read.</summary>
    public uint Version { get; set; }
}
