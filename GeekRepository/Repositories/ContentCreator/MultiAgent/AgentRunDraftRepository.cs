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
        publish_note AS PublishNote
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
    // ----- Daily posts -----

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> SaveDailyAsync(Guid workspaceId, SaveDailyDraftsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<AgentRunDraft>>("A workspace is required.");
        if (DailyDraftsProblem(command) is { } problem) return Invalid<IReadOnlyList<AgentRunDraft>>(problem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var saved = new List<AgentRunDraft>(command.Drafts.Count);
        for (var i = 0; i < command.Drafts.Count; i++)
        {
            var draft = command.Drafts[i];
            // One daily draft for each place on each day (ux_agent_run_drafts_daily_place): a day written again replaces its drafts,
            // which wait for approval again. A post already scheduled from a replaced draft keeps the copy it was scheduled with.
            var row = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                INSERT INTO content_creator.agent_run_drafts
                    (workspace_id, run_id, method, platform, post_type, title, body_text, media_id, graphic, review_state, reviewed_at,
                     planned_for, post_kind)
                VALUES (@workspaceId, NULL, '{AgentRunDraftMethods.DailyPost}', @Platform, '{PostTypes.Graphic}', @Title, @BodyText, @MediaId,
                        @Graphic::jsonb, '{DraftReviewStates.Waiting}', NULL, @plannedFor::date, @postKind)
                ON CONFLICT (workspace_id, planned_for, platform) WHERE method = '{AgentRunDraftMethods.DailyPost}'
                DO UPDATE SET title = EXCLUDED.title,
                              body_text = EXCLUDED.body_text,
                              media_id = EXCLUDED.media_id,
                              graphic = EXCLUDED.graphic,
                              post_kind = EXCLUDED.post_kind,
                              review_state = EXCLUDED.review_state,
                              reviewed_at = NULL,
                              publish_state = NULL,
                              publish_at = NULL,
                              post_id = NULL,
                              publish_note = NULL,
                              updated_at = now()
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    draft.Platform,
                    Title = draft.Title.Trim(),
                    draft.BodyText,
                    draft.MediaId,
                    Graphic = JsonText(draft.Graphic),
                    plannedFor = command.PlannedFor.ToDateTime(TimeOnly.MinValue),
                    postKind = command.PostKind,
                },
                tx, cancellationToken: ct));

            // The graphic was drawn and recorded for no run, not yet stored; it is marked stored only here, by the write that names it.
            if (!await MarkDrawnFileStoredAsync(conn, tx, workspaceId, draft.MediaId, MediaFileKinds.Image, null, ct))
            {
                await tx.RollbackAsync(ct);
                return Conflict<IReadOnlyList<AgentRunDraft>>(
                    $"The {draft.Platform} graphic is not one drawn for the daily posts and waiting for its draft. Nothing was written.");
            }

            saved.Add(row.ToModel());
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
                // One campaign draft for each place at each slot of a campaign (ux_agent_run_drafts_campaign_slot): a day written again
                // replaces its drafts, which wait for approval again.
                var row = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                    INSERT INTO content_creator.agent_run_drafts
                        (workspace_id, run_id, method, platform, post_type, title, body_text, media_id, graphic, review_state, reviewed_at,
                         planned_for, post_kind, campaign, variant, callout, tool, use_case, planned_at)
                    VALUES (@workspaceId, NULL, '{AgentRunDraftMethods.CampaignPost}', @Platform, '{PostTypes.Graphic}', @Title, @BodyText, @MediaId,
                            @Graphic::jsonb, '{DraftReviewStates.Waiting}', NULL, @plannedFor::date, @postKind, @campaign, @Variant, @Callout,
                            @tool, @useCase, @PlannedAt)
                    ON CONFLICT (workspace_id, campaign, planned_at, platform) WHERE method = '{AgentRunDraftMethods.CampaignPost}'
                    DO UPDATE SET title = EXCLUDED.title,
                                  body_text = EXCLUDED.body_text,
                                  media_id = EXCLUDED.media_id,
                                  graphic = EXCLUDED.graphic,
                                  planned_for = EXCLUDED.planned_for,
                                  post_kind = EXCLUDED.post_kind,
                                  variant = EXCLUDED.variant,
                                  callout = EXCLUDED.callout,
                                  tool = EXCLUDED.tool,
                                  use_case = EXCLUDED.use_case,
                                  review_state = EXCLUDED.review_state,
                                  reviewed_at = NULL,
                                  publish_state = NULL,
                                  publish_at = NULL,
                                  post_id = NULL,
                                  publish_note = NULL,
                                  updated_at = now()
                    RETURNING {Columns};
                    """,
                    new
                    {
                        workspaceId,
                        draft.Platform,
                        Title = draft.Title.Trim(),
                        draft.BodyText,
                        draft.MediaId,
                        Graphic = JsonText(draft.Graphic),
                        plannedFor = command.PlannedFor.ToDateTime(TimeOnly.MinValue),
                        postKind = command.PostKind,
                        campaign = command.Campaign.Trim(),
                        draft.Variant,
                        Callout = draft.Callout.Trim(),
                        tool = command.Tool.Trim(),
                        useCase = command.UseCase.Trim(),
                        PlannedAt = draft.PlannedAt.UtcDateTime,
                    },
                    tx, cancellationToken: ct));

                if (!await MarkDrawnFileStoredAsync(conn, tx, workspaceId, draft.MediaId, MediaFileKinds.Image, null, ct))
                {
                    await tx.RollbackAsync(ct);
                    return Conflict<IReadOnlyList<AgentRunDraft>>(
                        $"The {draft.Platform} {draft.Variant} graphic is not one drawn for the campaign and waiting for its draft. Nothing was written.");
                }

                saved.Add(row.ToModel());
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            await tx.RollbackAsync(ct);
            return Invalid<IReadOnlyList<AgentRunDraft>>($"A campaign draft was refused by the database ({ex.ConstraintName}). Nothing was written.");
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

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> ListUnsettledAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<DraftRow>(new CommandDefinition($"""
            SELECT {Columns} FROM content_creator.agent_run_drafts
             WHERE {Unsettled}
               AND (publish_state IS NULL OR publish_state IN ('{DraftPublishStates.WaitingAccount}', '{DraftPublishStates.Scheduling}'))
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
               AND (publish_state IS NULL OR publish_state = '{DraftPublishStates.WaitingAccount}')
            RETURNING {Columns};
            """, new { draftId }, cancellationToken: ct));
        return row is null
            ? Conflict<AgentRunDraft>("That draft is not an approved daily or campaign draft waiting to be scheduled.")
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

        if (row.ReviewState != DraftReviewStates.Waiting)
        {
            await tx.RollbackAsync(ct);
            return Conflict<AgentRunDraft>(row.ReviewState == DraftReviewStates.Rewriting
                ? "This draft is being rewritten. Approve it once it is waiting again."
                : "This draft was stopped by its checks. Write it again before approving it.");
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
    /// The move, in one transaction with the draft and its post locked; the rules are <see cref="RescheduleLimits"/>'s, which GeekAPI's
    /// tests hold. Nothing is written when any of them refuses.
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
            if (!await conn.ExecuteScalarAsync<bool>(new CommandDefinition("SELECT @at > now();", new { at }, tx, cancellationToken: ct)))
                return Invalid<RescheduledDraft>("That time has passed. A draft is moved to a time still ahead.");

            // The draft's own unique key, asked first so the refusal says whose slot it is (ux_agent_run_drafts_daily_place,
            // ux_agent_run_drafts_campaign_slot); the index stands behind it.
            if (await SlotTakenAsync(conn, tx, workspaceId, row, day, at, ct)) return Conflict<RescheduledDraft>(RescheduleLimits.SlotTaken(draft, day));

            PostRepository.PostRow? moved = null;
            if (draft.PublishState == DraftPublishStates.Scheduled && draft.PostId is { } postId)
            {
                var post = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition(
                    $"SELECT {PostRepository.Columns} FROM geek_publishing.posts WHERE id = @postId AND workspace_id = @workspaceId FOR UPDATE;",
                    new { workspaceId, postId }, tx, cancellationToken: ct));
                // A post that is gone (unscheduled in the Planner's list, or its account disconnected) leaves nothing to move: the draft
                // waits at its new time and approving's pass schedules it again.
                if (post is not null && post.DraftId == draftId)
                {
                    if (RescheduleLimits.PostRefusal(post.ToModel()) is { } cannot) return Conflict<RescheduledDraft>(cannot);
                    if (post.AccountId is { } accountId && await AccessEndsBeforeAsync(conn, tx, workspaceId, accountId, at, ct) is { } ends)
                        return Invalid<RescheduledDraft>(
                            $"The account's access ends {ends:yyyy-MM-dd HH:mm} UTC and {post.Platform} gave no way to renew it, so its post cannot go out then. Choose a time before that, or connect the account again.");

                    // Compare-and-set on the post's state: the sender takes a post only at the time it reads here, so a timer armed for
                    // the old time takes nothing and the post goes out once, at the new one.
                    moved = await conn.QuerySingleOrDefaultAsync<PostRepository.PostRow>(new CommandDefinition($"""
                        UPDATE geek_publishing.posts
                           SET scheduled_for = @at
                         WHERE id = @postId
                           AND workspace_id = @workspaceId
                           AND status = 'scheduled'
                           AND prepared_at IS NULL
                        RETURNING {PostRepository.Columns};
                        """, new { workspaceId, postId, at }, tx, cancellationToken: ct));
                    if (moved is null) return Conflict<RescheduledDraft>("Its post changed while it was being moved, so nothing was moved. Try again.");
                }
            }

            var (state, publishAt, newPostId, note) = RescheduleLimits.PublishingAfterMove(draft, command.PlannedAt, moved?.Id, command.MovedPostNote);
            var after = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                UPDATE content_creator.agent_run_drafts
                   SET planned_for = @plannedFor::date,
                       planned_at = @at,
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
                    state,
                    publishAt = publishAt?.UtcDateTime,
                    newPostId,
                    note,
                }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return Result<RescheduledDraft>.Success(new RescheduledDraft(after.ToModel(), moved?.ToModel()));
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

        public AgentRunDraft ToModel() => new(
            Id, WorkspaceId, RunId, Method, Platform, PostType, Title, BodyText, MediaId, ParseJson(CarouselSlides), ParseJson(Hashtags),
            Utc(CreatedAt), Utc(UpdatedAt), LinkUrl, ParseJson(Graphic), PictureMediaId, ReviewState, Utc(ReviewedAt),
            PlannedFor, PostKind, Campaign, Variant, Callout, Tool, UseCase, Utc(PlannedAt), PublishState, Utc(PublishAt), PostId, PublishNote);
    }
}
