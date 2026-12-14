using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// Sprint 10: each account's numbers, an account's orders and Reorder, standing orders that generate their next occurrence on a schedule,
/// and the six reports.
/// </summary>
public sealed partial class CateringJobRepository
{
    /// <summary>Every account's jobs and spend in the last 12 months, its last order's local day and the days since (10.1).</summary>
    public async Task<Result<IReadOnlyList<CateringAccountStats>>> AccountStatsAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var rows = await db.Fulfillments.AsNoTracking()
            .Where(x => x.AccountGoCustomerId != null && x.Status != CateringJobStatuses.Cancelled && x.Status != CateringJobStatuses.Draft)
            .ToListAsync(ct);
        var zones = await ZonesAsync(ct);
        var yearAgo = now.AddDays(-365);
        var recent = rows.Where(x => x.DeliverByAt >= yearAgo && x.DeliverByAt <= now).ToList();
        var money = await MoneyOfAsync(recent, ct);
        IReadOnlyList<CateringAccountStats> stats = rows.GroupBy(x => x.AccountGoCustomerId!).Select(g =>
        {
            var year = g.Where(x => x.DeliverByAt >= yearAgo && x.DeliverByAt <= now).ToList();
            var last = g.Where(x => x.DeliverByAt <= now).MaxBy(x => x.DeliverByAt);
            DateOnly? lastOn = null;
            int? days = null;
            if (last is not null && zones.TryGetValue(last.LocationId, out var zone))
            {
                lastOn = CateringTime.LocalDate(Utc(last.DeliverByAt), zone);
                days = CateringTime.LocalDate(now, zone).DayNumber - lastOn.Value.DayNumber;
            }
            return new CateringAccountStats(g.Key, year.Count, year.Sum(x => money[x.Id].Total), lastOn, days);
        }).ToList();
        return Result<IReadOnlyList<CateringAccountStats>>.Success(stats);
    }

    /// <summary>An account's jobs, newest first, every status (10.2 Orders).</summary>
    public async Task<Result<IReadOnlyList<CateringJobSummary>>> CustomerJobsAsync(string customerId, CancellationToken ct = default)
    {
        var rows = await db.Fulfillments.AsNoTracking().Where(x => x.AccountGoCustomerId == customerId).OrderByDescending(x => x.DeliverByAt).ToListAsync(ct);
        return Result<IReadOnlyList<CateringJobSummary>>.Success(await SummariesAsync(rows, ct));
    }

    /// <summary>
    /// Reorder (10.2): the job copied to a new deliver-by as a new job at revision 1, its other clocks moved by the same amount, at today's
    /// prices. The old job is not touched. A staff order's warnings (lead time, caps, blocked day) still need a reason.
    /// </summary>
    public async Task<Result<CateringJob>> ReorderAsync(Guid jobId, CateringReorderCommand command, CancellationToken ct = default)
    {
        var source = await LoadJobAsync(jobId, ct);
        if (source is null) return Result<CateringJob>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        if (source.CustomerId is null) return Result<CateringJob>.Failure("That job has no customer to reorder for.", CateringFailureCodes.InvalidRequest);
        if (command.DeliverByAt == default) return Result<CateringJob>.Failure("Choose the new deliver-by.", CateringFailureCodes.InvalidRequest);
        var shift = Utc(command.DeliverByAt) - Utc(source.DeliverByAt);
        var template = TemplateOf(source);
        var order = EventOf(source.LocationId, source.CustomerId, source.ContactId, template, Utc(command.DeliverByAt)) with
        {
            KitchenReadyAt = Utc(source.KitchenReadyAt) + shift,
            DriverPickupAt = Utc(source.DriverPickupAt) + shift,
            ServeEndAt = Utc(source.ServeEndAt) + shift,
            Charges = source.Charges,
            OverrideReason = command.OverrideReason,
        };
        return await CreateFulfillmentAsync(order, CateringChannels.Phone, $"Reorder of job {CateringStorefront.Number(source.Id)}.", ct);
    }

    /// <summary>An account's standing orders (10.3).</summary>
    public async Task<Result<IReadOnlyList<CateringStandingOrder>>> ListStandingOrdersAsync(string customerId, CancellationToken ct = default)
    {
        var rows = await db.StandingOrders.AsNoTracking().Where(x => x.CustomerId == customerId).OrderBy(x => x.Name).ToListAsync(ct);
        return Result<IReadOnlyList<CateringStandingOrder>>.Success(rows.Select(ToStanding).ToList());
    }

    /// <summary>
    /// A new standing order, its template copied from one of the account's jobs, or a standing order's schedule (10.3). Saving schedules
    /// the generation of the next occurrence: the start of the local day "generate N days ahead" of it. A paused one has nothing pending.
    /// </summary>
    public async Task<Result<CateringStandingOrder>> SaveStandingOrderAsync(Guid? id, SaveCateringStandingOrderCommand command, string? by, CancellationToken ct = default)
    {
        if (CateringStanding.Check(command, out var weekdays, out var time) is { } refusal)
            return Result<CateringStandingOrder>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        CateringStandingOrderRow row;
        if (id is Guid existing)
        {
            var found = await db.StandingOrders.FirstOrDefaultAsync(x => x.Id == existing, ct);
            if (found is null) return Result<CateringStandingOrder>.Failure("That standing order does not exist.", CateringFailureCodes.NotFound);
            row = found;
        }
        else
        {
            if (command.FromJobId is not Guid fromId) return Result<CateringStandingOrder>.Failure("Choose the job to repeat.", CateringFailureCodes.InvalidRequest);
            var source = await LoadJobAsync(fromId, ct);
            if (source is null) return Result<CateringStandingOrder>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
            if (source.CustomerId is null) return Result<CateringStandingOrder>.Failure("That job has no customer.", CateringFailureCodes.InvalidRequest);
            row = new CateringStandingOrderRow
            {
                Id = Guid.NewGuid(), LocationId = source.LocationId, CustomerId = source.CustomerId, ContactId = source.ContactId,
                Template = CateringStanding.TemplateToJson(TemplateOf(source)), CreatedAt = DateTime.UtcNow, CreatedBy = by,
            };
            db.StandingOrders.Add(row);
        }
        var zone = await LocalZoneAsync(row.LocationId, ct);
        if (zone is null) return Result<CateringStandingOrder>.Failure("Set this location's time zone in Settings first.", CateringFailureCodes.InvalidRequest);
        row.Name = command.Name.Trim();
        row.Weekdays = CateringStanding.WeekdaysToJson(weekdays);
        row.LocalTime = time;
        row.GenerateDaysAhead = command.GenerateDaysAhead;
        row.StartsOn = command.StartsOn;
        row.EndsOn = command.EndsOn;
        row.Active = command.Active;
        await ScheduleNextAsync(row, zone, ct);
        await db.SaveChangesAsync(ct);
        return Result<CateringStandingOrder>.Success(ToStanding(row));
    }

    /// <summary>
    /// The scheduled step (10.3): generate the occurrence's job, once, from the template, then schedule the occurrence after it. A paused
    /// standing order, or an occurrence it no longer has, generates nothing.
    /// </summary>
    public async Task GenerateStandingAsync(Guid standingOrderId, DateOnly occurrence, CancellationToken ct = default)
    {
        var row = await db.StandingOrders.FirstOrDefaultAsync(x => x.Id == standingOrderId, ct);
        if (row is null || !row.Active || row.NextOn != occurrence) return;
        var zone = await LocalZoneAsync(row.LocationId, ct);
        var template = CateringStanding.TemplateOf(row.Template);
        if (zone is null || template is null) return;
        var made = await db.Fulfillments.AsNoTracking().AnyAsync(x => x.StandingOrderId == row.Id && x.StandingOccurrence == occurrence, ct);
        if (!made)
        {
            var order = EventOf(row.LocationId, row.CustomerId, row.ContactId, template, CateringStanding.DeliverBy(occurrence, row.LocalTime, zone)) with
            {
                // A standing order is the customer's standing instruction; its warnings are kept with revision 1, not asked about.
                OverrideReason = $"Standing order: {row.Name}",
            };
            var created = await CreateFulfillmentAsync(order, CateringChannels.Phone, $"Standing order: {row.Name}.", ct, (_, fulfillment) =>
            {
                fulfillment.StandingOrderId = row.Id;
                fulfillment.StandingOccurrence = occurrence;
            });
            if (!created.IsSuccess) throw new InvalidOperationException($"The standing order's job was not made: {created.Error}");
        }
        row.LastGeneratedOn = occurrence;
        await ScheduleNextAsync(row, zone, ct, after: occurrence.AddDays(1));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The next occurrence and its one pending generation step; none when paused or past its end.</summary>
    private async Task ScheduleNextAsync(CateringStandingOrderRow row, TimeZoneInfo zone, CancellationToken ct, DateOnly? after = null)
    {
        var now = DateTime.UtcNow;
        var today = CateringTime.LocalDate(now, zone);
        var from = after ?? today;
        if (row.LastGeneratedOn is DateOnly last && last >= from) from = last.AddDays(1);
        var next = row.Active ? CateringStanding.NextOccurrence(from, CateringStanding.WeekdaysOf(row.Weekdays), row.StartsOn, row.EndsOn) : null;
        // An occurrence whose time today has passed is not generated.
        if (next == today && CateringStanding.DeliverBy(today, row.LocalTime, zone) <= now)
            next = CateringStanding.NextOccurrence(today.AddDays(1), CateringStanding.WeekdaysOf(row.Weekdays), row.StartsOn, row.EndsOn);
        row.NextOn = next;
        if (Scheduler() is not { } scheduler) return;
        if (next is DateOnly occurrence)
            await scheduler.ScheduleAsync(CateringStanding.JobKind, new CateringStanding.Payload(row.Id, occurrence),
                new DateTimeOffset(CateringStanding.GenerateAt(occurrence, row.GenerateDaysAhead, zone, now), TimeSpan.Zero), CateringStanding.DedupeKey(row.Id), ct);
        else
            await scheduler.CancelAsync(CateringStanding.JobKind, CateringStanding.DedupeKey(row.Id), ct);
    }

    /// <summary>What a job orders, as a template for a reorder or a standing order: its lines' quantities (a line that follows the guest
    /// count keeps following it), notes and clocks as minutes from deliver-by.</summary>
    private static CateringStandingTemplate TemplateOf(CateringJob job) => new(
        job.ServiceStyle,
        job.GuestCount,
        job.Venue,
        job.DeliveryZoneId,
        job.DietaryNotes,
        job.EventNotes,
        job.Lines.Select(line => new CateringLineInput(line.CateringItemId, line.FollowsGuests ? null : line.Quantity, null, line.Status, line.Section,
            line.ClientNote, line.KitchenNote,
            line.Choices?.Select(c => new CateringLinePick(c.GroupId, c.Picks.Select(p => p.Id).ToList())).ToList())).ToList(),
        (int)(Utc(job.DeliverByAt) - Utc(job.KitchenReadyAt)).TotalMinutes,
        (int)(Utc(job.DeliverByAt) - Utc(job.DriverPickupAt)).TotalMinutes,
        (int)(Utc(job.ServeEndAt) - Utc(job.DeliverByAt)).TotalMinutes);

    private static CateringEventCommand EventOf(Guid locationId, string customerId, string? contactId, CateringStandingTemplate t, DateTime deliverBy) => new(
        locationId, null, null, null, null, null, null, t.ServiceStyle, t.GuestCount, t.Venue, t.DietaryNotes,
        deliverBy.AddMinutes(-t.KitchenReadyMinutesBefore), deliverBy.AddMinutes(-t.DriverPickupMinutesBefore), deliverBy, deliverBy.AddMinutes(t.ServeEndMinutesAfter),
        t.Lines, t.DeliveryZoneId, customerId, contactId, t.EventNotes);

    private static CateringStandingOrder ToStanding(CateringStandingOrderRow row)
    {
        var template = CateringStanding.TemplateOf(row.Template);
        return new CateringStandingOrder(row.Id, row.LocationId, row.CustomerId, row.ContactId, row.Name,
            CateringStanding.WeekdaysOf(row.Weekdays).Select(d => d.ToString()).ToList(), row.LocalTime.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture),
            row.GenerateDaysAhead, row.StartsOn, row.EndsOn, row.Active, row.NextOn, row.LastGeneratedOn,
            template?.GuestCount ?? 0, template?.ServiceStyle ?? "", template?.Venue ?? "", template?.Lines.Count ?? 0);
    }

    private async Task<TimeZoneInfo?> LocalZoneAsync(Guid locationId, CancellationToken ct)
    {
        var zone = await db.Locations.AsNoTracking().Where(x => x.Id == locationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct);
        return CateringTime.IsValidZone(zone) ? CateringTime.Zone(zone!) : null;
    }

    private async Task<Dictionary<Guid, TimeZoneInfo>> ZonesAsync(CancellationToken ct) =>
        (await db.Locations.AsNoTracking().Where(x => x.TimeZone != null).Select(x => new { x.Id, x.TimeZone }).ToListAsync(ct))
            .Where(x => CateringTime.IsValidZone(x.TimeZone))
            .ToDictionary(x => x.Id, x => CateringTime.Zone(x.TimeZone!));

    private async Task<IReadOnlyList<CateringJobSummary>> SummariesAsync(List<CateringFulfillmentRow> rows, CancellationToken ct)
    {
        var names = await NamesAsync(rows.Select(x => x.AccountGoCustomerId), rows.Select(x => x.AccountGoContactId), ct);
        var money = await MoneyOfAsync(rows, ct);
        var now = DateTime.UtcNow;
        return rows.Select(row =>
        {
            var (total, balance) = money[row.Id];
            return new CateringJobSummary(row.Id, NameOf(names.Customers, row.AccountGoCustomerId), NameOf(names.Contacts, row.AccountGoContactId), row.Channel,
                row.ServiceStyle, row.GuestCount, row.Venue, row.Status, row.Revision, row.DeliverByAt, row.Version, row.LocationId, total, balance,
                balance > 0 && row.DeliverByAt < now && row.Status != CateringJobStatuses.Cancelled, row.CreatedAt);
        }).ToList();
    }
}

/// <summary>A standing order's generation step came (10.3): make the occurrence's job and schedule the next one.</summary>
public sealed class CateringStandingOrderHandler(GeekRepository.Data.CateringDbContext db) : ICateringScheduledJobHandler
{
    public string Kind => CateringStanding.JobKind;

    public async Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
    {
        var payload = System.Text.Json.JsonSerializer.Deserialize<CateringStanding.Payload>(job.Payload)
            ?? throw new InvalidOperationException("A standing order step needs its standing order.");
        await new CateringJobRepository(db).GenerateStandingAsync(payload.StandingOrderId, payload.Occurrence, ct);
    }
}
