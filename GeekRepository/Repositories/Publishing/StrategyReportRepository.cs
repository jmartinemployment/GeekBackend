using System.Text.Json;
using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// Dapper store for <c>geek_publishing.strategy_reports</c> and deterministic published-post performance reads
/// (migration 0146). All SQL status comparisons are parameterized.
/// </summary>
public sealed class StrategyReportRepository(IDbConnectionFactory db) : IStrategyReportStore
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string ReportColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        period_start AS PeriodStart,
        period_end AS PeriodEnd,
        precomputed_stats_json::text AS PrecomputedStatsJson,
        top_lineages_json::text AS TopLineagesJson,
        recommendations_json::text AS RecommendationsJson,
        suppressed_cohort_count AS SuppressedCohortCount,
        model_used AS ModelUsed,
        status AS Status,
        status_reason AS StatusReason,
        created_at AS CreatedAt
        """;

    public async Task<Result<IReadOnlyList<PublishedPostPerformanceRow>>> ListPublishedPerformanceAsync(
        Guid workspaceId, int? days, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Invalid<IReadOnlyList<PublishedPostPerformanceRow>>("A workspace is required.");
        if (days is <= 0 or > 3650)
            return Invalid<IReadOnlyList<PublishedPostPerformanceRow>>("days must be positive.");

        var cutoff = days is { } d ? DateTimeOffset.UtcNow.AddDays(-d) : (DateTimeOffset?)null;

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<PerformanceRow>(new CommandDefinition("""
            SELECT p.id AS PostId,
                   p.workspace_id AS WorkspaceId,
                   p.platform AS Platform,
                   p.post_type AS PostType,
                   COALESCE(p.published_at, p.scheduled_for, p.created_at) AS PublishedAt,
                   p.draft_id AS DraftId,
                   d.run_id AS RunId,
                   r.source_type AS SourceType,
                   COALESCE(r.source_title, p.title) AS SourceTitle,
                   r.rag_page_id AS RagPageId,
                   COALESCE(snap.impressions, pm.impressions) AS Impressions,
                   COALESCE(snap.reach, pm.reach) AS Reach,
                   COALESCE(snap.likes, pm.likes) AS Likes,
                   COALESCE(snap.comments, pm.comments) AS Comments,
                   COALESCE(snap.shares, pm.shares) AS Shares,
                   snap.saves AS Saves,
                   COALESCE(snap.clicks, pm.clicks) AS Clicks,
                   snap.video_views AS VideoViews,
                   snap.engagement_rate_bps AS EngagementRateBps,
                   COALESCE(pa.clicks, 0) AS AttributionClicks,
                   COALESCE(pa.conversions, 0) AS AttributionConversions
              FROM geek_publishing.posts p
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = p.draft_id AND d.workspace_id = p.workspace_id
              LEFT JOIN content_creator.agent_runs r
                ON r.id = d.run_id AND r.workspace_id = p.workspace_id
              LEFT JOIN geek_publishing.post_metrics pm
                ON pm.post_id = p.id
              LEFT JOIN geek_publishing.post_attribution pa
                ON pa.post_id = p.id AND pa.workspace_id = p.workspace_id
              LEFT JOIN LATERAL (
                  SELECT s.impressions, s.reach, s.likes, s.comments, s.shares,
                         s.saves, s.clicks, s.video_views, s.engagement_rate_bps
                    FROM geek_publishing.post_metric_snapshots s
                   WHERE s.workspace_id = p.workspace_id
                     AND s.post_id = p.id
                   ORDER BY s.fetched_at DESC, s.id DESC
                   LIMIT 1
              ) snap ON TRUE
             WHERE p.workspace_id = @workspaceId
               AND p.status = @publishedStatus
               AND (@cutoff IS NULL OR COALESCE(p.published_at, p.scheduled_for, p.created_at) >= @cutoff)
             ORDER BY COALESCE(p.published_at, p.scheduled_for, p.created_at) DESC, p.id DESC
             LIMIT 5000;
            """,
            new { workspaceId, publishedStatus = PostStatuses.Published, cutoff },
            cancellationToken: ct));

        return Result<IReadOnlyList<PublishedPostPerformanceRow>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<StrategyReport>> SaveAsync(
        Guid workspaceId, SaveStrategyReportCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null)
            return Invalid<StrategyReport>("A workspace and strategy report payload are required.");
        if (!StrategyReportStatuses.All.Contains(command.Status))
            return Invalid<StrategyReport>($"Unsupported strategy report status '{command.Status}'.");
        if (command.SuppressedCohortCount < 0)
            return Invalid<StrategyReport>("SuppressedCohortCount must be non-negative.");

        var statsJson = command.PrecomputedStatsJson.ValueKind == JsonValueKind.Object
            ? command.PrecomputedStatsJson.GetRawText()
            : "{}";
        var lineagesJson = command.TopLineagesJson.ValueKind == JsonValueKind.Array
            ? command.TopLineagesJson.GetRawText()
            : "[]";
        var recsJson = JsonSerializer.Serialize(command.Recommendations ?? [], Web);
        var modelUsed = string.IsNullOrWhiteSpace(command.ModelUsed) ? null : command.ModelUsed.Trim();
        if (modelUsed?.Length > 120) modelUsed = modelUsed[..120];
        var reason = string.IsNullOrWhiteSpace(command.StatusReason) ? null : command.StatusReason.Trim();

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleAsync<ReportRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.strategy_reports
                (workspace_id, period_start, period_end, precomputed_stats_json, top_lineages_json,
                 recommendations_json, suppressed_cohort_count, model_used, status, status_reason)
            VALUES
                (@workspaceId, @periodStart, @periodEnd, CAST(@statsJson AS jsonb), CAST(@lineagesJson AS jsonb),
                 CAST(@recsJson AS jsonb), @SuppressedCohortCount, @modelUsed, @Status, @reason)
            RETURNING {ReportColumns};
            """,
            new
            {
                workspaceId,
                periodStart = command.PeriodStart.ToDateTime(TimeOnly.MinValue),
                periodEnd = command.PeriodEnd.ToDateTime(TimeOnly.MinValue),
                statsJson,
                lineagesJson,
                recsJson,
                command.SuppressedCohortCount,
                modelUsed,
                command.Status,
                reason,
            },
            cancellationToken: ct));

        return Result<StrategyReport>.Success(row.ToModel());
    }

    public async Task<Result<StrategyReport>> GetLatestAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Invalid<StrategyReport>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<ReportRow>(new CommandDefinition($"""
            SELECT {ReportColumns}
              FROM geek_publishing.strategy_reports
             WHERE workspace_id = @workspaceId
             ORDER BY created_at DESC, id DESC
             LIMIT 1;
            """, new { workspaceId }, cancellationToken: ct));

        return row is null
            ? NotFound<StrategyReport>("No strategy report has been generated for this workspace yet.")
            : Result<StrategyReport>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<StrategyReport>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Invalid<IReadOnlyList<StrategyReport>>("A workspace is required.");
        var safeLimit = Math.Clamp(limit <= 0 ? 10 : limit, 1, 50);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ReportRow>(new CommandDefinition($"""
            SELECT {ReportColumns}
              FROM geek_publishing.strategy_reports
             WHERE workspace_id = @workspaceId
             ORDER BY created_at DESC, id DESC
             LIMIT @safeLimit;
            """, new { workspaceId, safeLimit }, cancellationToken: ct));

        return Result<IReadOnlyList<StrategyReport>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    private sealed class PerformanceRow
    {
        public Guid PostId { get; set; }
        public Guid WorkspaceId { get; set; }
        public string Platform { get; set; } = "";
        public string PostType { get; set; } = "";
        public DateTimeOffset PublishedAt { get; set; }
        public Guid? DraftId { get; set; }
        public Guid? RunId { get; set; }
        public string? SourceType { get; set; }
        public string? SourceTitle { get; set; }
        public Guid? RagPageId { get; set; }
        public int? Impressions { get; set; }
        public int? Reach { get; set; }
        public int? Likes { get; set; }
        public int? Comments { get; set; }
        public int? Shares { get; set; }
        public int? Saves { get; set; }
        public int? Clicks { get; set; }
        public int? VideoViews { get; set; }
        public int? EngagementRateBps { get; set; }
        public long AttributionClicks { get; set; }
        public long AttributionConversions { get; set; }

        public PublishedPostPerformanceRow ToModel() => new(
            PostId, WorkspaceId, Platform, PostType, PublishedAt, DraftId, RunId,
            SourceType, SourceTitle, RagPageId, Impressions, Reach, Likes, Comments,
            Shares, Saves, Clicks, VideoViews,
            EngagementRateBps ?? AnalyticsMath.ComputeEngagementRateBps(Impressions, Reach, Likes, Comments, Shares, Saves, VideoViews),
            AttributionClicks, AttributionConversions);
    }

    private sealed class ReportRow
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public DateTime PeriodStart { get; set; }
        public DateTime PeriodEnd { get; set; }
        public string PrecomputedStatsJson { get; set; } = "{}";
        public string TopLineagesJson { get; set; } = "[]";
        public string RecommendationsJson { get; set; } = "[]";
        public int SuppressedCohortCount { get; set; }
        public string? ModelUsed { get; set; }
        public string Status { get; set; } = "";
        public string? StatusReason { get; set; }
        public DateTimeOffset CreatedAt { get; set; }

        public StrategyReport ToModel()
        {
            using var statsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(PrecomputedStatsJson) ? "{}" : PrecomputedStatsJson);
            using var linDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(TopLineagesJson) ? "[]" : TopLineagesJson);
            var recs = JsonSerializer.Deserialize<List<StrategyRecommendation>>(
                string.IsNullOrWhiteSpace(RecommendationsJson) ? "[]" : RecommendationsJson, Web) ?? [];

            return new StrategyReport(
                Id,
                WorkspaceId,
                DateOnly.FromDateTime(PeriodStart),
                DateOnly.FromDateTime(PeriodEnd),
                statsDoc.RootElement.Clone(),
                linDoc.RootElement.Clone(),
                recs,
                SuppressedCohortCount,
                ModelUsed,
                Status,
                StatusReason,
                CreatedAt);
        }
    }
}
