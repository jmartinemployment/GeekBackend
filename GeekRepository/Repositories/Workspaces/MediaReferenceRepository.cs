using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// What still needs a file on the media server. One query reads every run that names the file as its source or among its cuts, every
/// draft and every post that holds it; <see cref="StagedMediaUse.From"/> decides from those which still need it. The staging rule asks
/// this for one file before it deletes it, and the Media Server page asks it for every staged file, so the page's reasons are the rule's.
/// </summary>
public sealed class MediaReferenceRepository(IDbConnectionFactory db) : IMediaReferenceStore
{
    /// <summary>The workspace's files still on staging, newest first.</summary>
    /// <summary>The post states that let a draft's file go: every state but those holding media and those under way (published and not sent).</summary>
    public static readonly string[] DoneStatuses = [.. PostStatuses.All.Except(PostStatuses.HoldingMedia).Except(PostStatuses.UnderWay)];

    internal const string StagedSql = """
        SELECT id AS Id,
               library_name AS LibraryName
          FROM content_creator.media
         WHERE workspace_id = @workspaceId
           AND staging_deleted_at IS NULL
         ORDER BY recorded_at DESC, id;
        """;

    /// <summary>
    /// Three selects, read in order into <see cref="RunRow"/>, <see cref="DraftRow"/> and <see cref="PostRow"/>: every run that names one
    /// of the files as its source or among its cuts, every draft and every post that holds one, whatever their state.
    /// </summary>
    internal const string UsesSql = """
        SELECT m.id AS MediaId,
               r.id AS RunId,
               r.status AS Status
          FROM unnest(@mediaIds::uuid[]) AS m (id)
          JOIN content_creator.agent_runs r
            ON r.workspace_id = @workspaceId
           AND (r.source_media_id = m.id OR m.id = ANY (r.derived_media_ids))
         ORDER BY r.created_at, r.id;

        SELECT m.id AS MediaId,
               d.id AS DraftId,
               d.platform AS Platform,
               d.post_type AS PostType,
               d.title AS Title,
               -- An Ad's picture is needed while its draft is there: it is drawn again for each account the Ad is posted to.
               d.picture_media_id IS DISTINCT FROM m.id AND EXISTS (
                   SELECT 1
                     FROM geek_publishing.posts p
                    WHERE p.draft_id = d.id
                      AND p.status = ANY (@done::text[])) AS Done
          FROM unnest(@mediaIds::uuid[]) AS m (id)
          JOIN content_creator.agent_run_drafts d
            ON d.workspace_id = @workspaceId
           AND (d.media_id = m.id OR d.picture_media_id = m.id OR (d.slide_media_ids IS NOT NULL AND d.slide_media_ids ? m.id::text))
         ORDER BY d.created_at, d.id;

        SELECT m.id AS MediaId,
               p.id AS PostId,
               p.platform AS Platform,
               p.post_type AS PostType,
               p.status AS Status,
               p.scheduled_for AS ScheduledFor
          FROM unnest(@mediaIds::uuid[]) AS m (id)
          JOIN geek_publishing.posts p
            ON p.workspace_id = @workspaceId
           AND (p.media_id = m.id OR (p.slide_media_ids IS NOT NULL AND p.slide_media_ids ? m.id::text))
         ORDER BY p.scheduled_for, p.id;

        SELECT l.media_id AS MediaId,
               l.colour AS Colour
          FROM geek_workspaces.workspace_logos l
         WHERE l.workspace_id = @workspaceId
           AND l.media_id = ANY (@mediaIds)
         ORDER BY l.colour;
        """;

    public async Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<MediaReference>("A workspace and a media id are required.");

        await using var conn = await OpenAsync(db, ct);
        var uses = await ReadUsesAsync(conn, workspaceId, [mediaId], ct);
        return Result<MediaReference>.Success(uses.Of(mediaId, libraryName: null).ToReference());
    }

    public async Task<Result<IReadOnlyList<StagedMediaUse>>> ListStagedUsesAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<StagedMediaUse>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var staged = (await conn.QueryAsync<StagedRow>(new CommandDefinition(StagedSql, new { workspaceId }, cancellationToken: ct))).ToList();
        if (staged.Count == 0) return Result<IReadOnlyList<StagedMediaUse>>.Success([]);

        var uses = await ReadUsesAsync(conn, workspaceId, staged.Select(file => file.Id).ToArray(), ct);
        IReadOnlyList<StagedMediaUse> answer = staged.Select(file => uses.Of(file.Id, file.LibraryName)).ToList();
        return Result<IReadOnlyList<StagedMediaUse>>.Success(answer);
    }

    /// <summary>Every run, draft and post of the workspace that names one of the files, whatever its state.</summary>
    private static async Task<Uses> ReadUsesAsync(NpgsqlConnection conn, Guid workspaceId, Guid[] mediaIds, CancellationToken ct)
    {
        using var grid = await conn.QueryMultipleAsync(new CommandDefinition(
            UsesSql, new { workspaceId, mediaIds, done = DoneStatuses }, cancellationToken: ct));

        var runs = (await grid.ReadAsync<RunRow>()).ToList();
        var drafts = (await grid.ReadAsync<DraftRow>()).ToList();
        var posts = (await grid.ReadAsync<PostRow>()).ToList();
        var logos = (await grid.ReadAsync<LogoRow>()).ToList();
        return new Uses(runs, drafts, posts, logos);
    }

    private sealed record Uses(IReadOnlyList<RunRow> Runs, IReadOnlyList<DraftRow> Drafts, IReadOnlyList<PostRow> Posts, IReadOnlyList<LogoRow> Logos)
    {
        public StagedMediaUse Of(Guid mediaId, string? libraryName) => StagedMediaUse.From(
            mediaId,
            libraryName,
            Runs.Where(row => row.MediaId == mediaId).Select(row => new MediaRunUse(row.RunId, row.Status)).ToList(),
            Drafts.Where(row => row.MediaId == mediaId)
                .Select(row => new MediaDraftUse(row.DraftId, row.Platform, row.PostType, row.Title, row.Done)).ToList(),
            Posts.Where(row => row.MediaId == mediaId)
                .Select(row => new MediaPostUse(row.PostId, row.Platform, row.PostType, row.Status, Utc(row.ScheduledFor))).ToList(),
            Logos.Where(row => row.MediaId == mediaId).Select(row => row.Colour).ToList());
    }

    internal sealed class StagedRow
    {
        public Guid Id { get; init; }
        public string? LibraryName { get; init; }
    }

    internal sealed class RunRow
    {
        public Guid MediaId { get; init; }
        public Guid RunId { get; init; }
        public string Status { get; init; } = "";
    }

    internal sealed class DraftRow
    {
        public Guid MediaId { get; init; }
        public Guid DraftId { get; init; }
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public string? Title { get; init; }
        public bool Done { get; init; }
    }

    internal sealed class LogoRow
    {
        public Guid MediaId { get; init; }
        public string Colour { get; init; } = "";
    }

    internal sealed class PostRow
    {
        public Guid MediaId { get; init; }
        public Guid PostId { get; init; }
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public string Status { get; init; } = "";
        public DateTime ScheduledFor { get; init; }
    }
}
