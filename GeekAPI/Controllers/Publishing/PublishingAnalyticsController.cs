using GeekAPI.Auth;
using GeekAPI.Services.Publishing.Metrics;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// Deterministic cross-platform analytics and repurposing lineage endpoints (<c>/api/publishing/analytics/*</c>
/// and <c>POST /api/publishing/posts/{postId}/metrics/refresh</c>). Workspace-scoped via JWT subject and RBAC.
/// </summary>
[ApiController]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class PublishingAnalyticsController(
    IWorkspaceStore workspaces,
    IAnalyticsStore analytics,
    IPostStore posts,
    ISocialAccountStore accounts,
    MetricSyncService metricSync,
    IWorkspaceMemberStore? members = null) : ControllerBase
{
    /// <summary>Workspace KPI totals and per-platform summary over 7, 30, 90 days, or all time.</summary>
    [HttpGet("api/publishing/analytics/overview")]
    public async Task<IActionResult> Overview([FromQuery] string? days, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        if (!AnalyticsMath.TryParseDaysWindow(days, out var parsedDays, out var error))
            return Failure(this, error, StoreFailureCodes.InvalidRequest);

        return Answer(this, await analytics.GetOverviewAsync(workspace!.Id, parsedDays, ct));
    }

    /// <summary>Channel and format breakdown with mean/median engagement rate and deterministic <c>insufficientSample</c> flag.</summary>
    [HttpGet("api/publishing/analytics/formats")]
    public async Task<IActionResult> Formats([FromQuery] string? days, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        if (!AnalyticsMath.TryParseDaysWindow(days, out var parsedDays, out var error))
            return Failure(this, error, StoreFailureCodes.InvalidRequest);

        return Answer(this, await analytics.GetFormatsAsync(workspace!.Id, parsedDays, ct));
    }

    /// <summary>Repurposing lineage rollup grouping every derived piece under its source asset.</summary>
    [HttpGet("api/publishing/analytics/lineage")]
    public async Task<IActionResult> Lineage([FromQuery] string? days, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        if (!AnalyticsMath.TryParseDaysWindow(days, out var parsedDays, out var error))
            return Failure(this, error, StoreFailureCodes.InvalidRequest);

        return Answer(this, await analytics.GetLineageAsync(workspace!.Id, parsedDays, ct));
    }

    /// <summary>Explicit user-triggered one-shot manual metric refresh for a published post (RBAC + YouTube quota guarded).</summary>
    [HttpPost("api/publishing/posts/{postId:guid}/metrics/refresh")]
    public async Task<IActionResult> RefreshPostMetrics(Guid postId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;
        if (postId == Guid.Empty)
            return Failure(this, "A post id is required.", StoreFailureCodes.InvalidRequest);

        var postResult = await posts.GetAsync(workspace!.Id, postId, ct);
        if (!postResult.IsSuccess) return Failure(this, postResult.Error, postResult.ErrorCode);
        var post = postResult.Value!;

        if (post.Status != PostStatuses.Published || string.IsNullOrWhiteSpace(post.PlatformPostId))
        {
            return Failure(
                this,
                "Only published posts with a platform post id can have their metrics refreshed.",
                StoreFailureCodes.Conflict);
        }

        string? accountPlatform = null;
        if (post.AccountId is { } accountId)
        {
            var listed = await accounts.ListAsync(workspace.Id, ct);
            if (listed.IsSuccess)
            {
                accountPlatform = listed.Value!
                    .FirstOrDefault(a => a.Id == accountId)
                    ?.Platform;
            }
        }

        var result = await metricSync.SyncPostAsync(post, accountPlatform, MetricCheckpoints.Manual, ct);
        if (result.Status == MetricSyncStatuses.Failed)
        {
            var statusCode = result.ErrorCode switch
            {
                PublishingFailureCodes.PlatformDailyQuotaReached => StatusCodes.Status429TooManyRequests,
                SocialFailureCodes.RateLimited => StatusCodes.Status429TooManyRequests,
                SocialFailureCodes.TokenInvalid => StatusCodes.Status409Conflict,
                SocialFailureCodes.Forbidden => StatusCodes.Status403Forbidden,
                StoreFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status502BadGateway,
            };
            return StatusCode(statusCode, new
            {
                error = result.ErrorMessage ?? "Metric refresh failed.",
                code = result.ErrorCode ?? SocialFailureCodes.PlatformUnavailable,
            });
        }

        return Ok(new RefreshPostMetricsAnswer(post.Id, result.Status, result.Note, result.Snapshot));
    }
}
