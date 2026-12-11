using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// geek_workspaces.workspace_members: multi-member RBAC lookup and membership management.
/// </summary>
public interface IWorkspaceMemberStore
{
    /// <summary>Resolves the workspace and membership role for a signed-in user (owner or invited member).</summary>
    Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default);

    /// <summary>Lists every member of a workspace, owners first then oldest first.</summary>
    Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Adds a member or updates an existing member's role; refuses demoting the last owner.</summary>
    Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default);

    /// <summary>Removes a member from a workspace; refuses removing the last owner.</summary>
    Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default);
}
