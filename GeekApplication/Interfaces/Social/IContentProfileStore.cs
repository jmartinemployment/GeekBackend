using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Social;

public interface IContentProfileStore
{
    Task<Result<ContentProfile>> GetProfileAsync(Guid tenantId, CancellationToken ct = default);
    Task<Result<ContentProfile>> SaveProfileAsync(Guid tenantId, SaveContentProfileCommand command, CancellationToken ct = default);
    Task<Result<ContentCallToAction>> CreateCtaAsync(Guid tenantId, CreateContentCallToActionCommand command, CancellationToken ct = default);
    Task<Result<IReadOnlyList<ContentCallToAction>>> ListCtasAsync(Guid tenantId, CancellationToken ct = default);
}
