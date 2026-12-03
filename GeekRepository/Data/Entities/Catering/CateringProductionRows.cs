namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringStationRow
{
    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringRecipeRow
{
    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public Guid CateringItemId { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringPrepItemRow
{
    public Guid Id { get; set; }
    public Guid RecipeId { get; set; }
    public Guid StationId { get; set; }
    public string Name { get; set; } = "";
    public decimal QuantityPerUnit { get; set; }
    public string Unit { get; set; } = "";
    public int SortOrder { get; set; }
}

public sealed class CateringDeliveryProofRow
{
    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public string ReceivedBy { get; set; } = "";
    public string? Note { get; set; }
    public DateTime DeliveredAt { get; set; }
    public DateTime? VoidedAt { get; set; }
    public string? VoidReason { get; set; }
    public DateTime CreatedAt { get; set; }
}
