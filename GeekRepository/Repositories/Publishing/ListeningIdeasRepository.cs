using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// <c>geek_publishing.listening_digests</c> and <c>geek_publishing.content_ideas</c> over Dapper (migration 0145).
/// </summary>
public sealed class ListeningIdeasRepository(IDbConnectionFactory db, ILogger<ListeningIdeasRepository> logger) : IListeningIdeasStore
{
    private const string DigestColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        trigger_kind AS TriggerKind,
        period_start AS PeriodStart,
        period_end AS PeriodEnd,
        input_signal_count AS InputSignalCount,
        raw_cluster_count AS RawClusterCount,
        deduplicated_count AS DeduplicatedCount,
        rejected_count AS RejectedCount,
        model_used AS ModelUsed,
        status AS Status,
        status_reason AS StatusReason,
        created_at AS CreatedAt
        """;

    private const string IdeaColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        digest_id AS DigestId,
        topic AS Topic,
        recommended_angle AS RecommendedAngle,
        signal_count AS SignalCount,
        relevance_score AS RelevanceScore,
        urgency AS Urgency,
        evidence_urls AS EvidenceUrls,
        suggested_formats AS SuggestedFormats,
        topic_fingerprint AS TopicFingerprint,
        status AS Status,
        promoted_run_id AS PromotedRunId,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    public async Task<Result<SaveListeningDigestResult>> SaveDigestWithIdeasAsync(
        Guid workspaceId, SaveListeningDigestCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || command is null)
            return Invalid<SaveListeningDigestResult>("A workspace and digest payload are required.");
        if (!ListeningTriggerKinds.All.Contains(command.TriggerKind, StringComparer.Ordinal))
            return Invalid<SaveListeningDigestResult>($"TriggerKind must be one of: {string.Join(", ", ListeningTriggerKinds.All)}.");
        if (!ListeningDigestStatuses.All.Contains(command.Status, StringComparer.Ordinal))
            return Invalid<SaveListeningDigestResult>($"Status must be one of: {string.Join(", ", ListeningDigestStatuses.All)}.");

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            var digestRow = await conn.QuerySingleAsync<DigestRow>(new CommandDefinition($"""
                INSERT INTO geek_publishing.listening_digests (
                    workspace_id, trigger_kind, period_start, period_end,
                    input_signal_count, raw_cluster_count, deduplicated_count, rejected_count,
                    model_used, status, status_reason
                )
                VALUES (
                    @workspaceId, @TriggerKind, @periodStart, @periodEnd,
                    @InputSignalCount, @RawClusterCount, @DeduplicatedCount, @RejectedCount,
                    @modelUsed, @Status, @statusReason
                )
                RETURNING {DigestColumns};
                """,
                new
                {
                    workspaceId,
                    command.TriggerKind,
                    periodStart = command.PeriodStart.ToUniversalTime(),
                    periodEnd = command.PeriodEnd.ToUniversalTime(),
                    command.InputSignalCount,
                    command.RawClusterCount,
                    command.DeduplicatedCount,
                    command.RejectedCount,
                    modelUsed = Blank(command.ModelUsed) ? null : command.ModelUsed!.Trim(),
                    command.Status,
                    statusReason = Blank(command.StatusReason) ? null : command.StatusReason!.Trim(),
                },
                tx,
                cancellationToken: ct));

            var savedIdeas = new List<ContentIdea>();
            foreach (var item in command.Ideas ?? [])
            {
                var topic = (item.Topic ?? string.Empty).Trim();
                var angle = (item.RecommendedAngle ?? string.Empty).Trim();
                if (topic.Length is < 1 or > 240 || angle.Length is < 1 or > 2000)
                {
                    await tx.RollbackAsync(ct);
                    return Invalid<SaveListeningDigestResult>("Each idea must have a topic (1..240 chars) and recommendedAngle (1..2000 chars).");
                }
                if (!ContentIdeaUrgencies.All.Contains(item.Urgency, StringComparer.Ordinal))
                {
                    await tx.RollbackAsync(ct);
                    return Invalid<SaveListeningDigestResult>($"Urgency must be one of: {string.Join(", ", ContentIdeaUrgencies.All)}.");
                }

                var score = Math.Clamp(Math.Round(item.RelevanceScore, 3, MidpointRounding.AwayFromZero), 0m, 1m);
                var ideaRow = await conn.QuerySingleAsync<IdeaRow>(new CommandDefinition($"""
                    INSERT INTO geek_publishing.content_ideas (
                        workspace_id, digest_id, topic, recommended_angle, signal_count,
                        relevance_score, urgency, evidence_urls, suggested_formats, topic_fingerprint, status
                    )
                    VALUES (
                        @workspaceId, @digestId, @topic, @angle, @signalCount,
                        @score, @Urgency, @evidenceUrls, @suggestedFormats, @fingerprint, @initialStatus
                    )
                    RETURNING {IdeaColumns};
                    """,
                    new
                    {
                        workspaceId,
                        digestId = digestRow.Id,
                        topic,
                        angle,
                        signalCount = Math.Max(1, item.SignalCount),
                        score,
                        item.Urgency,
                        evidenceUrls = (item.EvidenceUrls ?? []).Where(u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.Ordinal).ToArray(),
                        suggestedFormats = (item.SuggestedFormats ?? []).Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.Ordinal).ToArray(),
                        fingerprint = (item.TopicFingerprint ?? string.Empty).Trim(),
                        initialStatus = ContentIdeaStatuses.New,
                    },
                    tx,
                    cancellationToken: ct));

                savedIdeas.Add(ideaRow.ToModel());
            }

            await tx.CommitAsync(ct);
            logger.LogInformation(
                "Listening digest {DigestId} saved for workspace {WorkspaceId} ({Status}, {IdeaCount} idea(s)).",
                digestRow.Id, workspaceId, digestRow.Status, savedIdeas.Count);
            return Result<SaveListeningDigestResult>.Success(new SaveListeningDigestResult(digestRow.ToModel(), savedIdeas));
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return NotFound<SaveListeningDigestResult>("No workspace has that id.");
        }
    }

    public async Task<Result<IReadOnlyList<ContentIdea>>> ListIdeasAsync(
        Guid workspaceId, string? status = null, int limit = 100, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<ContentIdea>>("A workspace is required.");
        if (!string.IsNullOrWhiteSpace(status) && !ContentIdeaStatuses.All.Contains(status.Trim(), StringComparer.Ordinal))
            return Invalid<IReadOnlyList<ContentIdea>>($"Status must be one of: {string.Join(", ", ContentIdeaStatuses.All)}.");

        var statusFilter = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        limit = Math.Clamp(limit, 1, 200);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<IdeaRow>(new CommandDefinition($"""
            SELECT {IdeaColumns}
              FROM geek_publishing.content_ideas
             WHERE workspace_id = @workspaceId
               AND (@statusFilter IS NULL OR status = @statusFilter)
             ORDER BY created_at DESC, id DESC
             LIMIT @limit;
            """, new { workspaceId, statusFilter, limit }, cancellationToken: ct));

        IReadOnlyList<ContentIdea> items = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<ContentIdea>>.Success(items);
    }

    public async Task<Result<ContentIdea>> GetIdeaAsync(Guid workspaceId, Guid ideaId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || ideaId == Guid.Empty)
            return Invalid<ContentIdea>("A workspace and idea id are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<IdeaRow>(new CommandDefinition($"""
            SELECT {IdeaColumns}
              FROM geek_publishing.content_ideas
             WHERE workspace_id = @workspaceId
               AND id = @ideaId;
            """, new { workspaceId, ideaId }, cancellationToken: ct));

        return row is null
            ? NotFound<ContentIdea>("No content idea has that id in this workspace.")
            : Result<ContentIdea>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<ListeningDigest>>> ListDigestsAsync(
        Guid workspaceId, int limit = 10, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<ListeningDigest>>("A workspace is required.");
        limit = Math.Clamp(limit, 1, 100);

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<DigestRow>(new CommandDefinition($"""
            SELECT {DigestColumns}
              FROM geek_publishing.listening_digests
             WHERE workspace_id = @workspaceId
             ORDER BY created_at DESC, id DESC
             LIMIT @limit;
            """, new { workspaceId, limit }, cancellationToken: ct));

        IReadOnlyList<ListeningDigest> items = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<ListeningDigest>>.Success(items);
    }

    public async Task<Result<ContentIdea>> UpdateIdeaStatusAsync(
        Guid workspaceId, Guid ideaId, UpdateContentIdeaStatusCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || ideaId == Guid.Empty || command is null)
            return Invalid<ContentIdea>("A workspace, idea id, and status are required.");
        var nextStatus = (command.Status ?? string.Empty).Trim();
        if (!ContentIdeaStatuses.OperatorEditable.Contains(nextStatus, StringComparer.Ordinal))
            return Invalid<ContentIdea>($"Status must be one of: {string.Join(", ", ContentIdeaStatuses.OperatorEditable)}.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<IdeaRow>(new CommandDefinition($"""
            UPDATE geek_publishing.content_ideas
               SET status = @nextStatus,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @ideaId
               AND status <> @queuedStatus
            RETURNING {IdeaColumns};
            """,
            new { workspaceId, ideaId, nextStatus, queuedStatus = ContentIdeaStatuses.QueuedForRun },
            cancellationToken: ct));

        if (row is not null)
            return Result<ContentIdea>.Success(row.ToModel());

        var existing = await GetIdeaAsync(workspaceId, ideaId, ct);
        if (!existing.IsSuccess) return existing;
        return Conflict<ContentIdea>("An idea already promoted to a repurposing run cannot have its status changed.");
    }

    public async Task<Result<ContentIdea>> MarkIdeaPromotedAsync(
        Guid workspaceId, Guid ideaId, PromoteContentIdeaCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || ideaId == Guid.Empty || command is null || command.PromotedRunId == Guid.Empty)
            return Invalid<ContentIdea>("A workspace, idea id, and promotedRunId are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<IdeaRow>(new CommandDefinition($"""
            UPDATE geek_publishing.content_ideas
               SET status = @queuedStatus,
                   promoted_run_id = @promotedRunId,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @ideaId
               AND status = @newStatus
            RETURNING {IdeaColumns};
            """,
            new
            {
                workspaceId,
                ideaId,
                queuedStatus = ContentIdeaStatuses.QueuedForRun,
                newStatus = ContentIdeaStatuses.New,
                promotedRunId = command.PromotedRunId,
            },
            cancellationToken: ct));

        if (row is not null)
            return Result<ContentIdea>.Success(row.ToModel());

        var existing = await GetIdeaAsync(workspaceId, ideaId, ct);
        if (!existing.IsSuccess) return existing;
        return Conflict<ContentIdea>($"Idea is already '{existing.Value!.Status}' and cannot be promoted again.");
    }

    public async Task<Result<IReadOnlyList<InboxIntentAggregate>>> GetRecentInboxIntentAggregatesAsync(
        Guid workspaceId, int days = 7, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<InboxIntentAggregate>>("A workspace is required.");
        var since = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 30));

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<AggregateRow>(new CommandDefinition("""
            SELECT intent AS Intent,
                   sentiment AS Sentiment,
                   risk_level AS RiskLevel,
                   COUNT(*)::int AS Count
              FROM geek_publishing.inbox_triage
             WHERE workspace_id = @workspaceId
               AND status = @completedStatus
               AND created_at >= @since
               AND expires_at > now()
             GROUP BY intent, sentiment, risk_level
             ORDER BY COUNT(*) DESC, intent ASC;
            """,
            new { workspaceId, completedStatus = InboxTriageStatuses.Completed, since },
            cancellationToken: ct));

        IReadOnlyList<InboxIntentAggregate> items = rows
            .Select(r => new InboxIntentAggregate(r.Intent, r.Sentiment, r.RiskLevel, r.Count))
            .ToList();
        return Result<IReadOnlyList<InboxIntentAggregate>>.Success(items);
    }

    public async Task<Result<RecentWorkspaceCopyCorpus>> GetRecentDeduplicationCorpusAsync(
        Guid workspaceId, int days = 30, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<RecentWorkspaceCopyCorpus>("A workspace is required.");
        var since = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(days, 1, 90));

        await using var conn = await OpenAsync(db, ct);
        var postBodies = (await conn.QueryAsync<string>(new CommandDefinition("""
            SELECT body_text
              FROM geek_publishing.posts
             WHERE workspace_id = @workspaceId
               AND status = @publishedStatus
               AND COALESCE(published_at, created_at) >= @since
               AND body_text IS NOT NULL
               AND btrim(body_text) <> ''
             ORDER BY COALESCE(published_at, created_at) DESC
             LIMIT 300;
            """,
            new { workspaceId, publishedStatus = PostStatuses.Published, since },
            cancellationToken: ct))).ToList();

        var recentIdeas = (await conn.QueryAsync<RecentIdeaRow>(new CommandDefinition("""
            SELECT id AS Id,
                   topic AS Topic,
                   recommended_angle AS RecommendedAngle,
                   topic_fingerprint AS TopicFingerprint
              FROM geek_publishing.content_ideas
             WHERE workspace_id = @workspaceId
               AND created_at >= @since
             ORDER BY created_at DESC
             LIMIT 300;
            """,
            new { workspaceId, since },
            cancellationToken: ct)))
            .Select(r => new RecentIdeaFingerprint(r.Id, r.Topic, r.RecommendedAngle, r.TopicFingerprint))
            .ToList();

        return Result<RecentWorkspaceCopyCorpus>.Success(new RecentWorkspaceCopyCorpus(postBodies, recentIdeas));
    }

    public async Task<Result<IReadOnlyList<ScheduledListeningWorkspace>>> ListWorkspacesForScheduledDigestAsync(
        CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ScheduledWorkspaceRow>(new CommandDefinition("""
            SELECT m.workspace_id AS WorkspaceId,
                   COALESCE(MAX(d.created_at) + interval '7 days', now() + interval '7 days') AS NextDueAt
              FROM geek_workspaces.brand_monitors m
              LEFT JOIN geek_publishing.listening_digests d
                     ON d.workspace_id = m.workspace_id
             WHERE m.is_active = true
             GROUP BY m.workspace_id;
            """, cancellationToken: ct));

        IReadOnlyList<ScheduledListeningWorkspace> items = rows
            .Select(r => new ScheduledListeningWorkspace(r.WorkspaceId, Utc(r.NextDueAt)))
            .ToList();
        return Result<IReadOnlyList<ScheduledListeningWorkspace>>.Success(items);
    }

    private sealed class DigestRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string TriggerKind { get; init; } = "";
        public DateTime PeriodStart { get; init; }
        public DateTime PeriodEnd { get; init; }
        public int InputSignalCount { get; init; }
        public int RawClusterCount { get; init; }
        public int DeduplicatedCount { get; init; }
        public int RejectedCount { get; init; }
        public string? ModelUsed { get; init; }
        public string Status { get; init; } = "";
        public string? StatusReason { get; init; }
        public DateTime CreatedAt { get; init; }

        public ListeningDigest ToModel() => new(
            Id, WorkspaceId, TriggerKind, Utc(PeriodStart), Utc(PeriodEnd),
            InputSignalCount, RawClusterCount, DeduplicatedCount, RejectedCount,
            ModelUsed, Status, StatusReason, Utc(CreatedAt));
    }

    private sealed class IdeaRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid? DigestId { get; init; }
        public string Topic { get; init; } = "";
        public string RecommendedAngle { get; init; } = "";
        public int SignalCount { get; init; }
        public decimal RelevanceScore { get; init; }
        public string Urgency { get; init; } = "";
        public string[] EvidenceUrls { get; init; } = [];
        public string[] SuggestedFormats { get; init; } = [];
        public string TopicFingerprint { get; init; } = "";
        public string Status { get; init; } = "";
        public Guid? PromotedRunId { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public ContentIdea ToModel() => new(
            Id, WorkspaceId, DigestId, Topic, RecommendedAngle, SignalCount, RelevanceScore,
            Urgency, EvidenceUrls ?? [], SuggestedFormats ?? [], TopicFingerprint, Status,
            PromotedRunId, Utc(CreatedAt), Utc(UpdatedAt));
    }

    private sealed class AggregateRow
    {
        public string Intent { get; init; } = "";
        public string Sentiment { get; init; } = "";
        public string RiskLevel { get; init; } = "";
        public int Count { get; init; }
    }

    private sealed class RecentIdeaRow
    {
        public Guid Id { get; init; }
        public string Topic { get; init; } = "";
        public string RecommendedAngle { get; init; } = "";
        public string TopicFingerprint { get; init; } = "";
    }

    private sealed class ScheduledWorkspaceRow
    {
        public Guid WorkspaceId { get; init; }
        public DateTime NextDueAt { get; init; }
    }
}
