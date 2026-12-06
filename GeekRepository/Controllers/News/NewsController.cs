using System.Data;
using System.Globalization;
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

        db.CollectionRuns.Add(new NewsCollectionRunRow
        {
            Id = body.Id,
            StartedAt = body.StartedAt,
            Status = NewsRunStatuses.Running,
        });
        return await SaveAsync(ct);
    }

    [HttpPost("runs/{id:guid}/complete")]
    public async Task<IActionResult> CompleteRun(Guid id, [FromBody] NewsRunCompleteRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A completion is required.");
        if (body.Counts is null) return BadRequest(CountsRequired);

        var run = await db.CollectionRuns.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound(UnknownRun(id));

        run.FinishedAt = body.FinishedAt;
        run.Status = NewsRunStatuses.Completed;
        run.Error = null;
        ApplyCounts(run, body.Counts);
        return await SaveAsync(ct);
    }

    [HttpPost("runs/{id:guid}/fail")]
    public async Task<IActionResult> FailRun(Guid id, [FromBody] NewsRunFailRequest? body, CancellationToken ct)
    {
        if (body is null) return BadRequest("A failure is required.");
        if (body.Error is null) return BadRequest("A failed run needs its error.");
        if (body.Counts is null) return BadRequest(CountsRequired);

        var run = await db.CollectionRuns.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (run is null) return NotFound(UnknownRun(id));

        run.FinishedAt = body.FinishedAt;
        run.Status = NewsRunStatuses.Failed;
        run.Error = body.Error;
        ApplyCounts(run, body.Counts);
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
