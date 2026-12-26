using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// geek_workspaces.workspace_invites: single-use hashed email invitations for joining a workspace.
/// </summary>
public interface IWorkspaceInviteStore
{
    Task<Result<WorkspaceInvite>> CreateInviteAsync(Guid workspaceId, CreateWorkspaceInviteCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<WorkspaceInvite>>> ListInvitesAsync(Guid workspaceId, CancellationToken ct = default);

    Task<Result<bool>> RevokeInviteAsync(Guid workspaceId, Guid inviteId, CancellationToken ct = default);

    Task<Result<WorkspaceInvite>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default);

    Task<Result<WorkspaceMembership>> AcceptInviteAsync(string tokenHash, AcceptWorkspaceInviteCommand command, CancellationToken ct = default);
}
