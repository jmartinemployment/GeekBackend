using GeekAPI.Auth;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// Workspace-authenticated Milestone 1 launch readiness diagnostics (<c>GET /api/publishing/readiness</c>).
/// Returns booleans, status strings, and Pacific Time YouTube shared quota counters only; never returns
/// tokens, keys, client secrets, API keys, or connection strings.
/// </summary>
[ApiController]
[Route("api/publishing/readiness")]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class PublishingReadinessController(
    IWorkspaceStore workspaces,
    PublishingPlatformSettings settings,
    PublishingTokenProtector tokenProtector,
    RepurposingMediaSettings mediaSettings,
    IVpsMediaClient vpsMedia,
    IDataProtectionKeyStore dataProtectionKeys,
    IOptions<KeyManagementOptions> keyManagementOptions,
    IYouTubeQuotaStore youTubeQuotaStore,
    IOptions<YouTubeQuotaOptions> youTubeQuotaOptions,
    TimeProvider? clock = null,
    IWorkspaceMemberStore? members = null) : ControllerBase
{
    public sealed record ChannelReadiness(bool Configured);

    public sealed record MetaReadiness(bool Configured, bool AppConfigured, bool LoginConfigConfigured);

    public sealed record MediaServerReadiness(bool Configured, bool Reachable, string Status);

    public sealed record DataProtectionReadiness(bool RepositoryConfigured, bool StoreReachable, bool Active, int KeyCount);

    public sealed record TokenProtectorReadiness(bool Active, bool KeyVersioned, int KeyCount);

    public sealed record YouTubeQuotaReadiness(
        string QuotaDay,
        bool Available,
        int ProjectUploadsUsed,
        int ProjectMaxUploadsPerDay,
        int ProjectUnitsUsed,
        int ProjectMaxUnitsPerDay,
        int WorkspaceUploadsUsed,
        int WorkspaceMaxUploadsPerDay,
        int WorkspaceUnitsUsed,
        int WorkspaceMaxUnitsPerDay,
        int UploadUnitCost,
        bool ProjectQuotaRemaining,
        bool WorkspaceQuotaRemaining);

    public sealed record PublishingReadinessView(
        bool Milestone1Ready,
        bool CorePublishingConfigured,
        ChannelReadiness LinkedInPages,
        ChannelReadiness LinkedInProfile,
        MetaReadiness Meta,
        ChannelReadiness YouTube,
        MediaServerReadiness MediaServer,
        DataProtectionReadiness DataProtection,
        TokenProtectorReadiness TokenProtector,
        YouTubeQuotaReadiness YouTubeQuota);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await StoreAnswers.WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;

        var coreConfigured = settings.Configured;
        var linkedInPages = new ChannelReadiness(coreConfigured && settings.LinkedInPages.Missing() is null);
        var linkedInProfile = new ChannelReadiness(coreConfigured && settings.LinkedInProfile.Missing() is null);
        var metaAppConfigured = settings.Meta.AppId is not null && settings.Meta.AppSecret is not null;
        var metaLoginConfigured = settings.MetaLoginConfigId is not null;
        var meta = new MetaReadiness(
            Configured: coreConfigured && settings.MetaMissing() is null,
            AppConfigured: metaAppConfigured,
            LoginConfigConfigured: metaLoginConfigured);
        var youTube = new ChannelReadiness(coreConfigured && settings.YouTube.Missing() is null);

        var mediaServer = await CheckMediaServerAsync(workspace!.Id, ct);
        var dataProtection = await CheckDataProtectionAsync(ct);

        var keyCount = settings.EncryptionKeys.Count;
        var keyVersioned = tokenProtector.CurrentKeyVersion is not null;
        var protectorStatus = new TokenProtectorReadiness(
            Active: coreConfigured && keyVersioned && keyCount > 0,
            KeyVersioned: keyVersioned,
            KeyCount: keyCount);

        var quotaStatus = await CheckYouTubeQuotaAsync(workspace.Id, ct);

        var milestone1Ready = coreConfigured
            && linkedInPages.Configured
            && linkedInProfile.Configured
            && meta.Configured
            && youTube.Configured
            && mediaServer.Configured
            && mediaServer.Reachable
            && dataProtection.Active
            && protectorStatus.Active
            && quotaStatus.Available;

        return Ok(new PublishingReadinessView(
            Milestone1Ready: milestone1Ready,
            CorePublishingConfigured: coreConfigured,
            LinkedInPages: linkedInPages,
            LinkedInProfile: linkedInProfile,
            Meta: meta,
            YouTube: youTube,
            MediaServer: mediaServer,
            DataProtection: dataProtection,
            TokenProtector: protectorStatus,
            YouTubeQuota: quotaStatus));
    }

    private async Task<MediaServerReadiness> CheckMediaServerAsync(Guid workspaceId, CancellationToken ct)
    {
        if (!mediaSettings.Configured)
            return new MediaServerReadiness(Configured: false, Reachable: false, Status: "unconfigured");

        try
        {
            var probe = await vpsMedia.ListAsync(workspaceId, ct).ConfigureAwait(false);
            return probe.IsSuccess
                ? new MediaServerReadiness(Configured: true, Reachable: true, Status: "ready")
                : new MediaServerReadiness(Configured: true, Reachable: false, Status: "unreachable");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new MediaServerReadiness(Configured: true, Reachable: false, Status: "unreachable");
        }
    }

    private async Task<DataProtectionReadiness> CheckDataProtectionAsync(CancellationToken ct)
    {
        var repositoryConfigured = keyManagementOptions.Value.XmlRepository is IRepositoryXmlRepository;
        try
        {
            var listed = await dataProtectionKeys.ListAsync(ct).ConfigureAwait(false);
            if (!listed.IsSuccess)
            {
                return new DataProtectionReadiness(
                    RepositoryConfigured: repositoryConfigured,
                    StoreReachable: false,
                    Active: false,
                    KeyCount: 0);
            }

            var count = listed.Value?.Count ?? 0;
            return new DataProtectionReadiness(
                RepositoryConfigured: repositoryConfigured,
                StoreReachable: true,
                Active: repositoryConfigured,
                KeyCount: count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new DataProtectionReadiness(
                RepositoryConfigured: repositoryConfigured,
                StoreReachable: false,
                Active: false,
                KeyCount: 0);
        }
    }

    private async Task<YouTubeQuotaReadiness> CheckYouTubeQuotaAsync(Guid workspaceId, CancellationToken ct)
    {
        var cfg = youTubeQuotaOptions.Value;
        var projectMaxUploads = Math.Max(1, cfg.ProjectMaxUploadsPerDay);
        var projectMaxUnits = Math.Max(1, cfg.ProjectMaxUnitsPerDay);
        var workspaceMaxUploads = Math.Max(1, Math.Min(cfg.WorkspaceMaxUploadsPerDay, projectMaxUploads));
        var workspaceMaxUnits = Math.Max(1, Math.Min(cfg.WorkspaceMaxUnitsPerDay, projectMaxUnits));
        var uploadUnitCost = Math.Max(1, cfg.UploadUnitCost);
        var day = YouTubeQuotaGuard.QuotaDayFor((clock ?? TimeProvider.System).GetUtcNow());
        var dayText = day.ToString("yyyy-MM-dd");

        try
        {
            var usage = await youTubeQuotaStore.GetUsageAsync(day, workspaceId, ct).ConfigureAwait(false);
            if (!usage.IsSuccess || usage.Value is null)
            {
                return new YouTubeQuotaReadiness(
                    QuotaDay: dayText,
                    Available: false,
                    ProjectUploadsUsed: 0,
                    ProjectMaxUploadsPerDay: projectMaxUploads,
                    ProjectUnitsUsed: 0,
                    ProjectMaxUnitsPerDay: projectMaxUnits,
                    WorkspaceUploadsUsed: 0,
                    WorkspaceMaxUploadsPerDay: workspaceMaxUploads,
                    WorkspaceUnitsUsed: 0,
                    WorkspaceMaxUnitsPerDay: workspaceMaxUnits,
                    UploadUnitCost: uploadUnitCost,
                    ProjectQuotaRemaining: false,
                    WorkspaceQuotaRemaining: false);
            }

            var u = usage.Value;
            var projectRemaining = u.ProjectUploadsUsed + 1 <= projectMaxUploads
                && u.ProjectUnitsUsed + uploadUnitCost <= projectMaxUnits;
            var workspaceRemaining = u.WorkspaceUploadsUsed + 1 <= workspaceMaxUploads
                && u.WorkspaceUnitsUsed + uploadUnitCost <= workspaceMaxUnits;

            return new YouTubeQuotaReadiness(
                QuotaDay: dayText,
                Available: true,
                ProjectUploadsUsed: u.ProjectUploadsUsed,
                ProjectMaxUploadsPerDay: projectMaxUploads,
                ProjectUnitsUsed: u.ProjectUnitsUsed,
                ProjectMaxUnitsPerDay: projectMaxUnits,
                WorkspaceUploadsUsed: u.WorkspaceUploadsUsed,
                WorkspaceMaxUploadsPerDay: workspaceMaxUploads,
                WorkspaceUnitsUsed: u.WorkspaceUnitsUsed,
                WorkspaceMaxUnitsPerDay: workspaceMaxUnits,
                UploadUnitCost: uploadUnitCost,
                ProjectQuotaRemaining: projectRemaining,
                WorkspaceQuotaRemaining: workspaceRemaining);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return new YouTubeQuotaReadiness(
                QuotaDay: dayText,
                Available: false,
                ProjectUploadsUsed: 0,
                ProjectMaxUploadsPerDay: projectMaxUploads,
                ProjectUnitsUsed: 0,
                ProjectMaxUnitsPerDay: projectMaxUnits,
                WorkspaceUploadsUsed: 0,
                WorkspaceMaxUploadsPerDay: workspaceMaxUploads,
                WorkspaceUnitsUsed: 0,
                WorkspaceMaxUnitsPerDay: workspaceMaxUnits,
                UploadUnitCost: uploadUnitCost,
                ProjectQuotaRemaining: false,
                WorkspaceQuotaRemaining: false);
        }
    }
}
