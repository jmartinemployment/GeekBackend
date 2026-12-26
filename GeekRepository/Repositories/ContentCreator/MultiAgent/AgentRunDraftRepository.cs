using Dapper;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using GeekRepository.Repositories.Publishing;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.ContentCreator.MultiAgent;

/// <summary>
/// content_creator.agent_run_drafts over Dapper, one workspace at a time: the pieces runs wrote, read, edited and deleted here. Drafts
/// are written only by a run's completion (<see cref="AgentRunRepository.CompleteWithDraftsAsync"/>). Publishing copies a draft into a
/// post, so an edit never reaches a post already scheduled; a draft with a post under way is not deleted, and its row is locked before
/// it is checked, so a post scheduled from it at the same moment either lands first and refuses the delete, or finds the draft gone.
/// </summary>
public sealed class AgentRunDraftRepository(IDbConnectionFactory db, ILogger<AgentRunDraftRepository> logger) : IAgentRunDraftStore, IDailyDraftStore, IDraftPublishStore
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
        picture_media_id AS PictureMediaId,
        review_state AS ReviewState,
        reviewed_at AS ReviewedAt,
        planned_for AS PlannedFor,
        post_kind AS PostKind,
        campaign AS Campaign,
        variant AS Variant,
        callout AS Callout,
        tool AS Tool,
        use_case AS UseCase,
        planned_at AS PlannedAt,
        publish_state AS PublishState,
        publish_at AS PublishAt,
        post_id AS PostId,
        publish_note AS PublishNote,
        written_for AS WrittenFor,
        validation_report::text AS ValidationReport,
        validation_content_hash AS ValidationContentHash,
        carousel_spec_json::text AS CarouselSpecJson,
        render_preflight_json::text AS RenderPreflightJson,
        source_video_project_id AS SourceVideoProjectId,
        awaiting_youtube_url AS AwaitingYouTubeUrl,
        slide_media_ids::text AS SlideMediaIds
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
        var updated = await UpdateWithAuditAsync(workspaceId, draftId, command, ct).ConfigureAwait(false);
        return updated.IsSuccess
            ? Result<AgentRunDraft>.Success(updated.Value!.Draft)
            : Result<AgentRunDraft>.Failure(updated.Error, updated.ErrorCode);
    }

    public async Task<Result<EditedDraft>> UpdateWithAuditAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<EditedDraft>("A workspace and a draft are required.");
        if (command is null) return Invalid<EditedDraft>("An edit is required.");
        if (Blank(command.BodyText)) return Invalid<EditedDraft>("A draft's text is required.");
        if (command.BodyText.Contains('\0')) return Invalid<EditedDraft>("A draft's text cannot hold a NUL character.");
        if (TitleProblem(command.Title) is { } titleProblem) return Invalid<EditedDraft>(titleProblem);
        if (command.CarouselSlides is { } slides && IsJson(slides) && !IsJsonArray(slides))
            return Invalid<EditedDraft>("A carousel's slides are a JSON array.");
        if (command.Hashtags is { } tags && IsJson(tags) && PostHashtags.Problem(tags) is { } tagProblem)
            return Invalid<EditedDraft>(tagProblem);
        if (command.PdfMediaId == Guid.Empty) return Invalid<EditedDraft>("A PDF's id cannot be empty.");
        if (command.PdfMediaId is not null && !(command.CarouselSlides is { } drawnFrom && IsJsonArray(drawnFrom)))
            return Invalid<EditedDraft>("A carousel's PDF is drawn from its slides, so it comes with them.");

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            var current = await ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct);
            if (current is null)
            {
                await tx.RollbackAsync(ct);
                return NotFound<EditedDraft>("No draft has that id.");
            }

            var normalizedTitle = Blank(command.Title) ? null : command.Title!.Trim();
            var slidesText = JsonText(command.CarouselSlides);
            var hashtagsText = JsonText(command.Hashtags);
            var carouselSpecText = JsonText(command.CarouselSpecJson);
            var renderPreflightText = JsonText(command.RenderPreflightJson);
            if ((slidesText is not null || carouselSpecText is not null) && !PostTypes.IsCarousel(current.PostType))
            {
                await tx.RollbackAsync(ct);
                return Invalid<EditedDraft>("Only a carousel has slides.");
            }
            if (hashtagsText is not null && !(current.PostType == PostTypes.AuthorityPost && current.Platform == PostPlatforms.LinkedIn))
            {
                await tx.RollbackAsync(ct);
                return Invalid<EditedDraft>("Only a LinkedIn post has hashtags.");
            }
            if (current.PostType == PostTypes.Graphic && (current.Title != normalizedTitle || current.BodyText != command.BodyText))
            {
                await tx.RollbackAsync(ct);
                return Invalid<EditedDraft>(PostTypes.GraphicWordsAreDrawn);
            }

            var contentChanged = current.Title != normalizedTitle
                || current.BodyText != command.BodyText
                || (slidesText is not null && current.CarouselSlides != slidesText)
                || (carouselSpecText is not null && current.CarouselSpecJson != carouselSpecText)
                || (command.PdfMediaId is not null && current.MediaId != command.PdfMediaId);
            var invalidatesApproval = contentChanged && current.ReviewState is DraftReviewStates.Approved or DraftReviewStates.InReview;

            var removedPostIds = new List<Guid>();
            if (invalidatesApproval)
            {
                var linkedPosts = (await conn.QueryAsync<PostRepository.PostRow>(new CommandDefinition(
                    $"SELECT {PostRepository.Columns} FROM geek_publishing.posts WHERE draft_id = @draftId AND workspace_id = @workspaceId FOR UPDATE;",
                    new { workspaceId, draftId }, tx, cancellationToken: ct))).ToList();
                foreach (var linked in linkedPosts)
                {
                    if (linked.Status == PostStatuses.Publishing
                        || (linked.Status == PostStatuses.Scheduled && linked.PreparedAt is not null))
                    {
                        await tx.RollbackAsync(ct);
                        return Conflict<EditedDraft>(EditLimits.PostRefusal(linked.ToModel()) ?? "A scheduled post for this draft is already prepared or being sent.");
                    }
                }

                var deleted = await conn.QueryAsync<Guid>(new CommandDefinition("""
                    DELETE FROM geek_publishing.posts
                     WHERE draft_id = @draftId
                       AND workspace_id = @workspaceId
                       AND status = 'scheduled'
                       AND prepared_at IS NULL
                    RETURNING id;
                    """, new { workspaceId, draftId }, tx, cancellationToken: ct));
                removedPostIds.AddRange(deleted);
            }

            var row = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                UPDATE content_creator.agent_run_drafts
                   SET title = @Title,
                       body_text = @BodyText,
                       carousel_slides = COALESCE(@CarouselSlides::jsonb, carousel_slides),
                       hashtags = COALESCE(@Hashtags::jsonb, hashtags),
                       media_id = COALESCE(@PdfMediaId::uuid, media_id),
                       validation_report = COALESCE(@ValidationReport::jsonb, validation_report),
                       validation_content_hash = COALESCE(@ValidationContentHash, validation_content_hash),
                       carousel_spec_json = COALESCE(@CarouselSpecJson::jsonb, carousel_spec_json),
                       render_preflight_json = COALESCE(@RenderPreflightJson::jsonb, render_preflight_json),
                       review_state = CASE WHEN @invalidatesApproval THEN '{DraftReviewStates.Waiting}' ELSE review_state END,
                       reviewed_at = CASE WHEN @invalidatesApproval THEN NULL ELSE reviewed_at END,
                       publish_state = CASE WHEN @invalidatesApproval THEN NULL ELSE publish_state END,
                       publish_at = CASE WHEN @invalidatesApproval THEN NULL ELSE publish_at END,
                       post_id = CASE WHEN @invalidatesApproval THEN NULL ELSE post_id END,
                       publish_note = CASE WHEN @invalidatesApproval THEN NULL ELSE publish_note END,
                       updated_at = now()
                 WHERE id = @draftId
                   AND workspace_id = @workspaceId
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    draftId,
                    Title = normalizedTitle,
                    command.BodyText,
                    CarouselSlides = slidesText,
                    Hashtags = hashtagsText,
                    command.PdfMediaId,
                    ValidationReport = JsonText(command.ValidationReport),
                    ValidationContentHash = string.IsNullOrWhiteSpace(command.ValidationContentHash) ? null : command.ValidationContentHash.Trim(),
                    CarouselSpecJson = carouselSpecText,
                    RenderPreflightJson = renderPreflightText,
                    invalidatesApproval,
                },
                tx, cancellationToken: ct));

            if (invalidatesApproval)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO geek_publishing.approval_events
                        (workspace_id, draft_id, from_state, to_state, actor_type, actor_user_id, actor_label, validation_content_hash, comment)
                    VALUES
                        (@workspaceId, @draftId, @FromState, @ToState, @ActorType, @ActorUserId, @ActorLabel, @ValidationContentHash, @Comment);
                    """,
                    new
                    {
                        workspaceId,
                        draftId,
                        FromState = current.ReviewState,
                        ToState = DraftReviewStates.Waiting,
                        ActorType = command.ActorUserId is not null ? ApprovalActorTypes.Member : ApprovalActorTypes.SystemGuardrail,
                        command.ActorUserId,
                        ActorLabel = string.IsNullOrWhiteSpace(command.ActorLabel) ? "Edit invalidation" : command.ActorLabel.Trim(),
                        ValidationContentHash = row.ValidationContentHash,
                        Comment = removedPostIds.Count > 0
                            ? "Draft edited after approval; approval invalidated and scheduled posts cancelled."
                            : "Draft edited after approval; approval invalidated.",
                    }, tx, cancellationToken: ct));
            }

            // The drawn carousel media (PDF for LinkedIn or cover JPEG for Instagram) is marked stored in the write that names it.
            var drawnKind = current.PostType == PostTypes.CarouselImages ? MediaFileKinds.Image : MediaFileKinds.Pdf;
            if (command.PdfMediaId is { } pdf && !await MarkDrawnFileStoredAsync(conn, tx, workspaceId, pdf, drawnKind, row.RunId, ct))
            {
                await tx.RollbackAsync(ct);
                return Conflict<EditedDraft>("The carousel's PDF is not one drawn for this draft and waiting for it. Nothing was written.");
            }

            await tx.CommitAsync(ct);
            return Result<EditedDraft>.Success(new EditedDraft(
                row.ToModel(),
                null,
                removedPostIds.Count > 0 ? removedPostIds[0] : null,
                removedPostIds));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A draft edit was refused by a check: constraint {Constraint}.", ex.ConstraintName);
            return Invalid<EditedDraft>("The edit was refused by the database.");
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

    public async Task<Result<AgentRunDraft>> CreateStandaloneAsync(Guid workspaceId, CreateStandaloneDraftCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<AgentRunDraft>("A workspace is required.");
        if (command is null) return Invalid<AgentRunDraft>("A draft payload is required.");

        var validationError = NewDraftProblem(new NewAgentRunDraft(
            command.Platform,
            command.PostType,
            command.Title,
            command.BodyText,
            command.MediaId,
            null,
            command.Hashtags,
            command.LinkUrl,
            command.Graphic,
            command.PictureMediaId,
            command.SlideMediaIds));
        if (validationError is not null)
            return Invalid<AgentRunDraft>(validationError);
        if (!DraftReviewStates.All.Contains(command.ReviewState))
            return Invalid<AgentRunDraft>($"A review state is one of {string.Join(", ", DraftReviewStates.All)}.");
        if (command.SourceVideoProjectId == Guid.Empty)
            return Invalid<AgentRunDraft>("A video project id cannot be empty.");

        var slideMediaJson = command.SlideMediaIds is { Count: > 0 }
            ? System.Text.Json.JsonSerializer.Serialize(command.SlideMediaIds)
            : null;

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                INSERT INTO content_creator.agent_run_drafts (
                    workspace_id, run_id, method, platform, post_type, title, body_text, media_id,
                    carousel_slides, slide_media_ids, hashtags, link_url, graphic, picture_media_id, review_state, reviewed_at,
                    validation_report, validation_content_hash, render_preflight_json,
                    source_video_project_id, awaiting_youtube_url)
                VALUES (
                    @workspaceId, NULL, '{AgentRunDraftMethods.Repurpose}', @Platform, @PostType, @Title, @BodyText, @MediaId,
                    NULL, @SlideMediaIds::jsonb, @Hashtags::jsonb, @LinkUrl, @Graphic::jsonb, @PictureMediaId, @ReviewState,
                    CASE WHEN @ReviewState = '{DraftReviewStates.Approved}' THEN now() ELSE NULL END,
                    @ValidationReport::jsonb, @ValidationContentHash, @RenderPreflightJson::jsonb,
                    @SourceVideoProjectId, @AwaitingYouTubeUrl)
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    command.Platform,
                    command.PostType,
                    Title = Blank(command.Title) ? null : command.Title!.Trim(),
                    command.BodyText,
                    command.MediaId,
                    SlideMediaIds = slideMediaJson,
                    Hashtags = JsonText(command.Hashtags),
                    LinkUrl = Blank(command.LinkUrl) ? null : command.LinkUrl!.Trim(),
                    Graphic = JsonText(command.Graphic),
                    command.PictureMediaId,
                    command.ReviewState,
                    ValidationReport = JsonText(command.ValidationReport),
                    ValidationContentHash = Blank(command.ValidationContentHash) ? null : command.ValidationContentHash!.Trim(),
                    RenderPreflightJson = JsonText(command.RenderPreflightJson),
                    command.SourceVideoProjectId,
                    command.AwaitingYouTubeUrl,
                },
                cancellationToken: ct));

            return Result<AgentRunDraft>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("Standalone draft insert was refused by check constraint {Constraint}.", ex.ConstraintName);
            return Invalid<AgentRunDraft>("The draft was refused by the database.");
        }
    }

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> ListByVideoProjectAsync(Guid workspaceId, Guid videoProjectId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || videoProjectId == Guid.Empty)
            return Invalid<IReadOnlyList<AgentRunDraft>>("A workspace and a video project are required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<DraftRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM content_creator.agent_run_drafts
             WHERE workspace_id = @workspaceId
               AND source_video_project_id = @videoProjectId
             ORDER BY created_at ASC, id ASC;
            """, new { workspaceId, videoProjectId }, cancellationToken: ct));
        return Result<IReadOnlyList<AgentRunDraft>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<AgentRunDraft>> ResolveVideoYouTubeUrlAsync(Guid workspaceId, Guid draftId, ResolveDraftYouTubeUrlCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty)
            return Invalid<AgentRunDraft>("A workspace and a draft are required.");
        if (command is null)
            return Invalid<AgentRunDraft>("A YouTube URL resolution payload is required.");
        if (command.BodyText is not null && (Blank(command.BodyText) || command.BodyText.Contains('\0')))
            return Invalid<AgentRunDraft>("A draft's text cannot be empty or contain NUL characters.");
        if (PostLinks.Problem(command.LinkUrl) is { } linkProblem)
            return Invalid<AgentRunDraft>(linkProblem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            var current = await ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct);
            if (current is null)
            {
                await tx.RollbackAsync(ct);
                return NotFound<AgentRunDraft>("No draft has that id.");
            }

            var row = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                UPDATE content_creator.agent_run_drafts
                   SET body_text = COALESCE(@BodyText, body_text),
                       link_url = COALESCE(@LinkUrl, link_url),
                       render_preflight_json = COALESCE(@RenderPreflightJson::jsonb, render_preflight_json),
                       validation_report = COALESCE(@ValidationReport::jsonb, validation_report),
                       validation_content_hash = COALESCE(@ValidationContentHash, validation_content_hash),
                       awaiting_youtube_url = @AwaitingYouTubeUrl,
                       updated_at = now()
                 WHERE id = @draftId
                   AND workspace_id = @workspaceId
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    draftId,
                    command.BodyText,
                    LinkUrl = Blank(command.LinkUrl) ? null : command.LinkUrl!.Trim(),
                    RenderPreflightJson = JsonText(command.RenderPreflightJson),
                    ValidationReport = JsonText(command.ValidationReport),
                    ValidationContentHash = Blank(command.ValidationContentHash) ? null : command.ValidationContentHash!.Trim(),
                    command.AwaitingYouTubeUrl,
                },
                tx, cancellationToken: ct));

            await tx.CommitAsync(ct);
            return Result<AgentRunDraft>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("YouTube URL resolution update was refused by check constraint {Constraint}.", ex.ConstraintName);
            return Invalid<AgentRunDraft>("The draft update was refused by the database.");
        }
    }

    /// <summary>
    /// Marks a file GeekAPI drew stored (a carousel's PDF, a graphic's picture), inside the transaction that writes the draft naming it:
    /// only a file of <paramref name="kind"/> GeekAPI drew (origin ai) for the draft's run (or for none, when the run is gone), recorded and
    /// not yet stored. False when no such row is waiting; the caller then rolls the draft back.
    /// </summary>
    // ----- Daily posts -----

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> SaveDailyAsync(Guid workspaceId, SaveDailyDraftsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<AgentRunDraft>>("A workspace is required.");
        if (DailyDraftsProblem(command) is { } problem) return Invalid<IReadOnlyList<AgentRunDraft>>(problem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var saved = new List<AgentRunDraft>(command.Drafts.Count);
        try
        {
            for (var i = 0; i < command.Drafts.Count; i++)
            {
                var draft = command.Drafts[i];
                var values = new
                {
                    workspaceId,
                    draft.Platform,
                    Title = draft.Title.Trim(),
                    draft.BodyText,
                    draft.MediaId,
                    Graphic = JsonText(draft.Graphic),
                    day = command.PlannedFor.ToDateTime(TimeOnly.MinValue),
                    postKind = command.PostKind,
                };

                // The draft written for this day and place, wherever it was moved (migration 0135): its words and graphic are replaced
                // where it stands, its time kept, and it waits for approval again. A post already scheduled from it keeps the copy it was
                // scheduled with. A row of the day with no written_for yet (written before 0135 reached every row) is this day's own.
                var row = await conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition($"""
                    UPDATE content_creator.agent_run_drafts
                       SET title = @Title,
                           body_text = @BodyText,
                           media_id = @MediaId,
                           graphic = @Graphic::jsonb,
                           post_kind = @postKind,
                           written_for = @day::date,
                           review_state = '{DraftReviewStates.Waiting}',
                           reviewed_at = NULL,
                           publish_state = NULL,
                           publish_at = NULL,
                           post_id = NULL,
                           publish_note = NULL,
                           updated_at = now()
                     WHERE id = (SELECT id
                                   FROM content_creator.agent_run_drafts
                                  WHERE workspace_id = @workspaceId
                                    AND method = '{AgentRunDraftMethods.DailyPost}'
                                    AND platform = @Platform
                                    AND (written_for = @day::date OR (written_for IS NULL AND planned_for = @day::date))
                                  ORDER BY written_for IS NULL, id
                                  LIMIT 1)
                    RETURNING {Columns};
                    """, values, tx, cancellationToken: ct));

                if (row is null)
                {
                    // A draft written for another day and moved onto this day's place holds it (ux_agent_run_drafts_daily_place): it is
                    // left as Jeff put it, and nothing is saved for this place. Its graphic is not marked stored; GeekAPI takes it back.
                    if (await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
                            SELECT count(*)::int
                              FROM content_creator.agent_run_drafts
                             WHERE workspace_id = @workspaceId
                               AND method = '{AgentRunDraftMethods.DailyPost}'
                               AND platform = @Platform
                               AND planned_for = @day::date;
                            """, values, tx, cancellationToken: ct)) > 0)
                        continue;

                    row = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                        INSERT INTO content_creator.agent_run_drafts
                            (workspace_id, run_id, method, platform, post_type, title, body_text, media_id, graphic, review_state, reviewed_at,
                             planned_for, post_kind, written_for)
                        VALUES (@workspaceId, NULL, '{AgentRunDraftMethods.DailyPost}', @Platform, '{PostTypes.Graphic}', @Title, @BodyText, @MediaId,
                                @Graphic::jsonb, '{DraftReviewStates.Waiting}', NULL, @day::date, @postKind, @day::date)
                        RETURNING {Columns};
                        """, values, tx, cancellationToken: ct));
                }

                // The graphic was drawn and recorded for no run, not yet stored; it is marked stored only here, by the write that names it.
                if (!await MarkDrawnFileStoredAsync(conn, tx, workspaceId, draft.MediaId, MediaFileKinds.Image, null, ct))
                {
                    await tx.RollbackAsync(ct);
                    return Conflict<IReadOnlyList<AgentRunDraft>>(
                        $"The {draft.Platform} graphic is not one drawn for the daily posts and waiting for its draft. Nothing was written.");
                }

                saved.Add(row.ToModel());
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            // A draft moved onto one of the day's places while the day was being saved.
            logger.LogWarning("A day's daily drafts were refused by a unique index: {Constraint}.", ex.ConstraintName);
            return Conflict<IReadOnlyList<AgentRunDraft>>(
                $"A draft was moved onto {command.PlannedFor:yyyy-MM-dd} while its daily posts were being saved, so nothing was written. Write the day again.");
        }

        await tx.CommitAsync(ct);
        return Result<IReadOnlyList<AgentRunDraft>>.Success(saved);
    }

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> SaveCampaignAsync(Guid workspaceId, SaveCampaignDraftsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<AgentRunDraft>>("A workspace is required.");
        if (CampaignLimits.Problem(command) is { } problem) return Invalid<IReadOnlyList<AgentRunDraft>>(problem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var saved = new List<AgentRunDraft>(command.Drafts.Count);
        try
        {
            foreach (var draft in command.Drafts)
            {
                var postType = string.IsNullOrWhiteSpace(draft.PostType) ? PostTypes.Graphic : draft.PostType;
                var slideMediaJson = draft.SlideMediaIds is { Count: > 0 }
                    ? System.Text.Json.JsonSerializer.Serialize(draft.SlideMediaIds)
                    : null;
                var values = new
                {
                    workspaceId,
                    draft.Platform,
                    PostType = postType,
                    Title = draft.Title.Trim(),
                    draft.BodyText,
                    draft.MediaId,
                    CarouselSlides = JsonText(draft.CarouselSlides),
                    SlideMediaIds = slideMediaJson,
                    Hashtags = JsonText(draft.Hashtags),
                    LinkUrl = Blank(draft.LinkUrl) ? null : draft.LinkUrl!.Trim(),
                    Graphic = JsonText(draft.Graphic),
                    day = command.PlannedFor.ToDateTime(TimeOnly.MinValue),
                    postKind = command.PostKind,
                    campaign = command.Campaign.Trim(),
                    draft.Variant,
                    Callout = draft.Callout.Trim(),
                    tool = command.Tool.Trim(),
                    useCase = command.UseCase.Trim(),
                    PlannedAt = draft.PlannedAt.UtcDateTime,
                };

                // The draft written for this campaign, day, place and variant, wherever it was moved (ux_agent_run_drafts_campaign_written,
                // migration 0135): its words and media are replaced where it stands, its time kept, and it waits for approval again. A
                // row with no written_for yet (written before 0135 reached every row) is this one when it stands on its slot.
                var row = await conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition($"""
                    UPDATE content_creator.agent_run_drafts
                       SET post_type = @PostType,
                           title = @Title,
                           body_text = @BodyText,
                           media_id = @MediaId,
                           carousel_slides = @CarouselSlides::jsonb,
                           slide_media_ids = @SlideMediaIds::jsonb,
                           hashtags = @Hashtags::jsonb,
                           link_url = @LinkUrl,
                           graphic = @Graphic::jsonb,
                           post_kind = @postKind,
                           callout = @Callout,
                           tool = @tool,
                           use_case = @useCase,
                           written_for = @day::date,
                           review_state = '{DraftReviewStates.Waiting}',
                           reviewed_at = NULL,
                           publish_state = NULL,
                           publish_at = NULL,
                           post_id = NULL,
                           publish_note = NULL,
                           updated_at = now()
                     WHERE id = (SELECT id
                                   FROM content_creator.agent_run_drafts
                                  WHERE workspace_id = @workspaceId
                                    AND method = '{AgentRunDraftMethods.CampaignPost}'
                                    AND campaign = @campaign
                                    AND platform = @Platform
                                    AND variant = @Variant
                                    AND (written_for = @day::date
                                         OR (written_for IS NULL AND planned_for = @day::date AND planned_at = @PlannedAt))
                                  ORDER BY written_for IS NULL, id
                                  LIMIT 1)
                    RETURNING {Columns};
                    """, values, tx, cancellationToken: ct));

                // None yet: a new draft at its slot. A slot another draft of the campaign was moved onto refuses the day
                // (ux_agent_run_drafts_campaign_slot), below.
                row ??= await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                    INSERT INTO content_creator.agent_run_drafts
                        (workspace_id, run_id, method, platform, post_type, title, body_text, media_id, carousel_slides, slide_media_ids,
                         hashtags, link_url, graphic, review_state, reviewed_at,
                         planned_for, post_kind, campaign, variant, callout, tool, use_case, planned_at, written_for)
                    VALUES (@workspaceId, NULL, '{AgentRunDraftMethods.CampaignPost}', @Platform, @PostType, @Title, @BodyText, @MediaId,
                            @CarouselSlides::jsonb, @SlideMediaIds::jsonb, @Hashtags::jsonb, @LinkUrl, @Graphic::jsonb,
                            '{DraftReviewStates.Waiting}', NULL, @day::date, @postKind, @campaign, @Variant, @Callout,
                            @tool, @useCase, @PlannedAt, @day::date)
                    RETURNING {Columns};
                    """, values, tx, cancellationToken: ct));

                var primaryKind = postType == PostTypes.CarouselPdf ? MediaFileKinds.Pdf : MediaFileKinds.Image;
                if (!await MarkDrawnFileStoredAsync(conn, tx, workspaceId, draft.MediaId, primaryKind, null, ct))
                {
                    await tx.RollbackAsync(ct);
                    return Conflict<IReadOnlyList<AgentRunDraft>>(
                        $"The {draft.Platform} {draft.Variant} media file is not one staged for the campaign and waiting for its draft. Nothing was written.");
                }

                if (draft.SlideMediaIds is { Count: > 0 })
                {
                    foreach (var slideMediaId in draft.SlideMediaIds.Distinct())
                    {
                        if (slideMediaId == draft.MediaId) continue;
                        if (!await MarkDrawnFileStoredAsync(conn, tx, workspaceId, slideMediaId, MediaFileKinds.Image, null, ct))
                        {
                            await tx.RollbackAsync(ct);
                            return Conflict<IReadOnlyList<AgentRunDraft>>(
                                $"A {draft.Platform} {draft.Variant} carousel slide image is not staged and waiting for its draft. Nothing was written.");
                        }
                    }
                }

                saved.Add(row.ToModel());
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            await tx.RollbackAsync(ct);
            return Invalid<IReadOnlyList<AgentRunDraft>>($"A campaign draft was refused by the database ({ex.ConstraintName}). Nothing was written.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(ct);
            logger.LogWarning("A campaign day was refused by a unique index: {Constraint}.", ex.ConstraintName);
            return Conflict<IReadOnlyList<AgentRunDraft>>(
                $"Another draft of campaign {command.Campaign.Trim()} stands at a slot of {command.PlannedFor:yyyy-MM-dd} for the same place, so the day's new draft could not go there. Move that draft, then write the day again. Nothing was written.");
        }

        await tx.CommitAsync(ct);
        return Result<IReadOnlyList<AgentRunDraft>>.Success(saved);
    }

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> ApproveRangeAsync(Guid workspaceId, ApproveDraftsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<AgentRunDraft>>("A workspace is required.");
        if (CampaignLimits.Problem(command) is { } problem) return Invalid<IReadOnlyList<AgentRunDraft>>(problem);

        await using var conn = await OpenAsync(db, ct);
        // Only drafts waiting for approval move: one being rewritten, stopped or already approved is left as it is.
        var rows = await conn.QueryAsync<DraftRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_run_drafts
               SET review_state = '{DraftReviewStates.Approved}',
                   reviewed_at = now(),
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND method IN ('{AgentRunDraftMethods.DailyPost}', '{AgentRunDraftMethods.CampaignPost}')
               AND review_state = '{DraftReviewStates.Waiting}'
               AND planned_for BETWEEN @from::date AND @to::date
            RETURNING {Columns};
            """,
            new { workspaceId, from = command.From.ToDateTime(TimeOnly.MinValue), to = command.To.ToDateTime(TimeOnly.MinValue) },
            cancellationToken: ct));
        return Result<IReadOnlyList<AgentRunDraft>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    // ----- The publishing of approved daily and campaign drafts (migration 0133) -----

    private const string Unsettled = $"""
        review_state = '{DraftReviewStates.Approved}'
        AND method IN ('{AgentRunDraftMethods.DailyPost}', '{AgentRunDraftMethods.CampaignPost}')
        """;

    /// <summary>
    /// An approved draft GeekAPI takes to schedule: never looked at (no state and no note), waiting for its account, or refused (its
    /// checks are run again: a check since lifted no longer holds it, and a slot since passed makes it missed). Every one of these has no
    /// post_id, so taking it (publish_state 'scheduling') keeps ck_agent_run_drafts_publish_post (only a scheduled draft names a post).
    /// One with no state but a note was unscheduled on purpose (its scheduled post removed in the Planner, or gone, see
    /// <see cref="PostGone"/>) and is never taken: it is posted again only by a person, scheduling it or moving it in the Planner.
    /// </summary>
    private const string Claimable = $"""
        ((publish_state IS NULL AND publish_note IS NULL)
           OR publish_state IN ('{DraftPublishStates.WaitingAccount}', '{DraftPublishStates.Refused}'))
        """;

    /// <summary>
    /// A draft scheduled while the post it names no longer exists (Jeff, 16 Dec 2026: Gusto's Google draft aaec17d1 named post
    /// ab60a542, gone since 13 Dec, after the draft had published on 13 Dec). It is never taken to be scheduled again: it is settled as
    /// not scheduled by <see cref="SettlePostGoneAsync"/>, which never makes a post. (Taking it as scheduling while it still named its
    /// post broke ck_agent_run_drafts_publish_post, a 500 on every look.)
    /// </summary>
    private const string PostGone = $"""
        (publish_state = '{DraftPublishStates.Scheduled}'
           AND NOT EXISTS (SELECT 1 FROM geek_publishing.posts named WHERE named.id = agent_run_drafts.post_id))
        """;

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> ListUnsettledAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<DraftRow>(new CommandDefinition($"""
            SELECT {Columns} FROM content_creator.agent_run_drafts
             WHERE {Unsettled}
               AND ({Claimable} OR {PostGone} OR publish_state = '{DraftPublishStates.Scheduling}')
             ORDER BY planned_for, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<AgentRunDraft>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<AgentRunDraft>> ClaimPublishAsync(Guid draftId, CancellationToken ct = default)
    {
        if (draftId == Guid.Empty) return Invalid<AgentRunDraft>("A draft is required.");
        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_run_drafts
               SET publish_state = '{DraftPublishStates.Scheduling}',
                   updated_at = now()
             WHERE id = @draftId
               AND {Unsettled}
               AND {Claimable}
            RETURNING {Columns};
            """, new { draftId }, cancellationToken: ct));
        return row is null
            ? Conflict<AgentRunDraft>("That draft is not an approved daily or campaign draft waiting to be scheduled or looked at again.")
            : Result<AgentRunDraft>.Success(row.ToModel());
    }

    /// <summary>What a draft settled by <see cref="SettlePostGoneAsync"/> says when a post of it was published.</summary>
    public const string PostGonePublishedNote = "It was already published {0}. Its scheduled post was removed, so it is not scheduled again.";

    /// <summary>What a draft settled by <see cref="SettlePostGoneAsync"/> says when no post of it was published.</summary>
    public const string PostGoneNote = "Its scheduled post was removed, so it is not scheduled. Nothing was sent.";

    public async Task<Result<AgentRunDraft>> SettlePostGoneAsync(Guid draftId, CancellationToken ct = default)
    {
        if (draftId == Guid.Empty) return Invalid<AgentRunDraft>("A draft is required.");
        var published = PostGonePublishedNote.Split("{0}");
        await using var conn = await OpenAsync(db, ct);
        // One compare-and-set: no longer scheduled (publish_state and post_id NULL together, as ck_agent_run_drafts_publish_post
        // asks), with a plain note that says when a post of it was published, on New York's clock. No post is made, sent or deleted.
        var row = await conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_run_drafts
               SET publish_state = NULL,
                   post_id = NULL,
                   publish_note = COALESCE(
                       (SELECT @publishedBefore
                                || to_char(p.published_at AT TIME ZONE 'America/New_York', 'Dy FMDD Mon, FMHH12:MI AM') || ' ET'
                                || @publishedAfter
                          FROM geek_publishing.posts p
                         WHERE p.draft_id = agent_run_drafts.id
                           AND p.status = 'published'
                           AND p.published_at IS NOT NULL
                         ORDER BY p.published_at DESC
                         LIMIT 1),
                       @note),
                   updated_at = now()
             WHERE id = @draftId
               AND {Unsettled}
               AND {PostGone}
            RETURNING {Columns};
            """, new { draftId, publishedBefore = published[0], publishedAfter = published[1], note = PostGoneNote }, cancellationToken: ct));
        return row is null
            ? Conflict<AgentRunDraft>("That draft is not an approved daily or campaign draft scheduled with its post gone.")
            : Result<AgentRunDraft>.Success(row.ToModel());
    }

    public async Task<Result<AgentRunDraft>> FinishPublishAsync(Guid draftId, FinishDraftPublishCommand command, CancellationToken ct = default)
    {
        if (draftId == Guid.Empty || command is null) return Invalid<AgentRunDraft>("A draft and how its scheduling ended are required.");
        if (!DraftPublishStates.Settled.Contains(command.State)) return Invalid<AgentRunDraft>($"A draft's scheduling ends {string.Join(", ", DraftPublishStates.Settled)}.");
        if ((command.State == DraftPublishStates.Scheduled) != (command.PostId is { } post && post != Guid.Empty))
            return Invalid<AgentRunDraft>("A scheduled draft names its post, and only a scheduled one does.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_run_drafts
               SET publish_state = @State,
                   publish_at = @publishAt,
                   post_id = @PostId,
                   publish_note = @note,
                   updated_at = now()
             WHERE id = @draftId
               AND publish_state = '{DraftPublishStates.Scheduling}'
            RETURNING {Columns};
            """,
            new
            {
                draftId,
                command.State,
                publishAt = command.PublishAt.UtcDateTime,
                command.PostId,
                note = string.IsNullOrWhiteSpace(command.Note) ? null : command.Note.Trim(),
            }, cancellationToken: ct));
        return row is null
            ? Conflict<AgentRunDraft>("That draft is not being scheduled, so how its scheduling ended was not recorded.")
            : Result<AgentRunDraft>.Success(row.ToModel());
    }

    public async Task<Result<AgentRunDraft>> ApproveAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<AgentRunDraft>("A workspace and a draft are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct);
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<AgentRunDraft>("No draft of yours has that id.");
        }

        if (row.ReviewState == DraftReviewStates.Approved)
        {
            await tx.RollbackAsync(ct);
            return Result<AgentRunDraft>.Success(row.ToModel());
        }

        if (row.ReviewState is not (DraftReviewStates.Waiting or DraftReviewStates.InReview))
        {
            await tx.RollbackAsync(ct);
            return Conflict<AgentRunDraft>(row.ReviewState == DraftReviewStates.Rewriting
                ? "This draft is being rewritten. Approve it once it is waiting again."
                : "This draft must be waiting or in review before approving it.");
        }

        var approved = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_run_drafts
               SET review_state = '{DraftReviewStates.Approved}',
                   reviewed_at = now(),
                   updated_at = now()
             WHERE id = @draftId
               AND workspace_id = @workspaceId
            RETURNING {Columns};
            """, new { workspaceId, draftId }, tx, cancellationToken: ct));
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO geek_publishing.approval_events
                (workspace_id, draft_id, from_state, to_state, actor_type, actor_user_id, actor_label, validation_content_hash, comment)
            VALUES
                (@workspaceId, @draftId, @FromState, @ToState, @ActorType, NULL, @ActorLabel, @ValidationContentHash, NULL);
            """,
            new
            {
                workspaceId,
                draftId,
                FromState = row.ReviewState,
                ToState = DraftReviewStates.Approved,
                ActorType = ApprovalActorTypes.Member,
                ActorLabel = "Workspace approval",
                ValidationContentHash = approved.ValidationContentHash,
            }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return Result<AgentRunDraft>.Success(approved.ToModel());
    }

    public async Task<Result<AgentRunDraft>> UpdateCaptionAsync(Guid workspaceId, Guid draftId, DailyCaptionCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<AgentRunDraft>("A workspace and a draft are required.");
        if (command is null || Blank(command.BodyText)) return Invalid<AgentRunDraft>("A caption is required.");
        if (command.BodyText.Contains('\0')) return Invalid<AgentRunDraft>("A caption cannot hold a NUL character.");

        await using var conn = await OpenAsync(db, ct);
        // Only a daily post's caption, and only while it waits: its graphic does not carry the caption, so nothing drawn goes stale.
        var row = await conn.QuerySingleOrDefaultAsync<DraftRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_run_drafts
               SET body_text = @BodyText,
                   updated_at = now()
             WHERE id = @draftId
               AND workspace_id = @workspaceId
               AND method = '{AgentRunDraftMethods.DailyPost}'
               AND review_state = '{DraftReviewStates.Waiting}'
            RETURNING {Columns};
            """, new { workspaceId, draftId, command.BodyText }, cancellationToken: ct));
        if (row is not null) return Result<AgentRunDraft>.Success(row.ToModel());

        var current = await ReadAsync(conn, null, workspaceId, draftId, lockRow: false, ct);
        if (current is null) return NotFound<AgentRunDraft>("No draft of yours has that id.");
        return Conflict<AgentRunDraft>(current.Method != AgentRunDraftMethods.DailyPost
            ? "Only a daily post's caption is changed this way."
            : "Only a caption waiting for approval is changed this way.");
    }

    // ----- A draft moved on the Planner's calendar (Jeff, 10 Dec 2026: "can you make the calendar drag and drop") -----

    /// <summary>
    /// The move, in one transaction with the draft and its post locked; the rules are <see cref="RescheduleLimits"/>'s
    /// (<see cref="RescheduleLimits.Decide"/>), which GeekAPI's tests hold. Nothing is written when any of them refuses. A revived draft
    /// comes back waiting for approval, never approved and never scheduled by the move, and a post of it that could still go out is deleted
    /// in this same write.
    /// </summary>
    public async Task<Result<RescheduledDraft>> RescheduleAsync(Guid workspaceId, Guid draftId, RescheduleDraftCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<RescheduledDraft>("A workspace and a draft are required.");
        if (RescheduleLimits.Problem(command) is { } problem) return Invalid<RescheduledDraft>(problem);
        var at = command.PlannedAt.UtcDateTime;
        var day = command.PlannedFor;

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            // Locked first: approving's pass takes a draft by a compare-and-set on this row, so it waits for the move or the move waits for it.
            var row = await ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct);
            if (row is null) return NotFound<RescheduledDraft>("No draft of yours has that id.");
            var draft = row.ToModel();
            if (RescheduleLimits.DraftRefusal(draft) is { } refusal) return refusal.Code == StoreFailureCodes.InvalidRequest
                ? Invalid<RescheduledDraft>(refusal.Words)
                : Conflict<RescheduledDraft>(refusal.Words);
            var now = Utc(await conn.ExecuteScalarAsync<DateTime>(new CommandDefinition("SELECT now();", null, tx, cancellationToken: ct)));
            if (!await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT @at > now();", new { at }, tx, cancellationToken: ct)))
                return Invalid<RescheduledDraft>("That time has passed. A draft is moved to a time still ahead.");

            // The draft's own unique key, asked first so the refusal says whose slot it is (ux_agent_run_drafts_daily_place,
            // ux_agent_run_drafts_campaign_slot); the index stands behind it.
            if (await SlotTakenAsync(conn, tx, workspaceId, row, day, at, ct)) return Conflict<RescheduledDraft>(RescheduleLimits.SlotTaken(draft, day));

            // The post the draft names, locked: the sender claims a post by a compare-and-set on its state, so it waits for this write.
            PostRepository.PostRow? post = null;
            if (draft.PostId is { } postId)
            {
                post = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition(
                    $"SELECT {PostRepository.Columns} FROM geek_publishing.posts WHERE id = @postId AND workspace_id = @workspaceId FOR UPDATE;",
                    new { workspaceId, postId }, tx, cancellationToken: ct));
                // A post that is gone (unscheduled in the Planner's list, or its account disconnected) leaves nothing to move.
                if (post is not null && post.DraftId != draftId) post = null;
            }

            var decision = RescheduleLimits.Decide(draft, post?.ToModel(), now);
            if (decision.Refusal is { } words) return decision.Code == StoreFailureCodes.InvalidRequest
                ? Invalid<RescheduledDraft>(words)
                : Conflict<RescheduledDraft>(words);

            // A failed post's draft is revived only while its account is connected: one that must be connected again would fail the
            // same way once approved again.
            if (decision.PostStatus == PostStatuses.Failed && post?.AccountId is { } failedAccountId
                && await NeedsReconnectAsync(conn, tx, workspaceId, failedAccountId, ct) is { } platform)
                return Conflict<RescheduledDraft>(
                    $"Reconnect the {PlatformWords(platform)} account in Accounts first, then move the draft.");

            PostRepository.PostRow? moved = null;
            Guid? removed = null;
            if (decision.PostStep == MovePostStep.Move && post is not null)
            {
                if (post.AccountId is { } accountId && await AccessEndsBeforeAsync(conn, tx, workspaceId, accountId, at, ct) is { } ends)
                    return Invalid<RescheduledDraft>(
                        $"The account's access ends {ends:yyyy-MM-dd HH:mm} UTC and {post.Platform} gave no way to renew it, so its post cannot go out then. Choose a time before that, or connect the account again.");

                // Compare-and-set on the post's state: the sender takes a post only at the time it reads here, so a timer armed for
                // the old time takes nothing and the post goes out once, at the new one.
                moved = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
                    UPDATE geek_publishing.posts
                       SET scheduled_for = @at
                     WHERE id = @Id
                       AND workspace_id = @workspaceId
                       AND status = 'scheduled'
                       AND prepared_at IS NULL
                    RETURNING {PostRepository.Columns};
                    """, new { workspaceId, post.Id, at }, tx, cancellationToken: ct));
                if (moved is null) return Conflict<RescheduledDraft>("Its post changed while it was being moved, so nothing was moved. Try again.");
            }
            else if (decision.PostStep == MovePostStep.Delete && post is not null)
            {
                // The draft is revived, so the post it named never goes out: deleted as the Planner's list unschedules a post, by a
                // compare-and-set on the state it was read in. A post the sender took a moment ago is not deleted, and nothing is moved.
                removed = await conn.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
                    DELETE FROM geek_publishing.posts
                     WHERE id = @Id
                       AND workspace_id = @workspaceId
                       AND status = @PostStatus
                    RETURNING id;
                    """, new { workspaceId, post.Id, decision.PostStatus }, tx, cancellationToken: ct));
                if (removed is null) return Conflict<RescheduledDraft>("Its post changed while the draft was being moved, so nothing was moved. Try again.");
            }

            var (review, state, publishAt, newPostId, note) = decision.Revives
                ? RescheduleLimits.Revived()
                : WithReview(draft.ReviewState, RescheduleLimits.PublishingAfterMove(draft, command.PlannedAt, moved?.Id, command.MovedPostNote));
            var after = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                UPDATE content_creator.agent_run_drafts
                   SET planned_for = @plannedFor::date,
                       planned_at = @at,
                       review_state = @review,
                       reviewed_at = CASE WHEN @revives THEN NULL ELSE reviewed_at END,
                       publish_state = @state,
                       publish_at = @publishAt,
                       post_id = @newPostId,
                       publish_note = @note,
                       updated_at = now()
                 WHERE id = @draftId
                   AND workspace_id = @workspaceId
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    draftId,
                    plannedFor = day.ToDateTime(TimeOnly.MinValue),
                    at,
                    review,
                    revives = decision.Revives,
                    state,
                    publishAt = publishAt?.UtcDateTime,
                    newPostId,
                    note,
                }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return Result<RescheduledDraft>.Success(new RescheduledDraft(after.ToModel(), moved?.ToModel(), removed));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<RescheduledDraft>("Another draft already holds that slot, so this one was not moved.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A draft move was refused by a check: constraint {Constraint}.", ex.ConstraintName);
            return Invalid<RescheduledDraft>("The move was refused by the database. Nothing was moved.");
        }
    }

    private static (string Review, string? State, DateTimeOffset? PublishAt, Guid? PostId, string? Note) WithReview(
        string review, (string? State, DateTimeOffset? PublishAt, Guid? PostId, string? Note) publishing) =>
        (review, publishing.State, publishing.PublishAt, publishing.PostId, publishing.Note);

    // ----- A draft's words edited in the Planner (Jeff, 10 Dec 2026: "Can we change the Calendar to allow edits") -----

    /// <summary>
    /// The edit, in one transaction with the draft and its post locked; the rules are <see cref="EditLimits"/>'s, which GeekAPI's tests
    /// hold. The draft keeps its time, its day, its review and its publishing; a post still scheduled from it takes the same words and
    /// graphic in the same write, by a compare-and-set on its state, so it goes out as edited. Nothing is written when any rule refuses.
    /// </summary>
    public async Task<Result<EditedDraft>> EditAsync(Guid workspaceId, Guid draftId, EditDraftCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty) return Invalid<EditedDraft>("A workspace and a draft are required.");
        if (EditLimits.Problem(command) is { } problem) return Invalid<EditedDraft>(problem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        try
        {
            // Locked first, as a move locks it: approving's pass and a move wait for the edit, or the edit waits for them.
            var row = await ReadAsync(conn, tx, workspaceId, draftId, lockRow: true, ct);
            if (row is null) return NotFound<EditedDraft>("No draft of yours has that id.");
            var draft = row.ToModel();
            if (draft.UpdatedAt != command.ExpectedUpdatedAt)
                return Conflict<EditedDraft>("The draft changed while it was being edited, so nothing was changed. Open it again and make the edit again.");
            if (EditLimits.DraftRefusal(draft) is { } refusal) return refusal.Code == StoreFailureCodes.InvalidRequest
                ? Invalid<EditedDraft>(refusal.Words)
                : Conflict<EditedDraft>(refusal.Words);
            if ((command.Callout is not null) != (draft.Method == AgentRunDraftMethods.CampaignPost))
                return Invalid<EditedDraft>("A campaign draft is edited with its callout, and only a campaign draft has one.");

            var invalidatesApproval = draft.ReviewState is DraftReviewStates.Approved or DraftReviewStates.InReview;
            var removedPostIds = new List<Guid>();
            if (draft.PostId is { } postId)
            {
                var post = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition(
                    $"SELECT {PostRepository.Columns} FROM geek_publishing.posts WHERE id = @postId AND workspace_id = @workspaceId FOR UPDATE;",
                    new { workspaceId, postId }, tx, cancellationToken: ct));
                if (post is not null && post.DraftId == draftId)
                {
                    if (EditLimits.PostRefusal(post.ToModel()) is { } cannot) return Conflict<EditedDraft>(cannot);
                }
            }

            if (invalidatesApproval)
            {
                var linkedPosts = (await conn.QueryAsync<PostRepository.PostRow>(new CommandDefinition(
                    $"SELECT {PostRepository.Columns} FROM geek_publishing.posts WHERE draft_id = @draftId AND workspace_id = @workspaceId FOR UPDATE;",
                    new { workspaceId, draftId }, tx, cancellationToken: ct))).ToList();
                foreach (var linked in linkedPosts)
                {
                    if (EditLimits.PostRefusal(linked.ToModel()) is { } cannot) return Conflict<EditedDraft>(cannot);
                }

                // Deterministic Edit-Invalidates-Approval: cancel/delete any un-sent scheduled post atomically so unapproved text can never publish.
                // A failed post goes too, as a move deletes it when it revives the draft.
                var deleted = await conn.QueryAsync<Guid>(new CommandDefinition("""
                    DELETE FROM geek_publishing.posts
                     WHERE draft_id = @draftId
                       AND workspace_id = @workspaceId
                       AND ((status = 'scheduled' AND prepared_at IS NULL) OR status = 'failed')
                    RETURNING id;
                    """, new { workspaceId, draftId }, tx, cancellationToken: ct));
                removedPostIds.AddRange(deleted);
            }

            var after = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                UPDATE content_creator.agent_run_drafts
                   SET title = @Title,
                       body_text = @BodyText,
                       callout = COALESCE(@Callout, callout),
                       media_id = COALESCE(@MediaId::uuid, media_id),
                       graphic = COALESCE(@Graphic::jsonb, graphic),
                       validation_report = COALESCE(@ValidationReport::jsonb, validation_report),
                       validation_content_hash = COALESCE(@ValidationContentHash, validation_content_hash),
                       review_state = CASE WHEN @invalidatesApproval THEN '{DraftReviewStates.Waiting}' ELSE review_state END,
                       reviewed_at = CASE WHEN @invalidatesApproval THEN NULL ELSE reviewed_at END,
                       publish_state = CASE WHEN @invalidatesApproval THEN NULL ELSE publish_state END,
                       publish_at = CASE WHEN @invalidatesApproval THEN NULL ELSE publish_at END,
                       post_id = CASE WHEN @invalidatesApproval THEN NULL ELSE post_id END,
                       publish_note = CASE WHEN @invalidatesApproval THEN NULL ELSE publish_note END,
                       updated_at = now()
                 WHERE id = @draftId
                   AND workspace_id = @workspaceId
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    draftId,
                    Title = command.Title!.Trim(),
                    command.BodyText,
                    Callout = command.Callout?.Trim(),
                    command.MediaId,
                    Graphic = JsonText(command.Graphic),
                    ValidationReport = JsonText(command.ValidationReport),
                    ValidationContentHash = string.IsNullOrWhiteSpace(command.ValidationContentHash) ? null : command.ValidationContentHash.Trim(),
                    invalidatesApproval,
                }, tx, cancellationToken: ct));

            if (invalidatesApproval)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO geek_publishing.approval_events
                        (workspace_id, draft_id, from_state, to_state, actor_type, actor_user_id, actor_label, validation_content_hash, comment)
                    VALUES
                        (@workspaceId, @draftId, @FromState, @ToState, @ActorType, @ActorUserId, @ActorLabel, @ValidationContentHash, @Comment);
                    """,
                    new
                    {
                        workspaceId,
                        draftId,
                        FromState = draft.ReviewState,
                        ToState = DraftReviewStates.Waiting,
                        ActorType = command.ActorUserId is not null ? ApprovalActorTypes.Member : ApprovalActorTypes.SystemGuardrail,
                        command.ActorUserId,
                        ActorLabel = string.IsNullOrWhiteSpace(command.ActorLabel) ? "Edit invalidation" : command.ActorLabel.Trim(),
                        ValidationContentHash = after.ValidationContentHash,
                        Comment = removedPostIds.Count > 0
                            ? "Draft edited after approval; approval invalidated and scheduled post cancelled."
                            : "Draft edited after approval; approval invalidated.",
                    }, tx, cancellationToken: ct));
            }

            // A graphic drawn again was recorded for no run, not yet stored; it is marked stored only here, by the write that names it.
            if (command.MediaId is { } mediaId && !await MarkDrawnFileStoredAsync(conn, tx, workspaceId, mediaId, MediaFileKinds.Image, null, ct))
                return Conflict<EditedDraft>("The new graphic is not one drawn for this draft and waiting for it. Nothing was changed.");

            await tx.CommitAsync(ct);
            return Result<EditedDraft>.Success(new EditedDraft(
                after.ToModel(),
                null,
                removedPostIds.Count > 0 ? removedPostIds[0] : null,
                removedPostIds));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A draft edit was refused by a check: constraint {Constraint}.", ex.ConstraintName);
            return Invalid<EditedDraft>("The edit was refused by the database. Nothing was changed.");
        }
    }

    /// <summary>
    /// Whether another draft holds the slot the draft is moved to, by the draft's own unique key (<see cref="RescheduleLimits.HoldsSlot"/>):
    /// a daily draft's is its place on its day, a campaign draft's its campaign, place and instant.
    /// </summary>
    private static async Task<bool> SlotTakenAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid workspaceId, DraftRow draft, DateOnly day, DateTime at, CancellationToken ct)
    {
        var daily = draft.Method == AgentRunDraftMethods.DailyPost;
        return await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int
              FROM content_creator.agent_run_drafts
             WHERE workspace_id = @workspaceId
               AND id <> @Id
               AND platform = @Platform
               AND method = @Method
               AND (@daily AND planned_for = @plannedFor::date
                    OR NOT @daily AND campaign = @Campaign AND planned_at = @at);
            """,
            new { workspaceId, draft.Id, draft.Platform, draft.Method, daily, plannedFor = day.ToDateTime(TimeOnly.MinValue), draft.Campaign, at },
            tx, cancellationToken: ct)) > 0;
    }

    /// <summary>When the account's access ends before <paramref name="at"/> and cannot be renewed, that end; otherwise null.</summary>
    private static async Task<DateTimeOffset?> AccessEndsBeforeAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid workspaceId, Guid accountId, DateTime at, CancellationToken ct)
    {
        var account = await conn.QuerySingleOrDefaultAsync<AccessRow>(new CommandDefinition("""
            SELECT refresh_token IS NOT NULL AS Renewable, access_expires_at AS AccessExpiresAt
              FROM geek_publishing.social_accounts
             WHERE id = @accountId AND workspace_id = @workspaceId
               FOR SHARE;
            """, new { workspaceId, accountId }, tx, cancellationToken: ct));
        return account is { Renewable: false } && Utc(account.AccessExpiresAt) is { } ends && new DateTimeOffset(at, TimeSpan.Zero) >= ends ? ends : null;
    }

    /// <summary>The account's platform when it must be connected again (needs_reconnect), or null when it is connected or gone.</summary>
    private static async Task<string?> NeedsReconnectAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid workspaceId, Guid accountId, CancellationToken ct)
    {
        var account = await conn.QuerySingleOrDefaultAsync<AccountStateRow>(new CommandDefinition("""
            SELECT platform AS Platform, status AS Status
              FROM geek_publishing.social_accounts
             WHERE id = @accountId AND workspace_id = @workspaceId
               FOR SHARE;
            """, new { workspaceId, accountId }, tx, cancellationToken: ct));
        return account is not null && account.Status != SocialAccountStatuses.Connected ? account.Platform : null;
    }

    private static string PlatformWords(string platform) => SocialAccountPlatforms.Network(platform) switch
    {
        PostPlatforms.LinkedIn => "LinkedIn",
        PostPlatforms.Facebook => "Facebook",
        PostPlatforms.Instagram => "Instagram",
        PostPlatforms.YouTube => "YouTube",
        PostPlatforms.GoogleBusiness => "Google Business Profile",
        PostPlatforms.Threads => "Threads",
        var other => other,
    };

    private sealed class AccountStateRow
    {
        public string Platform { get; init; } = "";
        public string Status { get; init; } = "";
    }

    private sealed class AccessRow
    {
        public bool Renewable { get; init; }
        public DateTime? AccessExpiresAt { get; init; }
    }

    /// <summary>Why a day's daily drafts cannot be saved, or null when they can be.</summary>
    public static string? DailyDraftsProblem(SaveDailyDraftsCommand? command)
    {
        if (command is null) return "A day's daily drafts are required.";
        if (!DailyPostKinds.All.Contains(command.PostKind)) return $"A daily post's kind is one of {string.Join(", ", DailyPostKinds.All)}.";
        if (command.Drafts is null || command.Drafts.Count == 0) return "A day is saved with at least one draft.";
        var places = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < command.Drafts.Count; i++)
        {
            var draft = command.Drafts[i];
            if (draft is null) return $"Draft {i + 1} is missing.";
            if (!DailyPostPlaces.All.Contains(draft.Platform))
                return $"Draft {i + 1}: a daily post is written for one of {string.Join(", ", DailyPostPlaces.All)}.";
            if (!places.Add(draft.Platform)) return $"Draft {i + 1}: a day has one daily post for {draft.Platform}.";
            if (Blank(draft.Title)) return $"Draft {i + 1}: a daily post's headline is required.";
            if (TitleProblem(draft.Title) is { } titleProblem) return $"Draft {i + 1}: {titleProblem}";
            if (Blank(draft.BodyText)) return $"Draft {i + 1}: a daily post's caption is required.";
            if (draft.BodyText.Contains('\0')) return $"Draft {i + 1}: a caption cannot hold a NUL character.";
            // No text-only daily post on any place: each is a graphic with its file on the media server.
            if (draft.MediaId == Guid.Empty) return $"Draft {i + 1}: a daily post names its graphic on the media server.";
        }

        return null;
    }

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
        var isCarousel = PostTypes.IsCarousel(draft.PostType);
        if (!isCarousel)
        {
            if ((draft.CarouselSlides is { } nonCarouselSlides && IsJson(nonCarouselSlides)) || draft.SlideMediaIds is { Count: > 0 })
                return "Only a carousel has slides.";
        }
        else
        {
            if (draft.CarouselSlides is { } cs && IsJson(cs) && !IsJsonArray(cs))
                return "A carousel's slides are a JSON array.";
            if (draft.PostType == PostTypes.CarouselPdf)
            {
                if (!IsJsonArray(draft.CarouselSlides) && draft.MediaId is null)
                    return "A carousel names its PDF on the media server.";
            }
            else if (draft.PostType == PostTypes.CarouselImages)
            {
                if (draft.SlideMediaIds is { Count: > 0 } slideIds)
                {
                    if (slideIds.Count is < 2 or > 10)
                        return "A photo carousel takes 2 to 10 slide images.";
                    if (slideIds.Any(id => id == Guid.Empty))
                        return "Every carousel slide media id must be a non-empty UUID.";
                }
                else if (!IsJsonArray(draft.CarouselSlides))
                {
                    return "A carousel requires 2 to 10 slide images or slide text.";
                }
            }
        }
        if (draft.Hashtags is { } tags && IsJson(tags))
        {
            if (!PostTypes.TakesHashtags(draft.PostType, draft.Platform)) return "Only a LinkedIn post has hashtags.";
            if (PostHashtags.Problem(tags) is { } tagProblem) return tagProblem;
        }
        if (draft.MediaId == Guid.Empty) return "A media id cannot be empty.";
        if (draft.PostType == PostTypes.ShortVideo && draft.MediaId is null) return "A Short names its file on the media server.";
        if (draft.PostType == PostTypes.VideoLongForm && draft.MediaId is null) return "A YouTube video names its file on the media server.";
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
        public string ReviewState { get; init; } = DraftReviewStates.Approved;
        public DateTime? ReviewedAt { get; init; }
        /// <summary>A date column, which Npgsql reads as a DateOnly.</summary>
        public DateOnly? PlannedFor { get; init; }
        public string? PostKind { get; init; }
        public string? Campaign { get; init; }
        public string? Variant { get; init; }
        public string? Callout { get; init; }
        public string? Tool { get; init; }
        public string? UseCase { get; init; }
        public DateTime? PlannedAt { get; init; }
        public string? PublishState { get; init; }
        public DateTime? PublishAt { get; init; }
        public Guid? PostId { get; init; }
        public string? PublishNote { get; init; }
        /// <summary>A date column, which Npgsql reads as a DateOnly.</summary>
        public DateOnly? WrittenFor { get; init; }
        public string? ValidationReport { get; init; }
        public string? ValidationContentHash { get; init; }
        public string? CarouselSpecJson { get; init; }
        public string? RenderPreflightJson { get; init; }
        public Guid? SourceVideoProjectId { get; init; }
        public bool AwaitingYouTubeUrl { get; init; }
        public string? SlideMediaIds { get; init; }

        public AgentRunDraft ToModel() => new(
            Id, WorkspaceId, RunId, Method, Platform, PostType, Title, BodyText, MediaId, ParseJson(CarouselSlides), ParseJson(Hashtags),
            Utc(CreatedAt), Utc(UpdatedAt), LinkUrl, ParseJson(Graphic), PictureMediaId, ReviewState, Utc(ReviewedAt),
            PlannedFor, PostKind, Campaign, Variant, Callout, Tool, UseCase, Utc(PlannedAt), PublishState, Utc(PublishAt), PostId, PublishNote,
            WrittenFor, ParseJson(ValidationReport), ValidationContentHash, ParseJson(CarouselSpecJson), ParseJson(RenderPreflightJson),
            SourceVideoProjectId, AwaitingYouTubeUrl, ParseGuidList(SlideMediaIds));

        private static IReadOnlyList<Guid>? ParseGuidList(string? json) =>
            string.IsNullOrWhiteSpace(json) ? null : System.Text.Json.JsonSerializer.Deserialize<List<Guid>>(json);
    }
}
