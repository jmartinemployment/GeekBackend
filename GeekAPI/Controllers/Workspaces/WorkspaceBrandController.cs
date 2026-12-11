using GeekAPI.Auth;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// api/workspace/brand: the signed-in person's workspace Brand Brain (base brand profile, deterministic lexicon/compliance rules,
/// and verified facts). Workspace identity is always resolved from the token's subject, never from the request body or query.
/// </summary>
[ApiController]
[Route("api/workspace/brand")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class WorkspaceBrandController(
    IWorkspaceStore workspaces,
    IBrandBrainStore brand,
    IWorkspaceMemberStore? members = null,
    IBrandMonitorStore? monitors = null,
    BrandStylometricProfiler? stylometricProfiler = null,
    GeekCrawlerProgressNotifier? crawlerNotifier = null,
    TimeProvider? clock = null) : ControllerBase
{
    public sealed record WorkspaceBrandSummary(
        BrandProfile? BaseProfile,
        IReadOnlyList<BrandPolicyRule> ActiveRules,
        IReadOnlyList<BrandFact> Facts);

    public sealed record FactStatusRequest(string? Status);
    public sealed record RefreshStylometricsRequest(Guid CrawlRunId);

    [HttpGet]
    public async Task<IActionResult> GetSummary(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewBrandBrain, ct);
        if (refusal is not null) return refusal;

        var profile = await brand.GetBaseProfileAsync(workspace!.Id, ct);
        if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
            return Failure(this, profile.Error, profile.ErrorCode);

        var rules = await brand.ListPolicyRulesAsync(workspace.Id, profile.Value?.Id, activeOnly: true, ct);
        if (!rules.IsSuccess) return Failure(this, rules.Error, rules.ErrorCode);

        var facts = await brand.ListFactsAsync(workspace.Id, profile.Value?.Id, status: null, ct);
        if (!facts.IsSuccess) return Failure(this, facts.Error, facts.ErrorCode);

        return Ok(new WorkspaceBrandSummary(profile.IsSuccess ? profile.Value : null, rules.Value!, facts.Value!));
    }

    [HttpPut("profile")]
    public async Task<IActionResult> UpsertBaseProfile([FromBody] UpsertBrandProfileCommand? request, CancellationToken ct)
    {
        if (BrandBrainLimits.ProfileProblem(request) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await brand.UpsertBaseProfileAsync(workspace!.Id, request!, ct));
    }

    /// <summary>
    /// Deterministically computes stylometric brand voice metrics from a MongoDB crawl run's typed Blocks
    /// (zero LLM calls, zero Markdown) and stores <c>stylometrics_json</c> on the workspace's base Brand Profile.
    /// </summary>
    [HttpPost("profile/refresh-stylometrics")]
    public async Task<IActionResult> RefreshStylometrics([FromBody] RefreshStylometricsRequest? request, CancellationToken ct)
    {
        if (request is null || request.CrawlRunId == Guid.Empty)
            return Failure(this, "A crawlRunId is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        if (stylometricProfiler is null)
            return Failure(this, "Brand stylometric profiler is not available.", StoreFailureCodes.NotConfigured);

        return Answer(this, await stylometricProfiler.RefreshWorkspaceStylometricsAsync(workspace!.Id, request.CrawlRunId, ct));
    }

    // ----- Brand & Competitor Domain Monitors (migration 0144) -----

    [HttpGet("monitors")]
    public async Task<IActionResult> ListMonitors(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewBrandBrain, ct);
        if (refusal is not null) return refusal;
        if (monitors is null)
            return Failure(this, "Brand monitors store is not available.", StoreFailureCodes.NotConfigured);

        return Answer(this, await monitors.ListAsync(workspace!.Id, ct));
    }

    [HttpPost("monitors")]
    public async Task<IActionResult> CreateMonitor([FromBody] CreateBrandMonitorCommand? request, CancellationToken ct)
    {
        var (_, problem) = BrandMonitorLimits.ValidateCreate(request);
        if (problem is not null)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;
        if (monitors is null)
            return Failure(this, "Brand monitors store is not available.", StoreFailureCodes.NotConfigured);

        return Answer(this, await monitors.CreateAsync(workspace!.Id, request!, ct));
    }

    [HttpDelete("monitors/{id:guid}")]
    public async Task<IActionResult> DeleteMonitor(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A monitor id is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;
        if (monitors is null)
            return Failure(this, "Brand monitors store is not available.", StoreFailureCodes.NotConfigured);

        return Answer(this, await monitors.DeleteAsync(workspace!.Id, id, ct));
    }

    [HttpPost("monitors/{id:guid}/crawl-now")]
    public async Task<IActionResult> CrawlMonitorNow(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A monitor id is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;
        if (monitors is null)
            return Failure(this, "Brand monitors store is not available.", StoreFailureCodes.NotConfigured);
        if (crawlerNotifier is null)
            return Failure(this, "Realtime crawler wake notifier is not available.", StoreFailureCodes.NotConfigured);

        var loaded = await monitors.GetAsync(workspace!.Id, id, ct);
        if (!loaded.IsSuccess) return Failure(this, loaded.Error, loaded.ErrorCode);

        var monitor = loaded.Value!;
        var crawlType = BrandMonitorKinds.ToCrawlType(monitor.Kind);
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var wake = new WakeCrawlScheduleEvent(
            ScheduleId: monitor.Id,
            OwnerUserId: workspace.OwnerUserId.ToString("D"),
            CrawlType: crawlType,
            SeedUrl: monitor.SeedUrl,
            MaxPages: null,
            TriggeredAtUtc: now);

        await crawlerNotifier.PushScheduleWakeAsync(wake, ct);
        return Ok(new
        {
            ok = true,
            monitorId = monitor.Id,
            crawlType,
            seedUrl = monitor.SeedUrl,
            triggeredAtUtc = now,
        });
    }

    [HttpGet("rules")]
    public async Task<IActionResult> ListRules([FromQuery] bool activeOnly = true, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewBrandBrain, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await brand.ListPolicyRulesAsync(workspace!.Id, null, activeOnly, ct));
    }

    [HttpPost("rules")]
    public async Task<IActionResult> CreateRule([FromBody] CreateBrandPolicyRuleCommand? request, CancellationToken ct)
    {
        if (BrandBrainLimits.PolicyRuleProblem(request) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await brand.CreatePolicyRuleAsync(workspace!.Id, request!, ct));
    }

    [HttpDelete("rules/{ruleId:guid}")]
    public async Task<IActionResult> DeleteRule(Guid ruleId, CancellationToken ct)
    {
        if (ruleId == Guid.Empty)
            return Failure(this, "A rule id is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await brand.DeletePolicyRuleAsync(workspace!.Id, ruleId, ct));
    }

    [HttpGet("facts")]
    public async Task<IActionResult> ListFacts([FromQuery] string? status = null, CancellationToken ct = default)
    {
        if (status is not null && !BrandFactStatuses.All.Contains(status))
            return Failure(this, $"Fact status must be one of: {string.Join(", ", BrandFactStatuses.All)}.", StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewBrandBrain, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await brand.ListFactsAsync(workspace!.Id, null, status, ct));
    }

    [HttpPost("facts")]
    public async Task<IActionResult> CreateFact([FromBody] CreateBrandFactCommand? request, CancellationToken ct)
    {
        if (BrandBrainLimits.FactProblem(request) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ProposeBrandFacts, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await brand.CreateFactAsync(workspace!.Id, request!, ct));
    }

    [HttpPut("facts/{factId:guid}/status")]
    public async Task<IActionResult> UpdateFactStatus(Guid factId, [FromBody] FactStatusRequest? request, CancellationToken ct)
    {
        if (factId == Guid.Empty)
            return Failure(this, "A fact id is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, _, actorUserId, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ApproveBrandFacts, ct);
        if (refusal is not null) return refusal;

        var command = new UpdateBrandFactStatusCommand(request?.Status ?? "", actorUserId);
        if (BrandBrainLimits.FactStatusProblem(command) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        return Answer(this, await brand.UpdateFactStatusAsync(workspace!.Id, factId, command, ct));
    }
}
