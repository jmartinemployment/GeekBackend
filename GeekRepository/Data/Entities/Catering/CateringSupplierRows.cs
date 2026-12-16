using GeekRepository.Infrastructure.Catering;

namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringSupplierTemplateRow
{
    public string Slug { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string OrderingMode { get; set; } = "email_po";
    public string? WebsiteUrl { get; set; }
    public string RequiredFields { get; set; } = "[]";
    public string? DeliveryNotes { get; set; }
    public bool Active { get; set; } = true;
}

public sealed class CateringPortalSupplierRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public string? TemplateSlug { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string OrderingMode { get; set; } = "email_po";
    public string? AccountNumber { get; set; }
    public string? OrderEndpointUrl { get; set; }
    public string? OrderEmail { get; set; }
    public string? ShipToAddress { get; set; }
    public string DeliveryDays { get; set; } = "[]";
    public string? CutoffTime { get; set; }
    public int MinimumOrderCents { get; set; }
    public string? CredentialsSealed { get; set; }
    public bool OnlineOrderingEnabled { get; set; }
    public string? AccountingVendorId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class CateringSupplierProductRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid PortalSupplierId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string PackSize { get; set; } = "1 case";
    public string Unit { get; set; } = "lb";
    public int CasePriceCents { get; set; }
    public string Allergens { get; set; } = "[]";
    public string MayContainAllergens { get; set; } = "[]";
    public bool InStock { get; set; } = true;
    public DateTime LastSyncedAt { get; set; }
}

public sealed class CateringIngredientRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string DefaultUnit { get; set; } = "lb";
    public Guid? PreferredSupplierProductId { get; set; }
    public decimal YieldPercent { get; set; } = 100m;
    public decimal ParLevel { get; set; }
    public string Allergens { get; set; } = "[]";
    public string MayContainAllergens { get; set; } = "[]";
    public int UnitCostCents { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class CateringRecipeIngredientRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid CateringItemId { get; set; }
    public Guid IngredientId { get; set; }
    public decimal QuantityPerServing { get; set; }
    public string Unit { get; set; } = "oz";
    public string? PrepNote { get; set; }
}

public sealed class CateringPurchaseOrderRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid PortalSupplierId { get; set; }
    public string PoNumber { get; set; } = string.Empty;
    public string Status { get; set; } = "draft";
    public DateOnly RequestedDeliveryDate { get; set; }
    public int SubtotalCents { get; set; }
    public string? Notes { get; set; }
    public string? ExternalConfirmationId { get; set; }
    public string? AccountingBillId { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? ReceivedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringPurchaseOrderLineRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid PurchaseOrderId { get; set; }
    public Guid? SupplierProductId { get; set; }
    public string Sku { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public decimal QuantityOrdered { get; set; }
    public decimal QuantityReceived { get; set; }
    public int UnitPriceCents { get; set; }
    public int? ReceivedUnitPriceCents { get; set; }
}

public sealed class CateringReceivingLogRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid PurchaseOrderId { get; set; }
    public string? ReceivedBy { get; set; }
    public string? InvoiceNumber { get; set; }
    public int InvoiceTotalCents { get; set; }
    public int VarianceCents { get; set; }
    public string? Notes { get; set; }
    public DateTime ReceivedAt { get; set; }
}
