using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>The active business's event-fed copy of its Geek-Accounting records (P2.2). GeekRepository implements it.</summary>
public interface ICateringBooksEventStore
{
    /// <summary>Track P3.4: applies a Geek-POS event once (a repeat is a duplicate); answers the jobs whose screens change.</summary>
    Task<Result<CateringBooksEventResult>> ApplyPosEventAsync(CateringPosEvent posEvent, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringBooksEventResult>.Failure("Not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>Records the event once by id and updates the read copy; an event older than what a row already holds changes nothing.</summary>
    Task<Result<CateringBooksEventResult>> ApplyAsync(CateringBooksEvent booksEvent, CancellationToken ct = default);

    /// <summary>The Geek-Accounting invoices of a job's revisions, newest first, from the read copy.</summary>
    Task<Result<IReadOnlyList<CateringBooksInvoice>>> JobInvoicesAsync(Guid fulfillmentId, CancellationToken ct = default);

    /// <summary>
    /// Puts a customer GeekAPI just created or changed into the copy at once. A row the copy already has from an event keeps
    /// that event's values for a new customer; for a changed one, the given values show until the event replaces them.
    /// </summary>
    Task<Result<bool>> SeedCustomerAsync(SeedBooksCustomerCommand command, CancellationToken ct = default);

    /// <summary>
    /// Fills the tax copy from Geek-Accounting's list (Sprint 4.2), on connect and when Settings › Tax opens. A tax an event already
    /// wrote keeps the event's values.
    /// </summary>
    Task<Result<int>> SeedTaxesAsync(IReadOnlyList<CateringBooksTax> taxes, CancellationToken ct = default) =>
        Task.FromResult(Result<int>.Failure("The tax copy is not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>Settings › Tax: every category to map (the fixed ones and each item category in use), the mapping, and the taxes.</summary>
    Task<Result<CateringTaxSettings>> TaxSettingsAsync(CancellationToken ct = default) =>
        Task.FromResult(Result<CateringTaxSettings>.Failure("The tax copy is not available.", CateringFailureCodes.StoreUnavailable));

    /// <summary>Maps a category to a Geek-Accounting tax of the business, or to none (a null tax).</summary>
    Task<Result<CateringTaxSettings>> SetTaxCategoryAsync(SetCateringTaxCategoryCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<CateringTaxSettings>.Failure("The tax copy is not available.", CateringFailureCodes.StoreUnavailable));
}
