using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// Sprint 8: the calendar (jobs, open quotes' holds and each day against its caps), party rooms and the room a job holds, and what the
/// papers need (pack defaults, item equipment, the revision's changes).
/// </summary>
public sealed partial class CateringJobRepository
{
    /// <summary>
    /// The calendar for a location from one local day to another (8.1, 8.2). Days count jobs and guests the way the capacity meter does,
    /// cancelled jobs aside; quote holds never count.
    /// </summary>
    public async Task<Result<CateringCalendar>> CalendarAsync(Guid locationId, DateOnly from, DateOnly to, CancellationToken ct = default)
    {
        if (CateringCalendarRange.Check(locationId, from, to) is { } refusal)
            return Result<CateringCalendar>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == locationId, ct);
        if (location is null) return Result<CateringCalendar>.Failure("That location does not exist.", CateringFailureCodes.NotFound);
        if (string.IsNullOrWhiteSpace(location.TimeZone))
            return Result<CateringCalendar>.Failure("Set this location's time zone in Settings first.", CateringFailureCodes.InvalidRequest);
        var zone = CateringTime.Zone(location.TimeZone);
        var start = CateringTime.LocalDay(from, zone).StartUtc;
        var end = CateringTime.LocalDay(to, zone).EndUtc;

        var rows = await db.Fulfillments.AsNoTracking()
            .Where(x => x.LocationId == locationId && x.DeliverByAt >= start && x.DeliverByAt < end)
            .OrderBy(x => x.DeliverByAt)
            .ToListAsync(ct);
        var names = await NamesAsync(rows.Select(x => x.AccountGoCustomerId), rows.Select(x => x.AccountGoContactId), ct);
        var rooms = await db.Rooms.AsNoTracking().Where(x => x.LocationId == locationId).OrderBy(x => x.Name).ToListAsync(ct);
        var roomNames = rooms.ToDictionary(x => x.Id, x => x.Name);
        var jobs = rows.Select(x => new CateringCalendarJob(
            x.Id, x.LocationId, NameOf(names.Customers, x.AccountGoCustomerId), NameOf(names.Contacts, x.AccountGoContactId), x.Channel,
            x.ServiceStyle, x.GuestCount, x.Venue, x.Status, x.Revision, Utc(x.KitchenReadyAt), Utc(x.DeliverByAt), Utc(x.ServeEndAt), x.RoomId,
            x.RoomId is Guid room ? roomNames.GetValueOrDefault(room) : null)).ToList();

        var settings = CateringOrderingSettings.FromJson(location.Ordering);
        var days = new List<CateringCalendarDay>();
        for (var day = from; day <= to; day = day.AddDays(1))
        {
            var due = jobs.Where(j => j.Status != CateringJobStatuses.Cancelled && CateringTime.LocalDate(j.DeliverByAt, zone) == day).ToList();
            var blocked = settings.BlockedOn(day);
            days.Add(new CateringCalendarDay(day, due.Count, due.Sum(j => j.GuestCount), location.DailyJobCap, location.DailyGuestCap,
                blocked?.Reason, blocked?.CloseOnline ?? false));
        }

        var quotes = await ListQuotesAsync(ct);
        var holds = (quotes.Value ?? [])
            .Where(q => q.LocationId == locationId && CateringCalendarRange.Holds(q.Stage))
            .Select(q => (Quote: q, Date: q.DeliverByAt is DateTime at ? CateringTime.LocalDate(Utc(at), zone) : q.EventDate))
            .Where(x => x.Date is DateOnly d && d >= from && d <= to)
            .Select(x => new CateringCalendarHold(x.Quote.Id, x.Quote.AccountName, x.Quote.ContactName, x.Quote.GuestCount, x.Date!.Value,
                x.Quote.DeliverByAt is DateTime at ? Utc(at) : null, x.Quote.Stage))
            .OrderBy(h => h.Date).ThenBy(h => h.DeliverByAt)
            .ToList();

        return Result<CateringCalendar>.Success(new CateringCalendar(locationId, location.TimeZone, from, to, days, jobs, holds,
            rooms.Select(ToRoom).ToList()));
    }

    /// <summary>Settings › Rooms (8.4): every room, or a location's.</summary>
    public async Task<Result<IReadOnlyList<CateringRoom>>> ListRoomsAsync(Guid? locationId, CancellationToken ct = default)
    {
        var query = db.Rooms.AsNoTracking();
        if (locationId is Guid id) query = query.Where(x => x.LocationId == id);
        var rows = await query.OrderBy(x => x.Name).ToListAsync(ct);
        return Result<IReadOnlyList<CateringRoom>>.Success(rows.Select(ToRoom).ToList());
    }

    /// <summary>A new room (no id), or a room's name, seats and whether it is offered. A room's location never changes.</summary>
    public async Task<Result<CateringRoom>> SaveRoomAsync(Guid? id, SaveCateringRoomCommand command, CancellationToken ct = default)
    {
        if (CateringRooms.Check(command) is { } refusal) return Result<CateringRoom>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var name = command.Name.Trim();
        CateringRoomRow? row = null;
        if (id is Guid roomId)
        {
            row = await db.Rooms.FirstOrDefaultAsync(x => x.Id == roomId, ct);
            if (row is null) return Result<CateringRoom>.Failure("That room does not exist.", CateringFailureCodes.NotFound);
            if (row.LocationId != command.LocationId)
                return Result<CateringRoom>.Failure("A room stays at its location.", CateringFailureCodes.InvalidRequest);
        }
        else if (!await db.Locations.AsNoTracking().AnyAsync(x => x.Id == command.LocationId, ct))
        {
            return Result<CateringRoom>.Failure("That location does not exist.", CateringFailureCodes.NotFound);
        }
        var others = await db.Rooms.AsNoTracking().Where(x => x.LocationId == command.LocationId && x.Id != id).Select(x => x.Name).ToListAsync(ct);
        if (others.Any(x => string.Equals(x.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            return Result<CateringRoom>.Failure($"This location already has a room called {name}.", CateringFailureCodes.InvalidRequest);
        if (row is null)
        {
            row = new CateringRoomRow { Id = Guid.NewGuid(), LocationId = command.LocationId, CreatedAt = DateTime.UtcNow };
            db.Rooms.Add(row);
        }
        row.Name = name;
        row.Capacity = command.Capacity;
        row.Active = command.Active;
        await db.SaveChangesAsync(ct);
        return Result<CateringRoom>.Success(ToRoom(row));
    }

    /// <summary>
    /// The room picker for a job (8.4): each room at its location, available, held or taken by another job at the same time, and whether
    /// the job has more guests than it seats.
    /// </summary>
    public async Task<Result<IReadOnlyList<CateringRoomChoice>>> RoomChoicesAsync(Guid jobId, CancellationToken ct = default)
    {
        var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (job is null) return Result<IReadOnlyList<CateringRoomChoice>>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var (start, end) = CateringRooms.Window(Utc(job.DeliverByAt), Utc(job.ServeEndAt));
        var rooms = await db.Rooms.AsNoTracking().Where(x => x.LocationId == job.LocationId).OrderBy(x => x.Name).ToListAsync(ct);
        var uses = await RoomUsesAsync(job.LocationId, job.Id, start, end, ct);
        var choices = rooms.Select(room =>
        {
            var clash = CateringRooms.Clash(start, end, uses.Where(u => u.RoomId == room.Id).Select(u => u.Use));
            var state = clash is null ? CateringRooms.Available : clash.Held ? CateringRooms.Held : CateringRooms.Taken;
            return new CateringRoomChoice(room.Id, room.Name, room.Capacity, room.Active, state, clash?.JobId, clash?.Name, job.GuestCount > room.Capacity);
        }).ToList();
        return Result<IReadOnlyList<CateringRoomChoice>>.Success(choices);
    }

    /// <summary>
    /// The room a party-room job holds (8.4). Another job in the room at the same time, or more guests than it seats, warns; continuing
    /// takes a reason, kept with the revision the change makes. Null frees the room.
    /// </summary>
    public async Task<CateringJobWrite> SetJobRoomAsync(Guid jobId, uint version, SetCateringJobRoomCommand command, CancellationToken ct = default)
    {
        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (row is null) return CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound);
        if (command.RoomId is not null && row.ServiceStyle != CateringServiceStyles.PartyRoom)
            return CateringJobWrite.Fail("Only a party-room job holds a room.", CateringFailureCodes.InvalidRequest);
        if (row.Status == CateringJobStatuses.Cancelled)
            return CateringJobWrite.Fail("A cancelled job holds no room.", CateringFailureCodes.InvalidRequest);
        var reason = BlankToNull(command.OverrideReason);
        if (reason is { Length: > CateringOrderWarnings.ReasonMax })
            return CateringJobWrite.Fail("A reason is at most 500 characters.", CateringFailureCodes.InvalidRequest);
        if (row.RoomId == command.RoomId) return CateringJobWrite.Ok((await LoadJobAsync(jobId, ct))!);

        var previous = row.RoomId is Guid was ? await db.Rooms.AsNoTracking().FirstOrDefaultAsync(x => x.Id == was, ct) : null;
        CateringRoomRow? room = null;
        var changes = new List<CateringFieldChange>();
        if (command.RoomId is Guid roomId)
        {
            room = await db.Rooms.AsNoTracking().FirstOrDefaultAsync(x => x.Id == roomId && x.LocationId == row.LocationId, ct);
            if (room is null) return CateringJobWrite.Fail("That room is not at this job's location.", CateringFailureCodes.InvalidRequest);
            if (!room.Active) return CateringJobWrite.Fail($"{room.Name} is not offered. Turn it on in Settings › Rooms first.", CateringFailureCodes.InvalidRequest);
            var location = await db.Locations.AsNoTracking().FirstAsync(x => x.Id == row.LocationId, ct);
            var zone = CateringTime.Zone(location.TimeZone ?? "UTC");
            var (start, end) = CateringRooms.Window(Utc(row.DeliverByAt), Utc(row.ServeEndAt));
            var uses = await RoomUsesAsync(row.LocationId, row.Id, start, end, ct);
            var warnings = CateringRooms.Warnings(ToRoom(room), row.GuestCount, start, end, uses.Where(u => u.RoomId == room.Id).Select(u => u.Use), zone);
            if (warnings.Count > 0 && reason is null)
                return CateringJobWrite.Fail(CateringOrderWarnings.NeedsReason(warnings), CateringFailureCodes.InvalidRequest);
            if (warnings.Count > 0)
                changes.Add(new CateringFieldChange(CateringFieldChanges.Override, "Continued anyway", string.Join(" ", warnings.Select(w => w.Message)), reason));
        }
        changes.Insert(0, new CateringFieldChange("room", "Room", previous?.Name, room?.Name));

        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.RoomId = room?.Id;
        row.Revision += 1;
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = row.Id,
            Revision = row.Revision,
            Summary = string.Join(" ", changes.Select(CateringFieldChanges.Text)),
            CreatedAt = DateTime.UtcNow,
            Changes = CateringFieldChanges.ToJson(changes),
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await LoadJobAsync(jobId, ct);
            return current is null
                ? CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound)
                : CateringJobWrite.Stale(current);
        }
        return CateringJobWrite.Ok((await LoadJobAsync(jobId, ct))!);
    }

    /// <summary>Every other job at the location using a room in the window, with whether it only holds it.</summary>
    private async Task<List<(Guid RoomId, CateringRoomUse Use)>> RoomUsesAsync(Guid locationId, Guid jobId, DateTime start, DateTime end, CancellationToken ct)
    {
        // A job's room window starts at deliver-by, so any job that overlaps has its deliver-by before the window ends and within a day of
        // its start (serve-end is never more than a day after deliver-by on a party room; the overlap test below is exact).
        var from = start.AddDays(-1);
        var rows = await db.Fulfillments.AsNoTracking()
            .Where(x => x.LocationId == locationId && x.Id != jobId && x.RoomId != null && x.DeliverByAt >= from && x.DeliverByAt < end)
            .ToListAsync(ct);
        var names = await NamesAsync(rows.Select(x => x.AccountGoCustomerId), rows.Select(x => x.AccountGoContactId), ct);
        return rows
            .Where(x => CateringRooms.Uses(x.Status))
            .Select(x =>
            {
                var (s, e) = CateringRooms.Window(Utc(x.DeliverByAt), Utc(x.ServeEndAt));
                var name = NameOf(names.Customers, x.AccountGoCustomerId) ?? NameOf(names.Contacts, x.AccountGoContactId) ?? x.Venue;
                return (x.RoomId!.Value, new CateringRoomUse(x.Id, name, s, e, CateringRooms.OnlyHolds(x.Status, x.AwaitingAcceptance, x.HoldExpiresAt)));
            })
            .ToList();
    }

    /// <summary>A job that leaves the party-room style frees its room (8.4): the change joins the update's revision.</summary>
    private async Task<CateringFieldChange?> RoomFreedAsync(CateringFulfillmentRow row, string serviceStyle, CancellationToken ct)
    {
        if (row.RoomId is not Guid roomId || serviceStyle == CateringServiceStyles.PartyRoom) return null;
        var name = await db.Rooms.AsNoTracking().Where(x => x.Id == roomId).Select(x => x.Name).FirstOrDefaultAsync(ct);
        row.RoomId = null;
        return new CateringFieldChange("room", "Room", name, null);
    }

    /// <summary>
    /// A party-room job's room warnings when a save moves its time or changes its guests (8.4). Nothing to warn about when the time and
    /// guests stay as they were, so an unrelated save never asks for a reason.
    /// </summary>
    private async Task<List<CateringOrderWarning>> RoomWarningsAsync(CateringFulfillmentRow row, UpdateCateringJobCommand command, CancellationToken ct)
    {
        if (row.RoomId is not Guid roomId || command.ServiceStyle != CateringServiceStyles.PartyRoom) return [];
        var moved = Utc(command.DeliverByAt) != Utc(row.DeliverByAt) || Utc(command.ServeEndAt) != Utc(row.ServeEndAt);
        if (!moved && command.GuestCount == row.GuestCount) return [];
        var room = await db.Rooms.AsNoTracking().FirstOrDefaultAsync(x => x.Id == roomId, ct);
        if (room is null) return [];
        var location = await db.Locations.AsNoTracking().FirstAsync(x => x.Id == row.LocationId, ct);
        var (start, end) = CateringRooms.Window(Utc(command.DeliverByAt), Utc(command.ServeEndAt));
        var uses = await RoomUsesAsync(row.LocationId, row.Id, start, end, ct);
        var warnings = CateringRooms.Warnings(ToRoom(room), command.GuestCount, start, end, uses.Where(u => u.RoomId == roomId).Select(u => u.Use),
            CateringTime.Zone(location.TimeZone ?? "UTC"));
        // Too many guests only warns when the guest count is what changed.
        return command.GuestCount == row.GuestCount ? warnings.Where(w => w.Code != CateringOrderWarnings.RoomCapacity).ToList() : warnings;
    }

    /// <summary>Settings › Papers (8.5): what each service style always takes.</summary>
    public async Task<Result<CateringPackDefaults>> PackDefaultsAsync(CancellationToken ct = default)
    {
        var json = db.ActiveBusinessId is Guid id
            ? await db.Businesses.AsNoTracking().Where(x => x.Id == id).Select(x => x.PackDefaults).FirstOrDefaultAsync(ct)
            : null;
        return Result<CateringPackDefaults>.Success(CateringPackList.DefaultsFromJson(json));
    }

    public async Task<Result<CateringPackDefaults>> UpdatePackDefaultsAsync(CateringPackDefaults command, CancellationToken ct = default)
    {
        if (CateringPackList.CheckDefaults(command) is { } refusal)
            return Result<CateringPackDefaults>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var row = db.ActiveBusinessId is Guid id ? await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct) : null;
        if (row is null) return Result<CateringPackDefaults>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        row.PackDefaults = CateringPackList.DefaultsToJson(command);
        await db.SaveChangesAsync(ct);
        return Result<CateringPackDefaults>.Success(CateringPackList.DefaultsFromJson(row.PackDefaults));
    }

    /// <summary>An item's equipment (8.5), saved on its own so the menu editor's save never races it.</summary>
    public async Task<Result<IReadOnlyList<CateringEquipment>>> SaveItemEquipmentAsync(Guid itemId, SaveCateringEquipmentCommand command, CancellationToken ct = default)
    {
        if (CateringPackList.CheckEquipment(command.Equipment) is { } refusal)
            return Result<IReadOnlyList<CateringEquipment>>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var row = await db.Items.FirstOrDefaultAsync(x => x.Id == itemId, ct);
        if (row is null) return Result<IReadOnlyList<CateringEquipment>>.Failure("That item does not exist.", CateringFailureCodes.NotFound);
        row.Equipment = CateringPackList.EquipmentToJson(command.Equipment!);
        await db.SaveChangesAsync(ct);
        return Result<IReadOnlyList<CateringEquipment>>.Success(CateringPackList.EquipmentFromJson(row.Equipment));
    }

    /// <summary>What a job's papers need beyond the job (8.5 to 8.8).</summary>
    public async Task<Result<CateringPaperFacts>> PaperFactsAsync(Guid jobId, CancellationToken ct = default)
    {
        var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct);
        if (job is null) return Result<CateringPaperFacts>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var zone = await db.Locations.AsNoTracking().Where(x => x.Id == job.LocationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct);
        var changes = await db.FulfillmentRevisions.AsNoTracking()
            .Where(x => x.FulfillmentId == jobId && x.Revision == job.Revision)
            .Select(x => x.Changes)
            .FirstOrDefaultAsync(ct);
        var itemIds = await db.FulfillmentLines.AsNoTracking().Where(x => x.FulfillmentId == jobId).Select(x => x.CateringItemId).Distinct().ToListAsync(ct);
        var items = await db.Items.AsNoTracking().Where(x => itemIds.Contains(x.Id)).ToListAsync(ct);
        var defaults = await PackDefaultsAsync(ct);
        return Result<CateringPaperFacts>.Success(new CateringPaperFacts(
            zone,
            CateringFieldChanges.Of(changes),
            items.Select(x => new CateringPaperItem(x.Id, x.Name, x.Allergens.ToList(), x.DietaryTags.ToList(), CateringPackList.EquipmentFromJson(x.Equipment))).ToList(),
            defaults.Value!));
    }

    /// <summary>
    /// Today's kitchen and drive rows (9.1, 9.7) for jobs due in the next 48 hours: a kitchen sheet printed before the job's latest
    /// revision (Reprint, with what changed), a delivery with no driver, and no labels for the current revision. A job already past its
    /// deliver-by has its Overdue row instead.
    /// </summary>
    private async Task<List<CateringActionRow>> KitchenAndDriveRowsAsync(Guid? locationId, DateTime now, CancellationToken ct)
    {
        var from = now;
        var until = now.AddHours(48);
        var query = db.Fulfillments.AsNoTracking().Where(x => x.DeliverByAt >= from && x.DeliverByAt < until
            && (x.Status == CateringJobStatuses.Confirmed || x.Status == CateringJobStatuses.InProduction || x.Status == CateringJobStatuses.OutForDelivery));
        if (locationId is Guid only) query = query.Where(x => x.LocationId == only);
        var jobs = await query.OrderBy(x => x.DeliverByAt).ToListAsync(ct);
        if (jobs.Count == 0) return [];
        var ids = jobs.Select(x => x.Id).ToList();
        var prints = await db.PaperPrints.AsNoTracking().Where(x => ids.Contains(x.FulfillmentId) && x.Kind == CateringDocumentKinds.BeoKitchen)
            .ToDictionaryAsync(x => x.FulfillmentId, x => x.Revision, ct);
        var labelled = await db.Documents.AsNoTracking()
            .Where(x => x.FulfillmentId != null && ids.Contains(x.FulfillmentId.Value) && x.Kind == CateringDocumentKinds.Label && x.VoidedAt == null)
            .Select(x => new { FulfillmentId = x.FulfillmentId!.Value, x.Revision })
            .ToListAsync(ct);
        var stale = jobs.Where(x => prints.TryGetValue(x.Id, out var printed) && printed < x.Revision).Select(x => x.Id).ToList();
        var revisions = stale.Count == 0 ? [] : await db.FulfillmentRevisions.AsNoTracking().Where(x => stale.Contains(x.FulfillmentId)).ToListAsync(ct);
        var names = await NamesAsync(jobs.Select(x => x.AccountGoCustomerId), jobs.Select(x => x.AccountGoContactId), ct);
        var rows = new List<CateringActionRow>();
        foreach (var job in jobs)
        {
            var client = NameOf(names.Customers, job.AccountGoCustomerId) ?? NameOf(names.Contacts, job.AccountGoContactId) ?? job.Venue;
            if (prints.TryGetValue(job.Id, out var printed) && printed < job.Revision)
            {
                var entries = revisions.Where(r => r.FulfillmentId == job.Id)
                    .Select(r => new CateringRevisionEntry(r.Revision, r.Summary, r.CreatedAt, r.AuthorId, r.AuthorName, CateringFieldChanges.Of(r.Changes)));
                rows.Add(new CateringActionRow(CateringActionKinds.Reprint, job.Id, job.LocationId, client, job.GuestCount, Utc(job.DeliverByAt), job.Status,
                    job.Version, 0, null, CateringKitchenWords.ChangedSincePrinted(printed, entries) ?? $"Revision {job.Revision} is not printed."));
            }
            if (CateringProduction.OnDriverRoute(job.ServiceStyle) && job.DriverId is null)
                rows.Add(new CateringActionRow(CateringActionKinds.NoDriver, job.Id, job.LocationId, client, job.GuestCount, Utc(job.DeliverByAt), job.Status,
                    job.Version, 0, null, "No driver"));
            if (!labelled.Any(x => x.FulfillmentId == job.Id && x.Revision == job.Revision))
                rows.Add(new CateringActionRow(CateringActionKinds.NoLabels, job.Id, job.LocationId, client, job.GuestCount, Utc(job.DeliverByAt), job.Status,
                    job.Version, 0, null, $"No labels for revision {job.Revision}"));
        }
        return rows;
    }

    private static CateringRoom ToRoom(CateringRoomRow row) => new(row.Id, row.LocationId, row.Name, row.Capacity, row.Active);
}
