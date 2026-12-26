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

    /// <summary>Lists every workspace and membership role a user belongs to (owned workspaces first, then oldest first).</summary>
    async Task<Result<IReadOnlyList<WorkspaceMembership>>> ListMembershipsForUserAsync(Guid userId, CancellationToken ct = default)
    {
        var single = await GetMembershipForUserAsync(userId, ct).ConfigureAwait(false);
        if (!single.IsSuccess)
            return single.ErrorCode == StoreFailureCodes.NotFound
                ? Result<IReadOnlyList<WorkspaceMembership>>.Success([])
                : Result<IReadOnlyList<WorkspaceMembership>>.Failure(single.Error ?? "Failed to load workspaces.", single.ErrorCode);
        return Result<IReadOnlyList<WorkspaceMembership>>.Success([single.Value!]);
    }

    /// <summary>Resolves a user's membership in a specific workspace; returns not_found when the user is not a member.</summary>
    async Task<Result<WorkspaceMembership>> GetMembershipForUserInWorkspaceAsync(Guid userId, Guid workspaceId, CancellationToken ct = default)
    {
        var single = await GetMembershipForUserAsync(userId, ct).ConfigureAwait(false);
        if (!single.IsSuccess) return single;
        return single.Value!.Workspace.Id == workspaceId
            ? single
            : Result<WorkspaceMembership>.Failure("You do not belong to that workspace.", StoreFailureCodes.NotFound);
    }

    /// <summary>Creates an additional client workspace owned by an agency user and seeds their owner membership row.</summary>
    Task<Result<WorkspaceMembership>> CreateAdditionalWorkspaceAsync(CreateClientWorkspaceCommand command, CancellationToken ct = default) =>
        Task.FromResult(Result<WorkspaceMembership>.Failure("Additional client workspaces are not supported by this store.", StoreFailureCodes.InvalidRequest));
}
