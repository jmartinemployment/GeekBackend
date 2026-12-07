using Dapper;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.ContentCreator.MultiAgent;

/// <summary>
/// content_creator.agent_run_drafts over Dapper, one workspace at a time: the pieces runs wrote, read, edited and deleted here. Drafts
/// are written only by a run's completion (<see cref="AgentRunRepository.CompleteWithDraftsAsync"/>). Publishing copies a draft into a
/// post, so an edit never reaches a post already scheduled; a draft with a post under way is not deleted, and its row is locked before
/// it is checked, so a post scheduled from it at the same moment either lands first and refuses the delete, or finds the draft gone.
/// </summary>
public sealed class AgentRunDraftRepository(IDbConnectionFactory db, ILogger<AgentRunDraftRepository> logger) : IAgentRunDraftStore
{
    internal const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        run_id AS RunId,
        method AS Method,
        platform AS Platform,
        post_type AS PostType,
        title AS Title,
        body_text AS BodyText,
        media_id AS MediaId,
        carousel_slides::text AS CarouselSlides,
        hashtags::text AS Hashtags,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt,
        link_url AS LinkUrl,
        graphic::text AS Graphic,
        picture_media_id AS PictureMediaId
        """;

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<AgentRunDraft>>("A workspace is required.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<AgentRunDraft>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<DraftRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM content_creator.agent_run_drafts
             WHERE workspace_id = @workspaceId
             ORDER BY created_at DESC, id
             LIMIT @limit;
            """, new { workspaceId, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<AgentRunDraft>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<AgentRunDraft>("A workspace and a draft are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await ReadAsync(conn, null, workspaceId, draftId, lockRow: false, ct);
        return row is null ? NotFound<AgentRunDraft>("No draft has that id.") : Result<AgentRunDraft>.Success(row.ToModel());
    }

    public async Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<AgentRunDraft>("A workspace and a draft are required.");
        if (command is null) return Invalid<AgentRunDraft>("An edit is required.");
        if (Blank(command.BodyText)) return Invalid<AgentRunDraft>("A draft's text is required.");
        if (command.BodyText.Contains('\0')) return Invalid<AgentRunDraft>("A draft's text cannot hold a NUL character.");
        if (TitleProblem(command.Title) is { } titleProblem) return Invalid<AgentRunDraft>(titleProblem);
        if (command.CarouselSlides is { } slides && IsJson(slides) && !IsJsonArray(slides))
            return Invalid<AgentRunDraft>("A carousel's slides are a JSON array.");
        if (command.Hashtags is { } tags && IsJson(tags) && PostHashtags.Problem(tags) is { } tagProblem)
            return Invalid<AgentRunDraft>(tagProblem);
        if (command.PdfMediaId == Guid.Empty) return Invalid<AgentRunDraft>("A PDF's id cannot be empty.");
        if (command.PdfMediaId is not null && !(command.CarouselSlides is { } drawnFrom && IsJsonArray(drawnFrom)))
            return Invalid<AgentRunDraft>("A carousel's PDF is drawn from its slides, so it comes with them.");

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            var row = await conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition($"""
                UPDATE content_creator.agent_run_drafts
                   SET title = @Title,
                       body_text = @BodyText,
                       carousel_slides = COALESCE(@CarouselSlides::jsonb, carousel_slides),
                       hashtags = COALESCE(@Hashtags::jsonb, hashtags),
                       media_id = COALESCE(@PdfMediaId::uuid, media_id)
                 WHERE id = @draftId
                   AND workspace_id = @workspaceId
                   AND (@CarouselSlides::jsonb IS NULL OR post_type = 'carousel_pdf')
                   AND (@Hashtags::jsonb IS NULL OR (post_type = 'authority_post' AND platform = 'linkedin'))
                   AND (post_type <> 'graphic' OR (title IS NOT DISTINCT FROM @Title AND body_text = @BodyText))
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    draftId,
                    Title = Blank(command.Title) ? null : command.Title!.Trim(),
                    command.BodyText,
                    CarouselSlides = JsonText(command.CarouselSlides),
                    Hashtags = JsonText(command.Hashtags),
                    command.PdfMediaId,
                },
                tx, cancellationToken: ct));
            if (row is null)
            {
                await tx.RollbackAsync(ct);
                var current = await ReadAsync(conn, null, workspaceId, draftId, lockRow: false, ct);
                if (current is null) return NotFound<AgentRunDraft>("No draft has that id.");
                if (current.PostType == PostTypes.Graphic) return Invalid<AgentRunDraft>(PostTypes.GraphicWordsAreDrawn);
                return Invalid<AgentRunDraft>(command.CarouselSlides is { } sent && IsJson(sent) ? "Only a carousel has slides." : "Only a LinkedIn post has hashtags.");
            }

            // The PDF GeekAPI drew from the edited slides is marked stored in the write that has the draft name it (media-library.md, 1b).
            if (command.PdfMediaId is { } pdf && !await MarkDrawnFileStoredAsync(conn, tx, workspaceId, pdf, MediaFileKinds.Pdf, row.RunId, ct))
            {
                await tx.RollbackAsync(ct);
                return Conflict<AgentRunDraft>("The carousel's PDF is not one drawn for this draft and waiting for it. Nothing was written.");
            }

            await tx.CommitAsync(ct);
            return Result<AgentRunDraft>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A draft edit was refused by a check: constraint {Constraint}.", ex.ConstraintName);
            return Invalid<AgentRunDraft>("The edit was refused by the database.");
        }
    }

    public async Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<AgentRunDraft>("A workspace and a draft are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        // Locked first: a post being scheduled from this draft holds a key-share lock on it until it commits, so this waits for it and
        // then sees it below; one scheduled after this commits finds the draft gone.
        var draft = await ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct);
        if (draft is null) return NotFound<AgentRunDraft>("No draft has that id.");

        var underWay = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int
              FROM geek_publishing.posts
             WHERE draft_id = @draftId
               AND status IN ('scheduled', 'publishing');
            """, new { draftId }, tx, cancellationToken: ct));
        if (underWay > 0)
            return Conflict<AgentRunDraft>(underWay == 1
                ? "A post from this draft is scheduled or being sent. Unschedule it before deleting the draft."
                : $"{underWay} posts from this draft are scheduled or being sent. Unschedule them before deleting the draft.");

        await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM content_creator.agent_run_drafts WHERE id = @draftId AND workspace_id = @workspaceId;",
            new { workspaceId, draftId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        // The draft as it was, so GeekAPI can run the staging rule for the file it named.
        return Result<AgentRunDraft>.Success(draft.ToModel());
    }

    /// <summary>
    /// Marks a file GeekAPI drew stored (a carousel's PDF, a graphic's picture), inside the transaction that writes the draft naming it:
    /// only a file of <paramref name="kind"/> GeekAPI drew (origin ai) for the draft's run (or for none, when the run is gone), recorded and
    /// not yet stored. False when no such row is waiting; the caller then rolls the draft back.
    /// </summary>
    internal static async Task<bool> MarkDrawnFileStoredAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid workspaceId, Guid mediaId, string kind, Guid? runId, CancellationToken ct) =>
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE content_creator.media
               SET stored_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @mediaId
               AND origin = 'ai'
               AND kind = @kind
               AND stored_at IS NULL
               AND run_id IS NOT DISTINCT FROM @runId::uuid;
            """, new { workspaceId, mediaId, kind, runId }, tx, cancellationToken: ct)) == 1;

    private static Task<DraftRow?> ReadAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid workspaceId, Guid draftId, bool lockRow, CancellationToken ct) =>
        conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition(
            $"SELECT {Columns} FROM content_creator.agent_run_drafts WHERE id = @draftId AND workspace_id = @workspaceId{(lockRow ? " FOR UPDATE" : "")};",
            new { workspaceId, draftId }, tx, cancellationToken: ct));

    /// <summary>A draft as a run's last step writes it, checked here before the database's own checks see it.</summary>
    public static string? NewDraftProblem(NewAgentRunDraft? draft)
    {
        if (draft is null) return "A draft is required.";
        if (!PostPlatforms.All.Contains(draft.Platform)) return $"A place is one of {string.Join(", ", PostPlatforms.All)}.";
        if (!PostTypes.All.Contains(draft.PostType)) return $"A draft's kind is one of {string.Join(", ", PostTypes.All)}.";
        if (!PostTypes.Fits(draft.PostType, draft.Platform)) return $"A {draft.PostType} is not written for {draft.Platform}.";
        if (Blank(draft.BodyText)) return "A draft's text is required.";
        if (draft.BodyText.Contains('\0')) return "A draft's text cannot hold a NUL character.";
        if (TitleProblem(draft.Title) is { } titleProblem) return titleProblem;
        var isCarousel = draft.PostType == PostTypes.CarouselPdf;
        if (isCarousel != IsJsonArray(draft.CarouselSlides))
            return isCarousel ? "A carousel's slides are a JSON array." : "Only a carousel has slides.";
        if (draft.Hashtags is { } tags && IsJson(tags))
        {
            if (!PostTypes.TakesHashtags(draft.PostType, draft.Platform)) return "Only a LinkedIn post has hashtags.";
            if (PostHashtags.Problem(tags) is { } tagProblem) return tagProblem;
        }
        if (draft.MediaId == Guid.Empty) return "A media id cannot be empty.";
        if (draft.PostType == PostTypes.ShortVideo && draft.MediaId is null) return "A Short names its file on the media server.";
        if (draft.PostType == PostTypes.CarouselPdf && draft.MediaId is null) return "A carousel names its PDF on the media server.";
        if (draft.PostType == PostTypes.Graphic && draft.MediaId is null) return "A graphic names its file on the media server.";
        if (PostLinks.Problem(draft.LinkUrl) is { } linkProblem) return linkProblem;
        return null;
    }

    internal static string? TitleProblem(string? title)
    {
        if (title is null) return null;
        if (title.Trim().Length > 255) return "A title is at most 255 characters.";
        if (HasControl(title)) return "A title cannot hold control characters.";
        return null;
    }

    internal sealed class DraftRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid? RunId { get; init; }
        public string Method { get; init; } = "";
        public string Platform { get; init; } = "";
        public string PostType { get; init; } = "";
        public string? Title { get; init; }
        public string BodyText { get; init; } = "";
        public Guid? MediaId { get; init; }
        public string? CarouselSlides { get; init; }
        public string? Hashtags { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        public string? LinkUrl { get; init; }
        public string? Graphic { get; init; }
        public Guid? PictureMediaId { get; init; }

        public AgentRunDraft ToModel() => new(
            Id, WorkspaceId, RunId, Method, Platform, PostType, Title, BodyText, MediaId, ParseJson(CarouselSlides), ParseJson(Hashtags),
            Utc(CreatedAt), Utc(UpdatedAt), LinkUrl, ParseJson(Graphic), PictureMediaId);
    }
}
