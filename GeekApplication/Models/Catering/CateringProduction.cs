namespace GeekApplication.Models.Catering;

/// <summary>
/// The kitchen graph and the two operational moves. Starting production and releasing a job
/// do not change the promise, so they do not change the revision.
/// </summary>
public static class CateringProduction
{
    public const string UnassignedStation = "Unassigned";

    /// <summary>
    /// The status stepper's one next step (Sprint 3.2): Draft → Confirmed → In production → Out for delivery, and Delivered → Completed
    /// once nothing is owed (the caller checks the balance). A pickup has no drive: In production → Delivered when it is picked up.
    /// A delivery is Delivered by its recorded proof, not by a move.
    /// </summary>
    public static string? Move(string from, string to, string? serviceStyle = null)
    {
        var pickup = serviceStyle == CateringServiceStyles.Pickup;
        if (from == CateringJobStatuses.Draft && to == CateringJobStatuses.Confirmed) return null;
        if (from == CateringJobStatuses.Confirmed && to == CateringJobStatuses.InProduction) return null;
        if (from == CateringJobStatuses.InProduction && to == CateringJobStatuses.OutForDelivery)
            return pickup ? "A pickup is not sent out; mark it picked up." : null;
        if (from == CateringJobStatuses.InProduction && to == CateringJobStatuses.Delivered)
            return pickup ? null : "A delivery is marked delivered by recording its proof.";
        if (from == CateringJobStatuses.Delivered && to == CateringJobStatuses.Completed) return null;
        return $"A job in {from} cannot move to {to}.";
    }

    /// <summary>The step after <paramref name="status"/> on the stepper, or null at the end (Sprint 3.2).</summary>
    public static string? NextStep(string status, string serviceStyle) => status switch
    {
        CateringJobStatuses.Draft => CateringJobStatuses.Confirmed,
        CateringJobStatuses.Confirmed => CateringJobStatuses.InProduction,
        CateringJobStatuses.InProduction => serviceStyle == CateringServiceStyles.Pickup ? CateringJobStatuses.Delivered : CateringJobStatuses.OutForDelivery,
        CateringJobStatuses.OutForDelivery => CateringJobStatuses.Delivered,
        CateringJobStatuses.Delivered => CateringJobStatuses.Completed,
        _ => null,
    };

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
                tasks.Add(new CateringKitchenTask(UnassignedStation, int.MaxValue, line.Name, line.Quantity, "each", false,
                    CateringPrepChecks.KeyOf(line.CateringItemId, null)));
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
                    true,
                    CateringPrepChecks.KeyOf(line.CateringItemId, prep.Name)));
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
    bool HasRecipe,
    /// <summary>Sprint 9.2: the task's key for its check-off, the same across revisions.</summary>
    string? Key = null);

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
    IReadOnlyList<CateringDietaryNeed>? DietaryNeeds = null,
    /// <summary>Sprint 9.1 to 9.4: who it is for, each task's check, the revision its kitchen sheet was last printed at and what changed
    /// since, and the allergen band.</summary>
    string? Client = null,
    IReadOnlyList<CateringTaskCheck>? Checks = null,
    int? PrintedRevision = null,
    string? ChangedSincePrinted = null,
    string? AllergenBand = null,
    bool HasLabels = false);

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
    string? DriverNote = null,
    /// <summary>Sprint 9.5 and 9.6: the client and contact, the zone, the driver, vehicle and stop order, and the stop's times.</summary>
    string? Client = null,
    string? ContactName = null,
    string? ContactPhone = null,
    string? ZoneName = null,
    string? DriverId = null,
    string? DriverName = null,
    string? Vehicle = null,
    int? StopOrder = null,
    DateTime? OnMyWayAt = null,
    DateTime? ArrivedAt = null);

public sealed record CateringDeliveryProof(
    Guid Id,
    Guid FulfillmentId,
    string ReceivedBy,
    string? Note,
    DateTime DeliveredAt,
    DateTime? VoidedAt,
    string? VoidReason,
    string? VoidedBy = null,
    /// <summary>Sprint 9.6: the photo and signature (file keys), the food temperatures and the note when one was unsafe.</summary>
    string? PhotoKey = null,
    string? SignatureKey = null,
    decimal? ColdTempF = null,
    decimal? HotTempF = null,
    string? TempNote = null);

/// <summary>
/// Sprint 9.6: DeliveredAt is when the driver tapped Delivered on the phone (it may arrive later, from offline); the photo and signature
/// are keys of files the driver uploaded; RecordedBy is the signed-in person, set by GeekAPI.
/// </summary>
public sealed record RecordCateringProofCommand(
    string ReceivedBy,
    string? Note,
    DateTime? DeliveredAt = null,
    string? PhotoKey = null,
    string? SignatureKey = null,
    decimal? ColdTempF = null,
    decimal? HotTempF = null,
    string? TempNote = null,
    string? RecordedBy = null);

/// <summary><paramref name="VoidedBy"/> is the signed-in person's GeekOAuth subject; GeekAPI sets it and ignores any value a caller sends.</summary>
public sealed record VoidCateringProofCommand(string Reason, string? VoidedBy = null);

public sealed record MoveCateringJobCommand(string Status);

/// <summary>Cancel a job (Sprint 3.2). A reason is required; it is kept with the cancelling revision.</summary>
public sealed record CancelCateringJobCommand(string Reason);
