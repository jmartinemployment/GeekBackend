using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using GeekApplication.Models.GeekCrawler;
using GeekRepository.Data.Entities.GeekCrawler;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Serializers;
using MongoDB.Driver;

namespace GeekRepository.Services;

/// <summary>
/// Filesystem totals for the Mongo host plus the measured average crawl page size.
/// <paramref name="AvgPageBytes"/> is null when no pages have been stored yet.
/// </summary>
public record GeekCrawlerStorageHeadroom(
    long TotalBytes,
    long FreeBytes,
    long? AvgPageBytes,
    long? AvgLinkBytes);

public interface IMongoGeekCrawlerService
{
    // READ: Pages
    Task<List<GeekCrawlerPage>> ListPagesByRunAsync(Guid runId, int limit, int offset, CancellationToken ct = default);

    /// <summary>
    /// Pages of a run with <c>Html</c> projected out.
    ///
    /// Page HTML is the bulk of a crawl document, and a consumer that only needs the typed blocks
    /// pays for it twice — once serialising it here, once parsing it there. Worse, a payload of full
    /// documents is large enough to be truncated in transit and arrive as malformed JSON.
    /// </summary>
    Task<List<GeekCrawlerPage>> ListPageBlocksByRunAsync(Guid runId, int limit, int offset, CancellationToken ct = default);
    Task<List<GeekCrawlerPage>> ListPagesBySeedsAsync(Guid runId, IReadOnlyList<string> seeds, CancellationToken ct = default);
    Task<List<GeekCrawlerPageResumeRow>> ListPagesByRunForResumeAsync(Guid runId, int limit, int offset, CancellationToken ct = default);
    Task<int> CountPagesByRunAsync(Guid runId, CancellationToken ct = default);
    Task<DateTimeOffset?> GetLastCrawledTimeAsync(Guid runId, CancellationToken ct = default);

    // WRITE: Pages
    /// <summary>
    /// Write pages, once per (RunId, Url). A page already stored under its URL is left as it is and
    /// its Id is what is answered, so a save the crawler sent again after losing the acknowledgment
    /// lands once and the links written after it point at the page that exists.
    /// </summary>
    Task<List<(string Url, Guid PageId)>> CreatePagesBatchAsync(Guid runId, IReadOnlyList<GeekCrawlerPage> pages, CancellationToken ct = default);

    // READ: Runs
    Task<GeekCrawlerRun?> GetRunByIdAsync(Guid id, CancellationToken ct = default);
    Task<List<GeekCrawlerRun>> ListRunsByUserAsync(string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default);
    Task<GeekCrawlerRun?> GetLatestRunAsync(string ownerUserId, string crawlType, string seedsJson, CancellationToken ct = default);
    /// <summary>
    /// The run a slot currently publishes. With <paramref name="publishedOnly"/> this returns the
    /// newest <c>complete</c> run and ignores anything still in flight — a crawl in progress holds an
    /// arbitrary prefix of its pages and must stay invisible to readers until it commits.
    /// </summary>
    Task<GeekCrawlerRun?> GetRunForSlotAsync(string ownerUserId, string crawlType, string seedKey, bool publishedOnly = false, CancellationToken ct = default);

    /// <summary>
    /// Runs occupying a slot that never committed — abandoned staging from a crawl that died. They
    /// were never visible to readers, so they carry no value and are safe to reclaim.
    /// </summary>
    Task<List<GeekCrawlerRun>> ListUncommittedRunsForSlotAsync(string ownerUserId, string crawlType, string seedKey, CancellationToken ct = default);

    /// <summary>
    /// Runs that ended in failure and still hold pages — a discard that did not complete.
    ///
    /// These are unreadable (they never published) but their vectors may still be in the index, so
    /// the index and the corpus disagree. That is an unresolved inconsistency, not a tidy-up task,
    /// and no further crawling should happen until it is cleared. A run still in flight is excluded:
    /// holding pages is what an in-flight crawl is supposed to do.
    /// </summary>
    Task<List<GeekCrawlerRun>> ListRunsBlockingCrawlAsync(string ownerUserId, CancellationToken ct = default);
    /// <summary>
    /// Finds the latest run for owner+crawlType whose seed set CONTAINS the given single normalized
    /// seed — unlike <see cref="GetLatestRunAsync"/>/<see cref="GetRunForSlotAsync"/>, which require an
    /// exact whole-seed-set match. Lets a single URL resolve against a run that was crawled as part of
    /// a larger multi-seed batch.
    /// </summary>
    Task<GeekCrawlerRun?> GetLatestRunContainingSeedAsync(string ownerUserId, string crawlType, string seed, CancellationToken ct = default);
    Task<List<GeekCrawlerRun>> ListRunsByStatusAsync(string status, int limit = 200, CancellationToken ct = default);

    // READ: Links
    Task<List<GeekCrawlerLink>> ListLinksByRunAsync(Guid runId, bool? sameOrigin = null, int limit = 100, int offset = 0, CancellationToken ct = default);
    Task<List<GeekCrawlerLinkResumeRow>> ListLinksByRunForResumeAsync(Guid runId, int limit = 500, DateTimeOffset? afterDiscoveredAtUtc = null, Guid? afterId = null, CancellationToken ct = default);
    Task<int> CountLinksByRunAsync(Guid runId, CancellationToken ct = default);
    Task<DateTimeOffset?> GetLastLinkDiscoveredTimeAsync(Guid runId, CancellationToken ct = default);

    // READ: Schedules
    Task<List<GeekCrawlerSchedule>> ListSchedulesForUserAsync(string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default);
    Task<List<GeekCrawlerSchedule>> ListDueSchedulesAsync(DateTimeOffset beforeUtc, int limit = 50, CancellationToken ct = default);
    Task<List<GeekCrawlerSchedule>> ListEnabledSchedulesAsync(Guid? afterId, int limit = 200, CancellationToken ct = default);
    Task<GeekCrawlerSchedule?> GetScheduleByIdAsync(Guid id, CancellationToken ct = default);

    // WRITE: Runs
    Task<GeekCrawlerRun> CreateRunAsync(GeekCrawlerRun run, CancellationToken ct = default);
    Task UpdateRunAsync(Guid id, Action<GeekCrawlerRun> updateAction, CancellationToken ct = default);

    /// <summary>
    /// Atomic $set of the five Rag* fields only -- never routes through UpdateRunAsync's
    /// find-then-ReplaceOneAsync, which would clobber a concurrent crawl-progress write on the
    /// same document with a stale in-memory copy.
    /// </summary>
    /// <returns>
    /// True when a run document matched. False means nothing was written: <c>UpdateOneAsync</c> has
    /// no upsert, so a runId with no document matches nothing, throws nothing, and previously
    /// returned as though the status had been recorded. The caller cannot distinguish a discarded
    /// write from a completed one without this.
    /// </returns>
    Task<bool> UpdateRagIndexStatusAsync(
        Guid runId,
        string? ragState,
        int? ragChunksUpserted,
        int? ragPagesEnglish,
        int? ragPagesSkippedUnusable,
        DateTimeOffset? ragIndexedAtUtc,
        CancellationToken ct = default);

    Task DeleteRunCrawlDataAsync(Guid runId, CancellationToken ct = default);

    /// <summary>
    /// Removes the run document itself. Call only after its crawl data and vectors are gone —
    /// deleting the run first would orphan pages whose owner can no longer be resolved.
    /// </summary>
    Task DeleteRunAsync(Guid runId, CancellationToken ct = default);

    /// <summary>
    /// Filesystem headroom on the Mongo host and the measured average size of a crawl page, so a
    /// crawl that cannot fit is refused before it starts rather than filling the disk mid-run.
    /// Returns null when the server will not report storage — headroom that cannot be measured
    /// cannot be promised.
    /// </summary>
    Task<GeekCrawlerStorageHeadroom?> GetStorageHeadroomAsync(CancellationToken ct = default);

    // WRITE: Links
    /// <summary>
    /// Write a page's links. A page's links arrive whole in one batch; a second batch for the same
    /// page is that save sent again after its acknowledgment was lost in transit, so the page's
    /// links are replaced, never added to. Returns how many links the page now has.
    /// </summary>
    Task<int> WritePageLinksAsync(Guid runId, IReadOnlyList<(Guid PageId, string FromUrl, string LinkUrl, bool IsSameOrigin)> links, CancellationToken ct = default);

    // WRITE: Schedules
    Task<GeekCrawlerSchedule> CreateScheduleAsync(GeekCrawlerSchedule schedule, CancellationToken ct = default);
    Task UpdateScheduleAsync(Guid id, Action<GeekCrawlerSchedule> updateAction, CancellationToken ct = default);
    Task DeleteScheduleAsync(Guid id, CancellationToken ct = default);
    Task<GeekCrawlerSchedule?> ClaimDueScheduleAsync(Guid id, DateTimeOffset expectedNextRunUtc, DateTimeOffset newNextRunUtc, DateTimeOffset? lastStartedUtc, CancellationToken ct = default);

    /// <summary>Creates Mongo indexes required for RunId filters and CrawledAtUtc sorts (idempotent).</summary>
    Task EnsureIndexesAsync(CancellationToken ct = default);

    // DIFFS (Mongo crawl_run_diffs collection only — never PostgreSQL)
    Task<CrawlRunDiff> ComputeAndSaveDiffAsync(Guid? previousRunId, Guid currentRunId, CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<CrawlRunDiff?> GetDiffByRunIdAsync(Guid runId, CancellationToken ct = default) =>
        throw new NotSupportedException();
    Task<List<CrawlRunDiff>> ListDiffsForUserAsync(string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default) =>
        throw new NotSupportedException();
}

public sealed class MongoGeekCrawlerService : IMongoGeekCrawlerService
{
    private readonly IMongoDatabase _db;
    private readonly ILogger<MongoGeekCrawlerService> _logger;

    // The members mapped below are stored as Mongo STRINGS rather than native BSON types: Guids as
    // "d"-format text, booleans as "t"/"f", ints as digits, and timestamps as
    // "yyyy-MM-dd HH:mm:ss.ffffff+00". The auto-generated ObjectId _id is ignored; the logical key
    // lives in the separate "Id" string field. These class maps make reads and writes match that
    // shape (the timestamp format is also what keeps string range filters and sorts ordering
    // correctly).
    //
    // Not "every value" -- only what is mapped here. RagIndexedAtUtc, RagChunksUpserted and
    // RagPagesEnglish are unmapped and land as native BSON, so crawl_runs holds both
    // representations, including on ix_crawl_runs_seed_rag_status where RagIndexedAtUtc is a sort
    // key beside string timestamps.
    //
    // This is a legacy encoding to be removed, not a design. It has a cost outside C#: the Python
    // Library reads these collections directly, so StatusCode arrives as "404" and RobotsAllowed as
    // "f". Measured 2026-09-29: 4,144 of 4,144 crawl_pages rows hold StatusCode as a string, and
    // all 4,144 hold RobotsAllowed as "t".
    //
    // That cost was paid once. Because Mongo brackets comparisons by BSON type, a numeric query
    // never compares against a string: mongo.py's `isinstance(status, int)` /
    // `isinstance(robots, bool)` were False for every real value, so two page-rejection gates were
    // inert and cleanup_unusable_pages.py's {"StatusCode": {"$gte": 400}} matched nothing while
    // reporting that indistinguishably from "there were none". A 404's body was chunked, embedded
    // and quotable under a URL the server said it did not serve.
    //
    // Fixed on the reading side, 2026-09-29, and recorded here in the past tense on purpose -- a
    // comment asserting a live defect is read as evidence the defect is live, which is how this
    // file misled a reader once already. Geek-Crawler-Rag now coerces at the read boundary
    // (mongo.py `_as_int` / `_as_bool`, which exclude bool from int because bool subclasses it) and
    // its cleanup script matches by $convert and by string set. Both accept the native shape too,
    // so removing this encoding will not invert the fix.
    //
    // The crawl store is Mongo end to end, enforced by
    // GeekBackend.Tests/PostgresIsOAuthOnlyTests. This string encoding is a legacy artefact of how
    // the data was first loaded and says nothing about where it lives now; do not read it as
    // evidence of another store.
    static MongoGeekCrawlerService()
    {
        var guid = new GuidSerializer(BsonType.String);
        var nullableGuid = new NullableSerializer<Guid>(guid);
        var date = new LegacyStringDateTimeOffsetSerializer();
        var nullableDate = new NullableSerializer<DateTimeOffset>(date);
        var textBool = new LegacyStringBooleanSerializer();
        var textInt = new LegacyStringInt32Serializer();

        BsonClassMap.RegisterClassMap<GeekCrawlerRun>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.UnmapMember(x => x.Id);
            cm.MapMember(x => x.Id).SetElementName("Id").SetSerializer(guid);
            cm.MapMember(x => x.CreatedAtUtc).SetSerializer(date);
            cm.MapMember(x => x.StartedAtUtc).SetSerializer(nullableDate);
            cm.MapMember(x => x.CompletedAtUtc).SetSerializer(nullableDate);
            // Text shape for every timestamp above and this one, so range filters and sorts keep
            // ordering. ContentReadyAt is queried as a range by the RAG scheduler, so it has to
            // match the others.
            cm.MapMember(x => x.ContentReadyAt).SetSerializer(nullableDate);
        });

        BsonClassMap.RegisterClassMap<GeekCrawlerPage>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.UnmapMember(x => x.Id);
            cm.MapMember(x => x.Id).SetElementName("Id").SetSerializer(guid);
            cm.MapMember(x => x.RunId).SetSerializer(guid);
            cm.MapMember(x => x.StatusCode).SetSerializer(textInt);
            cm.MapMember(x => x.RobotsAllowed).SetSerializer(textBool);
            cm.MapMember(x => x.CrawledAtUtc).SetSerializer(date);
        });

        BsonClassMap.RegisterClassMap<GeekCrawlerLink>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.UnmapMember(x => x.Id);
            cm.MapMember(x => x.Id).SetElementName("Id").SetSerializer(guid);
            cm.MapMember(x => x.RunId).SetSerializer(guid);
            cm.MapMember(x => x.PageId).SetSerializer(guid);
            cm.MapMember(x => x.IsSameOrigin).SetSerializer(textBool);
            cm.MapMember(x => x.DiscoveredAtUtc).SetSerializer(date);
        });

        BsonClassMap.RegisterClassMap<GeekCrawlerSchedule>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.UnmapMember(x => x.Id);
            cm.MapMember(x => x.Id).SetElementName("Id").SetSerializer(guid);
            cm.MapMember(x => x.IntervalHours).SetSerializer(textInt);
            cm.MapMember(x => x.Enabled).SetSerializer(textBool);
            cm.MapMember(x => x.NextRunUtc).SetSerializer(date);
            cm.MapMember(x => x.LastStartedUtc).SetSerializer(nullableDate);
            cm.MapMember(x => x.LastRunId).SetSerializer(nullableGuid);
            cm.MapMember(x => x.CreatedAtUtc).SetSerializer(date);
        });

        BsonClassMap.RegisterClassMap<GeekCrawlerChangedPageDiff>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.MapMember(x => x.PageId).SetSerializer(guid);
        });

        BsonClassMap.RegisterClassMap<GeekCrawlerRunDiff>(cm =>
        {
            cm.AutoMap();
            cm.SetIgnoreExtraElements(true);
            cm.UnmapMember(x => x.Id);
            cm.MapMember(x => x.Id).SetElementName("Id").SetSerializer(guid);
            cm.MapMember(x => x.PreviousRunId).SetSerializer(nullableGuid);
            cm.MapMember(x => x.CurrentRunId).SetSerializer(guid);
            cm.MapMember(x => x.ComputedAtUtc).SetSerializer(date);
        });
    }

    public MongoGeekCrawlerService(string mongoConnectionString, ILogger<MongoGeekCrawlerService> logger)
    {
        if (string.IsNullOrWhiteSpace(mongoConnectionString))
            throw new ArgumentNullException(nameof(mongoConnectionString));

        _logger = logger;
        // Railway often cannot reach Hostinger AAAA (Network is unreachable on IPv6). Prefer A.
        var connectionString = PreferIpv4MongoHost(mongoConnectionString, logger);
        var client = new MongoClient(connectionString);
        _db = client.GetDatabase("geek_crawler");
    }

    /// <summary>
    /// Rewrites a single-host Mongo URL hostname to its IPv4 A record when available.
    /// Leaves IP literals and multi-host / SRV URLs unchanged.
    /// </summary>
    internal static string PreferIpv4MongoHost(string connectionString, ILogger? logger = null)
    {
        try
        {
            if (connectionString.StartsWith("mongodb+srv://", StringComparison.OrdinalIgnoreCase))
                return connectionString;

            var url = new MongoUrl(connectionString);
            var servers = url.Servers.ToList();
            if (servers.Count != 1)
                return connectionString;

            var server = servers[0];
            if (IPAddress.TryParse(server.Host, out _))
                return connectionString;

            var addresses = Dns.GetHostAddresses(server.Host);
            var ipv4 = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
            if (ipv4 is null)
                return connectionString;

            var builder = new MongoUrlBuilder(connectionString)
            {
                Server = new MongoServerAddress(ipv4.ToString(), server.Port),
            };
            logger?.LogInformation(
                "Mongo crawler host {Host} resolved to IPv4 {Ipv4} (avoiding IPv6 from Railway).",
                server.Host,
                ipv4);
            return builder.ToString();
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not prefer IPv4 for Mongo crawler URL; using connection string as-is.");
            return connectionString;
        }
    }

    public async Task EnsureIndexesAsync(CancellationToken ct = default)
    {
        // These two were never created on the collections, so the queries below would COLLSCAN.
        // Without these, pages/activity (count + max CrawledAtUtc) and resume scans COLLSCAN.
        var pages = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
        await pages.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<GeekCrawlerPage>(
                    Builders<GeekCrawlerPage>.IndexKeys
                        .Ascending(p => p.RunId)
                        .Descending(p => p.CrawledAtUtc),
                    new CreateIndexOptions { Name = "ix_crawl_pages_run_crawled", Background = true }),
                new CreateIndexModel<GeekCrawlerPage>(
                    Builders<GeekCrawlerPage>.IndexKeys
                        .Ascending(p => p.RunId)
                        .Ascending(p => p.Url),
                    new CreateIndexOptions { Name = "ix_crawl_pages_run_url", Background = true }),
            ],
            cancellationToken: ct).ConfigureAwait(false);

        // crawl_runs had no explicit index at all before this -- "current run for this seed" was a
        // full collection scan. FindRunForSeedsAsync already filters on SeedKey; RagState/
        // RagIndexedAtUtc join it once "current run" needs to mean "current *indexed* run".
        var runs = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
        await runs.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<GeekCrawlerRun>(
                    Builders<GeekCrawlerRun>.IndexKeys
                        .Ascending(r => r.SeedKey)
                        .Ascending(r => r.RagState)
                        .Descending(r => r.RagIndexedAtUtc),
                    new CreateIndexOptions { Name = "ix_crawl_runs_seed_rag_status", Background = true }),
            ],
            cancellationToken: ct).ConfigureAwait(false);

        var links = _db.GetCollection<GeekCrawlerLink>("crawl_links");
        await links.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<GeekCrawlerLink>(
                    Builders<GeekCrawlerLink>.IndexKeys
                        .Ascending(l => l.RunId)
                        .Ascending(l => l.DiscoveredAtUtc)
                        .Ascending(l => l.Id),
                    new CreateIndexOptions { Name = "ix_crawl_links_run_discovered_id", Background = true }),
                new CreateIndexModel<GeekCrawlerLink>(
                    Builders<GeekCrawlerLink>.IndexKeys
                        .Ascending(l => l.RunId)
                        .Ascending(l => l.FromUrl)
                        .Ascending(l => l.LinkUrl),
                    new CreateIndexOptions { Name = "ix_crawl_links_run_from_link", Background = true }),
            ],
            cancellationToken: ct).ConfigureAwait(false);

        var diffs = _db.GetCollection<GeekCrawlerRunDiff>("crawl_run_diffs");
        await diffs.Indexes.CreateManyAsync(
            [
                new CreateIndexModel<GeekCrawlerRunDiff>(
                    Builders<GeekCrawlerRunDiff>.IndexKeys
                        .Ascending(d => d.OwnerUserId)
                        .Ascending(d => d.CrawlType)
                        .Descending(d => d.ComputedAtUtc),
                    new CreateIndexOptions { Name = "ix_crawl_run_diffs_owner_type_computed", Background = true }),
                new CreateIndexModel<GeekCrawlerRunDiff>(
                    Builders<GeekCrawlerRunDiff>.IndexKeys
                        .Ascending(d => d.CurrentRunId),
                    new CreateIndexOptions { Name = "ix_crawl_run_diffs_current_run_unique", Unique = true, Background = true }),
            ],
            cancellationToken: ct).ConfigureAwait(false);

        _logger.LogInformation("Geek-Crawler Mongo indexes ensured on crawl_pages, crawl_links, and crawl_run_diffs.");
    }

    public async Task<List<GeekCrawlerPage>> ListPagesByRunAsync(Guid runId, int limit, int offset, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);

        try
        {
            var collection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            var pages = await collection
                .Find(p => p.RunId == runId)
                .Sort(Builders<GeekCrawlerPage>.Sort.Ascending(p => p.CrawledAtUtc))
                .Skip(offset)
                .Limit(limit)
                .ToListAsync(ct);
            return pages;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list pages by run {RunId}", runId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerPage>> ListPageBlocksByRunAsync(Guid runId, int limit, int offset, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);

        try
        {
            var collection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            var pages = await collection
                .Find(p => p.RunId == runId)
                .Project<GeekCrawlerPage>(Builders<GeekCrawlerPage>.Projection.Exclude(p => p.Html))
                .Sort(Builders<GeekCrawlerPage>.Sort.Ascending(p => p.CrawledAtUtc))
                .Skip(offset)
                .Limit(limit)
                .ToListAsync(ct);
            return pages;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list page blocks by run {RunId}", runId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerPage>> ListPagesBySeedsAsync(Guid runId, IReadOnlyList<string> seeds, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        if (seeds == null || seeds.Count == 0) throw new ArgumentException("seeds are required", nameof(seeds));

        try
        {
            var seedList = seeds.Distinct(StringComparer.OrdinalIgnoreCase).Take(32).ToList();
            var collection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            var pages = await collection
                .Find(p => p.RunId == runId && (seedList.Contains(p.Url) || seedList.Contains(p.FinalUrl)))
                .Sort(Builders<GeekCrawlerPage>.Sort.Ascending(p => p.CrawledAtUtc))
                .ToListAsync(ct);
            return pages;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list pages by seeds for run {RunId}", runId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerPageResumeRow>> ListPagesByRunForResumeAsync(Guid runId, int limit, int offset, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);

        try
        {
            var collection = _db.GetCollection<BsonDocument>("crawl_pages");
            // Derive HasHtml in Mongo — never materialize multi-MB Html into the driver
            // (resume only needs Origin/Url/HasHtml; loading Html caused Hostinger 502s).
            var pipeline = new[]
            {
                new BsonDocument("$match", new BsonDocument("RunId", runId.ToString())),
                new BsonDocument("$sort", new BsonDocument("CrawledAtUtc", 1)),
                new BsonDocument("$skip", offset),
                new BsonDocument("$limit", limit),
                new BsonDocument("$project", new BsonDocument
                {
                    { "_id", 0 },
                    { "Origin", 1 },
                    { "Url", 1 },
                    {
                        "HasHtml", new BsonDocument("$cond", new BsonDocument
                        {
                            {
                                "if", new BsonDocument("$eq", new BsonArray
                                {
                                    new BsonDocument("$type", "$Html"),
                                    "string",
                                })
                            },
                            {
                                "then", new BsonDocument("$gt", new BsonArray
                                {
                                    new BsonDocument("$strLenCP", "$Html"),
                                    0,
                                })
                            },
                            { "else", false },
                        })
                    },
                }),
            };

            var rows = await collection.Aggregate<BsonDocument>(pipeline, cancellationToken: ct)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            return rows.Select(doc => new GeekCrawlerPageResumeRow(
                    doc.GetValue("Origin", "").AsString,
                    doc.GetValue("Url", "").AsString,
                    doc.GetValue("HasHtml", false).ToBoolean()))
                .ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list pages for resume {RunId}", runId);
            throw;
        }
    }

    public async Task<int> CountPagesByRunAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            var count = await collection.CountDocumentsAsync(p => p.RunId == runId, cancellationToken: ct);
            return (int)count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count pages for run {RunId}", runId);
            throw;
        }
    }

    public async Task<DateTimeOffset?> GetLastCrawledTimeAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            // Activity only needs the timestamp. Exclusion-only projection (Mongo forbids
            // mixing Include+Exclude except _id) — never pull multi-MB Html into the sort.
            var page = await collection
                .Find(p => p.RunId == runId)
                .Sort(Builders<GeekCrawlerPage>.Sort.Descending(p => p.CrawledAtUtc))
                .Project<GeekCrawlerPage>(Builders<GeekCrawlerPage>.Projection.Exclude(p => p.Html))
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            return page?.CrawledAtUtc;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get last crawled time for run {RunId}", runId);
            throw;
        }
    }

    public async Task<List<(string Url, Guid PageId)>> CreatePagesBatchAsync(
        Guid runId,
        IReadOnlyList<GeekCrawlerPage> pages,
        CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        if (pages == null || pages.Count == 0) throw new ArgumentException("pages are required", nameof(pages));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            var stored = new List<(string Url, Guid PageId)>(pages.Count);
            var alreadyPresent = 0;
            foreach (var page in pages)
            {
                // Written once per (RunId, Url, FinalUrl): the save as the crawler sent it. The
                // crawler saves each page it fetched once, so a second arrival of the same requested
                // URL loaded as the same final URL is the same save sent again after its
                // acknowledgment was lost in transit; since 2026-10-24 the crawler sends such a save
                // once more (Jeff: a power loss of about a second on 2026-10-23 cost five crawls one
                // lost save each). The same requested URL loaded as a different final URL is another
                // page: gohighlevel.com's home page is an A/B split, and on 2026-10-24 (run c69a65fa)
                // the crawler saved it as /7648a9 and again as /7648b9; matched on (RunId, Url)
                // alone, as this was until that day, the second was not written and its links
                // replaced the first's. $setOnInsert writes the document only when none is there. A
                // document already there is left as it is, and its Id is what the crawler is told,
                // so the links it writes after the retry point at the page that exists. The
                // guarantee is this write, not a unique index: the live collection held no duplicate
                // on 2026-10-24, and rebuilding an index at startup is a migration with its own
                // failure mode. ix_crawl_pages_run_url (RunId, Url) still serves the lookup.
                var filter = Builders<GeekCrawlerPage>.Filter.And(
                    Builders<GeekCrawlerPage>.Filter.Eq(p => p.RunId, runId),
                    Builders<GeekCrawlerPage>.Filter.Eq(p => p.Url, page.Url),
                    Builders<GeekCrawlerPage>.Filter.Eq(p => p.FinalUrl, page.FinalUrl));
                var update = new BsonDocument("$setOnInsert", page.ToBsonDocument());
                var options = new FindOneAndUpdateOptions<GeekCrawlerPage, GeekCrawlerPage>
                {
                    IsUpsert = true,
                    ReturnDocument = ReturnDocument.After,
                    Projection = Builders<GeekCrawlerPage>.Projection
                        .Include(p => p.Id)
                        .Include(p => p.Url),
                };
                var document = await collection
                    .FindOneAndUpdateAsync(filter, update, options, ct)
                    .ConfigureAwait(false);
                if (document.Id != page.Id) alreadyPresent++;
                stored.Add((page.Url, document.Id));
            }
            if (alreadyPresent > 0)
            {
                _logger.LogInformation(
                    "Run {RunId}: {Count} of {Batch} page(s) were already stored under their requested and final URL and were not written again.",
                    runId,
                    alreadyPresent,
                    pages.Count);
            }
            return stored;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create pages batch for run {RunId}", runId);
            throw;
        }
    }

    public async Task<GeekCrawlerRun?> GetRunByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("id is required", nameof(id));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var run = await collection.Find(r => r.Id == id).FirstOrDefaultAsync(ct);
            return run;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get run {RunId}", id);
            throw;
        }
    }

    public async Task<List<GeekCrawlerRun>> ListRunsByUserAsync(string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId)) throw new ArgumentException("ownerUserId is required", nameof(ownerUserId));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var filterBuilder = Builders<GeekCrawlerRun>.Filter;
            var filter = filterBuilder.Eq(r => r.OwnerUserId, ownerUserId);

            if (!string.IsNullOrWhiteSpace(crawlType))
                filter = filter & filterBuilder.Eq(r => r.CrawlType, crawlType);

            var runs = await collection
                .Find(filter)
                .Sort(Builders<GeekCrawlerRun>.Sort.Descending(r => r.CreatedAtUtc))
                .Limit(limit)
                .ToListAsync(ct);
            return runs;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list runs for user {UserId}", ownerUserId);
            throw;
        }
    }

    public async Task<GeekCrawlerRun?> GetLatestRunAsync(string ownerUserId, string crawlType, string seedsJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId) || string.IsNullOrWhiteSpace(crawlType) || string.IsNullOrWhiteSpace(seedsJson))
            throw new ArgumentException("All parameters required");

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var run = await collection
                .Find(r => r.OwnerUserId == ownerUserId && r.CrawlType == crawlType && r.SeedUrlsJson == seedsJson)
                .Sort(Builders<GeekCrawlerRun>.Sort.Descending(r => r.CreatedAtUtc))
                .FirstOrDefaultAsync(ct);
            return run;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get latest run for user {UserId}", ownerUserId);
            throw;
        }
    }

    public async Task<GeekCrawlerRun?> GetRunForSlotAsync(string ownerUserId, string crawlType, string seedKey, bool publishedOnly = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId) || string.IsNullOrWhiteSpace(crawlType) || string.IsNullOrWhiteSpace(seedKey))
            throw new ArgumentException("All parameters required");

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var run = await collection
                .Find(r => r.OwnerUserId == ownerUserId
                           && r.CrawlType == crawlType
                           && r.SeedKey == seedKey
                           && (!publishedOnly || r.Status == "complete"))
                .Sort(Builders<GeekCrawlerRun>.Sort.Descending(r => r.CreatedAtUtc))
                .FirstOrDefaultAsync(ct);
            return run;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get run for slot for user {UserId}", ownerUserId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerRun>> ListUncommittedRunsForSlotAsync(string ownerUserId, string crawlType, string seedKey, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId) || string.IsNullOrWhiteSpace(crawlType) || string.IsNullOrWhiteSpace(seedKey))
            throw new ArgumentException("All parameters required");

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            return await collection
                // awaiting_vector_purge is excluded deliberately. It is not abandoned staging —
                // it published, and the global gate in GeekCrawlerIngestController owns
                // resolving it (and runs first). Letting this sweep pick it up too would give
                // one condition two owners and report a published run as "abandoned staging
                // run" in the refusal message.
                .Find(r => r.OwnerUserId == ownerUserId
                           && r.CrawlType == crawlType
                           && r.SeedKey == seedKey
                           && r.Status != "complete"
                           && r.Status != "awaiting_vector_purge")
                .Sort(Builders<GeekCrawlerRun>.Sort.Descending(r => r.CreatedAtUtc))
                .ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list uncommitted runs for slot for user {UserId}", ownerUserId);
            throw;
        }
    }

    public async Task<GeekCrawlerRun?> GetLatestRunContainingSeedAsync(string ownerUserId, string crawlType, string seed, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId) || string.IsNullOrWhiteSpace(crawlType) || string.IsNullOrWhiteSpace(seed))
            throw new ArgumentException("All parameters required");

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            // SeedUrlsJson is a JSON-serialized string array (e.g. ["https://a","https://b"]).
            // Match the seed as an exact quoted array element — anchored on both quotes — so
            // "site.com" cannot false-positive match "site.com.evil.com".
            var pattern = "\"" + Regex.Escape(seed) + "\"";
            var filter = Builders<GeekCrawlerRun>.Filter.And(
                Builders<GeekCrawlerRun>.Filter.Eq(r => r.OwnerUserId, ownerUserId),
                Builders<GeekCrawlerRun>.Filter.Eq(r => r.CrawlType, crawlType),
                Builders<GeekCrawlerRun>.Filter.Regex(r => r.SeedUrlsJson, new BsonRegularExpression(pattern)));
            var run = await collection
                .Find(filter)
                .Sort(Builders<GeekCrawlerRun>.Sort.Descending(r => r.CreatedAtUtc))
                .FirstOrDefaultAsync(ct);
            return run;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get run containing seed for user {UserId}", ownerUserId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerRun>> ListRunsByStatusAsync(string status, int limit = 200, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(status)) throw new ArgumentException("status is required", nameof(status));
        limit = Math.Clamp(limit, 1, 200);

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var normalized = status.Trim().ToLowerInvariant();
            var runs = await collection
                .Find(r => r.Status == normalized)
                .Sort(Builders<GeekCrawlerRun>.Sort.Ascending(r => r.CreatedAtUtc))
                .Limit(limit)
                .ToListAsync(ct);
            return runs;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list runs by status {Status}", status);
            throw;
        }
    }

    public async Task<List<GeekCrawlerLink>> ListLinksByRunAsync(Guid runId, bool? sameOrigin = null, int limit = 100, int offset = 0, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        limit = Math.Clamp(limit, 1, 500);
        offset = Math.Max(0, offset);

        try
        {
            var collection = _db.GetCollection<GeekCrawlerLink>("crawl_links");
            var filterBuilder = Builders<GeekCrawlerLink>.Filter;
            var filter = filterBuilder.Eq(l => l.RunId, runId);

            if (sameOrigin.HasValue)
                filter = filter & filterBuilder.Eq(l => l.IsSameOrigin, sameOrigin.Value);

            var links = await collection
                .Find(filter)
                .Sort(Builders<GeekCrawlerLink>.Sort.Ascending(l => l.DiscoveredAtUtc))
                .Skip(offset)
                .Limit(limit)
                .ToListAsync(ct);
            return links;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list links for run {RunId}", runId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerLinkResumeRow>> ListLinksByRunForResumeAsync(Guid runId, int limit = 500, DateTimeOffset? afterDiscoveredAtUtc = null, Guid? afterId = null, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        limit = Math.Clamp(limit, 1, 500);

        try
        {
            var collection = _db.GetCollection<GeekCrawlerLink>("crawl_links");
            var filterBuilder = Builders<GeekCrawlerLink>.Filter;
            var filter = filterBuilder.Eq(l => l.RunId, runId);

            if (afterDiscoveredAtUtc.HasValue && afterId.HasValue)
            {
                filter = filter & filterBuilder.Or(
                    filterBuilder.Gte(l => l.DiscoveredAtUtc, afterDiscoveredAtUtc.Value),
                    filterBuilder.Eq(l => l.Id, afterId.Value));
            }

            var links = await collection
                .Find(filter)
                .Sort(Builders<GeekCrawlerLink>.Sort.Ascending(l => l.DiscoveredAtUtc).Ascending(l => l.Id))
                .Limit(limit)
                .ToListAsync(ct);

            return links.Select(l => new GeekCrawlerLinkResumeRow(l.LinkUrl, l.DiscoveredAtUtc, l.Id)).ToList();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list links for resume {RunId}", runId);
            throw;
        }
    }

    public async Task<int> CountLinksByRunAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerLink>("crawl_links");
            var count = await collection.CountDocumentsAsync(l => l.RunId == runId, cancellationToken: ct);
            return (int)count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to count links for run {RunId}", runId);
            throw;
        }
    }

    public async Task<DateTimeOffset?> GetLastLinkDiscoveredTimeAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerLink>("crawl_links");
            var link = await collection
                .Find(l => l.RunId == runId)
                .Sort(Builders<GeekCrawlerLink>.Sort.Descending(l => l.DiscoveredAtUtc))
                .FirstOrDefaultAsync(ct);
            return link?.DiscoveredAtUtc;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get last link discovered time for run {RunId}", runId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerSchedule>> ListSchedulesForUserAsync(string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId)) throw new ArgumentException("ownerUserId is required", nameof(ownerUserId));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            var filterBuilder = Builders<GeekCrawlerSchedule>.Filter;
            var filter = filterBuilder.Eq(s => s.OwnerUserId, ownerUserId);

            if (!string.IsNullOrWhiteSpace(crawlType))
                filter = filter & filterBuilder.Eq(s => s.CrawlType, crawlType);

            var schedules = await collection
                .Find(filter)
                .Limit(limit)
                .ToListAsync(ct);
            return schedules;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list schedules for user {UserId}", ownerUserId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerSchedule>> ListEnabledSchedulesAsync(Guid? afterId, int limit = 200, CancellationToken ct = default)
    {
        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            var fb = Builders<GeekCrawlerSchedule>.Filter;
            var filter = fb.Eq(s => s.Enabled, true);
            if (afterId is { } after)
                filter = fb.And(filter, fb.Gt(s => s.Id, after));
            return await collection
                .Find(filter)
                .Sort(Builders<GeekCrawlerSchedule>.Sort.Ascending(s => s.Id))
                .Limit(limit)
                .ToListAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list enabled schedules");
            throw;
        }
    }

    public async Task<List<GeekCrawlerSchedule>> ListDueSchedulesAsync(DateTimeOffset beforeUtc, int limit = 50, CancellationToken ct = default)
    {
        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            var fb = Builders<GeekCrawlerSchedule>.Filter;
            var schedules = await collection
                .Find(fb.Eq(s => s.Enabled, true) & fb.Lte(s => s.NextRunUtc, beforeUtc))
                .Sort(Builders<GeekCrawlerSchedule>.Sort.Ascending(s => s.NextRunUtc))
                .Limit(limit)
                .ToListAsync(ct);
            return schedules;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list due schedules");
            throw;
        }
    }

    public async Task<GeekCrawlerSchedule?> GetScheduleByIdAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("id is required", nameof(id));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            var schedule = await collection.Find(s => s.Id == id).FirstOrDefaultAsync(ct);
            return schedule;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get schedule {ScheduleId}", id);
            throw;
        }
    }

    public async Task<GeekCrawlerRun> CreateRunAsync(GeekCrawlerRun run, CancellationToken ct = default)
    {
        if (run is null) throw new ArgumentNullException(nameof(run));
        if (run.Id == Guid.Empty) throw new ArgumentException("run.Id is required", nameof(run));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            await collection.InsertOneAsync(run, cancellationToken: ct);
            return run;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create run");
            throw;
        }
    }

    public async Task UpdateRunAsync(Guid id, Action<GeekCrawlerRun> updateAction, CancellationToken ct = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("id is required", nameof(id));
        if (updateAction is null) throw new ArgumentNullException(nameof(updateAction));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var run = await collection.Find(r => r.Id == id).FirstOrDefaultAsync(ct);
            if (run is null)
                throw new InvalidOperationException($"Run {id} not found");

            updateAction(run);
            await collection.ReplaceOneAsync(r => r.Id == id, run, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update run {RunId}", id);
            throw;
        }
    }

    public async Task<bool> UpdateRagIndexStatusAsync(
        Guid runId,
        string? ragState,
        int? ragChunksUpserted,
        int? ragPagesEnglish,
        int? ragPagesSkippedUnusable,
        DateTimeOffset? ragIndexedAtUtc,
        CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var update = Builders<GeekCrawlerRun>.Update
                .Set(r => r.RagState, ragState)
                .Set(r => r.RagChunksUpserted, ragChunksUpserted)
                .Set(r => r.RagPagesEnglish, ragPagesEnglish)
                .Set(r => r.RagPagesSkippedUnusable, ragPagesSkippedUnusable)
                .Set(r => r.RagIndexedAtUtc, ragIndexedAtUtc);
            var result = await collection.UpdateOneAsync(
                r => r.Id == runId, update, cancellationToken: ct);

            // Reported, not assumed. There is no upsert here, so a runId with no document is a
            // write that did nothing and raised nothing -- which the webhook receiver then
            // answered 202 for, telling the Library its numbers had been recorded when they had
            // been dropped. IsAcknowledged guards the same claim for an unacknowledged write.
            return result.IsAcknowledged && result.MatchedCount > 0;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update RAG index status for run {RunId}", runId);
            throw;
        }
    }

    public async Task DeleteRunCrawlDataAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));

        try
        {
            var linksCollection = _db.GetCollection<GeekCrawlerLink>("crawl_links");
            var pagesCollection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            var runsCollection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");

            await linksCollection.DeleteManyAsync(l => l.RunId == runId, cancellationToken: ct);
            await pagesCollection.DeleteManyAsync(p => p.RunId == runId, cancellationToken: ct);
            // Readiness means "every persisted page carries extracted content". With every page
            // deleted that is vacuously true, so the marker has to go with the data — otherwise the
            // run still resolves as indexable and the Library schedules a scan over zero pages.
            // The legacy readiness field was cleared here; ContentReadyAt was left set.
            await runsCollection.UpdateOneAsync(
                r => r.Id == runId,
                Builders<GeekCrawlerRun>.Update.Set(r => r.ContentReadyAt, null),
                cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete crawl data for run {RunId}", runId);
            throw;
        }
    }

    public async Task<List<GeekCrawlerRun>> ListRunsBlockingCrawlAsync(string ownerUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            throw new ArgumentException("ownerUserId is required", nameof(ownerUserId));

        try
        {
            var runs = _db.GetCollection<GeekCrawlerRun>("crawl_runs");
            var pages = _db.GetCollection<GeekCrawlerPage>("crawl_pages");

            // awaiting_vector_purge belongs here and is the reason this query exists at all:
            // a superseded run whose Qdrant points survive is the same integrity break as a
            // discard that did not complete, and it must block crawling the same way. Omitting
            // it would leave the new state operator-visible but unenforced, which is a safety
            // property documented and not checked.
            var terminal = await runs
                .Find(r => r.OwnerUserId == ownerUserId
                           && (r.Status == "failed"
                               || r.Status == "cancelled"
                               || r.Status == "awaiting_vector_purge"))
                .Sort(Builders<GeekCrawlerRun>.Sort.Descending(r => r.CreatedAtUtc))
                .ToListAsync(ct);

            var stuck = new List<GeekCrawlerRun>();
            foreach (var run in terminal)
            {
                var count = await pages.CountDocumentsAsync(
                    p => p.RunId == run.Id,
                    new CountOptions { Limit = 1 },
                    ct);
                if (count > 0) stuck.Add(run);
            }

            return stuck;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to list failed runs holding data for user {UserId}", ownerUserId);
            throw;
        }
    }

    public async Task<GeekCrawlerStorageHeadroom?> GetStorageHeadroomAsync(CancellationToken ct = default)
    {
        try
        {
            var dbStats = await _db.RunCommandAsync<BsonDocument>(
                new BsonDocument { { "dbStats", 1 }, { "scale", 1 } }, cancellationToken: ct);

            // fsTotalSize/fsUsedSize are WiredTiger-only. Without them there is no headroom figure,
            // and guessing one is how a disk fills at 2am.
            if (!dbStats.TryGetValue("fsTotalSize", out var totalVal)
                || !dbStats.TryGetValue("fsUsedSize", out var usedVal))
                return null;

            var total = totalVal.ToInt64();
            var used = usedVal.ToInt64();
            if (total <= 0 || used < 0 || used > total) return null;

            // avgObjSize is absent on an empty collection — a first crawl into an empty corpus has
            // no measured page size, which the caller handles rather than this method inventing one.
            // Links are a separate collection and were ~114 per page in the measured corpus
            // (9,850,985 links against 86,165 pages). Small each, but ignoring them understates a
            // large crawl by several percent — and the check exists precisely for the large ones.
            var avgPageBytes = await AvgObjSizeAsync("crawl_pages", ct).ConfigureAwait(false);
            var avgLinkBytes = await AvgObjSizeAsync("crawl_links", ct).ConfigureAwait(false);

            return new GeekCrawlerStorageHeadroom(total, total - used, avgPageBytes, avgLinkBytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to read storage headroom");
            return null;
        }
    }

    /// <summary>
    /// Average stored document size for a collection, straight from collection metadata — no scan.
    /// Null when the collection does not exist or holds nothing yet.
    /// </summary>
    private async Task<long?> AvgObjSizeAsync(string collectionName, CancellationToken ct)
    {
        try
        {
            var stats = await _db.RunCommandAsync<BsonDocument>(
                new BsonDocument { { "collStats", collectionName } }, cancellationToken: ct);
            if (!stats.TryGetValue("avgObjSize", out var avgVal)) return null;
            var avg = avgVal.ToInt64();
            return avg > 0 ? avg : null;
        }
        catch (MongoCommandException)
        {
            return null;
        }
    }

    public async Task DeleteRunAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));

        try
        {
            var linksCollection = _db.GetCollection<GeekCrawlerLink>("crawl_links");
            var pagesCollection = _db.GetCollection<GeekCrawlerPage>("crawl_pages");
            var runsCollection = _db.GetCollection<GeekCrawlerRun>("crawl_runs");

            // Pages and links first. A run document removed while its pages survive leaves rows no
            // slot lookup can ever reach again — the accumulation this whole change exists to stop.
            await linksCollection.DeleteManyAsync(l => l.RunId == runId, cancellationToken: ct);
            await pagesCollection.DeleteManyAsync(p => p.RunId == runId, cancellationToken: ct);
            await runsCollection.DeleteOneAsync(r => r.Id == runId, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete run {RunId}", runId);
            throw;
        }
    }

    public async Task<int> WritePageLinksAsync(
        Guid runId,
        IReadOnlyList<(Guid PageId, string FromUrl, string LinkUrl, bool IsSameOrigin)> links,
        CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        if (links is null || links.Count == 0) throw new ArgumentException("links are required", nameof(links));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerLink>("crawl_links");
            var now = DateTimeOffset.UtcNow;
            var written = 0;

            foreach (var page in links.GroupBy(l => l.PageId))
            {
                // A page's links arrive whole, in one batch: the crawler refuses a page above the
                // batch cap rather than slicing it. So a batch for a page that already has links is
                // that save sent again after its acknowledgment was lost in transit (the crawler
                // sends such a save once more since 2026-10-24), and the page's links are replaced,
                // never added to. Until then this method inserted one document at a time and caught
                // duplicate-key errors that no index could raise: ix_crawl_links_run_from_link is
                // not unique, so a repeated batch would have landed twice.
                var removed = await collection
                    .DeleteManyAsync(l => l.RunId == runId && l.PageId == page.Key, ct)
                    .ConfigureAwait(false);
                if (removed.DeletedCount > 0)
                {
                    _logger.LogInformation(
                        "Run {RunId}: page {PageId} had {Count} link(s) stored already; replaced by the batch sent again.",
                        runId,
                        page.Key,
                        removed.DeletedCount);
                }

                var documents = page.Select(link => new GeekCrawlerLink
                {
                    Id = Guid.NewGuid(),
                    RunId = runId,
                    PageId = link.PageId,
                    FromUrl = link.FromUrl ?? "",
                    LinkUrl = link.LinkUrl ?? "",
                    IsSameOrigin = link.IsSameOrigin,
                    DiscoveredAtUtc = now,
                }).ToList();
                await collection.InsertManyAsync(documents, cancellationToken: ct).ConfigureAwait(false);
                written += documents.Count;
            }

            return written;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to write links for run {RunId}", runId);
            throw;
        }
    }

    public async Task<GeekCrawlerSchedule> CreateScheduleAsync(GeekCrawlerSchedule schedule, CancellationToken ct = default)
    {
        if (schedule is null) throw new ArgumentNullException(nameof(schedule));
        if (schedule.Id == Guid.Empty) throw new ArgumentException("schedule.Id is required", nameof(schedule));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            await collection.InsertOneAsync(schedule, cancellationToken: ct);
            return schedule;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create schedule");
            throw;
        }
    }

    public async Task UpdateScheduleAsync(Guid id, Action<GeekCrawlerSchedule> updateAction, CancellationToken ct = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("id is required", nameof(id));
        if (updateAction is null) throw new ArgumentNullException(nameof(updateAction));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            var schedule = await collection.Find(s => s.Id == id).FirstOrDefaultAsync(ct);
            if (schedule is null)
                throw new InvalidOperationException($"Schedule {id} not found");

            updateAction(schedule);
            await collection.ReplaceOneAsync(s => s.Id == id, schedule, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update schedule {ScheduleId}", id);
            throw;
        }
    }

    public async Task DeleteScheduleAsync(Guid id, CancellationToken ct = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("id is required", nameof(id));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            await collection.DeleteOneAsync(s => s.Id == id, cancellationToken: ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete schedule {ScheduleId}", id);
            throw;
        }
    }

    public async Task<GeekCrawlerSchedule?> ClaimDueScheduleAsync(
        Guid id,
        DateTimeOffset expectedNextRunUtc,
        DateTimeOffset newNextRunUtc,
        DateTimeOffset? lastStartedUtc,
        CancellationToken ct = default)
    {
        if (id == Guid.Empty) throw new ArgumentException("id is required", nameof(id));

        try
        {
            var collection = _db.GetCollection<GeekCrawlerSchedule>("crawl_schedules");
            var now = DateTimeOffset.UtcNow;
            var fb = Builders<GeekCrawlerSchedule>.Filter;
            var schedule = await collection.Find(
                fb.Eq(s => s.Id, id)
                & fb.Eq(s => s.Enabled, true)
                & fb.Lte(s => s.NextRunUtc, now)
                & fb.Eq(s => s.NextRunUtc, expectedNextRunUtc)
            ).FirstOrDefaultAsync(ct);

            if (schedule is null)
                return null;

            schedule.NextRunUtc = newNextRunUtc;
            schedule.LastStartedUtc = lastStartedUtc ?? now;
            await collection.ReplaceOneAsync(s => s.Id == id, schedule, cancellationToken: ct);
            return schedule;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to claim due schedule {ScheduleId}", id);
            throw;
        }
    }

    public async Task<CrawlRunDiff> ComputeAndSaveDiffAsync(Guid? previousRunId, Guid currentRunId, CancellationToken ct = default)
    {
        if (currentRunId == Guid.Empty) throw new ArgumentException("currentRunId is required", nameof(currentRunId));

        var currentRun = await GetRunByIdAsync(currentRunId, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Crawl run {currentRunId:D} was not found.");

        var previousPages = previousRunId is { } prevId && prevId != Guid.Empty
            ? await LoadAllPageBlockSnapshotsAsync(prevId, ct).ConfigureAwait(false)
            : [];

        var currentPages = await LoadAllPageBlockSnapshotsAsync(currentRunId, ct).ConfigureAwait(false);

        var seedUrl = ExtractFirstSeedUrl(currentRun.SeedUrlsJson);
        var diff = CrawlRunDiffEngine.Compute(
            previousRunId: previousRunId is { } pid && pid != Guid.Empty ? pid : null,
            currentRunId: currentRunId,
            ownerUserId: currentRun.OwnerUserId,
            crawlType: currentRun.CrawlType,
            seedKey: currentRun.SeedKey ?? string.Empty,
            seedUrl: seedUrl,
            previousPages: previousPages,
            currentPages: currentPages,
            computedAtUtc: DateTimeOffset.UtcNow);

        var doc = GeekCrawlerRunDiff.FromModel(diff);
        var collection = _db.GetCollection<GeekCrawlerRunDiff>("crawl_run_diffs");
        var filter = Builders<GeekCrawlerRunDiff>.Filter.Eq(d => d.CurrentRunId, currentRunId);
        await collection.ReplaceOneAsync(filter, doc, new ReplaceOptions { IsUpsert = true }, ct).ConfigureAwait(false);
        return diff;
    }

    public async Task<CrawlRunDiff?> GetDiffByRunIdAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) throw new ArgumentException("runId is required", nameof(runId));
        var collection = _db.GetCollection<GeekCrawlerRunDiff>("crawl_run_diffs");
        var doc = await collection.Find(d => d.CurrentRunId == runId).FirstOrDefaultAsync(ct).ConfigureAwait(false);
        return doc?.ToModel();
    }

    public async Task<List<CrawlRunDiff>> ListDiffsForUserAsync(
        string ownerUserId,
        string? crawlType = null,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId)) throw new ArgumentException("ownerUserId is required", nameof(ownerUserId));
        limit = Math.Clamp(limit, 1, 200);

        var collection = _db.GetCollection<GeekCrawlerRunDiff>("crawl_run_diffs");
        var fb = Builders<GeekCrawlerRunDiff>.Filter;
        var filter = fb.Eq(d => d.OwnerUserId, ownerUserId.Trim());
        if (!string.IsNullOrWhiteSpace(crawlType))
            filter &= fb.Eq(d => d.CrawlType, crawlType.Trim());

        var rows = await collection
            .Find(filter)
            .Sort(Builders<GeekCrawlerRunDiff>.Sort.Descending(d => d.ComputedAtUtc))
            .Limit(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Select(r => r.ToModel()).ToList();
    }

    private async Task<List<CrawlPageBlocksSnapshot>> LoadAllPageBlockSnapshotsAsync(Guid runId, CancellationToken ct)
    {
        var snapshots = new List<CrawlPageBlocksSnapshot>();
        const int pageSize = 500;
        var offset = 0;
        while (true)
        {
            var batch = await ListPageBlocksByRunAsync(runId, pageSize, offset, ct).ConfigureAwait(false);
            foreach (var page in batch)
                snapshots.Add(new CrawlPageBlocksSnapshot(page.Id, page.Url, page.FinalUrl, ReadTypedBlocks(page.Blocks)));

            if (batch.Count < pageSize)
                break;
            offset += batch.Count;
        }

        return snapshots;
    }

    public static IReadOnlyList<TypedCrawlBlock> ReadTypedBlocks(BsonArray? bsonBlocks)
    {
        if (bsonBlocks is null || bsonBlocks.Count == 0) return [];
        var list = new List<TypedCrawlBlock>(bsonBlocks.Count);
        foreach (var item in bsonBlocks)
        {
            if (item is not BsonDocument doc) continue;
            var kind = doc.TryGetValue("kind", out var kVal) && kVal.IsString ? kVal.AsString : string.Empty;
            if (string.IsNullOrWhiteSpace(kind)) continue;

            var text = doc.TryGetValue("text", out var tVal) && tVal.IsString ? tVal.AsString : null;
            int? level = doc.TryGetValue("level", out var lVal) && lVal.IsNumeric ? lVal.ToInt32() : null;
            List<string>? cells = null;
            if (doc.TryGetValue("cells", out var cVal) && cVal.IsBsonArray)
            {
                cells = [];
                foreach (var cell in cVal.AsBsonArray)
                {
                    if (cell.IsString) cells.Add(cell.AsString);
                }
            }

            list.Add(new TypedCrawlBlock(kind, text, cells, level));
        }

        return list;
    }

    private static string ExtractFirstSeedUrl(string? seedUrlsJson)
    {
        if (string.IsNullOrWhiteSpace(seedUrlsJson)) return string.Empty;
        try
        {
            var seeds = JsonSerializer.Deserialize<List<string>>(seedUrlsJson);
            return seeds?.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }
}

/// <summary>Reads/writes timestamps as text ("yyyy-MM-dd HH:mm:ss.ffffff+00") rather than as a BSON
/// date. Values are normalized to UTC so the string ordering stays consistent for range filters and
/// sorts. A legacy encoding, kept only because the stored data is in this shape.</summary>
internal sealed class LegacyStringDateTimeOffsetSerializer : SerializerBase<DateTimeOffset>
{
    public override DateTimeOffset Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var bsonType = context.Reader.GetCurrentBsonType();
        return bsonType switch
        {
            BsonType.String => DateTimeOffset.Parse(context.Reader.ReadString(), CultureInfo.InvariantCulture),
            BsonType.DateTime => DateTimeOffset.FromUnixTimeMilliseconds(context.Reader.ReadDateTime()),
            _ => throw new FormatException($"Cannot deserialize DateTimeOffset from BsonType {bsonType}."),
        };
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, DateTimeOffset value)
        => context.Writer.WriteString(value.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.ffffff+00", CultureInfo.InvariantCulture));
}

/// <summary>Reads/writes booleans as "t"/"f" text rather than as a BSON boolean. A legacy encoding;
/// note the Python Library reads these documents directly and its isinstance(value, bool) check
/// cannot see a string, so a consumer-side gate on this field is silently inert.</summary>
internal sealed class LegacyStringBooleanSerializer : SerializerBase<bool>
{
    public override bool Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var bsonType = context.Reader.GetCurrentBsonType();
        return bsonType switch
        {
            BsonType.String => context.Reader.ReadString() is "t" or "true" or "1",
            BsonType.Boolean => context.Reader.ReadBoolean(),
            _ => throw new FormatException($"Cannot deserialize bool from BsonType {bsonType}."),
        };
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, bool value)
        => context.Writer.WriteString(value ? "t" : "f");
}

/// <summary>Reads/writes ints as digit strings, tolerating native numeric BSON values.</summary>
internal sealed class LegacyStringInt32Serializer : SerializerBase<int>
{
    public override int Deserialize(BsonDeserializationContext context, BsonDeserializationArgs args)
    {
        var bsonType = context.Reader.GetCurrentBsonType();
        return bsonType switch
        {
            BsonType.String => int.Parse(context.Reader.ReadString(), CultureInfo.InvariantCulture),
            BsonType.Int32 => context.Reader.ReadInt32(),
            BsonType.Int64 => (int)context.Reader.ReadInt64(),
            BsonType.Double => (int)context.Reader.ReadDouble(),
            _ => throw new FormatException($"Cannot deserialize int from BsonType {bsonType}."),
        };
    }

    public override void Serialize(BsonSerializationContext context, BsonSerializationArgs args, int value)
        => context.Writer.WriteString(value.ToString(CultureInfo.InvariantCulture));
}
