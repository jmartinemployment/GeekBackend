using Dapper;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.ContentCreator.MultiAgent;

/// <summary>
/// content_creator.agent_run_steps over Dapper. A log is started and finished only by the worker that holds its run, at
/// the run's current step, so a worker whose lease lapsed cannot write into the timeline of the worker that claimed after it.
/// The one exception, a media server step's log, is closed by the server's report inside the same transaction that moves the
/// run on (<see cref="AgentRunRepository.ResumeAfterVpsAsync"/>).
/// </summary>
public sealed class AgentRunStepRepository(IDbConnectionFactory db, ILogger<AgentRunStepRepository> logger) : IAgentRunStepStore
{
    internal static string Columns(string prefix = "") => $"""
        {prefix}id AS Id,
        {prefix}seq AS Seq,
        {prefix}run_id AS RunId,
        {prefix}workspace_id AS WorkspaceId,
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

    public async Task<Result<AgentRunStep>> StartAsync(Guid runId, StartAgentRunStepCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty) return Invalid<AgentRunStep>("A run is required.");
        if (command is null) return Invalid<AgentRunStep>("A step log is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<AgentRunStep>(lockProblem);
        if (!IsStep(command.Step) || command.Step is AgentRunSteps.Pending or AgentRunSteps.Done)
            return Invalid<AgentRunStep>("A log is for a step a worker runs.");
        if (Blank(command.AgentName) || command.AgentName.Length > 48 || HasControl(command.AgentName))
            return Invalid<AgentRunStep>("An agent name is 1 to 48 plain characters.");
        if (command.AttemptNumber < 1) return Invalid<AgentRunStep>("An attempt is numbered from 1.");
        if (!IsJson(command.InputPayload)) return Invalid<AgentRunStep>("What the agent was given is required.");
        if (command.ModelUsed is { Length: > 64 }) return Invalid<AgentRunStep>("A model name is at most 64 characters.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<StepRow>(new CommandDefinition($"""
            INSERT INTO content_creator.agent_run_steps
                (run_id, workspace_id, step, agent_name, attempt_number, status, input_payload, qa_critique, model_used)
            SELECT w.id, w.workspace_id, @Step, @AgentName, @AttemptNumber, 'started', @InputPayload::jsonb, @QaCritique, @ModelUsed
              FROM content_creator.agent_runs w
             WHERE w.id = @runId
               AND w.status = 'in_progress'
               AND w.worker_lock_id = @LockId
               AND w.current_step = @Step
            RETURNING {Columns()};
            """,
            new
            {
                runId,
                command.LockId,
                command.Step,
                AgentName = command.AgentName.Trim(),
                command.AttemptNumber,
                InputPayload = command.InputPayload.GetRawText(),
                QaCritique = Blank(command.QaCritique) ? null : command.QaCritique,
                ModelUsed = Blank(command.ModelUsed) ? null : command.ModelUsed!.Trim(),
            },
            cancellationToken: ct));
        if (row is not null) return Result<AgentRunStep>.Success(row.ToModel());

        var state = await conn.QuerySingleOrDefaultAsync<RunState>(new CommandDefinition(
            $"SELECT {RunStateColumns} FROM content_creator.agent_runs WHERE id = @runId;",
            new { runId }, cancellationToken: ct));
        return Unwritten<AgentRunStep>(state, command.LockId, command.Step);
    }

    public async Task<Result<AgentRunStep>> FinishAsync(Guid runId, Guid stepLogId, FinishAgentRunStepCommand command, CancellationToken ct = default)
    {
        if (runId == Guid.Empty || stepLogId == Guid.Empty) return Invalid<AgentRunStep>("A run and a step log are required.");
        if (command is null) return Invalid<AgentRunStep>("A finish is required.");
        if (LockProblem(command.LockId) is { } lockProblem) return Invalid<AgentRunStep>(lockProblem);
        if (!AgentRunStepStatuses.Finished.Contains(command.Status))
            return Invalid<AgentRunStep>($"A log finishes as {string.Join(" or ", AgentRunStepStatuses.Finished)}.");
        if (!IsJsonArray(command.ToolCalls)) return Invalid<AgentRunStep>("The tool calls are a JSON array, empty when there were none.");
        if (command.Status == AgentRunStepStatuses.Failed && Blank(command.ErrorDetails))
            return Invalid<AgentRunStep>("A failed log says what failed.");
        if (command.Status == AgentRunStepStatuses.Succeeded && !Blank(command.ErrorDetails))
            return Invalid<AgentRunStep>("A log that succeeded carries no error.");
        if (command.PromptTokens is < 0 || command.CompletionTokens is < 0 || command.DurationMs is < 0)
            return Invalid<AgentRunStep>("Token counts and durations cannot be negative.");
        if (command.ModelUsed is { Length: > 64 }) return Invalid<AgentRunStep>("A model name is at most 64 characters.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<StepRow>(new CommandDefinition($"""
            UPDATE content_creator.agent_run_steps l
               SET status = @Status,
                   output_payload = @OutputPayload::jsonb,
                   tool_calls = @ToolCalls::jsonb,
                   model_used = COALESCE(@ModelUsed, l.model_used),
                   prompt_tokens = @PromptTokens,
                   completion_tokens = @CompletionTokens,
                   duration_ms = @DurationMs,
                   error_details = @ErrorDetails,
                   finished_at = now()
              FROM content_creator.agent_runs w
             WHERE l.id = @stepLogId
               AND l.run_id = @runId
               AND l.status = 'started'
               AND w.id = l.run_id
               AND w.status = 'in_progress'
               AND w.worker_lock_id = @LockId
            RETURNING {Columns("l.")};
            """,
            new
            {
                runId,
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
        if (row is not null) return Result<AgentRunStep>.Success(row.ToModel());

        var log = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT status FROM content_creator.agent_run_steps WHERE id = @stepLogId AND run_id = @runId;",
            new { runId, stepLogId }, cancellationToken: ct));
        if (log is null) return NotFound<AgentRunStep>("No step log of that run has that id.");
        if (log != AgentRunStepStatuses.Started) return Conflict<AgentRunStep>($"The log is already {log}. Nothing was written.");
        logger.LogWarning("A step log of run {RunId} was not finished: the worker no longer holds the run.", runId);
        return LockLost<AgentRunStep>();
    }

    public async Task<Result<IReadOnlyList<AgentRunStep>>> ListAsync(
        Guid workspaceId, Guid runId, long? afterSeq, int limit, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || runId == Guid.Empty) return Invalid<IReadOnlyList<AgentRunStep>>("A workspace and a run are required.");
        if (afterSeq is < 0) return Invalid<IReadOnlyList<AgentRunStep>>("A position cannot be negative.");
        if (LimitProblem(limit) is { } problem) return Invalid<IReadOnlyList<AgentRunStep>>(problem);

        await using var conn = await OpenAsync(db, ct);
        var exists = await conn.QuerySingleAsync<bool>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM content_creator.agent_runs WHERE id = @runId AND workspace_id = @workspaceId);
            """, new { workspaceId, runId }, cancellationToken: ct));
        if (!exists) return NotFound<IReadOnlyList<AgentRunStep>>("No run has that id.");

        var rows = await conn.QueryAsync<StepRow>(new CommandDefinition($"""
            SELECT {Columns()}
              FROM content_creator.agent_run_steps
             WHERE workspace_id = @workspaceId
               AND run_id = @runId
               AND (@afterSeq::bigint IS NULL OR seq > @afterSeq)
             ORDER BY seq
             LIMIT @limit;
            """, new { workspaceId, runId, afterSeq, limit }, cancellationToken: ct));
        return Result<IReadOnlyList<AgentRunStep>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    internal sealed class StepRow
    {
        public Guid Id { get; init; }
        public long Seq { get; init; }
        public Guid RunId { get; init; }
        public Guid WorkspaceId { get; init; }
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

        public AgentRunStep ToModel() => new(
            Id, Seq, RunId, WorkspaceId, Step, AgentName, AttemptNumber, Status, ParseRequiredJson(InputPayload), ParseJson(OutputPayload),
            QaCritique, ParseRequiredJson(ToolCalls), ModelUsed, PromptTokens, CompletionTokens, DurationMs, ErrorDetails,
            Utc(StartedAt), Utc(FinishedAt));
    }
}
