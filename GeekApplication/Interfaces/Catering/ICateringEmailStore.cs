using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

public sealed record RecordCateringEmailCommand(string Recipient, string Purpose, string Subject, Guid? FulfillmentId, string? ProviderId, string Status, string? Detail);

/// <summary>Track P4: the messages a business sent, and the addresses that bounced or complained (which no business mails again).</summary>
public interface ICateringEmailStore
{
    Task<Result<bool>> IsSuppressedAsync(string address, CancellationToken ct = default);
    Task<Result<CateringEmailRecord>> RecordAsync(RecordCateringEmailCommand command, CancellationToken ct = default);
    /// <summary>A delivery, bounce or complaint for one of the active business's messages; a bounce or complaint suppresses the address.</summary>
    Task<Result<bool>> ApplyProviderEventAsync(string providerId, string status, string? detail, string? address, CancellationToken ct = default);
    Task<Result<IReadOnlyList<CateringEmailRecord>>> ForJobAsync(Guid fulfillmentId, CancellationToken ct = default);
}
