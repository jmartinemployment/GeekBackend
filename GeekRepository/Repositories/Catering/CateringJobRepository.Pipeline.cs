using System.Text.Json;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// The quote pipeline (Sprint 7): each quote's stage and its age, the Quotes list and board, Mark contacted and Mark lost with a reason
/// from the business's list, follow-up days that Today shows when they come, the Activity staff log, Duplicate, and the client's past
/// jobs.
/// </summary>
public sealed partial class CateringJobRepository
{
    /// <summary>
    /// The Quotes list and board (7.2, 7.3): every open quote with its stage, value, last activity and follow-up, and the quotes lost in
    /// the last 30 days. A quote whose booking became a confirmed job is a job now and is not listed. Both views read this one list, so
    /// their counts agree.
    /// </summary>
    public async Task<Result<IReadOnlyList<CateringQuoteSummary>>> ListQuotesAsync(CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var lostSince = now.AddDays(-CateringQuoteStages.LostWindowDays);
        var confirmedBookings = await db.Fulfillments.AsNoTracking()
            .Where(x => x.Status != CateringJobStatuses.Draft && x.Status != CateringJobStatuses.Cancelled)
            .Where(x => x.BookingId != null).Select(x => x.BookingId!.Value).Distinct().ToListAsync(ct);
        var leads = await db.Leads.AsNoTracking()
            .Where(x => !confirmedBookings.Contains(x.BookingId) && (x.LostAt == null || x.LostAt >= lostSince))
            .ToListAsync(ct);
        var bookingIds = leads.Select(x => x.BookingId).ToList();
        var bookings = await db.Bookings.AsNoTracking().Where(x => bookingIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var versions = await db.ProposalVersions.AsNoTracking().Where(x => bookingIds.Contains(x.BookingId)).ToListAsync(ct);
        var currentIds = versions.GroupBy(x => x.BookingId).Select(g => CurrentOf(g.ToList())!.Id).ToList();
        var lines = await db.ProposalLines.AsNoTracking().Where(x => currentIds.Contains(x.ProposalVersionId)).ToListAsync(ct);
        var facts = await StageFactsAsync(leads, versions, ct);
        var last = await LastActivityAsync(leads, versions, ct);
        var names = await NamesAsync(bookings.Values.Select(x => x.AccountGoCustomerId), bookings.Values.Select(x => x.AccountGoContactId), ct);

        var items = new List<CateringQuoteSummary>();
        foreach (var lead in leads)
        {
            if (!bookings.TryGetValue(lead.BookingId, out var booking)) continue;
            var current = CurrentOf(versions.Where(v => v.BookingId == lead.BookingId).ToList());
            if (current is null) continue;
            var stage = CateringQuotePipeline.StageOf(facts[lead.Id]);
            if (stage.Stage == CateringQuoteStages.Confirmed) continue;
            var own = lines.Where(l => l.ProposalVersionId == current.Id).ToList();
            items.Add(new CateringQuoteSummary(
                lead.Id,
                NameOf(names.Customers, booking.AccountGoCustomerId) ?? lead.RequesterCompany,
                NameOf(names.Contacts, booking.AccountGoContactId) ?? lead.RequesterName,
                current.VersionNumber,
                current.GuestCount ?? lead.ApproximateGuests,
                current.Venue,
                UtcOrNull(current.DeliverByAt),
                current.Version,
                booking.LocationId,
                lead.EventDate,
                stage.Stage,
                Utc(stage.Since),
                TotalOf(current, own),
                last.TryGetValue(lead.Id, out var at) ? at : Utc(lead.CreatedAt),
                lead.FollowUpOn,
                lead.LostReason,
                lead.Source));
        }
        IReadOnlyList<CateringQuoteSummary> sorted = items
            .OrderBy(x => x.DeliverByAt ?? (x.EventDate is { } d ? d.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc) : DateTime.MaxValue))
            .ToList();
        return Result<IReadOnlyList<CateringQuoteSummary>>.Success(sorted);
    }

    /// <summary>The business's lost reasons, lead sources and follow-up days (Settings › Lists), for every staff member.</summary>
    public async Task<Result<CateringQuoteLists>> QuoteListsAsync(CancellationToken ct = default) =>
        Result<CateringQuoteLists>.Success(await ListsAsync(ct));

    /// <summary>
    /// Settings › Lists (7.1, 7.7): the lost reasons and lead sources (one to 30 each, no repeats) and the follow-up days (1 to 30).
    /// A quote already lost keeps the reason it was given, even when that reason leaves the list.
    /// </summary>
    public async Task<Result<CateringQuoteLists>> UpdateQuoteListsAsync(UpdateCateringQuoteListsCommand command, CancellationToken ct = default)
    {
        var row = db.ActiveBusinessId is Guid id ? await db.Businesses.FirstOrDefaultAsync(x => x.Id == id, ct) : null;
        if (row is null) return Result<CateringQuoteLists>.Failure("That business does not exist.", CateringFailureCodes.NotFound);
        if (command.LostReasons is not null)
        {
            if (CateringQuotePipeline.CheckList("lost reason", command.LostReasons, out var reasons) is { } refusal)
                return Result<CateringQuoteLists>.Failure(refusal, CateringFailureCodes.InvalidRequest);
            row.LostReasons = JsonSerializer.Serialize(reasons);
        }
        if (command.LeadSources is not null)
        {
            if (CateringQuotePipeline.CheckList("lead source", command.LeadSources, out var sources) is { } refusal)
                return Result<CateringQuoteLists>.Failure(refusal, CateringFailureCodes.InvalidRequest);
            row.LeadSources = JsonSerializer.Serialize(sources);
        }
        if (CateringQuotePipeline.CheckDays(command.FollowUpUnopenedDays, command.FollowUpUnansweredDays) is { } days)
            return Result<CateringQuoteLists>.Failure(days, CateringFailureCodes.InvalidRequest);
        if (command.FollowUpUnopenedDays is int unopened) row.FollowUpUnopenedDays = unopened;
        if (command.FollowUpUnansweredDays is int unanswered) row.FollowUpUnansweredDays = unanswered;
        await db.SaveChangesAsync(ct);
        return Result<CateringQuoteLists>.Success(await ListsAsync(ct));
    }

    /// <summary>Mark contacted (7.1, 7.3): a new quote someone has reached.</summary>
    public async Task<Result<CateringQuote>> MarkQuoteContactedAsync(Guid leadId, CateringActor actor, CancellationToken ct = default)
    {
        var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var stage = await StageOfAsync(lead, ct);
        if (CateringQuotePipeline.ContactedRefusal(stage.Stage) is { } refusal)
            return Result<CateringQuote>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var now = DateTime.UtcNow;
        lead.ContactedAt = now;
        AddActivity(lead.Id, CateringQuoteActivityKinds.Contacted, null, actor, now);
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(leadId, ct))!);
    }

    /// <summary>
    /// Mark lost (7.1): only with a reason from the business's list. The client's link stops working (its offer is superseded and the
    /// link revoked), open change requests are answered, and the follow-up goes.
    /// </summary>
    public async Task<Result<CateringQuote>> MarkQuoteLostAsync(Guid leadId, CateringMarkLostCommand command, CateringActor actor, CancellationToken ct = default)
    {
        var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var lists = await ListsAsync(ct);
        var reason = CateringQuotePipeline.ReasonOn(lists.LostReasons, command.Reason);
        if (reason is null)
            return Result<CateringQuote>.Failure("Choose why the quote was lost, from Settings › Lists.", CateringFailureCodes.InvalidRequest);
        var note = command.Note?.Trim();
        if (note is { Length: > CateringQuotePipeline.MaxActivityLength })
            return Result<CateringQuote>.Failure($"Keep the note under {CateringQuotePipeline.MaxActivityLength} characters.", CateringFailureCodes.InvalidRequest);
        await LockBookingAsync(lead.BookingId, ct);
        var stage = await StageOfAsync(lead, ct);
        if (CateringQuotePipeline.LostRefusal(stage.Stage) is { } refusal)
            return Result<CateringQuote>.Failure(refusal, CateringFailureCodes.InvalidRequest);

        var now = DateTime.UtcNow;
        lead.LostAt = now;
        lead.LostReason = reason;
        await SupersedeOffersAsync(lead.BookingId, now, ct);
        var versionIds = await db.ProposalVersions.Where(x => x.BookingId == lead.BookingId).Select(x => x.Id).ToListAsync(ct);
        foreach (var link in await db.ProposalLinks.Where(x => versionIds.Contains(x.ProposalVersionId) && x.RevokedAt == null).ToListAsync(ct))
            link.RevokedAt = now;
        AddActivity(lead.Id, CateringQuoteActivityKinds.Lost, string.IsNullOrEmpty(note) ? reason : $"{reason}. {note}", actor, now);
        await SetFollowUpAsync(lead, null, ct);
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(leadId, ct))!);
    }

    /// <summary>Reopen a lost quote: it goes back to the stage its facts give it. Its old link stays revoked; send it again.</summary>
    public async Task<Result<CateringQuote>> ReopenQuoteAsync(Guid leadId, CateringActor actor, CancellationToken ct = default)
    {
        var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        if (lead.LostAt is null) return Result<CateringQuote>.Failure("This quote is not lost.", CateringFailureCodes.InvalidRequest);
        var now = DateTime.UtcNow;
        lead.LostAt = null;
        lead.LostReason = null;
        AddActivity(lead.Id, CateringQuoteActivityKinds.Reopened, null, actor, now);
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(leadId, ct))!);
    }

    /// <summary>The follow-up day, set or cleared by staff (7.4). Only an open quote before acceptance keeps one.</summary>
    public async Task<Result<CateringQuote>> SetQuoteFollowUpAsync(Guid leadId, CateringFollowUpCommand command, CancellationToken ct = default)
    {
        var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var stage = await StageOfAsync(lead, ct);
        if (command.On is not null && !CateringQuotePipeline.KeepsFollowUp(stage.Stage))
            return Result<CateringQuote>.Failure("An accepted, confirmed or lost quote has no follow-up.", CateringFailureCodes.InvalidRequest);
        var today = CateringTime.LocalDate(DateTime.UtcNow, await ZoneOfAsync(lead.LocationId, ct));
        if (command.On is { } on && (on < today || on > today.AddDays(365)))
            return Result<CateringQuote>.Failure("Choose a follow-up day from today to a year away.", CateringFailureCodes.InvalidRequest);
        await SetFollowUpAsync(lead, command.On, ct);
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(leadId, ct))!);
    }

    /// <summary>
    /// Log a follow-up, a call or a note (7.4). A follow-up or a call moves the follow-up day forward from today by the business's days
    /// for the quote's stage (7.7); a note leaves it.
    /// </summary>
    public async Task<Result<CateringQuote>> LogQuoteActivityAsync(Guid leadId, CateringQuoteActivityCommand command, CancellationToken ct = default)
    {
        if (CateringQuoteActivityKinds.Check(command.Kind, command.Body) is { } refusal)
            return Result<CateringQuote>.Failure(refusal, CateringFailureCodes.InvalidRequest);
        var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var now = DateTime.UtcNow;
        AddActivity(lead.Id, command.Kind!, command.Body, new CateringActor(command.UserId, command.UserName), now);
        if (command.Kind is CateringQuoteActivityKinds.FollowUp or CateringQuoteActivityKinds.Call)
            await MoveFollowUpForwardAsync(lead, ct);
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(leadId, ct))!);
    }

    /// <summary>
    /// Duplicate (7.4): a new quote for the same client and request, with the current version copied as its draft version 1. Nothing
    /// sent is copied: no link, no frozen fee, tax rate or terms.
    /// </summary>
    public async Task<Result<CateringQuote>> DuplicateQuoteAsync(Guid leadId, CancellationToken ct = default)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return Result<CateringQuote>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == lead.BookingId, ct);
        var current = CurrentOf(await db.ProposalVersions.AsNoTracking().Where(x => x.BookingId == lead.BookingId).ToListAsync(ct));
        if (current is null) return Result<CateringQuote>.Failure("That quote has no version to copy.", CateringFailureCodes.InvalidRequest);
        var lines = await db.ProposalLines.AsNoTracking().Where(x => x.ProposalVersionId == current.Id).OrderBy(x => x.SortOrder).ToListAsync(ct);

        var now = DateTime.UtcNow;
        var copyBooking = new CateringBookingRow
        {
            Id = Guid.NewGuid(),
            LocationId = booking.LocationId,
            AccountId = booking.AccountId,
            ContactId = booking.ContactId,
            AccountGoCustomerId = booking.AccountGoCustomerId,
            AccountGoContactId = booking.AccountGoContactId,
            PoNumber = booking.PoNumber,
            CostCenter = booking.CostCenter,
            TaxExemptRequested = booking.TaxExemptRequested,
            ShowPartSubtotals = booking.ShowPartSubtotals,
            CreatedAt = now,
        };
        var copyLead = new CateringLeadRow
        {
            Id = Guid.NewGuid(),
            BookingId = copyBooking.Id,
            LocationId = lead.LocationId,
            Source = lead.Source,
            Notes = lead.Notes,
            EventDate = lead.EventDate,
            ApproximateGuests = lead.ApproximateGuests,
            ServiceStyle = lead.ServiceStyle,
            Budget = lead.Budget,
            Message = lead.Message,
            RequesterName = lead.RequesterName,
            RequesterEmail = lead.RequesterEmail,
            RequesterPhone = lead.RequesterPhone,
            RequesterCompany = lead.RequesterCompany,
            CreatedAt = now,
        };
        var copy = CopyVersion(current, 1, now);
        copy.BookingId = copyBooking.Id;
        copy.Status = CateringProposalStatuses.Draft;
        copy.SentAt = null;
        copy.Terms = null;
        copy.TaxRatePpm = null;
        copy.DeliveryFeeCents = null;
        copy.ChoicesLockAt = null;
        db.Bookings.Add(copyBooking);
        db.Leads.Add(copyLead);
        db.ProposalVersions.Add(copy);
        foreach (var line in lines) db.ProposalLines.Add(CopyLine(line, copy.Id));
        await db.SaveChangesAsync(ct);
        return Result<CateringQuote>.Success((await LoadQuoteAsync(copyLead.Id, ct))!);
    }

    // ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The version a quote shows: its draft, else the accepted one, else the confirmed one, else the newest.</summary>
    private static CateringProposalVersionRow? CurrentOf(IReadOnlyList<CateringProposalVersionRow> versions) =>
        versions.FirstOrDefault(x => x.Status == CateringProposalStatuses.Draft)
        ?? versions.FirstOrDefault(x => x.Status == CateringProposalStatuses.Accepted)
        ?? versions.FirstOrDefault(x => x.Status == CateringProposalStatuses.Confirmed)
        ?? versions.OrderByDescending(x => x.VersionNumber).FirstOrDefault();

    /// <summary>The client's total for a complete version; null while something it needs is missing.</summary>
    private static int? TotalOf(CateringProposalVersionRow v, List<CateringProposalLineRow> own) =>
        MissingOf(v, own.Count).Count > 0
            ? null
            : CateringProposalMoney.Of(CateringLineStatuses.ForClient(own.Select(ToLine)), v.DeliveryFeeCents ?? 0, CateringChargeTaxes.Of(v.ChargeTaxes),
                v.GuestCount!.Value, CateringCharges.Of(v.Charges)).TotalCents;

    /// <summary>Each lead's stage facts, read in one pass for a list.</summary>
    private async Task<Dictionary<Guid, CateringStageFacts>> StageFactsAsync(IReadOnlyList<CateringLeadRow> leads,
        IReadOnlyList<CateringProposalVersionRow> versions, CancellationToken ct)
    {
        var bookingIds = leads.Select(x => x.BookingId).ToList();
        var versionIds = versions.Select(x => x.Id).ToList();
        var bookingOf = versions.ToDictionary(x => x.Id, x => x.BookingId);
        var links = await db.ProposalLinks.AsNoTracking().Where(x => versionIds.Contains(x.ProposalVersionId)).ToListAsync(ct);
        var newest = links.GroupBy(x => bookingOf[x.ProposalVersionId]).ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.CreatedAt).First());
        var accepted = await db.ProposalAcceptances.AsNoTracking().Where(x => bookingIds.Contains(x.BookingId))
            .ToDictionaryAsync(x => x.BookingId, x => x.AcceptedAt, ct);
        var confirmed = (await db.Fulfillments.AsNoTracking()
                .Where(x => x.BookingId != null && bookingIds.Contains(x.BookingId.Value)
                    && x.Status != CateringJobStatuses.Draft && x.Status != CateringJobStatuses.Cancelled)
                .Select(x => new { x.BookingId, x.CreatedAt }).ToListAsync(ct))
            .GroupBy(x => x.BookingId!.Value).ToDictionary(g => g.Key, g => g.Min(x => x.CreatedAt));
        return leads.ToDictionary(lead => lead.Id, lead =>
        {
            var link = newest.TryGetValue(lead.BookingId, out var l) ? l : null;
            return new CateringStageFacts(
                Utc(lead.CreatedAt),
                UtcOrNull(lead.ContactedAt),
                link is null ? null : Utc(link.CreatedAt),
                UtcOrNull(link?.FirstViewedAt),
                accepted.TryGetValue(lead.BookingId, out var a) ? Utc(a) : null,
                confirmed.TryGetValue(lead.BookingId, out var c) ? Utc(c) : null,
                UtcOrNull(lead.LostAt));
        });
    }

    private async Task<CateringStage> StageOfAsync(CateringLeadRow lead, CancellationToken ct)
    {
        var versions = await db.ProposalVersions.AsNoTracking().Where(x => x.BookingId == lead.BookingId).ToListAsync(ct);
        var facts = await StageFactsAsync([lead], versions, ct);
        return CateringQuotePipeline.StageOf(facts[lead.Id]);
    }

    /// <summary>The newest thing that happened on each quote, for the list's "Last" column.</summary>
    private async Task<Dictionary<Guid, DateTime>> LastActivityAsync(IReadOnlyList<CateringLeadRow> leads,
        IReadOnlyList<CateringProposalVersionRow> versions, CancellationToken ct)
    {
        var leadIds = leads.Select(x => x.Id).ToList();
        var bookingIds = leads.Select(x => x.BookingId).ToList();
        var versionIds = versions.Select(x => x.Id).ToList();
        var bookingOf = versions.ToDictionary(x => x.Id, x => x.BookingId);
        var times = new Dictionary<Guid, List<DateTime>>();
        void Add(Guid bookingId, DateTime? at)
        {
            if (at is null) return;
            if (!times.TryGetValue(bookingId, out var list)) times[bookingId] = list = [];
            list.Add(at.Value);
        }
        foreach (var lead in leads)
        {
            Add(lead.BookingId, lead.CreatedAt);
            Add(lead.BookingId, lead.ContactedAt);
            Add(lead.BookingId, lead.LostAt);
        }
        foreach (var v in versions) Add(v.BookingId, v.CreatedAt);
        foreach (var link in await db.ProposalLinks.AsNoTracking().Where(x => versionIds.Contains(x.ProposalVersionId)).ToListAsync(ct))
        {
            Add(bookingOf[link.ProposalVersionId], link.CreatedAt);
            Add(bookingOf[link.ProposalVersionId], link.FirstViewedAt);
        }
        foreach (var change in await db.ProposalChangeRequests.AsNoTracking().Where(x => bookingIds.Contains(x.BookingId)).ToListAsync(ct))
            Add(change.BookingId, change.CreatedAt);
        foreach (var acceptance in await db.ProposalAcceptances.AsNoTracking().Where(x => bookingIds.Contains(x.BookingId)).ToListAsync(ct))
            Add(acceptance.BookingId, acceptance.AcceptedAt);
        var bookingOfLead = leads.ToDictionary(x => x.Id, x => x.BookingId);
        foreach (var entry in await db.LeadActivities.AsNoTracking().Where(x => leadIds.Contains(x.LeadId)).ToListAsync(ct))
            Add(bookingOfLead[entry.LeadId], entry.CreatedAt);
        return leads.ToDictionary(x => x.Id, x => Utc(times[x.BookingId].Max()));
    }

    private async Task<CateringQuoteLists> ListsAsync(CancellationToken ct)
    {
        var row = db.ActiveBusinessId is Guid id ? await db.Businesses.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) : null;
        if (row is null)
            return new CateringQuoteLists(CateringQuotePipeline.DefaultLostReasons, CateringQuotePipeline.DefaultLeadSources,
                CateringQuotePipeline.DefaultUnopenedDays, CateringQuotePipeline.DefaultUnansweredDays);
        return new CateringQuoteLists(ListOf(row.LostReasons), ListOf(row.LeadSources), row.FollowUpUnopenedDays, row.FollowUpUnansweredDays);
    }

    internal static IReadOnlyList<string> ListOf(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json)?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void AddActivity(Guid leadId, string kind, string? body, CateringActor actor, DateTime now) =>
        db.LeadActivities.Add(new CateringLeadActivityRow
        {
            Id = Guid.NewGuid(),
            LeadId = leadId,
            Kind = kind,
            Body = string.IsNullOrWhiteSpace(body) ? null : body.Trim(),
            CreatedBy = actor.UserId,
            CreatedByName = string.IsNullOrWhiteSpace(actor.Name) ? null : actor.Name.Trim(),
            CreatedAt = now,
        });

    /// <summary>
    /// Moves the follow-up forward (7.7) after a Send, the first open of the newest link, or a logged follow-up or call: from today by the
    /// business's days for the quote's stage. A quote past the point of following up (accepted, confirmed, lost) loses its follow-up.
    /// </summary>
    private async Task MoveFollowUpForwardAsync(CateringLeadRow lead, CancellationToken ct)
    {
        var stage = await StageOfAsync(lead, ct);
        if (!CateringQuotePipeline.KeepsFollowUp(stage.Stage))
        {
            await SetFollowUpAsync(lead, null, ct);
            return;
        }
        var lists = await ListsAsync(ct);
        var today = CateringTime.LocalDate(DateTime.UtcNow, await ZoneOfAsync(lead.LocationId, ct));
        await SetFollowUpAsync(lead, CateringQuotePipeline.FollowUpAfter(today, stage.Stage, lists.FollowUpUnopenedDays, lists.FollowUpUnansweredDays), ct);
    }

    /// <summary>Clears the follow-up when the quote no longer keeps one (accepted, confirmed or lost).</summary>
    private async Task ClearFollowUpIfDoneAsync(Guid leadId, CancellationToken ct)
    {
        var lead = await db.Leads.FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead?.FollowUpOn is null) return;
        if (CateringQuotePipeline.KeepsFollowUp((await StageOfAsync(lead, ct)).Stage)) return;
        await SetFollowUpAsync(lead, null, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Sets the lead's follow-up day and its scheduled step: at the start of that day in the location's time, Today refreshes for
    /// everyone with it open (7.7). Clearing it removes the step. Nothing sweeps for due follow-ups.
    /// </summary>
    private async Task SetFollowUpAsync(CateringLeadRow lead, DateOnly? on, CancellationToken ct)
    {
        lead.FollowUpOn = on;
        if (db.ActiveBusinessId is not Guid business || !db.Database.IsRelational()) return;
        var scheduler = new CateringScheduler(db, CateringTenant.For(business));
        var key = CateringTodayRefresh.FollowUpKey(lead.Id);
        if (on is { } day)
        {
            var start = CateringTime.LocalDay(day, await ZoneOfAsync(lead.LocationId, ct)).StartUtc;
            await scheduler.ScheduleAsync(CateringTodayRefresh.FollowUpKind, new CateringTodayRefresh.Payload(lead.Id),
                new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)), key, ct);
        }
        else
        {
            await scheduler.CancelAsync(CateringTodayRefresh.FollowUpKind, key, ct);
        }
    }

    /// <summary>Where the quote stands, for the quote screen (7.4): stage, follow-up, and the client's earlier confirmed jobs.</summary>
    private async Task<CateringQuotePipelineFacts> PipelineFactsAsync(CateringLeadRow lead, CateringBookingRow booking,
        IReadOnlyList<CateringProposalVersionRow> versions, CancellationToken ct)
    {
        var facts = await StageFactsAsync([lead], versions, ct);
        var stage = CateringQuotePipeline.StageOf(facts[lead.Id]);
        var count = 0;
        DateTime? lastBooked = null;
        if (booking.AccountGoCustomerId is { } customer)
        {
            var before = await db.Fulfillments.AsNoTracking()
                .Where(x => x.AccountGoCustomerId == customer && x.BookingId != booking.Id
                    && x.Status != CateringJobStatuses.Draft && x.Status != CateringJobStatuses.Cancelled)
                .Select(x => x.DeliverByAt).ToListAsync(ct);
            count = before.Count;
            lastBooked = before.Count == 0 ? null : Utc(before.Max());
        }
        return new CateringQuotePipelineFacts(stage.Stage, Utc(stage.Since), UtcOrNull(lead.ContactedAt), UtcOrNull(lead.LostAt), lead.LostReason,
            lead.FollowUpOn, count, lastBooked);
    }

    /// <summary>The quote's own Activity lines (7.4): follow-ups, calls, notes, contacted, lost and reopened.</summary>
    private async Task<List<CateringQuoteActivity>> LeadActivityAsync(Guid leadId, CancellationToken ct) =>
        (await db.LeadActivities.AsNoTracking().Where(x => x.LeadId == leadId).ToListAsync(ct))
            .Select(x => new CateringQuoteActivity(x.Kind, Utc(x.CreatedAt), CateringQuoteActivityKinds.Text(x.Kind, x.Body, x.CreatedByName)))
            .ToList();

    /// <summary>Today's follow-up rows (7.7): each open quote whose follow-up day has come in its location's time.</summary>
    private async Task<List<CateringActionRow>> FollowUpRowsAsync(Guid? locationId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var horizon = DateOnly.FromDateTime(now).AddDays(1);
        var query = db.Leads.AsNoTracking().Where(x => x.FollowUpOn != null && x.FollowUpOn <= horizon && x.LostAt == null);
        if (locationId is Guid only) query = query.Where(x => x.LocationId == only);
        var leads = await query.ToListAsync(ct);
        if (leads.Count == 0) return [];
        var bookingIds = leads.Select(x => x.BookingId).ToList();
        var versions = await db.ProposalVersions.AsNoTracking().Where(x => bookingIds.Contains(x.BookingId)).ToListAsync(ct);
        var facts = await StageFactsAsync(leads, versions, ct);
        var bookings = await db.Bookings.AsNoTracking().Where(x => bookingIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var names = await NamesAsync(bookings.Values.Select(x => x.AccountGoCustomerId), bookings.Values.Select(x => x.AccountGoContactId), ct);
        var rows = new List<CateringActionRow>();
        foreach (var lead in leads)
        {
            var zone = await ZoneOfAsync(lead.LocationId, ct);
            var today = CateringTime.LocalDate(now, zone);
            if (lead.FollowUpOn > today) continue;
            var stage = CateringQuotePipeline.StageOf(facts[lead.Id]);
            if (!CateringQuotePipeline.KeepsFollowUp(stage.Stage)) continue;
            var booking = bookings[lead.BookingId];
            var current = CurrentOf(versions.Where(v => v.BookingId == lead.BookingId).ToList());
            var client = NameOf(names.Customers, booking.AccountGoCustomerId) ?? NameOf(names.Contacts, booking.AccountGoContactId)
                ?? lead.RequesterCompany ?? lead.RequesterName;
            rows.Add(new CateringActionRow(CateringActionKinds.FollowUp, lead.Id, lead.LocationId, client,
                current?.GuestCount ?? lead.ApproximateGuests ?? 0, CateringTime.LocalDay(lead.FollowUpOn!.Value, zone).StartUtc, stage.Stage, 0, 0, null,
                CateringQuotePipeline.FollowUpNote(stage, CateringTime.LocalDate(stage.Since, zone), today)));
        }
        return rows;
    }
}
