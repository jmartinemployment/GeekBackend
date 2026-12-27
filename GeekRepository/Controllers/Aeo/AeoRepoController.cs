using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.Aeo;

/// <summary>
/// Internal HTTP endpoints for the isolated <c>geek_aeo</c> store, consumed by <c>GeekAPI</c>.
/// </summary>
[ApiController]
[Route("repo/aeo")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class AeoRepoController(IAeoRepository repo) : ControllerBase
{
    public sealed record FailStaleSweepsRequest(string ErrorMessage);
    public sealed record UpdateGapStatusRequest(string Status);

    // ----- Sites -----

    [HttpGet("sites")]
    public async Task<ActionResult<IReadOnlyList<AeoSite>>> ListSites(
        [FromQuery] string ownerUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required.");

        return Ok(await repo.ListSitesAsync(ownerUserId, ct));
    }

    [HttpGet("sites/{siteId:guid}")]
    public async Task<ActionResult<AeoSite>> GetSite(
        Guid siteId,
        [FromQuery] string ownerUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required.");

        var site = await repo.GetSiteAsync(siteId, ownerUserId, ct);
        return site is null ? NotFound() : Ok(site);
    }

    [HttpPost("sites")]
    public async Task<ActionResult<AeoSite>> CreateSite(
        [FromBody] AeoSite? site,
        CancellationToken ct = default)
    {
        if (site is null || string.IsNullOrWhiteSpace(site.OwnerUserId) || string.IsNullOrWhiteSpace(site.Domain))
            return BadRequest("A valid site with ownerUserId and domain is required.");

        var created = await repo.CreateSiteAsync(site, ct);
        return CreatedAtAction(nameof(GetSite), new { siteId = created.Id, ownerUserId = created.OwnerUserId }, created);
    }

    [HttpPut("sites/{siteId:guid}")]
    public async Task<ActionResult<AeoSite>> UpdateSite(
        Guid siteId,
        [FromBody] AeoSite? site,
        CancellationToken ct = default)
    {
        if (site is null || string.IsNullOrWhiteSpace(site.OwnerUserId))
            return BadRequest("A valid site with ownerUserId is required.");

        site.Id = siteId;
        var updated = await repo.UpdateSiteAsync(site, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpDelete("sites/{siteId:guid}")]
    public async Task<IActionResult> DeleteSite(
        Guid siteId,
        [FromQuery] string ownerUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required.");

        return await repo.DeleteSiteAsync(siteId, ownerUserId, ct) ? NoContent() : NotFound();
    }

    // ----- Prompts -----

    [HttpGet("sites/{siteId:guid}/prompts")]
    public async Task<ActionResult<IReadOnlyList<AeoPrompt>>> ListPrompts(
        Guid siteId,
        [FromQuery] bool activeOnly = false,
        CancellationToken ct = default) =>
        Ok(await repo.ListPromptsAsync(siteId, activeOnly, ct));

    [HttpGet("prompts/{promptId:guid}")]
    public async Task<ActionResult<AeoPrompt>> GetPrompt(Guid promptId, CancellationToken ct = default)
    {
        var prompt = await repo.GetPromptAsync(promptId, ct);
        return prompt is null ? NotFound() : Ok(prompt);
    }

    [HttpPost("prompts")]
    public async Task<ActionResult<AeoPrompt>> CreatePrompt(
        [FromBody] AeoPrompt? prompt,
        CancellationToken ct = default)
    {
        if (prompt is null || prompt.SiteId == Guid.Empty || string.IsNullOrWhiteSpace(prompt.PromptText))
            return BadRequest("A valid prompt with siteId and promptText is required.");

        var created = await repo.CreatePromptAsync(prompt, ct);
        return CreatedAtAction(nameof(GetPrompt), new { promptId = created.Id }, created);
    }

    [HttpPut("sites/{siteId:guid}/prompts/upsert")]
    public async Task<ActionResult<IReadOnlyList<AeoPrompt>>> UpsertPrompts(
        Guid siteId,
        [FromBody] IReadOnlyList<AeoPrompt>? prompts,
        CancellationToken ct = default)
    {
        if (prompts is null)
            return BadRequest("Prompts list is required.");

        return Ok(await repo.UpsertPromptsAsync(siteId, prompts, ct));
    }

    [HttpPut("sites/{siteId:guid}/prompts/{promptId:guid}")]
    public async Task<ActionResult<AeoPrompt>> UpdatePrompt(
        Guid siteId,
        Guid promptId,
        [FromBody] AeoPrompt? prompt,
        CancellationToken ct = default)
    {
        if (prompt is null)
            return BadRequest("Prompt is required.");

        prompt.Id = promptId;
        prompt.SiteId = siteId;
        var updated = await repo.UpdatePromptAsync(prompt, ct);
        return updated is null ? NotFound() : Ok(updated);
    }

    [HttpDelete("sites/{siteId:guid}/prompts/{promptId:guid}")]
    public async Task<IActionResult> DeletePrompt(
        Guid siteId,
        Guid promptId,
        CancellationToken ct = default) =>
        await repo.DeletePromptAsync(promptId, siteId, ct) ? NoContent() : NotFound();

    // ----- Sweep runs -----

    [HttpPost("sweeps")]
    public async Task<ActionResult<AeoSweepRun>> CreateSweepRun(
        [FromBody] AeoSweepRun? run,
        CancellationToken ct = default)
    {
        if (run is null || run.SiteId == Guid.Empty)
            return BadRequest("A valid sweep run with siteId is required.");

        var created = await repo.CreateSweepRunAsync(run, ct);
        return CreatedAtAction(nameof(GetSweepRun), new { runId = created.Id }, created);
    }

    [HttpGet("sweeps/{runId:guid}")]
    public async Task<ActionResult<AeoSweepRun>> GetSweepRun(Guid runId, CancellationToken ct = default)
    {
        var run = await repo.GetSweepRunAsync(runId, ct);
        return run is null ? NotFound() : Ok(run);
    }

    [HttpGet("sites/{siteId:guid}/sweeps")]
    public async Task<ActionResult<IReadOnlyList<AeoSweepRun>>> ListSweepRuns(
        Guid siteId,
        [FromQuery] int limit = 20,
        CancellationToken ct = default) =>
        Ok(await repo.ListSweepRunsAsync(siteId, limit, ct));

    [HttpPut("sweeps/{runId:guid}")]
    public async Task<IActionResult> UpdateSweepRun(
        Guid runId,
        [FromBody] AeoSweepRun? run,
        CancellationToken ct = default)
    {
        if (run is null)
            return BadRequest("Sweep run is required.");

        run.Id = runId;
        await repo.UpdateSweepRunAsync(run, ct);
        return NoContent();
    }

    [HttpPost("sweeps/fail-stale")]
    public async Task<ActionResult<int>> FailStaleRunningSweeps(
        [FromBody] FailStaleSweepsRequest? request,
        CancellationToken ct = default)
    {
        var message = string.IsNullOrWhiteSpace(request?.ErrorMessage)
            ? "Sweep interrupted by service restart."
            : request.ErrorMessage;

        return Ok(await repo.FailStaleRunningSweepsAsync(message, ct));
    }

    // ----- Sweep results & score summaries -----

    [HttpPost("sweep-results")]
    public async Task<ActionResult<AeoSweepResult>> InsertSweepResult(
        [FromBody] AeoSweepResult? result,
        CancellationToken ct = default)
    {
        if (result is null || result.SweepRunId == Guid.Empty || result.SiteId == Guid.Empty || result.PromptId == Guid.Empty)
            return BadRequest("A valid sweep result with sweepRunId, siteId, and promptId is required.");

        return Ok(await repo.InsertSweepResultAsync(result, ct));
    }

    [HttpGet("sweeps/{runId:guid}/results")]
    public async Task<ActionResult<IReadOnlyList<AeoSweepResult>>> ListSweepResultsByRun(
        Guid runId,
        CancellationToken ct = default) =>
        Ok(await repo.ListSweepResultsByRunAsync(runId, ct));

    [HttpGet("sites/{siteId:guid}/results")]
    public async Task<ActionResult<IReadOnlyList<AeoSweepResult>>> ListSweepResultsBySite(
        Guid siteId,
        [FromQuery] string? conditionsHash = null,
        [FromQuery] int limit = 500,
        CancellationToken ct = default) =>
        Ok(await repo.ListSweepResultsBySiteAsync(siteId, conditionsHash, limit, ct));

    [HttpGet("sites/{siteId:guid}/scores")]
    public async Task<ActionResult<IReadOnlyList<AeoScoreSummary>>> GetScoreSummaries(
        Guid siteId,
        [FromQuery] string? conditionsHash = null,
        CancellationToken ct = default) =>
        Ok(await repo.GetScoreSummariesAsync(siteId, conditionsHash, ct));

    // ----- Audit snapshots -----

    [HttpPost("audits")]
    public async Task<ActionResult<AeoAuditSnapshot>> InsertAuditSnapshot(
        [FromBody] AeoAuditSnapshot? snapshot,
        CancellationToken ct = default)
    {
        if (snapshot is null || snapshot.SiteId == Guid.Empty)
            return BadRequest("A valid audit snapshot with siteId is required.");

        return Ok(await repo.InsertAuditSnapshotAsync(snapshot, ct));
    }

    [HttpGet("sites/{siteId:guid}/audits/latest")]
    public async Task<ActionResult<AeoAuditSnapshot>> GetLatestAuditSnapshot(
        Guid siteId,
        CancellationToken ct = default)
    {
        var snapshot = await repo.GetLatestAuditSnapshotAsync(siteId, ct);
        return snapshot is null ? NotFound() : Ok(snapshot);
    }

    [HttpGet("sites/{siteId:guid}/audits")]
    public async Task<ActionResult<IReadOnlyList<AeoAuditSnapshot>>> ListAuditSnapshots(
        Guid siteId,
        [FromQuery] int limit = 20,
        CancellationToken ct = default) =>
        Ok(await repo.ListAuditSnapshotsAsync(siteId, limit, ct));

    // ----- Gap actions -----

    [HttpGet("sites/{siteId:guid}/gaps")]
    public async Task<ActionResult<IReadOnlyList<AeoGapAction>>> ListGapActions(
        Guid siteId,
        [FromQuery] string? status = null,
        CancellationToken ct = default) =>
        Ok(await repo.ListGapActionsAsync(siteId, status, ct));

    [HttpPost("gaps")]
    public async Task<ActionResult<AeoGapAction>> UpsertGapAction(
        [FromBody] AeoGapAction? action,
        CancellationToken ct = default)
    {
        if (action is null || action.SiteId == Guid.Empty || string.IsNullOrWhiteSpace(action.Title))
            return BadRequest("A valid gap action with siteId and title is required.");

        return Ok(await repo.UpsertGapActionAsync(action, ct));
    }

    [HttpPatch("sites/{siteId:guid}/gaps/{actionId:guid}/status")]
    public async Task<IActionResult> UpdateGapActionStatus(
        Guid siteId,
        Guid actionId,
        [FromBody] UpdateGapStatusRequest? request,
        CancellationToken ct = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Status))
            return BadRequest("Status is required.");

        return await repo.UpdateGapActionStatusAsync(actionId, siteId, request.Status, ct)
            ? NoContent()
            : NotFound();
    }

    // ----- Site change tags -----

    [HttpGet("sites/{siteId:guid}/change-tags")]
    public async Task<ActionResult<IReadOnlyList<AeoChangeTag>>> ListChangeTags(
        Guid siteId,
        [FromQuery] int limit = 50,
        CancellationToken ct = default) =>
        Ok(await repo.ListChangeTagsAsync(siteId, limit, ct));

    [HttpPost("change-tags")]
    public async Task<ActionResult<AeoChangeTag>> CreateChangeTag(
        [FromBody] AeoChangeTag? tag,
        CancellationToken ct = default)
    {
        if (tag is null || tag.SiteId == Guid.Empty || string.IsNullOrWhiteSpace(tag.Title))
            return BadRequest("A valid change tag with siteId and title is required.");

        return Ok(await repo.CreateChangeTagAsync(tag, ct));
    }

    [HttpDelete("sites/{siteId:guid}/change-tags/{tagId:guid}")]
    public async Task<IActionResult> DeleteChangeTag(
        Guid siteId,
        Guid tagId,
        CancellationToken ct = default) =>
        await repo.DeleteChangeTagAsync(tagId, siteId, ct) ? NoContent() : NotFound();
}
