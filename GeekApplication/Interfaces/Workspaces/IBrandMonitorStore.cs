using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// Workspace-scoped store for <c>geek_workspaces.brand_monitors</c> (brand sites and competitor domains).
/// </summary>
public interface IBrandMonitorStore
{
    Task<Result<IReadOnlyList<BrandMonitor>>> ListAsync(Guid workspaceId, CancellationToken ct = default);
    Task<Result<BrandMonitor>> GetAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default);
    Task<Result<BrandMonitor>> CreateAsync(Guid workspaceId, CreateBrandMonitorCommand command, CancellationToken ct = default);
    Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default);
    Task<Result<BrandMonitor>> MarkCrawledAsync(Guid workspaceId, Guid monitorId, MarkBrandMonitorCrawledCommand command, CancellationToken ct = default);
    Task<Result<IReadOnlyList<BrandMonitor>>> FindActiveBySeedUrlAsync(string seedUrl, string kind, CancellationToken ct = default);
}
