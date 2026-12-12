using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Catering;
using GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Catering;

public sealed class CateringLedgerRepository(CateringDbContext db, TimeProvider clock) : ICateringLedgerStore
{
    public async Task<Result<IReadOnlyList<CateringAccount>>> ListAccountsAsync(CancellationToken ct = default)
    {
        var rows = await db.Accounts.AsNoTracking().OrderBy(x => x.Name).ToListAsync(ct);
        return Result<IReadOnlyList<CateringAccount>>.Success(rows.Select(MapAccount).ToList());
    }

    public async Task<Result<CateringAccount>> GetAccountAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return row is null
            ? Result<CateringAccount>.Failure("That account does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringAccount>.Success(MapAccount(row));
    }

    public async Task<Result<CateringAccount>> UpdateAccountAsync(Guid id, UpdateCateringAccountCommand command, CancellationToken ct = default)
    {
        if (command.CreditLimitCents is < 0)
            return Result<CateringAccount>.Failure("A credit limit cannot be negative.", CateringFailureCodes.InvalidRequest);
        var certificate = Blank(command.TaxCertificate);
        if (command.TaxExempt && certificate is null)
            return Result<CateringAccount>.Failure("A tax-exempt account needs its certificate.", CateringFailureCodes.InvalidRequest);

        var row = await db.Accounts.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (row is null)
            return Result<CateringAccount>.Failure("That account does not exist.", CateringFailureCodes.NotFound);
        row.Terms = Blank(command.Terms);
        row.CreditLimitCents = command.CreditLimitCents;
        row.TaxExempt = command.TaxExempt;
        row.TaxCertificate = certificate;
        row.TaxCertificateExpiresOn = command.TaxCertificateExpiresOn;
        await db.SaveChangesAsync(ct);
        return Result<CateringAccount>.Success(MapAccount(row));
    }

    public async Task<Result<CateringJobMoney>> JobMoneyAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (job is null)
            return Result<CateringJobMoney>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var lines = await db.FulfillmentLines.AsNoTracking().Where(x => x.FulfillmentId == fulfillmentId).ToListAsync(ct);
        var payments = await db.Payments.AsNoTracking().Where(x => x.FulfillmentId == fulfillmentId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var account = job.AccountId is Guid accountId
            ? await db.Accounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == accountId, ct)
            : null;
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var applies = account is not null && CateringBalances.CertificateApplies(account.TaxExempt, account.TaxCertificateExpiresOn, today);
        var location = await db.Locations.AsNoTracking().FirstOrDefaultAsync(x => x.Id == job.LocationId, ct);
        string? note = null;
        if (account is { TaxExempt: true, TaxCertificateExpiresOn: { } expiry } && expiry < today)
            note = $"The tax-exempt certificate expired on {expiry:yyyy-MM-dd}.";
        else if (applies)
            note = "Tax-exempt certificate on the account.";
        var mappedLines = lines.Select(x => new CateringLine(x.Id, x.CateringItemId, x.Name, x.PricingMode, x.Servings, x.Quantity, x.UnitPriceCents)).ToList();
        var mappedPayments = payments.Select(MapPayment).ToList();
        var subtotal = CateringBalances.Subtotal(mappedLines);
        var applied = CateringBalances.Applied(mappedPayments);
        var tax = 0;
        if (!applies && location?.TaxRatePpm is int ppm)
        {
            tax = CateringBalances.TaxCents(subtotal, ppm);
            var rate = $"Location tax {CateringBalances.FormatTaxPercent(ppm)}.";
            note = note is null ? rate : $"{note} {rate}";
        }
        else if (!applies && note is null)
        {
            note = "No tax rate is set for this location.";
        }
        return Result<CateringJobMoney>.Success(new CateringJobMoney(
            subtotal,
            applied,
            CateringBalances.Due(subtotal + tax + job.DeliveryFeeCents, applied),
            applies,
            note,
            mappedPayments,
            tax,
            job.DeliveryFeeCents));
    }

    public async Task<Result<CateringPayment>> RecordPaymentAsync(Guid fulfillmentId, RecordCateringPaymentCommand command, CancellationToken ct = default)
    {
        if (command.AmountCents <= 0)
            return Result<CateringPayment>.Failure("A payment amount has to be greater than zero.", CateringFailureCodes.InvalidRequest);
        if (command.Purpose is not (CateringPaymentPurposes.Deposit or CateringPaymentPurposes.Balance))
            return Result<CateringPayment>.Failure("A payment is a deposit or a balance.", CateringFailureCodes.InvalidRequest);
        var job = await db.Fulfillments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == fulfillmentId, ct);
        if (job is null)
            return Result<CateringPayment>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        if (job.BookingId is not Guid bookingId)
            return Result<CateringPayment>.Failure("That job has no booking to take a payment.", CateringFailureCodes.InvalidRequest);
        var row = new CateringPaymentRow
        {
            Id = Guid.NewGuid(),
            BookingId = bookingId,
            FulfillmentId = job.Id,
            AmountCents = command.AmountCents,
            Purpose = command.Purpose,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.Payments.Add(row);
        await db.SaveChangesAsync(ct);
        // 1.3: a delivered job whose completion step already found a balance completes when a payment clears it.
        if (job.Status == CateringJobStatuses.Delivered)
        {
            try
            {
                await CateringJobCompletion.TryCompleteAsync(db, clock, job.Id, ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The job changed at the same moment; the payment stands and the job keeps the status it has.
                db.ChangeTracker.Clear();
            }
        }
        return Result<CateringPayment>.Success(MapPayment(row));
    }

    public async Task<Result<CateringPayment>> VoidPaymentAsync(Guid paymentId, VoidCateringPaymentCommand command, CancellationToken ct = default)
    {
        var reason = Blank(command.Reason);
        if (reason is null)
            return Result<CateringPayment>.Failure("A void needs a reason.", CateringFailureCodes.InvalidRequest);
        var row = await db.Payments.FirstOrDefaultAsync(x => x.Id == paymentId, ct);
        if (row is null)
            return Result<CateringPayment>.Failure("That payment does not exist.", CateringFailureCodes.NotFound);
        if (row.VoidedAt is not null)
            return Result<CateringPayment>.Failure("That payment is already void.", CateringFailureCodes.InvalidRequest);
        row.VoidedAt = clock.GetUtcNow().UtcDateTime;
        row.VoidReason = reason;
        await db.SaveChangesAsync(ct);
        return Result<CateringPayment>.Success(MapPayment(row));
    }

    public async Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListFulfillmentDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var rows = await db.Documents.AsNoTracking()
            .Where(x => x.FulfillmentId == fulfillmentId)
            .OrderByDescending(x => x.Revision)
            .ThenBy(x => x.Kind)
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringDocumentInfo>>.Success(rows.Select(MapDocument).ToList());
    }

    public async Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListProposalDocumentsAsync(Guid proposalVersionId, CancellationToken ct = default)
    {
        var rows = await db.Documents.AsNoTracking()
            .Where(x => x.ProposalVersionId == proposalVersionId)
            .OrderBy(x => x.Kind)
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringDocumentInfo>>.Success(rows.Select(MapDocument).ToList());
    }

    public async Task<Result<CateringDocumentInfo>> SaveDocumentAsync(SaveCateringDocumentCommand command, CancellationToken ct = default)
    {
        if (!CateringDocumentKinds.IsKnown(command.Kind))
            return Result<CateringDocumentInfo>.Failure("That document kind is not one this store keeps.", CateringFailureCodes.InvalidRequest);
        if (command.Revision < 1)
            return Result<CateringDocumentInfo>.Failure("A document needs a revision.", CateringFailureCodes.InvalidRequest);
        if (command.Pdf is not { Length: > 0 })
            return Result<CateringDocumentInfo>.Failure("A document needs its PDF.", CateringFailureCodes.InvalidRequest);
        var fulfillment = command.FulfillmentId is not null;
        var proposal = command.ProposalVersionId is not null;
        if (fulfillment == proposal)
            return Result<CateringDocumentInfo>.Failure("A document belongs to one job revision or one proposal version.", CateringFailureCodes.InvalidRequest);
        if (command.Kind == CateringDocumentKinds.Proposal && fulfillment)
            return Result<CateringDocumentInfo>.Failure("A proposal PDF belongs to a proposal version.", CateringFailureCodes.InvalidRequest);
        if (command.Kind != CateringDocumentKinds.Proposal && proposal)
            return Result<CateringDocumentInfo>.Failure("A kitchen, floor, driver, invoice, or label PDF belongs to a job revision.", CateringFailureCodes.InvalidRequest);

        var existing = await db.Documents.AsNoTracking().FirstOrDefaultAsync(x =>
            x.VoidedAt == null
            && x.Kind == command.Kind
            && x.Revision == command.Revision
            && x.FulfillmentId == command.FulfillmentId
            && x.ProposalVersionId == command.ProposalVersionId, ct);
        if (existing is not null)
            return Result<CateringDocumentInfo>.Success(MapDocument(existing));

        var row = new CateringDocumentRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = command.FulfillmentId,
            ProposalVersionId = command.ProposalVersionId,
            Revision = command.Revision,
            Kind = command.Kind,
            Pdf = command.Pdf,
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.Documents.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringDocumentInfo>.Success(MapDocument(row));
    }

    public async Task<Result<CateringDocumentFile>> GetDocumentAsync(Guid id, CancellationToken ct = default)
    {
        var row = await db.Documents.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        return row is null
            ? Result<CateringDocumentFile>.Failure("That document does not exist.", CateringFailureCodes.NotFound)
            : Result<CateringDocumentFile>.Success(new CateringDocumentFile(row.Pdf, row.Kind, row.Revision));
    }

    public async Task<Result<CateringAccount>> LinkAccountGoCustomerAsync(Guid accountId, LinkAccountGoCustomerCommand command, CancellationToken ct = default)
    {
        var customerId = Blank(command.AccountGoCustomerId);
        if (customerId is null)
            return Result<CateringAccount>.Failure("A Geek-Accounting customer id is required.", CateringFailureCodes.InvalidRequest);
        var row = await db.Accounts.FirstOrDefaultAsync(x => x.Id == accountId, ct);
        if (row is null)
            return Result<CateringAccount>.Failure("That account does not exist.", CateringFailureCodes.NotFound);
        if (row.AccountGoCustomerId == customerId)
            return Result<CateringAccount>.Success(MapAccount(row));
        if (row.AccountGoCustomerId is not null)
            return Result<CateringAccount>.Failure(
                $"That account already bills to Geek-Accounting customer {row.AccountGoCustomerId}.",
                CateringFailureCodes.Conflict);
        var taken = await db.Accounts.AsNoTracking().AnyAsync(x =>
            x.Id != accountId && x.LocationId == row.LocationId && x.AccountGoCustomerId == customerId, ct);
        if (taken)
            return Result<CateringAccount>.Failure("Another account at this location already bills to that customer.", CateringFailureCodes.Conflict);
        row.AccountGoCustomerId = customerId;
        await db.SaveChangesAsync(ct);
        return Result<CateringAccount>.Success(MapAccount(row));
    }

    public async Task<Result<IReadOnlyList<CateringBooksDocument>>> ListBooksDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var rows = await db.AccountGoDocuments.AsNoTracking()
            .Where(x => x.FulfillmentId == fulfillmentId)
            .OrderByDescending(x => x.Revision)
            .ThenBy(x => x.Kind)
            .ToListAsync(ct);
        return Result<IReadOnlyList<CateringBooksDocument>>.Success(rows.Select(MapBooksDocument).ToList());
    }

    public async Task<Result<CateringBooksDocument>> SaveBooksDocumentAsync(SaveCateringBooksDocumentCommand command, CancellationToken ct = default)
    {
        if (command.Kind != CateringBooksKinds.Invoice)
            return Result<CateringBooksDocument>.Failure("Only an invoice is sent to Geek-Accounting.", CateringFailureCodes.InvalidRequest);
        if (command.Revision < 1)
            return Result<CateringBooksDocument>.Failure("A Geek-Accounting record needs the job revision it was sent for.", CateringFailureCodes.InvalidRequest);
        var accountGoId = Blank(command.AccountGoId);
        if (accountGoId is null)
            return Result<CateringBooksDocument>.Failure("A Geek-Accounting record needs its AccountGo id.", CateringFailureCodes.InvalidRequest);
        if (!await db.Fulfillments.AsNoTracking().AnyAsync(x => x.Id == command.FulfillmentId, ct))
            return Result<CateringBooksDocument>.Failure("That job does not exist.", CateringFailureCodes.NotFound);
        var existing = await db.AccountGoDocuments.AsNoTracking().FirstOrDefaultAsync(x =>
            x.FulfillmentId == command.FulfillmentId && x.Kind == command.Kind && x.Revision == command.Revision, ct);
        if (existing is not null)
            return Result<CateringBooksDocument>.Failure(
                $"Revision {command.Revision} of this job was already sent to Geek-Accounting as {existing.AccountGoNumber ?? existing.AccountGoId}.",
                CateringFailureCodes.Conflict);
        var row = new CateringAccountGoDocumentRow
        {
            Id = Guid.NewGuid(),
            FulfillmentId = command.FulfillmentId,
            Revision = command.Revision,
            Kind = command.Kind,
            AccountGoId = accountGoId,
            AccountGoNumber = Blank(command.AccountGoNumber),
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        };
        db.AccountGoDocuments.Add(row);
        await db.SaveChangesAsync(ct);
        return Result<CateringBooksDocument>.Success(MapBooksDocument(row));
    }

    private static CateringBooksDocument MapBooksDocument(CateringAccountGoDocumentRow row) => new(
        row.Id,
        row.FulfillmentId,
        row.Revision,
        row.Kind,
        row.AccountGoId,
        row.AccountGoNumber,
        row.CreatedAt);

    private static CateringAccount MapAccount(CateringAccountRow row) => new(
        row.Id,
        row.LocationId,
        row.Name,
        row.BillingEmail,
        row.Terms,
        row.CreditLimitCents,
        row.TaxExempt,
        row.TaxCertificate,
        row.TaxCertificateExpiresOn,
        row.AccountGoCustomerId);

    private static CateringPayment MapPayment(CateringPaymentRow row) => new(
        row.Id,
        row.BookingId,
        row.FulfillmentId,
        row.AmountCents,
        row.Purpose,
        row.VoidedAt,
        row.VoidReason,
        row.CreatedAt);

    private static CateringDocumentInfo MapDocument(CateringDocumentRow row) => new(
        row.Id,
        row.FulfillmentId,
        row.ProposalVersionId,
        row.Revision,
        row.Kind,
        row.VoidedAt,
        row.CreatedAt);

    private static string? Blank(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }
}
