using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using GeekRepository.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Controllers.News;

/// <summary>
/// The news aggregator's store, served through repo/news/* and reached only through GeekAPI's api/news proxy.
/// </summary>
/// <remarks>
/// Each write does what the matching method of the aggregator's former PostgresNewsStore did, on the same rows:
/// a URL already seen inserts nothing and answers false; a resolved address held by another article answers false;
/// a skip or a verification applies only to an article still 'discovered'; a run's counts are written whole.
/// Where the store used to throw on an unknown id, the route answers 404. A constraint the schema enforces answers
/// 400, or 409 for a duplicate key, with the database's own message; it is never a server fault.
/// </remarks>
[ApiController]
[Route("repo/news")]
public sealed class NewsController(NewsDbContext db) : ControllerBase
{
    [HttpPost("feeds")]
    public async Task<IActionResult> AddFeed([FromBody] NewsFeedRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A feed is required.");
        if (ValidateFeed(body) is { } problem) return BadRequest(problem);

        db.Feeds.Add(new NewsFeedRow
        {
            Id = body.Id,
            Name = body.Name!,
            Topic = body.Topic!,
            Url = body.Url!,
            Kind = body.Kind!,
            AllowArticleType = body.AllowArticleType,
            Enabled = body.Enabled,
            CreatedAt = body.CreatedAt,
        });
        return await SaveAsync(ct);
    }

    [HttpGet("feeds/enabled")]
    public async Task<IActionResult> EnabledFeeds(CancellationToken ct)
    {
        var feeds = await db.Feeds.AsNoTracking()
            .Where(f => f.Enabled)
            .OrderBy(f => f.CreatedAt).ThenBy(f => f.Id)
            .Select(f => new NewsFeedResponse
            {
                Id = f.Id,
                Name = f.Name,
                Topic = f.Topic,
                Url = f.Url,
                Kind = f.Kind,
                AllowArticleType = f.AllowArticleType,
            })
            .ToListAsync(ct);
        return Ok(feeds);
    }

    [HttpPost("runs")]
    public async Task<IActionResult> StartRun([FromBody] NewsRunStartRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A run is required.");

        var isV2 = body.Id == Guid.Empty && !string.IsNullOrWhiteSpace(body.EditionDate);
        var id = isV2 ? Guid.NewGuid() : body.Id;
        var startedAt = isV2 && body.StartedAt == default ? DateTimeOffset.UtcNow : body.StartedAt;

        db.CollectionRuns.Add(new NewsCollectionRunRow
        {
            Id = id,
            StartedAt = startedAt,
            Status = NewsRunStatuses.Running,
        });

        try
        {
            await db.SaveChangesAsync(ct);
            return isV2
                ? Created($"/repo/news/runs/{id:D}", new { id = id.ToString("D") })
                : NoContent();
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    [HttpGet("runs/{id:guid}")]
    public async Task<IActionResult> GetRun(Guid id, CancellationToken ct)
    {
        var run = await db.CollectionRuns.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound(UnknownRun(id));

        return Ok(new NewsRunResponse
        {
            Id = run.Id,
            StartedAt = run.StartedAt,
            FinishedAt = run.FinishedAt,
            Status = run.Status,
            Error = run.Error,
            FeedsRead = run.FeedsRead,
            FeedsSkipped = run.FeedsSkipped,
            ItemsSeen = run.ItemsSeen,
            ItemsNew = run.ItemsNew,
            Verified = run.Verified,
            Skipped = run.Skipped,
            HandedOff = run.HandedOff,
            HandoffRefused = run.HandoffRefused,
        });
    }

    [HttpPost("runs/{id:guid}/complete")]
    public async Task<IActionResult> CompleteRun(Guid id, [FromBody] NewsRunCompleteRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A completion is required.");

        var isV2Summary = body.Counts is null && (body.Status is not null || body.SourcesFetched is not null);
        if (body.Counts is null && !isV2Summary) return BadRequest(CountsRequired);

        var run = await db.CollectionRuns.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound(UnknownRun(id));

        run.FinishedAt = body.FinishedAt == default ? DateTimeOffset.UtcNow : body.FinishedAt;
        run.Status = body.Status switch
        {
            NewsRunStatuses.Failed => NewsRunStatuses.Failed,
            NewsRunStatuses.SkippedNoQualifyingItems => NewsRunStatuses.SkippedNoQualifyingItems,
            _ => NewsRunStatuses.Completed,
        };
        run.Error = run.Status == NewsRunStatuses.Failed ? "Run failed." : null;
        if (body.Counts is not null)
        {
            ApplyCounts(run, body.Counts);
        }
        else
        {
            run.FeedsRead = body.SourcesFetched ?? 0;
            run.ItemsSeen = body.RawItemsCount ?? 0;
            run.Verified = body.QualifiedCount ?? 0;
            run.HandedOff = body.EditionPublished == true ? 1 : 0;
        }
        return await SaveAsync(ct);
    }

    [HttpPost("runs/{id:guid}/fail")]
    public async Task<IActionResult> FailRun(Guid id, [FromBody] NewsRunFailRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A failure is required.");
        if (body.Error is null) return BadRequest("A failed run needs its error.");

        var run = await db.CollectionRuns.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound(UnknownRun(id));

        run.FinishedAt = body.FinishedAt == default ? DateTimeOffset.UtcNow : body.FinishedAt;
        run.Status = NewsRunStatuses.Failed;
        run.Error = body.Error;
        if (body.Counts is not null) ApplyCounts(run, body.Counts);
        return await SaveAsync(ct);
    }

    [HttpPost("runs/{id:guid}/feeds")]
    public async Task<IActionResult> RecordFeedResult(Guid id, [FromBody] NewsRunFeedRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A feed result is required.");
        if (body.RunId != id) return BadRequest($"The feed result is for run {body.RunId}, not run {id}.");
        if (!await db.CollectionRuns.AnyAsync(r => r.Id == id, ct)) return NotFound(UnknownRun(id));

        db.CollectionRunFeeds.Add(new NewsCollectionRunFeedRow
        {
            RunId = id,
            FeedId = body.FeedId,
            Status = body.Status ?? "",
            SkipReason = body.SkipReason,
            SkipDetail = body.SkipDetail,
            HttpStatus = body.HttpStatus,
            Items = body.Items,
            ItemsWithoutLink = body.ItemsWithoutLink,
        });
        return await SaveAsync(ct);
    }

    /// <summary>Inserts the article if its URL hash is new. The insert is ON CONFLICT DO NOTHING, as the store's was.</summary>
    [HttpPost("articles")]
    public async Task<IActionResult> AddArticle([FromBody] NewsArticleRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("An article is required.");
        if (body.UrlHash is not { Length: > 0 } urlHash) return BadRequest("An article needs its urlHash.");

        try
        {
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into news.discovered_articles
                    (id, url_hash, topic, feed_item_url, feed_id, run_id, discovered_at, status)
                values ({body.Id}, {urlHash}, {body.Topic ?? string.Empty}, {body.FeedItemUrl ?? string.Empty}, {body.FeedId}, {body.RunId}, {body.DiscoveredAt}, 'discovered')
                on conflict (url_hash) do nothing
                """, ct);
            return Ok(new NewsInsertedResponse { Inserted = inserted == 1 });
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    /// <summary>Claims the resolved address for the article, unless another article already holds it.</summary>
    [HttpPost("articles/{id:guid}/resolved-url")]
    public async Task<IActionResult> ClaimResolvedUrl(Guid id, [FromBody] NewsResolvedUrlRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A resolved url is required.");
        if (string.IsNullOrWhiteSpace(body.ResolvedUrl)) return BadRequest("A resolved url is required.");
        if (body.ResolvedUrlHash is not { Length: > 0 } hash) return BadRequest("A resolved url needs its hash.");

        try
        {
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                update news.discovered_articles
                set resolved_url = {body.ResolvedUrl},
                    resolved_url_hash = {hash}
                where id = {id}
                  and not exists (
                      select 1 from news.discovered_articles other
                      where other.resolved_url_hash = {hash} and other.id <> {id})
                """, ct);
            if (changed == 1) return Ok(new NewsClaimedResponse { Claimed = true });
            if (!await db.DiscoveredArticles.AnyAsync(a => a.Id == id, ct)) return NotFound(UnknownArticle(id));
            return Ok(new NewsClaimedResponse { Claimed = false });
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            // Another article claimed this address between the NOT EXISTS check and the write: the unique index refused it.
            return Ok(new NewsClaimedResponse { Claimed = false });
        }
    }

    [HttpPost("articles/{id:guid}/skipped")]
    public async Task<IActionResult> MarkSkipped(Guid id, [FromBody] NewsSkipRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A skip is required.");
        if (string.IsNullOrWhiteSpace(body.Reason)) return BadRequest("A skip needs its reason.");

        try
        {
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                update news.discovered_articles
                set status = 'skipped', skip_reason = {body.Reason}, skip_detail = {body.Detail}, http_status = {body.HttpStatus}
                where id = {id} and status = 'discovered'
                """, ct);
            return await ArticleChangedAsync(id, changed, ct);
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    [HttpPost("articles/{id:guid}/verified")]
    public async Task<IActionResult> MarkVerified(Guid id, [FromBody] NewsVerifiedRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A verification is required.");
        if (ValidateMetadata(body.Metadata) is { } problem) return BadRequest(problem);
        var metadata = body.Metadata!;

        try
        {
            var changed = await db.Database.ExecuteSqlInterpolatedAsync($"""
                update news.discovered_articles
                set status = 'verified',
                    http_status = {body.HttpStatus},
                    schema_type = {metadata.SchemaType},
                    headline = {metadata.Headline},
                    date_published = {metadata.DatePublished.ToUniversalTime()},
                    author_names = {metadata.AuthorNames},
                    publisher_name = {metadata.PublisherName},
                    publisher_url = {metadata.PublisherUrl},
                    json_ld = {metadata.JsonLd}::jsonb
                where id = {id} and status = 'discovered'
                """, ct);
            return await ArticleChangedAsync(id, changed, ct);
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    [HttpGet("runs/{id:guid}/verified")]
    public async Task<IActionResult> VerifiedForRun(Guid id, CancellationToken ct)
    {
        var rows = await db.DiscoveredArticles.AsNoTracking()
            .Where(a => a.RunId == id && a.Status == NewsArticleStatuses.Verified)
            .OrderBy(a => a.DiscoveredAt).ThenBy(a => a.Id)
            .ToListAsync(ct);
        return Ok(rows.Select(ToVerified).ToList());
    }

    [HttpGet("verified")]
    public async Task<IActionResult> VerifiedSince([FromQuery] string? topic, [FromQuery] string? since, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(topic)) return BadRequest("A topic is required.");
        if (!TryParseSince(since, out var sinceAt)) return BadRequest("since must be an ISO 8601 date or date-time.");

        var rows = await db.DiscoveredArticles.AsNoTracking()
            .Where(a => a.Topic == topic && a.Status == NewsArticleStatuses.Verified && a.DiscoveredAt >= sinceAt)
            .OrderBy(a => a.DiscoveredAt).ThenBy(a => a.Id)
            .ToListAsync(ct);
        return Ok(rows.Select(ToVerified).ToList());
    }

    /// <summary>Records one batch of deliveries in one transaction. An empty batch writes nothing.</summary>
    [HttpPost("deliveries")]
    public async Task<IActionResult> RecordDeliveries([FromBody] List<NewsDeliveryRequest>? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A list of deliveries is required.");
        if (body.Count == 0) return NoContent();
        if (body.Any(d => string.IsNullOrWhiteSpace(d.Consumer))) return BadRequest("Every delivery needs its consumer.");
        if (body.Any(d => d.Status is null)) return BadRequest("Every delivery needs its status.");
        // One article is recorded once per consumer. A batch that repeats a pair would be refused by the key anyway, but the
        // change tracker would meet the repeat first and fail without a reason the caller can read.
        if (body.GroupBy(d => (d.ArticleId, d.Consumer)).Any(g => g.Count() > 1))
            return Conflict("The batch records one article more than once for the same consumer.");

        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.ArticleDeliveries.AddRange(body.Select(d => new NewsArticleDeliveryRow
            {
                ArticleId = d.ArticleId,
                Consumer = d.Consumer!,
                Status = d.Status!,
                ExternalRunId = d.ExternalRunId,
                DeliveredAt = d.DeliveredAt,
                Error = d.Error,
            }));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return NoContent();
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    /// <summary>
    /// Queues one batch of a collection run's articles for a topic. A run and topic already queued answers accepted: false,
    /// and nothing is written. Starts nothing: the crawl machine claims the batch.
    /// </summary>
    [HttpPost("batches")]
    public async Task<IActionResult> QueueBatch([FromBody] NewsBatchQueueRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A batch is required.");
        if (ValidateBatch(body) is { } problem) return BadRequest(problem);

        var id = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(body, BatchJson);
        try
        {
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into news.batches (id, collection_run_id, topic, payload, received_at)
                values ({id}, {body.CollectionRunId}, {body.Topic!}, {payload}::jsonb, {DateTimeOffset.UtcNow})
                on conflict (collection_run_id, topic) do nothing
                """, ct);
            if (inserted == 1) return Ok(new NewsBatchQueuedResponse { BatchId = id, Accepted = true });

            var queued = await db.Batches.AsNoTracking()
                .Where(b => b.CollectionRunId == body.CollectionRunId && b.Topic == body.Topic)
                .Select(b => b.Id)
                .SingleAsync(ct);
            return Ok(new NewsBatchQueuedResponse { BatchId = queued, Accepted = false });
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    /// <summary>
    /// Claims the oldest batch that is neither claimed nor finished, for the caller: 200 with the batch, or 204 when none
    /// is queued. The statement is one UPDATE, and its subquery locks the row it claims and skips rows another claim holds,
    /// so two claims never take the same batch.
    /// </summary>
    [HttpPost("batches/claim")]
    public async Task<IActionResult> ClaimBatch([FromBody] NewsBatchClaimRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A claim is required.");
        if (string.IsNullOrWhiteSpace(body.ClaimedBy)) return BadRequest("A claim needs claimedBy.");

        // The statement runs on the context's own connection, so it is the same connection EF would use.
        var connection = db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened) await db.Database.OpenConnectionAsync(ct);
        try
        {
            var claimed = await connection.QueryFirstOrDefaultAsync<NewsBatchClaimRow>(new CommandDefinition(
                ClaimBatchSql,
                new { claimedBy = body.ClaimedBy, claimedAt = DateTimeOffset.UtcNow },
                cancellationToken: ct));
            if (claimed is null) return NoContent();

            using var document = JsonDocument.Parse(claimed.Payload);
            return Ok(new NewsBatchClaimedResponse
            {
                Id = claimed.Id,
                CollectionRunId = claimed.CollectionRunId,
                Topic = claimed.Topic,
                Articles = document.RootElement.GetProperty("articles").Clone(),
            });
        }
        finally
        {
            if (opened) await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// Records that the claimed batch is finished. Only the caller that claimed it may finish it: any other caller is
    /// answered 409. A repeat by that same caller is answered 204 and changes nothing.
    /// </summary>
    [HttpPost("batches/{id:guid}/finish")]
    public async Task<IActionResult> FinishBatch(Guid id, [FromBody] NewsBatchFinishRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A finish is required.");
        if (string.IsNullOrWhiteSpace(body.ClaimedBy)) return BadRequest("A finish needs claimedBy.");

        try
        {
            var finished = await db.Database.ExecuteSqlInterpolatedAsync($"""
                update news.batches
                set finished_at = {DateTimeOffset.UtcNow}
                where id = {id} and claimed_by = {body.ClaimedBy} and finished_at is null
                """, ct);
            if (finished == 1) return NoContent();

            var batch = await db.Batches.AsNoTracking()
                .Where(b => b.Id == id)
                .Select(b => new { b.ClaimedBy })
                .FirstOrDefaultAsync(ct);
            if (batch is null) return NotFound(UnknownBatch(id));
            if (batch.ClaimedBy != body.ClaimedBy)
                return Conflict($"Batch {id} is not claimed by {body.ClaimedBy}, so that caller cannot finish it.");
            return NoContent();
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    /// <summary>Filters a list of candidate v2 RawItems against seen URLs in discovered_articles.</summary>
    [HttpPost("articles/filter-unseen")]
    public async Task<IActionResult> FilterUnseen([FromBody] NewsV2FilterUnseenRequest? body, CancellationToken ct)
    {
        if (body?.Items is null) return BadRequest("items are required.");
        if (body.Items.Count == 0) return Ok(new NewsV2FilterUnseenResponse());

        var candidates = body.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.Id) && !string.IsNullOrWhiteSpace(i.Url))
            .Select(i => (Id: i.Id!, Url: i.Url!.Trim(), Hash: Sha256Bytes(i.Url!.Trim())))
            .ToList();

        var hashes = candidates.Select(c => c.Hash).ToList();
        var urls = candidates.Select(c => c.Url).Distinct(StringComparer.Ordinal).ToList();

        var seenRows = await db.DiscoveredArticles.AsNoTracking()
            .Where(a => hashes.Contains(a.UrlHash) || urls.Contains(a.FeedItemUrl) || (a.ResolvedUrl != null && urls.Contains(a.ResolvedUrl)))
            .Select(a => new { a.UrlHash, a.FeedItemUrl, a.ResolvedUrl })
            .ToListAsync(ct);

        var seenUrls = new HashSet<string>(StringComparer.Ordinal);
        var seenHashes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in seenRows)
        {
            seenHashes.Add(Convert.ToHexString(row.UrlHash));
            seenUrls.Add(row.FeedItemUrl);
            if (row.ResolvedUrl is not null) seenUrls.Add(row.ResolvedUrl);
        }

        var unseenIds = candidates
            .Where(c => !seenHashes.Contains(Convert.ToHexString(c.Hash)) && !seenUrls.Contains(c.Url))
            .Select(c => c.Id)
            .ToList();

        return Ok(new NewsV2FilterUnseenResponse { UnseenIds = unseenIds });
    }

    /// <summary>Returns recently discovered items mapped to Geek-News-v2's RawItem wire shape.</summary>
    [HttpGet("items/recent")]
    public async Task<IActionResult> RecentItems([FromQuery] int hours = 72, CancellationToken ct = default)
    {
        var clampedHours = Math.Clamp(hours, 1, 24 * 30);
        var cutoff = DateTimeOffset.UtcNow.AddHours(-clampedHours);

        var rows = await db.DiscoveredArticles.AsNoTracking()
            .Where(a => a.DiscoveredAt >= cutoff)
            .OrderByDescending(a => a.DiscoveredAt)
            .Take(500)
            .ToListAsync(ct);

        var items = rows.Select(a => new NewsV2RawItemDto
        {
            Id = a.Id.ToString("D"),
            SourceName = a.PublisherName ?? a.Topic,
            SourceKind = a.SchemaType ?? "rss",
            Title = a.Headline ?? "",
            Url = a.ResolvedUrl ?? a.FeedItemUrl,
            PublishedAt = a.DatePublished ?? a.DiscoveredAt,
        }).ToList();

        return Ok(new NewsV2RecentItemsResponse { Items = items });
    }

    /// <summary>Upserts Geek-News-v2 clusters.</summary>
    [HttpPost("clusters")]
    public async Task<IActionResult> SaveClusters([FromBody] NewsV2SaveClustersRequest? body, CancellationToken ct)
    {
        if (body?.Clusters is null) return BadRequest("clusters are required.");
        if (body.Clusters.Count == 0) return NoContent();
        if (ValidateClusters(body.Clusters) is { } problem) return BadRequest(problem);

        var now = DateTimeOffset.UtcNow;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            foreach (var cluster in body.Clusters)
            {
                var itemsJson = cluster.Items.ValueKind == JsonValueKind.Array
                    ? cluster.Items.GetRawText()
                    : "[]";
                var sourceUrls = cluster.SourceUrls?.ToArray() ?? [];
                var title = cluster.RepresentativeTitle ?? "";
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    insert into news.news_clusters
                        (id, run_id, topic, representative_title, source_urls, items, created_at)
                    values ({cluster.Id!}, {body.RunId}, {cluster.Topic!}, {title}, {sourceUrls}, {itemsJson}::jsonb, {now})
                    on conflict (id) do update set
                        run_id = excluded.run_id,
                        topic = excluded.topic,
                        representative_title = excluded.representative_title,
                        source_urls = excluded.source_urls,
                        items = excluded.items
                    """, ct);
            }
            await tx.CommitAsync(ct);
            return NoContent();
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    /// <summary>Persists Geek-News-v2 cluster scores.</summary>
    [HttpPost("scores")]
    public async Task<IActionResult> SaveScores([FromBody] NewsV2SaveScoresRequest? body, CancellationToken ct)
    {
        if (body?.Scores is null) return BadRequest("scores are required.");
        if (body.Scores.Count == 0) return NoContent();
        if (ValidateScores(body.Scores) is { } problem) return BadRequest(problem);

        var now = DateTimeOffset.UtcNow;
        db.NewsClusterScores.AddRange(body.Scores.Select(s => new NewsClusterScoreRow
        {
            Id = Guid.NewGuid(),
            ClusterId = s.ClusterId!,
            RunId = body.RunId,
            Score = s.Score,
            Rationale = s.Rationale ?? "",
            IsDuplicate = s.IsDuplicate,
            IsRehash = s.IsRehash,
            HasMaterialUpdate = s.HasMaterialUpdate,
            BusinessRelevance = s.BusinessRelevance,
            Buildability = s.Buildability,
            CreatedAt = now,
        }));
        return await SaveAsync(ct);
    }

    /// <summary>Upserts a Geek-News-v2 newspaper edition by edition_date.</summary>
    [HttpPost("editions")]
    public async Task<IActionResult> SaveEdition([FromBody] NewsV2SaveEditionRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("An edition is required.");
        if (ValidateEdition(body) is { } problem) return BadRequest(problem);

        var now = DateTimeOffset.UtcNow;
        var generatedAt = body.GeneratedAt ?? now;
        var leadJson = body.LeadArticle.GetRawText();
        var otherJson = body.OtherNews.ValueKind == JsonValueKind.Array ? body.OtherNews.GetRawText() : "[]";

        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                insert into news.news_editions
                    (id, edition_date, run_id, lead_article, other_news, generated_at, created_at)
                values ({Guid.NewGuid()}, {body.EditionDate!}, {body.RunId}, {leadJson}::jsonb, {otherJson}::jsonb, {generatedAt.ToUniversalTime()}, {now})
                on conflict (edition_date) do update set
                    run_id = excluded.run_id,
                    lead_article = excluded.lead_article,
                    other_news = excluded.other_news,
                    generated_at = excluded.generated_at
                """, ct);
            return NoContent();
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    /// <summary>Returns the most recent Geek-News-v2 editions.</summary>
    [HttpGet("editions/recent")]
    public async Task<IActionResult> RecentEditions([FromQuery] int limit = 7, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 100);
        var rows = await db.NewsEditions.AsNoTracking()
            .OrderByDescending(e => e.EditionDate)
            .ThenByDescending(e => e.GeneratedAt)
            .Take(clamped)
            .ToListAsync(ct);

        return Ok(new NewsV2RecentEditionsResponse
        {
            Editions = rows.Select(ToEditionResponse).ToList(),
        });
    }

    /// <summary>Records a v2 feed fetch result for a collection run.</summary>
    [HttpPost("v2/runs/{id:guid}/feeds")]
    public async Task<IActionResult> RecordV2FeedResult(Guid id, [FromBody] NewsV2RunFeedRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A feed result is required.");
        if (string.IsNullOrWhiteSpace(body.SourceName)) return BadRequest("source_name is required.");
        if (string.IsNullOrWhiteSpace(body.Status)) return BadRequest("status is required.");
        if (!await db.CollectionRuns.AnyAsync(r => r.Id == id, ct)) return NotFound(UnknownRun(id));

        db.NewsV2RunFeeds.Add(new NewsV2RunFeedRow
        {
            Id = Guid.NewGuid(),
            RunId = id,
            SourceName = body.SourceName,
            Status = body.Status,
            ItemsCount = body.ItemsCount,
            Error = body.Error,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        return await SaveAsync(ct);
    }

    /// <summary>Batch upserts v2 RawItems into news.news_v2_items.</summary>
    [HttpPost("v2/items")]
    public async Task<IActionResult> SaveV2Items([FromBody] NewsV2SaveItemsRequest? body, CancellationToken ct)
    {
        if (body?.Items is null) return BadRequest("items are required.");
        if (body.Items.Count == 0) return NoContent();
        if (ValidateV2Items(body.Items) is { } problem) return BadRequest(problem);

        var now = DateTimeOffset.UtcNow;
        try
        {
            if (db.Database.IsRelational())
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                foreach (var item in body.Items)
                {
                    var url = item.Url!.Trim();
                    var urlHash = Convert.ToHexString(Sha256Bytes(url));
                    var metadataJson = item.Metadata.ValueKind == JsonValueKind.Object
                        ? item.Metadata.GetRawText()
                        : "{}";
                    var publishedAt = item.PublishedAt?.ToUniversalTime();
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        insert into news.news_v2_items
                            (id, source_name, source_kind, title, url, url_hash, published_at, summary, content, metadata, run_id, created_at)
                        values ({item.Id!}, {item.SourceName!}, {item.SourceKind!}, {item.Title!}, {url}, {urlHash}, {publishedAt}, {item.Summary ?? ""}, {item.Content ?? ""}, {metadataJson}::jsonb, {body.RunId}, {now})
                        on conflict (url_hash) do update set
                            source_name = excluded.source_name,
                            source_kind = excluded.source_kind,
                            title = excluded.title,
                            url = excluded.url,
                            published_at = excluded.published_at,
                            summary = excluded.summary,
                            content = excluded.content,
                            metadata = excluded.metadata,
                            run_id = excluded.run_id
                        """, ct);
                }
                await tx.CommitAsync(ct);
                return NoContent();
            }

            foreach (var item in body.Items)
            {
                var url = item.Url!.Trim();
                var urlHash = Convert.ToHexString(Sha256Bytes(url));
                var metadataJson = item.Metadata.ValueKind == JsonValueKind.Object
                    ? item.Metadata.GetRawText()
                    : "{}";
                var existing = await db.NewsV2Items.FirstOrDefaultAsync(x => x.UrlHash == urlHash || x.Id == item.Id!, ct);
                if (existing is null)
                {
                    db.NewsV2Items.Add(new NewsV2ItemRow
                    {
                        Id = item.Id!,
                        SourceName = item.SourceName!,
                        SourceKind = item.SourceKind!,
                        Title = item.Title!,
                        Url = url,
                        UrlHash = urlHash,
                        PublishedAt = item.PublishedAt?.ToUniversalTime(),
                        Summary = item.Summary ?? "",
                        Content = item.Content ?? "",
                        Metadata = metadataJson,
                        RunId = body.RunId,
                        CreatedAt = now,
                    });
                }
                else
                {
                    existing.SourceName = item.SourceName!;
                    existing.SourceKind = item.SourceKind!;
                    existing.Title = item.Title!;
                    existing.Url = url;
                    existing.PublishedAt = item.PublishedAt?.ToUniversalTime();
                    existing.Summary = item.Summary ?? "";
                    existing.Content = item.Content ?? "";
                    existing.Metadata = metadataJson;
                    existing.RunId = body.RunId;
                }
            }
            return await SaveAsync(ct);
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    /// <summary>Filters a list of candidate v2 RawItems against seen URLs in news.news_v2_items.</summary>
    [HttpPost("v2/items/filter-unseen")]
    public async Task<IActionResult> FilterUnseenV2Items([FromBody] NewsV2FilterUnseenRequest? body, CancellationToken ct)
    {
        if (body?.Items is null) return BadRequest("items are required.");
        if (body.Items.Count == 0) return Ok(new NewsV2FilterUnseenResponse());

        var candidates = body.Items
            .Where(i => !string.IsNullOrWhiteSpace(i.Id) && !string.IsNullOrWhiteSpace(i.Url))
            .Select(i => (Id: i.Id!, Url: i.Url!.Trim(), Hash: Convert.ToHexString(Sha256Bytes(i.Url!.Trim()))))
            .ToList();

        var hashes = candidates.Select(c => c.Hash).Distinct(StringComparer.Ordinal).ToList();
        var urls = candidates.Select(c => c.Url).Distinct(StringComparer.Ordinal).ToList();

        var seenRows = await db.NewsV2Items.AsNoTracking()
            .Where(a => hashes.Contains(a.UrlHash) || urls.Contains(a.Url))
            .Select(a => new { a.UrlHash, a.Url })
            .ToListAsync(ct);

        var seenHashes = new HashSet<string>(seenRows.Select(r => r.UrlHash), StringComparer.Ordinal);
        var seenUrls = new HashSet<string>(seenRows.Select(r => r.Url), StringComparer.Ordinal);

        var unseenIds = candidates
            .Where(c => !seenHashes.Contains(c.Hash) && !seenUrls.Contains(c.Url))
            .Select(c => c.Id)
            .ToList();

        return Ok(new NewsV2FilterUnseenResponse { UnseenIds = unseenIds });
    }

    /// <summary>Returns recently stored v2 items with full RawItem fields.</summary>
    [HttpGet("v2/items/recent")]
    public async Task<IActionResult> RecentV2Items([FromQuery] int hours = 72, CancellationToken ct = default)
    {
        var clampedHours = Math.Clamp(hours, 1, 24 * 30);
        var cutoff = DateTimeOffset.UtcNow.AddHours(-clampedHours);

        var rows = await db.NewsV2Items.AsNoTracking()
            .Where(a => a.CreatedAt >= cutoff)
            .OrderByDescending(a => a.CreatedAt)
            .Take(500)
            .ToListAsync(ct);

        var items = rows.Select(ToV2RawItemDto).ToList();
        return Ok(new NewsV2RecentItemsResponse { Items = items });
    }

    /// <summary>Returns persisted Geek-News-v2 clusters, optionally filtered by run_id.</summary>
    [HttpGet("clusters")]
    public async Task<IActionResult> GetClusters([FromQuery(Name = "run_id")] string? runId, CancellationToken ct)
    {
        var query = db.NewsClusters.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(runId))
            query = query.Where(c => c.RunId == runId);

        var rows = await query
            .OrderByDescending(c => c.CreatedAt)
            .Take(200)
            .ToListAsync(ct);

        return Ok(new NewsV2ClustersResponse
        {
            Clusters = rows.Select(ToClusterDto).ToList(),
        });
    }

    /// <summary>Returns persisted Geek-News-v2 cluster scores, optionally filtered by run_id.</summary>
    [HttpGet("scores")]
    public async Task<IActionResult> GetScores([FromQuery(Name = "run_id")] string? runId, CancellationToken ct)
    {
        var query = db.NewsClusterScores.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(runId))
            query = query.Where(s => s.RunId == runId);

        var rows = await query
            .OrderByDescending(s => s.CreatedAt)
            .Take(200)
            .ToListAsync(ct);

        return Ok(new NewsV2ScoresResponse
        {
            Scores = rows.Select(s => new NewsV2ScoreDto
            {
                ClusterId = s.ClusterId,
                Score = s.Score,
                Rationale = s.Rationale,
                IsDuplicate = s.IsDuplicate,
                IsRehash = s.IsRehash,
                HasMaterialUpdate = s.HasMaterialUpdate,
                BusinessRelevance = s.BusinessRelevance,
                Buildability = s.Buildability,
            }).ToList(),
        });
    }

    /// <summary>Returns the latest Geek-News-v2 edition, or 404 when none exists.</summary>
    [HttpGet("editions/latest")]
    public async Task<IActionResult> LatestEdition(CancellationToken ct)
    {
        var row = await db.NewsEditions.AsNoTracking()
            .OrderByDescending(e => e.EditionDate)
            .ThenByDescending(e => e.GeneratedAt)
            .FirstOrDefaultAsync(ct);
        if (row is null) return NotFound("No editions have been published yet.");

        return Ok(ToEditionResponse(row));
    }

    /// <summary>
    /// The refusal for a constraint the schema enforces, or null when the exception is not one: a database fault
    /// the caller should see as a 500.
    /// </summary>
    private IActionResult? Refusal(Exception ex)
    {
        for (var error = ex; error is not null; error = error.InnerException)
        {
            if (error is not Npgsql.PostgresException pg) continue;

            return pg.SqlState switch
            {
                "23505" => Conflict($"That row already exists ({pg.ConstraintName})."),
                // unique, foreign key, check, not null; invalid text (for example jsonb), invalid datetime, datetime overflow
                "23503" or "23514" or "23502" or "22P02" or "22007" or "22008" =>
                    BadRequest($"The news store refused the row: {pg.MessageText}."),
                _ => null,
            };
        }
        return null;
    }

    private static bool IsUniqueViolation(Exception ex)
    {
        for (var error = ex; error is not null; error = error.InnerException)
        {
            if (error is Npgsql.PostgresException { SqlState: "23505" }) return true;
        }
        return false;
    }

    /// <summary>A write to one article changed a row, or it did not: an unknown id is 404, and an article no longer 'discovered' is 409.</summary>
    private async Task<IActionResult> ArticleChangedAsync(Guid id, int changed, CancellationToken ct)
    {
        if (changed == 1) return NoContent();
        if (!await db.DiscoveredArticles.AnyAsync(a => a.Id == id, ct)) return NotFound(UnknownArticle(id));
        return Conflict($"Article {id} is no longer waiting to be checked, so its outcome cannot change.");
    }

    /// <summary>
    /// Saves a write. An entity the database refuses is answered with its refusal, and anything else is left to the
    /// application's exception handler.
    /// </summary>
    private async Task<IActionResult> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return NoContent();
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return refusal;
        }
    }

    private const string CountsRequired = "The run's counts are required.";

    /// <summary>The batch payload is written in the wire shape the aggregator sent: camelCase, as the Web defaults write it.</summary>
    private static readonly JsonSerializerOptions BatchJson = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// The claim: one statement. The subquery locks the oldest unclaimed, unfinished batch with FOR UPDATE SKIP LOCKED, so a
    /// row another claim holds is passed over, and the outer update sets the claim on the row it locked.
    /// </summary>
    public const string ClaimBatchSql = """
        UPDATE news.batches
           SET claimed_at = @claimedAt,
               claimed_by = @claimedBy
         WHERE id = (
               SELECT id
                 FROM news.batches
                WHERE claimed_at IS NULL
                  AND finished_at IS NULL
                ORDER BY received_at, id
                  FOR UPDATE SKIP LOCKED
                LIMIT 1)
        RETURNING id,
                  collection_run_id AS CollectionRunId,
                  topic AS Topic,
                  CAST(payload AS text) AS Payload;
        """;

    private static string UnknownBatch(Guid id) => $"Batch {id} does not exist.";

    private static string UnknownRun(Guid id) => $"Collection run {id} does not exist.";

    private static string UnknownArticle(Guid id) => $"Discovered article {id} does not exist.";

    private static void ApplyCounts(NewsCollectionRunRow run, NewsCounts counts)
    {
        run.FeedsRead = counts.FeedsRead;
        run.FeedsSkipped = counts.FeedsSkipped;
        run.ItemsSeen = counts.ItemsSeen;
        run.ItemsNew = counts.ItemsNew;
        run.Verified = counts.Verified;
        run.Skipped = counts.Skipped;
        run.HandedOff = counts.HandedOff;
        run.HandoffRefused = counts.HandoffRefused;
    }

    /// <summary>What is wrong with a feed, or null when it may be written.</summary>
    public static string? ValidateFeed(NewsFeedRequest feed)
    {
        if (string.IsNullOrWhiteSpace(feed.Name)) return "A feed needs a name.";
        if (string.IsNullOrWhiteSpace(feed.Topic)) return "A feed needs a topic.";
        if (string.IsNullOrWhiteSpace(feed.Url)) return "A feed needs a url.";
        if (feed.Kind is null || !NewsFeedKinds.All.Contains(feed.Kind)) return "A feed's kind is rss, atom or search.";
        if (feed.AllowArticleType && feed.Kind == NewsFeedKinds.Search) return "A search feed never allows Article types.";
        return null;
    }

    /// <summary>What is wrong with a batch, or null when it may be queued.</summary>
    public static string? ValidateBatch(NewsBatchQueueRequest batch)
    {
        if (batch.CollectionRunId == Guid.Empty) return "A batch needs its collectionRunId.";
        if (string.IsNullOrWhiteSpace(batch.Topic)) return "A batch needs its topic.";
        if (batch.Articles is null || batch.Articles.Count == 0) return "A batch needs at least one article.";
        foreach (var article in batch.Articles)
        {
            if (string.IsNullOrWhiteSpace(article.Url)) return "Every article needs its url.";
            if (string.IsNullOrWhiteSpace(article.AggregatorArticleId)) return "Every article needs its aggregatorArticleId.";
            if (article.Source.ValueKind != JsonValueKind.Object) return "Every article needs its source, as an object.";
        }
        if (batch.Articles.GroupBy(a => a.AggregatorArticleId).Any(g => g.Count() > 1))
            return "The batch names one article more than once.";
        return null;
    }

    /// <summary>What is wrong with a verified article's metadata, or null when it may be written.</summary>
    public static string? ValidateMetadata(NewsMetadataDto? metadata)
    {
        if (metadata is null) return "A verified article needs its metadata.";
        if (string.IsNullOrWhiteSpace(metadata.SchemaType)) return "metadata.schemaType is required.";
        if (string.IsNullOrWhiteSpace(metadata.Headline)) return "metadata.headline is required.";
        if (string.IsNullOrWhiteSpace(metadata.PublisherName)) return "metadata.publisherName is required.";
        if (metadata.AuthorNames is null) return "metadata.authorNames is required; an empty array when the page names no one.";
        if (string.IsNullOrWhiteSpace(metadata.JsonLd)) return "metadata.jsonLd is required.";
        return null;
    }

    public static string? ValidateClusters(IReadOnlyList<NewsV2ClusterDto> clusters)
    {
        foreach (var c in clusters)
        {
            if (string.IsNullOrWhiteSpace(c.Id)) return "Every cluster needs an id.";
            if (string.IsNullOrWhiteSpace(c.Topic)) return "Every cluster needs a topic.";
        }
        return null;
    }

    public static string? ValidateScores(IReadOnlyList<NewsV2ScoreDto> scores)
    {
        foreach (var s in scores)
        {
            if (string.IsNullOrWhiteSpace(s.ClusterId)) return "Every score needs a cluster_id.";
        }
        return null;
    }

    public static string? ValidateEdition(NewsV2SaveEditionRequest edition)
    {
        if (string.IsNullOrWhiteSpace(edition.EditionDate)) return "edition_date is required.";
        if (edition.LeadArticle.ValueKind != JsonValueKind.Object) return "lead_article must be an object.";
        return null;
    }

    public static string? ValidateV2Items(IReadOnlyList<NewsV2RawItemDto> items)
    {
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Id)) return "Every item needs an id.";
            if (string.IsNullOrWhiteSpace(item.SourceName)) return "Every item needs a source_name.";
            if (string.IsNullOrWhiteSpace(item.SourceKind)) return "Every item needs a source_kind.";
            if (string.IsNullOrWhiteSpace(item.Title)) return "Every item needs a title.";
            if (string.IsNullOrWhiteSpace(item.Url)) return "Every item needs a url.";
        }
        return null;
    }

    private static NewsV2RawItemDto ToV2RawItemDto(NewsV2ItemRow row)
    {
        using var metaDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.Metadata) ? "{}" : row.Metadata);
        return new NewsV2RawItemDto
        {
            Id = row.Id,
            SourceName = row.SourceName,
            SourceKind = row.SourceKind,
            Title = row.Title,
            Url = row.Url,
            PublishedAt = row.PublishedAt,
            Summary = row.Summary,
            Content = row.Content,
            Metadata = metaDoc.RootElement.Clone(),
        };
    }

    private static NewsV2ClusterDto ToClusterDto(NewsClusterRow row)
    {
        using var itemsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.Items) ? "[]" : row.Items);
        return new NewsV2ClusterDto
        {
            Id = row.Id,
            Topic = row.Topic,
            RepresentativeTitle = row.RepresentativeTitle,
            SourceUrls = row.SourceUrls.ToList(),
            Items = itemsDoc.RootElement.Clone(),
        };
    }

    private static byte[] Sha256Bytes(string value) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static NewsV2EditionResponse ToEditionResponse(NewsEditionRow row)
    {
        using var leadDoc = JsonDocument.Parse(row.LeadArticle);
        using var otherDoc = JsonDocument.Parse(row.OtherNews);
        return new NewsV2EditionResponse
        {
            EditionDate = row.EditionDate,
            LeadArticle = leadDoc.RootElement.Clone(),
            OtherNews = otherDoc.RootElement.Clone(),
            GeneratedAt = row.GeneratedAt,
        };
    }

    /// <summary>The since parameter: an ISO 8601 date or date-time. Without an offset it is read as UTC.</summary>
    public static bool TryParseSince(string? text, out DateTimeOffset since) =>
        DateTimeOffset.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out since);

    private static NewsVerifiedArticleResponse ToVerified(NewsDiscoveredArticleRow row) => new()
    {
        Id = row.Id,
        Topic = row.Topic,
        ResolvedUrl = row.ResolvedUrl ?? "",
        Metadata = new NewsMetadataDto
        {
            SchemaType = row.SchemaType,
            Headline = row.Headline,
            DatePublished = row.DatePublished ?? default,
            AuthorNames = row.AuthorNames ?? [],
            PublisherName = row.PublisherName,
            PublisherUrl = row.PublisherUrl,
            JsonLd = row.JsonLd,
        },
        RunId = row.RunId,
    };
}
