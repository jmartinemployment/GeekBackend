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
        var current = quote.Value.Current;
        // 1.5 and 1.6: the proposal PDF is the snapshot frozen at Send, so an unsent or incomplete draft has none yet.
        if (current.SentAt is not { } sentAt || CateringProposalReadiness.Missing(current).Count > 0)
            return Result<int>.Success(0);
        var listed = await ledger.ListProposalDocumentsAsync(current.Id, ct);
        if (!listed.IsSuccess || listed.Value is null)
            return Result<int>.Failure(listed.Error ?? "The proposal documents could not be read.", listed.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        if (listed.Value.Any(x => x.Kind == CateringDocumentKinds.Proposal && x.VoidedAt is null && x.CreatedAt >= sentAt))
            return Result<int>.Success(0);
        var money = CateringProposalMoney.Of(current.Lines, current.DeliveryFeeCents ?? 0, current.ChargeTaxes, current.GuestCount!.Value, current.Charges);

        var page = new CateringPdfDocument(
            CateringDocumentKinds.Proposal,
            current.VersionNumber,
            "Proposal",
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
        var saved = await ledger.SaveDocumentAsync(new SaveCateringDocumentCommand(
            null, current.Id, current.VersionNumber, CateringDocumentKinds.Proposal, CateringPdf.Render(page)), ct);
        return saved.IsSuccess
            ? Result<int>.Success(1)
            : Result<int>.Failure(saved.Error ?? "The proposal PDF was not stored.", saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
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
