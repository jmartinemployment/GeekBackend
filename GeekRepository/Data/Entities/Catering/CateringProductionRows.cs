using GeekRepository.Infrastructure.Catering;

namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringStationRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringRecipeRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public Guid CateringItemId { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringPrepItemRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid RecipeId { get; set; }
    public Guid StationId { get; set; }
    public string Name { get; set; } = "";
    public decimal QuantityPerUnit { get; set; }
    public string Unit { get; set; } = "";
    public int SortOrder { get; set; }
}

public sealed class CateringDeliveryProofRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public string ReceivedBy { get; set; } = "";
    public string? Note { get; set; }
    public DateTime DeliveredAt { get; set; }
    public DateTime? VoidedAt { get; set; }
    public string? VoidReason { get; set; }
    /// <summary>The GeekOAuth subject of the person who voided the proof (0155).</summary>
    public string? VoidedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}
