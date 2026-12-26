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

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// geek_workspaces.workspaces over Dapper: one workspace per GeekOAuth user, made only by an explicit sign-up, and marked once as the
/// demo account's when GeekAPI says so; never unmarked. The demo's workspace is recorded once as holding its copy of the RAG owner's data
/// (demo_filled_at), and never cleared. operator_since marks the workspace of a person holding GeekOAuth's operator role, set and cleared
/// by GeekAPI from the token. Logs carry ids and codes, never a name.
/// </summary>
public sealed class GeekWorkspaceRepository(IDbConnectionFactory db, ILogger<GeekWorkspaceRepository> logger) : IWorkspaceStore, IOperatorWorkspaces
{
    internal const string Columns = """
        id AS Id,
        owner_user_id AS OwnerUserId,
        name AS Name,
        storage_quota_bytes AS StorageQuotaBytes,
        created_at AS CreatedAt,
        demo AS Demo,
        demo_filled_at AS DemoFilledAt,
        operator_since AS OperatorSince,
        ai_consent_accepted_at AS AiConsentAcceptedAt
        """;

    public async Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (ownerUserId == Guid.Empty) return Invalid<Workspace>("An owner is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_workspaces.workspaces WHERE owner_user_id = @ownerUserId ORDER BY created_at ASC LIMIT 1;",
            new { ownerUserId }, cancellationToken: ct));
        return row is null ? NotFound<Workspace>("That person has no workspace yet.") : Result<Workspace>.Success(row.ToModel());
    }

    public async Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<Workspace>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_workspaces.workspaces WHERE id = @workspaceId;",
            new { workspaceId }, cancellationToken: ct));
        return row is null ? NotFound<Workspace>("No workspace has that id.") : Result<Workspace>.Success(row.ToModel());
    }

    public async Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default)
    {
        if (command is null) return Invalid<Workspace>("A workspace is required.");
        if (command.OwnerUserId == Guid.Empty) return Invalid<Workspace>("An owner is required.");
        if (Blank(command.Name)) return Invalid<Workspace>("A name is required.");
        var name = command.Name.Trim();
        if (name.Length > 255) return Invalid<Workspace>("A name is at most 255 characters.");
        if (HasControl(name)) return Invalid<Workspace>("A name cannot hold control characters.");

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            var alreadyOwned = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM geek_workspaces.workspaces WHERE owner_user_id = @OwnerUserId);",
                new { command.OwnerUserId }, tx, cancellationToken: ct));
            if (alreadyOwned)
            {
                logger.LogWarning("A repurposing workspace was refused: the owner already has one.");
                return Conflict<Workspace>("That person already has a workspace.");
            }
            var row = await conn.QuerySingleAsync<WorkspaceRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.workspaces (owner_user_id, name, demo)
                VALUES (@OwnerUserId, @Name, @Demo)
                RETURNING {Columns};
                """,
                new { command.OwnerUserId, Name = name, command.Demo }, tx, cancellationToken: ct));
            await conn.ExecuteAsync(new CommandDefinition($"""
                INSERT INTO geek_workspaces.workspace_members (workspace_id, user_id, role, invited_by_user_id)
                VALUES (@WorkspaceId, @OwnerUserId, '{WorkspaceRoles.Owner}', @OwnerUserId)
                ON CONFLICT (workspace_id, user_id) DO NOTHING;
                """,
                new { WorkspaceId = row.Id, row.OwnerUserId }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            // Ids only: a new workspace starts with no accounts, runs or drafts, so the log says when and for whom one was made.
            logger.LogInformation("Workspace {WorkspaceId} was made for GeekOAuth user {OwnerUserId} (demo {Demo}).", row.Id, row.OwnerUserId, row.Demo);
            return Result<Workspace>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            logger.LogWarning("A repurposing workspace was refused: the owner already has one.");
            return Conflict<Workspace>("That person already has a workspace.");
        }
    }

    public async Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<Workspace>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.workspaces SET demo = true WHERE id = @workspaceId
            RETURNING {Columns};
            """, new { workspaceId }, cancellationToken: ct));
        if (row is null) return NotFound<Workspace>("No workspace has that id.");
        logger.LogInformation("Workspace {WorkspaceId} is recorded as the demo account's.", workspaceId);
        return Result<Workspace>.Success(row.ToModel());
    }

    /// <summary>
    /// Sets demo_filled_at on the demo account's workspace when it has none; a time already there stays. Only a workspace marked demo is
    /// written, which 0117's check holds as well: any other is a conflict, and none at all is not_found.
    /// </summary>
    public async Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<Workspace>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.workspaces SET demo_filled_at = COALESCE(demo_filled_at, now())
             WHERE id = @workspaceId
               AND demo
            RETURNING {Columns};
            """, new { workspaceId }, cancellationToken: ct));
        if (row is not null)
        {
            logger.LogInformation("Workspace {WorkspaceId} holds the demo's copy of the RAG owner's data.", workspaceId);
            return Result<Workspace>.Success(row.ToModel());
        }

        var exists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM geek_workspaces.workspaces WHERE id = @workspaceId);", new { workspaceId }, cancellationToken: ct));
        if (!exists) return NotFound<Workspace>("No workspace has that id.");
        logger.LogWarning("Workspace {WorkspaceId} was not recorded as filled: it is not the demo account's.", workspaceId);
        return Conflict<Workspace>("Only the demo account's workspace holds a copy of the RAG owner's data.");
    }

    /// <summary>Sets operator_since when marking (keeping a time already there) and clears it when not.</summary>
    public async Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<Workspace>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.workspaces
               SET operator_since = CASE WHEN @isOperator THEN COALESCE(operator_since, now()) ELSE NULL END
             WHERE id = @workspaceId
            RETURNING {Columns};
            """, new { workspaceId, isOperator }, cancellationToken: ct));
        if (row is null) return NotFound<Workspace>("No workspace has that id.");
        logger.LogInformation("Workspace {WorkspaceId} is {State} as an operator's.", workspaceId, isOperator ? "recorded" : "no longer recorded");
        return Result<Workspace>.Success(row.ToModel());
    }

    public async Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition($"""
            SELECT {Columns} FROM geek_workspaces.workspaces
             WHERE operator_since IS NOT NULL AND NOT demo
             ORDER BY operator_since DESC
             LIMIT 1;
            """, cancellationToken: ct));
        return row is null
            ? NotFound<Workspace>("Nobody holding GeekOAuth's operator role has signed in to Geek-Social-v2 yet.")
            : Result<Workspace>.Success(row.ToModel());
    }

    public async Task<Result<Workspace>> AcceptAiConsentAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<Workspace>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.workspaces
               SET ai_consent_accepted_at = COALESCE(ai_consent_accepted_at, now())
             WHERE id = @workspaceId
            RETURNING {Columns};
            """, new { workspaceId }, cancellationToken: ct));
        if (row is null) return NotFound<Workspace>("No workspace has that id.");
        logger.LogInformation("Workspace {WorkspaceId} recorded AI triage and reply drafting consent.", workspaceId);
        return Result<Workspace>.Success(row.ToModel());
    }

    internal sealed class WorkspaceRow
    {
        public Guid Id { get; init; }
        public Guid OwnerUserId { get; init; }
        public string Name { get; init; } = "";
        public long StorageQuotaBytes { get; init; }
        public DateTime CreatedAt { get; init; }
        public bool Demo { get; init; }
        public DateTime? DemoFilledAt { get; init; }
        public DateTime? OperatorSince { get; init; }
        public DateTime? AiConsentAcceptedAt { get; init; }

        public Workspace ToModel() => new(Id, OwnerUserId, Name, StorageQuotaBytes, Utc(CreatedAt), Demo, Utc(DemoFilledAt), Utc(OperatorSince), Utc(AiConsentAcceptedAt));
    }
}
