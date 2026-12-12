using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

/// <summary>The active business's event-fed copy of its Geek-Accounting records (P2.2). GeekRepository implements it.</summary>
public interface ICateringBooksEventStore
{
    /// <summary>Records the event once by id and updates the read copy; an event older than what a row already holds changes nothing.</summary>
    Task<Result<CateringBooksEventResult>> ApplyAsync(CateringBooksEvent booksEvent, CancellationToken ct = default);

    /// <summary>The Geek-Accounting invoices of a job's revisions, newest first, from the read copy.</summary>
    Task<Result<IReadOnlyList<CateringBooksInvoice>>> JobInvoicesAsync(Guid fulfillmentId, CancellationToken ct = default);
}
