using System.Text.Json;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data.Entities.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

/// <summary>
/// The proposal page (Sprint 6): offers of one to three versions on one link, the link's states, the first open, the client's picks and
/// acceptance, change requests, the deposit due on acceptance, and the quote's versions and activity.
/// </summary>
public sealed partial class CateringJobRepository
{
    private static readonly JsonSerializerOptions OfferJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Send (1.6, 6.5, 6.6): offers the draft, or two or three versions together, on a new link with its expiry and the day choices close.
    /// The first Send of a version freezes its fee, tax rate and terms. Older links of the booking are revoked, open offers superseded,
    /// and open change requests answered.
    /// </summary>
    public async Task<Result<CateringProposalLink>> SendProposalLinkAsync(Guid leadId, CateringSendOfferCommand? offer = null, CancellationToken ct = default)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null)
            return Result<CateringProposalLink>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        if (await db.ProposalAcceptances.AsNoTracking().AnyAsync(x => x.BookingId == lead.BookingId, ct))
            return Result<CateringProposalLink>.Failure("The client already accepted this proposal.", CateringFailureCodes.InvalidRequest);
        if (lead.LostAt is not null)
            return Result<CateringProposalLink>.Failure("This quote is marked lost. Reopen it before sending.", CateringFailureCodes.InvalidRequest);
        var versions = await db.ProposalVersions.Where(x => x.BookingId == lead.BookingId).ToListAsync(ct);
        var draft = versions.FirstOrDefault(x => x.Status == CateringProposalStatuses.Draft);
        var wanted = offer?.VersionIds is { Count: > 0 } ids ? ids.ToList() : draft is null ? [] : [draft.Id];
        if (wanted.Count == 0)
            return Result<CateringProposalLink>.Failure("This quote has no draft to send.", CateringFailureCodes.InvalidRequest);
        if (wanted.Count > CateringProposalPage.MaxOptions)
            return Result<CateringProposalLink>.Failure("Offer at most three versions together.", CateringFailureCodes.InvalidRequest);
        if (wanted.Distinct().Count() != wanted.Count)
            return Result<CateringProposalLink>.Failure("A version is offered twice.", CateringFailureCodes.InvalidRequest);
        var offered = new List<CateringProposalVersionRow>();
        foreach (var id in wanted)
        {
            var version = versions.FirstOrDefault(x => x.Id == id);
            if (version is null || version.Status is not (CateringProposalStatuses.Draft or CateringProposalStatuses.Superseded) || version.ChosenByClient)
                return Result<CateringProposalLink>.Failure("Only this quote's own versions can be offered.", CateringFailureCodes.InvalidRequest);
            var lineCount = await db.ProposalLines.AsNoTracking().CountAsync(x => x.ProposalVersionId == version.Id, ct);
            var missing = MissingOf(version, lineCount);
            if (missing.Count > 0)
                return Result<CateringProposalLink>.Failure(
                    (wanted.Count > 1 ? $"Version {version.VersionNumber}: " : "") + CateringProposalReadiness.Refusal("sending", missing),
                    CateringFailureCodes.InvalidRequest);
            offered.Add(version);
        }

        var now = DateTime.UtcNow;
        var zone = await ZoneOfAsync(lead.LocationId, ct);
        var today = CateringTime.LocalDate(now, zone);
        var eventDay = offered.Min(v => CateringTime.LocalDate(v.DeliverByAt!.Value, zone));
        var expiresOn = offer?.ExpiresOn ?? (today.AddDays(CateringProposalPage.DefaultExpiryDays) < eventDay ? today.AddDays(CateringProposalPage.DefaultExpiryDays) : eventDay);
        if (expiresOn < today) return Result<CateringProposalLink>.Failure("The link's last day can't be in the past.", CateringFailureCodes.InvalidRequest);
        if (expiresOn > today.AddDays(365)) return Result<CateringProposalLink>.Failure("The link's last day is at most a year away.", CateringFailureCodes.InvalidRequest);
        if (offer?.ChoicesLockOn is { } lockOn && (lockOn <= today || lockOn > expiresOn))
            return Result<CateringProposalLink>.Failure("Choices close after today and no later than the link's last day.", CateringFailureCodes.InvalidRequest);
        var expiresAt = CateringTime.LocalDay(expiresOn, zone).EndUtc;
        DateTime? lockAt = offer?.ChoicesLockOn is { } close ? CateringTime.LocalDay(close, zone).StartUtc : null;

        foreach (var version in offered)
        {
            if (version.SentAt is null)
            {
                // 1.6: the first Send freezes the fee, tax rate and terms on this version; sending it again keeps what was frozen.
                version.DeliveryFeeCents = version.DeliveryZoneId is Guid zoneId
                    ? await db.DeliveryZones.AsNoTracking().Where(x => x.Id == zoneId).Select(x => (int?)x.FeeCents).FirstOrDefaultAsync(ct) ?? 0
                    : 0;
                version.TaxRatePpm = await db.Locations.AsNoTracking().Where(x => x.Id == lead.LocationId).Select(x => x.TaxRatePpm).FirstOrDefaultAsync(ct);
                version.Terms = await db.Businesses.AsNoTracking().Where(x => x.Id == version.BusinessId).Select(x => x.ProposalTerms).FirstOrDefaultAsync(ct);
                version.SentAt = now;
            }
            version.ChoicesLockAt = lockAt;
        }

        var versionIds = versions.Select(x => x.Id).ToList();
        foreach (var row in await db.ProposalLinks.Where(x => versionIds.Contains(x.ProposalVersionId) && x.RevokedAt == null).ToListAsync(ct))
            row.RevokedAt = now;
        foreach (var open in await db.ProposalOffers.Where(x => x.BookingId == lead.BookingId && x.SupersededAt == null && x.ClosedAt == null).ToListAsync(ct))
            open.SupersededAt = now;
        await ResolveChangesAsync(lead.BookingId, now, ct);

        var offerRow = new CateringProposalOfferRow
        {
            Id = Guid.NewGuid(),
            BookingId = lead.BookingId,
            VersionIds = JsonSerializer.Serialize(wanted, OfferJson),
            CreatedAt = now,
        };
        db.ProposalOffers.Add(offerRow);
        // The link references the offer (proposal_links.offer_id); the model declares no navigation, so the offer is written first.
        await db.SaveChangesAsync(ct);
        var token = CateringProposalLinks.NewToken();
        var link = new CateringProposalLinkRow
        {
            Id = Guid.NewGuid(),
            ProposalVersionId = offered[0].Id,
            TokenHash = CateringProposalLinks.Hash(token),
            CreatedAt = now,
            OfferId = offerRow.Id,
            ExpiresAt = expiresAt,
        };
        db.ProposalLinks.Add(link);
        await db.SaveChangesAsync(ct);
        // 7.7: a sent quote is followed up if it is not opened within the business's days.
        var tracked = await db.Leads.FirstAsync(x => x.Id == lead.Id, ct);
        await MoveFollowUpForwardAsync(tracked, ct);
        await db.SaveChangesAsync(ct);
        return Result<CateringProposalLink>.Success(new CateringProposalLink(token, offered[0].Id, offered[0].VersionNumber, link.Id, offerRow.Id,
            offered.Select(v => v.VersionNumber).ToList(), expiresAt));
    }

    /// <summary>The page behind a link (6.5). The first open of a link is recorded (6.1) and answered with FirstView.</summary>
    public async Task<Result<CateringProposalPageView>> OpenProposalAsync(string token, CancellationToken ct = default)
    {
        var hash = CateringProposalLinks.Hash(token);
        var link = await db.ProposalLinks.FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (link is null) return Result<CateringProposalPageView>.Failure("That link does not exist.", CateringFailureCodes.NotFound);
        var first = false;
        if (link.FirstViewedAt is null)
        {
            link.FirstViewedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            first = true;
            // 7.7: the first open of the quote's newest link starts the "opened, not answered" days.
            var bookingId = await db.ProposalVersions.AsNoTracking().Where(x => x.Id == link.ProposalVersionId).Select(x => x.BookingId).FirstAsync(ct);
            var lead = await db.Leads.FirstOrDefaultAsync(x => x.BookingId == bookingId, ct);
            if (lead is not null && (await StageOfAsync(lead, ct)).Stage == CateringQuoteStages.Viewed)
            {
                await MoveFollowUpForwardAsync(lead, ct);
                await db.SaveChangesAsync(ct);
            }
        }
        var page = await PageAsync(link, DateTime.UtcNow, ct);
        return page is null
            ? Result<CateringProposalPageView>.Failure("That link does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringProposalPageView>.Success(page with { FirstView = first });
    }

    /// <summary>Staff preview (6.7): the page the client would see for the draft, or for the versions chosen to offer together. Never recorded.</summary>
    public async Task<Result<CateringProposalPageView>> PreviewProposalAsync(Guid leadId, IReadOnlyList<Guid>? versionIds, CancellationToken ct = default)
    {
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.Id == leadId, ct);
        if (lead is null) return Result<CateringProposalPageView>.Failure("That quote does not exist.", CateringFailureCodes.NotFound);
        var versions = await db.ProposalVersions.AsNoTracking().Where(x => x.BookingId == lead.BookingId).ToListAsync(ct);
        var current = versions.FirstOrDefault(x => x.Status == CateringProposalStatuses.Draft)
            ?? versions.FirstOrDefault(x => x.Status == CateringProposalStatuses.Accepted)
            ?? versions.OrderByDescending(x => x.VersionNumber).First();
        var ids = versionIds is { Count: > 0 } ? versionIds.Take(CateringProposalPage.MaxOptions).ToList() : [current.Id];
        var chosen = ids.Select(id => versions.FirstOrDefault(v => v.Id == id)).ToList();
        if (chosen.Any(v => v is null)) return Result<CateringProposalPageView>.Failure("Only this quote's own versions can be previewed.", CateringFailureCodes.InvalidRequest);
        foreach (var v in chosen)
        {
            var count = await db.ProposalLines.AsNoTracking().CountAsync(x => x.ProposalVersionId == v!.Id, ct);
            var missing = MissingOf(v!, count);
            if (missing.Count > 0) return Result<CateringProposalPageView>.Failure(CateringProposalReadiness.Refusal("previewing", missing), CateringFailureCodes.InvalidRequest);
        }
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == lead.BookingId, ct);
        var options = await OptionsAsync(chosen!, booking, CateringProposalLinkStates.Open, null, DateTime.UtcNow, preview: true, ct);
        var (clientName, clientEmail) = await ClientOfAsync(booking, lead, ct);
        return Result<CateringProposalPageView>.Success(new CateringProposalPageView(CateringProposalLinkStates.Open, null, lead.Id, booking.Version,
            null, chosen[0]!.ChoicesLockAt, options, null, clientName, Preview: true,
            TimeZone: await db.Locations.AsNoTracking().Where(x => x.Id == booking.LocationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct),
            ClientEmail: clientEmail));
    }

    /// <summary>
    /// Accept (6.2, 6.3, 6.6): the client names the option, types their name and ticks "I accept version N and its terms". Their picks
    /// and a gratuity above the house rate become a new version marked as theirs. The accepted version waits, as an unconfirmed job, for
    /// its deposit or for staff (6.8, 6.9). The offer closes; other drafts are superseded. A changed page answers 409 with the current one.
    /// </summary>
    public async Task<CateringProposalAcceptWrite> AcceptProposalAsync(CateringProposalAcceptCommand command, CancellationToken ct = default)
    {
        var hash = CateringProposalLinks.Hash(command.Token);
        var link = await db.ProposalLinks.FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (link is null) return CateringProposalAcceptWrite.Fail("That link does not exist.", CateringFailureCodes.NotFound);
        // One acceptance at a time per booking: a second click or a second option waits here, then reads the page as accepted.
        var bookingOfLink = await db.ProposalVersions.AsNoTracking().Where(x => x.Id == link.ProposalVersionId).Select(x => x.BookingId).FirstAsync(ct);
        await LockBookingAsync(bookingOfLink, ct);
        var now = DateTime.UtcNow;
        var page = await PageAsync(link, now, ct);
        if (page is null) return CateringProposalAcceptWrite.Fail("That link does not exist.", CateringFailureCodes.NotFound);
        if (CateringProposalPage.Refusal(page.State) is { } refusal) return CateringProposalAcceptWrite.Fail(refusal, CateringFailureCodes.InvalidRequest);
        var option = page.Options.FirstOrDefault(o => o.Proposal.ProposalVersionId == command.VersionId);
        if (option is null) return CateringProposalAcceptWrite.Fail("That option is not on this proposal.", CateringFailureCodes.InvalidRequest);
        if (command.BookingVersion != page.BookingVersion) return CateringProposalAcceptWrite.Stale(page);
        var check = CateringProposalPage.CheckAcceptance(command.Name, command.Agreed, command.StatedVersionNumber, option.Proposal.VersionNumber);
        if (check is not null)
            return command.StatedVersionNumber != option.Proposal.VersionNumber
                ? CateringProposalAcceptWrite.Stale(page)
                : CateringProposalAcceptWrite.Fail(check, CateringFailureCodes.InvalidRequest);

        var offered = await db.ProposalVersions.FirstAsync(x => x.Id == command.VersionId, ct);
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == offered.BookingId, ct);
        if (booking.AccountGoCustomerId is null) return CateringProposalAcceptWrite.Fail("That link does not exist.", CateringFailureCodes.NotFound);
        var lineRows = await db.ProposalLines.AsNoTracking().Where(x => x.ProposalVersionId == offered.Id).OrderBy(x => x.SortOrder).ToListAsync(ct);
        var allLines = lineRows.Select(ToLine).ToList();
        // The client's picks apply to what they see; internal lines ride along unchanged.
        var clientLines = CateringLineStatuses.ForClient(allLines);
        var pickError = CateringClientPicks.Apply(clientLines, command.Picks, option.Groups, CateringProposalPage.CanChoose(page.State), out var picked, out var linesChanged);
        if (pickError is not null) return CateringProposalAcceptWrite.Fail(pickError, CateringFailureCodes.InvalidRequest);
        var charges = CateringCharges.Of(offered.Charges);
        var gratuityError = CateringProposalPage.Gratuity(charges, command.GratuityPpm, out var chosenCharges, out var gratuityChanged);
        if (gratuityError is not null) return CateringProposalAcceptWrite.Fail(gratuityError, CateringFailureCodes.InvalidRequest);

        var name = command.Name!.Trim();
        var accepted = offered;
        List<CateringProposalLineRow> acceptedLines = lineRows;
        if (linesChanged || gratuityChanged)
        {
            var next = await db.ProposalVersions.Where(x => x.BookingId == offered.BookingId).MaxAsync(x => x.VersionNumber, ct) + 1;
            accepted = CopyVersion(offered, next, now);
            accepted.ChosenByClient = true;
            accepted.DerivedFromVersionId = offered.Id;
            accepted.Charges = CateringCharges.ToJson(chosenCharges);
            db.ProposalVersions.Add(accepted);
            var byId = picked.ToDictionary(l => l.Id);
            acceptedLines = lineRows.Select(row =>
            {
                var copy = CopyLine(row, accepted.Id);
                if (byId.TryGetValue(row.Id, out var line))
                {
                    copy.Status = line.Status;
                    copy.UnitPriceCents = line.UnitPriceCents;
                    copy.Choices = CateringChoices.ToJson(line.Choices ?? []);
                }
                return copy;
            }).ToList();
            db.ProposalLines.AddRange(acceptedLines);
            if (offered.Status == CateringProposalStatuses.Draft) offered.Status = CateringProposalStatuses.Superseded;
        }
        accepted.Status = CateringProposalStatuses.Accepted;
        foreach (var other in await db.ProposalVersions.Where(x => x.BookingId == offered.BookingId && x.Status == CateringProposalStatuses.Draft && x.Id != accepted.Id).ToListAsync(ct))
            other.Status = CateringProposalStatuses.Superseded;
        if (link.OfferId is Guid offerId && await db.ProposalOffers.FirstOrDefaultAsync(x => x.Id == offerId, ct) is { } offerRow)
        {
            offerRow.AcceptedVersionId = offered.Id;
            offerRow.ClosedAt = now;
        }

        var fulfillment = await AddFulfillmentFromAsync(accepted, acceptedLines, booking, CateringJobStatuses.Draft, now,
            $"Accepted by {name} from proposal version {offered.VersionNumber}{(accepted.ChosenByClient ? $", with the client's choices as version {accepted.VersionNumber}" : "")}.", ct);
        var money = CateringProposalMoney.Of(CateringLineStatuses.ForClient(acceptedLines.Select(ToLine)), accepted.DeliveryFeeCents ?? 0,
            CateringChargeTaxes.Of(accepted.ChargeTaxes), accepted.GuestCount!.Value, chosenCharges);
        var schedule = await SchedulePreviewAsync(booking.LocationId, accepted.ServiceStyle!, money.TotalCents, accepted.DeliverByAt!.Value, now, ct);
        var acceptance = new CateringProposalAcceptanceRow
        {
            Id = Guid.NewGuid(),
            BookingId = booking.Id,
            LinkId = link.Id,
            OfferId = link.OfferId,
            OfferedVersionId = offered.Id,
            AcceptedVersionId = accepted.Id,
            VersionNumber = offered.VersionNumber,
            Method = CateringAcceptanceMethods.TypedName,
            SignerName = name,
            IpAddress = Clip(command.IpAddress, 64),
            UserAgent = Clip(command.UserAgent, 400),
            BookingRowVersion = booking.Version,
            FulfillmentId = fulfillment.Id,
            DepositCents = schedule.DepositCents,
            AcceptedAt = now,
        };
        db.ProposalAcceptances.Add(acceptance);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The booking takes one acceptance (uq_proposal_acceptances_booking). The transaction is spent, so answer without reading.
            db.ChangeTracker.Clear();
            return CateringProposalAcceptWrite.Fail("This proposal has already been accepted.", CateringFailureCodes.InvalidRequest);
        }

        var lead = await db.Leads.AsNoTracking().FirstAsync(x => x.BookingId == booking.Id, ct);
        // 7.7: an accepted quote needs no follow-up.
        await ClearFollowUpIfDoneAsync(lead.Id, ct);
        var names = await NamesAsync([booking.AccountGoCustomerId], [booking.AccountGoContactId], ct);
        var view = ViewOf(acceptance, accepted.VersionNumber, accepted.ChosenByClient, confirmed: false, paidCents: 0);
        return CateringProposalAcceptWrite.Ok(new CateringProposalAccepted(view, (await LoadJobAsync(fulfillment.Id, ct))!, lead.Id,
            NameOf(names.Customers, booking.AccountGoCustomerId) ?? NameOf(names.Contacts, booking.AccountGoContactId) ?? lead.RequesterName));
    }

    /// <summary>
    /// The deposit due on acceptance (6.9). Paid: the unconfirmed job is confirmed without staff, its version too, and the schedule
    /// planned with the payment against the deposit. Not paid: the acceptance records the failure, and Today shows the row.
    /// </summary>
    public async Task<Result<CateringProposalSettled>> SettleProposalDepositAsync(Guid fulfillmentId, bool paid, CancellationToken ct = default)
    {
        // The capture's own answer and the Geek-POS event can both arrive: one at a time, and only the first confirms.
        var bookingId = await db.Fulfillments.AsNoTracking().Where(x => x.Id == fulfillmentId).Select(x => (Guid?)x.BookingId).FirstOrDefaultAsync(ct);
        if (bookingId is Guid locked) await LockBookingAsync(locked, ct);
        var acceptance = await db.ProposalAcceptances.FirstOrDefaultAsync(x => x.FulfillmentId == fulfillmentId, ct);
        var row = await db.Fulfillments.FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (acceptance is null || row is null)
            return Result<CateringProposalSettled>.Failure("That proposal was not accepted.", CateringFailureCodes.NotFound);
        var lead = await db.Leads.AsNoTracking().FirstAsync(x => x.BookingId == row.BookingId, ct);
        var names = await NamesAsync([row.AccountGoCustomerId], [row.AccountGoContactId], ct);
        var client = NameOf(names.Customers, row.AccountGoCustomerId) ?? NameOf(names.Contacts, row.AccountGoContactId) ?? lead.RequesterName;
        if (!paid)
        {
            acceptance.PaymentFailedAt ??= DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Result<CateringProposalSettled>.Success(new CateringProposalSettled((await LoadJobAsync(row.Id, ct))!, lead.Id, false, client));
        }
        var confirmed = false;
        if (row.Status == CateringJobStatuses.Draft)
        {
            row.Status = CateringJobStatuses.Confirmed;
            acceptance.PaymentFailedAt = null;
            if (await db.ProposalVersions.FirstOrDefaultAsync(x => x.Id == acceptance.AcceptedVersionId, ct) is { Status: CateringProposalStatuses.Accepted } version)
                version.Status = CateringProposalStatuses.Confirmed;
            confirmed = true;
        }
        await db.SaveChangesAsync(ct);
        await RecalculateScheduleAsync(row.BookingId, ct);
        return Result<CateringProposalSettled>.Success(new CateringProposalSettled((await LoadJobAsync(row.Id, ct))!, lead.Id, confirmed, client));
    }

    /// <summary>Ask for a change (6.4): kept until a new version or a new Send answers it; at most ten open on one booking.</summary>
    public async Task<Result<CateringChangeRequest>> RequestProposalChangeAsync(CateringChangeRequestCommand command, CancellationToken ct = default)
    {
        var hash = CateringProposalLinks.Hash(command.Token);
        var link = await db.ProposalLinks.AsNoTracking().FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (link is null) return Result<CateringChangeRequest>.Failure("That link does not exist.", CateringFailureCodes.NotFound);
        var page = await PageAsync(link, DateTime.UtcNow, ct);
        if (page is null) return Result<CateringChangeRequest>.Failure("That link does not exist.", CateringFailureCodes.NotFound);
        if (!CateringProposalPage.CanAskForChange(page.State))
            return Result<CateringChangeRequest>.Failure(CateringProposalPage.Refusal(page.State) ?? "This proposal can't take a change request.", CateringFailureCodes.InvalidRequest);
        var error = CateringProposalPage.CheckChangeRequest(command.Name, command.Email, command.Body);
        if (error is not null) return Result<CateringChangeRequest>.Failure(error, CateringFailureCodes.InvalidRequest);
        var option = command.VersionId is Guid id ? page.Options.FirstOrDefault(o => o.Proposal.ProposalVersionId == id) : page.Options[0];
        if (option is null) return Result<CateringChangeRequest>.Failure("That option is not on this proposal.", CateringFailureCodes.InvalidRequest);
        var version = await db.ProposalVersions.AsNoTracking().FirstAsync(x => x.Id == option.Proposal.ProposalVersionId, ct);
        if (await db.ProposalChangeRequests.CountAsync(x => x.BookingId == version.BookingId && x.ResolvedAt == null, ct) >= 10)
            return Result<CateringChangeRequest>.Failure("We already have your requests. We'll answer them with a new proposal.", CateringFailureCodes.InvalidRequest);
        var row = new CateringProposalChangeRequestRow
        {
            Id = Guid.NewGuid(),
            BookingId = version.BookingId,
            LeadId = page.LeadId,
            LinkId = link.Id,
            ProposalVersionId = version.Id,
            Name = command.Name!.Trim(),
            Email = command.Email!.Trim(),
            Body = command.Body!.Trim(),
            CreatedAt = DateTime.UtcNow,
        };
        db.ProposalChangeRequests.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringChangeRequest>.Success(ToChange(row, version.VersionNumber));
    }

    /// <summary>A version as the PDFs need it (6.3): any version of a quote, by id.</summary>
    public async Task<Result<CateringProposal>> ProposalVersionAsync(Guid versionId, CancellationToken ct = default)
    {
        var version = await db.ProposalVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == versionId, ct);
        if (version is null) return Result<CateringProposal>.Failure("That version does not exist.", CateringFailureCodes.NotFound);
        var lines = await db.ProposalLines.AsNoTracking().Where(x => x.ProposalVersionId == versionId).OrderBy(x => x.SortOrder).ToListAsync(ct);
        return Result<CateringProposal>.Success(ToProposal(version, lines));
    }

    /// <summary>
    /// The total as the client picks (6.2): the option's lines with the picks applied as Accept would, and the deposit due on acceptance.
    /// An incomplete pick is not an error here: the money is for what is picked so far, and Problem says what is still to choose.
    /// </summary>
    public async Task<Result<CateringProposalPrice>> PriceProposalAsync(CateringProposalPriceCommand command, CancellationToken ct = default)
    {
        var hash = CateringProposalLinks.Hash(command.Token);
        var link = await db.ProposalLinks.AsNoTracking().FirstOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (link is null) return Result<CateringProposalPrice>.Failure("That link does not exist.", CateringFailureCodes.NotFound);
        var now = DateTime.UtcNow;
        var page = await PageAsync(link, now, ct);
        var option = page?.Options.FirstOrDefault(o => o.Proposal.ProposalVersionId == command.VersionId);
        if (page is null || option is null) return Result<CateringProposalPrice>.Failure("That option is not on this proposal.", CateringFailureCodes.NotFound);
        var version = await db.ProposalVersions.AsNoTracking().FirstAsync(x => x.Id == command.VersionId, ct);
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == version.BookingId, ct);
        var problem = CateringClientPicks.Apply(option.Proposal.Lines, command.Picks, option.Groups, CateringProposalPage.CanChoose(page.State), out var lines, out _);
        if (problem is not null)
        {
            // Price what is picked so far: the ticked optional lines while choices are open, and each package's valid picks.
            var open = CateringProposalPage.CanChoose(page.State);
            var ticked = (command.Picks?.OptionalLineIds ?? []).ToHashSet();
            lines = Priced(option.Proposal.Lines
                .Select(l => open && l.Status == CateringLineStatuses.Optional && ticked.Contains(l.Id) ? l with { Status = CateringLineStatuses.Included } : l)
                .ToList(), open ? command.Picks : null, option.Groups);
        }
        var gratuityProblem = CateringProposalPage.Gratuity(CateringCharges.Of(version.Charges), command.GratuityPpm, out var charges, out _);
        var money = CateringProposalMoney.Of(lines, version.DeliveryFeeCents ?? 0, CateringChargeTaxes.Of(version.ChargeTaxes), version.GuestCount!.Value,
            gratuityProblem is null ? charges : CateringCharges.Of(version.Charges));
        var schedule = await SchedulePreviewAsync(booking.LocationId, version.ServiceStyle!, money.TotalCents, version.DeliverByAt!.Value, now, ct);
        return Result<CateringProposalPrice>.Success(new CateringProposalPrice(money, schedule, problem ?? gratuityProblem));
    }

    /// <summary>Each line repriced by whatever of its picks are valid so far; an invalid pick leaves the line as offered.</summary>
    private static List<CateringLine> Priced(List<CateringLine> lines, CateringProposalPicks? picks, IReadOnlyList<CateringLineGroups> groups)
    {
        var result = lines.ToList();
        foreach (var entry in picks?.Choices ?? [])
        {
            var index = result.FindIndex(l => l.Id == entry.LineId);
            if (index < 0) continue;
            var line = result[index];
            var itemGroups = groups.FirstOrDefault(g => g.LineId == line.Id)?.Groups ?? [];
            if (CateringChoices.Resolve(line.Name, itemGroups, entry.Picks, strict: false, out var resolved) is not null) continue;
            var before = line.Choices ?? [];
            result[index] = line with
            {
                Choices = resolved,
                UnitPriceCents = Math.Max(0, line.UnitPriceCents - CateringChoices.PriceChange(before) + CateringChoices.PriceChange(resolved)),
            };
        }
        return result;
    }

    /// <summary>The client's name and email: the Geek-Accounting contact or customer, else what the lead gave.</summary>
    private async Task<(string? Name, string? Email)> ClientOfAsync(CateringBookingRow booking, CateringLeadRow lead, CancellationToken ct)
    {
        var names = await NamesAsync([booking.AccountGoCustomerId], [booking.AccountGoContactId], ct);
        var name = NameOf(names.Contacts, booking.AccountGoContactId) ?? NameOf(names.Customers, booking.AccountGoCustomerId) ?? lead.RequesterName;
        var email = booking.AccountGoContactId is { } contactId
            ? await db.BooksContacts.AsNoTracking().Where(x => x.ContactId == contactId).Select(x => x.Email).FirstOrDefaultAsync(ct)
            : null;
        email ??= booking.AccountGoCustomerId is { } customerId
            ? await db.BooksCustomers.AsNoTracking().Where(x => x.CustomerId == customerId).Select(x => x.Email).FirstOrDefaultAsync(ct)
            : null;
        return (name, email ?? lead.RequesterEmail);
    }

    /// <summary>Where the link was emailed (6.10).</summary>
    public async Task<Result<bool>> MarkProposalEmailedAsync(Guid linkId, string to, CancellationToken ct = default)
    {
        var link = await db.ProposalLinks.FirstOrDefaultAsync(x => x.Id == linkId, ct);
        if (link is null) return Result<bool>.Failure("That link does not exist.", CateringFailureCodes.NotFound);
        link.EmailedTo = Clip(to, 254);
        link.EmailedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Result<bool>.Success(true);
    }

    // ---------------------------------------------------------------------------------------------------------------------------------

    /// <summary>The page behind a link at <paramref name="now"/>; null when the link's versions are gone or incomplete.</summary>
    private async Task<CateringProposalPageView?> PageAsync(CateringProposalLinkRow link, DateTime now, CancellationToken ct)
    {
        var offer = link.OfferId is Guid offerId ? await db.ProposalOffers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == offerId, ct) : null;
        var ids = offer is null ? [link.ProposalVersionId] : JsonSerializer.Deserialize<List<Guid>>(offer.VersionIds, OfferJson) ?? [];
        var versions = await db.ProposalVersions.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        var ordered = ids.Select(id => versions.FirstOrDefault(v => v.Id == id)).Where(v => v is not null).Select(v => v!).ToList();
        if (ordered.Count == 0) return null;
        foreach (var v in ordered)
        {
            var count = await db.ProposalLines.AsNoTracking().CountAsync(x => x.ProposalVersionId == v.Id, ct);
            if (MissingOf(v, count).Count > 0) return null;
        }
        var booking = await db.Bookings.AsNoTracking().FirstAsync(x => x.Id == ordered[0].BookingId, ct);
        var lead = await db.Leads.AsNoTracking().FirstOrDefaultAsync(x => x.BookingId == booking.Id, ct);
        if (lead is null) return null;
        var acceptance = await db.ProposalAcceptances.AsNoTracking().FirstOrDefaultAsync(x => x.BookingId == booking.Id, ct);
        var acceptedHere = acceptance is not null && (acceptance.LinkId == link.Id || (offer is not null && acceptance.OfferId == offer.Id));
        var single = ordered[0];
        var state = CateringProposalPage.State(new CateringOfferFacts(
            link.RevokedAt is not null || ordered.Any(v => v.Status == CateringProposalStatuses.Cancelled),
            offer?.SupersededAt is not null || (offer is null && single.Status == CateringProposalStatuses.Superseded) || (acceptance is not null && !acceptedHere),
            acceptedHere,
            link.ExpiresAt,
            ordered.Select(v => v.ChoicesLockAt).FirstOrDefault(x => x is not null)), now);

        CateringAcceptanceView? view = null;
        if (acceptedHere)
        {
            var acceptedVersion = await db.ProposalVersions.AsNoTracking().FirstAsync(x => x.Id == acceptance!.AcceptedVersionId, ct);
            var job = acceptance!.FulfillmentId is Guid jobId ? await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct) : null;
            var paid = await db.Payments.AsNoTracking().Where(x => x.BookingId == booking.Id && x.VoidedAt == null).SumAsync(x => (int?)(x.AmountCents - x.RefundedCents), ct) ?? 0;
            view = ViewOf(acceptance, acceptedVersion.VersionNumber, acceptedVersion.ChosenByClient,
                confirmed: job is not null && job.Status != CateringJobStatuses.Draft && job.Status != CateringJobStatuses.Cancelled, paid);
            // The accepted option shows what was accepted: the client's own version when they chose.
            var index = ordered.FindIndex(v => v.Id == acceptance.OfferedVersionId);
            if (index >= 0) ordered[index] = acceptedVersion;
        }
        var options = await OptionsAsync(ordered, booking, state, acceptedHere ? acceptance : null, now, preview: false, ct);
        var (clientName, clientEmail) = await ClientOfAsync(booking, lead, ct);
        return new CateringProposalPageView(state, link.Id, lead.Id, booking.Version, link.ExpiresAt,
            ordered.Select(v => v.ChoicesLockAt).FirstOrDefault(x => x is not null), options, view, clientName,
            TimeZone: await db.Locations.AsNoTracking().Where(x => x.Id == booking.LocationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct),
            ClientEmail: clientEmail);
    }

    private async Task<List<CateringProposalOption>> OptionsAsync(IReadOnlyList<CateringProposalVersionRow> versions, CateringBookingRow booking,
        string state, CateringProposalAcceptanceRow? acceptance, DateTime now, bool preview, CancellationToken ct)
    {
        var ids = versions.Select(v => v.Id).ToList();
        var lines = await db.ProposalLines.AsNoTracking().Where(x => ids.Contains(x.ProposalVersionId)).OrderBy(x => x.SortOrder).ToListAsync(ct);
        var itemIds = lines.Select(x => x.CateringItemId).Distinct().ToList();
        var items = await db.Items.AsNoTracking().Where(x => itemIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.ChoiceGroups, ct);
        var options = new List<CateringProposalOption>();
        for (var i = 0; i < versions.Count; i++)
        {
            var v = versions[i];
            var own = CateringLineStatuses.ForClient(lines.Where(x => x.ProposalVersionId == v.Id).Select(ToLine));
            var charges = CateringCharges.Of(v.Charges);
            var money = CateringProposalMoney.Of(own, v.DeliveryFeeCents ?? 0, CateringChargeTaxes.Of(v.ChargeTaxes), v.GuestCount!.Value, charges);
            var optionState = acceptance is null ? state
                : acceptance.AcceptedVersionId == v.Id ? CateringProposalLinkStates.Accepted
                : CateringProposalLinkStates.Closed;
            var groups = own
                .Select(l => new CateringLineGroups(l.Id, items.TryGetValue(l.CateringItemId, out var json) ? CateringChoices.GroupsOf(json) : []))
                .Where(g => g.Groups.Count > 0)
                .ToList();
            var proposal = new CateringPublicProposal(
                v.Id, v.VersionNumber, v.Status, CateringProposalPage.Refusal(optionState), v.GuestCount!.Value, v.ServiceStyle!, v.Venue ?? "", null,
                v.KitchenReadyAt!.Value, v.DriverPickupAt!.Value, v.DeliverByAt!.Value, v.ServeEndAt!.Value, booking.Version, own, money,
                preview && v.SentAt is null ? await db.Businesses.AsNoTracking().Where(x => x.Id == v.BusinessId).Select(x => x.ProposalTerms).FirstOrDefaultAsync(ct) : v.Terms,
                // The client sees the client note and the dietary needs; never the kitchen, driver or internal note (Sprint 2.5).
                v.ClientNote, CateringEventNotes.NeedsOf(v.DietaryNeeds));
            options.Add(new CateringProposalOption(CateringProposalPage.Label(i), optionState, proposal, groups,
                await SchedulePreviewAsync(booking.LocationId, v.ServiceStyle!, money.TotalCents, v.DeliverByAt!.Value, now, ct), charges.Gratuity, v.ChosenByClient));
        }
        return options;
    }

    /// <summary>The schedule the page shows before there is a job (6.9): the location's deposit rule for a proposal, due on acceptance.</summary>
    private async Task<CateringSchedulePreview> SchedulePreviewAsync(Guid locationId, string serviceStyle, int totalCents, DateTime deliverByAt, DateTime now, CancellationToken ct)
    {
        var rules = await db.Locations.AsNoTracking().Where(x => x.Id == locationId).Select(x => x.DepositRules).FirstOrDefaultAsync(ct);
        var rule = CateringDepositRule.For(CateringDepositRule.ListOf(rules), CateringChannels.Proposal, serviceStyle);
        var plan = CateringSchedulePlanner.Plan([], 0, totalCents, rule, now, deliverByAt);
        var deposit = plan.FirstOrDefault(x => x.Kind == CateringInstallmentKinds.Deposit);
        var balance = plan.FirstOrDefault(x => x.Kind == CateringInstallmentKinds.Balance);
        return new CateringSchedulePreview(totalCents, deposit?.AmountCents ?? 0, balance?.DueAt, balance?.AmountCents ?? 0, rule?.DepositPpm);
    }

    private static CateringAcceptanceView ViewOf(CateringProposalAcceptanceRow row, int acceptedNumber, bool chosenByClient, bool confirmed, int paidCents) =>
        new(row.SignerName, DateTime.SpecifyKind(row.AcceptedAt, DateTimeKind.Utc), row.VersionNumber, row.OfferedVersionId, row.AcceptedVersionId, acceptedNumber,
            chosenByClient, row.Method, row.FulfillmentId, row.DepositCents, paidCents, confirmed, row.PaymentFailedAt is not null, row.IpAddress, row.BookingRowVersion);

    private static CateringChangeRequest ToChange(CateringProposalChangeRequestRow row, int versionNumber) =>
        new(row.Id, row.LeadId, row.Name, row.Email, row.Body, versionNumber, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc),
            row.ResolvedAt is null ? null : DateTime.SpecifyKind(row.ResolvedAt.Value, DateTimeKind.Utc));

    /// <summary>A new version or a new Send answers every open change request on the booking.</summary>
    private async Task ResolveChangesAsync(Guid bookingId, DateTime now, CancellationToken ct)
    {
        foreach (var open in await db.ProposalChangeRequests.Where(x => x.BookingId == bookingId && x.ResolvedAt == null).ToListAsync(ct))
            open.ResolvedAt = now;
    }

    /// <summary>A revision supersedes the booking's open offers (6.5) and answers its change requests (6.4).</summary>
    private async Task SupersedeOffersAsync(Guid bookingId, DateTime now, CancellationToken ct)
    {
        foreach (var open in await db.ProposalOffers.Where(x => x.BookingId == bookingId && x.SupersededAt == null && x.ClosedAt == null).ToListAsync(ct))
            open.SupersededAt = now;
        await ResolveChangesAsync(bookingId, now, ct);
    }

    private async Task LockBookingAsync(Guid bookingId, CancellationToken ct)
    {
        if (!db.Database.IsRelational()) return;
        var key = $"geek_catering.proposal:{bookingId:N}";
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", ct);
    }

    private async Task<TimeZoneInfo> ZoneOfAsync(Guid locationId, CancellationToken ct)
    {
        var zone = await db.Locations.AsNoTracking().Where(x => x.Id == locationId).Select(x => x.TimeZone).FirstOrDefaultAsync(ct);
        return CateringTime.IsValidZone(zone) ? CateringTime.Zone(zone!) : TimeZoneInfo.Utc;
    }

    private static string? Clip(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length <= max ? trimmed : trimmed[..max];
    }

    private static CateringProposalVersionRow CopyVersion(CateringProposalVersionRow from, int number, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        BookingId = from.BookingId,
        VersionNumber = number,
        GuestCount = from.GuestCount,
        ServiceStyle = from.ServiceStyle,
        KitchenReadyAt = from.KitchenReadyAt,
        DriverPickupAt = from.DriverPickupAt,
        DeliverByAt = from.DeliverByAt,
        ServeEndAt = from.ServeEndAt,
        Venue = from.Venue,
        DietaryNotes = from.DietaryNotes,
        ClientNote = from.ClientNote,
        DriverNote = from.DriverNote,
        InternalNote = from.InternalNote,
        DietaryNeeds = from.DietaryNeeds,
        Charges = from.Charges,
        ChargeTaxes = from.ChargeTaxes,
        DeliveryZoneId = from.DeliveryZoneId,
        DeliveryFeeCents = from.DeliveryFeeCents,
        TaxRatePpm = from.TaxRatePpm,
        Terms = from.Terms,
        SentAt = from.SentAt,
        ChoicesLockAt = from.ChoicesLockAt,
        Status = CateringProposalStatuses.Accepted,
        CreatedAt = now,
    };

    private static CateringProposalLineRow CopyLine(CateringProposalLineRow from, Guid versionId) => new()
    {
        Id = Guid.NewGuid(),
        ProposalVersionId = versionId,
        CateringItemId = from.CateringItemId,
        Name = from.Name,
        PricingMode = from.PricingMode,
        Servings = from.Servings,
        Quantity = from.Quantity,
        UnitPriceCents = from.UnitPriceCents,
        SortOrder = from.SortOrder,
        FollowsGuests = from.FollowsGuests,
        Status = from.Status,
        Section = from.Section,
        ClientNote = from.ClientNote,
        KitchenNote = from.KitchenNote,
        AccountGoTaxId = from.AccountGoTaxId,
        TaxRate = from.TaxRate,
        UnitCostCents = from.UnitCostCents,
        Choices = from.Choices,
    };

    /// <summary>The job a confirmed or accepted version becomes: its lines, its frozen fee, and revision 1 with what happened.</summary>
    private async Task<CateringFulfillmentRow> AddFulfillmentFromAsync(CateringProposalVersionRow version, IReadOnlyList<CateringProposalLineRow> lines,
        CateringBookingRow booking, string status, DateTime now, string summary, CancellationToken ct)
    {
        var fulfillment = new CateringFulfillmentRow
        {
            Id = Guid.NewGuid(),
            LocationId = booking.LocationId,
            BookingId = booking.Id,
            AccountGoCustomerId = booking.AccountGoCustomerId,
            AccountGoContactId = booking.AccountGoContactId,
            SourceProposalVersionId = version.Id,
            Channel = CateringChannels.Proposal,
            ServiceStyle = version.ServiceStyle!,
            GuestCount = version.GuestCount!.Value,
            Venue = version.Venue ?? "",
            DietaryNotes = version.DietaryNotes,
            ClientNote = version.ClientNote,
            Charges = version.Charges,
            ChargeTaxes = version.ChargeTaxes,
            DriverNote = version.DriverNote,
            InternalNote = version.InternalNote,
            DietaryNeeds = version.DietaryNeeds,
            KitchenReadyAt = version.KitchenReadyAt!.Value,
            DriverPickupAt = version.DriverPickupAt!.Value,
            DeliverByAt = version.DeliverByAt!.Value,
            ServeEndAt = version.ServeEndAt!.Value,
            DeliveryZoneId = version.DeliveryZoneId,
            DeliveryFeeCents = await FeeOfAsync(version, ct),
            Status = status,
            Revision = 1,
            CreatedAt = now,
        };
        db.Fulfillments.Add(fulfillment);
        foreach (var line in lines.OrderBy(x => x.SortOrder))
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
            Summary = summary,
            CreatedAt = now,
        });
        return fulfillment;
    }

    /// <summary>A version as the staff record shows it.</summary>
    private static CateringProposal ToProposal(CateringProposalVersionRow v, IReadOnlyList<CateringProposalLineRow> lines) => new(
        v.Id, v.VersionNumber, v.GuestCount, v.ServiceStyle, v.Venue, v.DietaryNotes, v.KitchenReadyAt, v.DriverPickupAt, v.DeliverByAt, v.ServeEndAt,
        v.Status, v.Version, lines.Select(ToLine).ToList(), v.DeliveryZoneId, v.DeliveryFeeCents, v.TaxRatePpm, v.Terms, v.SentAt,
        NotesOf(v.ClientNote, v.DriverNote, v.InternalNote, v.DietaryNeeds), CateringCharges.Of(v.Charges), CateringChargeTaxes.Of(v.ChargeTaxes));

    /// <summary>The quote's Sprint 6 facts: versions with totals, the newest link and its state, the activity, open requests, the acceptance.</summary>
    private async Task<CateringQuoteProposalFacts> ProposalFactsAsync(Guid bookingId, IReadOnlyList<CateringProposalVersionRow> versions, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var ids = versions.Select(v => v.Id).ToList();
        var lines = await db.ProposalLines.AsNoTracking().Where(x => ids.Contains(x.ProposalVersionId)).ToListAsync(ct);
        var links = await db.ProposalLinks.AsNoTracking().Where(x => ids.Contains(x.ProposalVersionId)).OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
        var offerIds = links.Where(l => l.OfferId != null).Select(l => l.OfferId!.Value).ToList();
        var offers = await db.ProposalOffers.AsNoTracking().Where(x => offerIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        var acceptance = await db.ProposalAcceptances.AsNoTracking().FirstOrDefaultAsync(x => x.BookingId == bookingId, ct);

        // Sprint 7.4: each version's total, the first open of a link offering it, whether it was accepted, and what changed from the one before.
        List<Guid> VersionsOf(CateringProposalLinkRow link) =>
            link.OfferId is Guid o && offers.TryGetValue(o, out var offer)
                ? JsonSerializer.Deserialize<List<Guid>>(offer.VersionIds, OfferJson) ?? []
                : [link.ProposalVersionId];
        var shapes = versions.ToDictionary(v => v.VersionNumber, v =>
        {
            var own = lines.Where(l => l.ProposalVersionId == v.Id).ToList();
            return new CateringVersionShape(v.GuestCount, v.ServiceStyle, v.DeliverByAt, v.Venue,
                own.OrderBy(l => l.SortOrder).Select(l => (l.Name, l.Quantity, l.Status)).ToList(), TotalOf(v, own));
        });
        var list = versions.OrderByDescending(v => v.VersionNumber).Select(v =>
        {
            var viewed = links.Where(l => l.FirstViewedAt != null && VersionsOf(l).Contains(v.Id)).Select(l => l.FirstViewedAt).Min();
            var accepted = acceptance is not null && (acceptance.OfferedVersionId == v.Id || acceptance.AcceptedVersionId == v.Id);
            var previous = shapes.TryGetValue(v.VersionNumber - 1, out var before) ? CateringVersionChanges.Between(before, shapes[v.VersionNumber]) : null;
            return new CateringQuoteVersion(v.Id, v.VersionNumber, v.Status, v.CreatedAt, v.SentAt, v.ChosenByClient, shapes[v.VersionNumber].TotalCents,
                UtcOrNull(viewed), accepted, previous);
        }).ToList();
        var changes = await db.ProposalChangeRequests.AsNoTracking().Where(x => x.BookingId == bookingId).OrderByDescending(x => x.CreatedAt).ToListAsync(ct);
        var number = versions.ToDictionary(v => v.Id, v => v.VersionNumber);

        List<int> NumbersOf(CateringProposalLinkRow link) =>
            link.OfferId is Guid o && offers.TryGetValue(o, out var offer)
                ? (JsonSerializer.Deserialize<List<Guid>>(offer.VersionIds, OfferJson) ?? []).Where(number.ContainsKey).Select(id => number[id]).ToList()
                : number.TryGetValue(link.ProposalVersionId, out var n) ? [n] : [];

        string Versions(IReadOnlyList<int> numbers) => numbers.Count == 1 ? $"version {numbers[0]}" : $"versions {string.Join(" and ", numbers)} together";

        CateringQuoteLinkInfo? newest = null;
        if (links.Count > 0)
        {
            var link = links[0];
            var offer = link.OfferId is Guid o && offers.TryGetValue(o, out var found) ? found : null;
            var single = versions.FirstOrDefault(v => v.Id == link.ProposalVersionId);
            var acceptedHere = acceptance is not null && (acceptance.LinkId == link.Id || (offer is not null && acceptance.OfferId == offer.Id));
            var state = CateringProposalPage.State(new CateringOfferFacts(link.RevokedAt is not null,
                offer?.SupersededAt is not null || (offer is null && single?.Status == CateringProposalStatuses.Superseded) || (acceptance is not null && !acceptedHere),
                acceptedHere, link.ExpiresAt, single?.ChoicesLockAt), now);
            newest = new CateringQuoteLinkInfo(link.Id, NumbersOf(link), state, Utc(link.CreatedAt), UtcOrNull(link.ExpiresAt), UtcOrNull(link.FirstViewedAt),
                link.EmailedTo, UtcOrNull(link.EmailedAt));
        }

        var activity = new List<CateringQuoteActivity>();
        foreach (var link in links)
        {
            var numbers = NumbersOf(link);
            activity.Add(new("sent", Utc(link.CreatedAt), $"Sent {Versions(numbers)}"));
            if (link.EmailedAt is { } emailed) activity.Add(new("emailed", Utc(emailed), $"Emailed to {link.EmailedTo}"));
            if (link.FirstViewedAt is { } viewed) activity.Add(new("viewed", Utc(viewed), $"Viewed {Versions(numbers)}"));
        }
        foreach (var change in changes)
            activity.Add(new("change_requested", Utc(change.CreatedAt), $"{change.Name} asked for a change: \"{change.Body}\""));
        CateringAcceptanceView? view = null;
        if (acceptance is not null)
        {
            var accepted = versions.FirstOrDefault(v => v.Id == acceptance.AcceptedVersionId);
            var job = acceptance.FulfillmentId is Guid jobId ? await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == jobId, ct) : null;
            var paid = await db.Payments.AsNoTracking().Where(x => x.BookingId == bookingId && x.VoidedAt == null).SumAsync(x => (int?)(x.AmountCents - x.RefundedCents), ct) ?? 0;
            view = ViewOf(acceptance, accepted?.VersionNumber ?? acceptance.VersionNumber, accepted?.ChosenByClient ?? false,
                job is not null && job.Status != CateringJobStatuses.Draft && job.Status != CateringJobStatuses.Cancelled, paid);
            activity.Add(new("accepted", Utc(acceptance.AcceptedAt),
                $"Accepted by {acceptance.SignerName}, version {acceptance.VersionNumber}{(view.ChosenByClient ? $" with their choices as version {view.AcceptedVersionNumber}" : "")}"));
        }
        var open = changes.Where(c => c.ResolvedAt == null).Select(c => ToChange(c, number.TryGetValue(c.ProposalVersionId, out var n) ? n : 0)).ToList();
        return new CateringQuoteProposalFacts(list, newest, activity.OrderByDescending(a => a.At).ToList(), open, view,
            UtcOrNull(versions.FirstOrDefault(v => v.Status == CateringProposalStatuses.Draft)?.ChoicesLockAt));
    }


    private static DateTime? UtcOrNull(DateTime? value) => value is null ? null : DateTime.SpecifyKind(value.Value, DateTimeKind.Utc);
}
