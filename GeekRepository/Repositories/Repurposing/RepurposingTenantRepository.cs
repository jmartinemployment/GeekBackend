using Dapper;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Repurposing.RepurposingDb;

namespace GeekRepository.Repositories.Repurposing;

/// <summary>
/// geek_repurposing.tenants over Dapper: one tenant per GeekOAuth user, made only by an explicit sign-up. Logs carry ids and
/// codes, never a name.
/// </summary>
public sealed class RepurposingTenantRepository(IDbConnectionFactory db, ILogger<RepurposingTenantRepository> logger) : IRepurposingTenantStore
{
    internal const string Columns = """
        id AS Id,
        owner_user_id AS OwnerUserId,
        name AS Name,
        storage_quota_bytes AS StorageQuotaBytes,
        created_at AS CreatedAt
        """;

    public async Task<Result<RepurposingTenant>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (ownerUserId == Guid.Empty) return Invalid<RepurposingTenant>("An owner is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<TenantRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.tenants WHERE owner_user_id = @ownerUserId;",
            new { ownerUserId }, cancellationToken: ct));
        return row is null ? NotFound<RepurposingTenant>("That person has no tenant yet.") : Result<RepurposingTenant>.Success(row.ToModel());
    }

    public async Task<Result<RepurposingTenant>> GetAsync(Guid tenantId, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty) return Invalid<RepurposingTenant>("A tenant is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<TenantRow>(new CommandDefinition(
            $"SELECT {Columns} FROM geek_repurposing.tenants WHERE id = @tenantId;",
            new { tenantId }, cancellationToken: ct));
        return row is null ? NotFound<RepurposingTenant>("No tenant has that id.") : Result<RepurposingTenant>.Success(row.ToModel());
    }

    public async Task<Result<RepurposingTenant>> CreateAsync(CreateRepurposingTenantCommand command, CancellationToken ct = default)
    {
        if (command is null) return Invalid<RepurposingTenant>("A tenant is required.");
        if (command.OwnerUserId == Guid.Empty) return Invalid<RepurposingTenant>("An owner is required.");
        if (Blank(command.Name)) return Invalid<RepurposingTenant>("A name is required.");
        var name = command.Name.Trim();
        if (name.Length > 255) return Invalid<RepurposingTenant>("A name is at most 255 characters.");
        if (HasControl(name)) return Invalid<RepurposingTenant>("A name cannot hold control characters.");

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<TenantRow>(new CommandDefinition($"""
                INSERT INTO geek_repurposing.tenants (owner_user_id, name)
                VALUES (@OwnerUserId, @Name)
                RETURNING {Columns};
                """,
                new { command.OwnerUserId, Name = name }, cancellationToken: ct));
            return Result<RepurposingTenant>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            logger.LogWarning("A repurposing tenant was refused: the owner already has one.");
            return Conflict<RepurposingTenant>("That person already has a tenant.");
        }
    }

    internal sealed class TenantRow
    {
        public Guid Id { get; init; }
        public Guid OwnerUserId { get; init; }
        public string Name { get; init; } = "";
        public long StorageQuotaBytes { get; init; }
        public DateTime CreatedAt { get; init; }

        public RepurposingTenant ToModel() => new(Id, OwnerUserId, Name, StorageQuotaBytes, Utc(CreatedAt));
    }
}
