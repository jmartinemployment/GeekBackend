using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Strategy;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// Performance Strategist, deterministic Best-Time-to-Post scoring, and White-Label Agency PDF Reports
/// (<c>/api/publishing/analytics/best-times</c>, <c>/api/publishing/analytics/strategy/*</c>, and
/// <c>/api/publishing/analytics/report.pdf</c>).
/// </summary>
[ApiController]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class PublishingStrategyController(
    IWorkspaceStore workspaces,
    IStrategyReportStore strategyStore,
    IAnalyticsStore analyticsStore,
    IBrandBrainStore brandBrain,
    PerformanceStrategistAgent strategist,
    IWorkspaceMemberStore? members = null,
    IWorkspaceLogoStore? logoStore = null,
    DrawnMedia? drawn = null,
    TimeProvider? clock = null) : ControllerBase
{
    public sealed record GenerateStrategyRequest(int? Days = null, string? TimeZone = null);

    /// <summary>Deterministic ranked Best-Time-to-Post slots with explicit <c>insufficientSample</c> flags (N &lt; 5).</summary>
    [HttpGet("api/publishing/analytics/best-times")]
    public async Task<IActionResult> BestTimes(
        [FromQuery] string? platform,
        [FromQuery] string? days,
        [FromQuery] string? timeZone,
        CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;

        var rawDays = string.IsNullOrWhiteSpace(days) ? "90" : days;
        if (!AnalyticsMath.TryParseDaysWindow(rawDays, out var parsedDays, out var error))
            return Failure(this, error, StoreFailureCodes.InvalidRequest);

        if (!string.IsNullOrWhiteSpace(platform) && SmartQueuePlatforms.NormalizeAccountPlatform(platform) is null)
            return Failure(this, $"Unsupported platform filter '{platform}'.", StoreFailureCodes.InvalidRequest);

        var rows = await strategyStore.ListPublishedPerformanceAsync(workspace!.Id, parsedDays, ct);
        if (!rows.IsSuccess) return Failure(this, rows.Error, rows.ErrorCode);

        var scored = BestTimeScorer.Score(rows.Value!, platform, parsedDays, timeZone);
        return Ok(scored);
    }

    /// <summary>Most recent Performance Strategist report for the workspace.</summary>
    [HttpGet("api/publishing/analytics/strategy/latest")]
    public async Task<IActionResult> LatestStrategy(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await strategyStore.GetLatestAsync(workspace!.Id, ct));
    }

    /// <summary>Lists recent Performance Strategist reports, newest first.</summary>
    [HttpGet("api/publishing/analytics/strategy")]
    public async Task<IActionResult> ListStrategy([FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await strategyStore.ListAsync(workspace!.Id, limit ?? 10, ct));
    }

    /// <summary>Generates a new Performance Strategist report (RBAC: owner, admin, editor, or reviewer).</summary>
    [HttpPost("api/publishing/analytics/strategy/generate")]
    public async Task<IActionResult> GenerateStrategy([FromBody] GenerateStrategyRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ScheduleApprovedDrafts, ct);
        if (refusal is not null) return refusal;

        var windowDays = request?.Days ?? StrategyAndQueueLimits.DefaultStrategyWindowDays;
        if (windowDays is not (7 or 30 or 90))
            return Failure(this, "days must be 7, 30, or 90.", StoreFailureCodes.InvalidRequest);

        var generated = await strategist.GenerateAsync(workspace!.Id, windowDays, request?.TimeZone, ct);
        return Answer(this, generated);
    }

    /// <summary>
    /// Deterministic White-Label Agency PDF Report combining workspace brand design tokens, chosen workspace logo,
    /// KPI summary, format confidence table, repurposing lineages, and verified strategy recommendations.
    /// </summary>
    [HttpGet("api/publishing/analytics/report.pdf")]
    public async Task<IActionResult> DownloadPdfReport(
        [FromQuery] string? days,
        [FromQuery] string? title,
        [FromQuery] string? footer,
        [FromQuery] bool includeLogo = true,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        if (!AnalyticsMath.TryParseDaysWindow(days, out var parsedDays, out var error))
            return Failure(this, error, StoreFailureCodes.InvalidRequest);

        var overviewRes = await analyticsStore.GetOverviewAsync(workspace!.Id, parsedDays, ct);
        if (!overviewRes.IsSuccess) return Failure(this, overviewRes.Error, overviewRes.ErrorCode);

        var formatsRes = await analyticsStore.GetFormatsAsync(workspace.Id, parsedDays, ct);
        if (!formatsRes.IsSuccess) return Failure(this, formatsRes.Error, formatsRes.ErrorCode);

        var lineageRes = await analyticsStore.GetLineageAsync(workspace.Id, parsedDays, ct);
        if (!lineageRes.IsSuccess) return Failure(this, lineageRes.Error, lineageRes.ErrorCode);

        var latestStrategyRes = await strategyStore.GetLatestAsync(workspace.Id, ct);
        var latestStrategy = latestStrategyRes.IsSuccess ? latestStrategyRes.Value : null;

        var profileRes = await brandBrain.GetBaseProfileAsync(workspace.Id, ct);
        var tokens = BrandDesignTokens.OperatorDefault;
        var brandName = workspace.Name;
        if (profileRes.IsSuccess && profileRes.Value is { } profile)
        {
            if (!string.IsNullOrWhiteSpace(profile.CanonicalBrandName))
                brandName = profile.CanonicalBrandName.Trim();
            if (BrandDesignTokens.TryParse(profile.BrandDesignTokensJson, out var parsedTokens, out _) && parsedTokens is not null)
                tokens = parsedTokens;
        }

        byte[]? whiteLogo = null;
        byte[]? blackLogo = null;
        if (includeLogo && logoStore is not null && drawn is not null)
        {
            var logosRes = await logoStore.ListLogosAsync(workspace.Id, ct);
            if (logosRes.IsSuccess && logosRes.Value is not null)
            {
                foreach (var logo in logosRes.Value)
                {
                    var bytes = await drawn.ReadAsync(workspace.Id, logo.MediaId, MediaFileKinds.Image, ct);
                    if (!bytes.IsSuccess || bytes.Value is not { Length: > 0 }) continue;
                    if (string.Equals(logo.Colour, WorkspaceLogoColours.White, StringComparison.OrdinalIgnoreCase)) whiteLogo = bytes.Value;
                    else if (string.Equals(logo.Colour, WorkspaceLogoColours.Black, StringComparison.OrdinalIgnoreCase)) blackLogo = bytes.Value;
                }
            }
        }

        var safeTitle = string.IsNullOrWhiteSpace(title)
            ? $"{brandName} Social Performance Report"
            : title.Trim().Length > 120 ? title.Trim()[..120] : title.Trim();
        var safeFooter = string.IsNullOrWhiteSpace(footer)
            ? null
            : footer.Trim().Length > 180 ? footer.Trim()[..180] : footer.Trim();
        var windowLabel = parsedDays is { } d ? $"Last {d} days" : "All time";

        var pdfBytes = WhiteLabelReportPdfRenderer.Render(new WhiteLabelReportInput(
            ReportTitle: safeTitle,
            BrandDisplayName: brandName,
            WindowLabel: windowLabel,
            GeneratedAtUtc: (clock ?? TimeProvider.System).GetUtcNow(),
            Tokens: tokens,
            Overview: overviewRes.Value!,
            Formats: formatsRes.Value!,
            Lineage: lineageRes.Value!,
            LatestStrategy: latestStrategy,
            WhiteLogoBytes: whiteLogo,
            BlackLogoBytes: blackLogo,
            CustomFooter: safeFooter,
            IncludeLogo: includeLogo));

        var fileName = WhiteLabelReportPdfRenderer.SafePdfFileName(safeTitle);
        Response.Headers.CacheControl = "no-store";
        return File(pdfBytes, WhiteLabelReportPdfRenderer.ContentType, fileName);
    }
}
