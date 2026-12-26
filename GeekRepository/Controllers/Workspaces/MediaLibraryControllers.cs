using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekRepository.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekRepository.Controllers.Workspaces.StoreResults;

namespace GeekRepository.Controllers.Workspaces;

/// <summary>
/// repo/media, beside <see cref="MediaReferencesController"/>'s <c>referenced</c>: the workspace's Media Library location
/// (<c>library</c>) and the record of each file staged on the media server. Every call names its workspace, except the start's one
/// pass over every workspace's staged files (<c>worker/saved-on-staging</c>).
/// </summary>
[ApiController]
[Route("repo/media")]
[Authorize(Policy = RepositoryAuthConstants.InternalServicePolicy)]
public sealed class MediaLibraryStoreController(IMediaLibraryStore libraries, IStagedMediaStore media) : ControllerBase
{
    /// <summary>404 when no location is set.</summary>
    [HttpGet("library")]
    public async Task<IActionResult> Library(CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await libraries.GetAsync(workspaceId, ct));
    }

    [HttpPut("library")]
    public async Task<IActionResult> SetLibrary([FromBody] SetMediaLibraryCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A location") : ToAction(this, await libraries.SetAsync(workspaceId, command, ct));
    }

    /// <summary>The folder inside the library the logos are kept in; 404 when no location is set.</summary>
    [HttpPut("library/logos-folder")]
    public async Task<IActionResult> SetLogosFolder([FromBody] SetLogosFolderCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A folder") : ToAction(this, await libraries.SetLogosFolderAsync(workspaceId, command, ct));
    }

    /// <summary>A person's file, recorded as its upload token is issued; 409 when the id is already recorded.</summary>
    [HttpPost("uploads")]
    public async Task<IActionResult> RecordUpload([FromBody] RecordUploadCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A file") : ToAction(this, await media.RecordUploadAsync(workspaceId, command, ct));
    }

    /// <summary>Files AI made that the media server already holds; 409 when an id is already another file's.</summary>
    [HttpPost("made")]
    public async Task<IActionResult> RecordMade([FromBody] RecordMadeMediaCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "The files") : ToAction(this, await media.RecordMadeAsync(workspaceId, command, ct));
    }

    /// <summary>A file GeekAPI drew, recorded before GeekAPI uploads it, not yet stored; 409 when the id is already recorded.</summary>
    [HttpPost("drawn")]
    public async Task<IActionResult> RecordDrawn([FromBody] RecordDrawnMediaCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A file") : ToAction(this, await media.RecordDrawnAsync(workspaceId, command, ct));
    }

    /// <summary>The record of a drawn file no draft came to name; 409 for a file stored, a person's, or named by a draft or a post.</summary>
    [HttpDelete("drawn/{mediaId:guid}")]
    public async Task<IActionResult> DiscardDrawn(Guid mediaId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await media.DiscardDrawnAsync(workspaceId, mediaId, ct));
    }

    [HttpGet("unsaved")]
    public async Task<IActionResult> Unsaved(CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await media.ListUnsavedAsync(workspaceId, ct));
    }

    /// <summary>Every workspace's files stored, saved and still staged, for GeekAPI's one pass at its start.</summary>
    [HttpGet("worker/saved-on-staging")]
    public async Task<IActionResult> SavedOnStaging(CancellationToken ct) =>
        ToAction(this, await media.ListSavedOnStagingAsync(ct));

    [HttpGet("{mediaId:guid}")]
    public async Task<IActionResult> Get(Guid mediaId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await media.GetAsync(workspaceId, mediaId, ct));
    }

    /// <summary>404 for a file with no record. A file GeekAPI drew is answered as it is: GeekAPI marks it stored itself.</summary>
    [HttpPost("{mediaId:guid}/stored")]
    public async Task<IActionResult> Stored(Guid mediaId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await media.MarkStoredAsync(workspaceId, mediaId, ct));
    }

    /// <summary>409 for a file already saved under another name.</summary>
    [HttpPost("{mediaId:guid}/saved")]
    public async Task<IActionResult> Saved(Guid mediaId, [FromBody] MarkSavedCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A library name") : ToAction(this, await media.MarkSavedAsync(workspaceId, mediaId, command, ct));
    }

    /// <summary>Renames a file in place; 404 when no file of this workspace has that id.</summary>
    [HttpPatch("{mediaId:guid}")]
    public async Task<IActionResult> Rename(Guid mediaId, [FromBody] RenameMediaCommand? command, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return command is null ? Missing(this, "A file name") : ToAction(this, await media.RenameAsync(workspaceId, mediaId, command, ct));
    }

    /// <summary>409 for a file not yet stored and saved.</summary>
    [HttpPost("{mediaId:guid}/staging-deleted")]
    public async Task<IActionResult> StagingDeleted(Guid mediaId, CancellationToken ct)
    {
        if (!TryWorkspace(this, out var workspaceId, out var refusal)) return refusal;
        return ToAction(this, await media.MarkStagingDeletedAsync(workspaceId, mediaId, ct));
    }
}
