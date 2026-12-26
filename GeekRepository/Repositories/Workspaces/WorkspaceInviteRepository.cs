using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// geek_workspaces.workspace_invites over Dapper: hashed single-use email invitations with atomic acceptance.
/// </summary>
public sealed class WorkspaceInviteRepository(IDbConnectionFactory db, ILogger<WorkspaceInviteRepository> logger) : IWorkspaceInviteStore
{
    private const string InviteColumns = """
        i.id AS Id,
        i.workspace_id AS WorkspaceId,
        i.email AS Email,
        i.role AS Role,
        i.invited_by_user_id AS InvitedByUserId,
        i.expires_at AS ExpiresAt,
        i.accepted_at AS AcceptedAt,
        i.accepted_by_user_id AS AcceptedByUserId,
        i.revoked_at AS RevokedAt,
        i.created_at AS CreatedAt,
        w.name AS WorkspaceName
        """;

    public async Task<Result<WorkspaceInvite>> CreateInviteAsync(Guid workspaceId, CreateWorkspaceInviteCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<WorkspaceInvite>("A workspace is required.");
        if (WorkspaceInviteLimits.Problem(command) is { } problem) return Invalid<WorkspaceInvite>(problem);

        var email = command.Email.Trim().ToLowerInvariant();

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var wsName = await conn.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
                "SELECT name FROM geek_workspaces.workspaces WHERE id = @workspaceId;",
                new { workspaceId }, cancellationToken: ct));
            if (wsName is null) return NotFound<WorkspaceInvite>("No workspace has that id.");

            var row = await conn.QuerySingleAsync<InviteRow>(new CommandDefinition("""
                INSERT INTO geek_workspaces.workspace_invites (workspace_id, email, role, token_hash, invited_by_user_id, expires_at)
                VALUES (@workspaceId, @Email, @Role, @TokenHash, @InvitedByUserId, @ExpiresAt)
                RETURNING id AS Id,
                          workspace_id AS WorkspaceId,
                          email AS Email,
                          role AS Role,
                          invited_by_user_id AS InvitedByUserId,
                          expires_at AS ExpiresAt,
                          accepted_at AS AcceptedAt,
                          accepted_by_user_id AS AcceptedByUserId,
                          revoked_at AS RevokedAt,
                          created_at AS CreatedAt,
                          @WorkspaceName AS WorkspaceName;
                """,
                new { workspaceId, Email = email, command.Role, command.TokenHash, command.InvitedByUserId, ExpiresAt = command.ExpiresAt.UtcDateTime, WorkspaceName = wsName },
                cancellationToken: ct));

            logger.LogInformation("Workspace {WorkspaceId} created invite {InviteId} for role {Role}.", workspaceId, row.Id, row.Role);
            return Result<WorkspaceInvite>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<WorkspaceInvite>("An invitation with that token already exists.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.CheckViolation)
        {
            return Invalid<WorkspaceInvite>("The invitation email or role is not valid.");
        }
    }

    public async Task<Result<IReadOnlyList<WorkspaceInvite>>> ListInvitesAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<WorkspaceInvite>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<InviteRow>(new CommandDefinition($"""
            SELECT {InviteColumns}
              FROM geek_workspaces.workspace_invites i
              JOIN geek_workspaces.workspaces w ON w.id = i.workspace_id
             WHERE i.workspace_id = @workspaceId
             ORDER BY i.created_at DESC, i.id DESC
             LIMIT 100;
            """, new { workspaceId }, cancellationToken: ct));
        return Result<IReadOnlyList<WorkspaceInvite>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<bool>> RevokeInviteAsync(Guid workspaceId, Guid inviteId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || inviteId == Guid.Empty)
            return Invalid<bool>("A workspace and invite id are required.");

        await using var conn = await OpenAsync(db, ct);
        var updated = await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_workspaces.workspace_invites
               SET revoked_at = COALESCE(revoked_at, now())
             WHERE id = @inviteId AND workspace_id = @workspaceId AND accepted_at IS NULL;
            """, new { workspaceId, inviteId }, cancellationToken: ct));

        if (updated > 0)
        {
            logger.LogInformation("Workspace {WorkspaceId} revoked invite {InviteId}.", workspaceId, inviteId);
            return Result<bool>.Success(true);
        }

        var exists = await conn.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM geek_workspaces.workspace_invites WHERE id = @inviteId AND workspace_id = @workspaceId);",
            new { workspaceId, inviteId }, cancellationToken: ct));
        return exists
            ? Conflict<bool>("That invitation has already been accepted.")
            : NotFound<bool>("No invitation has that id.");
    }

    public async Task<Result<WorkspaceInvite>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tokenHash)) return Invalid<WorkspaceInvite>("An invitation token hash is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<InviteRow>(new CommandDefinition($"""
            SELECT {InviteColumns}
              FROM geek_workspaces.workspace_invites i
              JOIN geek_workspaces.workspaces w ON w.id = i.workspace_id
             WHERE i.token_hash = @tokenHash;
            """, new { tokenHash }, cancellationToken: ct));

        return row is null
            ? NotFound<WorkspaceInvite>("That invitation link was not found.")
            : Result<WorkspaceInvite>.Success(row.ToModel());
    }

    public async Task<Result<WorkspaceMembership>> AcceptInviteAsync(string tokenHash, AcceptWorkspaceInviteCommand command, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(tokenHash)) return Invalid<WorkspaceMembership>("An invitation token hash is required.");
        if (command is null || command.UserId == Guid.Empty) return Invalid<WorkspaceMembership>("A signed-in user id is required.");

        var displayName = string.IsNullOrWhiteSpace(command.DisplayName) ? null : command.DisplayName.Trim()[..Math.Min(command.DisplayName.Trim().Length, 160)];
        var email = string.IsNullOrWhiteSpace(command.Email) ? null : command.Email.Trim()[..Math.Min(command.Email.Trim().Length, 256)];

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var invite = await conn.QuerySingleOrDefaultAsync<InviteRow>(new CommandDefinition($"""
            SELECT {InviteColumns}
              FROM geek_workspaces.workspace_invites i
              JOIN geek_workspaces.workspaces w ON w.id = i.workspace_id
             WHERE i.token_hash = @tokenHash
               FOR UPDATE OF i;
            """, new { tokenHash }, tx, cancellationToken: ct));

        if (invite is null) return NotFound<WorkspaceMembership>("That invitation link was not found.");
        if (invite.RevokedAt is not null) return Conflict<WorkspaceMembership>("This invitation has been revoked.");
        if (invite.AcceptedAt is not null) return Conflict<WorkspaceMembership>("This invitation has already been accepted.");
        if (Utc(invite.ExpiresAt) <= DateTimeOffset.UtcNow) return Conflict<WorkspaceMembership>("This invitation has expired.");

        var wsRow = await conn.QuerySingleOrDefaultAsync<GeekWorkspaceRepository.WorkspaceRow>(new CommandDefinition(
            $"SELECT {GeekWorkspaceRepository.Columns} FROM geek_workspaces.workspaces WHERE id = @WorkspaceId;",
            new { invite.WorkspaceId }, tx, cancellationToken: ct));
        if (wsRow is null) return NotFound<WorkspaceMembership>("The invited workspace no longer exists.");

        var memberRow = await conn.QuerySingleAsync<WorkspaceMemberRepository.MemberRow>(new CommandDefinition("""
            INSERT INTO geek_workspaces.workspace_members (workspace_id, user_id, role, invited_by_user_id, display_name, email)
            VALUES (@WorkspaceId, @UserId, @Role, @InvitedByUserId, @DisplayName, @Email)
            ON CONFLICT (workspace_id, user_id)
            DO UPDATE SET role = CASE WHEN geek_workspaces.workspace_members.role = 'owner' THEN 'owner' ELSE EXCLUDED.role END,
                          display_name = COALESCE(EXCLUDED.display_name, geek_workspaces.workspace_members.display_name),
                          email = COALESCE(EXCLUDED.email, geek_workspaces.workspace_members.email)
            RETURNING id AS Id,
                      workspace_id AS WorkspaceId,
                      user_id AS UserId,
                      role AS Role,
                      invited_by_user_id AS InvitedByUserId,
                      created_at AS CreatedAt,
                      display_name AS DisplayName,
                      email AS Email;
            """,
            new
            {
                invite.WorkspaceId,
                command.UserId,
                invite.Role,
                invite.InvitedByUserId,
                DisplayName = displayName,
                Email = email ?? invite.Email,
            }, tx, cancellationToken: ct));

        await conn.ExecuteAsync(new CommandDefinition("""
            UPDATE geek_workspaces.workspace_invites
               SET accepted_at = now(), accepted_by_user_id = @UserId
             WHERE id = @Id;
            """, new { invite.Id, command.UserId }, tx, cancellationToken: ct));

        await tx.CommitAsync(ct);
        logger.LogInformation("User {UserId} accepted workspace invite {InviteId} into workspace {WorkspaceId} as {Role}.",
            command.UserId, invite.Id, invite.WorkspaceId, memberRow.Role);
        return Result<WorkspaceMembership>.Success(new WorkspaceMembership(wsRow.ToModel(), memberRow.ToModel()));
    }

    private sealed class InviteRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public string Email { get; init; } = "";
        public string Role { get; init; } = "";
        public Guid InvitedByUserId { get; init; }
        public DateTime ExpiresAt { get; init; }
        public DateTime? AcceptedAt { get; init; }
        public Guid? AcceptedByUserId { get; init; }
        public DateTime? RevokedAt { get; init; }
        public DateTime CreatedAt { get; init; }
        public string? WorkspaceName { get; init; }

        public WorkspaceInvite ToModel() => new(
            Id, WorkspaceId, Email, Role, InvitedByUserId, Utc(ExpiresAt), Utc(AcceptedAt), AcceptedByUserId, Utc(RevokedAt), Utc(CreatedAt), WorkspaceName);
    }
}
