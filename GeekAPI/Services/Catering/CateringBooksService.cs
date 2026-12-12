using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Sends catering's customers and invoices to Geek-Accounting (AccountGo) and keeps the ids it answers.
/// A catering account becomes one AccountGo customer. A job revision becomes at most one draft AccountGo invoice.
/// </summary>
public sealed class CateringBooksService(
    ICateringJobStore jobs,
    ICateringLedgerStore ledger,
    IAccountGoBooks books,
    ICateringBusinessStore businesses,
    GeekAPI.Auth.ICateringBusinessContext active,
    ICateringBooksEventStore copy,
    TimeProvider clock,
    ILogger<CateringBooksService> logger)
{
    private const string NotConnected = "Geek-Accounting is not set up on GeekAPI (GEEK_ACCOUNTING_URL and CLIENT_SECRET_GEEKCATER).";

    /// <summary>The account's AccountGo customer, created there the first time it is needed.</summary>
    public async Task<Result<CateringAccount>> LinkAccountAsync(Guid accountId, CancellationToken ct = default)
    {
        var account = await ledger.GetAccountAsync(accountId, ct);
        if (!account.IsSuccess || account.Value is null)
            return account;
        if (account.Value.AccountGoCustomerId is not null)
            return account;
        if (!books.IsConfigured)
            return Result<CateringAccount>.Failure(NotConnected, CateringFailureCodes.StoreUnavailable);

        var created = await books.CreateCustomerAsync(new AccountGoCustomerDraft(account.Value.Name, account.Value.BillingEmail), ct);
        if (!created.IsSuccess || created.Value is null)
            return Result<CateringAccount>.Failure(created.Error ?? "Geek-Accounting did not create the customer.", created.ErrorCode ?? CateringFailureCodes.StoreUnavailable);

        var linked = await ledger.LinkAccountGoCustomerAsync(accountId, new LinkAccountGoCustomerCommand(created.Value), ct);
        if (!linked.IsSuccess)
            logger.LogError("Geek-Accounting customer {CustomerId} was created for catering account {AccountId} and not recorded: {Error}",
                created.Value, accountId, linked.Error);
        return linked;
    }

    public async Task<Result<CateringJobBooks>> ForJobAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value is null)
            return Result<CateringJobBooks>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
        string? customerId = null;
        if (job.Value.AccountId is Guid accountId)
        {
            var account = await ledger.GetAccountAsync(accountId, ct);
            if (!account.IsSuccess)
                return Result<CateringJobBooks>.Failure(account.Error ?? "The job's account could not be read.", account.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
            customerId = account.Value?.AccountGoCustomerId;
        }
        var documents = await ledger.ListBooksDocumentsAsync(fulfillmentId, ct);
        if (!documents.IsSuccess || documents.Value is null)
            return Result<CateringJobBooks>.Failure(documents.Error ?? "The job's Geek-Accounting records could not be read.", documents.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        // The event-fed copy (P2.2); when it cannot be read the job still shows what catering sent.
        var invoices = await copy.JobInvoicesAsync(fulfillmentId, ct);
        return Result<CateringJobBooks>.Success(new CateringJobBooks(books.IsConfigured, customerId, documents.Value, invoices.IsSuccess ? invoices.Value : []));
    }

    /// <summary>
    /// Creates a draft invoice in Geek-Accounting for the job's current revision. Staff issue it there.
    /// A revision already sent is refused, so a double click does not make two invoices.
    /// </summary>
    public async Task<Result<CateringBooksDocument>> SendInvoiceAsync(Guid fulfillmentId, CancellationToken ct = default)
    {
        if (!books.IsConfigured)
            return Result<CateringBooksDocument>.Failure(NotConnected, CateringFailureCodes.StoreUnavailable);

        var job = await jobs.GetJobAsync(fulfillmentId, ct);
        if (!job.IsSuccess || job.Value is null)
            return Result<CateringBooksDocument>.Failure(job.Error ?? "That job does not exist.", job.ErrorCode ?? CateringFailureCodes.NotFound);
        if (job.Value.Status == CateringJobStatuses.Cancelled)
            return Result<CateringBooksDocument>.Failure("A cancelled job is not invoiced.", CateringFailureCodes.InvalidRequest);
        if (job.Value.AccountId is not Guid accountId)
            return Result<CateringBooksDocument>.Failure("This job has no account to bill.", CateringFailureCodes.InvalidRequest);

        var sent = await ledger.ListBooksDocumentsAsync(fulfillmentId, ct);
        if (!sent.IsSuccess || sent.Value is null)
            return Result<CateringBooksDocument>.Failure(sent.Error ?? "The job's Geek-Accounting records could not be read.", sent.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        if (sent.Value.FirstOrDefault(x => x.Kind == CateringBooksKinds.Invoice && x.Revision == job.Value.Revision) is { } already)
            return Result<CateringBooksDocument>.Failure(
                $"Revision {already.Revision} was already sent to Geek-Accounting as {already.AccountGoNumber ?? already.AccountGoId}.",
                CateringFailureCodes.Conflict);

        var money = await ledger.JobMoneyAsync(fulfillmentId, ct);
        if (!money.IsSuccess || money.Value is null)
            return Result<CateringBooksDocument>.Failure(money.Error ?? "The job balance could not be read.", money.ErrorCode ?? CateringFailureCodes.StoreUnavailable);

        var account = await LinkAccountAsync(accountId, ct);
        if (!account.IsSuccess || account.Value?.AccountGoCustomerId is not { } customerId)
            return Result<CateringBooksDocument>.Failure(account.Error ?? "The job's account is not a Geek-Accounting customer.", account.ErrorCode ?? CateringFailureCodes.StoreUnavailable);

        // The business's own workspace tax (0162); never another workspace's. Story 4.2 replaces it with a tax per category.
        var business = await businesses.GetAsync(active.BusinessId!.Value, ct);
        if (!business.IsSuccess || business.Value is null)
            return Result<CateringBooksDocument>.Failure(business.Error ?? "The business could not be read.", business.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var draft = CateringBooksInvoices.Build(job.Value, money.Value, customerId, business.Value.Accounting?.DefaultTaxId, today);
        if (!draft.IsSuccess || draft.Value is null)
            return Result<CateringBooksDocument>.Failure(draft.Error ?? "The invoice could not be built.", draft.ErrorCode ?? CateringFailureCodes.InvalidRequest);

        var created = await books.CreateDraftInvoiceAsync(draft.Value, ct);
        if (!created.IsSuccess || created.Value is null)
            return Result<CateringBooksDocument>.Failure(created.Error ?? "Geek-Accounting did not create the invoice.", created.ErrorCode ?? CateringFailureCodes.StoreUnavailable);

        var saved = await ledger.SaveBooksDocumentAsync(new SaveCateringBooksDocumentCommand(
            fulfillmentId, job.Value.Revision, CateringBooksKinds.Invoice, created.Value.Id, created.Value.Number), ct);
        if (!saved.IsSuccess)
        {
            logger.LogError("Geek-Accounting invoice {InvoiceId} was created for job {JobId} revision {Revision} and not recorded: {Error}",
                created.Value.Id, fulfillmentId, job.Value.Revision, saved.Error);
            return Result<CateringBooksDocument>.Failure(
                $"Geek-Accounting created draft invoice {created.Value.Number ?? created.Value.Id}, and catering could not record it: {saved.Error}",
                saved.ErrorCode ?? CateringFailureCodes.StoreUnavailable);
        }
        return saved;
    }
}
