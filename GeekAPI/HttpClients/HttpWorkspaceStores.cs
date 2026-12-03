using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>repo/workspaces and repo/media over the GeekRepository client: the person's workspace, and whether a stored file is still needed.</summary>
public sealed class HttpWorkspaceStores(HttpClient http, ILogger<HttpWorkspaceStores> logger)
    : HttpStoreClient(http, logger), IWorkspaceStore, IMediaReferenceStore
{
    public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, $"repo/workspaces/by-owner/{ownerUserId}", null, ct);

    public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}", null, ct);

    public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, "repo/workspaces", command, ct);

    public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
        SendAsync<MediaReference>(workspaceId, HttpMethod.Get, $"repo/media/{mediaId}/referenced", null, ct);
}
