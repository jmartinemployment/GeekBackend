namespace GeekApplication.Models.Catering;

/// <summary>
/// The kitchen graph and the two operational moves. Starting production and releasing a job
/// do not change the promise, so they do not change the revision.
/// </summary>
public static class CateringProduction
{
    public const string UnassignedStation = "Unassigned";

    public static string? Move(string from, string to)
    {
        if (from == CateringJobStatuses.Confirmed && to == CateringJobStatuses.InProduction) return null;
        if (from == CateringJobStatuses.InProduction && to == CateringJobStatuses.OutForDelivery) return null;
        return $"A job in {from} cannot move to {to}.";
    }

    /// <summary>
    /// The scheduled step and a payment both ask this (1.3): a delivered job completes once its next local day has started and
    /// nothing is owed. Anything else stays as it is.
    /// </summary>
    public static bool Completes(string status, DateTime nowUtc, DateTime completesAtUtc, int balanceDueCents) =>
        status == CateringJobStatuses.Delivered && nowUtc >= completesAtUtc && balanceDueCents <= 0;

    public static bool OnDriverRoute(string serviceStyle) => serviceStyle != CateringServiceStyles.Pickup;

    public static string? ProofRefusal(string status, string serviceStyle)
    {
        if (!OnDriverRoute(serviceStyle)) return "A pickup has no delivery to prove.";
        if (status != CateringJobStatuses.OutForDelivery) return "Proof of delivery is recorded when the job is out for delivery.";
        return null;
    }

    /// <summary>Every line becomes at least one task. A line with no recipe stays visible as Unassigned.</summary>
    public static IReadOnlyList<CateringKitchenTask> Expand(
        IReadOnlyList<CateringLine> lines,
        IReadOnlyList<CateringRecipe> recipes)
    {
        var byItem = recipes.ToDictionary(x => x.CateringItemId);
        var tasks = new List<CateringKitchenTask>();
        foreach (var line in lines)
        {
            if (!byItem.TryGetValue(line.CateringItemId, out var recipe) || recipe.PrepItems.Count == 0)
            {
                tasks.Add(new CateringKitchenTask(UnassignedStation, int.MaxValue, line.Name, line.Quantity, "each", false));
                continue;
            }
            foreach (var prep in recipe.PrepItems)
            {
                tasks.Add(new CateringKitchenTask(
                    prep.StationName,
                    prep.StationSort,
                    prep.Name,
                    prep.QuantityPerUnit * line.Quantity,
                    prep.Unit,
                    true));
            }
        }
        return tasks
            .OrderBy(x => x.HasRecipe ? 0 : 1)
            .ThenBy(x => x.StationSort)
            .ThenBy(x => x.StationName, StringComparer.Ordinal)
            .ThenBy(x => x.Name, StringComparer.Ordinal)
            .ToList();
    }
}

public sealed record CateringKitchenTask(
    string StationName,
    int StationSort,
    string Name,
    decimal Quantity,
    string Unit,
    bool HasRecipe);

public sealed record CateringStation(Guid Id, Guid LocationId, string Name, int SortOrder);

public sealed record SaveCateringStationCommand(Guid? Id, Guid LocationId, string Name, int SortOrder);

public sealed record CateringPrepItem(
    Guid Id,
    Guid StationId,
    string StationName,
    int StationSort,
    string Name,
    decimal QuantityPerUnit,
    string Unit,
    int SortOrder);

public sealed record CateringRecipe(
    Guid Id,
    Guid LocationId,
    Guid CateringItemId,
    string Name,
    IReadOnlyList<CateringPrepItem> PrepItems);

public sealed record SaveCateringPrepItem(Guid StationId, string Name, decimal QuantityPerUnit, string Unit, int SortOrder);

public sealed record SaveCateringRecipeCommand(
    Guid LocationId,
    Guid CateringItemId,
    string Name,
    IReadOnlyList<SaveCateringPrepItem> PrepItems);

public sealed record CateringKitchenStop(
    Guid Id,
    string Venue,
    string ServiceStyle,
    int GuestCount,
    string Status,
    int Revision,
    uint Version,
    DateTime KitchenReadyAt,
    DateTime DeliverByAt,
    string? DietaryNotes,
    IReadOnlyList<CateringKitchenTask> Tasks,
    Guid LocationId = default,
    IReadOnlyList<CateringDietaryNeed>? DietaryNeeds = null);

public sealed record CateringDriverStop(
    Guid Id,
    string Venue,
    string ServiceStyle,
    int GuestCount,
    string Status,
    int Revision,
    uint Version,
    DateTime DriverPickupAt,
    DateTime DeliverByAt,
    string? DietaryNotes,
    IReadOnlyList<CateringLine> Lines,
    CateringDeliveryProof? Proof,
    Guid LocationId = default,
    string? DriverNote = null);

public sealed record CateringDeliveryProof(
    Guid Id,
    Guid FulfillmentId,
    string ReceivedBy,
    string? Note,
    DateTime DeliveredAt,
    DateTime? VoidedAt,
    string? VoidReason,
    string? VoidedBy = null);

public sealed record RecordCateringProofCommand(string ReceivedBy, string? Note);

/// <summary><paramref name="VoidedBy"/> is the signed-in person's GeekOAuth subject; GeekAPI sets it and ignores any value a caller sends.</summary>
public sealed record VoidCateringProofCommand(string Reason, string? VoidedBy = null);

public sealed record MoveCateringJobCommand(string Status);
