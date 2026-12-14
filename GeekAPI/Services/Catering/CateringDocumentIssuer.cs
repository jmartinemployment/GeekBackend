using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Draws the PDFs for the current revision and stores them. A revision that already has a live PDF is left as it was.
/// </summary>
public sealed class CateringDocumentIssuer(ICateringJobStore jobs, ICateringLedgerStore ledger, ICateringProductionStore production)
{
    public async Task<Result<int>> IssueFulfillmentAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value is null)
            return Result<int>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
        var money = await ledger.JobMoneyAsync(fulfillmentId, ct);
        if (!money.IsSuccess || money.Value is null)
            return Result<int>.Failure(money.Error ?? "The job balance could not be read.", money.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var listed = await ledger.ListFulfillmentDocumentsAsync(fulfillmentId, ct);
        if (!listed.IsSuccess || listed.Value is null)
            return Result<int>.Failure(listed.Error ?? "The job documents could not be read.", listed.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var facts = await jobs.PaperFactsAsync(fulfillmentId, ct);
        if (!facts.IsSuccess || facts.Value is null)
            return Result<int>.Failure(facts.Error ?? "The job's paper facts could not be read.", facts.ErrorCode ?? CateringFailureCodes.StoreUnavailable);

        var stored = 0;
        foreach (var kind in CateringDocumentKinds.ForJob(job.Value.ServiceStyle))
        {
            if (listed.Value.Any(x => x.Revision == job.Value.Revision && x.Kind == kind && x.VoidedAt is null))
                continue;
            var saved = await ledger.SaveDocumentAsync(new SaveCateringDocumentCommand(
                fulfillmentId,
                null,
                job.Value.Revision,
                kind,
                Draw(PaperOf(job.Value, money.Value, facts.Value, kind))), ct);
            if (!saved.IsSuccess)
                return Result<int>.Failure(saved.Error ?? "The PDF was not stored.", saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
            stored++;
        }
        return Result<int>.Success(stored);
    }

    public async Task<Result<int>> IssueProposalAsync(Guid leadId, CancellationToken ct = default)
    {
        var quote = await jobs.GetQuoteAsync(leadId, ct);
        if (!quote.IsSuccess || quote.Value is null)
            return Result<int>.Failure(quote.Error ?? "That quote does not exist.", quote.ErrorCode ?? CateringFailureCodes.NotFound);
        return await IssueVersionAsync(quote.Value.Current, ct);
    }

    /// <summary>Sprint 6.6: each version offered together has its own proposal PDF.</summary>
    public async Task<Result<int>> IssueProposalVersionAsync(Guid versionId, CancellationToken ct = default)
    {
        var version = await jobs.ProposalVersionAsync(versionId, ct);
        if (!version.IsSuccess || version.Value is null)
            return Result<int>.Failure(version.Error ?? "That version does not exist.", version.ErrorCode ?? CateringFailureCodes.NotFound);
        return await IssueVersionAsync(version.Value, ct);
    }

    /// <summary>
    /// Sprint 6.3: the acceptance copy of the accepted version, stamped with the typed name, the UTC time, the IP address, the version and
    /// the booking row version. One per accepted version.
    /// </summary>
    public async Task<Result<CateringDocumentInfo>> IssueAcceptanceAsync(CateringAcceptanceView acceptance, CancellationToken ct = default)
    {
        var listed = await ledger.ListProposalDocumentsAsync(acceptance.AcceptedVersionId, ct);
        if (!listed.IsSuccess || listed.Value is null)
            return Result<CateringDocumentInfo>.Failure(listed.Error ?? "The proposal documents could not be read.", listed.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        if (listed.Value.FirstOrDefault(x => x.Kind == CateringDocumentKinds.Acceptance && x.VoidedAt is null) is { } existing)
            return Result<CateringDocumentInfo>.Success(existing);
        var version = await jobs.ProposalVersionAsync(acceptance.AcceptedVersionId, ct);
        if (!version.IsSuccess || version.Value is null)
            return Result<CateringDocumentInfo>.Failure(version.Error ?? "That version does not exist.", version.ErrorCode ?? CateringFailureCodes.NotFound);
        var page = ProposalPage(version.Value, CateringDocumentKinds.Acceptance, "Accepted proposal") with { Acceptance = acceptance };
        return await ledger.SaveDocumentAsync(new SaveCateringDocumentCommand(
            null, version.Value.Id, version.Value.VersionNumber, CateringDocumentKinds.Acceptance, CateringPdf.Render(page)), ct);
    }

    /// <summary>The PDF a client downloads for a version (6.5): its acceptance copy once accepted, otherwise its proposal, drawn if missing.</summary>
    public async Task<Result<CateringDocumentFile>> ClientPdfAsync(Guid versionId, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var listed = await ledger.ListProposalDocumentsAsync(versionId, ct);
            if (!listed.IsSuccess || listed.Value is null)
                return Result<CateringDocumentFile>.Failure(listed.Error ?? "The proposal documents could not be read.", listed.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
            var live = listed.Value.Where(x => x.VoidedAt is null).ToList();
            var document = live.FirstOrDefault(x => x.Kind == CateringDocumentKinds.Acceptance) ?? live.FirstOrDefault(x => x.Kind == CateringDocumentKinds.Proposal);
            if (document is not null) return await ledger.GetDocumentAsync(document.Id, ct);
            if (attempt == 0)
            {
                var issued = await IssueProposalVersionAsync(versionId, ct);
                if (!issued.IsSuccess) return Result<CateringDocumentFile>.Failure(issued.Error ?? "The PDF was not drawn.", issued.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
            }
        }
        return Result<CateringDocumentFile>.Failure("That PDF is not ready yet.", CateringFailureCodes.NotFound);
    }

    private async Task<Result<int>> IssueVersionAsync(CateringProposal current, CancellationToken ct)
    {
        // 1.5 and 1.6: the proposal PDF is the snapshot frozen at Send, so an unsent or incomplete draft has none yet.
        if (current.SentAt is not { } sentAt || CateringProposalReadiness.Missing(current).Count > 0)
            return Result<int>.Success(0);
        var listed = await ledger.ListProposalDocumentsAsync(current.Id, ct);
        if (!listed.IsSuccess || listed.Value is null)
            return Result<int>.Failure(listed.Error ?? "The proposal documents could not be read.", listed.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        if (listed.Value.Any(x => x.Kind == CateringDocumentKinds.Proposal && x.VoidedAt is null && x.CreatedAt >= sentAt))
            return Result<int>.Success(0);
        var saved = await ledger.SaveDocumentAsync(new SaveCateringDocumentCommand(
            null, current.Id, current.VersionNumber, CateringDocumentKinds.Proposal, CateringPdf.Render(ProposalPage(current, CateringDocumentKinds.Proposal, "Proposal"))), ct);
        return saved.IsSuccess
            ? Result<int>.Success(1)
            : Result<int>.Failure(saved.Error ?? "The proposal PDF was not stored.", saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    private static CateringPdfDocument ProposalPage(CateringProposal current, string kind, string heading)
    {
        var money = CateringProposalMoney.Of(CateringLineStatuses.ForClient(current.Lines), current.DeliveryFeeCents ?? 0, current.ChargeTaxes, current.GuestCount!.Value, current.Charges);
        return new CateringPdfDocument(
            kind,
            current.VersionNumber,
            heading,
            current.GuestCount!.Value,
            current.ServiceStyle!,
            current.Venue ?? "",
            CateringEventNotes.ForPaper(CateringDocumentKinds.Proposal, current.DietaryNotes, current.EventNotes),
            current.KitchenReadyAt!.Value,
            current.DriverPickupAt!.Value,
            current.DeliverByAt!.Value,
            current.ServeEndAt!.Value,
            CateringLineStatuses.ForClient(current.Lines),
            money.SubtotalCents,
            0,
            money.TotalCents,
            null,
            money,
            current.Terms);
    }

    public async Task<Result<CateringDocumentInfo>> IssueLabelsAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value is null)
            return Result<CateringDocumentInfo>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
        var recipes = await production.ListRecipesAsync(job.Value.LocationId, ct);
        if (!recipes.IsSuccess || recipes.Value is null)
            return Result<CateringDocumentInfo>.Failure(recipes.Error ?? "The recipes could not be read.", recipes.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var listed = await ledger.ListFulfillmentDocumentsAsync(fulfillmentId, ct);
        if (!listed.IsSuccess || listed.Value is null)
            return Result<CateringDocumentInfo>.Failure(listed.Error ?? "The job documents could not be read.", listed.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var existing = listed.Value.FirstOrDefault(x =>
            x.Revision == job.Value.Revision && x.Kind == CateringDocumentKinds.Label && x.VoidedAt is null);
        if (existing is not null)
            return Result<CateringDocumentInfo>.Success(existing);

        var facts = await jobs.PaperFactsAsync(fulfillmentId, ct);
        var saved = await ledger.SaveDocumentAsync(new SaveCateringDocumentCommand(
            fulfillmentId,
            null,
            job.Value.Revision,
            CateringDocumentKinds.Label,
            Draw(LabelPaper(job.Value, recipes.Value, ZoneOf(facts.Value?.TimeZone)))), ct);
        return saved.IsSuccess
            ? Result<CateringDocumentInfo>.Success(saved.Value!)
            : Result<CateringDocumentInfo>.Failure(saved.Error ?? "The label PDF was not stored.", saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    /// <summary>
    /// Sprint 8.7: one PDF of a paper for many jobs: a location's day (cancelled jobs aside), or the jobs chosen on /jobs. Drawn now from
    /// each job's current revision, not stored.
    /// </summary>
    public async Task<Result<CateringDocumentFile>> PrintAsync(
        string kind, Guid? locationId, DateOnly? date, IReadOnlyList<Guid>? jobIds, string? printedBy = null, CancellationToken ct = default)
    {
        if (!CateringDocumentKinds.IsStaff(kind))
            return Result<CateringDocumentFile>.Failure("Choose a kitchen, front of house or driver sheet, a pack list, buffet cards, dish labels or prep labels.",
                CateringFailureCodes.InvalidRequest);
        List<Guid> ids;
        if (jobIds is { Count: > 0 })
        {
            if (jobIds.Count > PrintMax)
                return Result<CateringDocumentFile>.Failure($"Print at most {PrintMax} jobs at once.", CateringFailureCodes.InvalidRequest);
            ids = jobIds.Distinct().ToList();
        }
        else if (locationId is Guid location && date is DateOnly day)
        {
            var calendar = await jobs.CalendarAsync(location, day, day, ct);
            if (!calendar.IsSuccess || calendar.Value is null)
                return Result<CateringDocumentFile>.Failure(calendar.Error ?? "The day could not be read.", calendar.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
            ids = calendar.Value.Jobs.Where(j => j.Status != CateringJobStatuses.Cancelled).Select(j => j.Id).ToList();
        }
        else
        {
            return Result<CateringDocumentFile>.Failure("Choose a location and a day, or the jobs to print.", CateringFailureCodes.InvalidRequest);
        }

        var papers = new List<(DateTime DeliverBy, object Paper)>();
        var printed = new List<CateringPrintedPaper>();
        var recipesAt = new Dictionary<Guid, IReadOnlyList<CateringRecipe>>();
        foreach (var id in ids)
        {
            var job = await jobs.GetJobAsync(id, ct);
            if (!job.IsSuccess || job.Value is null)
                return Result<CateringDocumentFile>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
            if (job.Value.Status == CateringJobStatuses.Cancelled) continue;
            if (kind == CateringDocumentKinds.BuffetCards && !CateringDocumentKinds.HasBuffetTable(job.Value.ServiceStyle)) continue;
            var facts = await jobs.PaperFactsAsync(id, ct);
            if (!facts.IsSuccess || facts.Value is null)
                return Result<CateringDocumentFile>.Failure(facts.Error ?? "The job's paper facts could not be read.", facts.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
            if (kind == CateringDocumentKinds.Label)
            {
                if (!recipesAt.TryGetValue(job.Value.LocationId, out var recipes))
                {
                    var read = await production.ListRecipesAsync(job.Value.LocationId, ct);
                    if (!read.IsSuccess || read.Value is null)
                        return Result<CateringDocumentFile>.Failure(read.Error ?? "The recipes could not be read.", read.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
                    recipes = read.Value;
                    recipesAt[job.Value.LocationId] = recipes;
                }
                papers.Add((job.Value.DeliverByAt, LabelPaper(job.Value, recipes, ZoneOf(facts.Value.TimeZone))));
                printed.Add(new CateringPrintedPaper(id, job.Value.Revision));
                continue;
            }
            papers.Add((job.Value.DeliverByAt, PaperOf(job.Value, null, facts.Value, kind)));
            printed.Add(new CateringPrintedPaper(id, job.Value.Revision));
        }
        var heading = date is DateOnly printDay ? $"{CateringDocumentKinds.Name(kind)} · {printDay:ddd MMM d}" : CateringDocumentKinds.Name(kind);
        var pdf = CateringPdf.RenderMany(papers.OrderBy(p => p.DeliverBy).Select(p => p.Paper).ToList(), heading);
        // Sprint 9.1: each job's paper now stands printed at its current revision, which clears "Changed since printed".
        if (printed.Count > 0)
        {
            var recorded = await production.RecordPrintsAsync(new RecordCateringPrintsCommand(kind, printed, printedBy), ct);
            if (!recorded.IsSuccess)
                return Result<CateringDocumentFile>.Failure(recorded.Error ?? "The print was not recorded.", recorded.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        }
        return Result<CateringDocumentFile>.Success(new CateringDocumentFile(pdf, kind, 0));
    }

    public const int PrintMax = 100;

    /// <summary>
    /// Sprint 8.8: a stored staff paper whose job has moved on carries "Superseded by revision N" on every page when it is downloaded.
    /// </summary>
    public async Task<Result<CateringDocumentFile>> DownloadAsync(Guid documentId, string? printedBy = null, CancellationToken ct = default)
    {
        var file = await ledger.GetDocumentAsync(documentId, ct);
        if (!file.IsSuccess || file.Value is null) return file;
        if (file.Value.FulfillmentId is not Guid jobId || !CateringDocumentKinds.IsStaff(file.Value.Kind)) return file;
        var job = await jobs.GetJobAsync(jobId, ct);
        if (!job.IsSuccess || job.Value is null) return file;
        if (CateringPaperChanges.Superseded(file.Value.Revision, job.Value.Revision) is { } mark)
            return Result<CateringDocumentFile>.Success(file.Value with { Pdf = CateringPdf.MarkSuperseded(file.Value.Pdf, mark) });
        // Sprint 9.1: opening the current revision's paper counts as printing it.
        await production.RecordPrintsAsync(new RecordCateringPrintsCommand(file.Value.Kind, [new CateringPrintedPaper(jobId, file.Value.Revision)], printedBy), ct);
        return file;
    }

    private static byte[] Draw(object paper) => paper switch
    {
        CateringPdfDocument d => CateringPdf.Render(d),
        CateringPackPaper p => CateringPdf.RenderPack(p),
        CateringDishPaper p => CateringPdf.RenderDishes(p),
        CateringLabelPaper p => CateringPdf.RenderLabels(p.Revision, p.Venue, p.DeliverByAt, p.Notes, p.Tasks, p.Zone),
        _ => throw new ArgumentException($"{paper.GetType().Name} is not a catering paper.", nameof(paper)),
    };

    private static TimeZoneInfo? ZoneOf(string? zone) => CateringTime.IsValidZone(zone) ? CateringTime.Zone(zone!) : null;

    private static string ClientOf(CateringJob job) => job.AccountName ?? job.ContactName ?? job.Venue;

    private static CateringLabelPaper LabelPaper(CateringJob job, IReadOnlyList<CateringRecipe> recipes, TimeZoneInfo? zone) => new(
        job.Revision, job.Venue, job.DeliverByAt, CateringEventNotes.ForPaper(CateringDocumentKinds.Label, job.DietaryNotes, job.EventNotes),
        CateringProduction.Expand(job.Lines.Where(line => CateringLineStatuses.Made(line.Status)).ToList(), recipes), zone);

    /// <summary>The paper of a kind for a job. An invoice needs the job's money; the staff papers do not.</summary>
    private static object PaperOf(CateringJob job, CateringJobMoney? money, CateringPaperFacts facts, string kind)
    {
        var zone = ZoneOf(facts.TimeZone);
        var items = facts.Items.ToDictionary(i => i.Id);
        var made = job.Lines.Where(line => CateringLineStatuses.Made(line.Status) && line.Quantity > 0).ToList();
        switch (kind)
        {
            case CateringDocumentKinds.PackList:
                var equipment = made.Select(line => (line, items.TryGetValue(line.CateringItemId, out var item) ? item.Equipment : (IReadOnlyList<CateringEquipment>)[]));
                return new CateringPackPaper(job.Revision, ClientOf(job), job.Venue, job.ServiceStyle, job.GuestCount, job.DeliverByAt, zone,
                    CateringPackList.For(job.ServiceStyle, job.GuestCount, equipment, facts.PackDefaults));
            case CateringDocumentKinds.BuffetCards:
            case CateringDocumentKinds.DishLabels:
                var dishes = made.Select(line =>
                {
                    items.TryGetValue(line.CateringItemId, out var item);
                    return new CateringDish(line.Name, line.Quantity, (line.Choices ?? []).Select(c => c.Text).ToList(),
                        (item?.Allergens ?? []).Select(CateringPaperWords.Allergen).ToList(),
                        (item?.DietaryTags ?? []).Select(CateringPaperWords.DietaryTag).ToList());
                }).ToList();
                return new CateringDishPaper(kind, job.Revision, ClientOf(job), job.DeliverByAt, zone, dishes);
            default:
                return Page(job, money, kind, facts) with { Zone = zone };
        }
    }

    private static CateringPdfDocument Page(CateringJob job, CateringJobMoney? money, string kind, CateringPaperFacts facts)
    {
        var heading = kind switch
        {
            CateringDocumentKinds.BeoKitchen => "Kitchen",
            CateringDocumentKinds.BeoFoh => "Front of house",
            CateringDocumentKinds.BeoDriver => "Driver",
            _ => "Invoice",
        };
        return new CateringPdfDocument(
            kind,
            job.Revision,
            heading,
            job.GuestCount,
            job.ServiceStyle,
            job.Venue,
            CateringEventNotes.ForPaper(kind, job.DietaryNotes, job.EventNotes),
            job.KitchenReadyAt,
            job.DriverPickupAt,
            job.DeliverByAt,
            job.ServeEndAt,
            // The invoice is the client's: included lines without kitchen notes. The staff sheets show what is made, internal lines too.
            kind == CateringDocumentKinds.Invoice
                ? CateringLineStatuses.ForClient(job.Lines.Where(line => CateringLineStatuses.InTotal(line.Status)))
                : job.Lines.Where(line => CateringLineStatuses.Made(line.Status)).ToList(),
            money?.SubtotalCents ?? 0,
            money?.AppliedCents ?? 0,
            money?.BalanceDueCents ?? 0,
            money?.TaxNote,
            Client: ClientOf(job),
            RoomName: job.RoomName,
            // Sprint 9.4: the allergen band on the kitchen and front-of-house sheets.
            AllergenBand: kind is CateringDocumentKinds.BeoKitchen or CateringDocumentKinds.BeoFoh
                ? CateringKitchenWords.AllergenBand(job.EventNotes?.DietaryNeeds)
                : null,
            // Sprint 8.8: the kitchen and driver sheets open with what this revision changed.
            ChangeHeading: kind is CateringDocumentKinds.BeoKitchen or CateringDocumentKinds.BeoDriver
                ? CateringPaperChanges.Heading(job.Revision, facts.Changes)
                : null);
    }
}
