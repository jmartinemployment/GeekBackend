using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// Whether a file on the media server is still needed, asked before its clean-up deletes it. A file is needed while an unfinished run
/// has it as its source or made it; while a draft names it and none of that draft's posts has been published or, in the demo
/// account's workspace, reached its time unsent; and while a post names it that is scheduled, being sent or failed (and so may be
/// scheduled again). A published or not sent post's file is not kept for it. The same
/// query answers whether the file has been used at all: named by any run as its source or among its cuts, or by any draft or post,
/// whatever their state; the staging rule clears only a file that has been.
/// </summary>
public sealed class MediaReferenceRepository(IDbConnectionFactory db) : IMediaReferenceStore
{
    public async Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty) return Invalid<MediaReference>("A workspace and a media id are required.");

        await using var conn = await OpenAsync(db, ct);
        var answer = await conn.QuerySingleAsync<ReferenceRow>(new CommandDefinition("""
            SELECT EXISTS (
                       SELECT 1
                         FROM content_creator.agent_runs
                        WHERE workspace_id = @workspaceId
                          AND status IN ('queued', 'waiting_for_vps', 'in_progress')
                          AND (source_media_id = @mediaId OR @mediaId = ANY (derived_media_ids)))
                OR EXISTS (
                       SELECT 1
                         FROM content_creator.agent_run_drafts d
                        WHERE d.workspace_id = @workspaceId
                          AND d.media_id = @mediaId
                          AND NOT EXISTS (
                                  SELECT 1
                                    FROM geek_publishing.posts p
                                   WHERE p.draft_id = d.id
                                     AND p.status IN ('published', 'not_sent')))
                OR EXISTS (
                       SELECT 1
                         FROM geek_publishing.posts
                        WHERE workspace_id = @workspaceId
                          AND media_id = @mediaId
                          AND status IN ('scheduled', 'publishing', 'failed')) AS Referenced,
                   EXISTS (
                       SELECT 1
                         FROM content_creator.agent_runs
                        WHERE workspace_id = @workspaceId
                          AND (source_media_id = @mediaId OR @mediaId = ANY (derived_media_ids)))
                OR EXISTS (
                       SELECT 1
                         FROM content_creator.agent_run_drafts
                        WHERE workspace_id = @workspaceId
                          AND media_id = @mediaId)
                OR EXISTS (
                       SELECT 1
                         FROM geek_publishing.posts
                        WHERE workspace_id = @workspaceId
                          AND media_id = @mediaId) AS Used;
            """, new { workspaceId, mediaId }, cancellationToken: ct));
        return Result<MediaReference>.Success(new MediaReference(mediaId, answer.Referenced, answer.Used));
    }

    internal sealed class ReferenceRow
    {
        public bool Referenced { get; init; }
        public bool Used { get; init; }
    }
}
