using Dapper;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using GeekRepository.Repositories.ContentCreator.MultiAgent;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Publishing;

/// <summary>
/// Approval workflow transitions, immutable approval_events audit trail, draft_comments, and client_review_links over Dapper.
/// </summary>
public sealed class DraftApprovalRepository(IDbConnectionFactory db, ILogger<DraftApprovalRepository> logger)
    : IDraftApprovalStore, IClientReviewLinkStore
{
    private const string EventColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        draft_id AS DraftId,
        from_state AS FromState,
        to_state AS ToState,
        actor_type AS ActorType,
        actor_user_id AS ActorUserId,
        actor_label AS ActorLabel,
        validation_content_hash AS ValidationContentHash,
        comment AS Comment,
        created_at AS CreatedAt
        """;

    private const string CommentColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        draft_id AS DraftId,
        author_user_id AS AuthorUserId,
        author_display_name AS AuthorDisplayName,
        body AS Body,
        resolved_at AS ResolvedAt,
        created_at AS CreatedAt
        """;

    private const string LinkColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        draft_ids AS DraftIds,
        recipient_label AS RecipientLabel,
        expires_at AS ExpiresAt,
        revoked_at AS RevokedAt,
        created_by_user_id AS CreatedByUserId,
        created_at AS CreatedAt
        """;

    public async Task<Result<AgentRunDraft>> TransitionReviewAsync(
        Guid workspaceId, Guid draftId, TransitionDraftReviewCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty)
            return Invalid<AgentRunDraft>("A workspace and a draft are required.");
        if (DraftApprovalLimits.TransitionProblem(command) is { } problem)
            return Invalid<AgentRunDraft>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            var current = await conn.QuerySingleOrDefaultAsync<AgentRunDraftRepository.DraftRow>(new CommandDefinition(
                $"SELECT {AgentRunDraftRepository.Columns} FROM content_creator.agent_run_drafts WHERE id = @draftId AND workspace_id = @workspaceId FOR UPDATE;",
                new { workspaceId, draftId }, tx, cancellationToken: ct));
            if (current is null)
            {
                await tx.RollbackAsync(ct);
                return NotFound<AgentRunDraft>("No draft has that id.");
            }

            if (DraftApprovalLimits.StateTransitionProblem(current.ReviewState, command.ToState) is { } stateProblem)
            {
                await tx.RollbackAsync(ct);
                return Conflict<AgentRunDraft>(stateProblem);
            }

            var isApproval = command.ToState == DraftReviewStates.Approved;
            var alreadySameState = string.Equals(current.ReviewState, command.ToState, StringComparison.Ordinal);

            var updated = await conn.QuerySingleAsync<AgentRunDraftRepository.DraftRow>(new CommandDefinition($"""
                UPDATE content_creator.agent_run_drafts
                   SET review_state = @ToState,
                       reviewed_at = CASE WHEN @isApproval THEN now() ELSE NULL END,
                       validation_report = COALESCE(@ValidationReport::jsonb, validation_report),
                       validation_content_hash = COALESCE(@ValidationContentHash, validation_content_hash),
                       updated_at = now()
                 WHERE id = @draftId
                   AND workspace_id = @workspaceId
                RETURNING {AgentRunDraftRepository.Columns};
                """,
                new
                {
                    workspaceId,
                    draftId,
                    command.ToState,
                    isApproval,
                    ValidationReport = JsonText(command.ValidationReport),
                    ValidationContentHash = string.IsNullOrWhiteSpace(command.ValidationContentHash) ? null : command.ValidationContentHash.Trim(),
                }, tx, cancellationToken: ct));

            if (!alreadySameState)
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO geek_publishing.approval_events
                        (workspace_id, draft_id, from_state, to_state, actor_type, actor_user_id, actor_label, validation_content_hash, comment)
                    VALUES
                        (@workspaceId, @draftId, @FromState, @ToState, @ActorType, @ActorUserId, @ActorLabel, @ValidationContentHash, @Comment);
                    """,
                    new
                    {
                        workspaceId,
                        draftId,
                        FromState = current.ReviewState,
                        command.ToState,
                        command.ActorType,
                        command.ActorUserId,
                        ActorLabel = command.ActorLabel.Trim(),
                        ValidationContentHash = string.IsNullOrWhiteSpace(command.ValidationContentHash)
                            ? updated.ValidationContentHash
                            : command.ValidationContentHash.Trim(),
                        Comment = string.IsNullOrWhiteSpace(command.Comment) ? null : command.Comment.Trim(),
                    }, tx, cancellationToken: ct));
            }

            if (command.AlsoAddComment && !string.IsNullOrWhiteSpace(command.Comment))
            {
                await conn.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO geek_publishing.draft_comments
                        (workspace_id, draft_id, author_user_id, author_display_name, body)
                    VALUES
                        (@workspaceId, @draftId, @ActorUserId, @ActorLabel, @Comment);
                    """,
                    new
                    {
                        workspaceId,
                        draftId,
                        command.ActorUserId,
                        ActorLabel = command.ActorLabel.Trim(),
                        Comment = command.Comment.Trim(),
                    }, tx, cancellationToken: ct));
            }

            await tx.CommitAsync(ct);
            logger.LogInformation("Draft {DraftId} in workspace {WorkspaceId} transitioned {From} -> {To} by {ActorType}.",
                draftId, workspaceId, current.ReviewState, command.ToState, command.ActorType);
            return Result<AgentRunDraft>.Success(updated.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            logger.LogWarning("A review transition was refused by constraint {Constraint}.", ex.ConstraintName);
            return Invalid<AgentRunDraft>("The review state transition was refused by the database.");
        }
    }

    public async Task<Result<IReadOnlyList<ApprovalEvent>>> ListApprovalEventsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty)
            return Invalid<IReadOnlyList<ApprovalEvent>>("A workspace and a draft are required.");

        await using var conn = await OpenAsync(db, ct);
        var exists = await DraftExistsAsync(conn, workspaceId, draftId, ct);
        if (!exists) return NotFound<IReadOnlyList<ApprovalEvent>>("No draft has that id.");

        var rows = await conn.QueryAsync<ApprovalEventRow>(new CommandDefinition($"""
            SELECT {EventColumns}
              FROM geek_publishing.approval_events
             WHERE workspace_id = @workspaceId AND draft_id = @draftId
             ORDER BY created_at DESC, id DESC;
            """, new { workspaceId, draftId }, cancellationToken: ct));
        return Result<IReadOnlyList<ApprovalEvent>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<IReadOnlyList<DraftComment>>> ListCommentsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty)
            return Invalid<IReadOnlyList<DraftComment>>("A workspace and a draft are required.");

        await using var conn = await OpenAsync(db, ct);
        var exists = await DraftExistsAsync(conn, workspaceId, draftId, ct);
        if (!exists) return NotFound<IReadOnlyList<DraftComment>>("No draft has that id.");

        var rows = await conn.QueryAsync<DraftCommentRow>(new CommandDefinition($"""
            SELECT {CommentColumns}
              FROM geek_publishing.draft_comments
             WHERE workspace_id = @workspaceId AND draft_id = @draftId
             ORDER BY created_at ASC, id ASC;
            """, new { workspaceId, draftId }, cancellationToken: ct));
        return Result<IReadOnlyList<DraftComment>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<DraftComment>> AddCommentAsync(Guid workspaceId, Guid draftId, CreateDraftCommentCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty)
            return Invalid<DraftComment>("A workspace and a draft are required.");
        if (DraftApprovalLimits.CommentProblem(command) is { } problem)
            return Invalid<DraftComment>(problem);

        await using var conn = await OpenAsync(db, ct);
        var exists = await DraftExistsAsync(conn, workspaceId, draftId, ct);
        if (!exists) return NotFound<DraftComment>("No draft has that id.");

        var row = await conn.QuerySingleAsync<DraftCommentRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.draft_comments
                (workspace_id, draft_id, author_user_id, author_display_name, body)
            VALUES
                (@workspaceId, @draftId, @AuthorUserId, @AuthorDisplayName, @Body)
            RETURNING {CommentColumns};
            """,
            new
            {
                workspaceId,
                draftId,
                command.AuthorUserId,
                AuthorDisplayName = command.AuthorDisplayName.Trim(),
                Body = command.Body.Trim(),
            }, cancellationToken: ct));
        return Result<DraftComment>.Success(row.ToModel());
    }

    public async Task<Result<DraftComment>> ResolveCommentAsync(
        Guid workspaceId, Guid draftId, Guid commentId, ResolveDraftCommentCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || draftId == Guid.Empty || commentId == Guid.Empty)
            return Invalid<DraftComment>("A workspace, draft and comment id are required.");
        if (command is null) return Invalid<DraftComment>("A resolution value is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<DraftCommentRow>(new CommandDefinition($"""
            UPDATE geek_publishing.draft_comments
               SET resolved_at = CASE WHEN @Resolved THEN COALESCE(resolved_at, now()) ELSE NULL END
             WHERE id = @commentId
               AND workspace_id = @workspaceId
               AND draft_id = @draftId
            RETURNING {CommentColumns};
            """, new { workspaceId, draftId, commentId, command.Resolved }, cancellationToken: ct));
        return row is null ? NotFound<DraftComment>("No comment has that id.") : Result<DraftComment>.Success(row.ToModel());
    }

    // ----- Client Review Links -----

    public async Task<Result<ClientReviewLink>> CreateAsync(Guid workspaceId, CreateClientReviewLinkCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<ClientReviewLink>("A workspace is required.");
        if (DraftApprovalLimits.ReviewLinkProblem(command, DateTimeOffset.UtcNow) is { } problem)
            return Invalid<ClientReviewLink>(problem);

        var distinctDraftIds = command.DraftIds.Distinct().ToArray();

        await using var conn = await OpenAsync(db, ct);
        var ownedCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT count(*)::int
              FROM content_creator.agent_run_drafts
             WHERE workspace_id = @workspaceId
               AND id = ANY(@distinctDraftIds);
            """, new { workspaceId, distinctDraftIds }, cancellationToken: ct));
        if (ownedCount != distinctDraftIds.Length)
            return NotFound<ClientReviewLink>("One or more requested drafts do not belong to this workspace.");

        var row = await conn.QuerySingleAsync<ClientReviewLinkRow>(new CommandDefinition($"""
            INSERT INTO geek_publishing.client_review_links
                (workspace_id, token_hash, draft_ids, recipient_label, expires_at, created_by_user_id)
            VALUES
                (@workspaceId, @TokenHash, @distinctDraftIds, @RecipientLabel, @ExpiresAt, @CreatedByUserId)
            RETURNING {LinkColumns};
            """,
            new
            {
                workspaceId,
                TokenHash = command.TokenHash.ToLowerInvariant(),
                distinctDraftIds,
                RecipientLabel = command.RecipientLabel.Trim(),
                ExpiresAt = command.ExpiresAt.UtcDateTime,
                command.CreatedByUserId,
            }, cancellationToken: ct));
        return Result<ClientReviewLink>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<ClientReviewLink>>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<ClientReviewLink>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ClientReviewLinkRow>(new CommandDefinition($"""
            SELECT {LinkColumns}
              FROM geek_publishing.client_review_links
             WHERE workspace_id = @workspaceId
             ORDER BY created_at DESC, id DESC
             LIMIT 200;
            """, new { workspaceId }, cancellationToken: ct));
        return Result<IReadOnlyList<ClientReviewLink>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<ClientReviewLink>> RevokeAsync(Guid workspaceId, Guid linkId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || linkId == Guid.Empty)
            return Invalid<ClientReviewLink>("A workspace and review link id are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<ClientReviewLinkRow>(new CommandDefinition($"""
            UPDATE geek_publishing.client_review_links
               SET revoked_at = COALESCE(revoked_at, now())
             WHERE id = @linkId AND workspace_id = @workspaceId
            RETURNING {LinkColumns};
            """, new { workspaceId, linkId }, cancellationToken: ct));
        return row is null ? NotFound<ClientReviewLink>("No review link has that id.") : Result<ClientReviewLink>.Success(row.ToModel());
    }

    public async Task<Result<ClientReviewLinkLookup>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tokenHash) || tokenHash.Length != 64 || tokenHash.Any(c => !Uri.IsHexDigit(c)))
            return NotFound<ClientReviewLinkLookup>("This review link is not valid.");

        await using var conn = await OpenAsync(db, ct);
        var linkRow = await conn.QuerySingleOrDefaultAsync<ClientReviewLinkRow>(new CommandDefinition($"""
            SELECT {LinkColumns}
              FROM geek_publishing.client_review_links
             WHERE token_hash = @hash
               AND revoked_at IS NULL
               AND expires_at > now();
            """, new { hash = tokenHash.ToLowerInvariant() }, cancellationToken: ct));
        if (linkRow is null)
            return NotFound<ClientReviewLinkLookup>("This review link is invalid, expired, or revoked.");

        var link = linkRow.ToModel();
        var draftIds = link.DraftIds.ToArray();
        var draftRows = await conn.QueryAsync<AgentRunDraftRepository.DraftRow>(new CommandDefinition($"""
            SELECT {AgentRunDraftRepository.Columns}
              FROM content_creator.agent_run_drafts
             WHERE workspace_id = @WorkspaceId
               AND id = ANY(@draftIds)
             ORDER BY planned_at NULLS LAST, planned_for NULLS LAST, created_at ASC;
            """, new { link.WorkspaceId, draftIds }, cancellationToken: ct));

        var commentRows = await conn.QueryAsync<DraftCommentRow>(new CommandDefinition($"""
            SELECT {CommentColumns}
              FROM geek_publishing.draft_comments
             WHERE workspace_id = @WorkspaceId
               AND draft_id = ANY(@draftIds)
             ORDER BY created_at ASC, id ASC;
            """, new { link.WorkspaceId, draftIds }, cancellationToken: ct));

        return Result<ClientReviewLinkLookup>.Success(new ClientReviewLinkLookup(
            link,
            draftRows.Select(r => r.ToModel()).ToList(),
            commentRows.Select(r => r.ToModel()).ToList()));
    }

    private static Task<bool> DraftExistsAsync(NpgsqlConnection conn, Guid workspaceId, Guid draftId, CancellationToken ct) =>
        conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM content_creator.agent_run_drafts WHERE id = @draftId AND workspace_id = @workspaceId);",
            new { workspaceId, draftId }, cancellationToken: ct));

    private sealed class ApprovalEventRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid DraftId { get; init; }
        public string FromState { get; init; } = "";
        public string ToState { get; init; } = "";
        public string ActorType { get; init; } = "";
        public Guid? ActorUserId { get; init; }
        public string ActorLabel { get; init; } = "";
        public string? ValidationContentHash { get; init; }
        public string? Comment { get; init; }
        public DateTime CreatedAt { get; init; }

        public ApprovalEvent ToModel() => new(
            Id, WorkspaceId, DraftId, FromState, ToState, ActorType, ActorUserId, ActorLabel, ValidationContentHash, Comment, Utc(CreatedAt));
    }

    private sealed class DraftCommentRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid DraftId { get; init; }
        public Guid? AuthorUserId { get; init; }
        public string AuthorDisplayName { get; init; } = "";
        public string Body { get; init; } = "";
        public DateTime? ResolvedAt { get; init; }
        public DateTime CreatedAt { get; init; }

        public DraftComment ToModel() => new(
            Id, WorkspaceId, DraftId, AuthorUserId, AuthorDisplayName, Body, Utc(ResolvedAt), Utc(CreatedAt));
    }

    private sealed class ClientReviewLinkRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid[] DraftIds { get; init; } = [];
        public string RecipientLabel { get; init; } = "";
        public DateTime ExpiresAt { get; init; }
        public DateTime? RevokedAt { get; init; }
        public Guid CreatedByUserId { get; init; }
        public DateTime CreatedAt { get; init; }

        public ClientReviewLink ToModel() => new(
            Id, WorkspaceId, DraftIds, RecipientLabel, Utc(ExpiresAt), Utc(RevokedAt), CreatedByUserId, Utc(CreatedAt));
    }
}
