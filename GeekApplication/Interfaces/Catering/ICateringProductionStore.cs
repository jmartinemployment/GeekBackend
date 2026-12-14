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

    /// <summary>The day's deliveries in stop order (9.5); with a driver, only that driver's stops (their phone).</summary>
    Task<Result<IReadOnlyList<CateringDriverStop>>> DriverDayAsync(DateOnly day, string? driverId = null, CancellationToken ct = default);

    Task<Result<CateringDeliveryProof>> RecordProofAsync(Guid fulfillmentId, RecordCateringProofCommand command, CancellationToken ct = default);

    Task<Result<CateringDeliveryProof>> VoidProofAsync(Guid proofId, VoidCateringProofCommand command, CancellationToken ct = default);

    /// <summary>Tick or untick a prep task (9.2); answers the job's checks.</summary>
    Task<Result<IReadOnlyList<CateringTaskCheck>>> CheckPrepAsync(Guid jobId, CheckCateringPrepCommand command, CancellationToken ct = default);

    /// <summary>Papers printed together, each at its job's revision (9.1).</summary>
    Task<Result<int>> RecordPrintsAsync(RecordCateringPrintsCommand command, CancellationToken ct = default);

    /// <summary>A delivery's driver and vehicle (9.5).</summary>
    Task<Result<CateringDriverAssignment>> AssignDriverAsync(Guid jobId, AssignCateringDriverCommand command, CancellationToken ct = default);

    /// <summary>The order the stops are run in (9.5).</summary>
    Task<Result<int>> OrderStopsAsync(OrderCateringStopsCommand command, CancellationToken ct = default);

    /// <summary>On my way or Arrived at the phone's time (9.6).</summary>
    Task<Result<CateringStopTimes>> StopStepAsync(Guid jobId, CateringStopStepCommand command, CancellationToken ct = default);
}
