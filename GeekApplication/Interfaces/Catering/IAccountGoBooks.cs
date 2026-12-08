using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>
/// Geek Accounting (AccountGo), reached over its HTTP API only. GeekAPI is the caller; GeekRepository never calls it.
/// </summary>
public interface IAccountGoBooks
{
    /// <summary>False when GEEK_ACCOUNTING_URL or GEEK_ACCOUNTING_KEY is not set. Nothing is sent then.</summary>
    bool IsConfigured { get; }

    /// <summary>The Geek Accounting tax put on a taxed job's lines (GEEK_ACCOUNTING_TAX_ID), or null.</summary>
    string? TaxId { get; }

    /// <summary>Creates the customer and answers its AccountGo id (cus_...).</summary>
    Task<Result<string>> CreateCustomerAsync(AccountGoCustomerDraft customer, CancellationToken ct = default);

    /// <summary>Creates a draft invoice and answers its AccountGo id (inv_...) and number.</summary>
    Task<Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default);
}
