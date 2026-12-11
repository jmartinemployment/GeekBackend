using System.Globalization;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Publishing.Listening;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.GeekCrawler;

/// <summary>
/// Ingest APIs for external crawlers (Crawlee on localhost).
/// Creates/patches runs and persists pages/links via GeekRepository → Mongo.
/// Does <b>not</b> wake the in-process .NET BFS worker.
/// </summary>
[ApiController]
[Route("api/geek-crawler/ingest")]
public class GeekCrawlerIngestController : ControllerBase
{
    /// <summary>
    /// Status used while an external crawler owns the run.
    /// Must not be <c>pending</c>/<c>running</c> so GeekCrawlerWorker / stall recovery ignore it.
    /// </summary>
    public const string ExternalStatus = GeekCrawlerRunStatuses.External;

    private const long MaxPageBatchBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Pages assumed for a slot that has never been crawled: the crawler's page cap for one site,
    /// <c>MAX_PAGES_PER_SITE</c> in Geek-Crawler-v2's <c>src/crawl/crawl-limits.ts</c>. A first crawl
    /// has nothing to measure, so its ceiling is the only honest estimate, and every crawl type has
    /// the same ceiling: Partner's (Jeff, 2026-09-30; and 2026-10-14, "Local, competitors,
    /// consultancy-competitors, and Partner's have identical settings").
    ///
    /// One number, not one per type. This kept competitors at 150 and local at 100 for two weeks
    /// after the crawler had given both Partner's 2,500, because it was a second copy of the
    /// crawler's budgets that nothing compared with the first.
    /// </summary>
    private const long FirstCrawlPageEstimate = 2_500;

    /// <summary>
    /// Links per page in the measured corpus: 9,850,985 links against 86,165 pages. Used only for a
    /// first crawl; a re-crawl counts the previous crawl's actual links.
    /// </summary>
    private const long DefaultLinksPerPage = 114;

    /// <summary>
    /// Fraction of free disk a single staging crawl may consume. Atomic publish holds the outgoing
    /// and incoming copies of a site at once, so the headroom check is what keeps "never purge before
    /// the replacement exists" from becoming "fill the disk and lose both".
    /// </summary>
    private const double MaxFreeSpaceFraction = 0.5;

    private readonly ICurrentUserContext _user;
    private readonly HttpGeekCrawlerRepository _repo;
    private readonly GeekCrawlerProgressNotifier _notifier;
    private readonly IGeekCrawlerRagClient _rag;
    private readonly GeekCrawlerRunOwnerCache _ownerCache;
    private readonly IGeekCrawlerRunDeadlines _deadlines;
    private readonly ILogger<GeekCrawlerIngestController> _logger;
    private readonly ListeningDigestWake? _listeningWake;
    private readonly IServiceScopeFactory? _scopeFactory;

    public GeekCrawlerIngestController(
        ICurrentUserContext user,
        HttpGeekCrawlerRepository repo,
        GeekCrawlerProgressNotifier notifier,
        IGeekCrawlerRagClient rag,
        GeekCrawlerRunOwnerCache ownerCache,
        IGeekCrawlerRunDeadlines deadlines,
        ILogger<GeekCrawlerIngestController> logger,
        ListeningDigestWake? listeningWake = null,
        IServiceScopeFactory? scopeFactory = null)
    {
        _user = user;
        _repo = repo;
        _notifier = notifier;
        _rag = rag;
        _ownerCache = ownerCache;
        _deadlines = deadlines;
        _logger = logger;
        _listeningWake = listeningWake;
        _scopeFactory = scopeFactory;
    }

    /// <summary>Create a crawl run owned by the authenticated user; mark status <c>external</c>.</summary>
    [HttpPost("runs")]
    public async Task<IActionResult> CreateRun(
        [FromBody] IngestCreateRunRequest request,
        CancellationToken ct)
    {
        if (!_user.IsAuthenticated) return Unauthorized();
        if (request is null || !CrawlTypes.IsValid(request.CrawlType))
            return BadRequest(CrawlTypes.ValidListMessage);

        var rawSeedCount = request.Seeds?.Count(s => !string.IsNullOrWhiteSpace(s)) ?? 0;
        if (GeekCrawlerNewsIngest.Refusal(
                request.CrawlType.Trim(),
                rawSeedCount,
                request.NewsBatchId,
                request.NewsSource) is { } newsRefusal)
        {
            return BadRequest(newsRefusal);
        }

        // One unusable URL does not spoil the list; refuse only when none can be crawled.
        var admission = GeekCrawlerSeedNormalizer.AdmitSeeds(request.Seeds);
        var seeds = admission.Accepted;
        if (seeds.Count == 0)
        {
            return BadRequest(new
            {
                error = "No usable seed URLs.",
                rejected = admission.Rejected,
            });
        }

        var ownerUserId = _user.UserId.ToString("D");
        var seedKey = GeekCrawlerSeedNormalizer.ComputeSeedKey(seeds);
        var seedsJson = GeekCrawlerSeedNormalizer.SerializeSeeds(seeds);

        var crawlType = request.CrawlType.Trim();

        try
        {
            // A news run is one verified article. A second create for its URL is refused before anything
            // else is read or reclaimed, so a run already holding the URL is never retired by this request:
            // the operator deletes it to crawl the article again. Scoped to news; any other type keeps its
            // slot rules below.
            string? newsBatchId = null;
            GeekCrawlerNewsSourceDto? newsSource = null;
            if (crawlType == CrawlTypes.News)
            {
                var existing = await _repo
                    .GetRunForSlotAsync(ownerUserId, crawlType, seedKey, publishedOnly: false, ct)
                    .ConfigureAwait(false);
                if (existing is not null)
                    return Conflict(GeekCrawlerNewsIngest.DuplicateProblem(seeds[0], existing.Id));

                (newsBatchId, newsSource) = GeekCrawlerNewsIngest.Fields(
                    request.NewsBatchId!,
                    request.NewsSource!);
            }

            // Atomic publish. A crawl writes into its own staging run; the run currently published
            // for this slot is never touched while that crawl is in flight.
            //
            // The previous shape purged vectors and called ClearRunCrawlDataAsync up front and
            // re-used the same run id, so a crawl that died at page 3 of 2,500 had already destroyed
            // the good corpus — the operator was left with neither the old data nor the new. There
            // was no rollback because there was nothing left to roll back to.
            //
            // Retiring the old run moves to the commit point (PatchRun -> complete), where flipping
            // one run document's status is a single-document write and therefore atomic. That one
            // write is the transaction: before it readers see the old corpus whole, after it they
            // see the new corpus whole, and no reader ever observes a partial crawl.
            //
            // FULL STOP gate, before any crawl starts anywhere.
            //
            // A run that ended in failure while still holding pages is a discard that did not
            // complete, which means Qdrant and the corpus may disagree. That is an unresolved
            // integrity break, not a tidy-up task, and it is not confined to one site: an index the
            // system cannot delete from is unhealthy for every crawl, so this gate is global to the
            // owner rather than per slot.
            //
            // The discard is RETRIED here rather than merely detected, so the moment Qdrant is
            // healthy again the next crawl clears the block by itself. It only halts if the delete
            // still will not succeed.
            if (!_rag.IsEnabled)
            {
                return StatusCode(
                    StatusCodes.Status503ServiceUnavailable,
                    "Geek-Crawler-Rag is disabled, so vectors cannot be deleted. No crawl was "
                    + "started.");
            }

            var unresolved = await _repo.ListRunsBlockingCrawlAsync(ownerUserId, ct)
                .ConfigureAwait(false);

            foreach (var stuck in unresolved)
            {
                var superseded = string.Equals(
                    stuck.Status,
                    GeekCrawlerRunStatuses.AwaitingVectorPurge,
                    StringComparison.OrdinalIgnoreCase);

                if (!await _rag.DeleteRunIndexAsync(stuck.Id, ct).ConfigureAwait(false))
                {
                    _logger.LogError(
                        "Crawling is stopped: vectors for {StuckStatus} run {StuckRunId} still "
                        + "cannot be deleted.",
                        stuck.Status,
                        stuck.Id);

                    return StatusCode(
                        StatusCodes.Status502BadGateway,
                        superseded
                            ? $"Crawling is stopped. Superseded run {stuck.Id:D} is still "
                              + "awaiting its vector purge, so its index may still be reachable. "
                              + "Resolve the Qdrant deletion before starting any crawl — retrying "
                              + "this request will clear the block once it succeeds."
                            : $"Crawling is stopped. Failed run {stuck.Id:D} is still holding "
                              + "pages because its vectors cannot be deleted from Qdrant. Resolve "
                              + "the Qdrant deletion before starting any crawl — retrying this "
                              + "request will clear the block once it succeeds.");
                }

                if (superseded)
                {
                    // Finish the retirement the commit could not. DeleteRunAsync removes the run
                    // document with its pages and links, which is exactly what the commit path
                    // would have done had the purge succeeded there.
                    //
                    // Clearing its data and leaving the document, as the discard branch does,
                    // would strand it: awaiting_vector_purge with no pages no longer matches this
                    // gate, so nothing would ever look at it again and it would sit in a
                    // non-terminal state forever. That is precisely the outcome an explicit
                    // awaiting_* state exists to avoid.
                    await _repo.DeleteRunAsync(stuck.Id, ct).ConfigureAwait(false);
                    _ownerCache.Forget(stuck.Id);
                    _logger.LogInformation(
                        "Purged and retired superseded run {StuckRunId}; crawl block cleared.",
                        stuck.Id);
                }
                else
                {
                    // A discard keeps its document on purpose, carrying its status and
                    // ErrorSummary — a few hundred bytes against the pages it held.
                    await _repo.ClearRunCrawlDataAsync(stuck.Id, ct).ConfigureAwait(false);
                    _logger.LogInformation(
                        "Cleared previously stuck discard for failed run {StuckRunId}.",
                        stuck.Id);
                }
            }

            // Reclaim abandoned staging from earlier crawls that died in this slot. They never
            // published, so nothing ever read them and nothing is lost.
            var abandoned = await _repo
                .ListUncommittedRunsForSlotAsync(ownerUserId, crawlType, seedKey, ct)
                .ConfigureAwait(false);

            var published = await _repo
                .GetRunForSlotAsync(ownerUserId, crawlType, seedKey, publishedOnly: true, ct)
                .ConfigureAwait(false);

            foreach (var stale in abandoned)
            {
                if (!await _rag.DeleteRunIndexAsync(stale.Id, ct).ConfigureAwait(false))
                {
                    return StatusCode(
                        StatusCodes.Status502BadGateway,
                        $"Vector purge failed for abandoned staging run {stale.Id:D} — no new crawl "
                        + "was started.");
                }

                await _repo.ClearRunCrawlDataAsync(stale.Id, ct).ConfigureAwait(false);
                await _repo.DeleteRunAsync(stale.Id, ct).ConfigureAwait(false);
                _ownerCache.Forget(stale.Id);
            }

            // Capacity preflight. Staging a second copy is what makes the publish atomic, and it is
            // also what can fill the disk: a 50,000-page site held twice is not a rounding error.
            // Refusing here costs the operator a message; discovering it at page 40,000 costs the
            // crawl AND leaves the host wedged for everything else sharing the volume.
            //
            // Measured against what the previous crawl of THIS site produced, because that is the
            // only honest predictor of what the next one will.
            var capacityError = await CheckCapacityAsync(published?.Id, ct).ConfigureAwait(false);
            if (capacityError is not null)
                return StatusCode(StatusCodes.Status507InsufficientStorage, capacityError);

            // Always a fresh run. The published run for this slot, if any, stays readable until the
            // new one commits.
            var run = await _repo.CreateRunAsync(
                new CreateGeekCrawlerRunCommand(
                    ownerUserId,
                    crawlType,
                    seedsJson,
                    seedKey,
                    newsBatchId,
                    newsSource),
                ct).ConfigureAwait(false);

            // Repo create always starts as pending — flip immediately so workers never claim it.
            run = await _repo.PatchRunAsync(
                run.Id,
                new PatchGeekCrawlerRunCommand(
                    Status: ExternalStatus,
                    StartedAtUtc: DateTimeOffset.UtcNow),
                ct).ConfigureAwait(false);

            var snapshot = GeekCrawlerService.ToSnapshot(run);
            _deadlines.Arm(run.Id, GeekCrawlerRecovery.PendingWakeGrace);
            await _notifier.PushAsync(snapshot, run.Id, ownerUserId, ct).ConfigureAwait(false);

            // Rejected seeds travel with the run so the crawler can report what it will not fetch,
            // rather than the operator inferring it from a page count that came up short.
            return Ok(new
            {
                run = snapshot,
                seedsAccepted = seeds.Count,
                rejected = admission.Rejected,
            });
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    [HttpPatch("runs/{runId:guid}")]
    public async Task<IActionResult> PatchRun(
        Guid runId,
        [FromBody] IngestPatchRunRequest request,
        CancellationToken ct)
    {
        _deadlines.Arm(runId, GeekCrawlerRecovery.PendingWakeGrace);
        if (!_user.IsAuthenticated) return Unauthorized();
        if (await DenyIfNotOwnedAsync(runId, ct).ConfigureAwait(false) is { } denied) return denied;
        if (request is null)
            return BadRequest("patch body is required");
        if (request.ClearContentReadyAt && request.ContentReadyAt is not null)
            return BadRequest("contentReadyAt and clearContentReadyAt cannot both be set");
        if (request.ContentReadyAt is not null
            && !string.Equals(request.Status, "complete", StringComparison.OrdinalIgnoreCase))
            return BadRequest("contentReadyAt requires status=complete");

        if (!string.IsNullOrWhiteSpace(request.Status)
            && !IsAllowedIngestStatus(request.Status))
        {
            return BadRequest(
                "status must be one of: external, complete, failed, cancelled.");
        }

        var committing = string.Equals(request.Status, "complete", StringComparison.OrdinalIgnoreCase);
        var aborting = string.Equals(request.Status, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(request.Status, "cancelled", StringComparison.OrdinalIgnoreCase);

        try
        {
            // A crawl that collected nothing may not publish. The in-process path has always
            // enforced this (GeekCrawlerService + DescribeZeroHtmlFailure); the external path never
            // did, and atomic publish made that gap dangerous: an empty run reaching "complete"
            // would retire the previously published corpus and replace it with nothing.
            //
            // Ingest already rejects pages carrying no extracted content, so a page count above
            // zero means at least one usable page was stored.
            if (committing)
            {
                var activity = await _repo.GetPageActivityAsync(runId, ct).ConfigureAwait(false);
                if (activity is null or { PageCount: 0 })
                {
                    const string reason =
                        "Crawl reported complete with no usable pages — every fetch failed, was "
                        + "disallowed by robots, or returned empty content. Nothing was published.";

                    await _repo.PatchRunAsync(
                        runId,
                        new PatchGeekCrawlerRunCommand(
                            Status: "failed",
                            ErrorSummary: string.IsNullOrWhiteSpace(request.ErrorSummary)
                                ? reason
                                : reason + " Crawler reported: " + request.ErrorSummary,
                            CompletedAtUtc: DateTimeOffset.UtcNow,
                            CrawlReportJson: BuildReportJson(request.Report, 0, GeekCrawlerRunOutcome.Discarded)),
                        ct).ConfigureAwait(false);

                    return Conflict(reason);
                }

                // The converse of the contentReadyAt check above, and it has to sit here rather than
                // with the other body validation: a zero-page run legitimately sends
                // `complete` + `clearContentReadyAt`, and the block above is what turns that into a
                // `failed` run and a 409 the crawler already handles. Refusing it earlier would
                // leave the run sitting `external` instead.
                //
                // What reaches this line has pages stored. Such a run cannot claim completion while
                // denying it is content-ready: a `complete` run with no ContentReadyAt is invisible
                // to the Library forever, because mongo.find_smallest_content_ready_run filters on
                // that field. It looks finished, is never indexed, and is never reported as
                // unindexed -- the defect surfaces much later as "its crawl extracted no content".
                if (request.ContentReadyAt is null || request.ClearContentReadyAt)
                {
                    return BadRequest(
                        "status=complete requires contentReadyAt once pages are stored. A complete "
                        + "run with no contentReadyAt is never indexed and never reported as "
                        + "unindexed. Send status=failed with an errorSummary instead if the crawl "
                        + "produced nothing usable.");
                }
            }

            // Identify what this slot publishes today BEFORE committing, so the outgoing run is known
            // even though the commit itself is what makes the new one visible.
            GeekCrawlerRunDto? outgoing = null;
            // Set when the superseded run could not be purged. Reported on the response so the
            // caller learns the cleanup is outstanding without this run being called a failure.
            Guid? supersededAwaitingPurge = null;
            if (committing)
            {
                var staging = await _repo.GetRunAsync(runId, ct).ConfigureAwait(false);
                if (staging?.SeedKey is { Length: > 0 } seedKey)
                {
                    outgoing = await _repo.GetRunForSlotAsync(
                        staging.OwnerUserId, staging.CrawlType, seedKey, publishedOnly: true, ct)
                        .ConfigureAwait(false);

                    if (outgoing is not null && outgoing.Id == runId)
                        outgoing = null;
                }
            }

            // The commit. Flipping one run document's status is a single-document write, so it is
            // atomic without any distributed protocol: readers resolving this slot see the old run
            // whole before it and the new run whole after it, and never a crawl in progress.
            // Reporting phase. What the crawl COLLECTED is measured here, before any discard, and
            // stays true regardless of what happens to the data afterwards.
            //
            // What is RETAINED cannot be known yet on an abort: the discard has not run, and it can
            // fail (vectors unpurgeable, so pages are kept). So a committing run reports now — it
            // retains everything it collected — and an aborting run reports after the discard, when
            // the answer exists.
            var pagesCollected = committing || aborting
                ? (await _repo.GetPageActivityAsync(runId, ct).ConfigureAwait(false))?.PageCount ?? 0
                : 0;

            var reportJson = committing
                ? BuildReportJson(request.Report, pagesCollected, GeekCrawlerRunOutcome.Published)
                : null;

            var run = await _repo.PatchRunAsync(
                runId,
                new PatchGeekCrawlerRunCommand(
                    Status: request.Status,
                    ErrorSummary: request.ErrorSummary,
                    HostProgressJson: request.HostProgressJson,
                    StartedAtUtc: request.StartedAtUtc,
                    CompletedAtUtc: request.CompletedAtUtc,
                    ContentReadyAt: request.ContentReadyAt,
                    ClearContentReadyAt: request.ClearContentReadyAt,
                    CrawlReportJson: reportJson),
                ct).ConfigureAwait(false);

            // Compute and persist cross-run block-hash diff in MongoDB (crawl_run_diffs) BEFORE
            // retiring the superseded run so both runs' typed blocks are still readable.
            CrawlRunDiff? computedDiff = null;
            if (committing)
            {
                try
                {
                    computedDiff = await _repo.ComputeRunDiffAsync(outgoing?.Id, run.Id, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Cross-run diff computation failed for completed run {RunId}; continuing commit.", run.Id);
                }
            }

            // Retire the superseded run only after the new one is published, and only if it still
            // is not the published one. Failing here costs disk, never correctness: two complete runs
            // in a slot resolve to the newer by CreatedAtUtc, which is the one just committed.
            if (outgoing is not null)
            {
                // The purge of the OUTGOING run is not this run's business to fail for.
                //
                // Refusing to go quiet about orphaned vectors is right, and the reason is
                // stronger than "costs disk": every retrieval is filtered to exactly one runId,
                // and /v1/index/hosts resolves a host to a runId by scanning Qdrant on host
                // alone, so a superseded run's surviving points can be selected as a host's
                // grounding evidence and cited. Crawling must stay blocked until they are gone.
                //
                // But reporting THIS run failed to express that was borrowing one run's failure
                // to describe another. This run published; the PATCH above already recorded it
                // complete. The 502 then made the crawler mark it failed locally and write a
                // post-mortem for a run that had succeeded — eleven of them on 24–25 September
                // 2026, each holding a fully indexed corpus, and the operator could not tell "this
                // crawl is bad" from "an unrelated cleanup is pending".
                //
                // So the condition is recorded against the run it is actually about, in an
                // explicit awaiting_* state, and enforcement moves to the global gate at the top
                // of StartCrawl — which already retries the purge, so the next crawl attempt
                // clears the block by itself the moment Qdrant is healthy. Nothing is swallowed:
                // the state is durable, operator-visible, and blocks every crawl for this owner.
                var purged = _rag.IsEnabled
                    && await _rag.DeleteRunIndexAsync(outgoing.Id, ct).ConfigureAwait(false);

                if (purged)
                {
                    await _repo.DeleteRunAsync(outgoing.Id, ct).ConfigureAwait(false);
                    _ownerCache.Forget(outgoing.Id);
                }
                else
                {
                    var why = _rag.IsEnabled
                        ? "its vectors could not be purged from Qdrant"
                        : "Geek-Crawler-Rag is disabled, so its vectors could not be purged";

                    _logger.LogError(
                        "Vector purge failed for superseded run {OutgoingRunId} after {RunId} "
                        + "published. {OutgoingRunId} is now {AwaitingStatus}; crawling is blocked "
                        + "for this owner until the purge succeeds. {RunId} remains published.",
                        outgoing.Id,
                        runId,
                        outgoing.Id,
                        GeekCrawlerRunStatuses.AwaitingVectorPurge,
                        runId);

                    await _repo.PatchRunAsync(
                        outgoing.Id,
                        new PatchGeekCrawlerRunCommand(
                            Status: GeekCrawlerRunStatuses.AwaitingVectorPurge,
                            ErrorSummary:
                                $"Superseded by run {runId:D}, but {why}. Its pages and vectors "
                                + "are retained and crawling is blocked for this owner until the "
                                + "purge succeeds; starting any crawl retries it.",
                            CompletedAtUtc: DateTimeOffset.UtcNow,
                            ClearContentReadyAt: true),
                        ct).ConfigureAwait(false);

                    supersededAwaitingPurge = outgoing.Id;
                }
            }

            // Abort. A crawl that failed or was cancelled never published, so the pages it managed to
            // collect are a prefix nothing has read and nothing may read. Discarding them now is what
            // makes the result binary: the operator ends with the previously published corpus intact
            // and no partial second copy, rather than dead pages waiting for the next crawl to sweep.
            //
            // The run document survives on purpose, carrying its status and ErrorSummary. It stays
            // uncommitted, so it is invisible to every reader, and it costs a few hundred bytes
            // against the hundreds of MB its pages would have.
            if (aborting)
            {
                if (!_rag.IsEnabled)
                {
                    return StatusCode(
                        StatusCodes.Status503ServiceUnavailable,
                        $"Run {runId:D} is marked {run.Status}, but Geek-Crawler-Rag is disabled so "
                        + "its pages could not be discarded. Crawling is stopped until that is "
                        + "resolved.");
                }

                if (!await _rag.DeleteRunIndexAsync(run.Id, ct).ConfigureAwait(false))
                {
                    // Full stop. The previous shape logged a warning and returned 200, which made
                    // the guard advisory: the one moment index/corpus consistency actually needed
                    // enforcing was the moment the code declined to enforce it. Clearing pages whose
                    // vectors survive orphans the index; leaving them reports an abort that did not
                    // happen. Neither is something to return success for.
                    _logger.LogError(
                        "Vector purge failed for aborted run {RunId}; its pages were not discarded. "
                        + "Crawling is stopped until Qdrant deletion succeeds.",
                        run.Id);

                    return StatusCode(
                        StatusCodes.Status502BadGateway,
                        $"Run {runId:D} is marked {run.Status}, but its vectors could not be purged "
                        + "so its pages were not discarded. Crawling is stopped until Qdrant "
                        + "deletion succeeds for that run.");
                }

                await _repo.ClearRunCrawlDataAsync(run.Id, ct).ConfigureAwait(false);

                // Written only once the discard has happened, so Discarded is a fact rather than an
                // intention.
                run = await _repo.PatchRunAsync(
                    run.Id,
                    new PatchGeekCrawlerRunCommand(
                        CrawlReportJson: BuildReportJson(
                            request.Report,
                            pagesCollected,
                            GeekCrawlerRunOutcome.Discarded)),
                    ct).ConfigureAwait(false);
            }

            var snapshot = GeekCrawlerService.ToSnapshot(run);
            await _notifier.PushAsync(snapshot, run.Id, run.OwnerUserId, ct).ConfigureAwait(false);
            if (computedDiff is { HasMaterialChanges: true })
            {
                try
                {
                    await _notifier.PushDiffComputedAsync(computedDiff, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Failed to push CrawlDiffComputed over SignalR for run {RunId}.", run.Id);
                }

                // Event-driven wake for Trend & Social Listening Analyst on material competitor crawl diffs (zero polling).
                if (string.Equals(computedDiff.CrawlType, CrawlTypes.Competitors, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(computedDiff.SeedUrl)
                    && _listeningWake is not null
                    && _scopeFactory is not null)
                {
                    var seedUrl = computedDiff.SeedUrl;
                    var wake = _listeningWake;
                    var scopes = _scopeFactory;
                    var log = _logger;
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var scope = scopes.CreateScope();
                            var monitorStore = scope.ServiceProvider.GetService<IBrandMonitorStore>();
                            if (monitorStore is null) return;
                            var matches = await monitorStore.FindActiveBySeedUrlAsync(seedUrl, BrandMonitorKinds.Competitor, CancellationToken.None).ConfigureAwait(false);
                            if (!matches.IsSuccess) return;
                            foreach (var workspaceId in matches.Value!.Select(m => m.WorkspaceId).Distinct())
                                wake.Enqueue(workspaceId, ListeningTriggerKinds.CrawlDiff);
                        }
                        catch (Exception ex)
                        {
                            log.LogWarning(ex, "Could not wake ListeningDigestWake after competitor crawl diff for {SeedUrl}.", seedUrl);
                        }
                    }, CancellationToken.None);
                }
            }
            if (supersededAwaitingPurge is not null)
            {
                // 200, because this run published and saying otherwise is the defect being fixed.
                // The outstanding condition travels as data on a successful response rather than
                // as an error about the wrong run, and the gate — not this status code — is what
                // enforces it.
                return Ok(new
                {
                    snapshot.RunId,
                    snapshot.CrawlType,
                    snapshot.Status,
                    snapshot.SeedUrls,
                    supersededRunAwaitingVectorPurge = supersededAwaitingPurge,
                    warning =
                        $"Published. The superseded run {supersededAwaitingPurge:D} could not have "
                        + "its vectors purged and is now awaiting_vector_purge; crawling is blocked "
                        + "for this owner until that succeeds. Starting a crawl retries it.",
                });
            }
            if (string.Equals(run.Status, "complete", StringComparison.OrdinalIgnoreCase)
                && _rag.IsEnabled)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // EnqueueIndexAsync fails closed: it returns null rather than throwing, so
                        // the catch below cannot see a failed enqueue and this null check is the
                        // only place the ingest path learns the run was never queued. Ignoring it
                        // is what let eleven crawls complete on 2026-09-24 with nothing indexed,
                        // no trace against any run, and a 502 on an unrelated endpoint as the
                        // first visible symptom hours later.
                        var status = await _rag.EnqueueIndexAsync(run.Id, CancellationToken.None).ConfigureAwait(false);
                        if (status is null)
                        {
                            _logger.LogWarning(
                                "Geek-Crawler-Rag index enqueue did not take for {RunId}; "
                                + "the run is crawled and content-ready but unindexed",
                                run.Id);
                        }
                    }
                    catch (Exception ex)
                    {
                        // Fire-and-forget; crawl ingest must not fail on RAG trigger.
                        _logger.LogWarning(
                            ex, "Geek-Crawler-Rag index trigger threw for {RunId}", run.Id);
                    }
                }, CancellationToken.None);
            }

            return Ok(snapshot);
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    /// <summary>
    /// Delete a run outright. Vectors are purged from Geek-Crawler-Rag first, then links, pages and
    /// the run document from Mongo: a retained vector whose source page is gone would return
    /// chunks that can never be verified, so an unproven purge aborts the whole operation.
    /// </summary>
    [HttpDelete("runs/{runId:guid}")]
    public async Task<IActionResult> DeleteRun(Guid runId, CancellationToken ct)
    {
        if (!_user.IsAuthenticated) return Unauthorized();
        if (await DenyIfNotOwnedAsync(runId, ct).ConfigureAwait(false) is { } denied) return denied;

        if (!_rag.IsEnabled)
        {
            return StatusCode(
                StatusCodes.Status503ServiceUnavailable,
                "Geek-Crawler-Rag is disabled — vectors cannot be purged, so nothing was deleted.");
        }

        var purged = await _rag.DeleteRunIndexAsync(runId, ct).ConfigureAwait(false);
        if (!purged)
        {
            return StatusCode(
                StatusCodes.Status502BadGateway,
                "Vector purge failed — nothing was deleted.");
        }

        try
        {
            // Delete the run outright — links, pages, then the run document. ClearRunCrawlDataAsync
            // emptied the run but left its document standing, so a deleted run kept appearing in
            // /crawls and kept answering /crawls/{runId}/rag-index with the page and chunk counts
            // of a corpus that no longer existed. The indexed-runs report read those numbers and
            // advertised runs with nothing behind them.
            await _repo.DeleteRunAsync(runId, ct).ConfigureAwait(false);
            _ownerCache.Forget(runId);
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }

        return Ok(new { runId, vectorsPurged = true, crawlDataDeleted = true, runDeleted = true });
    }

    [HttpPost("runs/{runId:guid}/pages/batch")]
    [RequestSizeLimit(MaxPageBatchBytes)]
    public async Task<IActionResult> CreatePagesBatch(
        Guid runId,
        [FromBody] IngestPagesBatchRequest request,
        CancellationToken ct)
    {
        _deadlines.Arm(runId, GeekCrawlerRecovery.StalledRunningGrace);
        if (!_user.IsAuthenticated) return Unauthorized();
        if (await DenyIfNotOwnedAsync(runId, ct).ConfigureAwait(false) is { } denied) return denied;
        if (request?.Pages is null || request.Pages.Count == 0)
            return BadRequest("pages are required");
        if (request.Pages.Count > GeekCrawlerIngestLimits.MaxPagesPerBatch)
            return BadRequest(
                $"at most {GeekCrawlerIngestLimits.MaxPagesPerBatch} pages per batch");

        var robotsDisallowedCount = request.Pages.Count(p => !p.RobotsAllowed);
        var failureReasonCount = request.Pages.Count(p =>
            p.RobotsAllowed && !string.IsNullOrWhiteSpace(p.FailureReason));
        var blankContentCount = request.Pages.Count(p =>
            p.RobotsAllowed
            && string.IsNullOrWhiteSpace(p.FailureReason)
            && !HasExtractedContent(p));

        // Fail closed on the external route. This previously accepted `Html` or a legacy body, and
        // because the crawler still sends raw html, a page whose extract produced nothing
        // validated, persisted, and was reported saved — then the RAG Library deleted it for
        // having no body. 5,274 pages were lost that way on 2026-09-18 without one error.
        // A page that claims content must carry it; anything else is a fault at this boundary,
        // not a silent success. Pages that failed to fetch or are robots-excluded are exempt:
        // they legitimately have no body and are counted, not persisted.
        var missingContent = request.Pages
            .Where(p => p.RobotsAllowed
                && string.IsNullOrWhiteSpace(p.FailureReason)
                && !HasExtractedContent(p))
            .Select(p => p.Url ?? "(no url)")
            .ToList();
        if (missingContent.Count > 0)
        {
            _logger.LogError(
                "Ingest rejected {Count} page(s) for run {RunId} with no extracted content: {Urls}",
                missingContent.Count,
                runId,
                string.Join(", ", missingContent.Take(5)));
            return BadRequest(
                $"pages carry no extracted content (contentHtml + blocks required): "
                + string.Join(", ", missingContent.Take(5)));
        }

        var acceptedPages = request.Pages.Where(p =>
            p.RobotsAllowed && string.IsNullOrWhiteSpace(p.FailureReason))
            .ToList();
        var rejectedCount = request.Pages.Count - acceptedPages.Count;

        var items = acceptedPages.Select(p => new CreateGeekCrawlerPageItemCommand(
            p.Origin ?? "",
            p.Url ?? "",
            p.FinalUrl,
            p.StatusCode,
            p.RobotsAllowed,
            p.Html,
            p.FailureReason,
            p.Title,
            p.Excerpt,
            p.ContentHtml,
            p.Blocks)).ToList();

        try
        {
            var result = items.Count == 0
                ? new GeekCrawlerPageBatchResult(0, [])
                : await _repo.CreatePagesBatchAsync(
                    new CreateGeekCrawlerPageBatchCommand(runId, items),
                    ct).ConfigureAwait(false);

            // Rejections are reported, not just counted. They used to exist only in the HTTP
            // response to the crawler, so unless the crawler surfaced them they vanished — pages
            // silently dropped while the run went on to complete with a smaller corpus and no
            // record of why. That is the "page skipped" middle state that hid a total extraction
            // outage behind thirteen drafts of filler.
            if (rejectedCount > 0)
            {
                _logger.LogWarning(
                    "Crawl run {RunId} rejected {RejectedCount} of {BatchCount} pages "
                    + "(robotsDisallowed={RobotsDisallowed}, failureReason={FailureReason}, "
                    + "blankContent={BlankContent}).",
                    runId,
                    rejectedCount,
                    request.Pages.Count,
                    robotsDisallowedCount,
                    failureReasonCount,
                    blankContentCount);
            }

            // Lightweight progress ping (no HTML) so operator UI can refresh URL counts.
            var run = await _repo.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is not null)
            {
                await _notifier.PushAsync(
                    new
                    {
                        runId = run.Id,
                        status = run.Status,
                        crawlType = run.CrawlType,
                        eventType = "pages_batch",
                        pagesInBatch = result.Count,
                        // Carried live so a crawl shedding most of its pages is visible while it
                        // runs, not discovered afterwards from a page count that looks low.
                        rejectedInBatch = rejectedCount,
                        rejectedReasonCounts = new
                        {
                            robotsDisallowed = robotsDisallowedCount,
                            failureReason = failureReasonCount,
                            blankContent = blankContentCount,
                        },
                    },
                    run.Id,
                    run.OwnerUserId,
                    ct).ConfigureAwait(false);
            }

            return Ok(new
            {
                result.Count,
                result.Pages,
                rejectedCount,
                rejectedReasonCounts = new
                {
                    robotsDisallowed = robotsDisallowedCount,
                    failureReason = failureReasonCount,
                    blankContent = blankContentCount,
                },
            });
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    [HttpPost("runs/{runId:guid}/links/batch")]
    public async Task<IActionResult> CreateLinksBatch(
        Guid runId,
        [FromBody] IngestLinksBatchRequest request,
        CancellationToken ct)
    {
        _deadlines.Arm(runId, GeekCrawlerRecovery.StalledRunningGrace);
        if (!_user.IsAuthenticated) return Unauthorized();
        if (await DenyIfNotOwnedAsync(runId, ct).ConfigureAwait(false) is { } denied) return denied;
        if (request?.Links is null || request.Links.Count == 0)
            return BadRequest("links are required");
        if (request.Links.Count > GeekCrawlerIngestLimits.MaxLinksPerBatch)
            return BadRequest(
                $"at most {GeekCrawlerIngestLimits.MaxLinksPerBatch} links per batch");

        var items = request.Links.Select(l => new CreateGeekCrawlerLinkItemCommand(
            l.PageId,
            l.FromUrl ?? "",
            l.LinkUrl ?? "",
            l.IsSameOrigin)).ToList();

        try
        {
            await _repo.CreateLinksBatchAsync(
                new CreateGeekCrawlerLinkBatchCommand(runId, items),
                ct).ConfigureAwait(false);
            return Ok(new { count = items.Count });
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    /// <summary>What an ownership check concluded. Unavailable is not "no".</summary>
    private enum RunOwnership
    {
        /// <summary>The caller owns this run.</summary>
        Owned,

        /// <summary>The run does not exist, or belongs to someone else. A 404.</summary>
        Denied,

        /// <summary>
        /// The question could not be answered — GeekRepository was unreachable. A 502, because
        /// reporting it as Denied would tell the crawler its run had vanished.
        /// </summary>
        Unavailable,
    }

    /// <summary>
    /// Whether the caller owns this run, answered from cache where possible.
    /// </summary>
    /// <remarks>
    /// This used to be a bool and a bare <c>_repo.GetRunAsync</c> on every ingest request. Two
    /// things were wrong with that, and both cost real crawls.
    ///
    /// <para>
    /// It asked GeekRepository over HTTP every time, hundreds of times per crawl, to re-answer a
    /// question whose answer never changes. <see cref="GeekCrawlerRunOwnerCache"/> now answers
    /// repeat calls, so the lookup mostly stops happening — which is what §3a means by fixing the
    /// root cause rather than retrying it.
    /// </para>
    ///
    /// <para>
    /// And a transport failure came back as an exception that nothing caught, because the call sits
    /// before each handler's try/catch. On 2026-09-28 at 16:04:59 that produced a bare 500 with an
    /// empty body in 22ms, and the crawler discarded 752 pages and 69,968 links. The failure is now
    /// a returned value, so every call site answers it deliberately instead of depending on where
    /// the try block happens to start.
    /// </para>
    /// </remarks>
    private async Task<RunOwnership> ResolveOwnershipAsync(Guid runId, CancellationToken ct)
    {
        var caller = _user.UserId.ToString("D");

        var cached = _ownerCache.TryGet(runId);
        if (cached is not null)
        {
            return string.Equals(cached, caller, StringComparison.Ordinal)
                ? RunOwnership.Owned
                : RunOwnership.Denied;
        }

        GeekCrawlerRunDto? run;
        try
        {
            run = await _repo.GetRunAsync(runId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No retry: §3a. Report it as what it is -- the ownership question was not answered --
            // and let the caller return a 502 that names the cause.
            _logger.LogError(
                ex,
                "Ownership lookup for run {RunId} could not reach GeekRepository",
                runId);
            return RunOwnership.Unavailable;
        }

        if (run is null) return RunOwnership.Denied;

        // Only a resolved owner is cached, never an absent run.
        _ownerCache.Set(runId, run.OwnerUserId ?? "");

        return string.Equals(run.OwnerUserId, caller, StringComparison.Ordinal)
            ? RunOwnership.Owned
            : RunOwnership.Denied;
    }

    /// <summary>
    /// The ownership gate every ingest route opens with. Returns null when the caller may proceed,
    /// or the response to return when it may not.
    /// </summary>
    private async Task<IActionResult?> DenyIfNotOwnedAsync(Guid runId, CancellationToken ct)
    {
        switch (await ResolveOwnershipAsync(runId, ct).ConfigureAwait(false))
        {
            case RunOwnership.Owned:
                return null;
            case RunOwnership.Unavailable:
                return StatusCode(
                    StatusCodes.Status502BadGateway,
                    $"Could not verify ownership of run {runId:D}: GeekRepository was unreachable. "
                    + "Nothing was written. Retry the request.");
            default:
                // GeekAPI's own answer, in its own shape. A bare NotFound() carried no body, and the
                // crawler cannot tell an empty 404 from the one Railway's edge returns while the
                // service redeploys. Since 2026-10-24 the crawler sends a delete that failed in
                // transit once more and reads GeekAPI's own 404 as the run being gone, so the body
                // has to show it is GeekAPI speaking (the crawler's answeredByGeekApi).
                return Problem(
                    title: "Run not found",
                    detail: $"Run {runId:D} does not exist or is not yours.",
                    statusCode: StatusCodes.Status404NotFound);
        }
    }

    private static bool IsAllowedIngestStatus(string status) =>
        status.Equals(ExternalStatus, StringComparison.OrdinalIgnoreCase)
        || status.Equals("complete", StringComparison.OrdinalIgnoreCase)
        || status.Equals("failed", StringComparison.OrdinalIgnoreCase)
        || status.Equals("cancelled", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Assembles the run's completion report.
    ///
    /// The per-page taxonomy is the CRAWLER's — it is the only component that saw each fetch, and it
    /// already classifies every rejection (robots, locale, challenge, request failed, extract empty)
    /// with sanitized sample URLs. Until now it wrote that to local disk and never sent it, so
    /// GeekAPI re-derived a cruder three-bucket count from whatever arrived in a batch and threw
    /// that away too.
    ///
    /// Stored counts come from the store, because they are the ones that must be true: a crawler
    /// claiming 2,000 pages does not make 2,000 pages exist.
    /// </summary>
    private static string BuildReportJson(
        GeekCrawlerRunReport? crawlerReport,
        int pagesCollected,
        GeekCrawlerRunOutcome outcome)
    {
        var report = (crawlerReport ?? new GeekCrawlerRunReport()) with
        {
            PagesCollected = pagesCollected,
            Outcome = outcome,
        };

        return report.ToJson();
    }

    /// <summary>
    /// A finished crawl's report: stored, excluded by policy, failed by cause, with sample URLs.
    /// Absent until the crawl reaches a terminal state.
    /// </summary>
    [HttpGet("runs/{runId:guid}/report")]
    public async Task<IActionResult> GetRunReport(Guid runId, CancellationToken ct)
    {
        if (!_user.IsAuthenticated) return Unauthorized();
        if (await DenyIfNotOwnedAsync(runId, ct).ConfigureAwait(false) is { } denied) return denied;

        try
        {
            var run = await _repo.GetRunAsync(runId, ct).ConfigureAwait(false);
            if (run is null) return NotFound();

            var report = GeekCrawlerRunReport.FromJson(run.CrawlReportJson);
            if (report is null)
            {
                return NotFound(
                    $"Crawl {runId:D} has no report — status is '{run.Status}'. A report is written "
                    + "when a crawl completes or aborts.");
            }

            return Ok(new
            {
                runId,
                status = run.Status,
                errorSummary = run.ErrorSummary,
                report.PagesCollected,
                report.Outcome,
                report.LinksStored,
                report.ExcludedByPolicy,
                report.Failed,
                report.StatusCounts,
                report.Samples,
                totalFailed = report.TotalFailed,
                totalExcluded = report.TotalExcluded,
                failureRate = Math.Round(report.FailureRate, 4),
            });
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    /// <summary>
    /// Crawls that did not publish, newest first, with the reason each one gave.
    ///
    /// A failed crawl records its ErrorSummary, but until now nothing read it back: the detail was
    /// captured and unreachable, which is the same as not capturing it. A failure you cannot read is
    /// a failure you cannot fix.
    /// </summary>
    [HttpGet("failures")]
    public async Task<IActionResult> ListFailures(
        [FromQuery] int limit,
        CancellationToken ct)
    {
        if (!_user.IsAuthenticated) return Unauthorized();

        var ownerUserId = _user.UserId.ToString("D");
        var capped = limit <= 0 ? 50 : Math.Clamp(limit, 1, 200);

        try
        {
            var runs = await _repo.ListRunsForUserAsync(ownerUserId, crawlType: null, capped, ct)
                .ConfigureAwait(false);

            var failures = runs
                .Where(r => !string.Equals(r.Status, "complete", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.CreatedAtUtc)
                .Select(r => new
                {
                    runId = r.Id,
                    crawlType = r.CrawlType,
                    status = r.Status,
                    seedUrls = GeekCrawlerService.ToSnapshot(r).SeedUrls,
                    // The reason, verbatim. Null means the crawl died without reporting one —
                    // killed process, closed laptop — which is itself the diagnosis.
                    errorSummary = r.ErrorSummary,
                    // Present once the crawl reached a terminal state. Null on a run that was
                    // killed outright, which is why errorSummary is not the only field here.
                    report = GeekCrawlerRunReport.FromJson(r.CrawlReportJson) is { } rep
                        ? new
                        {
                            rep.PagesCollected,
                            rep.Outcome,
                            rep.ExcludedByPolicy,
                            rep.Failed,
                            totalFailed = rep.TotalFailed,
                            failureRate = Math.Round(rep.FailureRate, 4),
                        }
                        : null,
                    createdAtUtc = r.CreatedAtUtc,
                    startedAtUtc = r.StartedAtUtc,
                    completedAtUtc = r.CompletedAtUtc,
                })
                .ToList();

            return Ok(failures);
        }
        catch (HttpRequestException ex)
        {
            return StatusCode(StatusCodes.Status502BadGateway, ex.Message);
        }
    }

    /// <summary>
    /// Returns a refusal message when the incoming crawl cannot be held alongside what is already
    /// published, or null when it fits. Headroom that cannot be measured is refused rather than
    /// assumed — an unmeasured disk is exactly the one that fills.
    /// </summary>
    private async Task<string?> CheckCapacityAsync(
        Guid? publishedRunId,
        CancellationToken ct)
    {
        var headroom = await _repo.GetStorageHeadroomAsync(ct).ConfigureAwait(false);
        if (headroom is null)
        {
            return "Storage headroom could not be read from the crawl store, so it cannot be "
                + "confirmed that this crawl fits alongside the copy already published. No crawl "
                + "was started.";
        }

        // No pages stored anywhere yet: nothing has a measured size, so there is nothing to check
        // against. The first crawl into an empty corpus is also the one least able to fill a disk.
        if (headroom.AvgPageBytes is not { } avgPageBytes)
            return null;

        // A re-crawl is measured against what the previous crawl of THIS site produced — the only
        // honest predictor available. It assumes the site has not grown since, which is the known
        // weakness of this estimate and the reason the ceiling is 50% of free space, not 90%.
        var estimatedPages = FirstCrawlPageEstimate;
        if (publishedRunId is { } runId)
        {
            var activity = await _repo.GetPageActivityAsync(runId, ct).ConfigureAwait(false);
            if (activity is { PageCount: > 0 })
                estimatedPages = activity.PageCount;
        }

        var estimatedBytes = estimatedPages * avgPageBytes;
        if (headroom.AvgLinkBytes is { } avgLinkBytes)
            estimatedBytes += estimatedPages * DefaultLinksPerPage * avgLinkBytes;

        var budget = (long)(headroom.FreeBytes * MaxFreeSpaceFraction);
        if (estimatedBytes <= budget)
            return null;

        return string.Format(
            CultureInfo.InvariantCulture,
            "Insufficient storage: this crawl is estimated at {0:N1} GB ({1:N0} pages x {2:N0} KB, "
            + "plus links), but only {3:N1} GB is free and a single crawl may use at most {4:P0} of "
            + "it. The copy already published is kept and no crawl was started. Free space on the "
            + "crawl store, or narrow this crawl's scope.",
            estimatedBytes / 1024d / 1024d / 1024d,
            estimatedPages,
            avgPageBytes / 1024d,
            headroom.FreeBytes / 1024d / 1024d / 1024d,
            MaxFreeSpaceFraction);
    }

    /// <summary>
    /// <c>newsBatchId</c> and <c>newsSource</c> are required when <c>crawlType</c> is <c>news</c> and refused
    /// otherwise. See <see cref="GeekCrawlerNewsIngest"/>.
    /// </summary>
    public record IngestCreateRunRequest(
        string CrawlType,
        string[]? Seeds,
        string? NewsBatchId = null,
        IngestNewsSource? NewsSource = null);

    /// <summary>What the aggregator verified about the article a news run crawls. Every field is checked before use.</summary>
    public record IngestNewsSource(
        string? AggregatorArticleId,
        string? SchemaType,
        string? Headline,
        string? DatePublished,
        string[]? Authors,
        IngestNewsPublisher? Publisher);

    public record IngestNewsPublisher(string? Name, string? Url);

    public record IngestPatchRunRequest(
        string? Status = null,
        string? ErrorSummary = null,
        string? HostProgressJson = null,
        DateTimeOffset? StartedAtUtc = null,
        DateTimeOffset? CompletedAtUtc = null,
        DateTimeOffset? ContentReadyAt = null,
        bool ClearContentReadyAt = false,
        GeekCrawlerRunReport? Report = null);

    /// <summary>
    /// A usable page carries the extractor's fragment and its typed blocks. Raw `Html` does not
    /// count: it is present on every fetch, including ones whose extraction yielded nothing, which
    /// is exactly how empty pages used to pass this boundary.
    /// </summary>
    private static bool HasExtractedContent(IngestPageItem p) =>
        !string.IsNullOrWhiteSpace(p.ContentHtml)
        && p.Blocks is { ValueKind: JsonValueKind.Array } blocks
        && blocks.GetArrayLength() > 0;

    public record IngestPagesBatchRequest(IReadOnlyList<IngestPageItem>? Pages);

    public record IngestPageItem(
        string? Origin,
        string? Url,
        string? FinalUrl,
        int StatusCode,
        bool RobotsAllowed,
        string? Html,
        string? FailureReason = null,
        string? Title = null,
        string? Excerpt = null,
        string? ContentHtml = null,
        JsonElement? Blocks = null);

    public record IngestLinksBatchRequest(IReadOnlyList<IngestLinkItem>? Links);

    public record IngestLinkItem(
        Guid PageId,
        string? FromUrl,
        string? LinkUrl,
        bool IsSameOrigin);
}
