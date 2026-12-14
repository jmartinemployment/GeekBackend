namespace GeekApplication.Models.Catering;

/// <summary>
/// One row of the catering menu. <see cref="Version"/> is Postgres xmin, returned so the next write can send it as If-Match.
/// </summary>
public sealed record CateringItem(
    Guid Id,
    Guid LocationId,
    string Name,
    string PricingMode,
    int? Servings,
    int LeadTimeMinutes,
    int? MinQty,
    int? MaxQty,
    int UnitPriceCents,
    uint Version,
    string? Category = null,
    string? Description = null,
    string? PhotoKey = null,
    IReadOnlyList<string>? Allergens = null,
    IReadOnlyList<string>? DietaryTags = null,
    string? TaxCategory = null,
    bool OnStorefront = true,
    bool Active = true,
    string? PhotoUrl = null,
    /// <summary>Sprint 4.5: what one unit costs the business (staff-only; never on a storefront or a client paper).</summary>
    int? UnitCostCents = null,
    /// <summary>Sprint 5.3: the item's choice groups ("Sides, choose 2"), each option with its price change.</summary>
    IReadOnlyList<CateringChoiceGroup>? ChoiceGroups = null,
    /// <summary>Sprint 8.5: what the item needs packed, scaled by how many are ordered.</summary>
    IReadOnlyList<CateringEquipment>? Equipment = null);

/// <summary>Sprint 8.5: an item's equipment, saved on its own.</summary>
public sealed record SaveCateringEquipmentCommand(IReadOnlyList<CateringEquipment>? Equipment);

/// <summary>
/// Sprint 2.3: how an item is listed and what it contains. Allergens come from the business's allergen list; dietary tags from
/// <see cref="CateringMenuLists.DietaryTags"/>. PhotoKey is a "menu" file the business uploaded.
/// </summary>
public sealed record CateringItemDetails(
    string? Category,
    string? Description,
    string? PhotoKey,
    IReadOnlyList<string>? Allergens,
    IReadOnlyList<string>? DietaryTags,
    string? TaxCategory,
    bool OnStorefront = true,
    bool Active = true,
    int? UnitCostCents = null,
    /// <summary>Sprint 5.3: null keeps the item's groups; an empty list removes them.</summary>
    IReadOnlyList<CateringChoiceGroup>? ChoiceGroups = null);

/// <summary>
/// <see cref="TaxRatePpm"/> is parts per million of the subtotal. Null means no rate is set.
/// <see cref="DailyGuestCap"/> null means the today view does not warn. <see cref="Version"/> is Postgres xmin.
/// </summary>
/// <summary>TimeZone is the location's IANA zone (1.1); null until someone sets it.</summary>
public sealed record CateringLocation(
    Guid Id, string Name, int? TaxRatePpm, int? DailyGuestCap, uint Version, string? TimeZone = null,
    int? LoadingBufferMinutes = null, IReadOnlyDictionary<string, int>? ServeMinutes = null, string? QuoteReplyTime = null,
    int? DailyJobCap = null, IReadOnlyList<CateringDepositRule>? DepositRules = null,
    /// <summary>Settings › Ordering (Sprint 5.1); the stated defaults until the business saves its own.</summary>
    CateringOrderingSettings? Ordering = null);

/// <summary>Settings › Deposits (Sprint 4.3): the location's deposit rules, replaced as a whole.</summary>
public sealed record UpdateCateringDepositRulesCommand(IReadOnlyList<CateringDepositRule> Rules);

/// <summary>
/// The clock rules a location keeps (1.2): minutes between kitchen ready and driver pickup, and each service style's default serve
/// duration. An unset rule derives nothing; that clock is typed by hand.
/// </summary>
public sealed record UpdateCateringLocationClocksCommand(int? LoadingBufferMinutes, IReadOnlyDictionary<string, int>? ServeMinutes);

/// <summary>A null TimeZone leaves the stored zone as it is; once set, a zone is changed, never cleared.</summary>
/// <summary>A null QuoteReplyTime leaves it as it is; an empty one clears it, and /quote then promises no time (1.5).</summary>
/// <summary>DailyJobCap (Sprint 2.6) is set like DailyGuestCap: null is no cap.</summary>
public sealed record UpdateCateringLocationCommand(int? TaxRatePpm, int? DailyGuestCap, string? TimeZone = null, string? QuoteReplyTime = null, int? DailyJobCap = null);

public sealed record CateringLocationWrite(CateringLocation? Location, string? Error, string? ErrorCode)
{
    public bool IsSuccess => Location is not null && ErrorCode is null;

    public static CateringLocationWrite Ok(CateringLocation location) => new(location, null, null);

    public static CateringLocationWrite Fail(string error, string errorCode) => new(null, error, errorCode);

    public static CateringLocationWrite Stale(CateringLocation current) =>
        new(current, "The location changed. Reload it and try again.", CateringFailureCodes.Conflict);
}

/// <summary>TravelMinutes (1.2): driver pickup is deliver-by minus these. Null until set.</summary>
/// <summary><paramref name="PostalCodes"/> are the normalized codes the zone serves (1.4), sorted.</summary>
public sealed record CateringDeliveryZone(
    Guid Id,
    Guid LocationId,
    string Name,
    int MinimumSubtotalCents,
    int FeeCents,
    int? TravelMinutes = null,
    IReadOnlyList<string>? PostalCodes = null);

/// <summary>A null <paramref name="PostalCodes"/> keeps the zone's codes; an empty list clears them (1.4).</summary>
public sealed record UpdateCateringDeliveryZoneCommand(int? TravelMinutes, IReadOnlyList<string>? PostalCodes = null);

public sealed record CreateCateringDeliveryZoneCommand(Guid LocationId, string Name, int MinimumSubtotalCents, int FeeCents, int? TravelMinutes = null);

/// <summary>An update. On conflict, <see cref="Item"/> is the row that won and <see cref="ErrorCode"/> is <c>conflict</c>.</summary>
public sealed record CateringWrite(CateringItem? Item, string? Error, string? ErrorCode)
{
    public bool IsSuccess => Item is not null && ErrorCode is null;

    public static CateringWrite Ok(CateringItem item) => new(item, null, null);

    public static CateringWrite Fail(string error, string errorCode) => new(null, error, errorCode);

    public static CateringWrite Stale(CateringItem current) =>
        new(current, "The menu item changed. Reload it and try again.", CateringFailureCodes.Conflict);
}

public sealed record CreateCateringItemCommand(
    Guid LocationId,
    string Name,
    string PricingMode,
    int? Servings,
    int LeadTimeMinutes,
    int? MinQty,
    int? MaxQty,
    int UnitPriceCents,
    CateringItemDetails? Details = null);

/// <summary>Details null keeps the item's details as they are.</summary>
public sealed record UpdateCateringItemCommand(
    string Name,
    string PricingMode,
    int? Servings,
    int LeadTimeMinutes,
    int? MinQty,
    int? MaxQty,
    int UnitPriceCents,
    CateringItemDetails? Details = null);
