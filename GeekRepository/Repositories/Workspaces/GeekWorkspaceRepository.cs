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
/// demo account's when GeekAPI says so; never unmarked. Logs carry ids and codes, never a name.
/// </summary>
public sealed class GeekWorkspaceRepository(IDbConnectionFactory db, ILogger<GeekWorkspaceRepository> logger) : IWorkspaceStore
{
    internal const string Columns = """
        id AS Id,
        owner_user_id AS OwnerUserId,
        name AS Name,
        storage_quota_bytes AS StorageQuotaBytes,
        created_at AS CreatedAt,
        demo AS Demo
        """;

    public async Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (ownerUserId == Guid.Empty) return Invalid<Workspace>("An owner is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<WorkspaceRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_workspaces.workspaces WHERE owner_user_id = @ownerUserId;",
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
            var row = await conn.QuerySingleAsync<WorkspaceRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.workspaces (owner_user_id, name, demo)
                VALUES (@OwnerUserId, @Name, @Demo)
                RETURNING {Columns};
                """,
                new { command.OwnerUserId, Name = name, command.Demo }, cancellationToken: ct));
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

    internal sealed class WorkspaceRow
    {
        public Guid Id { get; init; }
        public Guid OwnerUserId { get; init; }
        public string Name { get; init; } = "";
        public long StorageQuotaBytes { get; init; }
        public DateTime CreatedAt { get; init; }
        public bool Demo { get; init; }

        public Workspace ToModel() => new(Id, OwnerUserId, Name, StorageQuotaBytes, Utc(CreatedAt), Demo);
    }
}
