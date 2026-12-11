using GeekApplication.Models.GeekCrawler;
using GeekRepository.Auth;
using GeekRepository.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.GeekCrawler;

[ApiController]
[Route("repo/geek-crawler/diffs")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class GeekCrawlerDiffsController(IMongoGeekCrawlerService mongo) : ControllerBase
{
    public sealed record ComputeRunDiffRequest(Guid? PreviousRunId, Guid CurrentRunId);

    [HttpPost("compute")]
    public async Task<ActionResult<CrawlRunDiff>> Compute([FromBody] ComputeRunDiffRequest? request, CancellationToken ct)
    {
        if (request is null || request.CurrentRunId == Guid.Empty)
            return BadRequest("currentRunId is required");

        try
        {
            var diff = await mongo.ComputeAndSaveDiffAsync(request.PreviousRunId, request.CurrentRunId, ct);
            return Ok(diff);
        }
        catch (InvalidOperationException ex)
        {
            return NotFound(ex.Message);
        }
    }

    [HttpGet("by-run/{runId:guid}")]
    public async Task<ActionResult<CrawlRunDiff>> GetByRun(Guid runId, CancellationToken ct)
    {
        if (runId == Guid.Empty) return BadRequest("runId is required");
        var diff = await mongo.GetDiffByRunIdAsync(runId, ct);
        return diff is null ? NotFound() : Ok(diff);
    }

    [HttpGet("for-user")]
    public async Task<ActionResult<IReadOnlyList<CrawlRunDiff>>> ListForUser(
        [FromQuery] string ownerUserId,
        [FromQuery] string? crawlType = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required");

        var rows = await mongo.ListDiffsForUserAsync(ownerUserId.Trim(), crawlType, Math.Clamp(limit, 1, 200), ct);
        return Ok(rows);
    }
}
