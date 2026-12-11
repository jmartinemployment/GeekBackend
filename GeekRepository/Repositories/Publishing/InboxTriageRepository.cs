using System.Text.Json;
using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// <c>geek_publishing.inbox_triage</c> and <c>geek_publishing.inbox_reply_drafts</c> over Dapper (migration 0143).
/// Enforces draft/triage retention parity (<c>expires_at &lt;= source_message.text_expires_at</c>) in SQL.
/// </summary>
public sealed class InboxTriageRepository(IDbConnectionFactory db, ILogger<InboxTriageRepository> logger) : IInboxTriageStore
{
    private const string TriageColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        thread_id AS ThreadId,
        source_message_id AS SourceMessageId,
        intent AS Intent,
        sentiment AS Sentiment,
        risk_level AS RiskLevel,
        route_to_role AS RouteToRole,
        escalation_required AS EscalationRequired,
        escalation_reasons AS EscalationReasons,
        model_used AS ModelUsed,
        status AS Status,
        status_reason AS StatusReason,
        expires_at AS ExpiresAt,
        created_at AS CreatedAt
        """;

    private const string DraftColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        thread_id AS ThreadId,
        triage_id AS TriageId,
        source_message_id AS SourceMessageId,
        option_index AS OptionIndex,
        body_text AS BodyText,
        cited_fact_ids AS CitedFactIds,
        validation_passed AS ValidationPassed,
        validation_report::text AS ValidationReport,
        validation_content_hash AS ValidationContentHash,
        expires_at AS ExpiresAt,
        created_at AS CreatedAt
        """;

    public async Task<Result<InboxTriageView>> SaveAsync(Guid workspaceId, SaveInboxTriageCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null || command.ThreadId == Guid.Empty || command.SourceMessageId == Guid.Empty)
            return Invalid<InboxTriageView>("A workspace, thread, and source message are required.");
        if (!InboxTriageIntents.All.Contains(command.Intent))
            return Invalid<InboxTriageView>($"Intent must be one of: {string.Join(", ", InboxTriageIntents.All)}.");
        if (!InboxTriageSentiments.All.Contains(command.Sentiment))
            return Invalid<InboxTriageView>($"Sentiment must be one of: {string.Join(", ", InboxTriageSentiments.All)}.");
        if (!InboxTriageRiskLevels.All.Contains(command.RiskLevel))
            return Invalid<InboxTriageView>($"RiskLevel must be one of: {string.Join(", ", InboxTriageRiskLevels.All)}.");
        if (!InboxTriageRoutes.All.Contains(command.RouteToRole))
            return Invalid<InboxTriageView>($"RouteToRole must be one of: {string.Join(", ", InboxTriageRoutes.All)}.");
        if (!InboxTriageStatuses.All.Contains(command.Status))
            return Invalid<InboxTriageView>($"Status must be one of: {string.Join(", ", InboxTriageStatuses.All)}.");
        if (command.Drafts.Count > 2)
            return Invalid<InboxTriageView>("At most 2 grounded reply draft options may be stored.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var sourceMessageExpiry = await conn.QuerySingleOrDefaultAsync<DateTime?>(new CommandDefinition("""
            SELECT text_expires_at
              FROM geek_publishing.inbox_messages
             WHERE workspace_id = @workspaceId
               AND thread_id = @ThreadId
               AND id = @SourceMessageId;
            """, new { workspaceId, command.ThreadId, command.SourceMessageId }, tx, cancellationToken: ct));

        if (sourceMessageExpiry is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<InboxTriageView>("No inbox message of this workspace matches that thread and message id.");
        }

        // Strict retention parity: triage & reply drafts NEVER outlive source_message.text_expires_at.
        var maxExpiry = Utc(sourceMessageExpiry.Value);
        var effectiveExpiry = command.ExpiresAt == default || command.ExpiresAt.ToUniversalTime() > maxExpiry
            ? maxExpiry
            : command.ExpiresAt.ToUniversalTime();

        var reasons = (command.EscalationReasons ?? [])
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => r.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var triageRow = await conn.QuerySingleAsync<TriageRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.inbox_triage
                (workspace_id, thread_id, source_message_id, intent, sentiment, risk_level, route_to_role, escalation_required, escalation_reasons, model_used, status, status_reason, expires_at)
            VALUES
                (@workspaceId, @ThreadId, @SourceMessageId, @Intent, @Sentiment, @RiskLevel, @RouteToRole, @EscalationRequired, @reasons, @ModelUsed, @Status, @StatusReason, @effectiveExpiry)
            ON CONFLICT (workspace_id, source_message_id) DO UPDATE SET
                intent = EXCLUDED.intent,
                sentiment = EXCLUDED.sentiment,
                risk_level = EXCLUDED.risk_level,
                route_to_role = EXCLUDED.route_to_role,
                escalation_required = EXCLUDED.escalation_required,
                escalation_reasons = EXCLUDED.escalation_reasons,
                model_used = EXCLUDED.model_used,
                status = EXCLUDED.status,
                status_reason = EXCLUDED.status_reason,
                expires_at = EXCLUDED.expires_at,
                created_at = now()
            RETURNING {TriageColumns};
            """,
            new
            {
                workspaceId,
                command.ThreadId,
                command.SourceMessageId,
                command.Intent,
                command.Sentiment,
                command.RiskLevel,
                command.RouteToRole,
                command.EscalationRequired,
                reasons,
                ModelUsed = Blank(command.ModelUsed) ? null : command.ModelUsed!.Trim(),
                command.Status,
                StatusReason = Blank(command.StatusReason) ? null : command.StatusReason!.Trim(),
                effectiveExpiry,
            },
            tx,
            cancellationToken: ct));

        // Replace drafts for this triage id cleanly.
        await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.inbox_reply_drafts
             WHERE workspace_id = @workspaceId
               AND triage_id = @triageId;
            """, new { workspaceId, triageId = triageRow.Id }, tx, cancellationToken: ct));

        var savedDrafts = new List<InboxReplyDraft>();
        foreach (var draft in command.Drafts.OrderBy(d => d.OptionIndex))
        {
            if (draft.OptionIndex is < 1 or > 2)
            {
                await tx.RollbackAsync(ct);
                return Invalid<InboxTriageView>("Draft optionIndex must be 1 or 2.");
            }

            var reportText = draft.ValidationReport.ValueKind == JsonValueKind.Object
                ? draft.ValidationReport.GetRawText()
                : "{}";

            var draftRow = await conn.QuerySingleAsync<DraftRow>(new CommandDefinition($"""
                INSERT INTO geek_publishing.inbox_reply_drafts
                    (workspace_id, thread_id, triage_id, source_message_id, option_index, body_text, cited_fact_ids, validation_passed, validation_report, validation_content_hash, expires_at)
                VALUES
                    (@workspaceId, @ThreadId, @triageId, @SourceMessageId, @OptionIndex, @BodyText, @citedFactIds, @ValidationPassed, @reportText::jsonb, @ValidationContentHash, @effectiveExpiry)
                RETURNING {DraftColumns};
                """,
                new
                {
                    workspaceId,
                    command.ThreadId,
                    triageId = triageRow.Id,
                    command.SourceMessageId,
                    draft.OptionIndex,
                    BodyText = draft.BodyText,
                    citedFactIds = (draft.CitedFactIds ?? []).Distinct().ToArray(),
                    draft.ValidationPassed,
                    reportText,
                    draft.ValidationContentHash,
                    effectiveExpiry,
                },
                tx,
                cancellationToken: ct));
            savedDrafts.Add(draftRow.ToModel());
        }

        // Escalated threads tighten SLA due time on the thread row when still open/pending_review.
        if (command.TightenSlaDueAt is { } tightDue)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE geek_publishing.inbox_threads
                   SET sla_due_at = CASE
                           WHEN sla_due_at IS NULL THEN @tightDue
                           ELSE LEAST(sla_due_at, @tightDue)
                       END,
                       updated_at = now()
                 WHERE workspace_id = @workspaceId
                   AND id = @ThreadId
                   AND status IN (@openStatus, @pendingStatus)
                   AND sla_breached_at IS NULL;
                """,
                new
                {
                    workspaceId,
                    command.ThreadId,
                    tightDue = tightDue.ToUniversalTime(),
                    openStatus = InboxThreadStatuses.Open,
                    pendingStatus = InboxThreadStatuses.PendingReview,
                },
                tx,
                cancellationToken: ct));
        }

        var citedFacts = await LoadCitedFactsAsync(conn, tx, workspaceId, savedDrafts, ct);

        await tx.CommitAsync(ct);
        logger.LogInformation("Inbox triage ({Status}, {Intent}, risk={Risk}) recorded for thread {ThreadId}.",
            triageRow.Status, triageRow.Intent, triageRow.RiskLevel, command.ThreadId);
        return Result<InboxTriageView>.Success(new InboxTriageView(triageRow.ToModel(), savedDrafts, citedFacts));
    }

    public async Task<Result<InboxTriageView>> GetLatestForThreadAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty)
            return Invalid<InboxTriageView>("A workspace and thread are required.");

        await using var conn = await OpenAsync(db, ct);

        var threadExists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(
                SELECT 1 FROM geek_publishing.inbox_threads
                 WHERE workspace_id = @workspaceId AND id = @threadId
            );
            """, new { workspaceId, threadId }, cancellationToken: ct));
        if (!threadExists) return NotFound<InboxTriageView>("No inbox thread has that id.");

        var triageRow = await conn.QuerySingleOrDefaultAsync<TriageRow>(new CommandDefinition($"""
            SELECT {TriageColumns}
              FROM geek_publishing.inbox_triage
             WHERE workspace_id = @workspaceId
               AND thread_id = @threadId
               AND expires_at > now()
             ORDER BY created_at DESC, id DESC
             LIMIT 1;
            """, new { workspaceId, threadId }, cancellationToken: ct));

        if (triageRow is null)
            return Result<InboxTriageView>.Success(new InboxTriageView(null, [], []));

        var draftRows = (await conn.QueryAsync<DraftRow>(new CommandDefinition($"""
            SELECT {DraftColumns}
              FROM geek_publishing.inbox_reply_drafts
             WHERE workspace_id = @workspaceId
               AND triage_id = @triageId
               AND expires_at > now()
             ORDER BY option_index ASC;
            """, new { workspaceId, triageId = triageRow.Id }, cancellationToken: ct))).ToList();

        var drafts = draftRows.Select(r => r.ToModel()).ToList();
        var citedFacts = await LoadCitedFactsAsync(conn, null, workspaceId, drafts, ct);
        return Result<InboxTriageView>.Success(new InboxTriageView(triageRow.ToModel(), drafts, citedFacts));
    }

    private static async Task<IReadOnlyList<InboxCitedFactView>> LoadCitedFactsAsync(
        System.Data.IDbConnection conn,
        System.Data.IDbTransaction? tx,
        Guid workspaceId,
        IReadOnlyList<InboxReplyDraft> drafts,
        CancellationToken ct)
    {
        var factIds = drafts
            .SelectMany(d => d.CitedFactIds)
            .Distinct()
            .ToArray();
        if (factIds.Length == 0) return [];

        var rows = await conn.QueryAsync<CitedFactRow>(new CommandDefinition("""
            SELECT id AS Id,
                   category AS Category,
                   claim_text AS ClaimText,
                   source_url AS SourceUrl
              FROM geek_workspaces.brand_facts
             WHERE workspace_id = @workspaceId
               AND id = ANY(@factIds);
            """, new { workspaceId, factIds }, tx, cancellationToken: ct));

        return rows.Select(r => new InboxCitedFactView(r.Id, r.Category, r.ClaimText, r.SourceUrl)).ToList();
    }

    private sealed class TriageRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid ThreadId { get; init; }
        public Guid SourceMessageId { get; init; }
        public string Intent { get; init; } = "";
        public string Sentiment { get; init; } = "";
        public string RiskLevel { get; init; } = "";
        public string RouteToRole { get; init; } = "";
        public bool EscalationRequired { get; init; }
        public string[] EscalationReasons { get; init; } = [];
        public string? ModelUsed { get; init; }
        public string Status { get; init; } = "";
        public string? StatusReason { get; init; }
        public DateTime ExpiresAt { get; init; }
        public DateTime CreatedAt { get; init; }

        public InboxTriageRecord ToModel() => new(
            Id, WorkspaceId, ThreadId, SourceMessageId, Intent, Sentiment, RiskLevel, RouteToRole,
            EscalationRequired, EscalationReasons ?? [], ModelUsed, Status, StatusReason, Utc(ExpiresAt), Utc(CreatedAt));
    }

    private sealed class DraftRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid ThreadId { get; init; }
        public Guid TriageId { get; init; }
        public Guid SourceMessageId { get; init; }
        public short OptionIndex { get; init; }
        public string BodyText { get; init; } = "";
        public Guid[] CitedFactIds { get; init; } = [];
        public bool ValidationPassed { get; init; }
        public string ValidationReport { get; init; } = "{}";
        public string ValidationContentHash { get; init; } = "";
        public DateTime ExpiresAt { get; init; }
        public DateTime CreatedAt { get; init; }

        public InboxReplyDraft ToModel()
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(ValidationReport) ? "{}" : ValidationReport);
            return new InboxReplyDraft(
                Id, WorkspaceId, ThreadId, TriageId, SourceMessageId, OptionIndex, BodyText,
                CitedFactIds ?? [], ValidationPassed, doc.RootElement.Clone(), ValidationContentHash,
                Utc(ExpiresAt), Utc(CreatedAt));
        }
    }

    private sealed class CitedFactRow
    {
        public Guid Id { get; init; }
        public string Category { get; init; } = "";
        public string ClaimText { get; init; } = "";
        public string? SourceUrl { get; init; }
    }
}
