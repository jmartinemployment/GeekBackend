using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// geek_publishing.post_metrics over Dapper (migration 0132): one row per published post, written again at each read, and read with
/// the post's draft's campaign, variant and callout.
/// </summary>
public sealed class PostMetricsRepository(IDbConnectionFactory db, ILogger<PostMetricsRepository> logger) : IPostMetricsStore
{
    /// <summary>A metrics row with its post and the post's draft (m, p and d).</summary>
    internal const string Columns = """
        m.post_id AS PostId,
        m.workspace_id AS WorkspaceId,
        m.platform AS Platform,
        m.platform_post_id AS PlatformPostId,
        p.published_at AS PublishedAt,
        p.draft_id AS DraftId,
        d.campaign AS Campaign,
        d.variant AS Variant,
        d.callout AS Callout,
        d.tool AS Tool,
        d.use_case AS UseCase,
        m.likes AS Likes,
        m.comments AS Comments,
        m.shares AS Shares,
        m.reach AS Reach,
        m.impressions AS Impressions,
        m.note AS Note,
        m.fetched_at AS FetchedAt
        """;

    private const string From = """
        geek_publishing.post_metrics m
        JOIN geek_publishing.posts p ON p.id = m.post_id AND p.workspace_id = m.workspace_id
        LEFT JOIN content_creator.agent_run_drafts d ON d.id = p.draft_id AND d.workspace_id = p.workspace_id
        """;

    public async Task<Result<PostMetrics>> SaveAsync(Guid workspaceId, SavePostMetricsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null || command.PostId == Guid.Empty) return Invalid<PostMetrics>("A workspace and a post are required.");
        if (string.IsNullOrWhiteSpace(command.PlatformPostId)) return Invalid<PostMetrics>("A published post names its id on its network.");
        if (new[] { command.Likes, command.Comments, command.Shares, command.Reach, command.Impressions }.Any(n => n < 0))
            return Invalid<PostMetrics>("A count is never below 0.");

        await using var conn = await OpenAsync(db, ct);
        // Only a published post of this workspace is written to.
        var written = await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO geek_publishing.post_metrics (post_id, workspace_id, platform, platform_post_id, likes, comments, shares, reach, impressions, note, fetched_at)
            SELECT p.id, p.workspace_id, p.platform, @PlatformPostId, @Likes, @Comments, @Shares, @Reach, @Impressions, @Note, now()
              FROM geek_publishing.posts p
             WHERE p.id = @PostId AND p.workspace_id = @workspaceId AND p.status = 'published'
            ON CONFLICT (post_id) DO UPDATE SET platform_post_id = EXCLUDED.platform_post_id,
                                                likes = EXCLUDED.likes,
                                                comments = EXCLUDED.comments,
                                                shares = EXCLUDED.shares,
                                                reach = EXCLUDED.reach,
                                                impressions = EXCLUDED.impressions,
                                                note = EXCLUDED.note,
                                                fetched_at = now();
            """,
            new
            {
                workspaceId, command.PostId, command.PlatformPostId, command.Likes, command.Comments, command.Shares, command.Reach,
                command.Impressions, command.Note,
            }, cancellationToken: ct));
        if (written == 0) return NotFound<PostMetrics>("No published post of this workspace has that id.");

        var row = await conn.QuerySingleAsync<MetricsRow>(new CommandDefinition(
            $"SELECT {Columns} FROM {From} WHERE m.post_id = @PostId;", new { command.PostId }, cancellationToken: ct));
        logger.LogInformation("Engagement of post {PostId} ({Platform}) recorded.", command.PostId, command.Platform);
        return Result<PostMetrics>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<PostMetrics>>> ListAsync(Guid workspaceId, string? campaign, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<PostMetrics>>("A workspace is required.");
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<MetricsRow>(new CommandDefinition($"""
            SELECT {Columns} FROM {From}
             WHERE m.workspace_id = @workspaceId AND (@campaign::text IS NULL OR d.campaign = @campaign)
             ORDER BY p.published_at DESC NULLS LAST, m.post_id
             LIMIT 1000;
            """, new { workspaceId, campaign = string.IsNullOrWhiteSpace(campaign) ? null : campaign.Trim() }, cancellationToken: ct));
        return Result<IReadOnlyList<PostMetrics>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    internal sealed class MetricsRow
    {
        public Guid PostId { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Platform { get; init; } = "";
        public string PlatformPostId { get; init; } = "";
        public DateTime? PublishedAt { get; init; }
        public Guid? DraftId { get; init; }
        public string? Campaign { get; init; }
        public string? Variant { get; init; }
        public string? Callout { get; init; }
        public string? Tool { get; init; }
        public string? UseCase { get; init; }
        public int? Likes { get; init; }
        public int? Comments { get; init; }
        public int? Shares { get; init; }
        public int? Reach { get; init; }
        public int? Impressions { get; init; }
        public string? Note { get; init; }
        public DateTime FetchedAt { get; init; }

        public PostMetrics ToModel() => new(
            PostId, WorkspaceId, Platform, PlatformPostId, Utc(PublishedAt), DraftId, Campaign, Variant, Callout, Tool, UseCase,
            Likes, Comments, Shares, Reach, Impressions, Note, Utc(FetchedAt));
    }
}
