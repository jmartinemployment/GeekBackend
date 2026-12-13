using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

public sealed partial class CateringJobRepository(CateringDbContext db) : ICateringJobStore
{
    public async Task<Result<IReadOnlyList<CateringJobSummary>>> ListJobsAsync(string? status, string? channel, string? q = null, CancellationToken ct = default)
    {
        var query = db.Fulfillments.AsNoTracking();
        if (string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(x =>
                x.Status == CateringJobStatuses.Confirmed
                || x.Status == CateringJobStatuses.InProduction
                || x.Status == CateringJobStatuses.OutForDelivery);
        }
        else if (!CateringJobStatuses.IsKnown(status))
        {
            return Result<IReadOnlyList<CateringJobSummary>>.Failure("That job status is unknown.", CateringFailureCodes.InvalidRequest);
        }
        else
        {
            query = query.Where(x => x.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(channel))
        {
            if (!CateringChannels.IsKnown(channel))
                return Result<IReadOnlyList<CateringJobSummary>>.Failure("That channel is unknown.", CateringFailureCodes.InvalidRequest);
            query = query.Where(x => x.Channel == channel);
        }

        var rows = await query.OrderBy(x => x.DeliverByAt).ToListAsync(ct);
        var names = await NamesAsync(rows.Select(x => x.AccountGoCustomerId), rows.Select(x => x.AccountGoContactId), ct);

        // Search (Sprint 2.7): the customer and contact names come from Geek-Accounting's copy, so the match runs after they are known.
        var term = q?.Trim();
        if (!string.IsNullOrEmpty(term))
        {
            rows = rows.Where(row =>
                (NameOf(names.Customers, row.AccountGoCustomerId)?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (NameOf(names.Contacts, row.AccountGoContactId)?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || row.Venue.Contains(term, StringComparison.OrdinalIgnoreCase)
                || row.Id.ToString("N").StartsWith(term.Replace("-", "", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var money = await MoneyOfAsync(rows, ct);
        var now = DateTime.UtcNow;
        IReadOnlyList<CateringJobSummary> items = rows.Select(row =>
        {
            var (total, balance) = money[row.Id];
            return new CateringJobSummary(
                row.Id,
                NameOf(names.Customers, row.AccountGoCustomerId),
                NameOf(names.Contacts, row.AccountGoContactId),
                row.Channel,
                row.ServiceStyle,
                row.GuestCount,
                row.Venue,
                row.Status,
                row.Revision,
                row.DeliverByAt,
                row.Version,
                row.LocationId,
                total,
                balance,
                // Past due: money still owed once the event's deliver-by has passed (a cancelled job owes nothing here).
                balance > 0 && row.DeliverByAt < now && row.Status != CateringJobStatuses.Cancelled,
                row.CreatedAt);
        }).ToList();
        return Result<IReadOnlyList<CateringJobSummary>>.Success(items);
    }

    /// <summary>
    /// Each job's total and balance, as the job's money reads them: included lines, delivery, and the location's tax unless the customer's
    /// exemption applies, less payments not voided.
    /// </summary>
    private async Task<Dictionary<Guid, (int Total, int Balance)>> MoneyOfAsync(List<CateringFulfillmentRow> rows, CancellationToken ct)
    {
        var ids = rows.Select(x => x.Id).ToList();
        var lines = await db.FulfillmentLines.AsNoTracking().Where(x => ids.Contains(x.FulfillmentId)).ToListAsync(ct);
        var paid = await db.Payments.AsNoTracking()
            .Where(x => x.FulfillmentId != null && ids.Contains(x.FulfillmentId.Value) && x.VoidedAt == null)
            .GroupBy(x => x.FulfillmentId!.Value)
            .Select(g => new { Id = g.Key, Cents = g.Sum(x => x.AmountCents - x.RefundedCents) })
            .ToDictionaryAsync(x => x.Id, x => x.Cents, ct);
        var customerIds = rows.Select(x => x.AccountGoCustomerId).Where(x => x != null).Distinct().ToList();
        var exempt = await db.CustomerSettings.AsNoTracking()
            .Where(x => customerIds.Contains(x.AccountGoCustomerId))
            .ToDictionaryAsync(x => x.AccountGoCustomerId, ct);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var byJob = lines.GroupBy(x => x.FulfillmentId).ToDictionary(g => g.Key, g => g.Select(ToLine).ToList());
        var result = new Dictionary<Guid, (int, int)>();
        foreach (var row in rows)
        {
            var applies = row.AccountGoCustomerId is { } c && exempt.TryGetValue(c, out var s)
                && CateringBalances.CertificateApplies(s.TaxExempt, s.TaxCertificateExpiresOn, today);
            var total = CateringMoney.Of(byJob.TryGetValue(row.Id, out var mine) ? mine : [], CateringCharges.Of(row.Charges), row.DeliveryFeeCents,
                CateringChargeTaxes.Of(row.ChargeTaxes), applies).TotalCents;
            result[row.Id] = (total, CateringBalances.Due(total, paid.TryGetValue(row.Id, out var cents) ? cents : 0));
        }
        return result;
    }

    public async Task<Result<CateringJob>> GetJobAsync(Guid id, CancellationToken ct = default)
    {
        var job = await LoadJobAsync(id, ct);
        return job is null
            ? Result<CateringJob>.Failure("That job does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringJob>.Success(job);
    }

    public Task<Result<CateringJob>> CreatePhoneJobAsync(CateringEventCommand command, CancellationToken ct = default) =>
        CreateFulfillmentAsync(command, CateringChannels.Phone, "Phone order.", ct);

    public Task<Result<CateringJob>> CreateStorefrontJobAsync(CateringEventCommand command, CancellationToken ct = default) =>
        CreateFulfillmentAsync(command, CateringChannels.Storefront, "Storefront order.", ct);

    private async Task<Result<CateringJob>> CreateFulfillmentAsync(CateringEventCommand command, string channel, string summary, CancellationToken ct,
        Action<CateringBookingRow, CateringFulfillmentRow>? shape = null)
    {
        var notes = CateringEventNotes.None;
        var error = ValidateEvent(command, requireContact: false) ?? CateringEventNotes.Check(command.EventNotes, out notes) ?? CateringCharges.Check(command.Charges);
        if (error is not null)
            return Result<CateringJob>.Failure(error, CateringFailureCodes.InvalidRequest);
        // GeekAPI finds or creates the customer in Geek-Accounting first; an order always has one (P2.3).
        var customerId = BlankToNull(command.CustomerId);
        if (customerId is null)
            return Result<CateringJob>.Failure("Choose the customer, or enter a new one.", CateringFailureCodes.InvalidRequest);
        var built = await BuildFreshLinesAsync(command, ct, strictChoices: channel == CateringChannels.Storefront);
        if (built.Error is not null)
            return Result<CateringJob>.Failure(built.Error, built.Code ?? CateringFailureCodes.InvalidRequest);

        var now = DateTime.UtcNow;
        var booking = new CateringBookingRow
        {
            Id = Guid.NewGuid(),
            LocationId = command.LocationId,
            AccountGoCustomerId = customerId,
            AccountGoContactId = BlankToNull(command.ContactId),
            CreatedAt = now,
        };
        // Only included lines count toward the zone minimum (Sprint 2.4).
        var subtotal = built.Lines!.Where(x => CateringLineStatuses.InTotal(x.Status)).Sum(x => checked(x.Quantity * x.UnitPriceCents));
        var staff = channel == CateringChannels.Phone;
        var zone = await FeeForAsync(command, subtotal, ct, allowUnderMinimum: staff);
        if (zone.Error is not null)
            return Result<CateringJob>.Failure(zone.Error, CateringFailureCodes.InvalidRequest);

        // Sprint 2.6: a staff order's warnings never block it, but continuing past them takes a reason, kept with revision 1.
        var changes = new List<CateringFieldChange>();
        if (staff)
        {
            var warnings = await WarningsAsync(command, built.Lines!, zone.Id, zone.Minimum, subtotal, ct);
            var overrideReason = BlankToNull(command.OverrideReason);
            if (overrideReason is { Length: > CateringOrderWarnings.ReasonMax })
                return Result<CateringJob>.Failure("A reason is at most 500 characters.", CateringFailureCodes.InvalidRequest);
            if (warnings.Count > 0 && overrideReason is null)
                return Result<CateringJob>.Failure(CateringOrderWarnings.NeedsReason(warnings), CateringFailureCodes.InvalidRequest);
            if (warnings.Count > 0)
            {
                var warned = string.Join(" ", warnings.Select(w => w.Message));
                changes.Add(new CateringFieldChange(CateringFieldChanges.Override, "Continued anyway", warned, overrideReason));
                summary = $"{summary} Continued anyway: {warned}";
            }
        }
        var fulfillment = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(),
            LocationId = command.LocationId,
            DeliveryZoneId = zone.Id,
            DeliveryFeeCents = zone.Fee,
            BookingId = booking.Id,
            AccountGoCustomerId = booking.AccountGoCustomerId,
            AccountGoContactId = booking.AccountGoContactId,
            Channel = channel,
            ServiceStyle = command.ServiceStyle,
            GuestCount = command.GuestCount,
            Venue = command.Venue.Trim(),
            DietaryNotes = BlankToNull(command.DietaryNotes),
            ClientNote = notes.Client,
            DriverNote = notes.Driver,
            InternalNote = notes.Internal,
            DietaryNeeds = CateringEventNotes.NeedsJson(notes.DietaryNeeds),
            Charges = CateringCharges.ToJson(command.Charges ?? await DefaultChargesAsync(ct)),
            ChargeTaxes = await ChargeTaxesAsync(command.LocationId, command.DeliverByAt, ct),
            KitchenReadyAt = Utc(command.KitchenReadyAt),
            DriverPickupAt = Utc(command.DriverPickupAt),
            DeliverByAt = Utc(command.DeliverByAt),
            ServeEndAt = Utc(command.ServeEndAt),
            Status = CateringJobStatuses.Confirmed,
            Revision = 1,
            CreatedAt = now,
        };
        // Sprint 5.6: a storefront checkout sets its hold, guest link and checkout facts before the first save.
        shape?.Invoke(booking, fulfillment);
        db.Bookings.Add(booking);
        db.Fulfillments.Add(fulfillment);
        AddFulfillmentLines(fulfillment.Id, built.Lines!);
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = fulfillment.Id,
            Revision = 1,
            Summary = summary,
            CreatedAt = now,
            Changes = CateringFieldChanges.ToJson(changes),
        });
        await db.SaveChangesAsync(ct);
        await RecalculateScheduleAsync(booking.Id, ct);
        return Result<CateringJob>.Success((await LoadJobAsync(fulfillment.Id, ct))!);
    }

    public async Task<CateringJobWrite> UpdateJobAsync(Guid id, uint version, UpdateCateringJobCommand command, CancellationToken ct = default)
    {
        var updateNotes = CateringEventNotes.None;
        var error = ValidateUpdate(command) ?? CateringEventNotes.Check(command.EventNotes, out updateNotes) ?? CateringCharges.Check(command.Charges);
        if (error is not null)
            return CateringJobWrite.Fail(error, CateringFailureCodes.InvalidRequest);

        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound);
        if (row.Status != command.Status && CateringJobStatuses.SetBySystem.Contains(command.Status))
            return CateringJobWrite.Fail(
                "Delivered is set by recording the delivery, and Completed by the system.", CateringFailureCodes.InvalidRequest);
        var lines = await db.FulfillmentLines.Where(x => x.FulfillmentId == id).OrderBy(x => x.SortOrder).ToListAsync(ct);
        var priced = lines.Select(x => new CateringPricedLine(x.PricingMode, x.Servings, x.Quantity, x.UnitPriceCents, x.FollowsGuests)).ToList();
        var quantityError = CateringQuantities.WithGuestCount(priced, command.GuestCount, out var recomputed);
        if (quantityError is not null)
            return CateringJobWrite.Fail(quantityError, CateringFailureCodes.InvalidRequest);

        var guestChanged = row.GuestCount != command.GuestCount;
        var changes = ChangesOf(row, command, command.EventNotes is null ? null : updateNotes);

        // Sprint 3.3: the Menu tab sends the lines. They are built like a quote revision's: a kept line keeps its name and price.
        List<BuiltLine>? rebuilt = null;
        if (command.Lines is { } inputs)
        {
            var asEvent = new CateringEventCommand(row.LocationId, null, null, null, null, null, null, command.ServiceStyle, command.GuestCount,
                command.Venue, null, command.KitchenReadyAt, command.DriverPickupAt, command.DeliverByAt, command.ServeEndAt, inputs, null);
            var previous = lines.Select(x => new CateringProposalLineRow
            {
                Id = x.Id, CateringItemId = x.CateringItemId, Name = x.Name, PricingMode = x.PricingMode, Servings = x.Servings,
                Quantity = x.Quantity, UnitPriceCents = x.UnitPriceCents, SortOrder = x.SortOrder, FollowsGuests = x.FollowsGuests,
                Status = x.Status, Section = x.Section, ClientNote = x.ClientNote, KitchenNote = x.KitchenNote,
                AccountGoTaxId = x.AccountGoTaxId, TaxRate = x.TaxRate, UnitCostCents = x.UnitCostCents, Choices = x.Choices,
            }).ToList();
            var built = await BuildRevisedLinesAsync(asEvent, previous, ct);
            if (built.Error is not null)
                return CateringJobWrite.Fail(built.Error, built.Code ?? CateringFailureCodes.InvalidRequest);
            rebuilt = built.Lines!;
            changes.AddRange(LineChanges(lines, rebuilt));
        }

        var bumps = changes.Any(CateringFieldChanges.Bumps);
        var summary = changes.Count == 0 ? null : string.Join(" ", changes.Select(CateringFieldChanges.Text))
            + (guestChanged && rebuilt is null ? " Quantities that follow the guest count recomputed; typed quantities and prices unchanged." : "");
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        if (summary is null)
            return CateringJobWrite.Ok((await LoadJobAsync(id, ct))!);

        row.GuestCount = command.GuestCount;
        row.ServiceStyle = command.ServiceStyle;
        if (command.ServiceStyle == CateringServiceStyles.Pickup)
        {
            row.DeliveryZoneId = null;
            row.DeliveryFeeCents = 0;
        }
        row.Venue = command.Venue.Trim();
        row.DietaryNotes = BlankToNull(command.DietaryNotes);
        if (command.Charges is not null) row.Charges = CateringCharges.ToJson(command.Charges);
        // The charges keep their taxes like lines do (Sprint 4.2); edited charges, or charges never taxed, take the taxes in force now.
        if (command.Charges is not null || row.ChargeTaxes == "{}")
            row.ChargeTaxes = await ChargeTaxesAsync(row.LocationId, command.DeliverByAt, ct);
        if (command.EventNotes is not null)
        {
            row.ClientNote = updateNotes.Client;
            row.DriverNote = updateNotes.Driver;
            row.InternalNote = updateNotes.Internal;
            row.DietaryNeeds = CateringEventNotes.NeedsJson(updateNotes.DietaryNeeds);
        }
        row.KitchenReadyAt = Utc(command.KitchenReadyAt);
        row.DriverPickupAt = Utc(command.DriverPickupAt);
        row.DeliverByAt = Utc(command.DeliverByAt);
        row.ServeEndAt = Utc(command.ServeEndAt);
        row.Status = command.Status;
        // The revision rule: an internal-note-only save keeps the revision and writes no revision row (Sprint 3.3).
        if (bumps) row.Revision += 1;
        if (rebuilt is not null)
        {
            db.FulfillmentLines.RemoveRange(lines);
            AddFulfillmentLines(id, rebuilt);
        }
        else if (guestChanged)
        {
            for (var i = 0; i < lines.Count; i++)
            {
                lines[i].Quantity = recomputed[i].Quantity;
                lines[i].UnitPriceCents = recomputed[i].UnitPriceCents;
            }
        }
        if (bumps)
        {
            db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
            {
                Id = Guid.NewGuid(),
                FulfillmentId = id,
                Revision = row.Revision,
                Summary = summary,
                CreatedAt = DateTime.UtcNow,
                Changes = CateringFieldChanges.ToJson(changes),
            });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await LoadJobAsync(id, ct);
            return current is null
                ? CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound)
                : CateringJobWrite.Stale(current);
        }

        await RecalculateScheduleAsync(row.BookingId, ct);
        return CateringJobWrite.Ok((await LoadJobAsync(id, ct))!);
    }

    public async Task<CateringJobWrite> MoveJobAsync(Guid id, uint version, string status, CancellationToken ct = default)
    {
        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound);
        var refusal = CateringProduction.Move(row.Status, status, row.ServiceStyle);
        if (refusal is not null)
            return CateringJobWrite.Fail(refusal, CateringFailureCodes.InvalidRequest);
        if (status == CateringJobStatuses.Completed)
        {
            // Completed means nothing is owed (1.3); the stepper's Complete is the same rule, sooner than the next local day.
            if (await CompletionBalanceAsync(id, ct) is not int owed)
                return CateringJobWrite.Fail("The balance could not be read.", CateringFailureCodes.StoreUnavailable);
            if (owed > 0)
                return CateringJobWrite.Fail($"The booking still owes ${owed / 100m:0.00}. It completes when that is paid.", CateringFailureCodes.InvalidRequest);
        }
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        row.Status = status;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await LoadJobAsync(id, ct);
            return current is null
                ? CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound)
                : CateringJobWrite.Stale(current);
        }
        await RecalculateScheduleAsync(row.BookingId, ct);
        return CateringJobWrite.Ok((await LoadJobAsync(id, ct))!);
    }

    /// <summary>
    /// Cancel with a reason (Sprint 3.2). The cancellation is a revision: it records the status change and the reason, with the author.
    /// A completed or cancelled job cannot be cancelled.
    /// </summary>
    public async Task<CateringJobWrite> CancelJobAsync(Guid id, uint version, string? reason, CancellationToken ct = default)
    {
        var why = BlankToNull(reason);
        if (why is null) return CateringJobWrite.Fail("Say why the job is cancelled.", CateringFailureCodes.InvalidRequest);
        if (why.Length > 500) return CateringJobWrite.Fail("A reason is at most 500 characters.", CateringFailureCodes.InvalidRequest);
        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound);
        if (row.Status is CateringJobStatuses.Completed or CateringJobStatuses.Cancelled)
            return CateringJobWrite.Fail($"A {row.Status} job cannot be cancelled.", CateringFailureCodes.InvalidRequest);
        db.Entry(row).Property(x => x.Version).OriginalValue = version;
        var changes = new List<CateringFieldChange>
        {
            new("status", "Status", row.Status, CateringJobStatuses.Cancelled),
            new("cancelReason", "Cancel reason", null, why),
        };
        row.Status = CateringJobStatuses.Cancelled;
        row.Revision += 1;
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = id,
            Revision = row.Revision,
            Summary = $"Cancelled: {why}",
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
            var current = await LoadJobAsync(id, ct);
            return current is null ? CateringJobWrite.Fail("That job does not exist.", CateringFailureCodes.NotFound) : CateringJobWrite.Stale(current);
        }
        await RecalculateScheduleAsync(row.BookingId, ct);
        return CateringJobWrite.Ok((await LoadJobAsync(id, ct))!);
    }

    public async Task<Result<IReadOnlyList<CateringQuoteSummary>>> ListQuotesAsync(CancellationToken ct = default)
    {
        var drafts = await db.ProposalVersions.AsNoTracking()
            .Where(x => x.Status == CateringProposalStatuses.Draft)
            .OrderBy(x => x.DeliverByAt)
            .ToListAsync(ct);
        var bookingIds = drafts.Select(x => x.BookingId).ToArray();
        var leads = await db.Leads.AsNoTracking().Where(x => bookingIds.Contains(x.BookingId)).ToListAsync(ct);
        var bookings = await db.Bookings.AsNoTracking().Where(x => bookingIds.Contains(x.Id)).ToListAsync(ct);
        var names = await NamesAsync(bookings.Select(x => x.AccountGoCustomerId), bookings.Select(x => x.AccountGoContactId), ct);
        var leadByBooking = leads.ToDictionary(x => x.BookingId);
        var bookingById = bookings.ToDictionary(x => x.Id);
        IReadOnlyList<CateringQuoteSummary> items = drafts
            .Where(x => leadByBooking.ContainsKey(x.BookingId) && bookingById.ContainsKey(x.BookingId))
            .Select(x =>
            {
                var booking = bookingById[x.BookingId];
                var lead = leadByBooking[x.BookingId];
                return new CateringQuoteSummary(
                    lead.Id,
                    NameOf(names.Customers, booking.AccountGoCustomerId) ?? lead.RequesterCompany,
                    NameOf(names.Contacts, booking.AccountGoContactId) ?? lead.RequesterName,
                    x.VersionNumber,
                    x.GuestCount,
                    x.Venue,
                    x.DeliverByAt,
                    x.Version,
                    booking.LocationId,
                    leadByBooking[x.BookingId].EventDate);
            })
            .ToList();
        return Result<IReadOnlyList<CateringQuoteSummary>>.Success(items);
    }

    public async Task<Result<CateringQuote>> GetQuoteAsync(Guid leadId, CancellationToken ct = default)
    {
        var quote = await LoadQuoteAsync(leadId, ct);
        return quote is null
            ? Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringQuote>.Success(quote);
    }

    public async Task<Result<CateringQuote>> CreateQuoteAsync(CateringEventCommand command, CancellationToken ct = default)
    {
        var customerId = BlankToNull(command.CustomerId);
        // A quote for a customer that exists names it; otherwise it is a lead that keeps who asked until it is sent or confirmed.
        var notes = CateringEventNotes.None;
        var error = ValidateEvent(command, requireContact: customerId is null) ?? CateringEventNotes.Check(command.EventNotes, out notes) ?? CateringCharges.Check(command.Charges);
        if (error is not null)
            return Result<CateringQuote>.Failure(error, CateringFailureCodes.InvalidRequest);
        var built = await BuildFreshLinesAsync(command, ct);
        if (built.Error is not null)
            return Result<CateringQuote>.Failure(built.Error, built.Code ?? CateringFailureCodes.InvalidRequest);
        var zoneError = await ProposalZoneErrorAsync(command, ct);
        if (zoneError is not null)
            return Result<CateringQuote>.Failure(zoneError, CateringFailureCodes.InvalidRequest);

        var now = DateTime.UtcNow;
        var booking = new CateringBookingRow
        {
            Id = Guid.NewGuid(),
            LocationId = command.LocationId,
            AccountGoCustomerId = customerId,
            AccountGoContactId = customerId is null ? null : BlankToNull(command.ContactId),
            CreatedAt = now,
        };
        var lead = new CateringLeadRow
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            LocationId = command.LocationId,
            Source = BlankToNull(command.Source),
            Notes = BlankToNull(command.Notes),
            RequesterName = customerId is null ? BlankToNull(command.ContactName) : null,
            RequesterEmail = customerId is null ? BlankToNull(command.ContactEmail) : null,
            RequesterPhone = customerId is null ? BlankToNull(command.ContactPhone) : null,
            RequesterCompany = customerId is null ? BlankToNull(command.AccountName) : null,
            CreatedAt = now,
        };
        var proposal = NewProposal(booking.Id, 1, command, notes, CateringProposalStatuses.Draft, now, await ChargeTaxesAsync(command.LocationId, command.DeliverByAt, ct),
            CateringCharges.ToJson(await DefaultChargesAsync(ct)));
        db.Bookings.Add(booking);
        db.Leads.Add(lead);
        db.ProposalVersions.Add(proposal);
        AddProposalLines(proposal.Id, built.Lines!);
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(lead.Id, ct))!);
    }

    /// <summary>
    /// A short quote request from /quote (1.5). The lead keeps the guest's answers as given; the draft proposal leaves its style, guests,
    /// venue, clocks and menu empty until staff fill them in. It is a lead and a draft on /quotes, never a job.
    /// </summary>
    public async Task<Result<CateringQuote>> RequestQuoteAsync(CateringQuoteRequestCommand command, CancellationToken ct = default)
    {
        var contactName = BlankToNull(command.ContactName);
        if (contactName is null)
            return Result<CateringQuote>.Failure("Tell us your name.", CateringFailureCodes.InvalidRequest);
        if (BlankToNull(command.ContactEmail) is null && BlankToNull(command.ContactPhone) is null)
            return Result<CateringQuote>.Failure("Leave an email or a phone number so we can reply.", CateringFailureCodes.InvalidRequest);
        if (command.ApproximateGuests is < 1)
            return Result<CateringQuote>.Failure("Guests must be at least 1.", CateringFailureCodes.InvalidRequest);
        var style = BlankToNull(command.ServiceStyle);
        if (style is not null && !CateringQuoteStyles.IsKnown(style))
            return Result<CateringQuote>.Failure("That service style is unknown.", CateringFailureCodes.InvalidRequest);
        if (!await db.Locations.AsNoTracking().AnyAsync(x => x.Id == command.LocationId, ct))
            return Result<CateringQuote>.Failure("That location does not exist.", CateringFailureCodes.NotFound);

        var now = DateTime.UtcNow;
        var booking = new CateringBookingRow
        {
            Id = Guid.NewGuid(),
            LocationId = command.LocationId,
            CreatedAt = now,
        };
        var lead = new CateringLeadRow
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            LocationId = command.LocationId,
            Source = "Quote request",
            RequesterName = contactName,
            RequesterEmail = BlankToNull(command.ContactEmail),
            RequesterPhone = BlankToNull(command.ContactPhone),
            RequesterCompany = BlankToNull(command.Company),
            EventDate = command.EventDate,
            ApproximateGuests = command.ApproximateGuests,
            ServiceStyle = style,
            Budget = BlankToNull(command.Budget),
            Message = BlankToNull(command.Message),
            CreatedAt = now,
        };
        db.Bookings.Add(booking);
        db.Leads.Add(lead);
        db.ProposalVersions.Add(new CateringProposalVersionRow
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            VersionNumber = 1,
            Status = CateringProposalStatuses.Draft,
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(lead.Id, ct))!);
    }

    public async Task<Result<CateringQuote>> AttachCustomerAsync(Guid leadId, AttachCateringCustomerCommand command, CancellationToken ct = default)
    {
        var customerId = BlankToNull(command.CustomerId);
        if (customerId is null)
            return Result<CateringQuote>.Failure("A Geek-Accounting customer id is required.", CateringFailureCodes.InvalidRequest);
        var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null)
            return Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var booking = await db.Bookings.FirstAsync(x => x.Id == lead.BookingId, ct);
        booking.AccountGoCustomerId = customerId;
        booking.AccountGoContactId = BlankToNull(command.ContactId);
        // The customer lives in Geek-Accounting now; catering keeps no copy of who asked.
        lead.RequesterName = null;
        lead.RequesterEmail = null;
        lead.RequesterPhone = null;
        lead.RequesterCompany = null;
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(leadId, ct))!);
    }

    public async Task<CateringQuoteWrite> ReviseQuoteAsync(Guid leadId, uint version, CateringEventCommand command, CancellationToken ct = default)
    {
        var notes = CateringEventNotes.None;
        var error = ValidateEvent(command, requireContact: false) ?? CateringEventNotes.Check(command.EventNotes, out notes) ?? CateringCharges.Check(command.Charges);
        if (error is not null)
            return CateringQuoteWrite.Fail(error, CateringFailureCodes.InvalidRequest);
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null)
            return CateringQuoteWrite.Fail("That quote does not exist.", CateringFailureCodes.NotFound);
        var draft = await db.ProposalVersions.FirstOrDefaultAsync(
            x => x.BookingId == lead.BookingId && x.Status == CateringProposalStatuses.Draft, ct);
        if (draft is null)
            return CateringQuoteWrite.Fail("This quote has no draft to revise.", CateringFailureCodes.InvalidRequest);

        var previous = await db.ProposalLines.AsNoTracking()
            .Where(x => x.ProposalVersionId == draft.Id)
            .ToListAsync(ct);
        var built = await BuildRevisedLinesAsync(command, previous, ct);
        if (built.Error is not null)
            return CateringQuoteWrite.Fail(built.Error, built.Code ?? CateringFailureCodes.InvalidRequest);
        var zoneError = await ProposalZoneErrorAsync(command, ct);
        if (zoneError is not null)
            return CateringQuoteWrite.Fail(zoneError, CateringFailureCodes.InvalidRequest);

        db.Entry(draft).Property(x => x.Version).OriginalValue = version;
        draft.Status = CateringProposalStatuses.Superseded;
        var proposal = NewProposal(lead.BookingId, draft.VersionNumber + 1, command, notes, CateringProposalStatuses.Draft, DateTime.UtcNow,
            await ChargeTaxesAsync(command.LocationId, command.DeliverByAt, ct), draft.Charges);
        db.ProposalVersions.Add(proposal);
        AddProposalLines(proposal.Id, built.Lines!);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await LoadQuoteAsync(leadId, ct);
            return current is null
                ? CateringQuoteWrite.Fail("That quote does not exist.", CateringFailureCodes.NotFound)
                : CateringQuoteWrite.Stale(current);
        }

        return CateringQuoteWrite.Ok((await LoadQuoteAsync(leadId, ct))!);
    }

    public async Task<CateringConfirmWrite> ConfirmQuoteAsync(Guid leadId, uint version, CancellationToken ct = default)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null)
            return CateringConfirmWrite.Fail("That quote does not exist.", CateringFailureCodes.NotFound);
        var draft = await db.ProposalVersions.FirstOrDefaultAsync(
            x => x.BookingId == lead.BookingId && x.Status == CateringProposalStatuses.Draft, ct);
        if (draft is null)
            return CateringConfirmWrite.Fail("This quote has no draft to confirm.", CateringFailureCodes.InvalidRequest);
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == lead.BookingId, ct);
        var lines = await db.ProposalLines.AsNoTracking().Where(x => x.ProposalVersionId == draft.Id).OrderBy(x => x.SortOrder).ToListAsync(ct);
        var missing = MissingOf(draft, lines.Count);
        if (missing.Count > 0)
            return CateringConfirmWrite.Fail(CateringProposalReadiness.Refusal("confirming", missing), CateringFailureCodes.InvalidRequest);
        if (booking.AccountGoCustomerId is null)
            return CateringConfirmWrite.Fail("This quote has no customer yet.", CateringFailureCodes.InvalidRequest);

        db.Entry(draft).Property(x => x.Version).OriginalValue = version;
        draft.Status = CateringProposalStatuses.Confirmed;
        var now = DateTime.UtcNow;
        var fulfillment = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(),
            LocationId = lead.LocationId,
            BookingId = lead.BookingId,
            AccountGoCustomerId = booking.AccountGoCustomerId,
            AccountGoContactId = booking.AccountGoContactId,
            SourceProposalVersionId = draft.Id,
            Channel = CateringChannels.Proposal,
            ServiceStyle = draft.ServiceStyle!,
            GuestCount = draft.GuestCount!.Value,
            Venue = draft.Venue ?? "",
            DietaryNotes = draft.DietaryNotes,
            ClientNote = draft.ClientNote,
            Charges = draft.Charges,
            ChargeTaxes = draft.ChargeTaxes,
            DriverNote = draft.DriverNote,
            InternalNote = draft.InternalNote,
            DietaryNeeds = draft.DietaryNeeds,
            KitchenReadyAt = draft.KitchenReadyAt!.Value,
            DriverPickupAt = draft.DriverPickupAt!.Value,
            DeliverByAt = draft.DeliverByAt!.Value,
            ServeEndAt = draft.ServeEndAt!.Value,
            DeliveryZoneId = draft.DeliveryZoneId,
            DeliveryFeeCents = await FeeOfAsync(draft, ct),
            Status = CateringJobStatuses.Confirmed,
            Revision = 1,
            CreatedAt = now,
        };
        db.Fulfillments.Add(fulfillment);
        foreach (var line in lines)
        {
            db.FulfillmentLines.Add(new CateringFulfillmentLineRow
            {
                Id = Guid.NewGuid(),
                FulfillmentId = fulfillment.Id,
                CateringItemId = line.CateringItemId,
                Name = line.Name,
                PricingMode = line.PricingMode,
                Servings = line.Servings,
                Quantity = line.Quantity,
                UnitPriceCents = line.UnitPriceCents,
                SortOrder = line.SortOrder,
                FollowsGuests = line.FollowsGuests,
                Status = line.Status,
                Section = line.Section,
                ClientNote = line.ClientNote,
                KitchenNote = line.KitchenNote,
                AccountGoTaxId = line.AccountGoTaxId,
                TaxRate = line.TaxRate,
                UnitCostCents = line.UnitCostCents,
                Choices = line.Choices,
            });
        }
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = fulfillment.Id,
            Revision = 1,
            Summary = $"Confirmed from proposal version {draft.VersionNumber}.",
            CreatedAt = now,
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await LoadQuoteAsync(leadId, ct);
            return current is null
                ? CateringConfirmWrite.Fail("That quote does not exist.", CateringFailureCodes.NotFound)
                : CateringConfirmWrite.Stale(current);
        }

        await RecalculateScheduleAsync(fulfillment.BookingId, ct);
        return CateringConfirmWrite.Ok((await LoadJobAsync(fulfillment.Id, ct))!);
    }

    public async Task<Result<CateringProposalLink>> SendProposalLinkAsync(Guid leadId, CancellationToken ct = default)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null)
            return Result<CateringProposalLink>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var draft = await db.ProposalVersions.AsNoTracking()
            .FirstOrDefaultAsync(x => x.BookingId == lead.BookingId && x.Status == CateringProposalStatuses.Draft, ct);
        if (draft is null)
            return Result<CateringProposalLink>.Failure("This quote has no draft to send.", CateringFailureCodes.InvalidRequest);
        var lineCount = await db.ProposalLines.AsNoTracking().CountAsync(x => x.ProposalVersionId == draft.Id, ct);
        var missing = MissingOf(draft, lineCount);
        if (missing.Count > 0)
            return Result<CateringProposalLink>.Failure(CateringProposalReadiness.Refusal("sending", missing), CateringFailureCodes.InvalidRequest);

        var token = CateringProposalLinks.NewToken();
        var now = DateTime.UtcNow;
        if (draft.SentAt is null)
        {
            // 1.6: the first Send freezes the fee, tax rate and terms on this version; sending it again keeps what was frozen.
            var tracked = await db.ProposalVersions.FirstAsync(x => x.Id == draft.Id, ct);
            tracked.DeliveryFeeCents = draft.DeliveryZoneId is Guid zoneId
                ? await db.DeliveryZones.AsNoTracking().Where(x => x.Id == zoneId).Select(x => (int?)x.FeeCents).FirstOrDefaultAsync(ct) ?? 0
                : 0;
            tracked.TaxRatePpm = await db.Locations.AsNoTracking().Where(x => x.Id == lead.LocationId).Select(x => x.TaxRatePpm).FirstOrDefaultAsync(ct);
            tracked.Terms = await db.Businesses.AsNoTracking().Where(x => x.Id == draft.BusinessId).Select(x => x.ProposalTerms).FirstOrDefaultAsync(ct);
            tracked.SentAt = now;
        }
        var open = await db.ProposalLinks
            .Where(x => x.ProposalVersionId == draft.Id && x.RevokedAt == null)
            .ToListAsync(ct);
        foreach (var row in open)
            row.RevokedAt = now;
        db.ProposalLinks.Add(new CateringProposalLinkRow
        {
            Id = Guid.NewGuid(),
            ProposalVersionId = draft.Id,
            TokenHash = CateringProposalLinks.Hash(token),
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return Result<CateringProposalLink>.Success(new CateringProposalLink(token, draft.Id, draft.VersionNumber));
    }

    public async Task<Result<CateringPublicProposal>> OpenProposalAsync(string token, CancellationToken ct = default)
    {
        var proposal = await LoadPublicAsync(token, ct);
        return proposal is null
            ? Result<CateringPublicProposal>.Failure("That link does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringPublicProposal>.Success(proposal);
    }

    public async Task<CateringAcceptWrite> AcceptProposalAsync(string token, uint bookingVersion, CancellationToken ct = default)
    {
        var hash = CateringProposalLinks.Hash(token);
        var link = await db.ProposalLinks.AsNoTracking().FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (link is null)
            return CateringAcceptWrite.Fail("That link does not exist.", CateringFailureCodes.NotFound);
        var draft = await db.ProposalVersions.FirstOrDefaultAsync(x => x.Id == link.ProposalVersionId, ct);
        if (draft is null)
            return CateringAcceptWrite.Fail("That link does not exist.", CateringFailureCodes.NotFound);
        var refusal = CateringProposalLinks.Refusal(link.RevokedAt is not null, draft.Status);
        if (refusal is not null)
            return CateringAcceptWrite.Fail(refusal, CateringFailureCodes.InvalidRequest);

        var booking = await db.Bookings.FirstAsync(x => x.Id == draft.BookingId, ct);
        var lines = await db.ProposalLines.AsNoTracking().Where(x => x.ProposalVersionId == draft.Id).OrderBy(x => x.SortOrder).ToListAsync(ct);
        // A sent proposal always has its customer (sending creates it); one without is not a link a guest can accept.
        if (MissingOf(draft, lines.Count).Count > 0 || booking.AccountGoCustomerId is null)
            return CateringAcceptWrite.Fail("That link does not exist.", CateringFailureCodes.NotFound);
        db.Entry(booking).Property(x => x.Version).OriginalValue = bookingVersion;
        draft.Status = CateringProposalStatuses.Confirmed;
        var now = DateTime.UtcNow;
        var fulfillment = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(),
            LocationId = booking.LocationId,
            BookingId = booking.Id,
            AccountGoCustomerId = booking.AccountGoCustomerId,
            AccountGoContactId = booking.AccountGoContactId,
            SourceProposalVersionId = draft.Id,
            Channel = CateringChannels.Proposal,
            ServiceStyle = draft.ServiceStyle!,
            GuestCount = draft.GuestCount!.Value,
            Venue = draft.Venue ?? "",
            DietaryNotes = draft.DietaryNotes,
            ClientNote = draft.ClientNote,
            Charges = draft.Charges,
            ChargeTaxes = draft.ChargeTaxes,
            DriverNote = draft.DriverNote,
            InternalNote = draft.InternalNote,
            DietaryNeeds = draft.DietaryNeeds,
            KitchenReadyAt = draft.KitchenReadyAt!.Value,
            DriverPickupAt = draft.DriverPickupAt!.Value,
            DeliverByAt = draft.DeliverByAt!.Value,
            ServeEndAt = draft.ServeEndAt!.Value,
            DeliveryZoneId = draft.DeliveryZoneId,
            DeliveryFeeCents = await FeeOfAsync(draft, ct),
            Status = CateringJobStatuses.Confirmed,
            Revision = 1,
            CreatedAt = now,
        };
        db.Fulfillments.Add(fulfillment);
        foreach (var line in lines)
        {
            db.FulfillmentLines.Add(new CateringFulfillmentLineRow
            {
                Id = Guid.NewGuid(),
                FulfillmentId = fulfillment.Id,
                CateringItemId = line.CateringItemId,
                Name = line.Name,
                PricingMode = line.PricingMode,
                Servings = line.Servings,
                Quantity = line.Quantity,
                UnitPriceCents = line.UnitPriceCents,
                SortOrder = line.SortOrder,
                FollowsGuests = line.FollowsGuests,
                Status = line.Status,
                Section = line.Section,
                ClientNote = line.ClientNote,
                KitchenNote = line.KitchenNote,
                AccountGoTaxId = line.AccountGoTaxId,
                TaxRate = line.TaxRate,
                UnitCostCents = line.UnitCostCents,
                Choices = line.Choices,
            });
        }
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = fulfillment.Id,
            Revision = 1,
            Summary = $"Accepted from proposal version {draft.VersionNumber}.",
            CreatedAt = now,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            var current = await LoadPublicAsync(token, ct);
            return current is null
                ? CateringAcceptWrite.Fail("That link does not exist.", CateringFailureCodes.NotFound)
                : CateringAcceptWrite.Stale(current);
        }

        await RecalculateScheduleAsync(fulfillment.BookingId, ct);
        return CateringAcceptWrite.Ok((await LoadJobAsync(fulfillment.Id, ct))!);
    }

    private async Task<CateringPublicProposal?> LoadPublicAsync(string token, CancellationToken ct)
    {
        var hash = CateringProposalLinks.Hash(token);
        var link = await db.ProposalLinks.AsNoTracking().FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (link is null) return null;
        var version = await db.ProposalVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == link.ProposalVersionId, ct);
        if (version is null) return null;
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == version.BookingId, ct);
        var lines = await db.ProposalLines.AsNoTracking()
            .Where(x => x.ProposalVersionId == version.Id)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(ct);
        // Only a complete version is ever sent (1.5); an incomplete one behind a link is treated as no link at all.
        if (MissingOf(version, lines.Count).Count > 0) return null;
        // The client's page: no internal lines and no kitchen notes (Sprint 2.4). Money is computed by the caller from these lines,
        // and an internal line is never in the total anyway.
        var mapped = CateringLineStatuses.ForClient(lines.Select(ToLine));
        return new CateringPublicProposal(
            version.Id,
            version.VersionNumber,
            version.Status,
            CateringProposalLinks.Refusal(link.RevokedAt is not null, version.Status),
            version.GuestCount!.Value,
            version.ServiceStyle!,
            version.Venue ?? "",
            null,
            version.KitchenReadyAt!.Value,
            version.DriverPickupAt!.Value,
            version.DeliverByAt!.Value,
            version.ServeEndAt!.Value,
            booking.Version,
            mapped,
            CateringProposalMoney.Of(mapped, version.DeliveryFeeCents ?? 0, CateringChargeTaxes.Of(version.ChargeTaxes), version.GuestCount!.Value, CateringCharges.Of(version.Charges)),
            version.Terms,
            // The client sees the client note and the dietary needs; never the kitchen, driver or internal note (Sprint 2.5).
            version.ClientNote,
            CateringEventNotes.NeedsOf(version.DietaryNeeds));
    }

    private async Task<CateringJob?> LoadJobAsync(Guid id, CancellationToken ct)
    {
        var row = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null) return null;
        var lines = await db.FulfillmentLines.AsNoTracking().Where(x => x.FulfillmentId == id).OrderBy(x => x.SortOrder).ToListAsync(ct);
        var names = await NamesAsync([row.AccountGoCustomerId], [row.AccountGoContactId], ct);
        // Sprint 3.5: the booking's parts, in deliver-by order, and whether the client sees a subtotal per part.
        IReadOnlyList<CateringPart> parts = row.BookingId is Guid bookingId
            ? await db.Fulfillments.AsNoTracking().Where(x => x.BookingId == bookingId).OrderBy(x => x.DeliverByAt)
                .Select(x => new CateringPart(x.Id, x.PartName, x.DeliverByAt, x.Status, x.Revision)).ToListAsync(ct)
            : [new CateringPart(row.Id, row.PartName, row.DeliverByAt, row.Status, row.Revision)];
        var showSubtotals = row.BookingId is Guid b
            && await db.Bookings.AsNoTracking().Where(x => x.Id == b).Select(x => x.ShowPartSubtotals).FirstOrDefaultAsync(ct);
        return new CateringJob(
            row.Id,
            row.LocationId,
            row.AccountGoCustomerId,
            row.AccountGoContactId,
            NameOf(names.Customers, row.AccountGoCustomerId),
            NameOf(names.Contacts, row.AccountGoContactId),
            row.SourceProposalVersionId,
            row.Channel,
            row.ServiceStyle,
            row.GuestCount,
            row.Venue,
            row.DietaryNotes,
            row.KitchenReadyAt,
            row.DriverPickupAt,
            row.DeliverByAt,
            row.ServeEndAt,
            row.Status,
            row.Revision,
            row.Version,
            lines.Select(ToLine).ToList(),
            row.DeliveryZoneId,
            row.DeliveryZoneId is Guid zoneId
                ? await db.DeliveryZones.AsNoTracking().Where(x => x.Id == zoneId).Select(x => x.Name).FirstOrDefaultAsync(ct)
                : null,
            row.DeliveryFeeCents,
            NotesOf(row.ClientNote, row.DriverNote, row.InternalNote, row.DietaryNeeds),
            row.BookingId,
            row.PartName,
            parts,
            showSubtotals,
            CateringCharges.Of(row.Charges),
            CateringChargeTaxes.Of(row.ChargeTaxes),
            await TaxPointAsync(row.LocationId, row.DeliverByAt, ct),
            await StorefrontFactsAsync(row, ct));
    }

    private static CateringEventNotes NotesOf(string? client, string? driver, string? @internal, string? needs) =>
        new(client, driver, @internal, CateringEventNotes.NeedsOf(needs));

    private async Task<CateringQuote?> LoadQuoteAsync(Guid leadId, CancellationToken ct)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return null;
        var versions = await db.ProposalVersions.AsNoTracking().Where(x => x.BookingId == lead.BookingId).ToListAsync(ct);
        var current = versions.FirstOrDefault(x => x.Status == CateringProposalStatuses.Draft)
            ?? versions.OrderByDescending(x => x.VersionNumber).FirstOrDefault();
        if (current is null) return null;
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == lead.BookingId, ct);
        var lines = await db.ProposalLines.AsNoTracking()
            .Where(x => x.ProposalVersionId == current.Id)
            .OrderBy(x => x.SortOrder)
            .ToListAsync(ct);
        var fulfillmentId = await db.Fulfillments.AsNoTracking()
            .Where(x => x.SourceProposalVersionId == current.Id)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(ct);
        var names = await NamesAsync([booking.AccountGoCustomerId], [booking.AccountGoContactId], ct);
        return new CateringQuote(
            lead.Id,
            lead.BookingId,
            lead.LocationId,
            fulfillmentId,
            NameOf(names.Customers, booking.AccountGoCustomerId) ?? lead.RequesterCompany,
            NameOf(names.Contacts, booking.AccountGoContactId) ?? lead.RequesterName,
            lead.Source,
            lead.Notes,
            new CateringProposal(
                current.Id,
                current.VersionNumber,
                current.GuestCount,
                current.ServiceStyle,
                current.Venue,
                current.DietaryNotes,
                current.KitchenReadyAt,
                current.DriverPickupAt,
                current.DeliverByAt,
                current.ServeEndAt,
                current.Status,
                current.Version,
                lines.Select(ToLine).ToList(),
                current.DeliveryZoneId,
                current.DeliveryFeeCents,
                current.TaxRatePpm,
                current.Terms,
                current.SentAt,
                NotesOf(current.ClientNote, current.DriverNote, current.InternalNote, current.DietaryNeeds),
                CateringCharges.Of(current.Charges),
                CateringChargeTaxes.Of(current.ChargeTaxes)),
            lead.EventDate is null && lead.ApproximateGuests is null && lead.ServiceStyle is null && lead.Budget is null && lead.Message is null
                ? null
                : new CateringQuoteRequest(lead.EventDate, lead.ApproximateGuests, lead.ServiceStyle, lead.Budget, lead.Message),
            booking.AccountGoCustomerId,
            booking.AccountGoContactId,
            lead.RequesterName is null && lead.RequesterEmail is null && lead.RequesterPhone is null && lead.RequesterCompany is null
                ? null
                : new CateringRequester(lead.RequesterName, lead.RequesterEmail, lead.RequesterPhone, lead.RequesterCompany));
    }

    /// <summary>A proposal's zone, when it has one, is a zone of its location and the style is not a pickup. Its minimum is not enforced on a quote.</summary>
    private async Task<string?> ProposalZoneErrorAsync(CateringEventCommand command, CancellationToken ct)
    {
        if (command.DeliveryZoneId is not Guid zoneId || command.ServiceStyle == CateringServiceStyles.Pickup) return null;
        var atLocation = await db.DeliveryZones.AsNoTracking().AnyAsync(x => x.Id == zoneId && x.LocationId == command.LocationId, ct);
        return CateringZoneRules.Refusal(command.ServiceStyle, atLocation, 0, 0);
    }

    /// <summary>The fee a confirmed or accepted version carries to its job: the fee frozen at Send, or the zone's fee for one never sent.</summary>
    private async Task<int> FeeOfAsync(CateringProposalVersionRow version, CancellationToken ct)
    {
        if (version.DeliveryFeeCents is int frozen) return frozen;
        if (version.DeliveryZoneId is not Guid zoneId) return 0;
        return await db.DeliveryZones.AsNoTracking().Where(x => x.Id == zoneId).Select(x => (int?)x.FeeCents).FirstOrDefaultAsync(ct) ?? 0;
    }

    private static IReadOnlyList<string> MissingOf(CateringProposalVersionRow v, int lineCount) =>
        CateringProposalReadiness.Missing(v.GuestCount, v.ServiceStyle, v.KitchenReadyAt, v.DriverPickupAt, v.DeliverByAt, v.ServeEndAt, v.Venue, lineCount);

    /// <summary>
    /// The zone's fee. Staff may take an order under the zone's minimum (Sprint 2.6: a warning, with a reason); a guest may not.
    /// </summary>
    private async Task<(Guid? Id, int Fee, int? Minimum, string? Error)> FeeForAsync(
        CateringEventCommand command, int subtotalCents, CancellationToken ct, bool allowUnderMinimum = false)
    {
        if (command.DeliveryZoneId is not Guid zoneId) return (null, 0, null, null);
        var zone = await db.DeliveryZones.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == zoneId && x.LocationId == command.LocationId, ct);
        var minimum = allowUnderMinimum ? 0 : zone?.MinimumSubtotalCents ?? 0;
        var error = CateringZoneRules.Refusal(command.ServiceStyle, zone is not null, subtotalCents, minimum);
        return error is null ? (zone!.Id, zone.FeeCents, zone.MinimumSubtotalCents, null) : (null, 0, null, error);
    }

    /// <summary>A staff order's warnings (Sprint 2.6): lead times, the day's caps, the zone and its minimum.</summary>
    private async Task<List<CateringOrderWarning>> WarningsAsync(
        CateringEventCommand command, List<BuiltLine> lines, Guid? zoneId, int? zoneMinimum, int subtotalCents, CancellationToken ct)
    {
        var ids = lines.Select(x => x.ItemId).ToArray();
        var leads = await db.Items.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => new { x.Name, x.LeadTimeMinutes }).ToListAsync(ct);
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == command.LocationId, ct);
        CateringCapacity? day = null;
        if (location?.TimeZone is { Length: > 0 } tz)
        {
            var zone = CateringTime.Zone(tz);
            var localDay = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(Utc(command.DeliverByAt), zone));
            day = await CapacityOfAsync(location, localDay, ct);
        }
        return CateringOrderWarnings.For(
            DateTime.UtcNow, Utc(command.DeliverByAt), leads.Select(x => (x.Name, x.LeadTimeMinutes)), day,
            command.GuestCount, command.ServiceStyle, zoneId is not null, subtotalCents, zoneMinimum);
    }

    public async Task<Result<CateringCapacity>> CapacityAsync(Guid locationId, DateOnly day, CancellationToken ct = default)
    {
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == locationId, ct);
        if (location is null) return Result<CateringCapacity>.Failure("That location does not exist.", CateringFailureCodes.NotFound);
        if (string.IsNullOrWhiteSpace(location.TimeZone))
            return Result<CateringCapacity>.Failure("Set this location's time zone in Settings first.", CateringFailureCodes.InvalidRequest);
        return Result<CateringCapacity>.Success(await CapacityOfAsync(location, day, ct));
    }

    /// <summary>Guests and jobs due on the location's local day, cancelled jobs aside.</summary>
    private async Task<CateringCapacity> CapacityOfAsync(CateringLocationRow location, DateOnly day, CancellationToken ct)
    {
        var (start, end) = CateringTime.LocalDay(day, CateringTime.Zone(location.TimeZone!));
        var due = await db.Fulfillments.AsNoTracking()
            .Where(x => x.LocationId == location.Id && x.DeliverByAt >= start && x.DeliverByAt < end && x.Status != CateringJobStatuses.Cancelled)
            .Select(x => x.GuestCount)
            .ToListAsync(ct);
        // Sprint 5.9: the storefront's slots that day (pickup hours; a phone order hears of a blocked day or a full slot).
        var slots = await SlotDayAsync(location, day, delivery: false, orderCents: 0, ct);
        return new CateringCapacity(location.Id, day, due.Sum(), location.DailyGuestCap, due.Count, location.DailyJobCap, slots);
    }

    /// <summary>The storefront's slots on a local day (Sprint 5.2), each open or closed with its reason.</summary>
    public async Task<Result<CateringSlotDay>> SlotsAsync(CateringSlotQuery query, CancellationToken ct = default)
    {
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == query.LocationId, ct);
        if (location is null) return Result<CateringSlotDay>.Failure("That location does not exist.", CateringFailureCodes.NotFound);
        if (string.IsNullOrWhiteSpace(location.TimeZone))
            return Result<CateringSlotDay>.Failure("Set this location's time zone in Settings first.", CateringFailureCodes.InvalidRequest);
        return Result<CateringSlotDay>.Success(await SlotDayAsync(location, query.Date, query.Delivery, Math.Max(0, query.OrderCents), ct, query.Menu));
    }

    private async Task<CateringSlotDay> SlotDayAsync(CateringLocationRow location, DateOnly day, bool delivery, int orderCents, CancellationToken ct,
        string? menu = null)
    {
        var zone = CateringTime.Zone(location.TimeZone!);
        var (start, end) = CateringTime.LocalDay(day, zone);
        var loads = await SlotLoadsAsync(location.Id, start, end, ct);
        var settings = CateringOrderingSettings.FromJson(location.Ordering);
        // Sprint 5.8: the special menu that governs the day lays its overrides over the location's; through a special menu's link,
        // a day outside its dates is closed and says when the menu is offered.
        var specials = await SpecialMenusAsync(location.Id, day, ct);
        var special = CateringSpecialMenus.For(specials, day, menu);
        if (!string.IsNullOrWhiteSpace(menu) && special is null)
        {
            var named = specials.FirstOrDefault(m => string.Equals(m.Slug, menu.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? await SpecialMenuBySlugAsync(menu, ct);
            var why = named is null ? "this menu is not offered" : $"this menu is offered {CateringSpecialMenus.Dates(named)}";
            settings = settings with { BlockedDays = [.. settings.Blocked, new CateringBlockedDay(day, why)] };
        }
        else
        {
            settings = CateringSpecialMenus.Apply(settings, special);
        }
        return CateringSlots.For(location.Id, settings, day, zone, DateTime.UtcNow, delivery, loads, orderCents);
    }

    /// <summary>The location's special menus on a day.</summary>
    private async Task<List<CateringSpecialMenu>> SpecialMenusAsync(Guid locationId, DateOnly day, CancellationToken ct) =>
        (await db.SpecialMenus.AsNoTracking().Where(x => x.LocationId == locationId && x.StartsOn <= day && x.EndsOn >= day).ToListAsync(ct))
            .Select(CateringMenuRepository.ToSpecialMenu).ToList();

    private async Task<CateringSpecialMenu?> SpecialMenuBySlugAsync(string slug, CancellationToken ct)
    {
        var key = slug.Trim().ToLowerInvariant();
        var row = await db.SpecialMenus.AsNoTracking().FirstOrDefaultAsync(x => x.Slug == key, ct);
        return row is null ? null : CateringMenuRepository.ToSpecialMenu(row);
    }

    /// <summary>Every order due between two instants at a location, cancelled ones aside, with its food subtotal (included lines).</summary>
    private async Task<List<CateringSlotLoad>> SlotLoadsAsync(Guid locationId, DateTime start, DateTime end, CancellationToken ct)
    {
        var jobs = await db.Fulfillments.AsNoTracking()
            .Where(x => x.LocationId == locationId && x.DeliverByAt >= start && x.DeliverByAt < end && x.Status != CateringJobStatuses.Cancelled)
            .Select(x => new { x.Id, x.DeliverByAt })
            .ToListAsync(ct);
        var ids = jobs.Select(x => x.Id).ToArray();
        var food = await db.FulfillmentLines.AsNoTracking()
            .Where(x => ids.Contains(x.FulfillmentId) && x.Status == CateringLineStatuses.Included)
            .GroupBy(x => x.FulfillmentId)
            .Select(g => new { g.Key, Cents = g.Sum(x => x.Quantity * x.UnitPriceCents) })
            .ToDictionaryAsync(x => x.Key, x => x.Cents, ct);
        return jobs.Select(x => new CateringSlotLoad(DateTime.SpecifyKind(x.DeliverByAt, DateTimeKind.Utc), food.GetValueOrDefault(x.Id))).ToList();
    }

    /// <summary>The customer's most recent order, cancelled ones aside, and how many orders they have had (Sprint 2.6).</summary>
    public async Task<Result<CateringLastOrder>> LastOrderAsync(string customerId, CancellationToken ct = default)
    {
        var orders = db.Fulfillments.AsNoTracking().Where(x => x.AccountGoCustomerId == customerId && x.Status != CateringJobStatuses.Cancelled);
        var lastId = await orders.OrderByDescending(x => x.DeliverByAt).Select(x => (Guid?)x.Id).FirstOrDefaultAsync(ct);
        if (lastId is not Guid id) return Result<CateringLastOrder>.Failure("This customer has no earlier order.", CateringFailureCodes.NotFound);
        var count = await orders.CountAsync(ct);
        return Result<CateringLastOrder>.Success(new CateringLastOrder((await LoadJobAsync(id, ct))!, count));
    }

    private async Task<Built> BuildFreshLinesAsync(CateringEventCommand command, CancellationToken ct, bool strictChoices = false)
    {
        var inputs = command.Lines ?? [];
        if (inputs.Count == 0) return Built.Fail("Choose at least one menu item.", CateringFailureCodes.InvalidRequest);
        if (inputs.Select(x => x.CateringItemId).Distinct().Count() != inputs.Count)
            return Built.Fail("A menu item can only appear once.", CateringFailureCodes.InvalidRequest);
        var ids = inputs.Select(x => x.CateringItemId).ToArray();
        var items = await db.Items.AsNoTracking().Where(x => ids.Contains(x.Id) && x.LocationId == command.LocationId).ToListAsync(ct);
        if (items.Count != ids.Length)
            return Built.Fail("A menu item does not exist at this location.", CateringFailureCodes.NotFound);
        var byId = items.ToDictionary(x => x.Id);
        var taxes = await TaxesAsync(ct);
        var taxPoint = await TaxPointAsync(command.LocationId, command.DeliverByAt, ct);
        var lines = new List<BuiltLine>();
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            var item = byId[input.CateringItemId];
            var quantityError = QuantityFor(item.PricingMode, item.Servings, command.GuestCount, input.Quantity, out var quantity, out var follows);
            if (quantityError is not null) return Built.Fail(quantityError, CateringFailureCodes.InvalidRequest);
            var bound = Bound(item.Name, item.MinQty, item.MaxQty, quantity);
            if (bound is not null) return Built.Fail(bound, CateringFailureCodes.InvalidRequest);
            var extras = LineExtras(input, out var status, out var section, out var clientNote, out var kitchenNote);
            if (extras is not null) return Built.Fail(extras, CateringFailureCodes.InvalidRequest);
            // Sprint 5.3: the picks, and what they add to the unit price. A guest must complete every group; staff may save it unfinished.
            var choiceError = CateringChoices.Resolve(item.Name, CateringChoices.GroupsOf(item.ChoiceGroups), input.Choices, strictChoices, out var choices);
            if (choiceError is not null) return Built.Fail(choiceError, CateringFailureCodes.InvalidRequest);
            lines.Add(new BuiltLine(item.Id, item.Name, item.PricingMode, item.Servings, quantity,
                input.UnitPriceCents ?? item.UnitPriceCents + CateringChoices.PriceChange(choices),
                follows, status, section, clientNote, kitchenNote, taxes.ForFood(item.TaxCategory, taxPoint), item.UnitCostCents,
                CateringChoices.ToJson(choices)));
        }
        return Built.Ok(lines);
    }

    private async Task<Built> BuildRevisedLinesAsync(CateringEventCommand command, List<CateringProposalLineRow> previous, CancellationToken ct)
    {
        var inputs = command.Lines ?? [];
        if (inputs.Count == 0) return Built.Fail("Choose at least one menu item.", CateringFailureCodes.InvalidRequest);
        if (inputs.Select(x => x.CateringItemId).Distinct().Count() != inputs.Count)
            return Built.Fail("A menu item can only appear once.", CateringFailureCodes.InvalidRequest);
        var previousByItem = previous.ToDictionary(x => x.CateringItemId);
        var allIds = inputs.Select(x => x.CateringItemId).ToArray();
        var freshIds = allIds.Where(id => !previousByItem.ContainsKey(id)).ToArray();
        var items = await db.Items.AsNoTracking()
            .Where(x => allIds.Contains(x.Id) && x.LocationId == command.LocationId)
            .ToListAsync(ct);
        if (freshIds.Any(id => items.All(item => item.Id != id)))
            return Built.Fail("A menu item does not exist at this location.", CateringFailureCodes.NotFound);
        var byId = items.ToDictionary(x => x.Id);
        var taxes = await TaxesAsync(ct);
        var taxPoint = await TaxPointAsync(command.LocationId, command.DeliverByAt, ct);
        var lines = new List<BuiltLine>();
        foreach (var input in inputs)
        {
            if (previousByItem.TryGetValue(input.CateringItemId, out var kept))
            {
                // A kept line keeps a typed quantity unless the editor sends a new one (Sprint 2.4).
                var requested = input.Quantity ?? (kept.FollowsGuests ? null : kept.Quantity);
                var quantityError = QuantityFor(kept.PricingMode, kept.Servings, command.GuestCount, requested, out var quantity, out var follows);
                if (quantityError is not null) return Built.Fail(quantityError, CateringFailureCodes.InvalidRequest);
                byId.TryGetValue(kept.CateringItemId, out var stillThere);
                if (stillThere is not null)
                {
                    var bound = Bound(kept.Name, stillThere.MinQty, stillThere.MaxQty, quantity);
                    if (bound is not null) return Built.Fail(bound, CateringFailureCodes.InvalidRequest);
                }
                var extras = LineExtras(input, out var status, out var section, out var clientNote, out var kitchenNote);
                if (extras is not null) return Built.Fail(extras, CateringFailureCodes.InvalidRequest);
                // Sprint 5.3: a kept line keeps its picks unless new ones are sent; new picks move the price by the difference.
                var keptChoices = CateringChoices.LineOf(kept.Choices);
                var choicesJson = kept.Choices;
                var price = input.UnitPriceCents ?? kept.UnitPriceCents;
                if (input.Choices is not null)
                {
                    var groups = stillThere is not null ? CateringChoices.GroupsOf(stillThere.ChoiceGroups) : [];
                    var choiceError = CateringChoices.Resolve(kept.Name, groups, input.Choices, strict: false, out var picked);
                    if (choiceError is not null) return Built.Fail(choiceError, CateringFailureCodes.InvalidRequest);
                    choicesJson = CateringChoices.ToJson(picked);
                    if (input.UnitPriceCents is null) price = kept.UnitPriceCents - CateringChoices.PriceChange(keptChoices) + CateringChoices.PriceChange(picked);
                }
                // A kept line keeps the tax it was saved with (Sprint 4.2).
                lines.Add(new BuiltLine(kept.CateringItemId, kept.Name, kept.PricingMode, kept.Servings, quantity, price,
                    follows, status, section, clientNote, kitchenNote, kept.AccountGoTaxId is { } keptTax ? new CateringTaxRef(keptTax, kept.TaxRate) : null,
                    kept.UnitCostCents, choicesJson));
            }
            else
            {
                var item = byId[input.CateringItemId];
                var quantityError = QuantityFor(item.PricingMode, item.Servings, command.GuestCount, input.Quantity, out var quantity, out var follows);
                if (quantityError is not null) return Built.Fail(quantityError, CateringFailureCodes.InvalidRequest);
                var bound = Bound(item.Name, item.MinQty, item.MaxQty, quantity);
                if (bound is not null) return Built.Fail(bound, CateringFailureCodes.InvalidRequest);
                var extras = LineExtras(input, out var status, out var section, out var clientNote, out var kitchenNote);
                if (extras is not null) return Built.Fail(extras, CateringFailureCodes.InvalidRequest);
                var choiceError = CateringChoices.Resolve(item.Name, CateringChoices.GroupsOf(item.ChoiceGroups), input.Choices, strict: false, out var choices);
                if (choiceError is not null) return Built.Fail(choiceError, CateringFailureCodes.InvalidRequest);
                lines.Add(new BuiltLine(item.Id, item.Name, item.PricingMode, item.Servings, quantity,
                    input.UnitPriceCents ?? item.UnitPriceCents + CateringChoices.PriceChange(choices),
                    follows, status, section, clientNote, kitchenNote, taxes.ForFood(item.TaxCategory, taxPoint), item.UnitCostCents,
                    CateringChoices.ToJson(choices)));
            }
        }
        return Built.Ok(lines);
    }

    /// <summary>
    /// A per-person line with no requested quantity follows the guest count: ceil(guests / servings). A requested quantity fixes it (Sprint
    /// 2.4): it stays when guests change. A fixed item always needs its quantity.
    /// </summary>
    private static string? QuantityFor(string pricingMode, int? servings, int guestCount, int? requested, out int quantity, out bool followsGuests)
    {
        quantity = 0;
        followsGuests = false;
        if (pricingMode == CateringPricingModes.PerPerson && requested is null)
        {
            var error = CateringQuantities.WithGuestCount(
                [new CateringPricedLine(pricingMode, servings, 0, 0)], guestCount, out var next);
            if (error is not null) return error;
            quantity = next[0].Quantity;
            followsGuests = true;
            return null;
        }
        if (pricingMode is not (CateringPricingModes.PerPerson or CateringPricingModes.Fixed)) return "A line has an unknown pricing mode.";
        if (requested is null or < 1) return "A typed quantity must be at least 1.";
        quantity = requested.Value;
        return null;
    }

    private static string? Bound(string name, int? min, int? max, int quantity)
    {
        if (min is { } lower && quantity < lower) return $"{name} quantity {quantity} is below the minimum of {lower}.";
        if (max is { } upper && quantity > upper) return $"{name} quantity {quantity} is above the maximum of {upper}.";
        return null;
    }

    private static string? ValidateEvent(CateringEventCommand command, bool requireContact)
    {
        if (command.LocationId == Guid.Empty) return "A location is required.";
        if (!CateringServiceStyles.IsKnown(command.ServiceStyle)) return "That service style is unknown.";
        if (command.GuestCount < 1) return "Guest count must be at least 1.";
        if (string.IsNullOrWhiteSpace(command.Venue)) return "A venue is required.";
        if (command.KitchenReadyAt == default || command.DriverPickupAt == default || command.DeliverByAt == default || command.ServeEndAt == default)
            return "The four clocks are required.";
        if (requireContact && string.IsNullOrWhiteSpace(command.ContactName)) return "A contact name is required.";
        return null;
    }

    private static string? ValidateUpdate(UpdateCateringJobCommand command)
    {
        if (!CateringServiceStyles.IsKnown(command.ServiceStyle)) return "That service style is unknown.";
        if (!CateringJobStatuses.IsKnown(command.Status)) return "That job status is unknown.";
        if (command.GuestCount < 1) return "Guest count must be at least 1.";
        if (string.IsNullOrWhiteSpace(command.Venue)) return "A venue is required.";
        if (command.KitchenReadyAt == default || command.DriverPickupAt == default || command.DeliverByAt == default || command.ServeEndAt == default)
            return "The four clocks are required.";
        return null;
    }

    /// <summary>Each field a job update changes, old and new (Sprint 3.1). Clocks are UTC ISO-8601; the reader shows local time.</summary>
    private static List<CateringFieldChange> ChangesOf(CateringFulfillmentRow row, UpdateCateringJobCommand command, CateringEventNotes? cleanNotes)
    {
        var changes = new List<CateringFieldChange>();
        void Add(string field, string label, string? from, string? to)
        {
            if (from != to) changes.Add(new CateringFieldChange(field, label, from, to));
        }
        static string Clock(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);

        Add("guestCount", "Guest count", row.GuestCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            command.GuestCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("serviceStyle", "Service style", row.ServiceStyle, command.ServiceStyle);
        Add("venue", "Venue", row.Venue, command.Venue.Trim());
        Add("kitchenReadyAt", "Kitchen ready", Clock(row.KitchenReadyAt), Clock(Utc(command.KitchenReadyAt)));
        Add("driverPickupAt", "Driver pickup", Clock(row.DriverPickupAt), Clock(Utc(command.DriverPickupAt)));
        Add("deliverByAt", "Deliver by", Clock(row.DeliverByAt), Clock(Utc(command.DeliverByAt)));
        Add("serveEndAt", "Serve end", Clock(row.ServeEndAt), Clock(Utc(command.ServeEndAt)));
        Add("status", "Status", row.Status, command.Status);
        Add("kitchenNote", "Kitchen note", BlankToNull(row.DietaryNotes), BlankToNull(command.DietaryNotes));
        if (command.Charges is not null)
            Add("charges", "Charges", ChargesText(CateringCharges.Of(row.Charges)), ChargesText(command.Charges));
        if (cleanNotes is { } notes)
        {
            Add("clientNote", "Client note", row.ClientNote, notes.Client);
            Add("driverNote", "Driver and setup note", row.DriverNote, notes.Driver);
            Add("internalNote", "Internal note", row.InternalNote, notes.Internal);
            var before = string.Join("; ", CateringEventNotes.Describe(CateringEventNotes.NeedsOf(row.DietaryNeeds)));
            var after = string.Join("; ", CateringEventNotes.Describe(notes.DietaryNeeds));
            Add("dietaryNeeds", "Dietary needs", before.Length == 0 ? null : before, after.Length == 0 ? null : after);
        }
        if (command.ServiceStyle == CateringServiceStyles.Pickup && row.DeliveryZoneId is not null)
            Add("deliveryZone", "Delivery zone", "set", null);
        return changes;
    }

    /// <summary>Each line added, removed, or changed in quantity, price or status; and lines whose notes or section changed (Sprint 3.3).</summary>
    private static IEnumerable<CateringFieldChange> LineChanges(List<CateringFulfillmentLineRow> before, List<BuiltLine> after)
    {
        static string Money(int cents) => $"${cents / 100m:0.00}";
        static string Value(int quantity, int price, string status) =>
            $"{quantity} × {Money(price)}{(status == CateringLineStatuses.Included ? "" : $" · {status}")}";
        var old = before.ToDictionary(x => x.CateringItemId);
        var now = after.ToDictionary(x => x.ItemId);
        foreach (var line in after)
        {
            var field = $"{CateringFieldChanges.LinePrefix}{line.ItemId}";
            var to = Value(line.Quantity, line.UnitPriceCents, line.Status);
            if (!old.TryGetValue(line.ItemId, out var was))
            {
                yield return new CateringFieldChange(field, line.Name, null, to);
                continue;
            }
            var from = Value(was.Quantity, was.UnitPriceCents, was.Status);
            if (from != to) yield return new CateringFieldChange(field, line.Name, from, to);
            if (was.Section != line.Section || was.ClientNote != line.ClientNote || was.KitchenNote != line.KitchenNote)
                yield return new CateringFieldChange($"{CateringFieldChanges.LineNotesPrefix}{line.ItemId}", line.Name,
                    $"{was.Section}|{was.ClientNote}|{was.KitchenNote}", $"{line.Section}|{line.ClientNote}|{line.KitchenNote}");
        }
        foreach (var gone in before.Where(x => !now.ContainsKey(x.CateringItemId)))
            yield return new CateringFieldChange($"{CateringFieldChanges.LinePrefix}{gone.CateringItemId}", gone.Name,
                Value(gone.Quantity, gone.UnitPriceCents, gone.Status), null);
    }

    /// <summary>
    /// "Add a part" (Sprint 3.5): the next fulfillment on the booking. It takes the current part's customer, service, guests, venue, zone
    /// and notes and its own clocks; it starts at revision 1 with no lines. A draft booking's part is a draft; otherwise it is confirmed.
    /// </summary>
    public async Task<Result<CateringJob>> AddPartAsync(Guid id, AddCateringPartCommand command, CancellationToken ct = default)
    {
        var name = BlankToNull(command.PartName);
        var currentName = BlankToNull(command.CurrentPartName);
        if (name is null) return Result<CateringJob>.Failure("Name the part, such as Lunch.", CateringFailureCodes.InvalidRequest);
        if (name.Length > 60 || currentName is { Length: > 60 }) return Result<CateringJob>.Failure("A part name is at most 60 characters.", CateringFailureCodes.InvalidRequest);
        if (command.KitchenReadyAt == default || command.DriverPickupAt == default || command.DeliverByAt == default || command.ServeEndAt == default)
            return Result<CateringJob>.Failure("The four clocks are required.", CateringFailureCodes.InvalidRequest);
        var source = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (source is null) return Result<CateringJob>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        if (source.Status is CateringJobStatuses.Cancelled or CateringJobStatuses.Completed)
            return Result<CateringJob>.Failure($"A {source.Status} job takes no new part.", CateringFailureCodes.InvalidRequest);

        var now = DateTime.UtcNow;
        if (source.BookingId is null)
        {
            // An earlier job without a booking gets one, so its parts share it.
            var booking = new CateringBookingRow
            {
                Id = Guid.NewGuid(), LocationId = source.LocationId, AccountGoCustomerId = source.AccountGoCustomerId,
                AccountGoContactId = source.AccountGoContactId, CreatedAt = now,
            };
            db.Bookings.Add(booking);
            source.BookingId = booking.Id;
        }
        // Naming the current part is a label, not a promise: it does not bump its revision.
        if (source.PartName is null && currentName is not null) source.PartName = currentName;
        var part = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(),
            LocationId = source.LocationId,
            BookingId = source.BookingId,
            AccountGoCustomerId = source.AccountGoCustomerId,
            AccountGoContactId = source.AccountGoContactId,
            PartName = name,
            Channel = source.Channel,
            ServiceStyle = source.ServiceStyle,
            GuestCount = source.GuestCount,
            Venue = source.Venue,
            DeliveryZoneId = source.DeliveryZoneId,
            DeliveryFeeCents = source.DeliveryFeeCents,
            DietaryNotes = source.DietaryNotes,
            ClientNote = source.ClientNote,
            DriverNote = source.DriverNote,
            InternalNote = source.InternalNote,
            DietaryNeeds = source.DietaryNeeds,
            // A new part keeps the percent charges; fees and an amount discount belong to the part they were set on.
            Charges = CateringCharges.ToJson(CateringCharges.Of(source.Charges) is var c
                ? c with { Fees = [], Discount = c.Discount?.RatePpm is null ? null : c.Discount } : CateringCharges.None),
            ChargeTaxes = await ChargeTaxesAsync(source.LocationId, command.DeliverByAt, ct),
            KitchenReadyAt = Utc(command.KitchenReadyAt),
            DriverPickupAt = Utc(command.DriverPickupAt),
            DeliverByAt = Utc(command.DeliverByAt),
            ServeEndAt = Utc(command.ServeEndAt),
            Status = source.Status == CateringJobStatuses.Draft ? CateringJobStatuses.Draft : CateringJobStatuses.Confirmed,
            Revision = 1,
            CreatedAt = now,
        };
        db.Fulfillments.Add(part);
        db.FulfillmentRevisions.Add(new CateringFulfillmentRevisionRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = part.Id,
            Revision = 1,
            Summary = $"Added {name} as a part of the booking.",
            CreatedAt = now,
            Changes = CateringFieldChanges.ToJson([new CateringFieldChange("partName", "Part", null, name)]),
        });
        await db.SaveChangesAsync(ct);
        await RecalculateScheduleAsync(part.BookingId, ct);
        return Result<CateringJob>.Success((await LoadJobAsync(part.Id, ct))!);
    }

    /// <summary>The whole booking's money (Sprint 3.5): each part's total (a cancelled part counts nothing), payments across it, the balance.</summary>
    public async Task<Result<CateringBookingMoney>> BookingMoneyAsync(Guid bookingId, CancellationToken ct = default)
    {
        var booking = await db.Bookings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == bookingId, ct);
        if (booking is null) return Result<CateringBookingMoney>.Failure("That booking does not exist.", CateringFailureCodes.NotFound);
        var parts = await db.Fulfillments.AsNoTracking().Where(x => x.BookingId == bookingId).OrderBy(x => x.DeliverByAt).ToListAsync(ct);
        var money = await MoneyOfAsync(parts, ct);
        var applied = await db.Payments.AsNoTracking().Where(x => x.BookingId == bookingId && x.VoidedAt == null).SumAsync(x => (int?)(x.AmountCents - x.RefundedCents), ct) ?? 0;
        var list = parts.Select(x => new CateringPartMoney(x.Id, x.PartName, x.Status, x.Status == CateringJobStatuses.Cancelled ? 0 : money[x.Id].Total)).ToList();
        var total = list.Sum(x => x.TotalCents);
        return Result<CateringBookingMoney>.Success(new CateringBookingMoney(bookingId, list, total, applied, CateringBalances.Due(total, applied), booking.ShowPartSubtotals));
    }

    public async Task<Result<CateringBookingMoney>> UpdateBookingAsync(Guid bookingId, UpdateCateringBookingCommand command, CancellationToken ct = default)
    {
        var booking = await db.Bookings.FirstOrDefaultAsync(x => x.Id == bookingId, ct);
        if (booking is null) return Result<CateringBookingMoney>.Failure("That booking does not exist.", CateringFailureCodes.NotFound);
        booking.ShowPartSubtotals = command.ShowPartSubtotals;
        await db.SaveChangesAsync(ct);
        return await BookingMoneyAsync(bookingId, ct);
    }

    /// <summary>
    /// What a part still owes for completing (Sprint 3.5): a part completes when the booking owes nothing, so a booking with several
    /// parts answers its balance; a single job answers its own.
    /// </summary>
    internal async Task<int?> CompletionBalanceAsync(Guid fulfillmentId, CancellationToken ct)
    {
        var row = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (row is null) return null;
        if (row.BookingId is Guid bookingId && await db.Fulfillments.AsNoTracking().CountAsync(x => x.BookingId == bookingId, ct) > 1)
        {
            var booking = await BookingMoneyAsync(bookingId, ct);
            return booking.IsSuccess ? booking.Value!.BalanceCents : null;
        }
        var money = await new CateringLedgerRepository(db, TimeProvider.System).JobMoneyAsync(fulfillmentId, ct);
        return money.IsSuccess ? money.Value!.BalanceDueCents : null;
    }

    /// <summary>
    /// Today's "Needs action" queue (Sprint 3.7), sorted by due time: draft jobs to confirm, jobs past deliver-by and not delivered, and
    /// delivered jobs with a balance. <paramref name="locationId"/> narrows it to one location. <paramref name="person"/> is who asks;
    /// every row today is for everyone, and later row kinds (tasks) use it.
    /// </summary>
    public async Task<Result<IReadOnlyList<CateringActionRow>>> ActionQueueAsync(Guid? locationId, string? person, CancellationToken ct = default)
    {
        _ = person;
        var now = DateTime.UtcNow;
        var query = db.Fulfillments.AsNoTracking().Where(x =>
            x.Status == CateringJobStatuses.Draft
            || (x.DeliverByAt < now && (x.Status == CateringJobStatuses.Confirmed || x.Status == CateringJobStatuses.InProduction || x.Status == CateringJobStatuses.OutForDelivery))
            || x.Status == CateringJobStatuses.Delivered);
        if (locationId is Guid only) query = query.Where(x => x.LocationId == only);
        var rows = await query.ToListAsync(ct);
        var names = await NamesAsync(rows.Select(x => x.AccountGoCustomerId), rows.Select(x => x.AccountGoContactId), ct);
        var delivered = rows.Where(x => x.Status == CateringJobStatuses.Delivered).ToList();
        var money = await MoneyOfAsync(delivered, ct);
        var queue = new List<CateringActionRow>();
        foreach (var row in rows)
        {
            var client = NameOf(names.Customers, row.AccountGoCustomerId) ?? NameOf(names.Contacts, row.AccountGoContactId) ?? row.Venue;
            // Sprint 5.6 and 5.7: a storefront order held while its guest pays is nobody's action yet; one over the auto-accept limit
            // waits for Accept or Decline.
            if (row.Status == CateringJobStatuses.Draft && row.HoldExpiresAt is not null) continue;
            var kind = row.Status switch
            {
                CateringJobStatuses.Draft when row.AwaitingAcceptance => CateringActionKinds.AcceptOrder,
                CateringJobStatuses.Draft => CateringActionKinds.Confirm,
                CateringJobStatuses.Delivered => money[row.Id].Balance > 0 ? CateringActionKinds.Collect : null,
                _ => CateringActionKinds.Overdue,
            };
            if (kind is null) continue;
            queue.Add(new CateringActionRow(kind, row.Id, row.LocationId, client, row.GuestCount, row.DeliverByAt, row.Status, row.Version,
                kind == CateringActionKinds.Collect ? money[row.Id].Balance : 0));
        }
        // Sprint 4.8: a deposit or balance that is due or past due, from the moment it falls due.
        var dueBookings = await db.Installments.AsNoTracking().Where(x => x.DueAt <= now).Select(x => x.BookingId).Distinct().ToListAsync(ct);
        foreach (var bookingId in dueBookings)
        {
            var parts = await db.Fulfillments.AsNoTracking().Where(x => x.BookingId == bookingId && x.Status != CateringJobStatuses.Cancelled)
                .OrderBy(x => x.DeliverByAt).ToListAsync(ct);
            if (parts.Count == 0 || (locationId is Guid where && parts.All(x => x.LocationId != where))) continue;
            var schedule = await ScheduleAsync(bookingId, ct);
            if (!schedule.IsSuccess) continue;
            var first = parts[0];
            var partNames = await NamesAsync([first.AccountGoCustomerId], [first.AccountGoContactId], ct);
            var client = NameOf(partNames.Customers, first.AccountGoCustomerId) ?? NameOf(partNames.Contacts, first.AccountGoContactId) ?? first.Venue;
            foreach (var installment in schedule.Value!.Installments.Where(i => i.State is CateringInstallmentStates.Due or CateringInstallmentStates.PastDue))
            {
                queue.Add(new CateringActionRow(
                    installment.State == CateringInstallmentStates.PastDue ? CateringActionKinds.InstallmentPastDue : CateringActionKinds.InstallmentDue,
                    first.Id, first.LocationId, client, first.GuestCount, installment.DueAt, first.Status, first.Version,
                    installment.AmountCents - installment.PaidCents, installment.Label));
            }
        }
        // Track P3.4: a dispute a buyer opened at the provider, until it closes; due when the business must answer it.
        var disputes = await db.PosDisputes.AsNoTracking().Where(x => x.Status == "open" && x.FulfillmentId != null).ToListAsync(ct);
        foreach (var dispute in disputes)
        {
            var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == dispute.FulfillmentId, ct);
            if (job is null || (locationId is Guid only2 && job.LocationId != only2)) continue;
            var jobNames = await NamesAsync([job.AccountGoCustomerId], [job.AccountGoContactId], ct);
            var client = NameOf(jobNames.Customers, job.AccountGoCustomerId) ?? NameOf(jobNames.Contacts, job.AccountGoContactId) ?? job.Venue;
            queue.Add(new CateringActionRow(CateringActionKinds.Dispute, job.Id, job.LocationId, client, job.GuestCount,
                dispute.RespondBy ?? dispute.OpenedAt, job.Status, job.Version, dispute.AmountCents, null, dispute.Reason));
        }
        IReadOnlyList<CateringActionRow> sorted = queue.OrderBy(x => x.DueAt).ToList();
        return Result<IReadOnlyList<CateringActionRow>>.Success(sorted);
    }

    /// <summary>The charges in words, for a revision's change list.</summary>
    private static string? ChargesText(CateringCharges charges)
    {
        static string Pct(int ppm) => $"{ppm / 10_000m:0.##}%";
        var parts = new List<string>();
        if (charges.ServiceCharge is { } s) parts.Add($"{s.Label} {Pct(s.RatePpm)}");
        if (charges.Gratuity is { } g) parts.Add($"{g.Label} {Pct(g.RatePpm)}");
        if (charges.Discount is { } d) parts.Add(d.RatePpm is int r ? $"{d.Label} {Pct(r)}" : $"{d.Label} ${(d.AmountCents ?? 0) / 100m:0.00}");
        foreach (var f in charges.Fees ?? []) parts.Add($"{f.Label} ${f.AmountCents / 100m:0.00}");
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>
    /// Recalculates the booking's payment schedule (Sprint 4.3) after anything that changes its total, its date, its status or what was
    /// paid. A booking whose parts are all drafts or cancelled has no schedule yet; its unpaid installments go. The deposit rule is the
    /// first live part's location's, for its channel and service style; the balance is due before the earliest live part.
    /// </summary>
    internal async Task RecalculateScheduleAsync(Guid? bookingId, CancellationToken ct)
    {
        if (bookingId is not Guid id) return;
        var parts = await db.Fulfillments.AsNoTracking().Where(x => x.BookingId == id).OrderBy(x => x.DeliverByAt).ToListAsync(ct);
        var live = parts.Where(x => x.Status != CateringJobStatuses.Cancelled).ToList();
        var stored = await db.Installments.Where(x => x.BookingId == id).OrderBy(x => x.Number).ToListAsync(ct);
        var paid = await db.Payments.AsNoTracking().Where(x => x.BookingId == id && x.VoidedAt == null).SumAsync(x => (int?)(x.AmountCents - x.RefundedCents), ct) ?? 0;
        IReadOnlyList<CateringPlannedInstallment> plan;
        if (live.Count == 0 || live.All(x => x.Status == CateringJobStatuses.Draft))
        {
            // No schedule before confirmation; what was already paid keeps its installments.
            plan = CateringSchedulePlanner.Plan(stored.Select(ToPlanned).ToList(), paid, 0, null, DateTime.UtcNow, DateTime.UtcNow)
                .Where(x => stored.Any(r => r.Id == x.Id && r.AmountCents == x.AmountCents)).ToList();
        }
        else
        {
            var money = await MoneyOfAsync(parts, ct);
            var total = live.Sum(x => money[x.Id].Total);
            var first = live[0];
            var rules = await db.Locations.AsNoTracking().Where(x => x.Id == first.LocationId).Select(x => x.DepositRules).FirstOrDefaultAsync(ct);
            var rule = CateringDepositRule.For(CateringDepositRule.ListOf(rules), first.Channel, first.ServiceStyle);
            plan = CateringSchedulePlanner.Plan(stored.Select(ToPlanned).ToList(), paid, total, rule, DateTime.UtcNow, first.DeliverByAt);
        }

        var now = DateTime.UtcNow;
        foreach (var row in stored.Where(r => plan.All(p => p.Id != r.Id))) db.Installments.Remove(row);
        foreach (var planned in plan)
        {
            var row = stored.FirstOrDefault(r => r.Id == planned.Id);
            if (row is null)
            {
                db.Installments.Add(new CateringInstallmentRow
                {
                    Id = planned.Id, BookingId = id, Number = planned.Number, Kind = planned.Kind, Label = planned.Label,
                    AmountCents = planned.AmountCents, DueAt = planned.DueAt, CreatedAt = now, UpdatedAt = now,
                });
            }
            else if (row.AmountCents != planned.AmountCents || row.DueAt != planned.DueAt)
            {
                row.AmountCents = planned.AmountCents;
                row.DueAt = planned.DueAt;
                row.UpdatedAt = now;
            }
        }
        await db.SaveChangesAsync(ct);

        // Sprint 4.8: each unpaid installment's due moment is a step of its own; a paid or removed one has none.
        if (db.ActiveBusinessId is Guid business && db.Database.IsRelational())
        {
            var scheduler = new CateringScheduler(db, CateringTenant.For(business));
            var covered = paid;
            foreach (var installment in plan.OrderBy(x => x.Number))
            {
                var key = CateringInstallmentDue.DedupeKey(installment.Id);
                if (covered >= installment.AmountCents)
                {
                    covered -= installment.AmountCents;
                    await scheduler.CancelAsync(CateringInstallmentDue.JobKind, key, ct);
                    continue;
                }
                covered = 0;
                await scheduler.ScheduleAsync(CateringInstallmentDue.JobKind, new CateringInstallmentDue.Payload(id, installment.Id),
                    new DateTimeOffset(DateTime.SpecifyKind(installment.DueAt, DateTimeKind.Utc)), key, ct);
            }
            foreach (var gone in stored.Where(r => plan.All(p => p.Id != r.Id)))
                await scheduler.CancelAsync(CateringInstallmentDue.JobKind, CateringInstallmentDue.DedupeKey(gone.Id), ct);
        }
    }

    private static CateringPlannedInstallment ToPlanned(CateringInstallmentRow row) =>
        new(row.Id, row.Number, row.Kind, row.Label, row.AmountCents, DateTime.SpecifyKind(row.DueAt, DateTimeKind.Utc));

    /// <summary>The booking's schedule as the Money tab shows it (Sprint 4.3): each installment, what is paid against it, and its state.</summary>
    public async Task<Result<CateringSchedule>> ScheduleAsync(Guid bookingId, CancellationToken ct = default)
    {
        var parts = await db.Fulfillments.AsNoTracking().Where(x => x.BookingId == bookingId).OrderBy(x => x.DeliverByAt).ToListAsync(ct);
        if (parts.Count == 0) return Result<CateringSchedule>.Failure("That booking does not exist.", CateringFailureCodes.NotFound);
        var live = parts.Where(x => x.Status != CateringJobStatuses.Cancelled).ToList();
        var money = await MoneyOfAsync(parts, ct);
        var total = live.Sum(x => money[x.Id].Total);
        var payments = await db.Payments.AsNoTracking().Where(x => x.BookingId == bookingId && x.VoidedAt == null).ToListAsync(ct);
        var paid = payments.Sum(x => x.AmountCents - x.RefundedCents);
        var settled = payments.Where(x => x.AccountGoReceiptId != null).Sum(x => x.AmountCents - x.RefundedCents);
        var stored = await db.Installments.AsNoTracking().Where(x => x.BookingId == bookingId).OrderBy(x => x.Number).ToListAsync(ct);
        var first = live.FirstOrDefault() ?? parts[0];
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == first.LocationId, ct);
        var zone = CateringTime.IsValidZone(location?.TimeZone) ? CateringTime.Zone(location!.TimeZone!) : TimeZoneInfo.Utc;
        var installments = CateringSchedulePlanner.Read(stored.Select(ToPlanned).ToList(), paid, settled, DateTime.UtcNow,
            at => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(at, DateTimeKind.Utc), zone)));
        var rule = CateringDepositRule.For(CateringDepositRule.ListOf(location?.DepositRules), first.Channel, first.ServiceStyle);
        return Result<CateringSchedule>.Success(new CateringSchedule(bookingId, total, paid, CateringBalances.Due(total, paid), installments, rule));
    }

    /// <summary>A job's revisions, newest first (Sprint 3.1).</summary>
    public async Task<Result<IReadOnlyList<CateringRevisionEntry>>> HistoryAsync(Guid id, CancellationToken ct = default)
    {
        if (!await db.Fulfillments.AsNoTracking().AnyAsync(x => x.Id == id, ct))
            return Result<IReadOnlyList<CateringRevisionEntry>>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var rows = await db.FulfillmentRevisions.AsNoTracking()
            .Where(x => x.FulfillmentId == id)
            .OrderByDescending(x => x.Revision).ThenByDescending(x => x.CreatedAt)
            .ToListAsync(ct);
        IReadOnlyList<CateringRevisionEntry> entries = rows
            .Select(x => new CateringRevisionEntry(x.Revision, x.Summary, x.CreatedAt, x.AuthorId, x.AuthorName, CateringFieldChanges.Of(x.Changes)))
            .ToList();
        return Result<IReadOnlyList<CateringRevisionEntry>>.Success(entries);
    }

    private static CateringProposalVersionRow NewProposal(Guid bookingId, int number, CateringEventCommand command, CateringEventNotes notes, string status, DateTime now,
        string chargeTaxes, string? previousCharges = null) => new()
    {
        Charges = command.Charges is not null ? CateringCharges.ToJson(command.Charges) : previousCharges ?? "{}",
        ChargeTaxes = chargeTaxes,
        Id = Guid.NewGuid(),
        BookingId = bookingId,
        VersionNumber = number,
        GuestCount = command.GuestCount,
        ServiceStyle = command.ServiceStyle,
        KitchenReadyAt = Utc(command.KitchenReadyAt),
        DriverPickupAt = Utc(command.DriverPickupAt),
        DeliverByAt = Utc(command.DeliverByAt),
        ServeEndAt = Utc(command.ServeEndAt),
        Venue = command.Venue.Trim(),
        DietaryNotes = BlankToNull(command.DietaryNotes),
        ClientNote = notes.Client,
        DriverNote = notes.Driver,
        InternalNote = notes.Internal,
        DietaryNeeds = CateringEventNotes.NeedsJson(notes.DietaryNeeds),
        DeliveryZoneId = command.ServiceStyle == CateringServiceStyles.Pickup ? null : command.DeliveryZoneId,
        Status = status,
        CreatedAt = now,
    };

    private void AddFulfillmentLines(Guid fulfillmentId, List<BuiltLine> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            db.FulfillmentLines.Add(new CateringFulfillmentLineRow
            {
                Id = Guid.NewGuid(),
                FulfillmentId = fulfillmentId,
                CateringItemId = line.ItemId,
                Name = line.Name,
                PricingMode = line.PricingMode,
                Servings = line.Servings,
                Quantity = line.Quantity,
                UnitPriceCents = line.UnitPriceCents,
                SortOrder = i,
                FollowsGuests = line.FollowsGuests,
                Status = line.Status,
                Section = line.Section,
                ClientNote = line.ClientNote,
                KitchenNote = line.KitchenNote,
                AccountGoTaxId = line.Tax?.Id,
                TaxRate = line.Tax?.Rate ?? 0,
                UnitCostCents = line.UnitCostCents,
                Choices = line.Choices,
            });
        }
    }

    private void AddProposalLines(Guid proposalId, List<BuiltLine> lines)
    {
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            db.ProposalLines.Add(new CateringProposalLineRow
            {
                Id = Guid.NewGuid(),
                ProposalVersionId = proposalId,
                CateringItemId = line.ItemId,
                Name = line.Name,
                PricingMode = line.PricingMode,
                Servings = line.Servings,
                Quantity = line.Quantity,
                UnitPriceCents = line.UnitPriceCents,
                SortOrder = i,
                FollowsGuests = line.FollowsGuests,
                Status = line.Status,
                Section = line.Section,
                ClientNote = line.ClientNote,
                KitchenNote = line.KitchenNote,
                AccountGoTaxId = line.Tax?.Id,
                TaxRate = line.Tax?.Rate ?? 0,
                UnitCostCents = line.UnitCostCents,
                Choices = line.Choices,
            });
        }
    }

    /// <summary>Customer and contact names from Geek-Accounting's event-fed copy (P2.3).</summary>
    private async Task<(Dictionary<string, string> Customers, Dictionary<string, string> Contacts)> NamesAsync(
        IEnumerable<string?> customerIds, IEnumerable<string?> contactIds, CancellationToken ct)
    {
        var customers = customerIds.OfType<string>().Distinct().ToArray();
        var contacts = contactIds.OfType<string>().Distinct().ToArray();
        var customerNames = customers.Length == 0
            ? new Dictionary<string, string>()
            : await db.BooksCustomers.AsNoTracking().Where(x => customers.Contains(x.CustomerId)).ToDictionaryAsync(x => x.CustomerId, x => x.Name, ct);
        var contactNames = contacts.Length == 0
            ? new Dictionary<string, string>()
            // One person can belong to several customers (0167): one row per customer, the same name.
            : (await db.BooksContacts.AsNoTracking().Where(x => contacts.Contains(x.ContactId)).Select(x => new { x.ContactId, x.Name }).ToListAsync(ct))
                .GroupBy(x => x.ContactId).ToDictionary(g => g.Key, g => g.First().Name);
        return (customerNames, contactNames);
    }

    private static string? NameOf(Dictionary<string, string> names, string? id) =>
        id is { } key && names.TryGetValue(key, out var name) ? name : null;

    internal static CateringLine ToLine(CateringFulfillmentLineRow row) =>
        new(row.Id, row.CateringItemId, row.Name, row.PricingMode, row.Servings, row.Quantity, row.UnitPriceCents,
            row.FollowsGuests, row.Status, row.Section, row.ClientNote, row.KitchenNote, row.AccountGoTaxId, row.TaxRate, row.UnitCostCents,
            CateringChoices.LineOf(row.Choices));

    private static DateTime Utc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static string? BlankToNull(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    private sealed record BuiltLine(Guid ItemId, string Name, string PricingMode, int? Servings, int Quantity, int UnitPriceCents,
        bool FollowsGuests, string Status, string? Section, string? ClientNote, string? KitchenNote, CateringTaxRef? Tax = null, int? UnitCostCents = null,
        string Choices = "[]");

    /// <summary>The business's tax copy and mapping (Sprint 4.2).</summary>
    private async Task<CateringTaxResolver> TaxesAsync(CancellationToken ct)
    {
        if (db.ActiveBusinessId is not Guid business) return CateringTaxResolver.None;
        var taxes = await db.BooksTaxes.AsNoTracking()
            .Select(x => new CateringBooksTax(x.TaxId, x.Name, x.Rate, x.IsActive, x.EffectiveFrom, x.RetiredFrom, x.ReplacedByTaxId))
            .ToListAsync(ct);
        var mapping = await db.TaxCategories.AsNoTracking().ToDictionaryAsync(x => x.Category, x => x.AccountGoTaxId, ct);
        var fallback = await db.Businesses.AsNoTracking().Where(x => x.Id == business).Select(x => x.AccountGoDefaultTaxId).FirstOrDefaultAsync(ct);
        return new CateringTaxResolver(taxes, mapping, fallback);
    }

    /// <summary>The business's default charges (Sprint 4.6), which new jobs and quotes start with; none when unset.</summary>
    private async Task<CateringCharges?> DefaultChargesAsync(CancellationToken ct)
    {
        if (db.ActiveBusinessId is not Guid business) return null;
        var json = await db.Businesses.AsNoTracking().Where(x => x.Id == business).Select(x => x.DefaultCharges).FirstOrDefaultAsync(ct);
        return json is null ? null : CateringCharges.Of(json);
    }

    /// <summary>The tax point (Sprint 4.2): the event's deliver-by as a date at its location.</summary>
    private async Task<DateOnly> TaxPointAsync(Guid locationId, DateTime deliverByAt, CancellationToken ct)
    {
        var zone = await db.Locations.AsNoTracking().Where(x => x.Id == locationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct);
        var utc = Utc(deliverByAt);
        return CateringTime.IsValidZone(zone) ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(utc, CateringTime.Zone(zone!))) : DateOnly.FromDateTime(utc);
    }

    /// <summary>The charges' taxes for a save at <paramref name="deliverByAt"/> (Sprint 4.2).</summary>
    private async Task<string> ChargeTaxesAsync(Guid locationId, DateTime deliverByAt, CancellationToken ct) =>
        CateringChargeTaxes.ToJson((await TaxesAsync(ct)).ForCharges(await TaxPointAsync(locationId, deliverByAt, ct)));

    /// <summary>A line's status, section and notes as the editor sent them, checked (Sprint 2.4).</summary>
    private static string? LineExtras(CateringLineInput input, out string status, out string? section, out string? clientNote, out string? kitchenNote)
    {
        status = BlankToNull(input.Status) ?? CateringLineStatuses.Included;
        section = BlankToNull(input.Section);
        clientNote = BlankToNull(input.ClientNote);
        kitchenNote = BlankToNull(input.KitchenNote);
        if (!CateringLineStatuses.IsKnown(status)) return "A line is included, optional or internal.";
        if (section is { Length: > 80 }) return "A section name is at most 80 characters.";
        if (clientNote is { Length: > 500 } || kitchenNote is { Length: > 500 }) return "A line note is at most 500 characters.";
        if (input.UnitPriceCents is < 0) return "A price cannot be negative.";
        return null;
    }

    internal static CateringLine ToLine(CateringProposalLineRow row) =>
        new(row.Id, row.CateringItemId, row.Name, row.PricingMode, row.Servings, row.Quantity, row.UnitPriceCents,
            row.FollowsGuests, row.Status, row.Section, row.ClientNote, row.KitchenNote, row.AccountGoTaxId, row.TaxRate, row.UnitCostCents,
            CateringChoices.LineOf(row.Choices));

    private sealed record Built(List<BuiltLine>? Lines, string? Error, string? Code)
    {
        public static Built Ok(List<BuiltLine> lines) => new(lines, null, null);
        public static Built Fail(string error, string code) => new(null, error, code);
    }
}
