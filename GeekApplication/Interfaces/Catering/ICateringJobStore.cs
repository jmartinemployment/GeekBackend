using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>
/// Phone orders and quotes. A quote is a lead plus a draft proposal and has no fulfillment until it is confirmed.
/// GeekRepository implements this. GeekAPI is the only caller.
/// </summary>
public interface ICateringJobStore
{
    Task<Result<IReadOnlyList<CateringJobSummary>>> ListJobsAsync(string? status, CancellationToken ct = default);

    Task<Result<CateringJob>> GetJobAsync(Guid id, CancellationToken ct = default);

    Task<Result<CateringJob>> CreatePhoneJobAsync(CateringEventCommand command, CancellationToken ct = default);

    Task<CateringJobWrite> UpdateJobAsync(Guid id, uint version, UpdateCateringJobCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<CateringQuoteSummary>>> ListQuotesAsync(CancellationToken ct = default);

    Task<Result<CateringQuote>> GetQuoteAsync(Guid leadId, CancellationToken ct = default);

    Task<Result<CateringQuote>> CreateQuoteAsync(CateringEventCommand command, CancellationToken ct = default);

    Task<CateringQuoteWrite> ReviseQuoteAsync(Guid leadId, uint version, CateringEventCommand command, CancellationToken ct = default);

    /// <summary>Turns the current draft into a fulfillment. The lead stays off the default jobs board until this succeeds.</summary>
    Task<CateringConfirmWrite> ConfirmQuoteAsync(Guid leadId, uint version, CancellationToken ct = default);
}
