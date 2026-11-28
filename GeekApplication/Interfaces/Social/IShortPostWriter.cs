using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Social;

/// <summary>
/// Proposes short posts from one long-form source the business owns. It sends only that source and the business's own
/// profile to the model, never another person's text. Nothing it returns is stored or sent.
/// </summary>
public interface IShortPostWriter
{
    Task<Result<IReadOnlyList<ShortPostProposal>>> WriteAsync(
        Guid tenantId, string businessName, ContentSource source, ContentProfile? profile, int count, CancellationToken ct = default);
}
