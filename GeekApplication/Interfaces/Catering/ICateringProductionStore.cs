using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>Stations, recipes, the kitchen day, the driver day, and delivery proof. GeekRepository is the only writer.</summary>
public interface ICateringProductionStore
{
    Task<Result<IReadOnlyList<CateringStation>>> ListStationsAsync(Guid locationId, CancellationToken ct = default);

    Task<Result<CateringStation>> SaveStationAsync(SaveCateringStationCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringRecipe>>> ListRecipesAsync(Guid locationId, CancellationToken ct = default);

    Task<Result<CateringRecipe>> SaveRecipeAsync(SaveCateringRecipeCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringKitchenStop>>> KitchenDayAsync(DateOnly day, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringDriverStop>>> DriverDayAsync(DateOnly day, CancellationToken ct = default);

    Task<Result<CateringDeliveryProof>> RecordProofAsync(Guid fulfillmentId, RecordCateringProofCommand command, CancellationToken ct = default);

    Task<Result<CateringDeliveryProof>> VoidProofAsync(Guid proofId, VoidCateringProofCommand command, CancellationToken ct = default);
}
