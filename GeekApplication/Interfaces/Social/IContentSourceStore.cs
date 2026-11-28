using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Social;

/// <summary>Durable source-library records for the Content Studio.</summary>
public interface IContentSourceStore
{
    Task<Result<ContentSource>> CreateAsync(Guid tenantId, CreateContentSourceCommand command, CancellationToken ct = default);
    Task<Result<ContentSource>> GetAsync(Guid tenantId, Guid sourceId, CancellationToken ct = default);
    Task<Result<IReadOnlyList<ContentSource>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default);
}
