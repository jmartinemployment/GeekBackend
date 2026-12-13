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

        var stored = 0;
        foreach (var kind in CateringDocumentKinds.Fulfillment)
        {
            if (listed.Value.Any(x => x.Revision == job.Value.Revision && x.Kind == kind && x.VoidedAt is null))
                continue;
            var saved = await ledger.SaveDocumentAsync(new SaveCateringDocumentCommand(
                fulfillmentId,
                null,
                job.Value.Revision,
                kind,
                CateringPdf.Render(Page(job.Value, money.Value, kind))), ct);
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

        var tasks = CateringProduction.Expand(job.Value.Lines.Where(line => CateringLineStatuses.Made(line.Status)).ToList(), recipes.Value);
        var saved = await ledger.SaveDocumentAsync(new SaveCateringDocumentCommand(
            fulfillmentId,
            null,
            job.Value.Revision,
            CateringDocumentKinds.Label,
            CateringPdf.RenderLabels(job.Value.Revision, job.Value.Venue, job.Value.DeliverByAt,
                CateringEventNotes.ForPaper(CateringDocumentKinds.Label, job.Value.DietaryNotes, job.Value.EventNotes), tasks)), ct);
        return saved.IsSuccess
            ? Result<CateringDocumentInfo>.Success(saved.Value!)
            : Result<CateringDocumentInfo>.Failure(saved.Error ?? "The label PDF was not stored.", saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
    }

    private static CateringPdfDocument Page(CateringJob job, CateringJobMoney money, string kind)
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
            money.SubtotalCents,
            money.AppliedCents,
            money.BalanceDueCents,
            money.TaxNote);
    }
}
