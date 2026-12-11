using System.Text.RegularExpressions;
using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>geek_publishing.data_protection_keys over Dapper: persistent ASP.NET Core Data Protection key ring.</summary>
public sealed class DataProtectionKeyRepository(IDbConnectionFactory db) : IDataProtectionKeyStore
{
    internal const string Columns = """
        id AS Id,
        friendly_name AS FriendlyName,
        xml AS Xml,
        created_at AS CreatedAt
        """;

    public async Task<Result<IReadOnlyList<DataProtectionKeyRecord>>> ListAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<KeyRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_publishing.data_protection_keys
             ORDER BY created_at ASC, id ASC;
            """, cancellationToken: ct));
        return Result<IReadOnlyList<DataProtectionKeyRecord>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<DataProtectionKeyRecord>> StoreAsync(StoreDataProtectionKeyCommand command, CancellationToken ct = default)
    {
        if (command is null) return Invalid<DataProtectionKeyRecord>("A key element is required.");
        if (Blank(command.FriendlyName) || command.FriendlyName.Trim().Length > 255 || HasControl(command.FriendlyName))
            return Invalid<DataProtectionKeyRecord>("A key friendly name of 1 to 255 plain characters is required.");
        if (Blank(command.Xml)) return Invalid<DataProtectionKeyRecord>("Key XML is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleAsync<KeyRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.data_protection_keys (friendly_name, xml)
            VALUES (@FriendlyName, @Xml)
            RETURNING {Columns};
            """,
            new { FriendlyName = command.FriendlyName.Trim(), Xml = command.Xml },
            cancellationToken: ct));
        return Result<DataProtectionKeyRecord>.Success(row.ToModel());
    }

    private sealed class KeyRow
    {
        public Guid Id { get; init; }
        public string FriendlyName { get; init; } = "";
        public string Xml { get; init; } = "";
        public DateTime CreatedAt { get; init; }

        public DataProtectionKeyRecord ToModel() => new(Id, FriendlyName, Xml, Utc(CreatedAt));
    }
}

/// <summary>geek_publishing.step_failures over Dapper: persistent operator-visible failure log for Publishing.</summary>
public sealed partial class PublishingStepFailureRepository(IDbConnectionFactory db) : IPublishingStepFailureStore
{
    internal const string Columns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        step AS Step,
        code AS Code,
        occurred_at AS OccurredAt
        """;

    [GeneratedRegex(@"\A[a-z_]{1,64}\z")]
    private static partial Regex FailureCodePattern();

    public async Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default)
    {
        if (command is null) return Invalid<PublishingStepFailure>("A step failure is required.");
        if (command.WorkspaceId == Guid.Empty) return Invalid<PublishingStepFailure>("A workspace id, when given, cannot be empty.");
        if (Blank(command.Step) || command.Step.Trim().Length > 100 || HasControl(command.Step))
            return Invalid<PublishingStepFailure>("A step description of 1 to 100 plain characters is required.");
        if (string.IsNullOrWhiteSpace(command.Code) || !FailureCodePattern().IsMatch(command.Code.Trim()))
            return Invalid<PublishingStepFailure>("A failure code must be 1 to 64 lowercase letters or underscores.");
        if (command.OccurredAt == default)
            return Invalid<PublishingStepFailure>("occurredAt is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleAsync<FailureRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.step_failures (workspace_id, step, code, occurred_at)
            VALUES (@WorkspaceId, @Step, @Code, @OccurredAt)
            RETURNING {Columns};
            """,
            new
            {
                command.WorkspaceId,
                Step = command.Step.Trim(),
                Code = command.Code.Trim(),
                OccurredAt = command.OccurredAt.ToUniversalTime(),
            },
            cancellationToken: ct));
        return Result<PublishingStepFailure>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId, int limit, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<PublishingStepFailure>>("A workspace id, when given, cannot be empty.");
        var capped = Math.Clamp(limit <= 0 ? StoreLimits.DefaultListLimit : limit, 1, StoreLimits.MaxListLimit);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<FailureRow>(new CommandDefinition($"""
            SELECT {Columns}
              FROM geek_publishing.step_failures
             WHERE (@workspaceId::uuid IS NULL OR workspace_id IS NULL OR workspace_id = @workspaceId)
             ORDER BY occurred_at DESC, id DESC
             LIMIT @capped;
            """,
            new { workspaceId, capped },
            cancellationToken: ct));
        return Result<IReadOnlyList<PublishingStepFailure>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    private sealed class FailureRow
    {
        public Guid Id { get; init; }
        public Guid? WorkspaceId { get; init; }
        public string Step { get; init; } = "";
        public string Code { get; init; } = "";
        public DateTime OccurredAt { get; init; }

        public PublishingStepFailure ToModel() => new(Id, WorkspaceId, Step, Code, Utc(OccurredAt));
    }
}

/// <summary>
/// Retention purge for geek_publishing invoked by GeekAPI's RetentionPurgeWork on Scheduler.cs:
/// deletes step_failures older than 30 days, expired connect_choices, and LinkedIn post_metrics older than 48 hours.
/// </summary>
public sealed class PublishingMaintenanceRepository(IDbConnectionFactory db) : IPublishingMaintenanceStore
{
    public async Task<Result<PublishingPurgeResult>> PurgeExpiredAsync(PublishingPurgeCommand command, CancellationToken ct = default)
    {
        if (command is null || command.AsOf == default)
            return Invalid<PublishingPurgeResult>("asOf is required.");

        var asOf = command.AsOf.ToUniversalTime();
        var stepFailureCutoff = asOf - PublishingRetentionWindows.StepFailures;
        var linkedInMetricsCutoff = asOf - PublishingRetentionWindows.LinkedInMetrics;

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var stepFailuresDeleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.step_failures
             WHERE occurred_at <= @stepFailureCutoff;
            """, new { stepFailureCutoff }, tx, cancellationToken: ct));

        var connectChoicesDeleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.connect_choices
             WHERE expires_at <= @asOf;
            """, new { asOf }, tx, cancellationToken: ct));

        var linkedInMetricsDeleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.post_metrics
             WHERE platform IN ('linkedin', 'linkedin_organization', 'linkedin_member')
               AND fetched_at <= @linkedInMetricsCutoff;
            """, new { linkedInMetricsCutoff }, tx, cancellationToken: ct));

        var purgedTextThreads = (await conn.QueryAsync<(Guid WorkspaceId, Guid ThreadId)>(new CommandDefinition("""
            UPDATE geek_publishing.inbox_messages
               SET body_text = NULL
             WHERE body_text IS NOT NULL
               AND text_expires_at <= @asOf
            RETURNING workspace_id, thread_id;
            """, new { asOf }, tx, cancellationToken: ct))).ToList();

        var purgedAuthorThreads = (await conn.QueryAsync<(Guid WorkspaceId, Guid ThreadId)>(new CommandDefinition("""
            UPDATE geek_publishing.inbox_messages
               SET author_display_name = NULL,
                   author_headline = NULL
             WHERE (author_display_name IS NOT NULL OR author_headline IS NOT NULL)
               AND author_expires_at <= @asOf
            RETURNING workspace_id, thread_id;
            """, new { asOf }, tx, cancellationToken: ct))).ToList();

        var affectedThreads = purgedTextThreads
            .Concat(purgedAuthorThreads)
            .Distinct()
            .ToList();
        foreach (var (wsId, tId) in affectedThreads)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO geek_publishing.inbox_audit_events (workspace_id, thread_id, actor_user_id, action, detail_json)
                VALUES (@wsId, @tId, NULL, @retentionAction, @detail::jsonb);
                """,
                new
                {
                    wsId,
                    tId,
                    retentionAction = InboxAuditActions.RetentionPurged,
                    detail = "{\"reason\":\"platform_retention_window_expired\"}",
                },
                tx,
                cancellationToken: ct));
        }

        var inboxDraftsDeleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.inbox_reply_drafts
             WHERE expires_at <= @asOf;
            """, new { asOf }, tx, cancellationToken: ct));

        var inboxTriageDeleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.inbox_triage
             WHERE expires_at <= @asOf;
            """, new { asOf }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<PublishingPurgeResult>.Success(new PublishingPurgeResult(
            stepFailuresDeleted,
            connectChoicesDeleted,
            linkedInMetricsDeleted,
            purgedTextThreads.Count,
            purgedAuthorThreads.Count,
            inboxDraftsDeleted,
            inboxTriageDeleted));
    }
}
