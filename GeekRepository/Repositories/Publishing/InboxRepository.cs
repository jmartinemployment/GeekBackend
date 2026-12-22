using System.Text.Json;
using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// Unified <c>geek_publishing</c> social inbox over Dapper (migration 0142).
/// Every status comparison uses parameterized bindings so SQL stays clean and deterministic.
/// </summary>
public sealed class InboxRepository(IDbConnectionFactory db, ILogger<InboxRepository> logger) : IInboxStore
{
    private const string ThreadColumns = """
        t.id AS Id,
        t.workspace_id AS WorkspaceId,
        t.account_id AS AccountId,
        t.platform AS Platform,
        t.channel_type AS ChannelType,
        t.participant_external_id AS ParticipantExternalId,
        t.participant_display_name AS ParticipantDisplayName,
        t.messaging_window_expires_at AS MessagingWindowExpiresAt,
        t.last_inbound_at AS LastInboundAt,
        t.unread_count AS UnreadCount,
        t.external_thread_id AS ExternalThreadId,
        t.post_id AS PostId,
        t.external_post_id AS ExternalPostId,
        t.status AS Status,
        t.assigned_to_user_id AS AssignedToUserId,
        t.sla_due_at AS SlaDueAt,
        t.sla_breached_at AS SlaBreachedAt,
        t.locked_by_user_id AS LockedByUserId,
        t.locked_until AS LockedUntil,
        t.last_message_at AS LastMessageAt,
        t.created_at AS CreatedAt,
        t.updated_at AS UpdatedAt,
        a.display_name AS AccountDisplayName,
        lm.body_text AS LatestSnippet,
        lm.author_display_name AS LatestAuthorName,
        COALESCE(mc.cnt, 0)::int AS MessageCount
        """;

    private const string ThreadFrom = """
        geek_publishing.inbox_threads t
        LEFT JOIN geek_publishing.social_accounts a
          ON a.id = t.account_id AND a.workspace_id = t.workspace_id
        LEFT JOIN LATERAL (
            SELECT m.body_text, m.author_display_name
              FROM geek_publishing.inbox_messages m
             WHERE m.thread_id = t.id AND m.workspace_id = t.workspace_id
             ORDER BY m.created_at_platform DESC, m.id DESC
             LIMIT 1
        ) lm ON true
        LEFT JOIN LATERAL (
            SELECT COUNT(*) AS cnt
              FROM geek_publishing.inbox_messages m2
             WHERE m2.thread_id = t.id AND m2.workspace_id = t.workspace_id
        ) mc ON true
        """;

    private const string MessageColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        thread_id AS ThreadId,
        external_message_id AS ExternalMessageId,
        direction AS Direction,
        author_external_id AS AuthorExternalId,
        author_display_name AS AuthorDisplayName,
        author_headline AS AuthorHeadline,
        body_text AS BodyText,
        sent_by_user_id AS SentByUserId,
        created_at_platform AS CreatedAtPlatform,
        text_expires_at AS TextExpiresAt,
        author_expires_at AS AuthorExpiresAt,
        created_at AS CreatedAt,
        message_kind AS MessageKind,
        attachments_json::text AS AttachmentsJson,
        delivery_status AS DeliveryStatus,
        read_at AS ReadAt
        """;

    private const string SavedReplyColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        title AS Title,
        body_text AS BodyText,
        created_by_user_id AS CreatedByUserId,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    private const string AuditColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        thread_id AS ThreadId,
        actor_user_id AS ActorUserId,
        action AS Action,
        detail_json::text AS DetailJson,
        created_at AS CreatedAt
        """;

    public async Task<Result<IReadOnlyList<WebhookAccountTarget>>> FindWebhookAccountsAsync(
        string platform, string platformAccountId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(platform) || !InboxPlatforms.All.Contains(platform))
            return Invalid<IReadOnlyList<WebhookAccountTarget>>("Unsupported inbox platform.");
        if (string.IsNullOrWhiteSpace(platformAccountId))
            return Invalid<IReadOnlyList<WebhookAccountTarget>>("Platform account id is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<WebhookAccountRow>(new CommandDefinition("""
            SELECT workspace_id AS WorkspaceId,
                   id AS AccountId,
                   platform AS Platform,
                   platform_account_id AS PlatformAccountId
              FROM geek_publishing.social_accounts
             WHERE platform = @platform
               AND platform_account_id = @platformAccountId
               AND demo = false;
            """,
            new { platform = platform.Trim(), platformAccountId = platformAccountId.Trim() },
            cancellationToken: ct));

        return Result<IReadOnlyList<WebhookAccountTarget>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<UpsertInboxMessageResult>> UpsertMessageAsync(
        Guid workspaceId, UpsertInboxMessageCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null || command.AccountId == Guid.Empty)
            return Invalid<UpsertInboxMessageResult>("A workspace and connected account are required.");
        if (!InboxPlatforms.All.Contains(command.Platform))
            return Invalid<UpsertInboxMessageResult>($"Platform must be one of: {string.Join(", ", InboxPlatforms.All)}.");
        if (!InboxMessageDirections.All.Contains(command.Direction))
            return Invalid<UpsertInboxMessageResult>("Direction must be inbound or outbound.");
        var channelType = string.IsNullOrWhiteSpace(command.ChannelType) ? InboxChannelTypes.Comment : command.ChannelType.Trim();
        if (!InboxChannelTypes.All.Contains(channelType))
            return Invalid<UpsertInboxMessageResult>("ChannelType must be comment or dm.");
        var messageKind = string.IsNullOrWhiteSpace(command.MessageKind) ? InboxMessageKinds.Text : command.MessageKind.Trim();
        if (!InboxMessageKinds.All.Contains(messageKind))
            return Invalid<UpsertInboxMessageResult>("MessageKind must be text, attachment, reaction, or unsupported.");
        if (command.DeliveryStatus is not null && !InboxDeliveryStatuses.All.Contains(command.DeliveryStatus))
            return Invalid<UpsertInboxMessageResult>("Invalid delivery status.");
        if (Blank(command.ExternalThreadId) || Blank(command.ExternalMessageId))
            return Invalid<UpsertInboxMessageResult>("ExternalThreadId and ExternalMessageId are required.");

        var now = DateTimeOffset.UtcNow;
        var platformAt = command.CreatedAtPlatform == default ? now : command.CreatedAtPlatform.ToUniversalTime();
        var (textExpiresAt, authorExpiresAt) = InboxRetentionPolicy.ComputeExpiry(
            command.Platform, now, command.TextExpiresAt, command.AuthorExpiresAt);
        var isInbound = command.Direction == InboxMessageDirections.Inbound;
        var isDm = channelType == InboxChannelTypes.Dm;
        var initialSlaDue = isInbound
            ? (command.SlaDueAt?.ToUniversalTime() ?? now + InboxRetentionPolicy.DefaultSlaWindow)
            : (DateTimeOffset?)null;
        var inboundAt = isInbound ? platformAt : (DateTimeOffset?)null;
        var windowExpiresAt = isInbound && isDm ? platformAt + InboxMessagingPolicy.StandardWindow : (DateTimeOffset?)null;
        var attachmentsJson = string.IsNullOrWhiteSpace(command.AttachmentsJson) ? "[]" : command.AttachmentsJson.Trim();

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        Guid? matchedPostId = null;
        if (!string.IsNullOrWhiteSpace(command.ExternalPostId))
        {
            matchedPostId = await conn.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
                SELECT id
                  FROM geek_publishing.posts
                 WHERE workspace_id = @workspaceId
                   AND platform_post_id = @ExternalPostId
                 LIMIT 1;
                """, new { workspaceId, ExternalPostId = command.ExternalPostId.Trim() }, tx, cancellationToken: ct));
        }

        var threadId = await conn.QuerySingleAsync<Guid>(new CommandDefinition("""
            INSERT INTO geek_publishing.inbox_threads
                (workspace_id, account_id, platform, channel_type, participant_external_id, participant_display_name, messaging_window_expires_at, last_inbound_at, unread_count, external_thread_id, post_id, external_post_id, status, sla_due_at, last_message_at)
            VALUES
                (@workspaceId, @AccountId, @Platform, @channelType, @ParticipantExternalId, @ParticipantDisplayName, @windowExpiresAt, @inboundAt, @initialUnread, @ExternalThreadId, @matchedPostId, @ExternalPostId, @openStatus, @initialSlaDue, @platformAt)
            ON CONFLICT (workspace_id, account_id, external_thread_id) DO UPDATE SET
                post_id = COALESCE(geek_publishing.inbox_threads.post_id, EXCLUDED.post_id),
                external_post_id = COALESCE(geek_publishing.inbox_threads.external_post_id, EXCLUDED.external_post_id),
                participant_external_id = COALESCE(EXCLUDED.participant_external_id, geek_publishing.inbox_threads.participant_external_id),
                participant_display_name = COALESCE(EXCLUDED.participant_display_name, geek_publishing.inbox_threads.participant_display_name),
                last_inbound_at = CASE
                    WHEN @isInbound THEN GREATEST(COALESCE(geek_publishing.inbox_threads.last_inbound_at, EXCLUDED.last_inbound_at), EXCLUDED.last_inbound_at)
                    ELSE geek_publishing.inbox_threads.last_inbound_at
                END,
                messaging_window_expires_at = CASE
                    WHEN @isInbound AND @isDm THEN GREATEST(COALESCE(geek_publishing.inbox_threads.messaging_window_expires_at, EXCLUDED.messaging_window_expires_at), EXCLUDED.messaging_window_expires_at)
                    ELSE geek_publishing.inbox_threads.messaging_window_expires_at
                END,
                last_message_at = GREATEST(geek_publishing.inbox_threads.last_message_at, EXCLUDED.last_message_at),
                status = CASE
                    WHEN @isInbound AND geek_publishing.inbox_threads.status = @resolvedStatus THEN @openStatus
                    ELSE geek_publishing.inbox_threads.status
                END,
                sla_due_at = CASE
                    WHEN @isInbound AND geek_publishing.inbox_threads.sla_due_at IS NULL AND geek_publishing.inbox_threads.sla_breached_at IS NULL
                        THEN EXCLUDED.sla_due_at
                    ELSE geek_publishing.inbox_threads.sla_due_at
                END,
                updated_at = now()
            RETURNING id;
            """,
            new
            {
                workspaceId,
                command.AccountId,
                command.Platform,
                channelType,
                ParticipantExternalId = Blank(command.ParticipantExternalId) ? null : command.ParticipantExternalId!.Trim(),
                ParticipantDisplayName = Blank(command.ParticipantDisplayName) ? null : command.ParticipantDisplayName!.Trim(),
                windowExpiresAt,
                inboundAt,
                initialUnread = 0,
                ExternalThreadId = command.ExternalThreadId.Trim(),
                matchedPostId,
                ExternalPostId = Blank(command.ExternalPostId) ? null : command.ExternalPostId!.Trim(),
                openStatus = InboxThreadStatuses.Open,
                resolvedStatus = InboxThreadStatuses.Resolved,
                isInbound,
                isDm,
                initialSlaDue,
                platformAt,
            },
            tx,
            cancellationToken: ct));

        var inserted = await conn.QuerySingleOrDefaultAsync<MessageRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.inbox_messages
                (workspace_id, thread_id, external_message_id, direction, author_external_id, author_display_name, author_headline, body_text, sent_by_user_id, created_at_platform, text_expires_at, author_expires_at, message_kind, attachments_json, delivery_status)
            VALUES
                (@workspaceId, @threadId, @ExternalMessageId, @Direction, @AuthorExternalId, @AuthorDisplayName, @AuthorHeadline, @BodyText, @SentByUserId, @platformAt, @textExpiresAt, @authorExpiresAt, @messageKind, @attachmentsJson::jsonb, @DeliveryStatus)
            ON CONFLICT (workspace_id, thread_id, external_message_id) DO NOTHING
            RETURNING {MessageColumns};
            """,
            new
            {
                workspaceId,
                threadId,
                ExternalMessageId = command.ExternalMessageId.Trim(),
                command.Direction,
                AuthorExternalId = Blank(command.AuthorExternalId) ? null : command.AuthorExternalId!.Trim(),
                AuthorDisplayName = Blank(command.AuthorDisplayName) ? null : command.AuthorDisplayName!.Trim(),
                AuthorHeadline = Blank(command.AuthorHeadline) ? null : command.AuthorHeadline!.Trim(),
                BodyText = command.BodyText,
                command.SentByUserId,
                platformAt,
                textExpiresAt,
                authorExpiresAt,
                messageKind,
                attachmentsJson,
                command.DeliveryStatus,
            },
            tx,
            cancellationToken: ct));

        if (inserted is not null && isInbound)
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                UPDATE geek_publishing.inbox_threads
                   SET unread_count = unread_count + 1
                 WHERE workspace_id = @workspaceId AND id = @threadId;
                """, new { workspaceId, threadId }, tx, cancellationToken: ct));
        }

        var messageInserted = inserted is not null;
        var messageRow = inserted ?? await conn.QuerySingleAsync<MessageRow>(new CommandDefinition($"""
            SELECT {MessageColumns}
              FROM geek_publishing.inbox_messages
             WHERE workspace_id = @workspaceId
               AND thread_id = @threadId
               AND external_message_id = @ExternalMessageId;
            """, new { workspaceId, threadId, ExternalMessageId = command.ExternalMessageId.Trim() }, tx, cancellationToken: ct));

        var threadRow = await conn.QuerySingleAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @workspaceId AND t.id = @threadId;",
            new { workspaceId, threadId },
            tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<UpsertInboxMessageResult>.Success(new UpsertInboxMessageResult(
            threadRow.ToModel(), messageRow.ToModel(), messageInserted));
    }

    public async Task<Result<IReadOnlyList<InboxThread>>> ListThreadsAsync(
        Guid workspaceId,
        string? status = null,
        string? platform = null,
        Guid? assignedToUserId = null,
        bool slaBreachedOnly = false,
        int limit = 100,
        CancellationToken ct = default,
        string? channelType = null)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<InboxThread>>("A workspace is required.");
        if (!string.IsNullOrWhiteSpace(status) && !InboxThreadStatuses.All.Contains(status))
            return Invalid<IReadOnlyList<InboxThread>>($"Status must be one of: {string.Join(", ", InboxThreadStatuses.All)}.");
        if (!string.IsNullOrWhiteSpace(platform) && !InboxPlatforms.All.Contains(platform))
            return Invalid<IReadOnlyList<InboxThread>>($"Platform must be one of: {string.Join(", ", InboxPlatforms.All)}.");
        if (!string.IsNullOrWhiteSpace(channelType) && !InboxChannelTypes.All.Contains(channelType))
            return Invalid<IReadOnlyList<InboxThread>>($"Channel type must be one of: {string.Join(", ", InboxChannelTypes.All)}.");

        var capped = Math.Clamp(limit <= 0 ? 100 : limit, 1, StoreLimits.MaxListLimit);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ThreadRow>(new CommandDefinition($"""
            SELECT {ThreadColumns}
              FROM {ThreadFrom}
             WHERE t.workspace_id = @workspaceId
               AND (@status::text IS NULL OR t.status = @status)
               AND (@platform::text IS NULL OR t.platform = @platform)
               AND (@channelType::text IS NULL OR t.channel_type = @channelType)
               AND (@assignedToUserId::uuid IS NULL OR t.assigned_to_user_id = @assignedToUserId)
               AND (NOT @slaBreachedOnly OR t.sla_breached_at IS NOT NULL)
             ORDER BY (t.sla_breached_at IS NOT NULL) DESC, t.last_message_at DESC, t.id DESC
             LIMIT @capped;
            """,
            new
            {
                workspaceId,
                status = Blank(status) ? null : status!.Trim(),
                platform = Blank(platform) ? null : platform!.Trim(),
                channelType = Blank(channelType) ? null : channelType!.Trim(),
                assignedToUserId,
                slaBreachedOnly,
                capped,
            },
            cancellationToken: ct));

        return Result<IReadOnlyList<InboxThread>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<InboxThread>> MarkThreadReadAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty)
            return Invalid<InboxThread>("A workspace and a thread are required.");

        await using var conn = await OpenAsync(db, ct);
        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.inbox_threads
               SET unread_count = 0,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @threadId;
            """, new { workspaceId, threadId }, cancellationToken: ct));

        if (updated == 0) return NotFound<InboxThread>("No inbox thread has that id.");

        var row = await conn.QuerySingleAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @workspaceId AND t.id = @threadId;",
            new { workspaceId, threadId },
            cancellationToken: ct));

        return Result<InboxThread>.Success(row.ToModel());
    }

    public async Task<Result<InboxThreadDetail>> GetThreadDetailAsync(Guid workspaceId, Guid threadId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty)
            return Invalid<InboxThreadDetail>("A workspace and a thread are required.");

        await using var conn = await OpenAsync(db, ct);
        var thread = await conn.QuerySingleOrDefaultAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @workspaceId AND t.id = @threadId;",
            new { workspaceId, threadId },
            cancellationToken: ct));

        if (thread is null) return NotFound<InboxThreadDetail>("No inbox thread has that id.");

        var messages = await conn.QueryAsync<MessageRow>(new CommandDefinition($"""
            SELECT {MessageColumns}
              FROM geek_publishing.inbox_messages
             WHERE workspace_id = @workspaceId
               AND thread_id = @threadId
             ORDER BY created_at_platform ASC, id ASC
             LIMIT 500;
            """, new { workspaceId, threadId }, cancellationToken: ct));

        var audits = await conn.QueryAsync<AuditRow>(new CommandDefinition($"""
            SELECT {AuditColumns}
              FROM geek_publishing.inbox_audit_events
             WHERE workspace_id = @workspaceId
               AND thread_id = @threadId
             ORDER BY created_at DESC, id DESC
             LIMIT 100;
            """, new { workspaceId, threadId }, cancellationToken: ct));

        return Result<InboxThreadDetail>.Success(new InboxThreadDetail(
            thread.ToModel(),
            messages.Select(m => m.ToModel()).ToList(),
            audits.Select(a => a.ToModel()).ToList()));
    }

    public async Task<Result<InboxThread>> AssignThreadAsync(
        Guid workspaceId, Guid threadId, AssignInboxThreadCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty || command is null || command.ActorUserId == Guid.Empty)
            return Invalid<InboxThread>("A workspace, thread, and actor are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        if (command.AssignedToUserId is { } assigneeId)
        {
            if (assigneeId == Guid.Empty)
            {
                await tx.RollbackAsync(ct);
                return Invalid<InboxThread>("Assignee user id cannot be empty.");
            }

            var isMember = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
                SELECT EXISTS(
                    SELECT 1 FROM geek_workspaces.workspace_members
                     WHERE workspace_id = @workspaceId AND user_id = @assigneeId
                ) OR EXISTS(
                    SELECT 1 FROM geek_workspaces.workspaces
                     WHERE id = @workspaceId AND owner_user_id = @assigneeId
                );
                """, new { workspaceId, assigneeId }, tx, cancellationToken: ct));

            if (!isMember)
            {
                await tx.RollbackAsync(ct);
                return Invalid<InboxThread>("The selected assignee is not a member of this workspace.");
            }
        }

        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.inbox_threads
               SET assigned_to_user_id = @AssignedToUserId,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @threadId;
            """, new { workspaceId, threadId, command.AssignedToUserId }, tx, cancellationToken: ct));

        if (updated == 0)
        {
            await tx.RollbackAsync(ct);
            return NotFound<InboxThread>("No inbox thread has that id.");
        }

        var action = command.AssignedToUserId.HasValue ? InboxAuditActions.Assigned : InboxAuditActions.Unassigned;
        var detail = JsonSerializer.Serialize(new { assignedToUserId = command.AssignedToUserId });
        await AppendAuditAsync(conn, tx, workspaceId, threadId, command.ActorUserId, action, detail, ct);

        var row = await conn.QuerySingleAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @workspaceId AND t.id = @threadId;",
            new { workspaceId, threadId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<InboxThread>.Success(row.ToModel());
    }

    public async Task<Result<InboxThread>> UpdateThreadStatusAsync(
        Guid workspaceId, Guid threadId, UpdateInboxThreadStatusCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty || command is null || command.ActorUserId == Guid.Empty)
            return Invalid<InboxThread>("A workspace, thread, and actor are required.");
        if (!InboxThreadStatuses.All.Contains(command.Status))
            return Invalid<InboxThread>($"Status must be one of: {string.Join(", ", InboxThreadStatuses.All)}.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var clearSla = !InboxThreadStatuses.IsActiveForSla(command.Status);
        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.inbox_threads
               SET status = @Status,
                   sla_due_at = CASE WHEN @clearSla THEN NULL ELSE sla_due_at END,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @threadId;
            """, new { workspaceId, threadId, command.Status, clearSla }, tx, cancellationToken: ct));

        if (updated == 0)
        {
            await tx.RollbackAsync(ct);
            return NotFound<InboxThread>("No inbox thread has that id.");
        }

        var detail = JsonSerializer.Serialize(new { status = command.Status });
        await AppendAuditAsync(conn, tx, workspaceId, threadId, command.ActorUserId, InboxAuditActions.StatusChanged, detail, ct);

        var row = await conn.QuerySingleAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @workspaceId AND t.id = @threadId;",
            new { workspaceId, threadId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<InboxThread>.Success(row.ToModel());
    }

    public async Task<Result<InboxThread>> AcquireLockAsync(
        Guid workspaceId, Guid threadId, AcquireInboxLockCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty || command is null || command.UserId == Guid.Empty)
            return Invalid<InboxThread>("A workspace, thread, and user are required.");
        var leaseSeconds = Math.Clamp(command.LeaseSeconds <= 0 ? InboxRetentionPolicy.LockLeaseSeconds : command.LeaseSeconds, 15, 600);

        await using var conn = await OpenAsync(db, ct);
        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.inbox_threads
               SET locked_by_user_id = @UserId,
                   locked_until = now() + make_interval(secs => @leaseSeconds),
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @threadId
               AND (
                   locked_by_user_id IS NULL
                   OR locked_by_user_id = @UserId
                   OR locked_until IS NULL
                   OR locked_until <= now()
               );
            """, new { workspaceId, threadId, command.UserId, leaseSeconds }, cancellationToken: ct));

        var row = await conn.QuerySingleOrDefaultAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @workspaceId AND t.id = @threadId;",
            new { workspaceId, threadId }, cancellationToken: ct));

        if (row is null) return NotFound<InboxThread>("No inbox thread has that id.");
        if (updated == 0)
        {
            return Conflict<InboxThread>(
                $"Thread is currently locked by teammate {row.LockedByUserId} until {Utc(row.LockedUntil):O}.");
        }

        return Result<InboxThread>.Success(row.ToModel());
    }

    public async Task<Result<InboxThread>> ReleaseLockAsync(
        Guid workspaceId, Guid threadId, ReleaseInboxLockCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty || command is null || command.UserId == Guid.Empty)
            return Invalid<InboxThread>("A workspace, thread, and user are required.");

        await using var conn = await OpenAsync(db, ct);
        var exists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(
                SELECT 1 FROM geek_publishing.inbox_threads
                 WHERE workspace_id = @workspaceId AND id = @threadId
            );
            """, new { workspaceId, threadId }, cancellationToken: ct));
        if (!exists) return NotFound<InboxThread>("No inbox thread has that id.");

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.inbox_threads
               SET locked_by_user_id = NULL,
                   locked_until = NULL,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @threadId
               AND (locked_by_user_id = @UserId OR locked_until IS NULL OR locked_until <= now());
            """, new { workspaceId, threadId, command.UserId }, cancellationToken: ct));

        var row = await conn.QuerySingleAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @workspaceId AND t.id = @threadId;",
            new { workspaceId, threadId }, cancellationToken: ct));

        return Result<InboxThread>.Success(row.ToModel());
    }

    public async Task<Result<InboxThreadDetail>> RecordOutboundReplyAsync(
        Guid workspaceId, Guid threadId, RecordOutboundReplyCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || threadId == Guid.Empty || command is null || command.ActorUserId == Guid.Empty)
            return Invalid<InboxThreadDetail>("A workspace, thread, and actor are required.");
        if (Blank(command.ExternalMessageId) || Blank(command.BodyText))
            return Invalid<InboxThreadDetail>("ExternalMessageId and reply BodyText are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var platform = await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition("""
            SELECT platform
              FROM geek_publishing.inbox_threads
             WHERE workspace_id = @workspaceId AND id = @threadId
               FOR UPDATE;
            """, new { workspaceId, threadId }, tx, cancellationToken: ct));

        if (platform is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<InboxThreadDetail>("No inbox thread has that id.");
        }

        var now = DateTimeOffset.UtcNow;
        var sentAt = command.SentAtPlatform == default ? now : command.SentAtPlatform.ToUniversalTime();
        var (textExpiresAt, authorExpiresAt) = InboxRetentionPolicy.ComputeExpiry(platform, now);

        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO geek_publishing.inbox_messages
                (workspace_id, thread_id, external_message_id, direction, body_text, sent_by_user_id, created_at_platform, text_expires_at, author_expires_at)
            VALUES
                (@workspaceId, @threadId, @ExternalMessageId, @outboundDirection, @BodyText, @ActorUserId, @sentAt, @textExpiresAt, @authorExpiresAt)
            ON CONFLICT (workspace_id, thread_id, external_message_id) DO NOTHING;
            """,
            new
            {
                workspaceId,
                threadId,
                ExternalMessageId = command.ExternalMessageId.Trim(),
                outboundDirection = InboxMessageDirections.Outbound,
                BodyText = command.BodyText.Trim(),
                command.ActorUserId,
                sentAt,
                textExpiresAt,
                authorExpiresAt,
            },
            tx,
            cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.inbox_threads
               SET last_message_at = GREATEST(last_message_at, @sentAt),
                   sla_due_at = NULL,
                   sla_breached_at = NULL,
                   locked_by_user_id = CASE WHEN locked_by_user_id = @ActorUserId THEN NULL ELSE locked_by_user_id END,
                   locked_until = CASE WHEN locked_by_user_id = @ActorUserId THEN NULL ELSE locked_until END,
                   updated_at = now()
             WHERE workspace_id = @workspaceId AND id = @threadId;
            """, new { workspaceId, threadId, sentAt, command.ActorUserId }, tx, cancellationToken: ct));

        var detail = JsonSerializer.Serialize(new { externalMessageId = command.ExternalMessageId.Trim() });
        await AppendAuditAsync(conn, tx, workspaceId, threadId, command.ActorUserId, InboxAuditActions.ReplySent, detail, ct);

        await tx.CommitAsync(ct);
        logger.LogInformation("Outbound reply recorded on inbox thread {ThreadId} ({Platform}).", threadId, platform);
        return await GetThreadDetailAsync(workspaceId, threadId, ct);
    }

    public async Task<Result<IReadOnlyList<InboxSlaCandidate>>> ListPendingSlaAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<SlaCandidateRow>(new CommandDefinition("""
            SELECT id AS ThreadId,
                   workspace_id AS WorkspaceId,
                   sla_due_at AS SlaDueAt
              FROM geek_publishing.inbox_threads
             WHERE status IN (@openStatus, @pendingStatus)
               AND sla_due_at IS NOT NULL
               AND sla_breached_at IS NULL
             ORDER BY sla_due_at ASC, id ASC
             LIMIT 10000;
            """,
            new { openStatus = InboxThreadStatuses.Open, pendingStatus = InboxThreadStatuses.PendingReview },
            cancellationToken: ct));

        return Result<IReadOnlyList<InboxSlaCandidate>>.Success(
            rows.Select(r => new InboxSlaCandidate(r.ThreadId, r.WorkspaceId, Utc(r.SlaDueAt))).ToList());
    }

    public async Task<Result<InboxThread>> MarkSlaBreachedAsync(
        Guid threadId, MarkInboxSlaBreachedCommand command, CancellationToken ct = default)
    {
        if (threadId == Guid.Empty || command is null || command.AsOf == default)
            return Invalid<InboxThread>("ThreadId and AsOf are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var breached = await conn.QuerySingleOrDefaultAsync<BreachedThreadRow>(new CommandDefinition("""
            UPDATE geek_publishing.inbox_threads
               SET sla_breached_at = @asOf,
                   updated_at = now()
             WHERE id = @threadId
               AND status IN (@openStatus, @pendingStatus)
               AND sla_due_at IS NOT NULL
               AND sla_due_at <= @asOf
               AND sla_breached_at IS NULL
            RETURNING id AS Id, workspace_id AS WorkspaceId, sla_due_at AS SlaDueAt;
            """,
            new
            {
                threadId,
                asOf = command.AsOf.ToUniversalTime(),
                openStatus = InboxThreadStatuses.Open,
                pendingStatus = InboxThreadStatuses.PendingReview,
            },
            tx,
            cancellationToken: ct));

        if (breached is null)
        {
            await tx.RollbackAsync(ct);
            return Conflict<InboxThread>("The thread is already resolved, already breached, or its SLA is not due yet.");
        }

        var detail = JsonSerializer.Serialize(new { slaDueAt = Utc(breached.SlaDueAt), breachedAt = command.AsOf.ToUniversalTime() });
        await AppendAuditAsync(conn, tx, breached.WorkspaceId, breached.Id, null, InboxAuditActions.SlaBreached, detail, ct);

        var row = await conn.QuerySingleAsync<ThreadRow>(new CommandDefinition(
            $"SELECT {ThreadColumns} FROM {ThreadFrom} WHERE t.workspace_id = @WorkspaceId AND t.id = @Id;",
            new { breached.WorkspaceId, breached.Id }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<InboxThread>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<InboxSavedReply>>> ListSavedRepliesAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<InboxSavedReply>>("A workspace is required.");
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<SavedReplyRow>(new CommandDefinition($"""
            SELECT {SavedReplyColumns}
              FROM geek_publishing.inbox_saved_replies
             WHERE workspace_id = @workspaceId
             ORDER BY updated_at DESC, id DESC
             LIMIT 200;
            """, new { workspaceId }, cancellationToken: ct));
        return Result<IReadOnlyList<InboxSavedReply>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<InboxSavedReply>> CreateSavedReplyAsync(
        Guid workspaceId, SaveInboxSavedReplyCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<InboxSavedReply>("A workspace is required.");
        if (SavedReplyProblem(command) is { } problem) return Invalid<InboxSavedReply>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleAsync<SavedReplyRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.inbox_saved_replies (workspace_id, title, body_text, created_by_user_id)
            VALUES (@workspaceId, @Title, @BodyText, @ActorUserId)
            RETURNING {SavedReplyColumns};
            """,
            new
            {
                workspaceId,
                Title = command.Title.Trim(),
                BodyText = command.BodyText.Trim(),
                command.ActorUserId,
            },
            cancellationToken: ct));
        return Result<InboxSavedReply>.Success(row.ToModel());
    }

    public async Task<Result<InboxSavedReply>> UpdateSavedReplyAsync(
        Guid workspaceId, Guid replyId, SaveInboxSavedReplyCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || replyId == Guid.Empty) return Invalid<InboxSavedReply>("A workspace and saved reply id are required.");
        if (SavedReplyProblem(command) is { } problem) return Invalid<InboxSavedReply>(problem);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<SavedReplyRow>(new CommandDefinition($"""
            UPDATE geek_publishing.inbox_saved_replies
               SET title = @Title,
                   body_text = @BodyText,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @replyId
            RETURNING {SavedReplyColumns};
            """,
            new
            {
                workspaceId,
                replyId,
                Title = command.Title.Trim(),
                BodyText = command.BodyText.Trim(),
            },
            cancellationToken: ct));
        return row is null ? NotFound<InboxSavedReply>("No saved reply has that id.") : Result<InboxSavedReply>.Success(row.ToModel());
    }

    public async Task<Result<bool>> DeleteSavedReplyAsync(Guid workspaceId, Guid replyId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || replyId == Guid.Empty)
            return Invalid<bool>("A workspace and saved reply id are required.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.inbox_saved_replies
             WHERE workspace_id = @workspaceId AND id = @replyId;
            """, new { workspaceId, replyId }, cancellationToken: ct));
        return deleted == 0 ? NotFound<bool>("No saved reply has that id.") : Result<bool>.Success(true);
    }

    private static string? SavedReplyProblem(SaveInboxSavedReplyCommand? command)
    {
        if (command is null) return "A saved reply is required.";
        if (command.ActorUserId == Guid.Empty) return "A valid author user id is required.";
        if (Blank(command.Title) || command.Title.Trim().Length > InboxRetentionPolicy.MaxSavedReplyTitleChars)
            return $"Title must be between 1 and {InboxRetentionPolicy.MaxSavedReplyTitleChars} characters.";
        if (Blank(command.BodyText) || command.BodyText.Trim().Length > InboxRetentionPolicy.MaxSavedReplyBodyChars)
            return $"Body text must be between 1 and {InboxRetentionPolicy.MaxSavedReplyBodyChars} characters.";
        return null;
    }

    private static Task AppendAuditAsync(
        System.Data.IDbConnection conn,
        System.Data.IDbTransaction tx,
        Guid workspaceId,
        Guid threadId,
        Guid? actorUserId,
        string action,
        string detailJson,
        CancellationToken ct) =>
        conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO geek_publishing.inbox_audit_events (workspace_id, thread_id, actor_user_id, action, detail_json)
            VALUES (@workspaceId, @threadId, @actorUserId, @action, @detailJson::jsonb);
            """,
            new { workspaceId, threadId, actorUserId, action, detailJson },
            tx,
            cancellationToken: ct));

    private sealed class WebhookAccountRow
    {
        public Guid WorkspaceId { get; init; }
        public Guid AccountId { get; init; }
        public string Platform { get; init; } = "";
        public string PlatformAccountId { get; init; } = "";

        public WebhookAccountTarget ToModel() => new(WorkspaceId, AccountId, Platform, PlatformAccountId);
    }

    private sealed class ThreadRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid AccountId { get; init; }
        public string Platform { get; init; } = "";
        public string ExternalThreadId { get; init; } = "";
        public Guid? PostId { get; init; }
        public string? ExternalPostId { get; init; }
        public string Status { get; init; } = "";
        public Guid? AssignedToUserId { get; init; }
        public DateTime? SlaDueAt { get; init; }
        public DateTime? SlaBreachedAt { get; init; }
        public Guid? LockedByUserId { get; init; }
        public DateTime? LockedUntil { get; init; }
        public DateTime LastMessageAt { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        public string? AccountDisplayName { get; init; }
        public string? LatestSnippet { get; init; }
        public string? LatestAuthorName { get; init; }
        public int MessageCount { get; init; }
        public string ChannelType { get; init; } = InboxChannelTypes.Comment;
        public string? ParticipantExternalId { get; init; }
        public string? ParticipantDisplayName { get; init; }
        public DateTime? MessagingWindowExpiresAt { get; init; }
        public DateTime? LastInboundAt { get; init; }
        public int UnreadCount { get; init; }

        public InboxThread ToModel() => new(
            Id, WorkspaceId, AccountId, Platform, ExternalThreadId, PostId, ExternalPostId, Status,
            AssignedToUserId, Utc(SlaDueAt), Utc(SlaBreachedAt), LockedByUserId, Utc(LockedUntil),
            Utc(LastMessageAt), Utc(CreatedAt), Utc(UpdatedAt), AccountDisplayName, LatestSnippet, LatestAuthorName, MessageCount,
            string.IsNullOrWhiteSpace(ChannelType) ? InboxChannelTypes.Comment : ChannelType,
            ParticipantExternalId, ParticipantDisplayName, Utc(MessagingWindowExpiresAt), Utc(LastInboundAt), UnreadCount);
    }

    private sealed class MessageRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid ThreadId { get; init; }
        public string ExternalMessageId { get; init; } = "";
        public string Direction { get; init; } = "";
        public string? AuthorExternalId { get; init; }
        public string? AuthorDisplayName { get; init; }
        public string? AuthorHeadline { get; init; }
        public string? BodyText { get; init; }
        public Guid? SentByUserId { get; init; }
        public DateTime CreatedAtPlatform { get; init; }
        public DateTime TextExpiresAt { get; init; }
        public DateTime AuthorExpiresAt { get; init; }
        public DateTime CreatedAt { get; init; }
        public string MessageKind { get; init; } = InboxMessageKinds.Text;
        public string AttachmentsJson { get; init; } = "[]";
        public string? DeliveryStatus { get; init; }
        public DateTime? ReadAt { get; init; }

        public InboxMessage ToModel() => new(
            Id, WorkspaceId, ThreadId, ExternalMessageId, Direction, AuthorExternalId,
            AuthorDisplayName, AuthorHeadline, BodyText, SentByUserId,
            Utc(CreatedAtPlatform), Utc(TextExpiresAt), Utc(AuthorExpiresAt), Utc(CreatedAt),
            string.IsNullOrWhiteSpace(MessageKind) ? InboxMessageKinds.Text : MessageKind,
            string.IsNullOrWhiteSpace(AttachmentsJson) ? "[]" : AttachmentsJson,
            DeliveryStatus, Utc(ReadAt));
    }

    private sealed class AuditRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid ThreadId { get; init; }
        public Guid? ActorUserId { get; init; }
        public string Action { get; init; } = "";
        public string DetailJson { get; init; } = "{}";
        public DateTime CreatedAt { get; init; }

        public InboxAuditEvent ToModel()
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(DetailJson) ? "{}" : DetailJson);
            return new InboxAuditEvent(Id, WorkspaceId, ThreadId, ActorUserId, Action, doc.RootElement.Clone(), Utc(CreatedAt));
        }
    }

    private sealed class SavedReplyRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Title { get; init; } = "";
        public string BodyText { get; init; } = "";
        public Guid CreatedByUserId { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public InboxSavedReply ToModel() => new(Id, WorkspaceId, Title, BodyText, CreatedByUserId, Utc(CreatedAt), Utc(UpdatedAt));
    }

    private sealed class SlaCandidateRow
    {
        public Guid ThreadId { get; init; }
        public Guid WorkspaceId { get; init; }
        public DateTime SlaDueAt { get; init; }
    }

    private sealed class BreachedThreadRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public DateTime SlaDueAt { get; init; }
    }
}
