using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// geek_workspaces.workspaces. Every method answers a Result: a request that cannot be right is refused (invalid_request) before the
/// database is touched, a missing row is not_found, and a database fault that is not one of those is raised, not hidden.
/// </summary>
public interface IWorkspaceStore
{
    Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default);

    Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Conflict when the owner already has a workspace.</summary>
    Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default);
}

/// <summary>Whether a workspace's media file is still needed, across Content Creator's runs and drafts and Publishing's posts.</summary>
public interface IMediaReferenceStore
{
    /// <summary>
    /// Referenced when a run that has not finished names it as its source or among its cuts, a draft holds it and none of that draft's
    /// posts has been published, or a post that has not been published holds it.
    /// </summary>
    Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default);
}
