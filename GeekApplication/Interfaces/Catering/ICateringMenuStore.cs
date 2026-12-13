using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>The catering menu. GeekRepository implements it. GeekAPI calls that implementation over HTTP and never opens the database.</summary>
public interface ICateringMenuStore
{
    Task<Result<IReadOnlyList<CateringLocation>>> ListLocationsAsync(CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringItem>>> ListItemsAsync(Guid locationId, CancellationToken ct = default);

    Task<Result<CateringItem>> GetItemAsync(Guid id, CancellationToken ct = default);

    Task<Result<CateringItem>> CreateItemAsync(CreateCateringItemCommand command, CancellationToken ct = default);

    /// <summary><paramref name="version"/> is the If-Match xmin. A stale version returns the current row with <c>conflict</c>.</summary>
    Task<CateringWrite> UpdateItemAsync(Guid id, uint version, UpdateCateringItemCommand command, CancellationToken ct = default);

    /// <summary><paramref name="version"/> is the location xmin. A null tax rate stays null. A null guest cap stays null.</summary>
    Task<CateringLocationWrite> UpdateLocationAsync(Guid id, uint version, UpdateCateringLocationCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringDeliveryZone>>> ListZonesAsync(Guid locationId, CancellationToken ct = default);

    Task<Result<CateringDeliveryZone>> CreateZoneAsync(CreateCateringDeliveryZoneCommand command, CancellationToken ct = default);

    Task<Result<CateringDeliveryZone>> DeleteZoneAsync(Guid id, CancellationToken ct = default);

    /// <summary>Sets a location's clock rules (1.2), under the same If-Match version as every location write.</summary>
    /// <summary>Settings › Deposits (Sprint 4.3): replaces the location's deposit rules.</summary>
    Task<CateringLocationWrite> UpdateDepositRulesAsync(Guid id, uint version, UpdateCateringDepositRulesCommand command, CancellationToken ct = default);

    /// <summary>Settings › Ordering (Sprint 5.1): replaces the location's ordering settings.</summary>
    Task<CateringLocationWrite> UpdateOrderingAsync(Guid id, uint version, UpdateCateringOrderingCommand command, CancellationToken ct = default);

    Task<CateringLocationWrite> UpdateLocationClocksAsync(Guid id, uint version, UpdateCateringLocationClocksCommand command, CancellationToken ct = default);

    /// <summary>Sprint 5.8: a location's special menus; save (create, or replace under If-Match); delete.</summary>
    Task<Result<IReadOnlyList<CateringSpecialMenu>>> ListSpecialMenusAsync(Guid locationId, CancellationToken ct = default);

    Task<Result<CateringSpecialMenu>> SaveSpecialMenuAsync(SaveCateringSpecialMenuCommand command, uint? version, CancellationToken ct = default);

    Task<Result<CateringSpecialMenu>> DeleteSpecialMenuAsync(Guid id, CancellationToken ct = default);

    /// <summary>Sets a zone's travel minutes (1.2); null clears them.</summary>
    Task<Result<CateringDeliveryZone>> UpdateZoneAsync(Guid id, UpdateCateringDeliveryZoneCommand command, CancellationToken ct = default);
}
