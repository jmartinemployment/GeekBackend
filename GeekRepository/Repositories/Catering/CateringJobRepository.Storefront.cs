using System.Security.Cryptography;
using System.Text;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// The storefront's checkout (blueprint Sprint 5.6) and waiting orders (5.7). An order is placed as a job at once. Paid by card, it is
/// held as a draft while the guest pays: it counts against its slot, and a durable step releases it when the hold ends unpaid. Paid on
/// invoice, or once the payment is captured, it is confirmed, or waits for staff when it is over the location's auto-accept limit. Every
/// placement and confirmation for a location's day runs under one advisory lock, so two guests can never both take the last place in a
/// slot: the second is stopped before paying, or (when a released hold is paid late into a slot that filled) told to pick another time
/// while GeekAPI refunds the payment.
/// </summary>
public sealed partial class CateringJobRepository
{
    public async Task<Result<CateringStorefrontOrder>> PlaceStorefrontOrderAsync(CateringStorefrontPlaceCommand command, CancellationToken ct = default)
    {
        var e = command.Event;
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == e.LocationId, ct);
        if (location is null) return Fail<CateringStorefrontOrder>("That location does not exist.", CateringFailureCodes.NotFound);
        if (string.IsNullOrWhiteSpace(location.TimeZone)) return Fail<CateringStorefrontOrder>(CateringGuestOrders.NotOpen, CateringFailureCodes.InvalidRequest);
        if (BlankToNull(command.PoNumber) is { Length: > 60 } || BlankToNull(command.CostCenter) is { Length: > 60 })
            return Fail<CateringStorefrontOrder>("A PO or cost center is at most 60 characters.", CateringFailureCodes.InvalidRequest);
        // Sprint 10.4: an account that requires a PO or a cost center cannot check out without it.
        if (BlankToNull(e.CustomerId) is { } customerId
            && await db.CustomerSettings.AsNoTracking().FirstOrDefaultAsync(x => x.AccountGoCustomerId == customerId, ct) is { } rules
            && CateringCheckoutRules.Refusal(rules.PoRequired, rules.CostCenterRequired, command.PoNumber, command.CostCenter) is { } missing)
            return Fail<CateringStorefrontOrder>(missing, CateringFailureCodes.InvalidRequest);
        var settings = CateringOrderingSettings.FromJson(location.Ordering);
        var zone = CateringTime.Zone(location.TimeZone);
        var deliverBy = Utc(e.DeliverByAt);
        var built = await BuildFreshLinesAsync(e, ct, strictChoices: true);
        if (built.Error is not null) return Fail<CateringStorefrontOrder>(built.Error, built.Code ?? CateringFailureCodes.InvalidRequest);
        var food = built.Lines!.Where(x => CateringLineStatuses.InTotal(x.Status)).Sum(x => x.Quantity * x.UnitPriceCents);
        var delivery = e.ServiceStyle != CateringServiceStyles.Pickup;
        var localDay = CateringTime.LocalDate(deliverBy, zone);

        await using var tx = await BeginAsync(ct);
        await LockDayAsync(location.Id, localDay, ct);
        var day = await SlotDayAsync(location, localDay, delivery, food, ct, command.Menu);
        if (CateringSlots.At(day, deliverBy) is not { Open: true })
            return Result<CateringStorefrontOrder>.Success(new CateringStorefrontOrder(null, null, CateringStorefrontOutcomes.Full, 0, 0, null,
                await NextOpenAsync(location, localDay, delivery, food, ct, command.Menu)));

        var token = NewToken();
        DateTime? holdUntil = command.HoldMinutes is int minutes ? DateTime.UtcNow.AddMinutes(minutes) : null;
        var created = await CreateFulfillmentAsync(e, CateringChannels.Storefront, "Storefront order.", ct, (booking, fulfillment) =>
        {
            booking.PoNumber = BlankToNull(command.PoNumber);
            booking.CostCenter = BlankToNull(command.CostCenter);
            booking.TaxExemptRequested = command.TaxExemptRequested;
            fulfillment.GuestToken = token;
            fulfillment.HoldExpiresAt = holdUntil;
            // Held for payment, or about to be settled below: never on a board until then.
            fulfillment.Status = CateringJobStatuses.Draft;
        });
        if (!created.IsSuccess) return Fail<CateringStorefrontOrder>(created.Error ?? "The order was not placed.", created.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var id = created.Value!.Id;
        var (total, dueNow) = await MoneyNowAsync(created.Value.BookingId, ct);

        string outcome;
        if (holdUntil is { } until)
        {
            if (Scheduler() is { } scheduler)
                await scheduler.ScheduleAsync(CateringStorefrontHold.JobKind, new CateringStorefrontHold.Payload(id), new DateTimeOffset(until),
                    CateringStorefrontHold.DedupeKey(id), ct);
            outcome = CateringStorefrontOutcomes.Held;
        }
        else
        {
            outcome = await SettleAsync(id, settings, total, null, ct);
        }
        if (tx is not null) await tx.CommitAsync(ct);
        return Result<CateringStorefrontOrder>.Success(new CateringStorefrontOrder(await LoadJobAsync(id, ct), token, outcome, total, dueNow, holdUntil, null,
            Settled: holdUntil is null));
    }

    /// <summary>
    /// The guest's payment was captured: the hold ends and the order is confirmed or waits for staff. A hold that already ran out is
    /// taken back when its slot still has room; when the slot filled meanwhile the answer is Full with the next open time, and GeekAPI
    /// refunds the payment. Confirming twice answers the same.
    /// </summary>
    public async Task<Result<CateringStorefrontOrder>> ConfirmStorefrontPaymentAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null || row.Channel != CateringChannels.Storefront) return Fail<CateringStorefrontOrder>("That order does not exist.", CateringFailureCodes.NotFound);
        var location = await db.Locations.AsNoTracking().FirstAsync(x => x.Id == row.LocationId, ct);
        var settings = CateringOrderingSettings.FromJson(location.Ordering);
        var (total, dueNow) = await MoneyNowAsync(row.BookingId, ct);
        if (row.HoldExpiresAt is null)
            return Result<CateringStorefrontOrder>.Success(new CateringStorefrontOrder(await LoadJobAsync(id, ct), row.GuestToken, OutcomeOf(row), total, dueNow, null, null));

        var zone = CateringTime.Zone(location.TimeZone!);
        var localDay = CateringTime.LocalDate(row.DeliverByAt, zone);
        var delivery = row.ServiceStyle != CateringServiceStyles.Pickup;
        await using var tx = await BeginAsync(ct);
        await LockDayAsync(location.Id, localDay, ct);
        var tracked = await db.Fulfillments.FirstAsync(x => x.Id == id, ct);
        string? note = null;
        if (tracked.Status == CateringJobStatuses.Cancelled)
        {
            // Released when the hold ran out; this order is no longer counted, so the slot shows whether it still has room for it.
            var food = await FoodCentsAsync(id, ct);
            var day = await SlotDayAsync(location, localDay, delivery, food, ct);
            var slot = CateringSlots.At(day, tracked.DeliverByAt);
            if (day.Closed is not null || slot is null || slot.Full)
                return Result<CateringStorefrontOrder>.Success(new CateringStorefrontOrder(await LoadJobAsync(id, ct), tracked.GuestToken,
                    CateringStorefrontOutcomes.Full, total, dueNow, null, await NextOpenAsync(location, localDay, delivery, food, ct)));
            tracked.Status = CateringJobStatuses.Draft;
            note = "Paid after the hold ran out; the slot still had room, so the order stands.";
        }
        tracked.HoldExpiresAt = null;
        await db.SaveChangesAsync(ct);
        if (Scheduler() is { } scheduler) await scheduler.CancelAsync(CateringStorefrontHold.JobKind, CateringStorefrontHold.DedupeKey(id), ct);
        var outcome = await SettleAsync(id, settings, total, note, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return Result<CateringStorefrontOrder>.Success(new CateringStorefrontOrder(await LoadJobAsync(id, ct), tracked.GuestToken, outcome, total, dueNow, null, null,
            Settled: true));
    }

    /// <summary>The hold ran out unpaid (the durable step at its end): the order is cancelled, freeing its slot. A paid order is untouched.</summary>
    public async Task<bool> ReleaseHoldAsync(Guid id, DateTime nowUtc, CancellationToken ct = default)
    {
        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is not { Status: CateringJobStatuses.Draft, HoldExpiresAt: { } until } || until > nowUtc) return false;
        row.Status = CateringJobStatuses.Cancelled;
        row.Revision += 1;
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = id,
            Revision = row.Revision,
            Summary = "The guest did not finish paying; the slot was released.",
            CreatedAt = nowUtc,
            Changes = CateringFieldChanges.ToJson([new CateringFieldChange("status", "Status", CateringJobStatuses.Draft, CateringJobStatuses.Cancelled)]),
        });
        await db.SaveChangesAsync(ct);
        await RecalculateScheduleAsync(row.BookingId, ct);
        return true;
    }

    /// <summary>Sprint 5.7: staff accept a waiting storefront order; it is confirmed.</summary>
    public async Task<CateringJobWrite> AcceptStorefrontAsync(Guid id, uint version, CancellationToken ct = default)
    {
        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound);
        if (!row.AwaitingAcceptance || row.Status != CateringJobStatuses.Draft)
            return CateringJobWrite.Fail("This order is not waiting to be accepted.", CateringFailureCodes.InvalidRequest);
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.AwaitingAcceptance = false;
        row.Status = CateringJobStatuses.Confirmed;
        row.Revision += 1;
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = id,
            Revision = row.Revision,
            Summary = "Storefront order accepted.",
            CreatedAt = DateTime.UtcNow,
            Changes = CateringFieldChanges.ToJson([new CateringFieldChange("status", "Status", CateringJobStatuses.Draft, CateringJobStatuses.Confirmed)]),
        });
        return await SaveWriteAsync(id, row.BookingId, ct);
    }

    /// <summary>Sprint 5.7: staff decline a waiting storefront order with a reason the guest is told; it is cancelled.</summary>
    public async Task<CateringJobWrite> DeclineStorefrontAsync(Guid id, uint version, string? reason, CancellationToken ct = default)
    {
        var why = BlankToNull(reason);
        if (why is null) return CateringJobWrite.Fail("Say why the order is declined; the guest is told.", CateringFailureCodes.InvalidRequest);
        if (why.Length > 500) return CateringJobWrite.Fail("A reason is at most 500 characters.", CateringFailureCodes.InvalidRequest);
        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound);
        if (!row.AwaitingAcceptance || row.Status != CateringJobStatuses.Draft)
            return CateringJobWrite.Fail("This order is not waiting to be accepted.", CateringFailureCodes.InvalidRequest);
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.AwaitingAcceptance = false;
        row.Status = CateringJobStatuses.Cancelled;
        row.Revision += 1;
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = id,
            Revision = row.Revision,
            Summary = $"Storefront order declined: {why}",
            CreatedAt = DateTime.UtcNow,
            Changes = CateringFieldChanges.ToJson(
            [
                new CateringFieldChange("status", "Status", CateringJobStatuses.Draft, CateringJobStatuses.Cancelled),
                new CateringFieldChange("cancelReason", "Cancel reason", null, why),
            ]),
        });
        return await SaveWriteAsync(id, row.BookingId, ct);
    }

    /// <summary>The guest's view of an order by its link (confirmation page, email, Order again).</summary>
    public async Task<Result<CateringGuestOrderView>> GuestOrderAsync(string token, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 64) return Fail<CateringGuestOrderView>("That order does not exist.", CateringFailureCodes.NotFound);
        var row = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.GuestToken == token, ct);
        if (row is null) return Fail<CateringGuestOrderView>("That order does not exist.", CateringFailureCodes.NotFound);
        var location = await db.Locations.AsNoTracking().FirstAsync(x => x.Id == row.LocationId, ct);
        var lines = await db.FulfillmentLines.AsNoTracking().Where(x => x.FulfillmentId == row.Id && x.Status != CateringLineStatuses.Internal)
            .OrderBy(x => x.SortOrder).ToListAsync(ct);
        var (total, _) = await MoneyNowAsync(row.BookingId, ct);
        var names = await NamesAsync([row.AccountGoCustomerId], [row.AccountGoContactId], ct);
        var po = row.BookingId is Guid b ? await db.Bookings.AsNoTracking().Where(x => x.Id == b).Select(x => x.PoNumber).FirstOrDefaultAsync(ct) : null;
        var outcome = OutcomeOf(row);
        return Result<CateringGuestOrderView>.Success(new CateringGuestOrderView(
            CateringStorefront.Number(row.Id), outcome, CateringStorefront.NextStep(outcome, location.QuoteReplyTime), row.LocationId,
            DateTime.SpecifyKind(row.DeliverByAt, DateTimeKind.Utc), location.TimeZone, row.ServiceStyle != CateringServiceStyles.Pickup, row.Venue,
            row.GuestCount,
            lines.Select(x => new CateringGuestOrderLine(x.CateringItemId, x.Name, x.Quantity, x.FollowsGuests, x.UnitPriceCents, CateringChoices.LineOf(x.Choices))).ToList(),
            total, NameOf(names.Contacts, row.AccountGoContactId), po));
    }

    /// <summary>A house account (a pay-later customer) with this email, on the customer or one of its contacts; a code for it.</summary>
    public async Task<Result<CateringHouseCode>> IssueHouseCodeAsync(CateringHouseCodeRequest request, CancellationToken ct = default)
    {
        var email = CateringStorefront.Email(request?.Email);
        if (email is null) return Fail<CateringHouseCode>("Enter the email on your account.", CateringFailureCodes.InvalidRequest);
        var payLater = db.CustomerSettings.AsNoTracking().Where(x => x.PayLater).Select(x => x.AccountGoCustomerId);
        var open = db.BooksCustomers.AsNoTracking().Where(x => !x.Archived && payLater.Contains(x.CustomerId));
        var contact = await db.BooksContacts.AsNoTracking()
            .Where(x => !x.Deleted && x.Email != null && x.Email.ToLower() == email && open.Any(c => c.CustomerId == x.CustomerId))
            .OrderByDescending(x => x.IsPrimary).FirstOrDefaultAsync(ct);
        var customer = contact is not null
            ? await open.FirstOrDefaultAsync(x => x.CustomerId == contact.CustomerId, ct)
            : await open.FirstOrDefaultAsync(x => x.Email != null && x.Email.ToLower() == email, ct);
        if (customer is null) return Fail<CateringHouseCode>("No house account has that email.", CateringFailureCodes.NotFound);

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var id = Guid.NewGuid();
        db.HouseCodes.Add(new CateringHouseCodeRow
        {
            Id = id,
            Email = email,
            CustomerId = customer.CustomerId,
            ContactId = contact?.ContactId,
            CodeHash = HashCode(id, code),
            ExpiresAt = DateTime.UtcNow.AddMinutes(CateringStorefront.HouseCodeMinutes),
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync(ct);
        return Result<CateringHouseCode>.Success(new CateringHouseCode(code,
            new CateringHouseAccount(customer.CustomerId, contact?.ContactId, customer.Name, email), CateringStorefront.HouseCodeMinutes));
    }

    /// <summary>Checks a house-account code: the newest unused one for the email, within its time and its five tries. Used once.</summary>
    public async Task<Result<CateringHouseAccount>> VerifyHouseCodeAsync(CateringHouseCodeCheck check, CancellationToken ct = default)
    {
        const string Wrong = "That code is not right, or it has expired. Ask for a new one.";
        var email = CateringStorefront.Email(check?.Email);
        var code = check?.Code?.Trim();
        if (email is null || code is not { Length: 6 }) return Fail<CateringHouseAccount>(Wrong, CateringFailureCodes.InvalidRequest);
        var now = DateTime.UtcNow;
        var row = await db.HouseCodes.Where(x => x.Email == email && x.UsedAt == null && x.ExpiresAt > now)
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        if (row is null || row.Attempts >= CateringStorefront.HouseCodeAttempts) return Fail<CateringHouseAccount>(Wrong, CateringFailureCodes.InvalidRequest);
        row.Attempts += 1;
        var right = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(row.CodeHash), Encoding.UTF8.GetBytes(HashCode(row.Id, code)));
        if (right) row.UsedAt = now;
        await db.SaveChangesAsync(ct);
        if (!right) return Fail<CateringHouseAccount>(Wrong, CateringFailureCodes.InvalidRequest);
        var name = await db.BooksCustomers.AsNoTracking().Where(x => x.CustomerId == row.CustomerId).Select(x => x.Name).FirstOrDefaultAsync(ct) ?? "";
        return Result<CateringHouseAccount>.Success(new CateringHouseAccount(row.CustomerId, row.ContactId, name, email));
    }

    /// <summary>Whether a customer is a house account (pay later) still.</summary>
    public async Task<bool> IsHouseAccountAsync(string customerId, CancellationToken ct = default) =>
        await db.CustomerSettings.AsNoTracking().AnyAsync(x => x.AccountGoCustomerId == customerId && x.PayLater, ct)
        && await db.BooksCustomers.AsNoTracking().AnyAsync(x => x.CustomerId == customerId && !x.Archived, ct);

    // ----- helpers -----

    private async Task<CateringStorefrontFacts?> StorefrontFactsAsync(CateringFulfillmentRow row, CancellationToken ct)
    {
        if (row.Channel != CateringChannels.Storefront) return null;
        var booking = row.BookingId is Guid b
            ? await db.Bookings.AsNoTracking().Where(x => x.Id == b).Select(x => new { x.PoNumber, x.CostCenter, x.TaxExemptRequested }).FirstOrDefaultAsync(ct)
            : null;
        return new CateringStorefrontFacts(row.AwaitingAcceptance, row.HoldExpiresAt is { } h ? DateTime.SpecifyKind(h, DateTimeKind.Utc) : null,
            row.GuestToken, booking?.PoNumber, booking?.CostCenter, booking?.TaxExemptRequested ?? false);
    }

    /// <summary>Confirmed, or waiting for staff when the total is over the auto-accept limit (5.7). A note is kept as its own revision.</summary>
    private async Task<string> SettleAsync(Guid id, CateringOrderingSettings settings, int totalCents, string? note, CancellationToken ct)
    {
        var row = await db.Fulfillments.FirstAsync(x => x.Id == id, ct);
        var waiting = settings.AutoAcceptLimitCents is int limit && totalCents > limit;
        row.AwaitingAcceptance = waiting;
        row.Status = waiting ? CateringJobStatuses.Draft : CateringJobStatuses.Confirmed;
        if (note is not null || waiting)
        {
            row.Revision += 1;
            db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
            {
                Id = Guid.NewGuid(),
                FulfillmentId = id,
                Revision = row.Revision,
                Summary = string.Join(" ", new[] { note, waiting ? $"Over the auto-accept limit of ${settings.AutoAcceptLimitCents!.Value / 100m:0.00}: waiting to be accepted." : null }
                    .Where(x => x is not null)),
                CreatedAt = DateTime.UtcNow,
                Changes = CateringFieldChanges.ToJson([]),
            });
        }
        await db.SaveChangesAsync(ct);
        await RecalculateScheduleAsync(row.BookingId, ct);
        return waiting ? CateringStorefrontOutcomes.Waiting : CateringStorefrontOutcomes.Confirmed;
    }

    private static string OutcomeOf(CateringFulfillmentRow row) =>
        row.Status == CateringJobStatuses.Cancelled ? "cancelled"
        : row.AwaitingAcceptance ? CateringStorefrontOutcomes.Waiting
        : row.HoldExpiresAt is not null ? CateringStorefrontOutcomes.Held
        : CateringStorefrontOutcomes.Confirmed;

    private async Task<CateringJobWrite> SaveWriteAsync(Guid id, Guid? bookingId, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await LoadJobAsync(id, ct);
            return current is null ? CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound) : CateringJobWrite.Stale(current);
        }
        await RecalculateScheduleAsync(bookingId, ct);
        return CateringJobWrite.Ok((await LoadJobAsync(id, ct))!);
    }

    /// <summary>The booking's total and what is due now (its first installment), from the schedule.</summary>
    private async Task<(int Total, int DueNow)> MoneyNowAsync(Guid? bookingId, CancellationToken ct)
    {
        if (bookingId is not Guid id || await ScheduleAsync(id, ct) is not { IsSuccess: true } schedule) return (0, 0);
        var s = schedule.Value!;
        var first = s.Installments.OrderBy(x => x.DueAt).FirstOrDefault();
        return (s.TotalCents, first is null ? s.TotalCents : first.AmountCents);
    }

    private async Task<int> FoodCentsAsync(Guid fulfillmentId, CancellationToken ct) =>
        await db.FulfillmentLines.AsNoTracking()
            .Where(x => x.FulfillmentId == fulfillmentId && x.Status == CateringLineStatuses.Included)
            .SumAsync(x => x.Quantity * x.UnitPriceCents, ct);

    /// <summary>The first open slot from the order's day through the next two weeks, for "the next open time".</summary>
    private async Task<CateringSlot?> NextOpenAsync(CateringLocationRow location, DateOnly from, bool delivery, int food, CancellationToken ct,
        string? menu = null)
    {
        for (var d = 0; d < 14; d++)
            if (CateringSlots.NextOpen([await SlotDayAsync(location, from.AddDays(d), delivery, food, ct, menu)]) is { } open)
                return open;
        return null;
    }

    private async Task<IDbContextTransaction?> BeginAsync(CancellationToken ct) =>
        db.Database.IsRelational() && db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;

    /// <summary>Serializes every storefront placement and confirmation for a location's local day until the transaction ends.</summary>
    private async Task LockDayAsync(Guid locationId, DateOnly day, CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return;
        var key = $"geek_catering.slots:{locationId:N}:{day:yyyy-MM-dd}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    private CateringScheduler? Scheduler() =>
        db.ActiveBusinessId is Guid business && db.Database.IsRelational() ? new CateringScheduler(db, CateringTenant.For(business)) : null;

    private static string NewToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static string HashCode(Guid id, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id:N}:{code}")));

    private static Result<T> Fail<T>(string error, string code) => Result<T>.Failure(error, code);
}
