using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// Dapper store for <c>geek_publishing.smart_queues</c>, <c>smart_queue_slots</c>, and
/// <c>smart_queue_items</c> (migration 0146). Evergreen recycling always clones a fresh
/// <c>content_creator.agent_run_drafts</c> row with <c>review_state = 'waiting'</c> so a human
/// explicitly approves every recycled post before publishing.
/// </summary>
public sealed class SmartQueueRepository(IDbConnectionFactory db) : ISmartQueueStore
{
    private const string QueueColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        name AS Name,
        category AS Category,
        platform AS Platform,
        account_id AS AccountId,
        is_paused AS IsPaused,
        evergreen_enabled AS EvergreenEnabled,
        min_recycle_days AS MinRecycleDays,
        time_zone AS TimeZone,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    private const string SlotColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        queue_id AS QueueId,
        day_of_week AS DayOfWeek,
        local_hour AS LocalHour,
        local_minute AS LocalMinute,
        is_active AS IsActive
        """;

    private const string ItemColumns = """
        i.id AS Id,
        i.workspace_id AS WorkspaceId,
        i.queue_id AS QueueId,
        i.draft_id AS DraftId,
        i.position AS Position,
        i.recycle_count AS RecycleCount,
        i.last_scheduled_at AS LastScheduledAt,
        i.status AS Status,
        i.created_at AS CreatedAt,
        i.updated_at AS UpdatedAt,
        d.title AS DraftTitle,
        d.post_type AS DraftPostType,
        d.review_state AS DraftReviewState
        """;

    public async Task<Result<IReadOnlyList<SmartQueueDetail>>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Invalid<IReadOnlyList<SmartQueueDetail>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var queues = (await conn.QueryAsync<QueueRow>(new CommandDefinition($"""
            SELECT {QueueColumns}
              FROM geek_publishing.smart_queues
             WHERE workspace_id = @workspaceId
             ORDER BY updated_at DESC, name, id;
            """, new { workspaceId }, cancellationToken: ct))).Select(r => r.ToModel()).ToList();

        if (queues.Count == 0)
            return Result<IReadOnlyList<SmartQueueDetail>>.Success([]);

        var slots = (await conn.QueryAsync<SlotRow>(new CommandDefinition($"""
            SELECT {SlotColumns}
              FROM geek_publishing.smart_queue_slots
             WHERE workspace_id = @workspaceId
             ORDER BY day_of_week, local_hour, local_minute, id;
            """, new { workspaceId }, cancellationToken: ct))).Select(r => r.ToModel()).ToList();

        var items = (await conn.QueryAsync<ItemRow>(new CommandDefinition($"""
            SELECT {ItemColumns}
              FROM geek_publishing.smart_queue_items i
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = i.draft_id AND d.workspace_id = i.workspace_id
             WHERE i.workspace_id = @workspaceId
               AND i.status <> @removedStatus
             ORDER BY i.position, i.created_at, i.id;
            """, new { workspaceId, removedStatus = SmartQueueItemStatuses.Removed }, cancellationToken: ct))).Select(r => r.ToModel()).ToList();

        var slotsByQueue = slots.GroupBy(s => s.QueueId).ToDictionary(g => g.Key, g => (IReadOnlyList<SmartQueueSlot>)g.ToList());
        var itemsByQueue = items.GroupBy(i => i.QueueId).ToDictionary(g => g.Key, g => (IReadOnlyList<SmartQueueItem>)g.ToList());

        var details = queues.Select(q => new SmartQueueDetail(
            q,
            slotsByQueue.GetValueOrDefault(q.Id, []),
            itemsByQueue.GetValueOrDefault(q.Id, []))).ToList();

        return Result<IReadOnlyList<SmartQueueDetail>>.Success(details);
    }

    public async Task<Result<SmartQueueDetail>> GetAsync(Guid workspaceId, Guid queueId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty)
            return Invalid<SmartQueueDetail>("A workspace and queue id are required.");

        await using var conn = await OpenAsync(db, ct);
        return await ReadDetailAsync(conn, null, workspaceId, queueId, ct);
    }

    public async Task<Result<SmartQueueDetail>> CreateAsync(
        Guid workspaceId, CreateSmartQueueCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null)
            return Invalid<SmartQueueDetail>("A workspace and queue payload are required.");

        if (ValidateQueueFields(command.Name, command.Category, command.MinRecycleDays, command.TimeZone) is { } fieldErr)
            return Invalid<SmartQueueDetail>(fieldErr);

        var platform = SmartQueuePlatforms.NormalizeAccountPlatform(command.Platform);
        if (platform is null)
            return Invalid<SmartQueueDetail>($"Unsupported Smart Queue platform '{command.Platform}'.");
        if (command.AccountId == Guid.Empty)
            return Invalid<SmartQueueDetail>("A connected account id is required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var existingCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*) FROM geek_publishing.smart_queues WHERE workspace_id = @workspaceId;
            """, new { workspaceId }, tx, cancellationToken: ct));
        if (existingCount >= StrategyAndQueueLimits.MaxQueuesPerWorkspace)
        {
            await tx.RollbackAsync(ct);
            return Conflict<SmartQueueDetail>($"A workspace can have at most {StrategyAndQueueLimits.MaxQueuesPerWorkspace} smart queues.");
        }

        var accountPlatform = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            SELECT platform
              FROM geek_publishing.social_accounts
             WHERE workspace_id = @workspaceId
               AND id = @AccountId;
            """, new { workspaceId, command.AccountId }, tx, cancellationToken: ct));
        if (accountPlatform is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<SmartQueueDetail>("No connected account of this workspace has that id.");
        }

        var normalizedAccountPlatform = SmartQueuePlatforms.NormalizeAccountPlatform(accountPlatform);
        if (!string.Equals(normalizedAccountPlatform, platform, StringComparison.Ordinal))
        {
            await tx.RollbackAsync(ct);
            return Invalid<SmartQueueDetail>($"Account belongs to '{accountPlatform}', not '{platform}'.");
        }

        var row = await conn.QuerySingleAsync<QueueRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.smart_queues
                (workspace_id, name, category, platform, account_id, is_paused, evergreen_enabled, min_recycle_days, time_zone)
            VALUES
                (@workspaceId, @name, @category, @platform, @AccountId, FALSE, @EvergreenEnabled, @MinRecycleDays, @timeZone)
            RETURNING {QueueColumns};
            """,
            new
            {
                workspaceId,
                name = command.Name.Trim(),
                category = string.IsNullOrWhiteSpace(command.Category) ? "general" : command.Category.Trim(),
                platform,
                command.AccountId,
                command.EvergreenEnabled,
                command.MinRecycleDays,
                timeZone = command.TimeZone.Trim(),
            },
            tx,
            cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<SmartQueueDetail>.Success(new SmartQueueDetail(row.ToModel(), [], []));
    }

    public async Task<Result<SmartQueueDetail>> UpdateAsync(
        Guid workspaceId, Guid queueId, UpdateSmartQueueCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty || command is null)
            return Invalid<SmartQueueDetail>("A workspace, queue id, and update payload are required.");
        if (ValidateQueueFields(command.Name, command.Category, command.MinRecycleDays, command.TimeZone) is { } fieldErr)
            return Invalid<SmartQueueDetail>(fieldErr);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.smart_queues
               SET name = @name,
                   category = @category,
                   evergreen_enabled = @EvergreenEnabled,
                   min_recycle_days = @MinRecycleDays,
                   time_zone = @timeZone,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @queueId;
            """,
            new
            {
                workspaceId,
                queueId,
                name = command.Name.Trim(),
                category = string.IsNullOrWhiteSpace(command.Category) ? "general" : command.Category.Trim(),
                command.EvergreenEnabled,
                command.MinRecycleDays,
                timeZone = command.TimeZone.Trim(),
            },
            tx,
            cancellationToken: ct));

        if (updated == 0)
        {
            await tx.RollbackAsync(ct);
            return NotFound<SmartQueueDetail>("No smart queue of this workspace has that id.");
        }

        var detail = await ReadDetailAsync(conn, tx, workspaceId, queueId, ct);
        await tx.CommitAsync(ct);
        return detail;
    }

    public async Task<Result<SmartQueue>> SetPausedAsync(
        Guid workspaceId, Guid queueId, SetSmartQueuePausedCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty || command is null)
            return Invalid<SmartQueue>("A workspace, queue id, and pause flag are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<QueueRow>(new CommandDefinition($"""
            UPDATE geek_publishing.smart_queues
               SET is_paused = @IsPaused,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @queueId
            RETURNING {QueueColumns};
            """, new { workspaceId, queueId, command.IsPaused }, cancellationToken: ct));

        return row is null
            ? NotFound<SmartQueue>("No smart queue of this workspace has that id.")
            : Result<SmartQueue>.Success(row.ToModel());
    }

    public async Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid queueId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty)
            return Invalid<bool>("A workspace and queue id are required.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.smart_queues
             WHERE workspace_id = @workspaceId
               AND id = @queueId;
            """, new { workspaceId, queueId }, cancellationToken: ct));

        return deleted == 0
            ? NotFound<bool>("No smart queue of this workspace has that id.")
            : Result<bool>.Success(true);
    }

    public async Task<Result<IReadOnlyList<SmartQueueSlot>>> ReplaceSlotsAsync(
        Guid workspaceId, Guid queueId, ReplaceSmartQueueSlotsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty || command is null)
            return Invalid<IReadOnlyList<SmartQueueSlot>>("A workspace, queue id, and slots payload are required.");

        var slots = command.Slots ?? [];
        if (slots.Count > StrategyAndQueueLimits.MaxSlotsPerQueue)
            return Invalid<IReadOnlyList<SmartQueueSlot>>($"A queue can hold at most {StrategyAndQueueLimits.MaxSlotsPerQueue} time slots.");

        var deduped = new Dictionary<(int Day, int Hour, int Min), SmartQueueSlotSpec>();
        foreach (var s in slots)
        {
            if (s.DayOfWeek is < 0 or > 6)
                return Invalid<IReadOnlyList<SmartQueueSlot>>("dayOfWeek must be between 0 (Sunday) and 6 (Saturday).");
            if (s.LocalHour is < 0 or > 23)
                return Invalid<IReadOnlyList<SmartQueueSlot>>("localHour must be between 0 and 23.");
            if (!StrategyAndQueueLimits.AllowedSlotMinutes.Contains(s.LocalMinute))
                return Invalid<IReadOnlyList<SmartQueueSlot>>("localMinute must be one of 0, 15, 30, or 45.");
            deduped[(s.DayOfWeek, s.LocalHour, s.LocalMinute)] = s;
        }

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var exists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(
                SELECT 1 FROM geek_publishing.smart_queues
                 WHERE workspace_id = @workspaceId AND id = @queueId
            );
            """, new { workspaceId, queueId }, tx, cancellationToken: ct));
        if (!exists)
        {
            await tx.RollbackAsync(ct);
            return NotFound<IReadOnlyList<SmartQueueSlot>>("No smart queue of this workspace has that id.");
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_publishing.smart_queue_slots
             WHERE workspace_id = @workspaceId AND queue_id = @queueId;
            """, new { workspaceId, queueId }, tx, cancellationToken: ct));

        foreach (var s in deduped.Values.OrderBy(x => x.DayOfWeek).ThenBy(x => x.LocalHour).ThenBy(x => x.LocalMinute))
        {
            await conn.ExecuteAsync(new CommandDefinition("""
                INSERT INTO geek_publishing.smart_queue_slots
                    (workspace_id, queue_id, day_of_week, local_hour, local_minute, is_active)
                VALUES
                    (@workspaceId, @queueId, @DayOfWeek, @LocalHour, @LocalMinute, @IsActive);
                """,
                new { workspaceId, queueId, s.DayOfWeek, s.LocalHour, s.LocalMinute, s.IsActive },
                tx,
                cancellationToken: ct));
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.smart_queues SET updated_at = now()
             WHERE workspace_id = @workspaceId AND id = @queueId;
            """, new { workspaceId, queueId }, tx, cancellationToken: ct));

        var saved = (await conn.QueryAsync<SlotRow>(new CommandDefinition($"""
            SELECT {SlotColumns}
              FROM geek_publishing.smart_queue_slots
             WHERE workspace_id = @workspaceId AND queue_id = @queueId
             ORDER BY day_of_week, local_hour, local_minute, id;
            """, new { workspaceId, queueId }, tx, cancellationToken: ct))).Select(r => r.ToModel()).ToList();

        await tx.CommitAsync(ct);
        return Result<IReadOnlyList<SmartQueueSlot>>.Success(saved);
    }

    public async Task<Result<SmartQueueItem>> EnqueueItemAsync(
        Guid workspaceId, Guid queueId, EnqueueSmartQueueItemCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty || command is null || command.DraftId == Guid.Empty)
            return Invalid<SmartQueueItem>("A workspace, queue id, and draft id are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var queuePlatform = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            SELECT platform
              FROM geek_publishing.smart_queues
             WHERE workspace_id = @workspaceId AND id = @queueId
               FOR UPDATE;
            """, new { workspaceId, queueId }, tx, cancellationToken: ct));
        if (queuePlatform is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<SmartQueueItem>("No smart queue of this workspace has that id.");
        }

        var draftPlatform = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            SELECT platform
              FROM content_creator.agent_run_drafts
             WHERE workspace_id = @workspaceId AND id = @DraftId;
            """, new { workspaceId, command.DraftId }, tx, cancellationToken: ct));
        if (draftPlatform is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<SmartQueueItem>("No draft of this workspace has that id.");
        }

        var normalizedDraftPlatform = SmartQueuePlatforms.NormalizeAccountPlatform(draftPlatform);
        if (!string.Equals(normalizedDraftPlatform, queuePlatform, StringComparison.Ordinal))
        {
            await tx.RollbackAsync(ct);
            return Invalid<SmartQueueItem>($"Draft targets '{draftPlatform}', which does not match this queue's platform '{queuePlatform}'.");
        }

        var activeCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COUNT(*)
              FROM geek_publishing.smart_queue_items
             WHERE workspace_id = @workspaceId
               AND queue_id = @queueId
               AND status <> @removedStatus;
            """, new { workspaceId, queueId, removedStatus = SmartQueueItemStatuses.Removed }, tx, cancellationToken: ct));
        if (activeCount >= StrategyAndQueueLimits.MaxItemsPerQueue)
        {
            await tx.RollbackAsync(ct);
            return Conflict<SmartQueueItem>($"A smart queue can hold at most {StrategyAndQueueLimits.MaxItemsPerQueue} items.");
        }

        var alreadyQueued = await conn.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(
                SELECT 1
                  FROM geek_publishing.smart_queue_items
                 WHERE workspace_id = @workspaceId
                   AND queue_id = @queueId
                   AND draft_id = @DraftId
                   AND status = @queuedStatus
            );
            """, new { workspaceId, queueId, command.DraftId, queuedStatus = SmartQueueItemStatuses.Queued }, tx, cancellationToken: ct));
        if (alreadyQueued)
        {
            await tx.RollbackAsync(ct);
            return Conflict<SmartQueueItem>("That draft is already queued in this smart queue.");
        }

        var nextPos = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COALESCE(MAX(position) + 1, 0)
              FROM geek_publishing.smart_queue_items
             WHERE workspace_id = @workspaceId AND queue_id = @queueId;
            """, new { workspaceId, queueId }, tx, cancellationToken: ct));

        var insertedId = await conn.ExecuteScalarAsync<Guid>(new CommandDefinition("""
            INSERT INTO geek_publishing.smart_queue_items
                (workspace_id, queue_id, draft_id, position, recycle_count, status)
            VALUES
                (@workspaceId, @queueId, @DraftId, @nextPos, 0, @queuedStatus)
            RETURNING id;
            """,
            new { workspaceId, queueId, command.DraftId, nextPos, queuedStatus = SmartQueueItemStatuses.Queued },
            tx,
            cancellationToken: ct));

        var row = await conn.QuerySingleAsync<ItemRow>(new CommandDefinition($"""
            SELECT {ItemColumns}
              FROM geek_publishing.smart_queue_items i
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = i.draft_id AND d.workspace_id = i.workspace_id
             WHERE i.workspace_id = @workspaceId AND i.id = @insertedId;
            """, new { workspaceId, insertedId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<SmartQueueItem>.Success(row.ToModel());
    }

    public async Task<Result<bool>> RemoveItemAsync(
        Guid workspaceId, Guid queueId, Guid itemId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty || itemId == Guid.Empty)
            return Invalid<bool>("A workspace, queue id, and item id are required.");

        await using var conn = await OpenAsync(db, ct);
        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.smart_queue_items
               SET status = @removedStatus,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND queue_id = @queueId
               AND id = @itemId
               AND status <> @removedStatus;
            """,
            new { workspaceId, queueId, itemId, removedStatus = SmartQueueItemStatuses.Removed },
            cancellationToken: ct));

        return updated == 0
            ? NotFound<bool>("No active queue item of this workspace has that id.")
            : Result<bool>.Success(true);
    }

    public async Task<Result<SmartQueueItem>> MarkItemScheduledAsync(
        Guid workspaceId, Guid queueId, Guid itemId, MarkSmartQueueItemScheduledCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || queueId == Guid.Empty || itemId == Guid.Empty || command is null)
            return Invalid<SmartQueueItem>("A workspace, queue id, item id, and scheduled timestamp are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.smart_queue_items
               SET status = @scheduledStatus,
                   last_scheduled_at = @scheduledFor,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND queue_id = @queueId
               AND id = @itemId
               AND status = @queuedStatus;
            """,
            new
            {
                workspaceId,
                queueId,
                itemId,
                scheduledStatus = SmartQueueItemStatuses.Scheduled,
                queuedStatus = SmartQueueItemStatuses.Queued,
                scheduledFor = command.ScheduledFor.ToUniversalTime(),
            },
            tx,
            cancellationToken: ct));

        if (updated == 0)
        {
            await tx.RollbackAsync(ct);
            return Conflict<SmartQueueItem>("Queue item is no longer queued.");
        }

        var row = await conn.QuerySingleAsync<ItemRow>(new CommandDefinition($"""
            SELECT {ItemColumns}
              FROM geek_publishing.smart_queue_items i
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = i.draft_id AND d.workspace_id = i.workspace_id
             WHERE i.workspace_id = @workspaceId AND i.id = @itemId;
            """, new { workspaceId, itemId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<SmartQueueItem>.Success(row.ToModel());
    }

    public async Task<Result<RecycledDraftResult>> RecycleItemToWaitingDraftAsync(
        Guid workspaceId, RecycleSmartQueueItemCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null || command.QueueId == Guid.Empty || command.ItemId == Guid.Empty)
            return Invalid<RecycledDraftResult>("A workspace, queue id, and item id are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var queue = await conn.QuerySingleOrDefaultAsync<QueueRow>(new CommandDefinition($"""
            SELECT {QueueColumns}
              FROM geek_publishing.smart_queues
             WHERE workspace_id = @workspaceId AND id = @QueueId
               FOR UPDATE;
            """, new { workspaceId, command.QueueId }, tx, cancellationToken: ct));
        if (queue is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<RecycledDraftResult>("No smart queue of this workspace has that id.");
        }
        if (!queue.EvergreenEnabled || queue.IsPaused)
        {
            await tx.RollbackAsync(ct);
            return Conflict<RecycledDraftResult>("Smart queue is paused or does not have evergreen recycling enabled.");
        }

        var item = await conn.QuerySingleOrDefaultAsync<ItemRow>(new CommandDefinition($"""
            SELECT {ItemColumns}
              FROM geek_publishing.smart_queue_items i
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = i.draft_id AND d.workspace_id = i.workspace_id
             WHERE i.workspace_id = @workspaceId
               AND i.queue_id = @QueueId
               AND i.id = @ItemId
               FOR UPDATE OF i;
            """, new { workspaceId, command.QueueId, command.ItemId }, tx, cancellationToken: ct));
        if (item is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<RecycledDraftResult>("No queue item of this workspace has that id.");
        }
        if (!string.Equals(item.Status, SmartQueueItemStatuses.Scheduled, StringComparison.Ordinal) || item.LastScheduledAt is null)
        {
            await tx.RollbackAsync(ct);
            return Conflict<RecycledDraftResult>("Only previously scheduled items can be recycled.");
        }

        var eligibleAt = item.LastScheduledAt.Value.AddDays(queue.MinRecycleDays);
        if (command.RecycledAt.ToUniversalTime() < eligibleAt.ToUniversalTime())
        {
            await tx.RollbackAsync(ct);
            return Conflict<RecycledDraftResult>($"Minimum recycle interval ({queue.MinRecycleDays} days) has not elapsed yet.");
        }

        // Human-approval safety invariant: clone the draft into a BRAND-NEW agent_run_drafts row
        // in review_state = 'waiting' (never 'approved', never auto-scheduled).
        var newDraftId = await conn.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition("""
            INSERT INTO content_creator.agent_run_drafts
                (workspace_id, run_id, method, platform, post_type, title, body_text, media_id,
                 carousel_slides, hashtags, link_url, graphic, picture_media_id,
                 review_state, reviewed_at, planned_for, post_kind, campaign, variant, callout,
                 tool, use_case, planned_at, publish_state, publish_at, post_id, publish_note,
                 written_for, validation_report, validation_content_hash, carousel_spec_json, render_preflight_json)
            SELECT workspace_id, run_id, method, platform, post_type, title, body_text, media_id,
                   carousel_slides, hashtags, link_url, graphic, picture_media_id,
                   @waitingState, NULL, NULL, post_kind, campaign, variant, callout,
                   tool, use_case, NULL, NULL, NULL, NULL, NULL,
                   written_for, validation_report, validation_content_hash, carousel_spec_json, render_preflight_json
              FROM content_creator.agent_run_drafts
             WHERE workspace_id = @workspaceId
               AND id = @sourceDraftId
            RETURNING id;
            """,
            new
            {
                workspaceId,
                sourceDraftId = item.DraftId,
                waitingState = DraftReviewStates.Waiting,
            },
            tx,
            cancellationToken: ct));

        if (newDraftId is null)
        {
            await tx.RollbackAsync(ct);
            return NotFound<RecycledDraftResult>("The source draft for this queue item no longer exists.");
        }

        var nextPosition = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT COALESCE(MAX(position) + 1, 0)
              FROM geek_publishing.smart_queue_items
             WHERE workspace_id = @workspaceId AND queue_id = @QueueId;
            """, new { workspaceId, command.QueueId }, tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_publishing.smart_queue_items
               SET draft_id = @newDraftId,
                   position = @nextPosition,
                   recycle_count = recycle_count + 1,
                   status = @queuedStatus,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @ItemId;
            """,
            new
            {
                workspaceId,
                command.ItemId,
                newDraftId = newDraftId.Value,
                nextPosition,
                queuedStatus = SmartQueueItemStatuses.Queued,
            },
            tx,
            cancellationToken: ct));

        var updatedItem = await conn.QuerySingleAsync<ItemRow>(new CommandDefinition($"""
            SELECT {ItemColumns}
              FROM geek_publishing.smart_queue_items i
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = i.draft_id AND d.workspace_id = i.workspace_id
             WHERE i.workspace_id = @workspaceId AND i.id = @ItemId;
            """, new { workspaceId, command.ItemId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        return Result<RecycledDraftResult>.Success(new RecycledDraftResult(newDraftId.Value, item.DraftId, updatedItem.ToModel()));
    }

    public async Task<Result<IReadOnlyList<DueEvergreenRecycle>>> ListPendingEvergreenRecyclesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<DueEvergreenRow>(new CommandDefinition("""
            SELECT q.workspace_id AS WorkspaceId,
                   q.id AS QueueId,
                   i.id AS ItemId,
                   i.draft_id AS DraftId,
                   q.min_recycle_days AS MinRecycleDays,
                   i.last_scheduled_at AS LastScheduledAt
              FROM geek_publishing.smart_queue_items i
              JOIN geek_publishing.smart_queues q
                ON q.id = i.queue_id AND q.workspace_id = i.workspace_id
             WHERE q.is_paused = FALSE
               AND q.evergreen_enabled = TRUE
               AND i.status = @scheduledStatus
               AND i.last_scheduled_at IS NOT NULL
             ORDER BY i.last_scheduled_at, i.id
             LIMIT 5000;
            """, new { scheduledStatus = SmartQueueItemStatuses.Scheduled }, cancellationToken: ct));

        var results = rows.Select(r => new DueEvergreenRecycle(
            r.WorkspaceId,
            r.QueueId,
            r.ItemId,
            r.DraftId,
            r.MinRecycleDays,
            r.LastScheduledAt,
            r.LastScheduledAt.AddDays(r.MinRecycleDays))).ToList();

        return Result<IReadOnlyList<DueEvergreenRecycle>>.Success(results);
    }

    public async Task<Result<IReadOnlyList<DateTimeOffset>>> ListOccupiedAccountTimesAsync(
        Guid workspaceId, Guid accountId, DateTimeOffset fromUtc, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || accountId == Guid.Empty)
            return Invalid<IReadOnlyList<DateTimeOffset>>("A workspace and account id are required.");

        await using var conn = await OpenAsync(db, ct);
        var times = await conn.QueryAsync<DateTimeOffset>(new CommandDefinition("""
            SELECT scheduled_for
              FROM geek_publishing.posts
             WHERE workspace_id = @workspaceId
               AND account_id = @accountId
               AND scheduled_for >= @fromUtc
               AND status IN (@scheduledStatus, @publishingStatus)
             ORDER BY scheduled_for;
            """,
            new
            {
                workspaceId,
                accountId,
                fromUtc = fromUtc.ToUniversalTime(),
                scheduledStatus = PostStatuses.Scheduled,
                publishingStatus = PostStatuses.Publishing,
            },
            cancellationToken: ct));

        return Result<IReadOnlyList<DateTimeOffset>>.Success(times.ToList());
    }

    private static async Task<Result<SmartQueueDetail>> ReadDetailAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid workspaceId, Guid queueId, CancellationToken ct)
    {
        var q = await conn.QuerySingleOrDefaultAsync<QueueRow>(new CommandDefinition($"""
            SELECT {QueueColumns}
              FROM geek_publishing.smart_queues
             WHERE workspace_id = @workspaceId AND id = @queueId;
            """, new { workspaceId, queueId }, tx, cancellationToken: ct));
        if (q is null)
            return NotFound<SmartQueueDetail>("No smart queue of this workspace has that id.");

        var slots = (await conn.QueryAsync<SlotRow>(new CommandDefinition($"""
            SELECT {SlotColumns}
              FROM geek_publishing.smart_queue_slots
             WHERE workspace_id = @workspaceId AND queue_id = @queueId
             ORDER BY day_of_week, local_hour, local_minute, id;
            """, new { workspaceId, queueId }, tx, cancellationToken: ct))).Select(r => r.ToModel()).ToList();

        var items = (await conn.QueryAsync<ItemRow>(new CommandDefinition($"""
            SELECT {ItemColumns}
              FROM geek_publishing.smart_queue_items i
              LEFT JOIN content_creator.agent_run_drafts d
                ON d.id = i.draft_id AND d.workspace_id = i.workspace_id
             WHERE i.workspace_id = @workspaceId
               AND i.queue_id = @queueId
               AND i.status <> @removedStatus
             ORDER BY i.position, i.created_at, i.id;
            """, new { workspaceId, queueId, removedStatus = SmartQueueItemStatuses.Removed }, tx, cancellationToken: ct))).Select(r => r.ToModel()).ToList();

        return Result<SmartQueueDetail>.Success(new SmartQueueDetail(q.ToModel(), slots, items));
    }

    private static string? ValidateQueueFields(string? name, string? category, int minRecycleDays, string? timeZone)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > StrategyAndQueueLimits.MaxQueueNameLength)
            return $"Queue name must be 1 to {StrategyAndQueueLimits.MaxQueueNameLength} characters.";
        if (!string.IsNullOrWhiteSpace(category) && category.Trim().Length > StrategyAndQueueLimits.MaxQueueCategoryLength)
            return $"Queue category must be at most {StrategyAndQueueLimits.MaxQueueCategoryLength} characters.";
        if (minRecycleDays is < StrategyAndQueueLimits.MinRecycleDays or > StrategyAndQueueLimits.MaxRecycleDays)
            return $"minRecycleDays must be between {StrategyAndQueueLimits.MinRecycleDays} and {StrategyAndQueueLimits.MaxRecycleDays}.";
        if (string.IsNullOrWhiteSpace(timeZone) || timeZone.Trim().Length > StrategyAndQueueLimits.MaxTimeZoneLength)
            return $"timeZone must be 1 to {StrategyAndQueueLimits.MaxTimeZoneLength} characters.";
        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZone.Trim());
        }
        catch (TimeZoneNotFoundException)
        {
            return $"Unknown IANA/system time zone '{timeZone.Trim()}'.";
        }
        catch (InvalidTimeZoneException)
        {
            return $"Invalid time zone '{timeZone.Trim()}'.";
        }
        return null;
    }

    private sealed class QueueRow
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public string Name { get; set; } = "";
        public string Category { get; set; } = "";
        public string Platform { get; set; } = "";
        public Guid AccountId { get; set; }
        public bool IsPaused { get; set; }
        public bool EvergreenEnabled { get; set; }
        public int MinRecycleDays { get; set; }
        public string TimeZone { get; set; } = "America/New_York";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public SmartQueue ToModel() => new(
            Id, WorkspaceId, Name, Category, Platform, AccountId, IsPaused,
            EvergreenEnabled, MinRecycleDays, TimeZone, CreatedAt, UpdatedAt);
    }

    private sealed class SlotRow
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public Guid QueueId { get; set; }
        public short DayOfWeek { get; set; }
        public short LocalHour { get; set; }
        public short LocalMinute { get; set; }
        public bool IsActive { get; set; }

        public SmartQueueSlot ToModel() => new(Id, WorkspaceId, QueueId, DayOfWeek, LocalHour, LocalMinute, IsActive);
    }

    private sealed class ItemRow
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public Guid QueueId { get; set; }
        public Guid DraftId { get; set; }
        public int Position { get; set; }
        public int RecycleCount { get; set; }
        public DateTimeOffset? LastScheduledAt { get; set; }
        public string Status { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }
        public string? DraftTitle { get; set; }
        public string? DraftPostType { get; set; }
        public string? DraftReviewState { get; set; }

        public SmartQueueItem ToModel() => new(
            Id, WorkspaceId, QueueId, DraftId, Position, RecycleCount, LastScheduledAt,
            Status, CreatedAt, UpdatedAt, DraftTitle, DraftPostType, DraftReviewState);
    }

    private sealed class DueEvergreenRow
    {
        public Guid WorkspaceId { get; set; }
        public Guid QueueId { get; set; }
        public Guid ItemId { get; set; }
        public Guid DraftId { get; set; }
        public int MinRecycleDays { get; set; }
        public DateTimeOffset LastScheduledAt { get; set; }
    }
}
