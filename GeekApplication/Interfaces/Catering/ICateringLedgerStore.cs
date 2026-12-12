using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>
/// Customers (from Geek-Accounting's event-fed copy, plus what catering keeps about each), recorded payments, and the PDF stored
/// for one revision. GeekRepository is the only writer.
/// </summary>
public interface ICateringLedgerStore
{
    /// <summary>The business's customers that are not archived, by name; only those whose name, email or phone contains <paramref name="search"/> when given.</summary>
    Task<Result<IReadOnlyList<CateringCustomer>>> ListCustomersAsync(string? search, CancellationToken ct = default);

    Task<Result<CateringCustomer>> GetCustomerAsync(string customerId, CancellationToken ct = default);

    Task<Result<CateringCustomer>> SaveCustomerSettingsAsync(string customerId, CateringCustomerSettings settings, CancellationToken ct = default);

    /// <summary>Earlier accounts and contacts, from before customers lived in Geek-Accounting, still to be imported.</summary>
    Task<Result<CateringLegacyPeople>> ListLegacyPeopleAsync(CancellationToken ct = default);

    /// <summary>Points one earlier account's (or loose contact's) jobs at its new Geek-Accounting ids and deletes the old rows.</summary>
    Task<Result<bool>> LinkLegacyAsync(LinkCateringLegacyCommand command, CancellationToken ct = default);

    Task<Result<CateringJobMoney>> JobMoneyAsync(Guid fulfillmentId, CancellationToken ct = default);

    Task<Result<CateringPayment>> RecordPaymentAsync(Guid fulfillmentId, RecordCateringPaymentCommand command, CancellationToken ct = default);

    /// <summary>Records the payment's Geek-Accounting receipt and what of it is not applied yet (P2.4).</summary>
    Task<Result<CateringPayment>> SetPaymentBooksAsync(Guid paymentId, SetCateringPaymentBooksCommand command, CancellationToken ct = default);

    /// <summary>Payments not voided that are not receipts in Geek-Accounting yet, oldest first (Sprint 4.3).</summary>
    Task<Result<IReadOnlyList<CateringUnsentPayment>>> UnsentPaymentsAsync(CancellationToken ct = default) =>
        Task.FromResult(Result<IReadOnlyList<CateringUnsentPayment>>.Success([]));

    Task<Result<CateringPayment>> VoidPaymentAsync(Guid paymentId, VoidCateringPaymentCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListFulfillmentDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListProposalDocumentsAsync(Guid proposalVersionId, CancellationToken ct = default);

    Task<Result<CateringDocumentInfo>> SaveDocumentAsync(SaveCateringDocumentCommand command, CancellationToken ct = default);

    Task<Result<CateringDocumentFile>> GetDocumentAsync(Guid id, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringBooksDocument>>> ListBooksDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default);

    /// <summary>One row per job, kind and revision. A second save for the same revision is a conflict.</summary>
    Task<Result<CateringBooksDocument>> SaveBooksDocumentAsync(SaveCateringBooksDocumentCommand command, CancellationToken ct = default);

    /// <summary>A booking's Geek-Accounting documents, oldest first (Sprint 4.7).</summary>
    Task<Result<IReadOnlyList<CateringBookingInvoice>>> BookingInvoicesAsync(Guid bookingId, CancellationToken ct = default) =>
        Task.FromResult(Result<IReadOnlyList<CateringBookingInvoice>>.Success([]));

    /// <summary>Records a booking's new Geek-Accounting document, and maps it to the part it was sent from for events (Sprint 4.7).</summary>
    Task<Result<CateringBookingInvoice>> RecordBookingInvoiceAsync(RecordCateringBookingInvoiceCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringBookingInvoice>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>A draft's new coverage after its lines were replaced, or a document catering voided (Sprint 4.7).</summary>
    Task<Result<CateringBookingInvoice>> UpdateBookingInvoiceAsync(Guid id, UpdateCateringBookingInvoiceCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringBookingInvoice>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));
}
