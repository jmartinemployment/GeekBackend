using System.Data;
using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// geek_repurposing.repurpose_workflows over Dapper. Every tenant-scoped call filters on its tenant, so another tenant's workflow
/// answers not_found. A worker's writes are compare-and-set on its lock id (and, where it matters, the step it expects): a write
/// that lost its lock changes nothing and answers lock_lost, so a worker that stopped renewing can never overwrite the one that
/// claimed after it. Clock decisions (a lease lapsing, a completion time) use the database's now(), never a caller's clock.
/// </summary>
public sealed class RepurposeWorkflowRepository(IDbConnectionFactory db, ILogger<RepurposeWorkflowRepository> logger) : IRepurposeWorkflowStore
{
    internal const string Columns = """
        id AS Id,
        tenant_id AS TenantId,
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
        completed_at AS CompletedAt
        """;

    /// <summary>The steps the media server runs. A workflow waits for the server only at one of these.</summary>
    internal static readonly IReadOnlyList<string> VpsSteps =
        [RepurposeWorkflowSteps.VpsTranscription, RepurposeWorkflowSteps.VpsFfmpegSlicing, RepurposeWorkflowSteps.ChannelQaAgent];

    private const string Interrupted =
        "Interrupted: the worker holding this workflow stopped before the step finished. The step runs again from its start.";

    private const string Released =
        "Released: the worker was stopping (a deploy) before the step finished. The step runs again from its start.";

    public async Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<RepurposeWorkflow>("A tenant is required.");
        if (SourceProblem(command) is { } problem) return Invalid<RepurposeWorkflow>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<WorkflowRow>(new CommandDefinition($"""
                INSERT INTO geek_repurposing.repurpose_workflows
                    (tenant_id, source_type, rag_project_id, rag_angle, rag_page_id, source_media_id, source_text, source_title, status, current_step)
                VALUES
                    (@tenantId, @SourceType, @RagProjectId, @RagAngle, @RagPageId, @SourceMediaId, @SourceText, @SourceTitle, 'queued', @FirstStep)
                RETURNING {Columns};
                """,
                new
                {
                    tenantId,
                    command.SourceType,
                    command.RagProjectId,
                    RagAngle = Blank(command.RagAngle) ? null : command.RagAngle!.Trim(),
                    command.RagPageId,
                    command.SourceMediaId,
                    SourceText = command.SourceType == RepurposeSourceTypes.Text ? command.SourceText : null,
                    SourceTitle = Blank(command.SourceTitle) ? null : command.SourceTitle!.Trim(),
                    FirstStep = RepurposeWorkflowSteps.FirstFor(command.SourceType),
                },
                cancellationToken: ct));
            return Result<RepurposeWorkflow>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("A workflow was refused: its tenant does not exist.");
            return NotFound<RepurposeWorkflow>("The tenant was not found.");
        }
    }

    public async Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A tenant and a workflow are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.repurpose_workflows WHERE id = @workflowId AND tenant_id = @tenantId;",
            new { tenantId, workflowId }, cancellationToken: ct));
        return row is null ? NotFound<RepurposeWorkflow>("No workflow has that id.") : Result<RepurposeWorkflow>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<IReadOnlyList<RepurposeWorkflow>>("A tenant is required.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<RepurposeWorkflow>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<WorkflowRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_repurposing.repurpose_workflows
             WHERE tenant_id = @tenantId
             ORDER BY created_at DESC, id
             LIMIT @limit;
            """,
            new { tenantId, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<RepurposeWorkflow>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<RecoverableRow>(new CommandDefinition("""
            SELECT id AS Id, tenant_id AS TenantId, status AS Status, current_step AS CurrentStep, locked_until AS LockedUntil
              FROM geek_repurposing.repurpose_workflows
             WHERE status IN ('queued', 'in_progress')
             ORDER BY created_at, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<RecoverableWorkflow>>.Success(
            rows.Select(r => new RecoverableWorkflow(r.Id, r.TenantId, r.Status, r.CurrentStep, Utc(r.LockedUntil))).ToList());
    }

    public async Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<VpsWaitRow>(new CommandDefinition("""
            SELECT id AS Id, tenant_id AS TenantId, current_step AS CurrentStep, updated_at AS UpdatedAt
              FROM geek_repurposing.repurpose_workflows
             WHERE status = 'waiting_for_vps'
             ORDER BY updated_at, id;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<VpsWait>>.Success(rows.Select(r => new VpsWait(r.Id, r.TenantId, r.CurrentStep, Utc(r.UpdatedAt))).ToList());
    }

    public async Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<WorkflowClaim>("A workflow is required.");
        if (command is null) return Invalid<WorkflowClaim>("A claim is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<WorkflowClaim>(lockProblem);
        if (LeaseProblem(command.LeaseSeconds) is { } leaseProblem) return Invalid<WorkflowClaim>(leaseProblem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // The row is locked for the decision, so two claims cannot both see it free.
        var state = await conn.QuerySingleOrDefaultAsync<ClaimState>(new CommandDefinition("""
            SELECT status AS Status,
                   locked_until AS LockedUntil,
                   (locked_until IS NULL OR locked_until < now()) AS Lapsed
              FROM geek_repurposing.repurpose_workflows
             WHERE id = @workflowId
               FOR UPDATE;
            """, new { workflowId }, tx, cancellationToken: ct));

        if (state is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<WorkflowClaim>("No workflow has that id.");
        }

        if (!RepurposeWorkflowStatuses.Claimable.Contains(state.Status))
        {
            await tx.RollbackAsync(ct);
            return Result<WorkflowClaim>.Success(new WorkflowClaim(WorkflowClaimOutcomes.NotClaimable, null, null, state.Status));
        }

        if (state.Status == RepurposeWorkflowStatuses.InProgress && !state.Lapsed)
        {
            await tx.RollbackAsync(ct);
            return Result<WorkflowClaim>.Success(new WorkflowClaim(WorkflowClaimOutcomes.Held, null, Utc(state.LockedUntil), state.Status));
        }

        if (state.Status == RepurposeWorkflowStatuses.InProgress)
        {
            var closed = await CloseOpenLogsAsync(conn, tx, workflowId, Interrupted, ct);
            logger.LogWarning("Workflow {WorkflowId} was claimed after its lease lapsed; {Closed} open step log(s) were closed as interrupted.", workflowId, closed);
        }

        var row = await conn.QuerySingleAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'in_progress',
                   worker_lock_id = @LockId,
                   locked_until = now() + @LeaseSeconds * interval '1 second'
             WHERE id = @workflowId
            RETURNING {Columns};
            """, new { workflowId, command.LockId, command.LeaseSeconds }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return Result<WorkflowClaim>.Success(new WorkflowClaim(WorkflowClaimOutcomes.Claimed, row.ToModel(), null, RepurposeWorkflowStatuses.InProgress));
    }

    public async Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<WorkflowLease>("A workflow is required.");
        if (command is null) return Invalid<WorkflowLease>("A renewal is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<WorkflowLease>(lockProblem);
        if (LeaseProblem(command.LeaseSeconds) is { } leaseProblem) return Invalid<WorkflowLease>(leaseProblem);

        await using var conn = await OpenAsync(db, ct);
        var lockedUntil = await conn.QuerySingleOrDefaultAsync<DateTime?>(new CommandDefinition("""
            UPDATE geek_repurposing.repurpose_workflows
               SET locked_until = now() + @LeaseSeconds * interval '1 second'
             WHERE id = @workflowId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
            RETURNING locked_until;
            """, new { workflowId, command.LockId, command.LeaseSeconds }, cancellationToken: ct));
        if (lockedUntil is { } until) return Result<WorkflowLease>.Success(new WorkflowLease(Utc(until)));

        var state = await ReadStateAsync(conn, null, workflowId, null, ct);
        return state is null ? NotFound<WorkflowLease>("No workflow has that id.") : LockLost<WorkflowLease>();
    }

    public async Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A workflow is required.");
        if (command is null) return Invalid<RepurposeWorkflow>("An advance is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<RepurposeWorkflow>(lockProblem);
        if (LeaseProblem(command.LeaseSeconds) is { } leaseProblem) return Invalid<RepurposeWorkflow>(leaseProblem);
        if (!IsStep(command.FromStep) || !IsStep(command.ToStep)) return Invalid<RepurposeWorkflow>("Both steps must be workflow steps.");
        if (command.ToStep is RepurposeWorkflowSteps.Pending or RepurposeWorkflowSteps.Done)
            return Invalid<RepurposeWorkflow>("A workflow reaches done only by completing with its drafts.");
        if (RepurposeWorkflowSteps.Position(command.ToStep) <= RepurposeWorkflowSteps.Position(command.FromStep))
            return Invalid<RepurposeWorkflow>("A workflow only moves forward.");
        if (OutputsProblem(command.ContentBrief, command.EditorialOutputs, command.VideoOutputs, command.QaReport) is { } outputProblem)
            return Invalid<RepurposeWorkflow>(outputProblem);
        if (command.DerivedMediaIds is { } ids && ids.Any(id => id == Guid.Empty))
            return Invalid<RepurposeWorkflow>("A derived media id cannot be empty.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET current_step = @ToStep,
                   locked_until = now() + @LeaseSeconds * interval '1 second',
                   content_brief = COALESCE(@ContentBrief::jsonb, content_brief),
                   editorial_outputs = COALESCE(@EditorialOutputs::jsonb, editorial_outputs),
                   video_outputs = COALESCE(@VideoOutputs::jsonb, video_outputs),
                   qa_report = COALESCE(@QaReport::jsonb, qa_report),
                   derived_media_ids = COALESCE(@DerivedMediaIds::uuid[], derived_media_ids)
             WHERE id = @workflowId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
               AND current_step = @FromStep
            RETURNING {Columns};
            """,
            new
            {
                workflowId,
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
        if (row is not null) return Result<RepurposeWorkflow>.Success(row.ToModel());

        return Unwritten<RepurposeWorkflow>(await ReadStateAsync(conn, null, workflowId, null, ct), command.LockId, command.FromStep);
    }

    public async Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A workflow is required.");
        if (command is null) return Invalid<RepurposeWorkflow>("A step is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<RepurposeWorkflow>(lockProblem);
        if (!VpsSteps.Contains(command.Step))
            return Invalid<RepurposeWorkflow>($"A workflow waits for the media server only at {string.Join(", ", VpsSteps)}.");
        if (OutputsProblem(null, command.EditorialOutputs, command.VideoOutputs, command.QaReport) is { } outputProblem)
            return Invalid<RepurposeWorkflow>(outputProblem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'waiting_for_vps',
                   worker_lock_id = NULL,
                   locked_until = NULL,
                   editorial_outputs = COALESCE(@EditorialOutputs::jsonb, editorial_outputs),
                   video_outputs = COALESCE(@VideoOutputs::jsonb, video_outputs),
                   qa_report = COALESCE(@QaReport::jsonb, qa_report)
             WHERE id = @workflowId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
               AND current_step = @Step
            RETURNING {Columns};
            """,
            new
            {
                workflowId,
                command.LockId,
                command.Step,
                EditorialOutputs = JsonText(command.EditorialOutputs),
                VideoOutputs = JsonText(command.VideoOutputs),
                QaReport = JsonText(command.QaReport),
            },
            cancellationToken: ct));
        if (row is not null) return Result<RepurposeWorkflow>.Success(row.ToModel());

        return Unwritten<RepurposeWorkflow>(await ReadStateAsync(conn, null, workflowId, null, ct), command.LockId, command.Step);
    }

    public async Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A workflow is required.");
        if (command is null) return Invalid<RepurposeWorkflow>("A release is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<RepurposeWorkflow>(lockProblem);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'queued',
                   worker_lock_id = NULL,
                   locked_until = NULL
             WHERE id = @workflowId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
            RETURNING {Columns};
            """, new { workflowId, command.LockId }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            var state = await ReadStateAsync(conn, null, workflowId, null, ct);
            return state is null ? NotFound<RepurposeWorkflow>("No workflow has that id.") : LockLost<RepurposeWorkflow>();
        }

        await CloseOpenLogsAsync(conn, tx, workflowId, Released, ct);
        await tx.CommitAsync(ct);
        return Result<RepurposeWorkflow>.Success(row.ToModel());
    }

    public async Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A workflow is required.");
        if (command is null) return Invalid<RepurposeWorkflow>("A failure is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<RepurposeWorkflow>(lockProblem);
        if (!IsStep(command.FailureStep)) return Invalid<RepurposeWorkflow>("The failure step must be a workflow step.");
        if (Blank(command.Error)) return Invalid<RepurposeWorkflow>("A failure says what failed.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'failed',
                   failure_step = @FailureStep,
                   error_message = @Error,
                   worker_lock_id = NULL,
                   locked_until = NULL
             WHERE id = @workflowId
               AND status = 'in_progress'
               AND worker_lock_id = @LockId
            RETURNING {Columns};
            """, new { workflowId, command.LockId, command.FailureStep, Error = command.Error.Trim() }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            var state = await ReadStateAsync(conn, null, workflowId, null, ct);
            return state is null ? NotFound<RepurposeWorkflow>("No workflow has that id.") : LockLost<RepurposeWorkflow>();
        }

        await CloseOpenLogsAsync(conn, tx, workflowId, $"Stopped: the workflow failed at {command.FailureStep}.", ct);
        await tx.CommitAsync(ct);
        return Result<RepurposeWorkflow>.Success(row.ToModel());
    }

    public async Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A tenant and a workflow are required.");
        if (command is null) return Invalid<RepurposeWorkflow>("The media server's report is required.");
        if (!VpsSteps.Contains(command.FromStep)) return Invalid<RepurposeWorkflow>("That step is not one the media server runs.");
        if (!IsStep(command.ToStep) || command.ToStep is RepurposeWorkflowSteps.Pending or RepurposeWorkflowSteps.Done)
            return Invalid<RepurposeWorkflow>("The next step must be a step a worker runs.");
        if (RepurposeWorkflowSteps.Position(command.ToStep) < RepurposeWorkflowSteps.Position(command.FromStep))
            return Invalid<RepurposeWorkflow>("A workflow only moves forward.");
        if (command.StepLogId == Guid.Empty) return Invalid<RepurposeWorkflow>("The step's log is required.");
        if (!IsJson(command.Output)) return Invalid<RepurposeWorkflow>("The media server's output is required.");
        if (command.DurationMs is < 0) return Invalid<RepurposeWorkflow>("A duration cannot be negative.");
        if (command.DerivedMediaIds is { } ids && ids.Any(id => id == Guid.Empty))
            return Invalid<RepurposeWorkflow>("A derived media id cannot be empty.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'queued',
                   current_step = @ToStep,
                   derived_media_ids = COALESCE(@DerivedMediaIds::uuid[], derived_media_ids)
             WHERE id = @workflowId
               AND tenant_id = @tenantId
               AND status = 'waiting_for_vps'
               AND current_step = @FromStep
            RETURNING {Columns};
            """,
            new { tenantId, workflowId, command.FromStep, command.ToStep, DerivedMediaIds = command.DerivedMediaIds?.ToArray() },
            tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return NotWaiting<RepurposeWorkflow>(await ReadStateAsync(conn, null, workflowId, tenantId, ct), command.FromStep);
        }

        var logged = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_repurposing.workflow_step_logs
               SET status = 'succeeded',
                   output_payload = @Output::jsonb,
                   duration_ms = @DurationMs,
                   finished_at = now()
             WHERE id = @StepLogId
               AND workflow_id = @workflowId
               AND tenant_id = @tenantId
               AND step = @FromStep
               AND status = 'started';
            """,
            new { tenantId, workflowId, command.StepLogId, command.FromStep, Output = command.Output.GetRawText(), command.DurationMs },
            tx, cancellationToken: ct));
        if (logged != 1)
        {
            await tx.RollbackAsync(ct);
            return Conflict<RepurposeWorkflow>("The step's log is not open for this workflow and step. Nothing was written.");
        }

        await tx.CommitAsync(ct);
        return Result<RepurposeWorkflow>.Success(row.ToModel());
    }

    public async Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A tenant and a workflow are required.");
        if (command is null) return Invalid<RepurposeWorkflow>("The media server's report is required.");
        if (!VpsSteps.Contains(command.Step)) return Invalid<RepurposeWorkflow>("That step is not one the media server runs.");
        if (command.StepLogId == Guid.Empty) return Invalid<RepurposeWorkflow>("The step's log is required.");
        if (Blank(command.Error)) return Invalid<RepurposeWorkflow>("A failure says what failed.");

        var error = command.Error.Trim();
        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'failed',
                   failure_step = @Step,
                   error_message = @error
             WHERE id = @workflowId
               AND tenant_id = @tenantId
               AND status = 'waiting_for_vps'
               AND current_step = @Step
            RETURNING {Columns};
            """, new { tenantId, workflowId, command.Step, error }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            return NotWaiting<RepurposeWorkflow>(await ReadStateAsync(conn, null, workflowId, tenantId, ct), command.Step);
        }

        var logged = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_repurposing.workflow_step_logs
               SET status = 'failed',
                   error_details = @error,
                   finished_at = now()
             WHERE id = @StepLogId
               AND workflow_id = @workflowId
               AND tenant_id = @tenantId
               AND step = @Step
               AND status = 'started';
            """, new { tenantId, workflowId, command.StepLogId, command.Step, error }, tx, cancellationToken: ct));
        if (logged != 1)
        {
            await tx.RollbackAsync(ct);
            return Conflict<RepurposeWorkflow>("The step's log is not open for this workflow and step. Nothing was written.");
        }

        await tx.CommitAsync(ct);
        return Result<RepurposeWorkflow>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<IReadOnlyList<HeldPost>>("A workflow is required.");
        if (command is null) return Invalid<IReadOnlyList<HeldPost>>("A completion is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<IReadOnlyList<HeldPost>>(lockProblem);
        if (command.Posts is null || command.Posts.Count == 0) return Invalid<IReadOnlyList<HeldPost>>("A workflow completes with at least one draft.");
        for (var i = 0; i < command.Posts.Count; i++)
        {
            if (HeldPostRepository.NewPostProblem(command.Posts[i]) is { } postProblem)
                return Invalid<IReadOnlyList<HeldPost>>($"Draft {i + 1}: {postProblem}");
        }

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        // Locked for the whole completion: the drafts and the completed state are written together or not at all.
        var state = await ReadStateAsync(conn, tx, workflowId, null, ct, forUpdate: true);
        if (state is null || state.Status != RepurposeWorkflowStatuses.InProgress
            || !string.Equals(state.WorkerLockId, command.LockId, StringComparison.Ordinal)
            || state.CurrentStep != RepurposeWorkflowSteps.PlannerInsertion)
        {
            await tx.RollbackAsync(ct);
            return Unwritten<IReadOnlyList<HeldPost>>(state, command.LockId, RepurposeWorkflowSteps.PlannerInsertion);
        }

        var posts = new List<HeldPost>(command.Posts.Count);
        foreach (var post in command.Posts)
        {
            var row = await conn.QuerySingleAsync<HeldPostRepository.HeldPostRow>(new CommandDefinition($"""
                INSERT INTO geek_repurposing.held_posts
                    (tenant_id, workflow_id, platform, post_type, title, body_text, media_id, carousel_slides, hashtags, status)
                VALUES
                    (@TenantId, @workflowId, @Platform, @PostType, @Title, @BodyText, @MediaId, @CarouselSlides::jsonb, @Hashtags::jsonb, 'draft')
                RETURNING {HeldPostRepository.Columns};
                """,
                new
                {
                    state.TenantId,
                    workflowId,
                    post.Platform,
                    post.PostType,
                    Title = Blank(post.Title) ? null : post.Title!.Trim(),
                    post.BodyText,
                    post.MediaId,
                    CarouselSlides = JsonText(post.CarouselSlides),
                    Hashtags = JsonText(post.Hashtags),
                },
                tx, cancellationToken: ct));
            posts.Add(row.ToModel());
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'completed',
                   current_step = 'done',
                   completed_at = now(),
                   worker_lock_id = NULL,
                   locked_until = NULL
             WHERE id = @workflowId;
            """, new { workflowId }, tx, cancellationToken: ct));
        await tx.CommitAsync(ct);
        return Result<IReadOnlyList<HeldPost>>.Success(posts);
    }

    public async Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || mediaId == Guid.Empty) return Invalid<MediaReference>("A tenant and a media id are required.");

        await using var conn = await OpenAsync(db, ct);
        var referenced = await conn.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (
                       SELECT 1
                         FROM geek_repurposing.repurpose_workflows
                        WHERE tenant_id = @tenantId
                          AND status IN ('queued', 'waiting_for_vps', 'in_progress')
                          AND (source_media_id = @mediaId OR @mediaId = ANY (derived_media_ids)))
                OR EXISTS (
                       SELECT 1
                         FROM geek_repurposing.held_posts
                        WHERE tenant_id = @tenantId
                          AND media_id = @mediaId
                          AND status IN ('draft', 'scheduled', 'publishing', 'failed'));
            """, new { tenantId, mediaId }, cancellationToken: ct));
        return Result<MediaReference>.Success(new MediaReference(mediaId, referenced));
    }

    /// <summary>Closes a workflow's open step logs as failed with <paramref name="reason"/>; answers how many it closed.</summary>
    private static Task<int> CloseOpenLogsAsync(NpgsqlConnection conn, IDbTransaction tx, Guid workflowId, string reason, CancellationToken ct) =>
        conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_repurposing.workflow_step_logs
               SET status = 'failed',
                   error_details = @reason,
                   finished_at = now()
             WHERE workflow_id = @workflowId
               AND status = 'started';
            """, new { workflowId, reason }, tx, cancellationToken: ct));

    private static Task<WorkflowState?> ReadStateAsync(
        NpgsqlConnection conn, IDbTransaction? tx, Guid workflowId, Guid? tenantId, CancellationToken ct, bool forUpdate = false) =>
        conn.QuerySingleOrDefaultAsync<WorkflowState>(new CommandDefinition($"""
            SELECT {WorkflowStateColumns}
              FROM geek_repurposing.repurpose_workflows
             WHERE id = @workflowId
               AND (@tenantId::uuid IS NULL OR tenant_id = @tenantId)
            {(forUpdate ? "FOR UPDATE" : "")};
            """, new { workflowId, tenantId }, tx, cancellationToken: ct));

    /// <summary>The refusal for a media server report that changed nothing.</summary>
    public async Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<RepurposeWorkflow>("A workflow is required.");
        if (command is null) return Invalid<RepurposeWorkflow>("The wait is required.");
        if (!VpsSteps.Contains(command.Step)) return Invalid<RepurposeWorkflow>("That step is not one the media server runs.");
        if (command.Since == default) return Invalid<RepurposeWorkflow>("When the wait began is required.");
        if (Blank(command.Error)) return Invalid<RepurposeWorkflow>("A failure says what failed.");

        var error = command.Error.Trim();
        var since = command.Since.ToUniversalTime();
        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkflowRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.repurpose_workflows
               SET status = 'failed',
                   failure_step = @Step,
                   error_message = @error
             WHERE id = @workflowId
               AND status = 'waiting_for_vps'
               AND current_step = @Step
               AND updated_at <= @since
            RETURNING {Columns};
            """, new { workflowId, command.Step, error, since }, tx, cancellationToken: ct));
        if (row is null)
        {
            await tx.RollbackAsync(ct);
            var state = await ReadStateAsync(conn, null, workflowId, null, ct);
            return state is { Status: RepurposeWorkflowStatuses.WaitingForVps } && state.CurrentStep == command.Step
                ? Conflict<RepurposeWorkflow>("The workflow was written after its wait began. Nothing was written.")
                : NotWaiting<RepurposeWorkflow>(state, command.Step);
        }

        // Every open log of the step: the media server's, which its report would have closed. The workflow's failure is what counts, so
        // a step with no open log still fails.
        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_repurposing.workflow_step_logs
               SET status = 'failed',
                   error_details = @error,
                   finished_at = now()
             WHERE workflow_id = @workflowId
               AND step = @Step
               AND status = 'started';
            """, new { workflowId, command.Step, error }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<RepurposeWorkflow>.Success(row.ToModel());
    }

    private static Result<T> NotWaiting<T>(WorkflowState? state, string step)
    {
        if (state is null) return NotFound<T>("No workflow has that id.");
        return Conflict<T>(state.Status == RepurposeWorkflowStatuses.WaitingForVps
            ? $"The workflow is waiting at {state.CurrentStep}, not {step}. Nothing was written."
            : $"The workflow is {state.Status}, not waiting for the media server. Nothing was written.");
    }

    /// <summary>The source rule, checked here before the database's own: the type names exactly the source that is given.</summary>
    internal static string? SourceProblem(CreateRepurposeWorkflowCommand? command)
    {
        if (command is null) return "A workflow is required.";
        if (!RepurposeSourceTypes.All.Contains(command.SourceType))
            return $"The source type is one of {string.Join(", ", RepurposeSourceTypes.All)}.";

        var hasProject = command.RagProjectId is { } project && project != Guid.Empty;
        var hasMedia = command.SourceMediaId is { } media && media != Guid.Empty;
        var hasText = !Blank(command.SourceText);
        if (command.RagProjectId == Guid.Empty || command.SourceMediaId == Guid.Empty || command.RagPageId == Guid.Empty) return "An id cannot be empty.";

        var given = command.SourceType switch
        {
            RepurposeSourceTypes.RagProject => hasProject && !hasMedia && !hasText,
            RepurposeSourceTypes.Video => hasMedia && !hasProject && !hasText,
            _ => hasText && !hasProject && !hasMedia,
        };
        if (!given) return $"A {command.SourceType} workflow names its own source and no other.";
        if (!Blank(command.RagAngle) && command.SourceType != RepurposeSourceTypes.RagProject)
            return "An angle is given only for an indexed project.";
        if (command.RagPageId is not null && command.SourceType != RepurposeSourceTypes.RagProject)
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
        public Guid TenantId { get; init; }
        public string CurrentStep { get; init; } = "";
        public DateTime UpdatedAt { get; init; }
    }

    private sealed class RecoverableRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
        public string Status { get; init; } = "";
        public string CurrentStep { get; init; } = "";
        public DateTime? LockedUntil { get; init; }
    }

    internal sealed class WorkflowRow
    {
        public Guid Id { get; init; }
        public Guid TenantId { get; init; }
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

        public RepurposeWorkflow ToModel() => new(
            Id, TenantId, SourceType, RagProjectId, RagAngle, RagPageId, SourceMediaId, SourceText, SourceTitle, Status, CurrentStep,
            ParseJson(ContentBrief), ParseJson(EditorialOutputs), ParseJson(VideoOutputs), ParseJson(QaReport),
            DerivedMediaIds, FailureStep, ErrorMessage, WorkerLockId, Utc(LockedUntil), Utc(CreatedAt), Utc(UpdatedAt), Utc(CompletedAt));
    }
}
