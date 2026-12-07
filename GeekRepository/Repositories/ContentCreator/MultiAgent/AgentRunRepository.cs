using System.Data;
using System.Text.Json;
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
/// content_creator.agent_runs over Dapper. Every workspace-scoped call filters on its workspace, so another workspace's run
/// answers not_found. A worker's writes are compare-and-set on its lock id (and, where it matters, the step it expects): a write
/// that lost its lock changes nothing and answers lock_lost, so a worker that stopped renewing can never overwrite the one that
/// claimed after it. Clock decisions (a lease lapsing, a completion time) use the database's now(), never a caller's clock.
/// </summary>
public sealed class AgentRunRepository(IDbConnectionFactory db, ILogger<AgentRunRepository> logger) : IAgentRunStore
{
    internal const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        method AS Method,
        source_type AS SourceType,
        rag_project_id AS RagProjectId,
        rag_angle AS RagAngle,
        rag_page_id AS RagPageId,
        source_media_id AS SourceMediaId,
        source_text AS SourceText,
        source_title AS SourceTitle,
        status AS Status,
        current_step AS CurrentStep,
        content_brief::text AS ContentBrief,
        editorial_outputs::text AS EditorialOutputs,
        video_outputs::text AS VideoOutputs,
        qa_report::text AS QaReport,
        derived_media_ids AS DerivedMediaIds,
        failure_step AS FailureStep,
        error_message AS ErrorMessage,
        worker_lock_id AS WorkerLockId,
        locked_until AS LockedUntil,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt,
        completed_at AS CompletedAt,
        pieces::text AS Pieces
        """;

    /// <summary>The steps the media server runs. A run waits for the server only at one of these.</summary>
    internal static readonly IReadOnlyList<string> VpsSteps =
        [AgentRunSteps.VpsTranscription, AgentRunSteps.VpsFfmpegSlicing, AgentRunSteps.ChannelQaAgent];

    private const string Interrupted =
        "Interrupted: the worker holding this run stopped before the step finished. The step runs again from its start.";

    private const string Released =
        "Released: the worker was stopping (a deploy) before the step finished. The step runs again from its start.";

    public async Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<AgentRun>("A workspace is required.");
        if (SourceProblem(command) is { } problem) return Invalid<AgentRun>(problem);
        if (command.Pieces is { } sent && sent.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined))
            return Invalid<AgentRun>("A run's pieces are a JSON object.");

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<AgentRunRow>(new CommandDefinition($"""
                INSERT INTO content_creator.agent_runs
                    (workspace_id, method, source_type, rag_project_id, rag_angle, rag_page_id, source_media_id, source_text, source_title, status, current_step, pieces)
                VALUES
                    (@workspaceId, @Method, @SourceType, @RagProjectId, @RagAngle, @RagPageId, @SourceMediaId, @SourceText, @SourceTitle, 'queued', @FirstStep, @Pieces::jsonb)
                RETURNING {Columns};
                """,
                new
                {
                    workspaceId,
                    command.Method,
                    command.SourceType,
                    command.RagProjectId,
                    RagAngle = Blank(command.RagAngle) ? null : command.RagAngle!.Trim(),
                    command.RagPageId,
                    command.SourceMediaId,
                    SourceText = command.SourceType == AgentRunSourceTypes.Text ? command.SourceText : null,
                    SourceTitle = Blank(command.SourceTitle) ? null : command.SourceTitle!.Trim(),
                    FirstStep = AgentRunSteps.FirstFor(command.SourceType),
                    Pieces = command.Pieces is { ValueKind: JsonValueKind.Object } pieces ? pieces.GetRawText() : null,
                },
                cancellationToken: ct));
            return Result<AgentRun>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("A run was refused: its workspace does not exist.");
            return NotFound<AgentRun>("The workspace was not found.");
        }
    }

    public async Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || runId == Guid.Empty) return Invalid<AgentRun>("A workspace and a run are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition(
            $"SELECT {Columns} FROM content_creator.agent_runs WHERE id = @runId AND workspace_id = @workspaceId;",
            new { workspaceId, runId }, cancellationToken: ct));
        return row is null ? NotFound<AgentRun>("No run has that id.") : Result<AgentRun>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<AgentRun>>("A workspace is required.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<AgentRun>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<AgentRunRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM content_creator.agent_runs
             WHERE workspace_id = @workspaceId
             ORDER BY created_at DESC, id
             LIMIT @limit;
            """,
            new { workspaceId, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<AgentRun>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<RecoverableRow>(new CommandDefinition("""
            SELECT id AS Id, workspace_id AS WorkspaceId, status AS Status, current_step AS CurrentStep, locked_until AS LockedUntil
              FROM content_creator.agent_runs
             WHERE status IN ('queued', 'in_progress')
             ORDER BY created_at, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<RecoverableAgentRun>>.Success(
            rows.Select(r => new RecoverableAgentRun(r.Id, r.WorkspaceId, r.Status, r.CurrentStep, Utc(r.LockedUntil))).ToList());
    }

    public async Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<VpsWaitRow>(new CommandDefinition("""
            SELECT id AS Id, workspace_id AS WorkspaceId, current_step AS CurrentStep, updated_at AS UpdatedAt
              FROM content_creator.agent_runs
             WHERE status = 'waiting_for_vps'
             ORDER BY updated_at, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<VpsWait>>.Success(rows.Select(r => new VpsWait(r.Id, r.WorkspaceId, r.CurrentStep, Utc(r.UpdatedAt))).ToList());
    }

    public async Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<AgentRunClaim>("A run is required.");
        if (command is null) return Invalid<AgentRunClaim>("A claim is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<AgentRunClaim>(lockProblem);
        if (LeaseProblem(command.LeaseSeconds) is { } leaseProblem) return Invalid<AgentRunClaim>(leaseProblem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // The row is locked for the decision, so two claims cannot both see it free.
        var state = await conn.QuerySingleOrDefaultAsync<ClaimState>(new CommandDefinition("""
            SELECT status AS Status,
                   locked_until AS LockedUntil,
                   (locked_until IS NULL OR locked_until < now()) AS Lapsed
              FROM content_creator.agent_runs
             WHERE id = @runId
               FOR UPDATE;
            """, new { runId }, tx, cancellationToken: ct));

        if (state is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<AgentRunClaim>("No run has that id.");
        }

        if (!AgentRunStatuses.Claimable.Contains(state.Status))
        {
            await tx.RollbackAsync(ct);
            return Result<AgentRunClaim>.Success(new AgentRunClaim(AgentRunClaimOutcomes.NotClaimable, null, null, state.Status));
        }

        if (state.Status == AgentRunStatuses.InProgress && !state.Lapsed)
        {
            await tx.RollbackAsync(ct);
            return Result<AgentRunClaim>.Success(new AgentRunClaim(AgentRunClaimOutcomes.Held, null, Utc(state.LockedUntil), state.Status));
        }

        if (state.Status == AgentRunStatuses.InProgress)
        {
            var closed = await CloseOpenLogsAsync(conn, tx, runId, Interrupted, ct);
            logger.LogWarning("Run {RunId} was claimed after its lease lapsed; {Closed} open step log(s) were closed as interrupted.", runId, closed);
        }

        var row = await conn.QuerySingleAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET status = 'in_progress',
                   worker_lock_id = @LockId,
                   locked_until = now() + @LeaseSeconds * interval '1 second'
             WHERE id = @runId
            RETURNING {Columns};
            """, new { runId, command.LockId, command.LeaseSeconds }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return Result<AgentRunClaim>.Success(new AgentRunClaim(AgentRunClaimOutcomes.Claimed, row.ToModel(), null, AgentRunStatuses.InProgress));
    }

    public async Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<AgentRun>("A run is required.");
        if (command is null) return Invalid<AgentRun>("An advance is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<AgentRun>(lockProblem);
        if (LeaseProblem(command.LeaseSeconds) is { } leaseProblem) return Invalid<AgentRun>(leaseProblem);
        if (!IsStep(command.FromStep) || !IsStep(command.ToStep)) return Invalid<AgentRun>("Both steps must be run steps.");
        if (command.ToStep is AgentRunSteps.Pending or AgentRunSteps.Done)
            return Invalid<AgentRun>("A run reaches done only by completing with its drafts.");
        if (AgentRunSteps.Position(command.ToStep) <= AgentRunSteps.Position(command.FromStep))
            return Invalid<AgentRun>("A run only moves forward.");
        if (OutputsProblem(command.ContentBrief, command.EditorialOutputs, command.VideoOutputs, command.QaReport) is { } outputProblem)
            return Invalid<AgentRun>(outputProblem);
        if (command.DerivedMediaIds is { } ids && ids.Any(id => id == Guid.Empty))
            return Invalid<AgentRun>("A derived media id cannot be empty.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET current_step = @ToStep,
                   locked_until = now() + @LeaseSeconds * interval '1 second',
                   content_brief = COALESCE(@ContentBrief::jsonb, content_brief),
                   editorial_outputs = COALESCE(@EditorialOutputs::jsonb, editorial_outputs),
                   video_outputs = COALESCE(@VideoOutputs::jsonb, video_outputs),
                   qa_report = COALESCE(@QaReport::jsonb, qa_report),
                   derived_media_ids = COALESCE(@DerivedMediaIds::uuid[], derived_media_ids)
             WHERE id = @runId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
               AND current_step = @FromStep
            RETURNING {Columns};
            """,
            new
            {
                runId,
                command.LockId,
                command.FromStep,
                command.ToStep,
                command.LeaseSeconds,
                ContentBrief = JsonText(command.ContentBrief),
                EditorialOutputs = JsonText(command.EditorialOutputs),
                VideoOutputs = JsonText(command.VideoOutputs),
                QaReport = JsonText(command.QaReport),
                DerivedMediaIds = command.DerivedMediaIds?.ToArray(),
            },
            cancellationToken: ct));
        if (row is not null) return Result<AgentRun>.Success(row.ToModel());

        return Unwritten<AgentRun>(await ReadStateAsync(conn, null, runId, null, ct), command.LockId, command.FromStep);
    }

    public async Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<AgentRun>("A run is required.");
        if (command is null) return Invalid<AgentRun>("A step is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<AgentRun>(lockProblem);
        if (!VpsSteps.Contains(command.Step))
            return Invalid<AgentRun>($"A run waits for the media server only at {string.Join(", ", VpsSteps)}.");
        if (OutputsProblem(null, command.EditorialOutputs, command.VideoOutputs, command.QaReport) is { } outputProblem)
            return Invalid<AgentRun>(outputProblem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET status = 'waiting_for_vps',
                   worker_lock_id = NULL,
                   locked_until = NULL,
                   editorial_outputs = COALESCE(@EditorialOutputs::jsonb, editorial_outputs),
                   video_outputs = COALESCE(@VideoOutputs::jsonb, video_outputs),
                   qa_report = COALESCE(@QaReport::jsonb, qa_report)
             WHERE id = @runId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
               AND current_step = @Step
            RETURNING {Columns};
            """,
            new
            {
                runId,
                command.LockId,
                command.Step,
                EditorialOutputs = JsonText(command.EditorialOutputs),
                VideoOutputs = JsonText(command.VideoOutputs),
                QaReport = JsonText(command.QaReport),
            },
            cancellationToken: ct));
        if (row is not null) return Result<AgentRun>.Success(row.ToModel());

        return Unwritten<AgentRun>(await ReadStateAsync(conn, null, runId, null, ct), command.LockId, command.Step);
    }

    public async Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<AgentRun>("A run is required.");
        if (command is null) return Invalid<AgentRun>("A release is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<AgentRun>(lockProblem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET status = 'queued',
                   worker_lock_id = NULL,
                   locked_until = NULL
             WHERE id = @runId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
            RETURNING {Columns};
            """, new { runId, command.LockId }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            var state = await ReadStateAsync(conn, null, runId, null, ct);
            return state is null ? NotFound<AgentRun>("No run has that id.") : LockLost<AgentRun>();
        }

        await CloseOpenLogsAsync(conn, tx, runId, Released, ct);
        await tx.CommitAsync(ct);
        return Result<AgentRun>.Success(row.ToModel());
    }

    public async Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<AgentRun>("A run is required.");
        if (command is null) return Invalid<AgentRun>("A failure is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<AgentRun>(lockProblem);
        if (!IsStep(command.FailureStep)) return Invalid<AgentRun>("The failure step must be a run step.");
        if (Blank(command.Error)) return Invalid<AgentRun>("A failure says what failed.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET status = 'failed',
                   failure_step = @FailureStep,
                   error_message = @Error,
                   worker_lock_id = NULL,
                   locked_until = NULL
             WHERE id = @runId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
            RETURNING {Columns};
            """, new { runId, command.LockId, command.FailureStep, Error = command.Error.Trim() }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            var state = await ReadStateAsync(conn, null, runId, null, ct);
            return state is null ? NotFound<AgentRun>("No run has that id.") : LockLost<AgentRun>();
        }

        await CloseOpenLogsAsync(conn, tx, runId, $"Stopped: the run failed at {command.FailureStep}.", ct);
        await tx.CommitAsync(ct);
        return Result<AgentRun>.Success(row.ToModel());
    }

    public async Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || runId == Guid.Empty) return Invalid<AgentRun>("A workspace and a run are required.");
        if (command is null) return Invalid<AgentRun>("The media server's report is required.");
        if (!VpsSteps.Contains(command.FromStep)) return Invalid<AgentRun>("That step is not one the media server runs.");
        if (!IsStep(command.ToStep) || command.ToStep is AgentRunSteps.Pending or AgentRunSteps.Done)
            return Invalid<AgentRun>("The next step must be a step a worker runs.");
        if (AgentRunSteps.Position(command.ToStep) < AgentRunSteps.Position(command.FromStep))
            return Invalid<AgentRun>("A run only moves forward.");
        if (command.StepLogId == Guid.Empty) return Invalid<AgentRun>("The step's log is required.");
        if (!IsJson(command.Output)) return Invalid<AgentRun>("The media server's output is required.");
        if (command.DurationMs is < 0) return Invalid<AgentRun>("A duration cannot be negative.");
        if (command.DerivedMediaIds is { } ids && ids.Any(id => id == Guid.Empty))
            return Invalid<AgentRun>("A derived media id cannot be empty.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET status = 'queued',
                   current_step = @ToStep,
                   derived_media_ids = COALESCE(@DerivedMediaIds::uuid[], derived_media_ids)
             WHERE id = @runId
               AND workspace_id = @workspaceId
               AND status = 'waiting_for_vps'
               AND current_step = @FromStep
            RETURNING {Columns};
            """,
            new { workspaceId, runId, command.FromStep, command.ToStep, DerivedMediaIds = command.DerivedMediaIds?.ToArray() },
            tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return NotWaiting<AgentRun>(await ReadStateAsync(conn, null, runId, workspaceId, ct), command.FromStep);
        }

        var logged = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE content_creator.agent_run_steps
               SET status = 'succeeded',
                   output_payload = @Output::jsonb,
                   duration_ms = @DurationMs,
                   finished_at = now()
             WHERE id = @StepLogId
               AND run_id = @runId
               AND workspace_id = @workspaceId
               AND step = @FromStep
               AND status = 'started';
            """,
            new { workspaceId, runId, command.StepLogId, command.FromStep, Output = command.Output.GetRawText(), command.DurationMs },
            tx, cancellationToken: ct));
        if (logged != 1)
        {
            await tx.RollbackAsync(ct);
            return Conflict<AgentRun>("The step's log is not open for this run and step. Nothing was written.");
        }

        await tx.CommitAsync(ct);
        return Result<AgentRun>.Success(row.ToModel());
    }

    public async Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || runId == Guid.Empty) return Invalid<AgentRun>("A workspace and a run are required.");
        if (command is null) return Invalid<AgentRun>("The media server's report is required.");
        if (!VpsSteps.Contains(command.Step)) return Invalid<AgentRun>("That step is not one the media server runs.");
        if (command.StepLogId == Guid.Empty) return Invalid<AgentRun>("The step's log is required.");
        if (Blank(command.Error)) return Invalid<AgentRun>("A failure says what failed.");

        var error = command.Error.Trim();
        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET status = 'failed',
                   failure_step = @Step,
                   error_message = @error
             WHERE id = @runId
               AND workspace_id = @workspaceId
               AND status = 'waiting_for_vps'
               AND current_step = @Step
            RETURNING {Columns};
            """, new { workspaceId, runId, command.Step, error }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return NotWaiting<AgentRun>(await ReadStateAsync(conn, null, runId, workspaceId, ct), command.Step);
        }

        var logged = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE content_creator.agent_run_steps
               SET status = 'failed',
                   error_details = @error,
                   finished_at = now()
             WHERE id = @StepLogId
               AND run_id = @runId
               AND workspace_id = @workspaceId
               AND step = @Step
               AND status = 'started';
            """, new { workspaceId, runId, command.StepLogId, command.Step, error }, tx, cancellationToken: ct));
        if (logged != 1)
        {
            await tx.RollbackAsync(ct);
            return Conflict<AgentRun>("The step's log is not open for this run and step. Nothing was written.");
        }

        await tx.CommitAsync(ct);
        return Result<AgentRun>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<IReadOnlyList<AgentRunDraft>>("A run is required.");
        if (command is null) return Invalid<IReadOnlyList<AgentRunDraft>>("A completion is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<IReadOnlyList<AgentRunDraft>>(lockProblem);
        if (command.Drafts is null || command.Drafts.Count == 0) return Invalid<IReadOnlyList<AgentRunDraft>>("A run completes with at least one draft.");
        for (var i = 0; i < command.Drafts.Count; i++)
        {
            if (AgentRunDraftRepository.NewDraftProblem(command.Drafts[i]) is { } draftProblem)
                return Invalid<IReadOnlyList<AgentRunDraft>>($"Draft {i + 1}: {draftProblem}");
        }

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Locked for the whole completion: the drafts and the completed state are written together or not at all.
        var state = await ReadStateAsync(conn, tx, runId, null, ct, forUpdate: true);
        if (state is null || state.Status != AgentRunStatuses.InProgress
            || !string.Equals(state.WorkerLockId, command.LockId, StringComparison.Ordinal)
            || state.CurrentStep != AgentRunSteps.PlannerInsertion)
        {
            await tx.RollbackAsync(ct);
            return Unwritten<IReadOnlyList<AgentRunDraft>>(state, command.LockId, AgentRunSteps.PlannerInsertion);
        }

        var drafts = new List<AgentRunDraft>(command.Drafts.Count);
        var marked = new HashSet<Guid>();
        for (var i = 0; i < command.Drafts.Count; i++)
        {
            var draft = command.Drafts[i];
            var row = await conn.QuerySingleAsync<AgentRunDraftRepository.DraftRow>(new CommandDefinition($"""
                INSERT INTO content_creator.agent_run_drafts
                    (workspace_id, run_id, method, platform, post_type, title, body_text, media_id, carousel_slides, hashtags, link_url,
                     graphic, picture_media_id)
                SELECT workspace_id, id, method, @Platform, @PostType, @Title, @BodyText, @MediaId, @CarouselSlides::jsonb, @Hashtags::jsonb, @LinkUrl,
                       @Graphic::jsonb, @PictureMediaId
                  FROM content_creator.agent_runs
                 WHERE id = @runId
                RETURNING {AgentRunDraftRepository.Columns};
                """,
                new
                {
                    runId,
                    draft.Platform,
                    draft.PostType,
                    Title = Blank(draft.Title) ? null : draft.Title!.Trim(),
                    draft.BodyText,
                    draft.MediaId,
                    CarouselSlides = JsonText(draft.CarouselSlides),
                    Hashtags = JsonText(draft.Hashtags),
                    draft.LinkUrl,
                    Graphic = JsonText(draft.Graphic),
                    draft.PictureMediaId,
                },
                tx, cancellationToken: ct));
            drafts.Add(row.ToModel());

            // A carousel's PDF and a graphic's files, drawn and uploaded for this run, are marked stored only here, in the write that has
            // their drafts name them: until then the app cannot save them, so the staging rule can never clear a file no draft names. A
            // graphic's file several drafts name (one picture at one size, on each place it goes) is marked once, by the first of them.
            if (DrawnKindOf(draft.PostType) is { } kind && marked.Add(row.MediaId!.Value)
                && !await AgentRunDraftRepository.MarkDrawnFileStoredAsync(conn, tx, row.WorkspaceId, row.MediaId!.Value, kind, runId, ct))
            {
                await tx.RollbackAsync(ct);
                return Conflict<IReadOnlyList<AgentRunDraft>>(
                    $"Draft {i + 1}'s {(kind == MediaFileKinds.Pdf ? "PDF" : "file")} is not one drawn for this run and waiting for its draft. Nothing was written.");
            }

            // An Ad's picture, kept so the Ad is drawn again for each account it is posted to, is marked stored the same way, once.
            if (row.PictureMediaId is { } picture && marked.Add(picture)
                && !await AgentRunDraftRepository.MarkDrawnFileStoredAsync(conn, tx, row.WorkspaceId, picture, MediaFileKinds.Image, runId, ct))
            {
                await tx.RollbackAsync(ct);
                return Conflict<IReadOnlyList<AgentRunDraft>>($"Draft {i + 1}'s picture is not one drawn for this run and waiting for its draft. Nothing was written.");
            }
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE content_creator.agent_runs
               SET status = 'completed',
                   current_step = 'done',
                   completed_at = now(),
                   worker_lock_id = NULL,
                   locked_until = NULL
             WHERE id = @runId;
            """, new { runId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return Result<IReadOnlyList<AgentRunDraft>>.Success(drafts);
    }

    /// <summary>The kind of file GeekAPI drew for a draft of <paramref name="postType"/> (a carousel's PDF, a graphic's picture), or null.</summary>
    private static string? DrawnKindOf(string postType) => postType switch
    {
        PostTypes.CarouselPdf => MediaFileKinds.Pdf,
        PostTypes.Graphic => MediaFileKinds.Image,
        _ => null,
    };

    /// <summary>Closes a run's open step logs as failed with <paramref name="reason"/>; answers how many it closed.</summary>
    private static Task<int> CloseOpenLogsAsync(NpgsqlConnection conn, IDbTransaction tx, Guid runId, string reason, CancellationToken ct) =>
        conn.ExecuteAsync(new CommandDefinition("""
            UPDATE content_creator.agent_run_steps
               SET status = 'failed',
                   error_details = @reason,
                   finished_at = now()
             WHERE run_id = @runId
               AND status = 'started';
            """, new { runId, reason }, tx, cancellationToken: ct));

    private static Task<RunState?> ReadStateAsync(
        NpgsqlConnection conn, IDbTransaction? tx, Guid runId, Guid? workspaceId, CancellationToken ct, bool forUpdate = false) =>
        conn.QuerySingleOrDefaultAsync<RunState>(new CommandDefinition($"""
            SELECT {RunStateColumns}
              FROM content_creator.agent_runs
             WHERE id = @runId
               AND (@workspaceId::uuid IS NULL OR workspace_id = @workspaceId)
            {(forUpdate ? "FOR UPDATE" : "")};
            """, new { runId, workspaceId }, tx, cancellationToken: ct));

    /// <summary>The refusal for a media server report that changed nothing.</summary>
    public async Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<AgentRun>("A run is required.");
        if (command is null) return Invalid<AgentRun>("The wait is required.");
        if (!VpsSteps.Contains(command.Step)) return Invalid<AgentRun>("That step is not one the media server runs.");
        if (command.Since == default) return Invalid<AgentRun>("When the wait began is required.");
        if (Blank(command.Error)) return Invalid<AgentRun>("A failure says what failed.");

        var error = command.Error.Trim();
        var since = command.Since.ToUniversalTime();
        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<AgentRunRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_runs
               SET status = 'failed',
                   failure_step = @Step,
                   error_message = @error
             WHERE id = @runId
               AND status = 'waiting_for_vps'
               AND current_step = @Step
               AND updated_at <= @since
            RETURNING {Columns};
            """, new { runId, command.Step, error, since }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            var state = await ReadStateAsync(conn, null, runId, null, ct);
            return state is { Status: AgentRunStatuses.WaitingForVps } && state.CurrentStep == command.Step
                ? Conflict<AgentRun>("The run was written after its wait began. Nothing was written.")
                : NotWaiting<AgentRun>(state, command.Step);
        }

        // Every open log of the step: the media server's, which its report would have closed. The run's failure is what counts, so
        // a step with no open log still fails.
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE content_creator.agent_run_steps
               SET status = 'failed',
                   error_details = @error,
                   finished_at = now()
             WHERE run_id = @runId
               AND step = @Step
               AND status = 'started';
            """, new { runId, command.Step, error }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<AgentRun>.Success(row.ToModel());
    }

    private static Result<T> NotWaiting<T>(RunState? state, string step)
    {
        if (state is null) return NotFound<T>("No run has that id.");
        return Conflict<T>(state.Status == AgentRunStatuses.WaitingForVps
            ? $"The run is waiting at {state.CurrentStep}, not {step}. Nothing was written."
            : $"The run is {state.Status}, not waiting for the media server. Nothing was written.");
    }

    /// <summary>The source rule, checked here before the database's own: the type names exactly the source that is given.</summary>
    internal static string? SourceProblem(CreateAgentRunCommand? command)
    {
        if (command is null) return "A run is required.";
        if (!AgentRunMethods.All.Contains(command.Method))
            return $"A run's method is one of {string.Join(", ", AgentRunMethods.All)}.";
        if (!AgentRunSourceTypes.All.Contains(command.SourceType))
            return $"The source type is one of {string.Join(", ", AgentRunSourceTypes.All)}.";

        var hasProject = command.RagProjectId is { } project && project != Guid.Empty;
        var hasMedia = command.SourceMediaId is { } media && media != Guid.Empty;
        var hasText = !Blank(command.SourceText);
        if (command.RagProjectId == Guid.Empty || command.SourceMediaId == Guid.Empty || command.RagPageId == Guid.Empty) return "An id cannot be empty.";

        var given = command.SourceType switch
        {
            AgentRunSourceTypes.RagProject => hasProject && !hasMedia && !hasText,
            AgentRunSourceTypes.Video => hasMedia && !hasProject && !hasText,
            _ => hasText && !hasProject && !hasMedia,
        };
        if (!given) return $"A {command.SourceType} run names its own source and no other.";
        if (!Blank(command.RagAngle) && command.SourceType != AgentRunSourceTypes.RagProject)
            return "An angle is given only for an indexed project.";
        if (command.RagPageId is not null && command.SourceType != AgentRunSourceTypes.RagProject)
            return "A page is given only for an indexed project.";
        if (command.SourceTitle is { Length: > 255 }) return "A title is at most 255 characters.";
        if (command.SourceTitle is { } title && HasControl(title)) return "A title cannot hold control characters.";
        if (command.SourceText is { } text && text.Contains('\0')) return "The text cannot hold a NUL character.";
        return null;
    }

    private static string? OutputsProblem(params System.Text.Json.JsonElement?[] outputs) =>
        outputs.Any(o => o is { ValueKind: not (System.Text.Json.JsonValueKind.Object or System.Text.Json.JsonValueKind.Undefined or System.Text.Json.JsonValueKind.Null) })
            ? "Each output is a JSON object."
            : null;

    private sealed class ClaimState
    {
        public string Status { get; init; } = "";
        public DateTime? LockedUntil { get; init; }
        public bool Lapsed { get; init; }
    }

    private sealed class VpsWaitRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string CurrentStep { get; init; } = "";
        public DateTime UpdatedAt { get; init; }
    }

    private sealed class RecoverableRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Status { get; init; } = "";
        public string CurrentStep { get; init; } = "";
        public DateTime? LockedUntil { get; init; }
    }

    internal sealed class AgentRunRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Method { get; init; } = "";
        public string SourceType { get; init; } = "";
        public Guid? RagProjectId { get; init; }
        public string? RagAngle { get; init; }
        public Guid? RagPageId { get; init; }
        public Guid? SourceMediaId { get; init; }
        public string? SourceText { get; init; }
        public string? SourceTitle { get; init; }
        public string Status { get; init; } = "";
        public string CurrentStep { get; init; } = "";
        public string? ContentBrief { get; init; }
        public string? EditorialOutputs { get; init; }
        public string? VideoOutputs { get; init; }
        public string? QaReport { get; init; }
        public Guid[] DerivedMediaIds { get; init; } = [];
        public string? FailureStep { get; init; }
        public string? ErrorMessage { get; init; }
        public string? WorkerLockId { get; init; }
        public DateTime? LockedUntil { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
        public string? Pieces { get; init; }

        public AgentRun ToModel() => new(
            Id, WorkspaceId, Method, SourceType, RagProjectId, RagAngle, RagPageId, SourceMediaId, SourceText, SourceTitle, Status, CurrentStep,
            ParseJson(ContentBrief), ParseJson(EditorialOutputs), ParseJson(VideoOutputs), ParseJson(QaReport),
            DerivedMediaIds, FailureStep, ErrorMessage, WorkerLockId, Utc(LockedUntil), Utc(CreatedAt), Utc(UpdatedAt), Utc(CompletedAt), ParseJson(Pieces));
    }
}
