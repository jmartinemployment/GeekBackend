using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Catering;

public interface ICateringPortalStore
{
    Task<Result<CateringPortalSettings>> GetSettingsAsync(CancellationToken ct = default);
    Task<Result<CateringPortalSettings>> SaveSettingsAsync(SaveCateringPortalSettingsCommand command, CancellationToken ct = default);
    Task<Result<IReadOnlyList<CateringPortalPage>>> ListPagesAsync(CancellationToken ct = default);
    Task<Result<CateringPortalPage>> SavePageAsync(Guid? id, uint? expectedVersion, SaveCateringPortalPageCommand command, CancellationToken ct = default);
    Task<Result<bool>> DeletePageAsync(Guid id, CancellationToken ct = default);
    Task<Result<bool>> SeedDefaultsAsync(Guid businessId, string businessName, CancellationToken ct = default);
    Task<Result<IReadOnlyList<CateringClientOrderSummary>>> ListClientOrdersAsync(string customerId, CancellationToken ct = default);
}
