using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>
/// Geek-Accounting (AccountGo), reached over its HTTP API only. GeekAPI is the caller; GeekRepository never calls it. Each call acts for
/// the active business and reaches only the workspace that business was granted (P2.1); an unconnected business is refused.
/// </summary>
public interface IAccountGoBooks
{
    /// <summary>False when GEEK_ACCOUNTING_URL or CLIENT_SECRET_GEEKCATER is not set. Nothing is sent then.</summary>
    bool IsConfigured { get; }

    /// <summary>The taxes of the active business's workspace, so its admin can choose the default a taxed job's lines carry.</summary>
    Task<Result<IReadOnlyList<AccountGoTax>>> ListTaxesAsync(CancellationToken ct = default);

    /// <summary>
    /// Creates (no id) or changes a customer through SaveClient, and answers it as Geek-Accounting saved it, with its contacts.
    /// A new customer comes with a primary contact named after it.
    /// </summary>
    Task<Result<SeedBooksCustomerCommand>> SaveCustomerAsync(SaveCateringCustomerCommand customer, CancellationToken ct = default);

    /// <summary>Creates (no id) or changes one of the customer's contacts through ClientContact, and answers the customer.</summary>
    Task<Result<SeedBooksCustomerCommand>> SaveContactAsync(string customerId, SaveCateringContactCommand contact, CancellationToken ct = default);

    /// <summary>Adds a contact another customer has to this customer, with its role here (Sprint 2.2), and answers the customer.</summary>
    Task<Result<SeedBooksCustomerCommand>> LinkContactAsync(string customerId, LinkCateringContactCommand link, CancellationToken ct = default);

    /// <summary>Removes the contact from this customer only; it stays on any other customer. Answers the customer.</summary>
    Task<Result<SeedBooksCustomerCommand>> RemoveContactAsync(string customerId, string contactId, CancellationToken ct = default);

    /// <summary>Records a receipt credited to the customer's advances (P2.4) and answers its id (rcpt_...).</summary>
    Task<Result<string>> SaveReceiptAsync(AccountGoReceiptDraft receipt, CancellationToken ct = default);

    /// <summary>Applies as much of the receipt to the issued invoice as both allow.</summary>
    Task<Result<AccountGoAllocation>> ApplyReceiptAsync(string customerId, string receiptId, string invoiceId, DateOnly date, CancellationToken ct = default);

    /// <summary>Creates a draft invoice and answers its AccountGo id (inv_...) and number.</summary>
    Task<Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default);

    // Sprint 4.7, the invoice lifecycle. Issuing, voiding and credit notes need the owner's newer consent (GrantAsync).

    Task<Result<AccountGoGrantState>> GrantAsync(CancellationToken ct = default) =>
        Task.FromResult(Result<AccountGoGrantState>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<AccountGoInvoiceState>> GetInvoiceAsync(string invoiceId, CancellationToken ct = default) =>
        Task.FromResult(Result<AccountGoInvoiceState>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>Replaces a draft invoice's lines: the lines it had go, these take their place.</summary>
    Task<Result<AccountGoInvoiceRef>> ReplaceDraftInvoiceAsync(string invoiceId, AccountGoInvoiceDraft invoice, CancellationToken ct = default) =>
        Task.FromResult(Result<AccountGoInvoiceRef>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<AccountGoInvoiceRef>> IssueInvoiceAsync(string invoiceId, CancellationToken ct = default) =>
        Task.FromResult(Result<AccountGoInvoiceRef>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    Task<Result<bool>> VoidInvoiceAsync(string invoiceId, DateOnly date, CancellationToken ct = default) =>
        Task.FromResult(Result<bool>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>A credit note against an invoice, posted and applied to it as far as its balance allows. Returns the credit note's id.</summary>
    Task<Result<string>> PostCreditNoteAsync(AccountGoCreditDraft credit, decimal applyAmount, CancellationToken ct = default) =>
        Task.FromResult(Result<string>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));
}
