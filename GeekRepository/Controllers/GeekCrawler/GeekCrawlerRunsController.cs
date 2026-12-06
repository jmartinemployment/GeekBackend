using GeekRepository.Auth;
using GeekRepository.Data.Entities.GeekCrawler;
using GeekRepository.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekRepository.Controllers.GeekCrawler;

[ApiController]
[Route("repo/geek-crawler/runs")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public class GeekCrawlerRunsController : ControllerBase
{
    private readonly IMongoGeekCrawlerService _mongo;

    public GeekCrawlerRunsController(IMongoGeekCrawlerService mongo) => _mongo = mongo;

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<GeekCrawlerRun>> GetById(Guid id, CancellationToken ct)
    {
        var row = await _mongo.GetRunByIdAsync(id, ct);
        return row is null ? NotFound() : Ok(row);
    }

    [HttpGet("for-user")]
    public async Task<ActionResult<IReadOnlyList<GeekCrawlerRun>>> ListForUser(
        [FromQuery] string ownerUserId,
        [FromQuery] string? crawlType = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required");

        limit = Math.Clamp(limit, 1, 200);
        var rows = await _mongo.ListRunsByUserAsync(ownerUserId, crawlType, limit, ct);
        return Ok(rows);
    }

    [HttpGet("for-slot")]
    public async Task<ActionResult<GeekCrawlerRun>> GetForSlot(
        [FromQuery] string ownerUserId,
        [FromQuery] string crawlType,
        [FromQuery] string seedKey,
        [FromQuery] bool publishedOnly = false,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required");
        if (string.IsNullOrWhiteSpace(crawlType))
            return BadRequest("crawlType is required");
        if (string.IsNullOrWhiteSpace(seedKey))
            return BadRequest("seedKey is required");

        var row = await _mongo.GetRunForSlotAsync(ownerUserId, crawlType.Trim(), seedKey, publishedOnly, ct);
        return row is null ? NotFound() : Ok(row);
    }

    /// <summary>Runs in a slot that never committed — abandoned staging from a crawl that died.</summary>
    [HttpGet("uncommitted-for-slot")]
    public async Task<ActionResult<List<GeekCrawlerRun>>> ListUncommittedForSlot(
        [FromQuery] string ownerUserId,
        [FromQuery] string crawlType,
        [FromQuery] string seedKey,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required");
        if (string.IsNullOrWhiteSpace(crawlType))
            return BadRequest("crawlType is required");
        if (string.IsNullOrWhiteSpace(seedKey))
            return BadRequest("seedKey is required");

        return Ok(await _mongo.ListUncommittedRunsForSlotAsync(ownerUserId, crawlType.Trim(), seedKey, ct));
    }

    [HttpGet("latest")]
    public async Task<ActionResult<GeekCrawlerRun>> GetLatest(
        [FromQuery] string ownerUserId,
        [FromQuery] string crawlType,
        [FromQuery] string seedsJson,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required");
        if (string.IsNullOrWhiteSpace(crawlType))
            return BadRequest("crawlType is required");
        if (string.IsNullOrWhiteSpace(seedsJson))
            return BadRequest("seedsJson is required");

        var row = await _mongo.GetLatestRunAsync(ownerUserId, crawlType.Trim(), seedsJson, ct);
        return row is null ? NotFound() : Ok(row);
    }

    [HttpGet("containing-seed")]
    public async Task<ActionResult<GeekCrawlerRun>> GetLatestContainingSeed(
        [FromQuery] string ownerUserId,
        [FromQuery] string crawlType,
        [FromQuery] string seed,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required");
        if (string.IsNullOrWhiteSpace(crawlType))
            return BadRequest("crawlType is required");
        if (string.IsNullOrWhiteSpace(seed))
            return BadRequest("seed is required");

        var row = await _mongo.GetLatestRunContainingSeedAsync(ownerUserId, crawlType.Trim(), seed, ct);
        return row is null ? NotFound() : Ok(row);
    }

    [HttpGet("by-status/{status}")]
    public async Task<ActionResult<IReadOnlyList<GeekCrawlerRun>>> ListByStatus(
        string status,
        [FromQuery] int limit = 200,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(status))
            return BadRequest("status is required");

        limit = Math.Clamp(limit, 1, 200);
        var rows = await _mongo.ListRunsByStatusAsync(status, limit, ct);
        return Ok(rows);
    }

    [HttpPost]
    public async Task<ActionResult<GeekCrawlerRun>> Create(
        [FromBody] CreateGeekCrawlerRunCommand command,
        CancellationToken ct)
    {
        if (command is null
            || string.IsNullOrWhiteSpace(command.OwnerUserId)
            || string.IsNullOrWhiteSpace(command.CrawlType))
            return BadRequest("ownerUserId and crawlType are required");

        var row = RowFor(command);

        var created = await _mongo.CreateRunAsync(row, ct);
        return Ok(created);
    }

    /// <summary>
    /// The stored row for a create. GeekAPI validates a news run's fields before it sends them; here they are only
    /// copied, so a news run's <c>NewsBatchId</c> and <c>NewsSource</c> are set and every other crawl type's stay null.
    /// </summary>
    public static GeekCrawlerRun RowFor(CreateGeekCrawlerRunCommand command) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = command.OwnerUserId.Trim(),
        CrawlType = command.CrawlType.Trim(),
        Status = "pending",
        SeedUrlsJson = string.IsNullOrWhiteSpace(command.SeedUrlsJson) ? "[]" : command.SeedUrlsJson,
        SeedKey = string.IsNullOrWhiteSpace(command.SeedKey) ? null : command.SeedKey.Trim(),
        CreatedAtUtc = DateTimeOffset.UtcNow,
        NewsBatchId = string.IsNullOrWhiteSpace(command.NewsBatchId) ? null : command.NewsBatchId.Trim(),
        NewsSource = command.NewsSource,
    };

    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<GeekCrawlerRun>> Patch(
        Guid id,
        [FromBody] PatchGeekCrawlerRunCommand command,
        CancellationToken ct)
    {
        if (command.ClearContentReadyAt && command.ContentReadyAt is not null)
            return BadRequest("contentReadyAt and clearContentReadyAt cannot both be set");
        if (command.ContentReadyAt is not null
            && !string.Equals(command.Status, "complete", StringComparison.OrdinalIgnoreCase))
            return BadRequest("contentReadyAt requires status=complete");

        try
        {
            GeekCrawlerRun? row = null;
            await _mongo.UpdateRunAsync(id, r =>
            {
                if (!string.IsNullOrWhiteSpace(command.Status))
                    r.Status = command.Status.Trim();
                if (command.HostProgressJson is not null)
                    r.HostProgressJson = command.HostProgressJson;
                if (command.ErrorSummary is not null)
                    r.ErrorSummary = command.ErrorSummary;
                if (command.StartedAtUtc is not null)
                    r.StartedAtUtc = command.StartedAtUtc;
                if (command.CompletedAtUtc is not null)
                    r.CompletedAtUtc = command.CompletedAtUtc;
                if (command.ClearContentReadyAt
                    || (!string.IsNullOrWhiteSpace(command.Status)
                        && !command.Status.Equals("complete", StringComparison.OrdinalIgnoreCase)))
                    r.ContentReadyAt = null;
                else if (command.ContentReadyAt is not null)
                    r.ContentReadyAt = command.ContentReadyAt;
                if (command.CrawlReportJson is not null)
                    r.CrawlReportJson = command.CrawlReportJson;
                row = r;
            }, ct);
            return Ok(row);
        }
        catch (InvalidOperationException)
        {
            return NotFound();
        }
    }

    /// <summary>
    /// Atomic $set of Geek-Crawler-Rag's index status onto the run -- separate from
    /// <see cref="Patch"/> deliberately, since that endpoint's find-then-replace would race a
    /// concurrent crawl-progress write on the same document instead of merging with it.
    /// </summary>
    [HttpPatch("{id:guid}/rag-index-status")]
    public async Task<IActionResult> PatchRagIndexStatus(
        Guid id,
        [FromBody] PatchRagIndexStatusCommand command,
        CancellationToken ct)
    {
        var written = await _mongo.UpdateRagIndexStatusAsync(
            id,
            command.RagState,
            command.RagChunksUpserted,
            command.RagPagesEnglish,
            command.RagPagesSkippedUnusable,
            command.RagIndexedAtUtc,
            ct);

        // NoContent regardless was a success report for a write that matched nothing. The $set has
        // no upsert, so a run deleted between the caller's read and this patch silently discarded
        // the status; GeekAPI's client calls EnsureSuccessStatusCode, so a 404 here is what makes
        // that reach the sender instead of being invented as a 202.
        if (!written) return NotFound();
        return NoContent();
    }

    [HttpDelete("{id:guid}/crawl-data")]
    public async Task<IActionResult> ClearCrawlData(Guid id, CancellationToken ct)
    {
        var run = await _mongo.GetRunByIdAsync(id, ct);
        if (run is null)
            return NotFound();

        await _mongo.DeleteRunCrawlDataAsync(id, ct);
        return NoContent();
    }


    /// <summary>
    /// Runs that block every new crawl for this owner: a discard that did not complete
    /// (failed/cancelled still holding pages), or a superseded run left
    /// <c>awaiting_vector_purge</c>. Both mean Qdrant and the corpus may disagree.
    /// </summary>
    /// <remarks>
    /// The path still says "failed-holding-data" though the answer is broader. It is a wire
    /// contract between two independently deployed services: renaming it would open a window
    /// where GeekAPI calls a route GeekRepository does not yet serve, and this route feeds the
    /// gate that blocks crawling, so a 404 there stops all crawls. Rename it in a coordinated
    /// deploy, not as a tidy-up.
    /// </remarks>
    [HttpGet("failed-holding-data")]
    public async Task<ActionResult<List<GeekCrawlerRun>>> ListRunsBlockingCrawl(
        [FromQuery] string ownerUserId,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return BadRequest("ownerUserId is required");

        return Ok(await _mongo.ListRunsBlockingCrawlAsync(ownerUserId, ct));
    }

    /// <summary>Filesystem headroom on the Mongo host, for crawl capacity preflight.</summary>
    [HttpGet("storage-headroom")]
    public async Task<ActionResult<GeekCrawlerStorageHeadroom>> GetStorageHeadroom(CancellationToken ct = default)
    {
        var headroom = await _mongo.GetStorageHeadroomAsync(ct);
        return headroom is null ? NotFound() : Ok(headroom);
    }

    /// <summary>Delete a run outright: its links, its pages, then the run document.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteRun(Guid id, CancellationToken ct = default)
    {
        await _mongo.DeleteRunAsync(id, ct);
        return NoContent();
    }
    public record CreateGeekCrawlerRunCommand(
        string OwnerUserId,
        string CrawlType,
        string? SeedUrlsJson,
        string? SeedKey = null,
        string? NewsBatchId = null,
        GeekCrawlerNewsSource? NewsSource = null);

    public record PatchGeekCrawlerRunCommand(
        string? Status = null,
        string? HostProgressJson = null,
        string? ErrorSummary = null,
        DateTimeOffset? StartedAtUtc = null,
        DateTimeOffset? CompletedAtUtc = null,
        DateTimeOffset? ContentReadyAt = null,
        bool ClearContentReadyAt = false,
        string? CrawlReportJson = null);

    public record PatchRagIndexStatusCommand(
        string? RagState,
        int? RagChunksUpserted,
        int? RagPagesEnglish,
        int? RagPagesSkippedUnusable,
        DateTimeOffset? RagIndexedAtUtc);
}
