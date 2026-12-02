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
}
