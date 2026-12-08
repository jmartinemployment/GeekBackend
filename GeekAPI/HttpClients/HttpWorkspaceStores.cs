using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.HttpClients;

/// <summary>
/// repo/workspaces and repo/media over the GeekRepository client: the person's workspace, whether a stored file is still needed, the
/// Media Library's location and the record of each staged file.
/// </summary>
public sealed class HttpWorkspaceStores(HttpClient http, ILogger<HttpWorkspaceStores> logger)
    : HttpStoreClient(http, logger), IWorkspaceStore, IOperatorWorkspaces, IWorkspaceLogoStore, IAccountRuleStore, IMediaReferenceStore, IMediaLibraryStore,
      IStagedMediaStore
{
    public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, $"repo/workspaces/by-owner/{ownerUserId}", null, ct);

    public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}", null, ct);

    public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, "repo/workspaces", command, ct);

    public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/demo", null, ct);

    public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Post, $"repo/workspaces/{workspaceId}/demo-filled", null, ct);

    public Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/operator", new SetOperatorCommand(isOperator), ct);

    public Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default) =>
        SendAsync<Workspace>(null, HttpMethod.Get, "repo/workspaces/operator", null, ct);

    public async Task<Result<IReadOnlyList<WorkspaceLogo>>> ListLogosAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<WorkspaceLogo>>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/logos", null, ct).ConfigureAwait(false));

    public Task<Result<WorkspaceLogo>> ChooseLogoAsync(Guid workspaceId, string colour, ChooseWorkspaceLogoCommand command, CancellationToken ct = default) =>
        SendAsync<WorkspaceLogo>(null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/logos/{Uri.EscapeDataString(colour)}", command, ct);

    public async Task<Result<IReadOnlyList<GeekApplication.Models.Publishing.AccountRule>>> ListRulesAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<GeekApplication.Models.Publishing.AccountRule>>(null, HttpMethod.Get, $"repo/workspaces/{workspaceId}/account-rules", null, ct)
            .ConfigureAwait(false));

    public Task<Result<GeekApplication.Models.Publishing.AccountRule>> SetRuleAsync(
        Guid workspaceId, string accountKind, GeekApplication.Models.Publishing.SetAccountRuleCommand command, CancellationToken ct = default) =>
        SendAsync<GeekApplication.Models.Publishing.AccountRule>(
            null, HttpMethod.Put, $"repo/workspaces/{workspaceId}/account-rules/{Uri.EscapeDataString(accountKind)}", command, ct);

    public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) =>
        SendAsync<MediaReference>(workspaceId, HttpMethod.Get, $"repo/media/{mediaId}/referenced", null, ct);

    public async Task<Result<IReadOnlyList<StagedMediaUse>>> ListStagedUsesAsync(Guid workspaceId, CancellationToken ct = default) =>
        AsReadOnly(await SendAsync<List<StagedMediaUse>>(workspaceId, HttpMethod.Get, "repo/media/staged-uses", null, ct).ConfigureAwait(false));

    // ----- The Media Library's location -----

    Task<Result<MediaLibrary>> IMediaLibraryStore.GetAsync(Guid workspaceId, CancellationToken ct) =>
        SendAsync<MediaLibrary>(workspaceId, HttpMethod.Get, "repo/media/library", null, ct);

    Task<Result<MediaLibrary>> IMediaLibraryStore.SetAsync(Guid workspaceId, SetMediaLibraryCommand command, CancellationToken ct) =>
        SendAsync<MediaLibrary>(workspaceId, HttpMethod.Put, "repo/media/library", command, ct);

    Task<Result<MediaLibrary>> IMediaLibraryStore.SetLogosFolderAsync(Guid workspaceId, SetLogosFolderCommand command, CancellationToken ct) =>
        SendAsync<MediaLibrary>(workspaceId, HttpMethod.Put, "repo/media/library/logos-folder", command, ct);

    // ----- Staged files -----

    Task<Result<StagedMedia>> IStagedMediaStore.GetAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Get, $"repo/media/{mediaId}", null, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.RecordUploadAsync(Guid workspaceId, RecordUploadCommand command, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, "repo/media/uploads", command, ct);

    async Task<Result<IReadOnlyList<StagedMedia>>> IStagedMediaStore.RecordMadeAsync(Guid workspaceId, RecordMadeMediaCommand command, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<StagedMedia>>(workspaceId, HttpMethod.Post, "repo/media/made", command, ct).ConfigureAwait(false));

    Task<Result<StagedMedia>> IStagedMediaStore.RecordDrawnAsync(Guid workspaceId, RecordDrawnMediaCommand command, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, "repo/media/drawn", command, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.DiscardDrawnAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Delete, $"repo/media/drawn/{mediaId}", null, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, $"repo/media/{mediaId}/stored", null, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, $"repo/media/{mediaId}/saved", command, ct);

    Task<Result<StagedMedia>> IStagedMediaStore.MarkStagingDeletedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        SendAsync<StagedMedia>(workspaceId, HttpMethod.Post, $"repo/media/{mediaId}/staging-deleted", null, ct);

    async Task<Result<IReadOnlyList<StagedMedia>>> IStagedMediaStore.ListUnsavedAsync(Guid workspaceId, CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<StagedMedia>>(workspaceId, HttpMethod.Get, "repo/media/unsaved", null, ct).ConfigureAwait(false));

    async Task<Result<IReadOnlyList<StagedMedia>>> IStagedMediaStore.ListSavedOnStagingAsync(CancellationToken ct) =>
        AsReadOnly(await SendAsync<List<StagedMedia>>(null, HttpMethod.Get, "repo/media/worker/saved-on-staging", null, ct).ConfigureAwait(false));
}
