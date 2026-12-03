using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>House accounts, recorded payments, and the PDF stored for one revision. GeekRepository is the only writer.</summary>
public interface ICateringLedgerStore
{
    Task<Result<IReadOnlyList<CateringAccount>>> ListAccountsAsync(CancellationToken ct = default);

    Task<Result<CateringAccount>> GetAccountAsync(Guid id, CancellationToken ct = default);

    Task<Result<CateringAccount>> UpdateAccountAsync(Guid id, UpdateCateringAccountCommand command, CancellationToken ct = default);

    Task<Result<CateringJobMoney>> JobMoneyAsync(Guid fulfillmentId, CancellationToken ct = default);

    Task<Result<CateringPayment>> RecordPaymentAsync(Guid fulfillmentId, RecordCateringPaymentCommand command, CancellationToken ct = default);

    Task<Result<CateringPayment>> VoidPaymentAsync(Guid paymentId, VoidCateringPaymentCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListFulfillmentDocumentsAsync(Guid fulfillmentId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringDocumentInfo>>> ListProposalDocumentsAsync(Guid proposalVersionId, CancellationToken ct = default);

    Task<Result<CateringDocumentInfo>> SaveDocumentAsync(SaveCateringDocumentCommand command, CancellationToken ct = default);

    Task<Result<CateringDocumentFile>> GetDocumentAsync(Guid id, CancellationToken ct = default);
}
