using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// geek_repurposing.workflow_step_logs over Dapper. A log is started and finished only by the worker that holds its workflow, at
/// the workflow's current step, so a worker whose lease lapsed cannot write into the timeline of the worker that claimed after it.
/// The one exception, a media server step's log, is closed by the server's report inside the same transaction that moves the
/// workflow on (<see cref="RepurposeWorkflowRepository.ResumeAfterVpsAsync"/>).
/// </summary>
public sealed class WorkflowStepLogRepository(IDbConnectionFactory db, ILogger<WorkflowStepLogRepository> logger) : IWorkflowStepLogStore
{
    internal static string Columns(string prefix = "") => $"""
        {prefix}id AS Id,
        {prefix}seq AS Seq,
        {prefix}workflow_id AS WorkflowId,
        {prefix}tenant_id AS TenantId,
        {prefix}step AS Step,
        {prefix}agent_name AS AgentName,
        {prefix}attempt_number AS AttemptNumber,
        {prefix}status AS Status,
        {prefix}input_payload::text AS InputPayload,
        {prefix}output_payload::text AS OutputPayload,
        {prefix}qa_critique AS QaCritique,
        {prefix}tool_calls::text AS ToolCalls,
        {prefix}model_used AS ModelUsed,
        {prefix}prompt_tokens AS PromptTokens,
        {prefix}completion_tokens AS CompletionTokens,
        {prefix}duration_ms AS DurationMs,
        {prefix}error_details AS ErrorDetails,
        {prefix}started_at AS StartedAt,
        {prefix}finished_at AS FinishedAt
        """;

    public async Task<Result<WorkflowStepLog>> StartAsync(Guid workflowId, StartStepLogCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty) return Invalid<WorkflowStepLog>("A workflow is required.");
        if (command is null) return Invalid<WorkflowStepLog>("A step log is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<WorkflowStepLog>(lockProblem);
        if (!IsStep(command.Step) || command.Step is RepurposeWorkflowSteps.Pending or RepurposeWorkflowSteps.Done)
            return Invalid<WorkflowStepLog>("A log is for a step a worker runs.");
        if (Blank(command.AgentName) || command.AgentName.Length > 48 || HasControl(command.AgentName))
            return Invalid<WorkflowStepLog>("An agent name is 1 to 48 plain characters.");
        if (command.AttemptNumber < 1) return Invalid<WorkflowStepLog>("An attempt is numbered from 1.");
        if (!IsJson(command.InputPayload)) return Invalid<WorkflowStepLog>("What the agent was given is required.");
        if (command.ModelUsed is { Length: > 64 }) return Invalid<WorkflowStepLog>("A model name is at most 64 characters.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<StepLogRow>(new CommandDefinition($"""
            INSERT INTO geek_repurposing.workflow_step_logs
                (workflow_id, tenant_id, step, agent_name, attempt_number, status, input_payload, qa_critique, model_used)
            SELECT w.id, w.tenant_id, @Step, @AgentName, @AttemptNumber, 'started', @InputPayload::jsonb, @QaCritique, @ModelUsed
              FROM geek_repurposing.repurpose_workflows w
             WHERE w.id = @workflowId
               AND w.status = 'in_progress'
               AND w.worker_lock_id = @LockId
               AND w.current_step = @Step
            RETURNING {Columns()};
            """,
            new
            {
                workflowId,
                command.LockId,
                command.Step,
                AgentName = command.AgentName.Trim(),
                command.AttemptNumber,
                InputPayload = command.InputPayload.GetRawText(),
                QaCritique = Blank(command.QaCritique) ? null : command.QaCritique,
                ModelUsed = Blank(command.ModelUsed) ? null : command.ModelUsed!.Trim(),
            },
            cancellationToken: ct));
        if (row is not null) return Result<WorkflowStepLog>.Success(row.ToModel());

        var state = await conn.QuerySingleOrDefaultAsync<WorkflowState>(new CommandDefinition(
            $"SELECT {WorkflowStateColumns} FROM geek_repurposing.repurpose_workflows WHERE id = @workflowId;",
            new { workflowId }, cancellationToken: ct));
        return Unwritten<WorkflowStepLog>(state, command.LockId, command.Step);
    }

    public async Task<Result<WorkflowStepLog>> FinishAsync(Guid workflowId, Guid stepLogId, FinishStepLogCommand command, CancellationToken ct = default)
    {
        if (workflowId == Guid.Empty || stepLogId == Guid.Empty) return Invalid<WorkflowStepLog>("A workflow and a step log are required.");
        if (command is null) return Invalid<WorkflowStepLog>("A finish is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<WorkflowStepLog>(lockProblem);
        if (!WorkflowStepLogStatuses.Finished.Contains(command.Status))
            return Invalid<WorkflowStepLog>($"A log finishes as {string.Join(" or ", WorkflowStepLogStatuses.Finished)}.");
        if (!IsJsonArray(command.ToolCalls)) return Invalid<WorkflowStepLog>("The tool calls are a JSON array, empty when there were none.");
        if (command.Status == WorkflowStepLogStatuses.Failed && Blank(command.ErrorDetails))
            return Invalid<WorkflowStepLog>("A failed log says what failed.");
        if (command.Status == WorkflowStepLogStatuses.Succeeded && !Blank(command.ErrorDetails))
            return Invalid<WorkflowStepLog>("A log that succeeded carries no error.");
        if (command.PromptTokens is < 0 || command.CompletionTokens is < 0 || command.DurationMs is < 0)
            return Invalid<WorkflowStepLog>("Token counts and durations cannot be negative.");
        if (command.ModelUsed is { Length: > 64 }) return Invalid<WorkflowStepLog>("A model name is at most 64 characters.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<StepLogRow>(new CommandDefinition($"""
            UPDATE geek_repurposing.workflow_step_logs l
               SET status = @Status,
                   output_payload = @OutputPayload::jsonb,
                   tool_calls = @ToolCalls::jsonb,
                   model_used = COALESCE(@ModelUsed, l.model_used),
                   prompt_tokens = @PromptTokens,
                   completion_tokens = @CompletionTokens,
                   duration_ms = @DurationMs,
                   error_details = @ErrorDetails,
                   finished_at = now()
              FROM geek_repurposing.repurpose_workflows w
             WHERE l.id = @stepLogId
               AND l.workflow_id = @workflowId
               AND l.status = 'started'
               AND w.id = l.workflow_id
               AND w.status = 'in_progress'
               AND w.worker_lock_id = @LockId
            RETURNING {Columns("l.")};
            """,
            new
            {
                workflowId,
                stepLogId,
                command.LockId,
                command.Status,
                OutputPayload = JsonText(command.OutputPayload),
                ToolCalls = command.ToolCalls.GetRawText(),
                ModelUsed = Blank(command.ModelUsed) ? null : command.ModelUsed!.Trim(),
                command.PromptTokens,
                command.CompletionTokens,
                command.DurationMs,
                ErrorDetails = Blank(command.ErrorDetails) ? null : command.ErrorDetails!.Trim(),
            },
            cancellationToken: ct));
        if (row is not null) return Result<WorkflowStepLog>.Success(row.ToModel());

        var log = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT status FROM geek_repurposing.workflow_step_logs WHERE id = @stepLogId AND workflow_id = @workflowId;",
            new { workflowId, stepLogId }, cancellationToken: ct));
        if (log is null) return NotFound<WorkflowStepLog>("No step log of that workflow has that id.");
        if (log != WorkflowStepLogStatuses.Started) return Conflict<WorkflowStepLog>($"The log is already {log}. Nothing was written.");
        logger.LogWarning("A step log of workflow {WorkflowId} was not finished: the worker no longer holds the workflow.", workflowId);
        return LockLost<WorkflowStepLog>();
    }

    public async Task<Result<IReadOnlyList<WorkflowStepLog>>> ListAsync(
        Guid tenantId, Guid workflowId, long? afterSeq, int limit, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || workflowId == Guid.Empty) return Invalid<IReadOnlyList<WorkflowStepLog>>("A tenant and a workflow are required.");
        if (afterSeq is < 0) return Invalid<IReadOnlyList<WorkflowStepLog>>("A position cannot be negative.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<WorkflowStepLog>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var exists = await conn.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM geek_repurposing.repurpose_workflows WHERE id = @workflowId AND tenant_id = @tenantId);
            """, new { tenantId, workflowId }, cancellationToken: ct));
        if (!exists) return NotFound<IReadOnlyList<WorkflowStepLog>>("No workflow has that id.");

        var rows = await conn.QueryAsync<StepLogRow>(new CommandDefinition($"""
            SELECT {Columns()}
              FROM geek_repurposing.workflow_step_logs
             WHERE tenant_id = @tenantId
               AND workflow_id = @workflowId
               AND (@afterSeq::bigint IS NULL OR seq > @afterSeq)
             ORDER BY seq
             LIMIT @limit;
            """, new { tenantId, workflowId, afterSeq, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<WorkflowStepLog>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    internal sealed class StepLogRow
    {
        public Guid Id { get; init; }
        public long Seq { get; init; }
        public Guid WorkflowId { get; init; }
        public Guid TenantId { get; init; }
        public string Step { get; init; } = "";
        public string AgentName { get; init; } = "";
        public short AttemptNumber { get; init; }
        public string Status { get; init; } = "";
        public string InputPayload { get; init; } = "";
        public string? OutputPayload { get; init; }
        public string? QaCritique { get; init; }
        public string ToolCalls { get; init; } = "";
        public string? ModelUsed { get; init; }
        public int? PromptTokens { get; init; }
        public int? CompletionTokens { get; init; }
        public int? DurationMs { get; init; }
        public string? ErrorDetails { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime? FinishedAt { get; init; }

        public WorkflowStepLog ToModel() => new(
            Id, Seq, WorkflowId, TenantId, Step, AgentName, AttemptNumber, Status, ParseRequiredJson(InputPayload), ParseJson(OutputPayload),
            QaCritique, ParseRequiredJson(ToolCalls), ModelUsed, PromptTokens, CompletionTokens, DurationMs, ErrorDetails,
            Utc(StartedAt), Utc(FinishedAt));
    }
}
