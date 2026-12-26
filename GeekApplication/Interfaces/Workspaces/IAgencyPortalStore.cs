using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// Persistence contract for multi-domain white-label agency portals, custom domain aliases,
/// subscription plan tiers, and workspace automated alert / scheduled report settings.
/// </summary>
public interface IAgencyPortalStore
{
    Task<Result<AgencyPortal>> GetPortalByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);

    Task<Result<AgencyPortal>> UpsertPortalAsync(Guid ownerUserId, UpsertAgencyPortalCommand command, CancellationToken ct = default);

    Task<Result<AgencyPortal>> UpdateSubscriptionAsync(Guid ownerUserId, UpdateAgencySubscriptionCommand command, CancellationToken ct = default);

    Task<Result<PublicPortalBrand>> GetPublicBrandByHostAsync(string host, CancellationToken ct = default);

    Task<Result<IReadOnlyList<AgencyPortalAlias>>> ListAliasesAsync(Guid portalId, CancellationToken ct = default);

    Task<Result<AgencyPortalAlias>> UpsertAliasAsync(Guid portalId, UpsertPortalAliasCommand command, CancellationToken ct = default);

    Task<Result<AgencyPortalAlias>> MarkAliasVerifiedAsync(Guid portalId, string host, bool setPrimary, CancellationToken ct = default);

    Task<Result<bool>> RemoveAliasAsync(Guid portalId, string host, CancellationToken ct = default);

    Task<Result<WorkspaceAlertSettings>> GetAlertSettingsAsync(Guid workspaceId, CancellationToken ct = default);

    Task<Result<WorkspaceAlertSettings>> UpsertAlertSettingsAsync(Guid workspaceId, UpsertWorkspaceAlertSettingsCommand command, CancellationToken ct = default);

    Task<Result<bool>> MarkReportSentAsync(Guid workspaceId, CancellationToken ct = default);
}
