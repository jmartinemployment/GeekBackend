using GeekRepository.Infrastructure.Catering;

namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringAccountRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public string? BillingEmail { get; set; }
    public string? Terms { get; set; }
    public int? CreditLimitCents { get; set; }
    public bool TaxExempt { get; set; }
    public string? TaxCertificate { get; set; }
    public DateOnly? TaxCertificateExpiresOn { get; set; }
    public string? AccountGoCustomerId { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>An AccountGo record sent for one job revision (0120_geek_catering_account_go_links.sql).</summary>
public sealed class CateringAccountGoDocumentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public int Revision { get; set; }
    public string Kind { get; set; } = "";
    public string AccountGoId { get; set; } = "";
    public string? AccountGoNumber { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringContactRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Email { get; set; }
    public string? Phone { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringAccountContactRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid AccountId { get; set; }
    public Guid ContactId { get; set; }
}

public sealed class CateringPaymentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public Guid? FulfillmentId { get; set; }
    public int AmountCents { get; set; }
    public string Purpose { get; set; } = "";
    public DateTime? VoidedAt { get; set; }
    public string? VoidReason { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringDocumentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid? FulfillmentId { get; set; }
    public Guid? ProposalVersionId { get; set; }
    public int Revision { get; set; }
    public string Kind { get; set; } = "";
    public byte[] Pdf { get; set; } = [];
    public DateTime? VoidedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringProposalLinkRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid ProposalVersionId { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public DateTime? RevokedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class CateringBookingRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public Guid? AccountId { get; set; }
    public Guid? ContactId { get; set; }
    public DateTime CreatedAt { get; set; }

    /// <summary>Postgres xmin. Not a column in 0104.</summary>
    public uint Version { get; set; }
}

public sealed class CateringLeadRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public Guid LocationId { get; set; }
    public string? Source { get; set; }
    public string? Notes { get; set; }

    /// <summary>The guest's own answers on a short quote request (0158), kept exactly as given.</summary>
    public DateOnly? EventDate { get; set; }
    public int? ApproximateGuests { get; set; }
    public string? ServiceStyle { get; set; }
    public string? Budget { get; set; }
    public string? Message { get; set; }

    public DateTime CreatedAt { get; set; }
}

public sealed class CateringProposalVersionRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid BookingId { get; set; }
    public int VersionNumber { get; set; }

    // Null until known (0158): a short quote request's draft leaves what the guest did not say empty.
    public int? GuestCount { get; set; }
    public string? ServiceStyle { get; set; }
    public DateTime? KitchenReadyAt { get; set; }
    public DateTime? DriverPickupAt { get; set; }
    public DateTime? DeliverByAt { get; set; }
    public DateTime? ServeEndAt { get; set; }
    public string? Venue { get; set; }
    public string? DietaryNotes { get; set; }

    /// <summary>The delivery zone the version quotes (0159). A pickup has none.</summary>
    public Guid? DeliveryZoneId { get; set; }

    // Frozen the first time the version is sent (0159): what the client sees and accepts. Null until then.
    public int? DeliveryFeeCents { get; set; }
    public int? TaxRatePpm { get; set; }
    public string? Terms { get; set; }
    public DateTime? SentAt { get; set; }

    public string Status { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public uint Version { get; set; }
}

public sealed class CateringProposalLineRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid ProposalVersionId { get; set; }
    public Guid CateringItemId { get; set; }
    public string Name { get; set; } = "";
    public string PricingMode { get; set; } = "";
    public int? Servings { get; set; }
    public int Quantity { get; set; }
    public int UnitPriceCents { get; set; }
    public int SortOrder { get; set; }
}

public sealed class CateringFulfillmentRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public Guid? BookingId { get; set; }
    public Guid? AccountId { get; set; }
    public Guid? ContactId { get; set; }
    public Guid? SourceProposalVersionId { get; set; }
    public string Channel { get; set; } = "";
    public string ServiceStyle { get; set; } = "";
    public int GuestCount { get; set; }
    public string Venue { get; set; } = "";
    public string? DietaryNotes { get; set; }
    public DateTime KitchenReadyAt { get; set; }
    public DateTime DriverPickupAt { get; set; }
    public DateTime DeliverByAt { get; set; }
    public DateTime ServeEndAt { get; set; }
    public string Status { get; set; } = "";
    public int Revision { get; set; }
    public Guid? DeliveryZoneId { get; set; }
    public int DeliveryFeeCents { get; set; }
    public DateTime CreatedAt { get; set; }
    public uint Version { get; set; }
}

public sealed class CateringFulfillmentLineRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public Guid CateringItemId { get; set; }
    public string Name { get; set; } = "";
    public string PricingMode { get; set; } = "";
    public int? Servings { get; set; }
    public int Quantity { get; set; }
    public int UnitPriceCents { get; set; }
    public int SortOrder { get; set; }
}

public sealed class CateringFulfillmentRevisionRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid FulfillmentId { get; set; }
    public int Revision { get; set; }
    public string Summary { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}
