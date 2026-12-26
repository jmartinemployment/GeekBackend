using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// geek_workspaces.workspace_members over Dapper: multi-member workspace lookup and role management.
/// </summary>
public sealed class WorkspaceMemberRepository(IDbConnectionFactory db, ILogger<WorkspaceMemberRepository> logger) : IWorkspaceMemberStore
{
    private const string MemberColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        user_id AS UserId,
        role AS Role,
        invited_by_user_id AS InvitedByUserId,
        created_at AS CreatedAt,
        display_name AS DisplayName,
        email AS Email
        """;

    private const string MembershipJoinSelect = """
        SELECT w.id AS WorkspaceId,
               w.owner_user_id AS OwnerUserId,
               w.name AS WorkspaceName,
               w.storage_quota_bytes AS StorageQuotaBytes,
               w.created_at AS WorkspaceCreatedAt,
               w.demo AS Demo,
               w.demo_filled_at AS DemoFilledAt,
               w.operator_since AS OperatorSince,
               w.ai_consent_accepted_at AS AiConsentAcceptedAt,
               m.id AS MemberId,
               m.user_id AS MemberUserId,
               m.role AS MemberRole,
               m.invited_by_user_id AS InvitedByUserId,
               m.created_at AS MemberCreatedAt,
               m.display_name AS MemberDisplayName,
               m.email AS MemberEmail
          FROM geek_workspaces.workspace_members m
          JOIN geek_workspaces.workspaces w ON w.id = m.workspace_id
        """;

    public async Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty) return Invalid<WorkspaceMembership>("A user id is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MembershipJoinRow>(new CommandDefinition($"""
            {MembershipJoinSelect}
             WHERE m.user_id = @userId
             ORDER BY CASE WHEN m.role = 'owner' THEN 0 ELSE 1 END, m.created_at ASC
             LIMIT 1;
            """, new { userId }, cancellationToken: ct));

        if (row is not null)
            return Result<WorkspaceMembership>.Success(row.ToModel());

        // Fallback for any workspace created prior to backfill if the membership row has not yet been seeded.
        var owned = await conn.QuerySingleOrDefaultAsync<GeekWorkspaceRepository.WorkspaceRow>(new CommandDefinition(
            $"SELECT {GeekWorkspaceRepository.Columns} FROM geek_workspaces.workspaces WHERE owner_user_id = @userId ORDER BY created_at ASC LIMIT 1;",
            new { userId }, cancellationToken: ct));
        if (owned is null) return NotFound<WorkspaceMembership>("That person does not belong to a workspace yet.");

        var ws = owned.ToModel();
        var syntheticOwner = new WorkspaceMember(Guid.Empty, ws.Id, userId, WorkspaceRoles.Owner, userId, ws.CreatedAt);
        return Result<WorkspaceMembership>.Success(new WorkspaceMembership(ws, syntheticOwner));
    }

    public async Task<Result<IReadOnlyList<WorkspaceMembership>>> ListMembershipsForUserAsync(Guid userId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty) return Invalid<IReadOnlyList<WorkspaceMembership>>("A user id is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = (await conn.QueryAsync<MembershipJoinRow>(new CommandDefinition($"""
            {MembershipJoinSelect}
             WHERE m.user_id = @userId
             ORDER BY CASE WHEN m.role = 'owner' THEN 0 ELSE 1 END, w.created_at ASC, w.id ASC;
            """, new { userId }, cancellationToken: ct))).ToList();

        if (rows.Count > 0)
            return Result<IReadOnlyList<WorkspaceMembership>>.Success(rows.Select(r => r.ToModel()).ToList());

        var owned = (await conn.QueryAsync<GeekWorkspaceRepository.WorkspaceRow>(new CommandDefinition(
            $"SELECT {GeekWorkspaceRepository.Columns} FROM geek_workspaces.workspaces WHERE owner_user_id = @userId ORDER BY created_at ASC;",
            new { userId }, cancellationToken: ct))).ToList();
        var fallback = owned.Select(row =>
        {
            var ws = row.ToModel();
            return new WorkspaceMembership(ws, new WorkspaceMember(Guid.Empty, ws.Id, userId, WorkspaceRoles.Owner, userId, ws.CreatedAt));
        }).ToList();
        return Result<IReadOnlyList<WorkspaceMembership>>.Success(fallback);
    }

    public async Task<Result<WorkspaceMembership>> GetMembershipForUserInWorkspaceAsync(Guid userId, Guid workspaceId, CancellationToken ct = default)
    {
        if (userId == Guid.Empty || workspaceId == Guid.Empty)
            return Invalid<WorkspaceMembership>("A workspace and user id are required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<MembershipJoinRow>(new CommandDefinition($"""
            {MembershipJoinSelect}
             WHERE m.user_id = @userId AND m.workspace_id = @workspaceId
             LIMIT 1;
            """, new { userId, workspaceId }, cancellationToken: ct));

        if (row is not null)
            return Result<WorkspaceMembership>.Success(row.ToModel());

        var owned = await conn.QuerySingleOrDefaultAsync<GeekWorkspaceRepository.WorkspaceRow>(new CommandDefinition(
            $"SELECT {GeekWorkspaceRepository.Columns} FROM geek_workspaces.workspaces WHERE id = @workspaceId AND owner_user_id = @userId LIMIT 1;",
            new { userId, workspaceId }, cancellationToken: ct));
        if (owned is null) return NotFound<WorkspaceMembership>("You do not belong to that workspace.");

        var ws = owned.ToModel();
        var syntheticOwner = new WorkspaceMember(Guid.Empty, ws.Id, userId, WorkspaceRoles.Owner, userId, ws.CreatedAt);
        return Result<WorkspaceMembership>.Success(new WorkspaceMembership(ws, syntheticOwner));
    }

    public async Task<Result<WorkspaceMembership>> CreateAdditionalWorkspaceAsync(CreateClientWorkspaceCommand command, CancellationToken ct = default)
    {
        if (command is null) return Invalid<WorkspaceMembership>("A workspace is required.");
        if (command.OwnerUserId == Guid.Empty) return Invalid<WorkspaceMembership>("An owner is required.");
        if (Blank(command.Name)) return Invalid<WorkspaceMembership>("A name is required.");
        var name = command.Name.Trim();
        if (name.Length > 255) return Invalid<WorkspaceMembership>("A name is at most 255 characters.");
        if (HasControl(name)) return Invalid<WorkspaceMembership>("A name cannot hold control characters.");

        var displayName = NormalizeOptional(command.OwnerDisplayName, 160);
        var email = NormalizeOptional(command.OwnerEmail, 256);

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var wsRow = await conn.QuerySingleAsync<GeekWorkspaceRepository.WorkspaceRow>(new CommandDefinition($"""
            INSERT INTO geek_workspaces.workspaces (owner_user_id, name, demo)
            VALUES (@OwnerUserId, @Name, @Demo)
            RETURNING {GeekWorkspaceRepository.Columns};
            """,
            new { command.OwnerUserId, Name = name, command.Demo }, tx, cancellationToken: ct));

        var memberRow = await conn.QuerySingleAsync<MemberRow>(new CommandDefinition($"""
            INSERT INTO geek_workspaces.workspace_members (workspace_id, user_id, role, invited_by_user_id, display_name, email)
            VALUES (@WorkspaceId, @OwnerUserId, '{WorkspaceRoles.Owner}', @OwnerUserId, @DisplayName, @Email)
            RETURNING {MemberColumns};
            """,
            new { WorkspaceId = wsRow.Id, command.OwnerUserId, DisplayName = displayName, Email = email }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        logger.LogInformation("Additional client workspace {WorkspaceId} was made for user {OwnerUserId}.", wsRow.Id, command.OwnerUserId);
        return Result<WorkspaceMembership>.Success(new WorkspaceMembership(wsRow.ToModel(), memberRow.ToModel()));
    }

    public async Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<WorkspaceMember>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<MemberRow>(new CommandDefinition($"""
            SELECT {MemberColumns}
              FROM geek_workspaces.workspace_members
             WHERE workspace_id = @workspaceId
             ORDER BY CASE role
                          WHEN 'owner' THEN 0
                          WHEN 'admin' THEN 1
                          WHEN 'reviewer' THEN 2
                          WHEN 'editor' THEN 3
                          ELSE 4
                      END,
                      created_at ASC,
                      id ASC;
            """, new { workspaceId }, cancellationToken: ct));
        return Result<IReadOnlyList<WorkspaceMember>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<WorkspaceMember>("A workspace is required.");
        if (WorkspaceMemberLimits.Problem(command) is { } problem) return Invalid<WorkspaceMember>(problem);

        var displayName = NormalizeOptional(command.DisplayName, 160);
        var email = NormalizeOptional(command.Email, 256);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            var workspaceExists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM geek_workspaces.workspaces WHERE id = @workspaceId FOR SHARE);",
                new { workspaceId }, tx, cancellationToken: ct));
            if (!workspaceExists) return NotFound<WorkspaceMember>("No workspace has that id.");

            var existing = await conn.QuerySingleOrDefaultAsync<MemberRow>(new CommandDefinition($"""
                SELECT {MemberColumns}
                  FROM geek_workspaces.workspace_members
                 WHERE workspace_id = @workspaceId AND user_id = @UserId
                   FOR UPDATE;
                """, new { workspaceId, command.UserId }, tx, cancellationToken: ct));

            if (existing is not null && existing.Role == WorkspaceRoles.Owner && command.Role != WorkspaceRoles.Owner)
            {
                var ownerCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
                    SELECT count(*)::int
                      FROM geek_workspaces.workspace_members
                     WHERE workspace_id = @workspaceId AND role = '{WorkspaceRoles.Owner}';
                    """, new { workspaceId }, tx, cancellationToken: ct));
                if (ownerCount <= 1)
                    return Conflict<WorkspaceMember>("A workspace must keep at least one owner.");
            }

            var saved = await conn.QuerySingleAsync<MemberRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.workspace_members (workspace_id, user_id, role, invited_by_user_id, display_name, email)
                VALUES (@workspaceId, @UserId, @Role, @InvitedByUserId, @DisplayName, @Email)
                ON CONFLICT (workspace_id, user_id)
                DO UPDATE SET role = EXCLUDED.role,
                              display_name = COALESCE(EXCLUDED.display_name, geek_workspaces.workspace_members.display_name),
                              email = COALESCE(EXCLUDED.email, geek_workspaces.workspace_members.email)
                RETURNING {MemberColumns};
                """, new { workspaceId, command.UserId, command.Role, command.InvitedByUserId, DisplayName = displayName, Email = email }, tx, cancellationToken: ct));

            await tx.CommitAsync(ct);
            logger.LogInformation("Workspace {WorkspaceId} member {UserId} set to role {Role}.", workspaceId, command.UserId, command.Role);
            return Result<WorkspaceMember>.Success(saved.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            return Invalid<WorkspaceMember>("The workspace role is not recognized.");
        }
    }

    public async Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || userId == Guid.Empty)
            return Invalid<bool>("A workspace and user id are required.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var existing = await conn.QuerySingleOrDefaultAsync<MemberRow>(new CommandDefinition($"""
            SELECT {MemberColumns}
              FROM geek_workspaces.workspace_members
             WHERE workspace_id = @workspaceId AND user_id = @userId
               FOR UPDATE;
            """, new { workspaceId, userId }, tx, cancellationToken: ct));
        if (existing is null) return NotFound<bool>("No workspace member has that user id.");

        if (existing.Role == WorkspaceRoles.Owner)
        {
            var ownerCount = await conn.ExecuteScalarAsync<int>(new CommandDefinition($"""
                SELECT count(*)::int
                  FROM geek_workspaces.workspace_members
                 WHERE workspace_id = @workspaceId AND role = '{WorkspaceRoles.Owner}';
                """, new { workspaceId }, tx, cancellationToken: ct));
            if (ownerCount <= 1)
                return Conflict<bool>("A workspace must keep at least one owner.");
        }

        await conn.ExecuteAsync(new CommandDefinition("""
            DELETE FROM geek_workspaces.workspace_members
             WHERE workspace_id = @workspaceId AND user_id = @userId;
            """, new { workspaceId, userId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        logger.LogInformation("Removed member {UserId} from workspace {WorkspaceId}.", userId, workspaceId);
        return Result<bool>.Success(true);
    }

    private static string? NormalizeOptional(string? value, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > maxLen ? trimmed[..maxLen] : trimmed;
    }

    internal sealed class MemberRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid UserId { get; init; }
        public string Role { get; init; } = "";
        public Guid? InvitedByUserId { get; init; }
        public DateTime CreatedAt { get; init; }
        public string? DisplayName { get; init; }
        public string? Email { get; init; }

        public WorkspaceMember ToModel() => new(Id, WorkspaceId, UserId, Role, InvitedByUserId, Utc(CreatedAt), DisplayName, Email);
    }

    private sealed class MembershipJoinRow
    {
        public Guid WorkspaceId { get; init; }
        public Guid OwnerUserId { get; init; }
        public string WorkspaceName { get; init; } = "";
        public long StorageQuotaBytes { get; init; }
        public DateTime WorkspaceCreatedAt { get; init; }
        public bool Demo { get; init; }
        public DateTime? DemoFilledAt { get; init; }
        public DateTime? OperatorSince { get; init; }
        public DateTime? AiConsentAcceptedAt { get; init; }
        public Guid MemberId { get; init; }
        public Guid MemberUserId { get; init; }
        public string MemberRole { get; init; } = "";
        public Guid? InvitedByUserId { get; init; }
        public DateTime MemberCreatedAt { get; init; }
        public string? MemberDisplayName { get; init; }
        public string? MemberEmail { get; init; }

        public WorkspaceMembership ToModel() => new(
            new Workspace(WorkspaceId, OwnerUserId, WorkspaceName, StorageQuotaBytes, Utc(WorkspaceCreatedAt), Demo, Utc(DemoFilledAt), Utc(OperatorSince), Utc(AiConsentAcceptedAt)),
            new WorkspaceMember(MemberId, WorkspaceId, MemberUserId, MemberRole, InvitedByUserId, Utc(MemberCreatedAt), MemberDisplayName, MemberEmail));
    }
}
