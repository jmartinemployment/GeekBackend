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

    /// <summary>Creates the customer and answers its AccountGo id (cus_...).</summary>
    Task<Result<string>> CreateCustomerAsync(AccountGoCustomerDraft customer, CancellationToken ct = default);

    /// <summary>Creates a draft invoice and answers its AccountGo id (inv_...) and number.</summary>
    Task<Result<AccountGoInvoiceRef>> CreateDraftInvoiceAsync(AccountGoInvoiceDraft invoice, CancellationToken ct = default);
}
