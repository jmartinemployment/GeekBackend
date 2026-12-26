using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// repo/workspaces and repo/media over the GeekRepository client: the person's workspace, whether a stored file is still needed, the
/// Media Library's location and the record of each staged file.
/// </summary>
public sealed class HttpWorkspaceStores(HttpClient http, ILogger<HttpWorkspaceStores> logger)
    : HttpStoreClient(http, logger), IWorkspaceStore, IOperatorWorkspaces, IWorkspaceLogoStore, IWorkspaceMemberStore, IWorkspaceInviteStore, IAgencyPortalStore, IBrandBrainStore, IBrandMonitorStore, IAccountRuleStore, IMediaReferenceStore,
      IMediaLibraryStore, IStagedMediaStore
{
    public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, $"repo/workspaces/by-owner/{ownerUserId}", null, ct);

    public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}", null, ct);

    public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, "repo/workspaces", command, ct);

    public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/demo", null, ct);

    public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/demo-filled", null, ct);

    public Task<Result<Workspace>> AcceptAiConsentAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/ai-consent", null, ct);

    public Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/operator", new SetOperatorCommand(isOperator), ct);

    public Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, "repo/workspaces/operator", null, ct);

    public async Task<Result<IReadOnlyList<WorkspaceLogo>>> ListLogosAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<WorkspaceLogo>>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/logos", null, ct).ConfigureAwait(false));

    public Task<Result<WorkspaceLogo>> ChooseLogoAsync(Guid workspaceId, string colour, ChooseWorkspaceLogoCommand command, CancellationToken ct = default) =>
        SendAsync<WorkspaceLogo>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/logos/{Uri.EscapeDataString(colour)}", command, ct);

    // ----- Workspace Members & Multi-Workspace -----

    public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default) =>
        SendAsync<WorkspaceMembership>(null, HttpMethod.Get, $"repo/workspaces/by-member/{userId}", null, ct);

    public async Task<Result<IReadOnlyList<WorkspaceMembership>>> ListMembershipsForUserAsync(Guid userId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<WorkspaceMembership>>(null, HttpMethod.Get, $"repo/workspaces/by-member/{userId}/all", null, ct).ConfigureAwait(false));

    public Task<Result<WorkspaceMembership>> GetMembershipForUserInWorkspaceAsync(Guid userId, Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<WorkspaceMembership>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/by-member/{userId}", null, ct);

    public Task<Result<WorkspaceMembership>> CreateAdditionalWorkspaceAsync(CreateClientWorkspaceCommand command, CancellationToken ct = default) =>
        SendAsync<WorkspaceMembership>(null, HttpMethod.Post, "repo/workspaces/client", command, ct);

    public async Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<WorkspaceMember>>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/members", null, ct).ConfigureAwait(false));

    public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) =>
        SendAsync<WorkspaceMember>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/members", command, ct);

    public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) =>
        SendAsync<bool>(null, HttpMethod.Delete, $"repo/workspaces/{workspaceId}/members/{userId}", null, ct);

    // ----- Workspace Email Invites -----

    public Task<Result<WorkspaceInvite>> CreateInviteAsync(Guid workspaceId, CreateWorkspaceInviteCommand command, CancellationToken ct = default) =>
        SendAsync<WorkspaceInvite>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/invites", command, ct);

    public async Task<Result<IReadOnlyList<WorkspaceInvite>>> ListInvitesAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<WorkspaceInvite>>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/invites", null, ct).ConfigureAwait(false));

    public Task<Result<bool>> RevokeInviteAsync(Guid workspaceId, Guid inviteId, CancellationToken ct = default) =>
        SendAsync<bool>(null, HttpMethod.Delete, $"repo/workspaces/{workspaceId}/invites/{inviteId}", null, ct);

    public Task<Result<WorkspaceInvite>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default) =>
        SendAsync<WorkspaceInvite>(null, HttpMethod.Get, $"repo/workspace-invites/by-hash/{Uri.EscapeDataString(tokenHash)}", null, ct);

    public Task<Result<WorkspaceMembership>> AcceptInviteAsync(string tokenHash, AcceptWorkspaceInviteCommand command, CancellationToken ct = default) =>
        SendAsync<WorkspaceMembership>(null, HttpMethod.Post, $"repo/workspace-invites/by-hash/{Uri.EscapeDataString(tokenHash)}/accept", command, ct);

    // ----- Multi-Domain White-Label Portals, Billing & Alerts -----

    public Task<Result<AgencyPortal>> GetPortalByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        SendAsync<AgencyPortal>(null, HttpMethod.Get, $"repo/agency-portals/by-owner/{ownerUserId}", null, ct);

    public Task<Result<AgencyPortal>> UpsertPortalAsync(Guid ownerUserId, UpsertAgencyPortalCommand command, CancellationToken ct = default) =>
        SendAsync<AgencyPortal>(null, HttpMethod.Put, $"repo/agency-portals/by-owner/{ownerUserId}", command, ct);

    public Task<Result<AgencyPortal>> UpdateSubscriptionAsync(Guid ownerUserId, UpdateAgencySubscriptionCommand command, CancellationToken ct = default) =>
        SendAsync<AgencyPortal>(null, HttpMethod.Put, $"repo/agency-portals/by-owner/{ownerUserId}/subscription", command, ct);

    public Task<Result<PublicPortalBrand>> GetPublicBrandByHostAsync(string host, CancellationToken ct = default) =>
        SendAsync<PublicPortalBrand>(null, HttpMethod.Get, $"repo/agency-portals/public-brand?host={Uri.EscapeDataString(host)}", null, ct);

    public async Task<Result<IReadOnlyList<AgencyPortalAlias>>> ListAliasesAsync(Guid portalId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<AgencyPortalAlias>>(null, HttpMethod.Get, $"repo/agency-portals/{portalId}/aliases", null, ct).ConfigureAwait(false));

    public Task<Result<AgencyPortalAlias>> UpsertAliasAsync(Guid portalId, UpsertPortalAliasCommand command, CancellationToken ct = default) =>
        SendAsync<AgencyPortalAlias>(null, HttpMethod.Post, $"repo/agency-portals/{portalId}/aliases", command, ct);

    public Task<Result<AgencyPortalAlias>> MarkAliasVerifiedAsync(Guid portalId, string host, bool setPrimary, CancellationToken ct = default) =>
        SendAsync<AgencyPortalAlias>(null, HttpMethod.Post, $"repo/agency-portals/{portalId}/aliases/verify", new { host, setPrimary }, ct);

    public Task<Result<bool>> RemoveAliasAsync(Guid portalId, string host, CancellationToken ct = default) =>
        SendAsync<bool>(null, HttpMethod.Delete, $"repo/agency-portals/{portalId}/aliases/{Uri.EscapeDataString(host)}", null, ct);

    public Task<Result<WorkspaceAlertSettings>> GetAlertSettingsAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<WorkspaceAlertSettings>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/alerts", null, ct);

    public Task<Result<WorkspaceAlertSettings>> UpsertAlertSettingsAsync(Guid workspaceId, UpsertWorkspaceAlertSettingsCommand command, CancellationToken ct = default) =>
        SendAsync<WorkspaceAlertSettings>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/alerts", command, ct);

    public Task<Result<bool>> MarkReportSentAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<bool>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/alerts/report-sent", null, ct);

    // ----- Brand Brain -----

    public async Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<BrandProfile>>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/brand/profiles", null, ct).ConfigureAwait(false));

    public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<BrandProfile>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/brand/profile", null, ct);

    public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) =>
        SendAsync<BrandProfile>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/brand/profile", command, ct);

    public async Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(
        Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default)
    {
        var query = $"?activeOnly={(activeOnly ? "true" : "false")}"
            + (brandProfileId is { } profileId ? $"&brandProfileId={profileId}" : "");
        return AsReadOnly(await SendAsync<List<BrandPolicyRule>>(
            null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/brand/rules{query}", null, ct).ConfigureAwait(false));
    }

    public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(
        Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) =>
        SendAsync<BrandPolicyRule>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/brand/rules", command, ct);

    public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) =>
        SendAsync<bool>(null, HttpMethod.Delete, $"repo/workspaces/{workspaceId}/brand/rules/{ruleId}", null, ct);

    public async Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(
        Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default)
    {
        var parameters = new List<string>();
        if (brandProfileId is { } profileId) parameters.Add($"brandProfileId={profileId}");
        if (!string.IsNullOrWhiteSpace(status)) parameters.Add($"status={Uri.EscapeDataString(status)}");
        var query = parameters.Count > 0 ? "?" + string.Join("&", parameters) : "";
        return AsReadOnly(await SendAsync<List<BrandFact>>(
            null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/brand/facts{query}", null, ct).ConfigureAwait(false));
    }

    public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) =>
        SendAsync<BrandFact>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/brand/facts", command, ct);

    public Task<Result<BrandFact>> UpdateFactStatusAsync(
        Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) =>
        SendAsync<BrandFact>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/brand/facts/{factId}/status", command, ct);

    public async Task<Result<IReadOnlyList<GeekApplication.Models.Publishing.AccountRule>>> ListRulesAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<GeekApplication.Models.Publishing.AccountRule>>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/account-rules", null, ct)
            .ConfigureAwait(false));

    public Task<Result<GeekApplication.Models.Publishing.AccountRule>> SetRuleAsync(
        Guid workspaceId, string accountKind, GeekApplication.Models.Publishing.SetAccountRuleCommand command, CancellationToken ct = default) =>
        SendAsync<GeekApplication.Models.Publishing.AccountRule>(
            null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/account-rules/{Uri.EscapeDataString(accountKind)}", command, ct);

    public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
        SendAsync<MediaReference>(workspaceId, HttpMethod.Get, $"repo/media/{mediaId}/referenced", null, ct);

    public async Task<Result<IReadOnlyList<StagedMediaUse>>> ListStagedUsesAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<StagedMediaUse>>(workspaceId, HttpMethod.Get, "repo/media/staged-uses", null, ct).ConfigureAwait(false));

    // ----- The Media Library's location -----

    Task<Result<MediaLibrary>> IMediaLibraryStore.GetAsync(Guid workspaceId, CancellationToken ct) =>
        SendAsync<MediaLibrary>(workspaceId, HttpMethod.Get, "repo/media/library", null, ct);

    Task<Result<MediaLibrary>> IMediaLibraryStore.SetAsync(Guid workspaceId, SetMediaLibraryCommand command, CancellationToken ct) =>
        SendAsync<MediaLibrary>(workspaceId, HttpMethod.Put, "repo/media/library", command, ct);

    Task<Result<MediaLibrary>> IMediaLibraryStore.SetLogosFolderAsync(Guid workspaceId, SetLogosFolderCommand command, CancellationToken ct) =>
        SendAsync<MediaLibrary>(workspaceId, HttpMethod.Put, "repo/media/library/logos-folder", command, ct);

    // ----- Staged files -----

    Task<Result<StagedMedia>> IStagedMediaStore.GetAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Get, $"repo/media/{mediaId}", null, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.RecordUploadAsync(Guid workspaceId, RecordUploadCommand command, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, "repo/media/uploads", command, ct);

    async Task<Result<IReadOnlyList<StagedMedia>>> IStagedMediaStore.RecordMadeAsync(Guid workspaceId, RecordMadeMediaCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<StagedMedia>>(workspaceId, HttpMethod.Post, "repo/media/made", command, ct).ConfigureAwait(false));

    Task<Result<StagedMedia>> IStagedMediaStore.RecordDrawnAsync(Guid workspaceId, RecordDrawnMediaCommand command, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, "repo/media/drawn", command, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.DiscardDrawnAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Delete, $"repo/media/drawn/{mediaId}", null, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, $"repo/media/{mediaId}/stored", null, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, $"repo/media/{mediaId}/saved", command, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.RenameAsync(Guid workspaceId, Guid mediaId, RenameMediaCommand command, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Patch, $"repo/media/{mediaId}", command, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.MarkStagingDeletedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, $"repo/media/{mediaId}/staging-deleted", null, ct);

    async Task<Result<IReadOnlyList<StagedMedia>>> IStagedMediaStore.ListUnsavedAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<StagedMedia>>(workspaceId, HttpMethod.Get, "repo/media/unsaved", null, ct).ConfigureAwait(false));

    async Task<Result<IReadOnlyList<StagedMedia>>> IStagedMediaStore.ListSavedOnStagingAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<StagedMedia>>(null, HttpMethod.Get, "repo/media/worker/saved-on-staging", null, ct).ConfigureAwait(false));

    // ----- Brand & Competitor Domain Monitors (migration 0144) -----

    async Task<Result<IReadOnlyList<BrandMonitor>>> IBrandMonitorStore.ListAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<BrandMonitor>>(workspaceId, HttpMethod.Get, $"repo/workspaces/{workspaceId}/brand/monitors", null, ct).ConfigureAwait(false));

    Task<Result<BrandMonitor>> IBrandMonitorStore.GetAsync(Guid workspaceId, Guid monitorId, CancellationToken ct) =>
        SendAsync<BrandMonitor>(workspaceId, HttpMethod.Get, $"repo/workspaces/{workspaceId}/brand/monitors/{monitorId}", null, ct);

    Task<Result<BrandMonitor>> IBrandMonitorStore.CreateAsync(Guid workspaceId, CreateBrandMonitorCommand command, CancellationToken ct) =>
        SendAsync<BrandMonitor>(workspaceId, HttpMethod.Post, $"repo/workspaces/{workspaceId}/brand/monitors", command, ct);

    Task<Result<bool>> IBrandMonitorStore.DeleteAsync(Guid workspaceId, Guid monitorId, CancellationToken ct) =>
        SendAsync<bool>(workspaceId, HttpMethod.Delete, $"repo/workspaces/{workspaceId}/brand/monitors/{monitorId}", null, ct);

    Task<Result<BrandMonitor>> IBrandMonitorStore.MarkCrawledAsync(Guid workspaceId, Guid monitorId, MarkBrandMonitorCrawledCommand command, CancellationToken ct) =>
        SendAsync<BrandMonitor>(workspaceId, HttpMethod.Post, $"repo/workspaces/{workspaceId}/brand/monitors/{monitorId}/crawled", command, ct);

    async Task<Result<IReadOnlyList<BrandMonitor>>> IBrandMonitorStore.FindActiveBySeedUrlAsync(string seedUrl, string kind, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<BrandMonitor>>(
            null,
            HttpMethod.Get,
            $"repo/brand-monitors/by-seed?seedUrl={Uri.EscapeDataString(seedUrl)}&kind={Uri.EscapeDataString(kind)}",
            null,
            ct).ConfigureAwait(false));
}
