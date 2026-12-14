using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GeekRepository.Repositories.Catering;

public sealed partial class CateringProductionRepository(CateringDbContext db, TimeProvider clock, ICateringScheduler scheduler) : ICateringProductionStore
{
    public async Task<Result<IReadOnlyList<CateringStation>>> ListStationsAsync(Guid locationId, CancellationToken ct = default)
    {
        var rows = await db.Stations.AsNoTracking()
            .Where(x => x.LocationId == locationId)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringStation>>.Success(rows.Select(MapStation).ToList());
    }

    public async Task<Result<CateringStation>> SaveStationAsync(SaveCateringStationCommand command, CancellationToken ct = default)
    {
        var name = command.Name?.Trim() ?? "";
        if (name.Length == 0)
            return Result<CateringStation>.Failure("A station needs a name.", CateringFailureCodes.InvalidRequest);
        if (command.LocationId == Guid.Empty || !await db.Locations.AnyAsync(x => x.Id == command.LocationId, ct))
            return Result<CateringStation>.Failure("That location does not exist.", CateringFailureCodes.NotFound);
        var taken = command.Id is Guid existingId && existingId != Guid.Empty
            ? await db.Stations.AnyAsync(x => x.LocationId == command.LocationId && x.Name == name && x.Id != existingId, ct)
            : await db.Stations.AnyAsync(x => x.LocationId == command.LocationId && x.Name == name, ct);
        if (taken)
            return Result<CateringStation>.Failure("That station already exists.", CateringFailureCodes.InvalidRequest);

        CateringStationRow row;
        if (command.Id is Guid id && id != Guid.Empty)
        {
            var found = await db.Stations.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (found is null)
                return Result<CateringStation>.Failure("That station does not exist.", CateringFailureCodes.NotFound);
            if (found.LocationId != command.LocationId)
                return Result<CateringStation>.Failure("That station is not on this location.", CateringFailureCodes.InvalidRequest);
            row = found;
        }
        else
        {
            row = new CateringStationRow
            {
                Id = Guid.NewGuid(),
                LocationId = command.LocationId,
                CreatedAt = clock.GetUtcNow().UtcDateTime,
            };
            db.Stations.Add(row);
        }
        row.Name = name;
        row.SortOrder = command.SortOrder;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "uq_stations_location_name",
        })
        {
            return Result<CateringStation>.Failure("That station already exists.", CateringFailureCodes.InvalidRequest);
        }
        return Result<CateringStation>.Success(MapStation(row));
    }

    public async Task<Result<IReadOnlyList<CateringRecipe>>> ListRecipesAsync(Guid locationId, CancellationToken ct = default)
    {
        var recipes = await db.Recipes.AsNoTracking().Where(x => x.LocationId == locationId).OrderBy(x => x.Name).ToListAsync(ct);
        return Result<IReadOnlyList<CateringRecipe>>.Success(await StitchAsync(recipes, ct));
    }

    public async Task<Result<CateringRecipe>> SaveRecipeAsync(SaveCateringRecipeCommand command, CancellationToken ct = default)
    {
        var name = command.Name?.Trim() ?? "";
        if (name.Length == 0)
            return Result<CateringRecipe>.Failure("A recipe needs a name.", CateringFailureCodes.InvalidRequest);
        if (command.PrepItems is null || command.PrepItems.Count == 0)
            return Result<CateringRecipe>.Failure("A recipe needs at least one prep item.", CateringFailureCodes.InvalidRequest);
        var item = await db.Items.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.CateringItemId, ct);
        if (item is null || item.LocationId != command.LocationId)
            return Result<CateringRecipe>.Failure("That menu item is not on this location.", CateringFailureCodes.InvalidRequest);
        var stations = await db.Stations.AsNoTracking().Where(x => x.LocationId == command.LocationId).ToListAsync(ct);
        var stationById = stations.ToDictionary(x => x.Id);
        var prep = new List<(SaveCateringPrepItem Source, CateringStationRow Station)>();
        foreach (var source in command.PrepItems)
        {
            var prepName = source.Name?.Trim() ?? "";
            var unit = source.Unit?.Trim() ?? "";
            if (prepName.Length == 0 || unit.Length == 0)
                return Result<CateringRecipe>.Failure("A prep item needs a name and a unit.", CateringFailureCodes.InvalidRequest);
            if (source.QuantityPerUnit <= 0 || source.QuantityPerUnit != decimal.Round(source.QuantityPerUnit, 3))
                return Result<CateringRecipe>.Failure("A prep quantity is greater than zero and has at most three decimal places.", CateringFailureCodes.InvalidRequest);
            if (source.QuantityPerUnit >= 1_000_000_000m)
                return Result<CateringRecipe>.Failure("A prep quantity is too large.", CateringFailureCodes.InvalidRequest);
            if (!stationById.TryGetValue(source.StationId, out var station))
                return Result<CateringRecipe>.Failure("That station is not on this location.", CateringFailureCodes.InvalidRequest);
            prep.Add((source with { Name = prepName, Unit = unit }, station));
        }

        var row = await db.Recipes.FirstOrDefaultAsync(x => x.CateringItemId == command.CateringItemId, ct);
        if (row is null)
        {
            row = new CateringRecipeRow
            {
                Id = Guid.NewGuid(),
                LocationId = command.LocationId,
                CateringItemId = command.CateringItemId,
                CreatedAt = clock.GetUtcNow().UtcDateTime,
            };
            db.Recipes.Add(row);
        }
        else if (row.LocationId != command.LocationId)
        {
            return Result<CateringRecipe>.Failure("That recipe is not on this location.", CateringFailureCodes.InvalidRequest);
        }
        row.Name = name;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        var previous = await db.PrepItems.Where(x => x.RecipeId == row.Id).ToListAsync(ct);
        db.PrepItems.RemoveRange(previous);
        for (var i = 0; i < prep.Count; i++)
        {
            var (source, _) = prep[i];
            db.PrepItems.Add(new CateringPrepItemRow
            {
                Id = Guid.NewGuid(),
                RecipeId = row.Id,
                StationId = source.StationId,
                Name = source.Name,
                QuantityPerUnit = source.QuantityPerUnit,
                Unit = source.Unit,
                SortOrder = i,
            });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        var stitched = await StitchAsync([row], ct);
        return Result<CateringRecipe>.Success(stitched[0]);
    }

    public async Task<Result<IReadOnlyList<CateringKitchenStop>>> KitchenDayAsync(DateOnly day, CancellationToken ct = default)
    {
        if (day == default)
            return Result<IReadOnlyList<CateringKitchenStop>>.Failure("A day is required.", CateringFailureCodes.InvalidRequest);
        var jobs = new List<CateringFulfillmentRow>();
        foreach (var (locationId, start, end) in await LocalDaysAsync(day, ct))
        {
            jobs.AddRange(await db.Fulfillments.AsNoTracking()
                .Where(x => x.LocationId == locationId && x.KitchenReadyAt >= start && x.KitchenReadyAt < end
                    && CateringJobStatuses.Kitchen.Contains(x.Status))
                .ToListAsync(ct));
        }
        jobs = jobs.OrderBy(x => x.KitchenReadyAt).ThenBy(x => x.Venue).ToList();
        if (jobs.Count == 0)
            return Result<IReadOnlyList<CateringKitchenStop>>.Success([]);
        var ids = jobs.Select(x => x.Id).ToList();
        var lines = await LinesAsync(ids, ct);
        var locationIds = jobs.Select(x => x.LocationId).Distinct().ToList();
        var recipes = await StitchAsync(
            await db.Recipes.AsNoTracking().Where(x => locationIds.Contains(x.LocationId)).ToListAsync(ct),
            ct);
        // Sprint 9.1 to 9.4: the checks, the kitchen sheet's last print and what changed since, the labels, and the client.
        var checks = await db.PrepChecks.AsNoTracking().Where(x => ids.Contains(x.FulfillmentId)).ToListAsync(ct);
        var prints = await db.PaperPrints.AsNoTracking()
            .Where(x => ids.Contains(x.FulfillmentId) && x.Kind == CateringDocumentKinds.BeoKitchen)
            .ToDictionaryAsync(x => x.FulfillmentId, x => x.Revision, ct);
        var revisions = await RevisionsAfterAsync(prints, ct);
        var labelled = await db.Documents.AsNoTracking()
            .Where(x => x.FulfillmentId != null && ids.Contains(x.FulfillmentId.Value) && x.Kind == CateringDocumentKinds.Label && x.VoidedAt == null)
            .Select(x => new { FulfillmentId = x.FulfillmentId!.Value, x.Revision })
            .ToListAsync(ct);
        var clients = await ClientsAsync(jobs, ct);
        var stops = jobs.Select(job =>
        {
            var jobLines = lines.Where(x => x.FulfillmentId == job.Id).OrderBy(x => x.SortOrder).Select(MapLine).ToList();
            var here = recipes.Where(x => x.LocationId == job.LocationId).ToList();
            var tasks = CateringProduction.Expand(jobLines, here);
            var needs = CateringEventNotes.NeedsOf(job.DietaryNeeds);
            int? printed = prints.TryGetValue(job.Id, out var at) ? at : null;
            return new CateringKitchenStop(
                job.Id,
                job.Venue,
                job.ServiceStyle,
                job.GuestCount,
                job.Status,
                job.Revision,
                job.Version,
                job.KitchenReadyAt,
                job.DeliverByAt,
                job.DietaryNotes,
                tasks,
                job.LocationId,
                needs,
                clients.GetValueOrDefault(job.Id).Client,
                ChecksOf(tasks, checks.Where(x => x.FulfillmentId == job.Id)),
                printed,
                CateringKitchenWords.ChangedSincePrinted(printed, revisions.Where(r => r.FulfillmentId == job.Id).Select(r => r.Entry)),
                CateringKitchenWords.AllergenBand(needs),
                labelled.Any(x => x.FulfillmentId == job.Id && x.Revision == job.Revision));
        }).ToList();
        return Result<IReadOnlyList<CateringKitchenStop>>.Success(stops);
    }

    public async Task<Result<IReadOnlyList<CateringDriverStop>>> DriverDayAsync(DateOnly day, string? driverId = null, CancellationToken ct = default)
    {
        if (day == default)
            return Result<IReadOnlyList<CateringDriverStop>>.Failure("A day is required.", CateringFailureCodes.InvalidRequest);
        var jobs = new List<CateringFulfillmentRow>();
        foreach (var (locationId, start, end) in await LocalDaysAsync(day, ct))
        {
            jobs.AddRange(await db.Fulfillments.AsNoTracking()
                .Where(x => x.LocationId == locationId && x.DeliverByAt >= start && x.DeliverByAt < end
                    && CateringJobStatuses.Operations.Contains(x.Status))
                .ToListAsync(ct));
        }
        // Sprint 9.5: the stop order staff set first, then pickup time; a driver's phone shows only their own stops.
        jobs = jobs.Where(x => CateringProduction.OnDriverRoute(x.ServiceStyle))
            .Where(x => driverId is null || x.DriverId == driverId)
            .OrderBy(x => x.StopOrder ?? int.MaxValue)
            .ThenBy(x => x.DriverPickupAt)
            .ThenBy(x => x.DeliverByAt)
            .ThenBy(x => x.Venue)
            .ToList();
        if (jobs.Count == 0)
            return Result<IReadOnlyList<CateringDriverStop>>.Success([]);
        var ids = jobs.Select(x => x.Id).ToList();
        var lines = await LinesAsync(ids, ct);
        var proofs = await db.DeliveryProofs.AsNoTracking()
            .Where(x => ids.Contains(x.FulfillmentId) && x.VoidedAt == null)
            .ToListAsync(ct);
        var clients = await ClientsAsync(jobs, ct);
        var zoneIds = jobs.Where(x => x.DeliveryZoneId != null).Select(x => x.DeliveryZoneId!.Value).Distinct().ToList();
        var zoneNames = await db.DeliveryZones.AsNoTracking().Where(x => zoneIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.Name, ct);
        var stops = jobs.Select(job => new CateringDriverStop(
            job.Id,
            job.Venue,
            job.ServiceStyle,
            job.GuestCount,
            job.Status,
            job.Revision,
            job.Version,
            job.DriverPickupAt,
            job.DeliverByAt,
            // The kitchen note is the kitchen's (Sprint 2.5); the driver sees the driver and setup note.
            null,
            lines.Where(x => x.FulfillmentId == job.Id).OrderBy(x => x.SortOrder).Select(MapLine).ToList(),
            proofs.Where(x => x.FulfillmentId == job.Id).Select(MapProof).FirstOrDefault(),
            job.LocationId,
            job.DriverNote,
            clients.GetValueOrDefault(job.Id).Client,
            clients.GetValueOrDefault(job.Id).Contact,
            clients.GetValueOrDefault(job.Id).Phone,
            job.DeliveryZoneId is Guid zone ? zoneNames.GetValueOrDefault(zone) : null,
            job.DriverId,
            job.DriverName,
            job.Vehicle,
            job.StopOrder,
            Utc(job.OnMyWayAt),
            Utc(job.ArrivedAt))).ToList();
        return Result<IReadOnlyList<CateringDriverStop>>.Success(stops);
    }

    public async Task<Result<CateringDeliveryProof>> RecordProofAsync(Guid fulfillmentId, RecordCateringProofCommand command, CancellationToken ct = default)
    {
        var received = command.ReceivedBy?.Trim() ?? "";
        if (received.Length == 0)
            return Result<CateringDeliveryProof>.Failure("Proof of delivery needs the name of the person who received it.", CateringFailureCodes.InvalidRequest);
        // Sprint 9.6: the temperatures are safe or carry a note; the photo and signature are this business's own uploads.
        if (CateringFoodSafety.Refusal(command.ColdTempF, command.HotTempF, Blank(command.TempNote)) is { } unsafeFood)
            return Result<CateringDeliveryProof>.Failure(unsafeFood, CateringFailureCodes.InvalidRequest);
        if ((KeyRefusal(command.PhotoKey, "proof", "photo") ?? KeyRefusal(command.SignatureKey, "signature", "signature")) is { } badKey)
            return Result<CateringDeliveryProof>.Failure(badKey, CateringFailureCodes.InvalidRequest);
        var now = clock.GetUtcNow().UtcDateTime;
        if (CateringStopSteps.Happened(command.DeliveredAt, now, out var deliveredAt) is { } badTime)
            return Result<CateringDeliveryProof>.Failure(badTime, CateringFailureCodes.InvalidRequest);
        var job = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (job is null)
            return Result<CateringDeliveryProof>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var refusal = CateringProduction.ProofRefusal(job.Status, job.ServiceStyle);
        if (refusal is not null)
            return Result<CateringDeliveryProof>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        if (await db.DeliveryProofs.AnyAsync(x => x.FulfillmentId == fulfillmentId && x.VoidedAt == null, ct))
            return Result<CateringDeliveryProof>.Failure("That job already has a delivery proof. Void it before recording another.", CateringFailureCodes.InvalidRequest);

        var zone = await db.Locations.AsNoTracking().Where(x => x.Id == job.LocationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct);
        if (CateringJobCompletion.CompletesAt(zone, deliveredAt) is not { } completesAt)
            return Result<CateringDeliveryProof>.Failure(
                "Set this location's time zone in Settings before recording a delivery.", CateringFailureCodes.InvalidRequest);
        var row = new CateringDeliveryProofRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = fulfillmentId,
            ReceivedBy = received,
            Note = Blank(command.Note),
            DeliveredAt = deliveredAt,
            CreatedAt = now,
            PhotoKey = Blank(command.PhotoKey),
            SignatureKey = Blank(command.SignatureKey),
            ColdTempF = command.ColdTempF,
            HotTempF = command.HotTempF,
            TempNote = Blank(command.TempNote),
            RecordedBy = Blank(command.RecordedBy),
        };
        db.DeliveryProofs.Add(row);
        // 1.3: the proof sets Delivered (the revision does not change) and, in the request's transaction, schedules the job's one
        // completion step for the start of the next local day.
        job.Status = CateringJobStatuses.Delivered;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "uq_delivery_proofs_live",
        })
        {
            return Result<CateringDeliveryProof>.Failure("That job already has a delivery proof. Void it before recording another.", CateringFailureCodes.InvalidRequest);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result<CateringDeliveryProof>.Failure("That job changed while the proof was recorded. Open it again.", CateringFailureCodes.Conflict);
        }
        await scheduler.ScheduleAsync(CateringJobCompletion.JobKind, new CateringJobCompletion.Payload(fulfillmentId),
            new DateTimeOffset(completesAt, TimeSpan.Zero), CateringJobCompletion.DedupeKey(fulfillmentId), ct);
        return Result<CateringDeliveryProof>.Success(MapProof(row));
    }

    public async Task<Result<CateringDeliveryProof>> VoidProofAsync(Guid proofId, VoidCateringProofCommand command, CancellationToken ct = default)
    {
        var reason = command.Reason?.Trim() ?? "";
        if (reason.Length == 0)
            return Result<CateringDeliveryProof>.Failure("A void reason is required.", CateringFailureCodes.InvalidRequest);
        var actor = command.VoidedBy?.Trim() ?? "";
        if (actor.Length == 0)
            return Result<CateringDeliveryProof>.Failure("A void needs the person who voided it.", CateringFailureCodes.InvalidRequest);
        var row = await db.DeliveryProofs.FirstOrDefaultAsync(x => x.Id == proofId, ct);
        if (row is null)
            return Result<CateringDeliveryProof>.Failure("That proof does not exist.", CateringFailureCodes.NotFound);
        if (row.VoidedAt is not null)
            return Result<CateringDeliveryProof>.Failure("That proof is already voided.", CateringFailureCodes.InvalidRequest);
        var job = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == row.FulfillmentId, ct);
        if (job?.Status == CateringJobStatuses.Completed)
            return Result<CateringDeliveryProof>.Failure("A completed job's proof cannot be voided.", CateringFailureCodes.InvalidRequest);
        row.VoidedAt = clock.GetUtcNow().UtcDateTime;
        row.VoidReason = reason;
        row.VoidedBy = actor;
        // 1.3: the job goes back to Out for delivery (the revision does not change) and its pending completion step is removed, so a
        // new proof can be recorded and schedules completion again.
        if (job?.Status == CateringJobStatuses.Delivered) job.Status = CateringJobStatuses.OutForDelivery;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Result<CateringDeliveryProof>.Failure("That job changed while the proof was voided. Open it again.", CateringFailureCodes.Conflict);
        }
        if (job is not null) await scheduler.CancelAsync(CateringJobCompletion.JobKind, CateringJobCompletion.DedupeKey(job.Id), ct);
        return Result<CateringDeliveryProof>.Success(MapProof(row));
    }

    private async Task<List<CateringRecipe>> StitchAsync(IReadOnlyList<CateringRecipeRow> recipes, CancellationToken ct)
    {
        var ids = recipes.Select(x => x.Id).ToList();
        var prep = await db.PrepItems.AsNoTracking().Where(x => ids.Contains(x.RecipeId)).OrderBy(x => x.SortOrder).ToListAsync(ct);
        var stationIds = prep.Select(x => x.StationId).Distinct().ToList();
        var stations = await db.Stations.AsNoTracking().Where(x => stationIds.Contains(x.Id)).ToListAsync(ct);
        var stationById = stations.ToDictionary(x => x.Id);
        return recipes.Select(recipe => new CateringRecipe(
            recipe.Id,
            recipe.LocationId,
            recipe.CateringItemId,
            recipe.Name,
            prep.Where(x => x.RecipeId == recipe.Id).Select(item =>
            {
                var station = stationById[item.StationId];
                return new CateringPrepItem(item.Id, item.StationId, station.Name, station.SortOrder, item.Name, item.QuantityPerUnit, item.Unit, item.SortOrder);
            }).ToList())).ToList();
    }

    private async Task<List<CateringFulfillmentLineRow>> LinesAsync(List<Guid> fulfillmentIds, CancellationToken ct) =>
        // The kitchen makes included and internal lines; an optional line only once the client adds it (Sprint 2.4).
        await db.FulfillmentLines.AsNoTracking().Where(x => fulfillmentIds.Contains(x.FulfillmentId) && x.Status != "optional").ToListAsync(ct);

    /// <summary>
    /// The local day <paramref name="day"/> at each location, in its own time zone (1.1). A location with no zone set has no local
    /// day and contributes nothing; its boards ask for the zone instead.
    /// </summary>
    private async Task<List<(Guid LocationId, DateTime Start, DateTime End)>> LocalDaysAsync(DateOnly day, CancellationToken ct)
    {
        var zoned = await db.Locations.AsNoTracking().Where(x => x.TimeZone != null).Select(x => new { x.Id, x.TimeZone }).ToListAsync(ct);
        return zoned
            .Where(x => CateringTime.IsValidZone(x.TimeZone))
            .Select(x =>
            {
                var (start, end) = CateringTime.LocalDay(day, CateringTime.Zone(x.TimeZone!));
                return (x.Id, start, end);
            })
            .ToList();
    }

    private static CateringLine MapLine(CateringFulfillmentLineRow row) => CateringJobRepository.ToLine(row);

    private static CateringStation MapStation(CateringStationRow row) => new(row.Id, row.LocationId, row.Name, row.SortOrder);

    private static CateringDeliveryProof MapProof(CateringDeliveryProofRow row) => new(
        row.Id, row.FulfillmentId, row.ReceivedBy, row.Note, Utc(row.DeliveredAt), row.VoidedAt, row.VoidReason, row.VoidedBy,
        row.PhotoKey, row.SignatureKey, row.ColdTempF, row.HotTempF, row.TempNote);

    private static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? Utc(DateTime? value) => value is DateTime at ? Utc(at) : null;

    /// <summary>A file key must be one this business uploaded for that purpose (P1.5).</summary>
    private string? KeyRefusal(string? key, string purpose, string what)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        return db.ActiveBusinessId is Guid business && GeekApplication.Storage.CateringFileKeys.Owns(business, key.Trim(), out var found) && found == purpose
            ? null
            : $"That {what} was not uploaded for this business.";
    }

    private static string? Blank(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
