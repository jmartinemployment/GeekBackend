using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// Normalized analytics snapshots, single-shot metric sync schedules, and deterministic repurposing
/// lineage rollups over Dapper (migration 0141). Every snapshot write atomically keeps
/// <c>geek_publishing.post_metrics</c> (migration 0132) current inside the same transaction.
/// </summary>
public sealed class AnalyticsRepository(IDbConnectionFactory db, ILogger<AnalyticsRepository> logger) : IAnalyticsStore
{
    private const string ScheduleColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        post_id AS PostId,
        checkpoint AS Checkpoint,
        due_at AS DueAt,
        status AS Status,
        claim_id AS ClaimId,
        claimed_until AS ClaimedUntil,
        error_message AS ErrorMessage,
        completed_at AS CompletedAt,
        created_at AS CreatedAt
        """;

    private const string SnapshotColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        post_id AS PostId,
        checkpoint AS Checkpoint,
        platform AS Platform,
        platform_post_id AS PlatformPostId,
        impressions AS Impressions,
        reach AS Reach,
        likes AS Likes,
        comments AS Comments,
        shares AS Shares,
        saves AS Saves,
        clicks AS Clicks,
        video_views AS VideoViews,
        avg_watch_seconds AS AvgWatchSeconds,
        engagement_rate_bps AS EngagementRateBps,
        note AS Note,
        fetched_at AS FetchedAt
        """;

    public async Task<Result<IReadOnlyList<MetricSyncSchedule>>> EnqueueCheckpointsAsync(
        Guid workspaceId, EnqueueMetricCheckpointsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null || command.PostId == Guid.Empty)
            return Invalid<IReadOnlyList<MetricSyncSchedule>>("A workspace and a post are required.");
        if (command.PublishedAt == default)
            return Invalid<IReadOnlyList<MetricSyncSchedule>>("PublishedAt is required to schedule metric checkpoints.");

        var checkpoints = AnalyticsMath.ComputeCheckpoints(command.PublishedAt);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var postExists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(
                SELECT 1
                  FROM geek_publishing.posts
                 WHERE id = @PostId
                   AND workspace_id = @workspaceId
                   AND status = 'published'
            );
            """, new { workspaceId, command.PostId }, tx, cancellationToken: ct));

        if (!postExists)
        {
            await tx.RollbackAsync(ct);
            return NotFound<IReadOnlyList<MetricSyncSchedule>>("No published post of this workspace has that id.");
        }

        foreach (var (checkpoint, dueAt) in checkpoints)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO geek_publishing.metric_sync_schedules
                    (workspace_id, post_id, checkpoint, due_at, status)
                VALUES
                    (@workspaceId, @PostId, @checkpoint, @dueAt, @queuedStatus)
                ON CONFLICT (post_id, checkpoint) DO NOTHING;
                """,
                new { workspaceId, command.PostId, checkpoint, dueAt = dueAt.ToUniversalTime(), queuedStatus = MetricSyncStatuses.Queued },
                tx,
                cancellationToken: ct));
        }

        var rows = await conn.QueryAsync<ScheduleRow>(new CommandDefinition($"""
            SELECT {ScheduleColumns}
              FROM geek_publishing.metric_sync_schedules
             WHERE workspace_id = @workspaceId
               AND post_id = @PostId
             ORDER BY due_at, checkpoint;
            """, new { workspaceId, command.PostId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<IReadOnlyList<MetricSyncSchedule>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<IReadOnlyList<MetricSyncSchedule>>> ListPendingSchedulesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ScheduleRow>(new CommandDefinition($"""
            SELECT {ScheduleColumns}
              FROM geek_publishing.metric_sync_schedules
             WHERE status = @queuedStatus
             ORDER BY due_at, id
             LIMIT 10000;
            """, new { queuedStatus = MetricSyncStatuses.Queued }, cancellationToken: ct));
        return Result<IReadOnlyList<MetricSyncSchedule>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<int>> FailStaleSchedulesAsync(FailStaleMetricSyncsCommand command, CancellationToken ct = default)
    {
        if (command is null || string.IsNullOrWhiteSpace(command.ErrorMessage))
            return Invalid<int>("An error message is required to settle stale metric sync claims.");

        await using var conn = await OpenAsync(db, ct);
        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.metric_sync_schedules
               SET status = @failedStatus,
                   claim_id = NULL,
                   claimed_until = NULL,
                   error_message = @ErrorMessage,
                   completed_at = now()
             WHERE status = @runningStatus
               AND claimed_until IS NOT NULL
               AND claimed_until <= now();
            """, new { ErrorMessage = command.ErrorMessage.Trim(), failedStatus = MetricSyncStatuses.Failed, runningStatus = MetricSyncStatuses.Running }, cancellationToken: ct));
        return Result<int>.Success(updated);
    }

    public async Task<Result<MetricSyncTarget>> ClaimScheduleAsync(
        Guid scheduleId, ClaimMetricSyncCommand command, CancellationToken ct = default)
    {
        if (scheduleId == Guid.Empty) return Invalid<MetricSyncTarget>("A schedule id is required.");
        if (command is null || string.IsNullOrWhiteSpace(command.ClaimId))
            return Invalid<MetricSyncTarget>("A claim id is required.");
        if (command.HoldSeconds is < 10 or > 3600)
            return Invalid<MetricSyncTarget>("HoldSeconds must be between 10 and 3600.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var claimed = await conn.QuerySingleOrDefaultAsync<ScheduleRow>(new CommandDefinition($"""
            UPDATE geek_publishing.metric_sync_schedules
               SET status = @runningStatus,
                   claim_id = @ClaimId,
                   claimed_until = now() + make_interval(secs => @HoldSeconds)
             WHERE id = @scheduleId
               AND status = @queuedStatus
            RETURNING {ScheduleColumns};
            """,
            new { scheduleId, ClaimId = command.ClaimId.Trim(), command.HoldSeconds, runningStatus = MetricSyncStatuses.Running, queuedStatus = MetricSyncStatuses.Queued },
            tx,
            cancellationToken: ct));

        if (claimed is null)
        {
            await tx.RollbackAsync(ct);
            var exists = await conn.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT status FROM geek_publishing.metric_sync_schedules WHERE id = @scheduleId;",
                new { scheduleId },
                cancellationToken: ct));
            return exists is null
                ? NotFound<MetricSyncTarget>("No metric sync schedule has that id.")
                : Conflict<MetricSyncTarget>($"The metric sync checkpoint is {exists}, not queued.");
        }

        var post = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
            SELECT {PostRepository.Columns}
              FROM geek_publishing.posts
             WHERE id = @PostId
               AND workspace_id = @WorkspaceId;
            """, new { claimed.PostId, claimed.WorkspaceId }, tx, cancellationToken: ct));

        if (post is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<MetricSyncTarget>("The post for this metric sync checkpoint no longer exists.");
        }

        string? accountPlatform = null;
        if (post.AccountId is { } accountId)
        {
            accountPlatform = await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
                SELECT platform
                  FROM geek_publishing.social_accounts
                 WHERE id = @accountId
                   AND workspace_id = @WorkspaceId;
                """, new { accountId, claimed.WorkspaceId }, tx, cancellationToken: ct));
        }

        await tx.CommitAsync(ct);
        return Result<MetricSyncTarget>.Success(new MetricSyncTarget(claimed.ToModel(), post.ToModel(), accountPlatform));
    }

    public async Task<Result<MetricSyncSchedule>> CompleteScheduleAsync(
        Guid scheduleId, CompleteMetricSyncCommand command, CancellationToken ct = default)
    {
        if (scheduleId == Guid.Empty) return Invalid<MetricSyncSchedule>("A schedule id is required.");
        if (command is null || string.IsNullOrWhiteSpace(command.ClaimId))
            return Invalid<MetricSyncSchedule>("A claim id is required.");
        if (command.Status is not (MetricSyncStatuses.Completed or MetricSyncStatuses.Failed or MetricSyncStatuses.Skipped))
            return Invalid<MetricSyncSchedule>("Completion status must be completed, failed, or skipped.");

        await using var conn = await OpenAsync(db, ct);
        var updated = await conn.QuerySingleOrDefaultAsync<ScheduleRow>(new CommandDefinition($"""
            UPDATE geek_publishing.metric_sync_schedules
               SET status = @Status,
                   claim_id = NULL,
                   claimed_until = NULL,
                   error_message = @ErrorMessage,
                   completed_at = now()
             WHERE id = @scheduleId
               AND status = @runningStatus
               AND claim_id = @ClaimId
            RETURNING {ScheduleColumns};
            """,
            new
            {
                scheduleId,
                command.Status,
                runningStatus = MetricSyncStatuses.Running,
                ClaimId = command.ClaimId.Trim(),
                ErrorMessage = string.IsNullOrWhiteSpace(command.ErrorMessage) ? null : command.ErrorMessage.Trim(),
            },
            cancellationToken: ct));

        return updated is null
            ? Conflict<MetricSyncSchedule>("The metric sync schedule claim was not found or already completed.")
            : Result<MetricSyncSchedule>.Success(updated.ToModel());
    }

    public async Task<Result<PostMetricSnapshot>> RecordSnapshotAsync(
        Guid workspaceId, RecordPostMetricSnapshotCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null || command.PostId == Guid.Empty)
            return Invalid<PostMetricSnapshot>("A workspace and a post are required.");
        if (!MetricCheckpoints.All.Contains(command.Checkpoint))
            return Invalid<PostMetricSnapshot>($"Checkpoint must be one of: {string.Join(", ", MetricCheckpoints.All)}.");
        if (string.IsNullOrWhiteSpace(command.PlatformPostId))
            return Invalid<PostMetricSnapshot>("A published post names its id on its network.");
        if (new[] { command.Impressions, command.Reach, command.Likes, command.Comments, command.Shares, command.Saves, command.Clicks, command.VideoViews, command.EngagementRateBps }
            .Any(n => n < 0))
            return Invalid<PostMetricSnapshot>("Metric counts cannot be negative.");
        if (command.AvgWatchSeconds is < 0)
            return Invalid<PostMetricSnapshot>("Average watch seconds cannot be negative.");

        var engagementRateBps = command.EngagementRateBps ?? AnalyticsMath.ComputeEngagementRateBps(
            command.Impressions, command.Reach, command.Likes, command.Comments, command.Shares, command.Saves, command.VideoViews);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var postPlatform = await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
            SELECT platform
              FROM geek_publishing.posts
             WHERE id = @PostId
               AND workspace_id = @workspaceId
               AND status = 'published';
            """, new { workspaceId, command.PostId }, tx, cancellationToken: ct));

        if (postPlatform is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<PostMetricSnapshot>("No published post of this workspace has that id.");
        }

        var platform = string.IsNullOrWhiteSpace(command.Platform) ? postPlatform : command.Platform.Trim();
        var platformPostId = command.PlatformPostId.Trim();
        var note = string.IsNullOrWhiteSpace(command.Note) ? null : command.Note.Trim();

        var sql = command.Checkpoint == MetricCheckpoints.Manual
            ? $"""
                INSERT INTO geek_publishing.post_metric_snapshots
                    (workspace_id, post_id, checkpoint, platform, platform_post_id, impressions, reach, likes, comments, shares, saves, clicks, video_views, avg_watch_seconds, engagement_rate_bps, note, fetched_at)
                VALUES
                    (@workspaceId, @PostId, @Checkpoint, @platform, @platformPostId, @Impressions, @Reach, @Likes, @Comments, @Shares, @Saves, @Clicks, @VideoViews, @AvgWatchSeconds, @engagementRateBps, @note, now())
                RETURNING {SnapshotColumns};
                """
            : $"""
                INSERT INTO geek_publishing.post_metric_snapshots
                    (workspace_id, post_id, checkpoint, platform, platform_post_id, impressions, reach, likes, comments, shares, saves, clicks, video_views, avg_watch_seconds, engagement_rate_bps, note, fetched_at)
                VALUES
                    (@workspaceId, @PostId, @Checkpoint, @platform, @platformPostId, @Impressions, @Reach, @Likes, @Comments, @Shares, @Saves, @Clicks, @VideoViews, @AvgWatchSeconds, @engagementRateBps, @note, now())
                ON CONFLICT (post_id, checkpoint) WHERE checkpoint <> 'manual' DO UPDATE SET
                    platform = EXCLUDED.platform,
                    platform_post_id = EXCLUDED.platform_post_id,
                    impressions = EXCLUDED.impressions,
                    reach = EXCLUDED.reach,
                    likes = EXCLUDED.likes,
                    comments = EXCLUDED.comments,
                    shares = EXCLUDED.shares,
                    saves = EXCLUDED.saves,
                    clicks = EXCLUDED.clicks,
                    video_views = EXCLUDED.video_views,
                    avg_watch_seconds = EXCLUDED.avg_watch_seconds,
                    engagement_rate_bps = EXCLUDED.engagement_rate_bps,
                    note = EXCLUDED.note,
                    fetched_at = now()
                RETURNING {SnapshotColumns};
                """;

        var snapshot = await conn.QuerySingleAsync<SnapshotRow>(new CommandDefinition(
            sql,
            new
            {
                workspaceId,
                command.PostId,
                command.Checkpoint,
                platform,
                platformPostId,
                command.Impressions,
                command.Reach,
                command.Likes,
                command.Comments,
                command.Shares,
                command.Saves,
                command.Clicks,
                command.VideoViews,
                command.AvgWatchSeconds,
                engagementRateBps,
                note,
            },
            tx,
            cancellationToken: ct));

        // Atomically keep migration 0132's geek_publishing.post_metrics current inside the same transaction.
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO geek_publishing.post_metrics
                (post_id, workspace_id, platform, platform_post_id, likes, comments, shares, reach, impressions, note, fetched_at)
            VALUES
                (@PostId, @workspaceId, @platform, @platformPostId, @Likes, @Comments, @Shares, @Reach, @Impressions, @note, @FetchedAt)
            ON CONFLICT (post_id) DO UPDATE SET
                platform = EXCLUDED.platform,
                platform_post_id = EXCLUDED.platform_post_id,
                likes = EXCLUDED.likes,
                comments = EXCLUDED.comments,
                shares = EXCLUDED.shares,
                reach = EXCLUDED.reach,
                impressions = EXCLUDED.impressions,
                note = EXCLUDED.note,
                fetched_at = EXCLUDED.fetched_at;
            """,
            new
            {
                command.PostId,
                workspaceId,
                platform,
                platformPostId,
                command.Likes,
                command.Comments,
                command.Shares,
                command.Reach,
                command.Impressions,
                note,
                snapshot.FetchedAt,
            },
            tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        logger.LogInformation("Analytics snapshot ({Checkpoint}) recorded for post {PostId} ({Platform}).", command.Checkpoint, command.PostId, platform);
        return Result<PostMetricSnapshot>.Success(snapshot.ToModel());
    }

    public async Task<Result<AnalyticsOverview>> GetOverviewAsync(Guid workspaceId, int? days, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<AnalyticsOverview>("A workspace is required.");
        if (days.HasValue && !AnalyticsMath.AllowedDayWindows.Contains(days.Value))
            return Invalid<AnalyticsOverview>("days must be one of 7, 30, 90, or omitted for all.");

        var rows = await LoadPublishedMetricRowsAsync(workspaceId, days, ct);
        return Result<AnalyticsOverview>.Success(BuildOverview(days, rows));
    }

    public async Task<Result<FormatAnalyticsReport>> GetFormatsAsync(Guid workspaceId, int? days, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<FormatAnalyticsReport>("A workspace is required.");
        if (days.HasValue && !AnalyticsMath.AllowedDayWindows.Contains(days.Value))
            return Invalid<FormatAnalyticsReport>("days must be one of 7, 30, 90, or omitted for all.");

        var rows = await LoadPublishedMetricRowsAsync(workspaceId, days, ct);
        return Result<FormatAnalyticsReport>.Success(BuildFormats(days, rows));
    }

    public async Task<Result<LineageAnalyticsReport>> GetLineageAsync(Guid workspaceId, int? days, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<LineageAnalyticsReport>("A workspace is required.");
        if (days.HasValue && !AnalyticsMath.AllowedDayWindows.Contains(days.Value))
            return Invalid<LineageAnalyticsReport>("days must be one of 7, 30, 90, or omitted for all.");

        var rows = await LoadPublishedMetricRowsAsync(workspaceId, days, ct);
        return Result<LineageAnalyticsReport>.Success(BuildLineage(days, rows));
    }

    private async Task<IReadOnlyList<PublishedMetricProjection>> LoadPublishedMetricRowsAsync(
        Guid workspaceId, int? days, CancellationToken ct)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<PublishedMetricRow>(new CommandDefinition("""
            SELECT p.id AS PostId,
                   p.draft_id AS DraftId,
                   p.platform AS Platform,
                   p.post_type AS PostType,
                   p.title AS Title,
                   p.platform_post_id AS PlatformPostId,
                   p.published_at AS PublishedAt,
                   COALESCE(s.impressions, m.impressions) AS Impressions,
                   COALESCE(s.reach, m.reach) AS Reach,
                   COALESCE(s.likes, m.likes) AS Likes,
                   COALESCE(s.comments, m.comments) AS Comments,
                   COALESCE(s.shares, m.shares) AS Shares,
                   s.saves AS Saves,
                   s.clicks AS SnapshotClicks,
                   s.video_views AS VideoViews,
                   s.engagement_rate_bps AS EngagementRateBps,
                   COALESCE(s.note, m.note) AS MetricNote,
                   COALESCE(s.fetched_at, m.fetched_at) AS LastSyncedAt,
                   COALESCE(a.clicks, 0)::bigint AS AttributionClicks,
                   COALESCE(a.conversions, 0)::bigint AS Conversions,
                   COALESCE(a.revenue_cents, 0)::bigint AS RevenueCents,
                   d.run_id AS RunId,
                   r.source_type AS SourceType,
                   r.source_title AS SourceTitle,
                   r.rag_project_id AS RagProjectId,
                   r.rag_page_id AS RagPageId
              FROM geek_publishing.posts p
              LEFT JOIN LATERAL (
                  SELECT snap.impressions, snap.reach, snap.likes, snap.comments, snap.shares,
                         snap.saves, snap.clicks, snap.video_views, snap.engagement_rate_bps,
                         snap.note, snap.fetched_at
                    FROM geek_publishing.post_metric_snapshots snap
                   WHERE snap.post_id = p.id
                     AND snap.workspace_id = p.workspace_id
                   ORDER BY snap.fetched_at DESC, snap.id DESC
                   LIMIT 1
              ) s ON true
              LEFT JOIN geek_publishing.post_metrics m
                ON m.post_id = p.id
               AND m.workspace_id = p.workspace_id
              LEFT JOIN geek_publishing.post_attribution a
                ON a.post_id = p.id
               AND a.workspace_id = p.workspace_id
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = p.draft_id
               AND d.workspace_id = p.workspace_id
              LEFT JOIN content_creator.agent_runs r
                ON r.id = d.run_id
               AND r.workspace_id = d.workspace_id
             WHERE p.workspace_id = @workspaceId
               AND p.status = 'published'
               AND (@days::int IS NULL OR p.published_at >= now() - make_interval(days => @days))
             ORDER BY p.published_at DESC NULLS LAST, p.id DESC
             LIMIT 2000;
            """, new { workspaceId, days }, cancellationToken: ct));

        return rows.Select(r => r.ToProjection()).ToList();
    }

    public static AnalyticsOverview BuildOverview(int? windowDays, IReadOnlyList<PublishedMetricProjection> rows)
    {
        long totalImpressions = 0;
        long totalReach = 0;
        long totalEngagements = 0;
        long totalDenominator = 0;
        long totalClicks = 0;
        long totalConversions = 0;
        long totalRevenueCents = 0;
        var postsWithMetrics = 0;

        foreach (var row in rows)
        {
            if (row.HasMetrics) postsWithMetrics++;
            totalImpressions += row.Impressions ?? 0;
            totalReach += row.Reach ?? 0;
            totalEngagements += row.Engagements;
            totalDenominator += AnalyticsMath.EffectiveDenominator(row.Impressions, row.Reach, row.VideoViews);
            totalClicks += row.TotalClicks;
            totalConversions += row.Conversions;
            totalRevenueCents += row.RevenueCents;
        }

        var byPlatform = rows
            .GroupBy(r => r.Platform, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(group =>
            {
                long pImpressions = 0;
                long pReach = 0;
                long pEngagements = 0;
                long pDenominator = 0;
                long pClicks = 0;
                long pConversions = 0;
                var pWithMetrics = 0;
                foreach (var item in group)
                {
                    if (item.HasMetrics) pWithMetrics++;
                    pImpressions += item.Impressions ?? 0;
                    pReach += item.Reach ?? 0;
                    pEngagements += item.Engagements;
                    pDenominator += AnalyticsMath.EffectiveDenominator(item.Impressions, item.Reach, item.VideoViews);
                    pClicks += item.TotalClicks;
                    pConversions += item.Conversions;
                }

                return new PlatformAnalyticsSummary(
                    group.Key,
                    group.Count(),
                    pWithMetrics,
                    pImpressions,
                    pReach,
                    pEngagements,
                    AnalyticsMath.ComputeWeightedEngagementRateBps(pEngagements, pDenominator),
                    pClicks,
                    pConversions);
            })
            .ToList();

        return new AnalyticsOverview(
            windowDays,
            rows.Count,
            postsWithMetrics,
            totalImpressions,
            totalReach,
            totalEngagements,
            AnalyticsMath.ComputeWeightedEngagementRateBps(totalEngagements, totalDenominator),
            totalClicks,
            totalConversions,
            totalRevenueCents,
            byPlatform);
    }

    public static FormatAnalyticsReport BuildFormats(int? windowDays, IReadOnlyList<PublishedMetricProjection> rows)
    {
        var formats = rows
            .GroupBy(r => (r.Platform, r.PostType))
            .OrderBy(g => g.Key.Platform, StringComparer.Ordinal)
            .ThenBy(g => g.Key.PostType, StringComparer.Ordinal)
            .Select(group =>
            {
                var rates = new List<int>();
                long impressions = 0;
                long reach = 0;
                long engagements = 0;
                long clicks = 0;
                long conversions = 0;

                foreach (var item in group)
                {
                    var rate = item.EffectiveEngagementRateBps;
                    if (rate.HasValue) rates.Add(rate.Value);
                    impressions += item.Impressions ?? 0;
                    reach += item.Reach ?? 0;
                    engagements += item.Engagements;
                    clicks += item.TotalClicks;
                    conversions += item.Conversions;
                }

                var sampleSize = group.Count();
                return new FormatAnalyticsRow(
                    group.Key.Platform,
                    group.Key.PostType,
                    sampleSize,
                    AnalyticsMath.IsInsufficientSample(sampleSize),
                    AnalyticsMath.MeanBps(rates),
                    AnalyticsMath.MedianBps(rates),
                    impressions,
                    reach,
                    engagements,
                    clicks,
                    conversions);
            })
            .ToList();

        return new FormatAnalyticsReport(windowDays, AnalyticsMath.MinSampleSize, formats);
    }

    public static LineageAnalyticsReport BuildLineage(int? windowDays, IReadOnlyList<PublishedMetricProjection> rows)
    {
        var assets = rows
            .GroupBy(r => r.RunId)
            .Select(group =>
            {
                var first = group.First();
                var derived = group
                    .OrderByDescending(p => p.PublishedAt ?? DateTimeOffset.MinValue)
                    .ThenBy(p => p.PostId)
                    .Select(p => new LineageDerivedPostRow(
                        p.PostId,
                        p.DraftId,
                        p.Platform,
                        p.PostType,
                        p.Title,
                        p.PlatformPostId,
                        AnalyticsMath.PlatformPostUrl(p.Platform, p.PlatformPostId),
                        p.PublishedAt,
                        p.Impressions,
                        p.Reach,
                        p.Likes,
                        p.Comments,
                        p.Shares,
                        p.Saves,
                        p.TotalClicks,
                        p.Conversions,
                        p.VideoViews,
                        p.EffectiveEngagementRateBps,
                        p.MetricNote,
                        p.LastSyncedAt))
                    .ToList();

                var combinedImpressions = derived.Sum(d => (long)(d.Impressions ?? 0));
                var combinedReach = derived.Sum(d => (long)(d.Reach ?? 0));
                var combinedEngagements = derived.Sum(d => AnalyticsMath.TotalEngagements(d.Likes, d.Comments, d.Shares, d.Saves));
                var combinedClicks = derived.Sum(d => d.Clicks);
                var combinedConversions = derived.Sum(d => d.Conversions);

                var best = derived
                    .Where(d => d.EngagementRateBps.HasValue || AnalyticsMath.TotalEngagements(d.Likes, d.Comments, d.Shares, d.Saves) > 0 || (d.Reach ?? 0) > 0)
                    .OrderByDescending(d => d.EngagementRateBps ?? -1)
                    .ThenByDescending(d => AnalyticsMath.TotalEngagements(d.Likes, d.Comments, d.Shares, d.Saves))
                    .ThenByDescending(d => d.Reach ?? 0)
                    .FirstOrDefault();

                var bestFormat = best is null ? null : $"{best.Platform}:{best.PostType}";
                var sourceType = first.RunId.HasValue
                    ? (string.IsNullOrWhiteSpace(first.SourceType) ? "repurpose" : first.SourceType!)
                    : "standalone";
                var sourceTitle = first.RunId.HasValue
                    ? (string.IsNullOrWhiteSpace(first.SourceTitle) ? $"Run {first.RunId.Value.ToString("N")[..8]}" : first.SourceTitle!)
                    : "Standalone / daily posts";

                var latestPublished = derived
                    .Where(d => d.PublishedAt.HasValue)
                    .Select(d => d.PublishedAt!.Value)
                    .DefaultIfEmpty()
                    .Max();

                return new LineageAssetRow(
                    first.RunId,
                    sourceType,
                    sourceTitle,
                    first.RagProjectId,
                    first.RagPageId,
                    derived.Count,
                    combinedImpressions,
                    combinedReach,
                    combinedEngagements,
                    combinedClicks,
                    combinedConversions,
                    bestFormat,
                    latestPublished == default ? null : latestPublished,
                    derived);
            })
            .OrderByDescending(a => a.LatestPublishedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(a => a.CombinedEngagements)
            .ToList();

        return new LineageAnalyticsReport(windowDays, assets);
    }

    public sealed record PublishedMetricProjection(
        Guid PostId,
        Guid? DraftId,
        string Platform,
        string PostType,
        string? Title,
        string? PlatformPostId,
        DateTimeOffset? PublishedAt,
        int? Impressions,
        int? Reach,
        int? Likes,
        int? Comments,
        int? Shares,
        int? Saves,
        int? SnapshotClicks,
        int? VideoViews,
        int? EngagementRateBps,
        string? MetricNote,
        DateTimeOffset? LastSyncedAt,
        long AttributionClicks,
        long Conversions,
        long RevenueCents,
        Guid? RunId,
        string? SourceType,
        string? SourceTitle,
        Guid? RagProjectId,
        Guid? RagPageId)
    {
        public bool HasMetrics => LastSyncedAt.HasValue;

        public long Engagements => AnalyticsMath.TotalEngagements(Likes, Comments, Shares, Saves);

        public long TotalClicks => Math.Max(AttributionClicks, SnapshotClicks ?? 0);

        public int? EffectiveEngagementRateBps =>
            EngagementRateBps ?? AnalyticsMath.ComputeEngagementRateBps(Impressions, Reach, Likes, Comments, Shares, Saves, VideoViews);
    }

    private sealed class PublishedMetricRow
    {
        public Guid PostId { get; init; }
        public Guid? DraftId { get; init; }
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public string? Title { get; init; }
        public string? PlatformPostId { get; init; }
        public DateTime? PublishedAt { get; init; }
        public int? Impressions { get; init; }
        public int? Reach { get; init; }
        public int? Likes { get; init; }
        public int? Comments { get; init; }
        public int? Shares { get; init; }
        public int? Saves { get; init; }
        public int? SnapshotClicks { get; init; }
        public int? VideoViews { get; init; }
        public int? EngagementRateBps { get; init; }
        public string? MetricNote { get; init; }
        public DateTime? LastSyncedAt { get; init; }
        public long AttributionClicks { get; init; }
        public long Conversions { get; init; }
        public long RevenueCents { get; init; }
        public Guid? RunId { get; init; }
        public string? SourceType { get; init; }
        public string? SourceTitle { get; init; }
        public Guid? RagProjectId { get; init; }
        public Guid? RagPageId { get; init; }

        public PublishedMetricProjection ToProjection() => new(
            PostId,
            DraftId,
            Platform,
            PostType,
            Title,
            PlatformPostId,
            Utc(PublishedAt),
            Impressions,
            Reach,
            Likes,
            Comments,
            Shares,
            Saves,
            SnapshotClicks,
            VideoViews,
            EngagementRateBps,
            MetricNote,
            Utc(LastSyncedAt),
            AttributionClicks,
            Conversions,
            RevenueCents,
            RunId,
            SourceType,
            SourceTitle,
            RagProjectId,
            RagPageId);
    }

    private sealed class ScheduleRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid PostId { get; init; }
        public string Checkpoint { get; init; } = "";
        public DateTime DueAt { get; init; }
        public string Status { get; init; } = "";
        public string? ClaimId { get; init; }
        public DateTime? ClaimedUntil { get; init; }
        public string? ErrorMessage { get; init; }
        public DateTime? CompletedAt { get; init; }
        public DateTime CreatedAt { get; init; }

        public MetricSyncSchedule ToModel() => new(
            Id, WorkspaceId, PostId, Checkpoint, Utc(DueAt), Status, ClaimId, Utc(ClaimedUntil), ErrorMessage, Utc(CompletedAt), Utc(CreatedAt));
    }

    private sealed class SnapshotRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid PostId { get; init; }
        public string Checkpoint { get; init; } = "";
        public string Platform { get; init; } = "";
        public string PlatformPostId { get; init; } = "";
        public int? Impressions { get; init; }
        public int? Reach { get; init; }
        public int? Likes { get; init; }
        public int? Comments { get; init; }
        public int? Shares { get; init; }
        public int? Saves { get; init; }
        public int? Clicks { get; init; }
        public int? VideoViews { get; init; }
        public decimal? AvgWatchSeconds { get; init; }
        public int? EngagementRateBps { get; init; }
        public string? Note { get; init; }
        public DateTime FetchedAt { get; init; }

        public PostMetricSnapshot ToModel() => new(
            Id, WorkspaceId, PostId, Checkpoint, Platform, PlatformPostId,
            Impressions, Reach, Likes, Comments, Shares, Saves, Clicks, VideoViews, AvgWatchSeconds,
            EngagementRateBps, Note, Utc(FetchedAt));
    }
}
