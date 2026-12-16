using GeekRepository.Infrastructure.Catering;

namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringLocationRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public int? TaxRatePpm { get; set; }
    public int? DailyGuestCap { get; set; }
    /// <summary>Jobs per local day before the capacity meter warns (0171, Sprint 2.6). Null is no cap.</summary>
    public int? DailyJobCap { get; set; }
    /// <summary>jsonb list of CateringDepositRule (0176, Sprint 4.3).</summary>
    public string DepositRules { get; set; } = "[]";
    /// <summary>jsonb CateringOrderingSettings (0183, Sprint 5.1). '{}' is the stated defaults.</summary>
    public string Ordering { get; set; } = "{}";

    /// <summary>IANA time zone (0152). Null until set; nothing assumes one.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Minutes from kitchen ready to driver pickup (0154). Null until set.</summary>
    public int? LoadingBufferMinutes { get; set; }

    /// <summary>jsonb {serviceStyle: minutes} (0154): each style's default serve duration. A style not named derives nothing.</summary>
    public string ServeMinutes { get; set; } = "{}";

    /// <summary>The business's own promise on /quote, such as "2 business hours" (0158). Null promises no time.</summary>
    public string? QuoteReplyTime { get; set; }

    /// <summary>Postgres xmin. Not a column in 0111. Every update's WHERE names the xmin the caller read.</summary>
    public uint Version { get; set; }
}

public sealed class CateringDeliveryZoneRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public int MinimumSubtotalCents { get; set; }
    public int FeeCents { get; set; }

    /// <summary>Minutes from driver pickup to deliver-by (0154). Null until set.</summary>
    public int? TravelMinutes { get; set; }

    public DateTime CreatedAt { get; set; }
}

public sealed class CateringItemRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public string PricingMode { get; set; } = "";
    public int? Servings { get; set; }
    public int LeadTimeMinutes { get; set; }
    public int? MinQty { get; set; }
    public int? MaxQty { get; set; }
    public int UnitPriceCents { get; set; }
    /// <summary>Sprint 2.3 (0168): how the item is listed, what it contains, and where it shows.</summary>
    public string? Category { get; set; }
    public string? Description { get; set; }
    public string? PhotoKey { get; set; }
    public List<string> Allergens { get; set; } = [];
    public List<string> DietaryTags { get; set; } = [];
    public string? TaxCategory { get; set; }
    public bool OnStorefront { get; set; } = true;
    public bool Active { get; set; } = true;
    /// <summary>Unit cost (0177, Sprint 4.5); null when not known.</summary>
    public int? UnitCostCents { get; set; }
    /// <summary>jsonb list of CateringChoiceGroup (0184, Sprint 5.3).</summary>
    public string ChoiceGroups { get; set; } = "[]";
    /// <summary>jsonb list of CateringEquipment (0190, Sprint 8.5): what the item needs packed, scaled by how many are ordered.</summary>
    public string Equipment { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }

    /// <summary>Postgres xmin. Not a column in 0103. Every update's WHERE names the xmin the caller read.</summary>
    public uint Version { get; set; }
}

/// <summary>A tenant: one catering business. Not itself tenant-scoped, because it is read to find the tenant.</summary>
public sealed class CateringBusinessRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public string? LogoKey { get; set; }
    public string? ReplyToEmail { get; set; }

    /// <summary>jsonb: default TenantBrand metadata (display name, accent, footer). Free-form until white label.</summary>
    public string Brand { get; set; } = "{}";

    /// <summary>Days a delivery proof photo or signature is kept (0151). Null keeps every file forever.</summary>
    public int? FileRetentionDays { get; set; }

    /// <summary>The terms and cancellation text a proposal shows (0159, Settings › Papers). Frozen onto each version at Send.</summary>
    public string? ProposalTerms { get; set; }

    // The Geek-Accounting workspace this business was granted (0161, P2.1): all set or all null.
    public string? AccountGoCompanyId { get; set; }
    public string? AccountGoOrgSlug { get; set; }
    public string? AccountGoOrgName { get; set; }
    public DateTime? AccountGoConnectedAt { get; set; }
    public string? AccountGoConnectedBy { get; set; }

    /// <summary>The workspace tax a taxed job's lines carry (0162). Null until an admin chooses one; cleared with the connection.</summary>
    public string? AccountGoDefaultTaxId { get; set; }
    /// <summary>jsonb CateringCharges (0178, Sprint 4.6): new jobs' starting charges; null until set.</summary>
    public string? DefaultCharges { get; set; }

    /// <summary>The workspace's event subscription and its signing secret, sealed by GeekAPI (0163). Cleared with the connection.</summary>
    public string? AccountGoSubscriptionId { get; set; }

    /// <summary>Track P3: the Geek-POS merchant this business takes payments as, and whether its payment account is ready.</summary>
    public Guid? PosMerchantId { get; set; }
    public string? PosStatus { get; set; }
    public string? PosStatusDetail { get; set; }
    public DateTime? PosConnectedAt { get; set; }
    public string? AccountGoWebhookSecret { get; set; }

    /// <summary>The allergen list menu items use (0168): "us" (nine major allergens) or "uk_eu" (14).</summary>
    public string AllergenList { get; set; } = "us";

    /// <summary>jsonb string arrays (0189, Sprint 7.1, Settings › Lists): why a quote was lost, and where leads come from.</summary>
    public string LostReasons { get; set; } = """["Price","Date not available","Chose another caterer","Event cancelled","No reply"]""";
    public string LeadSources { get; set; } = """["Website","Phone","Email","Referral","Repeat client","Walk-in"]""";

    /// <summary>Days a sent quote may go unopened, or an opened one unanswered, before Today asks for a follow-up (0189, 7.7).</summary>
    public int FollowUpUnopenedDays { get; set; } = 3;
    public int FollowUpUnansweredDays { get; set; } = 2;

    /// <summary>jsonb CateringPackDefaults (0190, Sprint 8.5): what each service style always takes, by guest count.</summary>
    public string PackDefaults { get; set; } = "{}";

    public DateTime CreatedAt { get; set; }
}

/// <summary>One file GeekAPI signed an upload for (0151_geek_catering_files.sql), so the business's retention can reach it.</summary>
public sealed class CateringFileRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public string Key { get; set; } = "";
    public string Purpose { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// <summary>A custom DNN Parent Portal Alias and the business it names (0149, 0194). Not tenant-scoped: it is how the tenant is found.</summary>
public sealed class CateringBusinessHostRow
{
    public string Host { get; set; } = "";
    public Guid BusinessId { get; set; }
    public string Kind { get; set; } = "custom";
    public DateTime? VerifiedAt { get; set; }
    public bool IsPrimary { get; set; }
    public string? VerificationJson { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>PII-free token-hash to business index (0194) for emailed proposal, order, and invite links.</summary>
public sealed class CateringTokenBusinessIndexRow
{
    public string TokenHash { get; set; } = "";
    public string Kind { get; set; } = "";
    public Guid BusinessId { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Idempotency record for scripted SaaS purchase portal provisioning (0194).</summary>
public sealed class CateringSaasProvisionRequestRow
{
    public string IdempotencyKey { get; set; } = "";
    public Guid BusinessId { get; set; }
    public string? OwnerEmail { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>One postal code a delivery zone serves (0156). Unique per location, so an address matches at most one zone.</summary>
public sealed class CateringZonePostalCodeRow : ICateringTenantRow
{
    /// <summary>The tenant (0148_geek_catering_tenancy.sql). Stamped on insert and filtered on read by CateringDbContext.</summary>
    public Guid BusinessId { get; set; }

    public Guid ZoneId { get; set; }
    public Guid LocationId { get; set; }
    public string PostalCode { get; set; } = "";
    public DateTime CreatedAt { get; set; }
}

/// <summary>A special menu (0186, Sprint 5.8). ItemIds and Overrides are jsonb.</summary>
public sealed class CateringSpecialMenuRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public Guid Id { get; set; }
    public Guid LocationId { get; set; }
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public DateOnly StartsOn { get; set; }
    public DateOnly EndsOn { get; set; }
    public string Mode { get; set; } = "";
    public string ItemIds { get; set; } = "[]";
    public string Overrides { get; set; } = "{}";
    public DateTime CreatedAt { get; set; }
    /// <summary>Postgres xmin.</summary>
    public uint Version { get; set; }
}
