using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// <c>geek_workspaces.brand_monitors</c> over Dapper (migration 0144).
/// Enforces SSRF URL admission, per-workspace cap of 10 active monitors, and unique (workspace_id, kind, seed_url).
/// </summary>
public sealed class BrandMonitorRepository(IDbConnectionFactory db, ILogger<BrandMonitorRepository> logger) : IBrandMonitorStore
{
    private const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        kind AS Kind,
        label AS Label,
        seed_url AS SeedUrl,
        cadence AS Cadence,
        is_active AS IsActive,
        last_crawl_run_id AS LastCrawlRunId,
        last_crawled_at AS LastCrawledAt,
        next_due_at AS NextDueAt,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    public async Task<Result<IReadOnlyList<BrandMonitor>>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<BrandMonitor>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<MonitorRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_workspaces.brand_monitors
             WHERE workspace_id = @workspaceId
             ORDER BY CASE kind WHEN 'brand_site' THEN 0 ELSE 1 END, created_at DESC, id;
            """, new { workspaceId }, cancellationToken: ct));
        IReadOnlyList<BrandMonitor> items = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<BrandMonitor>>.Success(items);
    }

    public async Task<Result<BrandMonitor>> GetAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || monitorId == Guid.Empty)
            return Invalid<BrandMonitor>("A workspace and monitor id are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MonitorRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_workspaces.brand_monitors
             WHERE workspace_id = @workspaceId
               AND id = @monitorId;
            """, new { workspaceId, monitorId }, cancellationToken: ct));

        return row is null
            ? NotFound<BrandMonitor>("No brand monitor has that id in this workspace.")
            : Result<BrandMonitor>.Success(row.ToModel());
    }

    public async Task<Result<BrandMonitor>> CreateAsync(Guid workspaceId, CreateBrandMonitorCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<BrandMonitor>("A workspace is required.");
        var (normalizedSeed, problem) = BrandMonitorLimits.ValidateCreate(command);
        if (problem is not null) return Invalid<BrandMonitor>(problem);

        var kind = command.Kind.Trim();
        var label = command.Label.Trim();
        var cadence = string.IsNullOrWhiteSpace(command.Cadence) ? BrandMonitorCadences.Weekly : command.Cadence.Trim();
        var nextDue = DateTimeOffset.UtcNow.Add(BrandMonitorCadences.IntervalOf(cadence));

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var activeCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
                SELECT COUNT(*)::int
                  FROM geek_workspaces.brand_monitors
                 WHERE workspace_id = @workspaceId
                   AND is_active = true;
                """, new { workspaceId }, cancellationToken: ct));

            if (activeCount >= BrandMonitorLimits.MaxActiveMonitorsPerWorkspace)
            {
                return Conflict<BrandMonitor>(
                    $"A workspace may hold at most {BrandMonitorLimits.MaxActiveMonitorsPerWorkspace} active brand or competitor monitors.");
            }

            var row = await conn.QuerySingleAsync<MonitorRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.brand_monitors
                    (workspace_id, kind, label, seed_url, cadence, is_active, next_due_at)
                VALUES
                    (@workspaceId, @kind, @label, @seedUrl, @cadence, true, @nextDue)
                RETURNING {Columns};
                """,
                new { workspaceId, kind, label, seedUrl = normalizedSeed!, cadence, nextDue },
                cancellationToken: ct));

            logger.LogInformation("Workspace {WorkspaceId} added {Kind} monitor {MonitorId} for {SeedUrl}.",
                workspaceId, kind, row.Id, normalizedSeed);
            return Result<BrandMonitor>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<BrandMonitor>("A monitor with that kind and seed URL already exists in this workspace.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return NotFound<BrandMonitor>("No workspace has that id.");
        }
    }

    public async Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || monitorId == Guid.Empty)
            return Invalid<bool>("A workspace and monitor id are required.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_workspaces.brand_monitors
             WHERE workspace_id = @workspaceId
               AND id = @monitorId;
            """, new { workspaceId, monitorId }, cancellationToken: ct));

        return deleted == 0
            ? NotFound<bool>("No brand monitor has that id in this workspace.")
            : Result<bool>.Success(true);
    }

    public async Task<Result<BrandMonitor>> MarkCrawledAsync(
        Guid workspaceId,
        Guid monitorId,
        MarkBrandMonitorCrawledCommand command,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || monitorId == Guid.Empty || command is null || command.CrawlRunId == Guid.Empty)
            return Invalid<BrandMonitor>("A workspace, monitor id, and crawlRunId are required.");

        await using var conn = await OpenAsync(db, ct);
        var existing = await conn.QuerySingleOrDefaultAsync<MonitorRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_workspaces.brand_monitors
             WHERE workspace_id = @workspaceId
               AND id = @monitorId;
            """, new { workspaceId, monitorId }, cancellationToken: ct));

        if (existing is null)
            return NotFound<BrandMonitor>("No brand monitor has that id in this workspace.");

        var crawledAt = command.CrawledAtUtc == default ? DateTimeOffset.UtcNow : command.CrawledAtUtc.ToUniversalTime();
        var nextDue = crawledAt.Add(BrandMonitorCadences.IntervalOf(existing.Cadence));

        var updated = await conn.QuerySingleAsync<MonitorRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.brand_monitors
               SET last_crawl_run_id = @crawlRunId,
                   last_crawled_at = @crawledAt,
                   next_due_at = @nextDue,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @monitorId
            RETURNING {Columns};
            """,
            new { workspaceId, monitorId, crawlRunId = command.CrawlRunId, crawledAt, nextDue },
            cancellationToken: ct));

        return Result<BrandMonitor>.Success(updated.ToModel());
    }

    public async Task<Result<IReadOnlyList<BrandMonitor>>> FindActiveBySeedUrlAsync(
        string seedUrl,
        string kind,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(seedUrl))
            return Invalid<IReadOnlyList<BrandMonitor>>("A seedUrl is required.");
        if (!BrandMonitorKinds.All.Contains(kind, StringComparer.Ordinal))
            return Invalid<IReadOnlyList<BrandMonitor>>($"Kind must be one of: {string.Join(", ", BrandMonitorKinds.All)}.");

        var normalized = GeekCrawlerSeedNormalizer.NormalizeSeeds([seedUrl]).FirstOrDefault() ?? seedUrl.Trim();
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<MonitorRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_workspaces.brand_monitors
             WHERE is_active = true
               AND kind = @kind
               AND (seed_url = @normalized OR seed_url = @rawSeed);
            """, new { kind, normalized, rawSeed = seedUrl.Trim() }, cancellationToken: ct));

        IReadOnlyList<BrandMonitor> items = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<BrandMonitor>>.Success(items);
    }

    private sealed class MonitorRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Kind { get; init; } = "";
        public string Label { get; init; } = "";
        public string SeedUrl { get; init; } = "";
        public string Cadence { get; init; } = BrandMonitorCadences.Weekly;
        public bool IsActive { get; init; }
        public Guid? LastCrawlRunId { get; init; }
        public DateTime? LastCrawledAt { get; init; }
        public DateTime? NextDueAt { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public BrandMonitor ToModel() => new(
            Id,
            WorkspaceId,
            Kind,
            Label,
            SeedUrl,
            Cadence,
            IsActive,
            LastCrawlRunId,
            LastCrawledAt is null ? null : Utc(LastCrawledAt.Value),
            NextDueAt is null ? null : Utc(NextDueAt.Value),
            Utc(CreatedAt),
            Utc(UpdatedAt));
    }
}
