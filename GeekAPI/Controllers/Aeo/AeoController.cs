using System.Net;
using GeekAPI.Auth;
using GeekAPI.Services.Aeo;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Aeo;

/// <summary>
/// Public-facing AEO API (<c>/api/aeo/*</c>), restricted to authenticated operator/admin users
/// and scoped by <c>ownerUserId</c> from the caller's GeekOAuth JWT <c>sub</c> claim.
/// </summary>
[ApiController]
[Route("api/aeo")]
[Authorize(Policy = AeoAuthConstants.OperatorPolicy)]
public sealed class AeoController(
    IAeoRepository repo,
    AeoQuestionDiscoveryService discovery,
    AeoSiteAuditorService auditor,
    AeoSweepWorker sweepWorker) : ControllerBase
{
    public sealed record DiscoverQuestionsRequest(string? Description = null, int Count = 20);
    public sealed record StartSweepRequest(List<string>? Engines = null, int SampleCount = 3);
    public sealed record UpdateGapStatusRequest(string Status);

    // ----- Sites -----

    [HttpGet("sites")]
    public async Task<ActionResult<IReadOnlyList<AeoSite>>> ListSites(CancellationToken ct = default)
    {
        var ownerUserId = RequireOwnerUserId();
        var sites = await repo.ListSitesAsync(ownerUserId, ct);
        foreach (var site in sites)
            sweepWorker.TrackSiteForWeeklySchedule(site.Id, ownerUserId);
        return Ok(sites);
    }

    [HttpGet("sites/{id:guid}")]
    public async Task<ActionResult<AeoSite>> GetSite(Guid id, CancellationToken ct = default)
    {
        var ownerUserId = RequireOwnerUserId();
        var site = await repo.GetSiteAsync(id, ownerUserId, ct);
        if (site is null) return NotFound();
        sweepWorker.TrackSiteForWeeklySchedule(site.Id, ownerUserId);
        return Ok(site);
    }

    [HttpPost("sites")]
    public async Task<ActionResult<AeoSite>> CreateSite([FromBody] AeoSite? site, CancellationToken ct = default)
    {
        if (site is null || string.IsNullOrWhiteSpace(site.Domain) || string.IsNullOrWhiteSpace(site.BrandName))
            return BadRequest("Domain and brandName are required.");

        var ownerUserId = RequireOwnerUserId();
        site.OwnerUserId = ownerUserId;

        try
        {
            var created = await repo.CreateSiteAsync(site, ct);
            sweepWorker.TrackSiteForWeeklySchedule(created.Id, ownerUserId);
            return CreatedAtAction(nameof(GetSite), new { id = created.Id }, created);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            return Conflict(ex.Message);
        }
    }

    [HttpPut("sites/{id:guid}")]
    public async Task<ActionResult<AeoSite>> UpdateSite(Guid id, [FromBody] AeoSite? site, CancellationToken ct = default)
    {
        if (site is null || string.IsNullOrWhiteSpace(site.Domain) || string.IsNullOrWhiteSpace(site.BrandName))
            return BadRequest("Domain and brandName are required.");

        var ownerUserId = RequireOwnerUserId();
        site.Id = id;
        site.OwnerUserId = ownerUserId;

        var updated = await repo.UpdateSiteAsync(site, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpDelete("sites/{id:guid}")]
    public async Task<IActionResult> DeleteSite(Guid id, CancellationToken ct = default)
    {
        var ownerUserId = RequireOwnerUserId();
        return await repo.DeleteSiteAsync(id, ownerUserId, ct) ? NoContent() : NotFound();
    }

    // ----- Question Discovery & Prompts -----

    [HttpPost("sites/{id:guid}/discover-questions")]
    public async Task<ActionResult<IReadOnlyList<AeoPrompt>>> DiscoverQuestions(
        Guid id,
        [FromBody] DiscoverQuestionsRequest? request = null,
        CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        var prompts = await discovery.DiscoverQuestionsAsync(
            site,
            request?.Description,
            request?.Count ?? 20,
            ct);
        return Ok(prompts);
    }

    [HttpGet("sites/{id:guid}/prompts")]
    public async Task<ActionResult<IReadOnlyList<AeoPrompt>>> ListPrompts(
        Guid id,
        [FromQuery] bool activeOnly = false,
        CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return Ok(await repo.ListPromptsAsync(id, activeOnly, ct));
    }

    [HttpPost("sites/{id:guid}/prompts")]
    public async Task<ActionResult<AeoPrompt>> CreatePrompt(
        Guid id,
        [FromBody] AeoPrompt? prompt,
        CancellationToken ct = default)
    {
        if (prompt is null || string.IsNullOrWhiteSpace(prompt.PromptText))
            return BadRequest("PromptText is required.");

        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        prompt.SiteId = id;
        var created = await repo.CreatePromptAsync(prompt, ct);
        return Ok(created);
    }

    [HttpPut("sites/{id:guid}/prompts/{promptId:guid}")]
    public async Task<ActionResult<AeoPrompt>> UpdatePrompt(
        Guid id,
        Guid promptId,
        [FromBody] AeoPrompt? prompt,
        CancellationToken ct = default)
    {
        if (prompt is null || string.IsNullOrWhiteSpace(prompt.PromptText))
            return BadRequest("PromptText is required.");

        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        prompt.Id = promptId;
        prompt.SiteId = id;
        var updated = await repo.UpdatePromptAsync(prompt, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpDelete("sites/{id:guid}/prompts/{promptId:guid}")]
    public async Task<IActionResult> DeletePrompt(Guid id, Guid promptId, CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return await repo.DeletePromptAsync(promptId, id, ct) ? NoContent() : NotFound();
    }

    // ----- Sweeps, Runs & Score Summaries -----

    [HttpPost("sites/{id:guid}/sweeps")]
    public async Task<ActionResult<AeoSweepRun>> StartSweep(
        Guid id,
        [FromBody] StartSweepRequest? request = null,
        CancellationToken ct = default)
    {
        var ownerUserId = RequireOwnerUserId();
        var site = await repo.GetSiteAsync(id, ownerUserId, ct);
        if (site is null) return NotFound();

        var prompts = await repo.ListPromptsAsync(id, activeOnly: true, ct);
        var engines = request?.Engines is { Count: > 0 }
            ? request.Engines
            : ["openai", "gemini", "claude", "perplexity"];
        var sampleCount = Math.Clamp(request?.SampleCount ?? 3, 1, 10);

        var run = await repo.CreateSweepRunAsync(
            new AeoSweepRun
            {
                SiteId = id,
                TriggerType = "manual",
                Status = "queued",
                Engines = engines,
                SampleCount = sampleCount,
                TotalSamples = prompts.Count * engines.Count * sampleCount,
                StartedAt = DateTime.UtcNow
            },
            ct);

        sweepWorker.TrackSiteForWeeklySchedule(id, ownerUserId);
        await sweepWorker.EnqueueSweepAsync(run.Id, ownerUserId, ct);
        return Accepted(run);
    }

    [HttpGet("sites/{id:guid}/sweeps")]
    public async Task<ActionResult<IReadOnlyList<AeoSweepRun>>> ListSweeps(
        Guid id,
        [FromQuery] int limit = 20,
        CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return Ok(await repo.ListSweepRunsAsync(id, limit, ct));
    }

    [HttpGet("sites/{id:guid}/runs")]
    public async Task<ActionResult<IReadOnlyList<AeoSweepResult>>> ListRuns(
        Guid id,
        [FromQuery] Guid? runId = null,
        [FromQuery] string? conditionsHash = null,
        [FromQuery] int limit = 500,
        CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        if (runId.HasValue)
        {
            var run = await repo.GetSweepRunAsync(runId.Value, ct);
            if (run is null || run.SiteId != id) return NotFound();
            return Ok(await repo.ListSweepResultsByRunAsync(runId.Value, ct));
        }

        return Ok(await repo.ListSweepResultsBySiteAsync(id, conditionsHash, limit, ct));
    }

    [HttpGet("sites/{id:guid}/summary")]
    public async Task<ActionResult<IReadOnlyList<AeoScoreSummary>>> GetSummary(
        Guid id,
        [FromQuery] string? conditionsHash = null,
        CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return Ok(await repo.GetScoreSummariesAsync(id, conditionsHash, ct));
    }

    // ----- Technical Audit -----

    [HttpPost("sites/{id:guid}/audit")]
    public async Task<ActionResult<AeoAuditSnapshot>> RunAudit(Guid id, CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return Ok(await auditor.AuditSiteAsync(site, ct));
    }

    [HttpGet("sites/{id:guid}/audit")]
    public async Task<ActionResult<AeoAuditSnapshot>> GetLatestAudit(Guid id, CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        var snapshot = await repo.GetLatestAuditSnapshotAsync(id, ct);
        return snapshot is null ? NotFound() : Ok(snapshot);
    }

    // ----- Gap Actions -----

    [HttpGet("sites/{id:guid}/gaps")]
    public async Task<ActionResult<IReadOnlyList<AeoGapAction>>> ListGaps(
        Guid id,
        [FromQuery] string? status = null,
        CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return Ok(await repo.ListGapActionsAsync(id, status, ct));
    }

    [HttpPatch("sites/{id:guid}/gaps/{actionId:guid}")]
    public async Task<IActionResult> UpdateGapStatus(
        Guid id,
        Guid actionId,
        [FromBody] UpdateGapStatusRequest? request,
        CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Status))
            return BadRequest("Status is required.");

        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return await repo.UpdateGapActionStatusAsync(actionId, id, request.Status.Trim(), ct)
            ? NoContent()
            : NotFound();
    }

    // ----- Change Tags -----

    [HttpGet("sites/{id:guid}/changes")]
    public async Task<ActionResult<IReadOnlyList<AeoChangeTag>>> ListChanges(
        Guid id,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return Ok(await repo.ListChangeTagsAsync(id, limit, ct));
    }

    [HttpPost("sites/{id:guid}/changes")]
    public async Task<ActionResult<AeoChangeTag>> CreateChange(
        Guid id,
        [FromBody] AeoChangeTag? tag,
        CancellationToken ct = default)
    {
        if (tag is null || string.IsNullOrWhiteSpace(tag.Title))
            return BadRequest("Title is required.");

        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        tag.SiteId = id;
        return Ok(await repo.CreateChangeTagAsync(tag, ct));
    }

    [HttpDelete("sites/{id:guid}/changes/{tagId:guid}")]
    public async Task<IActionResult> DeleteChange(Guid id, Guid tagId, CancellationToken ct = default)
    {
        var site = await LoadOwnedSiteAsync(id, ct);
        if (site is null) return NotFound();

        return await repo.DeleteChangeTagAsync(tagId, id, ct) ? NoContent() : NotFound();
    }

    // ----- Helpers -----

    private string RequireOwnerUserId() =>
        AeoAuthConstants.GetOwnerUserId(User)
        ?? throw new UnauthorizedAccessException("Authenticated user subject claim is missing.");

    private Task<AeoSite?> LoadOwnedSiteAsync(Guid siteId, CancellationToken ct) =>
        repo.GetSiteAsync(siteId, RequireOwnerUserId(), ct);
}
