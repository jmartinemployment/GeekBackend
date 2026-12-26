using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.ContentCreator.MultiAgent;

/// <summary>
/// The signed-in person's files on the media server (api/geek-content-creator/media), Content Creator's scope or Geek-Social-v2's. The
/// workspace is always the one the person owns, found from the token's subject, so a route can never name another workspace's files.
/// The media server is staging, of every kind of file: GeekAPI signs the token an upload needs and records the file as it does; lists
/// the files not yet in the Media Library, with where the app puts each and the address to fetch it from; records a file saved there;
/// and deletes a file only once it is in the library and nothing still uses it. Without a media server set up, every route answers 503
/// not_configured.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/media")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class MultiAgentMediaController(
    IWorkspaceStore workspaces,
    IMediaReferenceStore references,
    IStagedMediaStore staged,
    IMediaStaging staging,
    IVpsMediaClient media,
    MediaUploadTokenSigner signer,
    RepurposingMediaSettings settings,
    IAgentRunDraftStore? drafts = null) : ControllerBase
{
    /// <summary>
    /// What the uploader sends before an upload: the file's name, its type and its exact size, and, when the app staged it from the
    /// library, its path there (relative to the library's location), so it is recorded as saved at once.
    /// </summary>
    public sealed record UploadTokenRequest(string? FileName, string? ContentType, long? Bytes, string? LibraryName = null);

    /// <summary>Where and with what to send the file. The token is good for one file, this one, until <see cref="ExpiresAt"/>.</summary>
    public sealed record UploadTokenView(Guid MediaId, string UploadUrl, string Token, DateTimeOffset ExpiresAt, long MaxBytes);

    /// <summary>The workspace's files and how much of its quota they take.</summary>
    public sealed record MediaView(IReadOnlyList<MediaItem> Media, long UsedBytes, long QuotaBytes);

    /// <summary>
    /// One file the media server has that is not yet in the library: who made it, the library folder the app puts it in, and the signed,
    /// one-hour address to fetch it from.
    /// </summary>
    public sealed record UnsavedMedia(
        Guid MediaId, string Kind, string Origin, string Name, string ContentType, string Folder, string FetchUrl, DateTimeOffset FetchExpiresAt);

    public sealed record UnsavedView(IReadOnlyList<UnsavedMedia> Media);

    /// <summary>Every file on staging that GeekAPI recorded, newest first, with its library name and what still needs it.</summary>
    public sealed record StagedView(IReadOnlyList<StagedMediaUse> Media);

    /// <summary>The file's path inside the library, relative to its location.</summary>
    public sealed record SavedRequest(string? LibraryName);

    /// <summary>New display name for an existing media file.</summary>
    public sealed record RenameRequest(string? Name);

    /// <summary>
    /// A token for one upload, of any kind staging takes, and the file's record, written before the token is answered. Refused when the
    /// type is not one the server takes, the size is not one an upload of its kind may be, the library name is not a path inside the
    /// library, or the file would take the workspace past its quota as the server counts it now; the server checks the quota again as
    /// the file arrives.
    /// </summary>
    [HttpPost("upload-tokens")]
    public async Task<IActionResult> CreateUploadToken([FromBody] UploadTokenRequest? request, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (request is null) return Failure("Say which file is being uploaded.", StoreFailureCodes.InvalidRequest);
        if (MediaUploadToken.KindOf(request.ContentType) is not { } kind)
            return Failure($"The file is one of {string.Join(", ", MediaUploadToken.ContentTypes.Order())}.", StoreFailureCodes.InvalidRequest);
        if (request.Bytes is not { } bytes || bytes <= 0)
            return Failure("The file's size is a number of bytes above nothing.", StoreFailureCodes.InvalidRequest);
        if (bytes > MediaUploadToken.MaxBytesFor(kind))
            return Failure($"One upload of a {kind} is at most {Size(MediaUploadToken.MaxBytesFor(kind))}.", StoreFailureCodes.InvalidRequest);
        if (NameOf(request.FileName) is not { } name)
            return Failure($"The file's name is 1 to {MediaUploadToken.MaxNameCharacters} characters with no control characters.", StoreFailureCodes.InvalidRequest);
        if (request.LibraryName is not null && MediaLibraryLimits.LibraryNameProblem(request.LibraryName) is { } named)
            return Failure(named, StoreFailureCodes.InvalidRequest);

        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var stored = await media.ListAsync(workspace!.Id, ct);
        if (!stored.IsSuccess) return Failure(stored.Error, stored.ErrorCode);
        if (stored.Value!.UsedBytes + bytes > workspace.StorageQuotaBytes)
        {
            return Failure(
                $"That file would take your workspace past its {Size(workspace.StorageQuotaBytes)}: {Size(stored.Value.UsedBytes)} is in use. "
                + "Delete files you no longer need on the Media Server page, then try again.",
                StoreFailureCodes.Conflict);
        }

        var mediaId = Guid.NewGuid();
        var contentType = request.ContentType!;
        var recorded = await staged.RecordUploadAsync(workspace.Id, new RecordUploadCommand(mediaId, kind, name, contentType, request.LibraryName), ct);
        if (!recorded.IsSuccess) return Failure(recorded.Error, recorded.ErrorCode);

        var signed = signer.Create(workspace.Id, mediaId, contentType, bytes, workspace.StorageQuotaBytes, name);
        return Ok(new UploadTokenView(mediaId, new Uri(settings.BaseUrl!, "upload").AbsoluteUri, signed.Token, signed.ExpiresAt, bytes));
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var stored = await media.ListAsync(workspace!.Id, ct);
        if (!stored.IsSuccess) return Failure(stored.Error, stored.ErrorCode);

        var items = stored.Value!.Media;
        var titleById = new Dictionary<Guid, string>();

        var uses = await references.ListStagedUsesAsync(workspace.Id, ct);
        if (uses.IsSuccess)
        {
            foreach (var u in uses.Value!)
            {
                var t = u.Drafts.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.Title))?.Title?.Trim();
                if (!string.IsNullOrWhiteSpace(t)) titleById[u.MediaId] = t;
            }
        }

        // Also cover legacy VPS-only videos that have a draft row in content_creator.drafts
        // even when no row exists in content_creator.media.
        if (drafts is not null)
        {
            var draftList = await drafts.ListAsync(workspace.Id, 200, ct);
            if (draftList.IsSuccess)
            {
                foreach (var d in draftList.Value!)
                {
                    if (d.MediaId is { } mid && !titleById.ContainsKey(mid) && !string.IsNullOrWhiteSpace(d.Title))
                        titleById[mid] = d.Title.Trim();
                }
            }
        }

        items = items.Select(item =>
        {
            var name = item.Name;
            if (titleById.TryGetValue(item.MediaId, out var rawTitle) && IsGenericVideoName(name))
            {
                var title = rawTitle.TrimEnd('.', '?', '!');
                var ext = Path.GetExtension(name);
                if (string.IsNullOrEmpty(ext)) ext = ".mp4";
                var suffix = name.StartsWith("long_form", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith("longform", StringComparison.OrdinalIgnoreCase)
                    ? "Full Video"
                    : name.StartsWith("short_repurpose", StringComparison.OrdinalIgnoreCase)
                        ? "Repurposed Video"
                        : "Short Video";
                name = $"{title} - {suffix}{ext}";
            }

            var tag = ContentTypeTagFor(name, item.ContentType);
            if (tag is not null && !HasContentTypeTag(name))
            {
                var ext = Path.GetExtension(name);
                var baseName = string.IsNullOrEmpty(ext) ? name : name[..^ext.Length];
                name = $"{baseName} {tag}{ext}";
            }

            return string.Equals(name, item.Name, StringComparison.Ordinal) ? item : item with { Name = name };
        }).ToList();

        return Ok(new MediaView(items, stored.Value.UsedBytes, workspace.StorageQuotaBytes));
    }

    private static bool HasContentTypeTag(string name) =>
        name.Contains("[FV]", StringComparison.OrdinalIgnoreCase)
        || name.Contains("[RV]", StringComparison.OrdinalIgnoreCase)
        || name.Contains("[PC]", StringComparison.OrdinalIgnoreCase)
        || name.Contains("[INFO]", StringComparison.OrdinalIgnoreCase)
        || name.Contains("[SV]", StringComparison.OrdinalIgnoreCase)
        || name.Contains("[MEME]", StringComparison.OrdinalIgnoreCase)
        || name.Contains("[TP]", StringComparison.OrdinalIgnoreCase);

    private static string? ContentTypeTagFor(string? name, string? contentType)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (name.Contains("Full Video", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("long_form", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("longform", StringComparison.OrdinalIgnoreCase))
            return "[FV]";
        if (name.Contains("Repurposed Video", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("short_repurpose", StringComparison.OrdinalIgnoreCase))
            return "[RV]";
        if (name.Contains("Short Video", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("short_video", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("short-1080", StringComparison.OrdinalIgnoreCase))
            return "[SV]";
        if (name.Contains("Carousel", StringComparison.OrdinalIgnoreCase)
            && string.Equals(contentType, "application/pdf", StringComparison.OrdinalIgnoreCase))
            return "[PC]";
        if (name.Contains("Infographic", StringComparison.OrdinalIgnoreCase))
            return "[INFO]";
        if (name.Contains("Meme", StringComparison.OrdinalIgnoreCase))
            return "[MEME]";
        return null;
    }

    private static bool IsGenericVideoName(string? name) =>
        !string.IsNullOrWhiteSpace(name) &&
        (name.StartsWith("long_form-", StringComparison.OrdinalIgnoreCase)
         || name.StartsWith("short_repurpose-", StringComparison.OrdinalIgnoreCase)
         || name.StartsWith("short_video-", StringComparison.OrdinalIgnoreCase)
         || string.Equals(name, "longform-1920x1080.mp4", StringComparison.OrdinalIgnoreCase)
         || string.Equals(name, "short-1080x1920.mp4", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Streams one of the workspace's stored files (image, video, or PDF) for in-app preview thumbnails and media players.
    /// Scoped to the caller's workspace; never exposes the media server URL or signed fetch token to the browser.
    /// </summary>
    [HttpGet("{mediaId:guid}/preview")]
    public async Task<IActionResult> Preview(Guid mediaId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        string? contentType = null;
        var stagedRecord = await staged.GetAsync(workspace!.Id, mediaId, ct);
        if (stagedRecord.IsSuccess)
        {
            if (stagedRecord.Value!.StagingDeletedAt is not null)
                return Failure("That file is no longer on the media server.", StoreFailureCodes.NotFound);
            contentType = stagedRecord.Value.ContentType;
        }
        else if (stagedRecord.ErrorCode != StoreFailureCodes.NotFound)
        {
            return Failure(stagedRecord.Error, stagedRecord.ErrorCode);
        }

        if (string.IsNullOrWhiteSpace(contentType))
        {
            var listed = await media.ListAsync(workspace.Id, ct);
            if (!listed.IsSuccess) return Failure(listed.Error, listed.ErrorCode);
            var matched = listed.Value!.Media.FirstOrDefault(m => m.MediaId == mediaId);
            if (matched is null) return Failure("That file was not found on the media server.", StoreFailureCodes.NotFound);
            contentType = matched.ContentType;
        }

        var maxBytes = contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)
            ? MediaUploadToken.MaxBytesFor(MediaFileKinds.Image)
            : contentType.Equals("application/pdf", StringComparison.OrdinalIgnoreCase)
                ? MediaUploadToken.MaxBytesFor(MediaFileKinds.Pdf)
                : 100L * 1024 * 1024;

        var fetched = await media.FetchAsync(workspace.Id, mediaId, maxBytes, ct);
        if (!fetched.IsSuccess) return Failure(fetched.Error, fetched.ErrorCode);

        Response.Headers.CacheControl = "private, max-age=300";
        return File(fetched.Value!, contentType, enableRangeProcessing: true);
    }

    /// <summary>
    /// Every file the media server has whole that is not yet in the Media Library, a person's included (one sent from outside the
    /// library is saved too, so nothing exists only in staging), oldest first. Each says the library folder the app puts it in and
    /// carries the signed, one-hour address to fetch it from.
    /// </summary>
    [HttpGet("unsaved")]
    public async Task<IActionResult> Unsaved(CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var unsaved = await staged.ListUnsavedAsync(workspace!.Id, ct);
        if (!unsaved.IsSuccess) return Failure(unsaved.Error, unsaved.ErrorCode);

        var files = unsaved.Value!.Select(file =>
        {
            var fetch = signer.CreateFetchAddress(workspace.Id, file.Id);
            return new UnsavedMedia(file.Id, file.Kind, file.Origin, file.Name, file.ContentType, MediaLibraryFolders.For(file.Kind, file.Origin),
                fetch.Address.AbsoluteUri, fetch.ExpiresAt);
        }).ToList();
        return Ok(new UnsavedView(files));
    }

    /// <summary>
    /// Why each file is still on staging: whether it is in the Media Library, whether any run, draft or post has used it, and each run that
    /// has not finished, draft not yet published and post not yet published that still needs it. The staging rule decides by the same
    /// answer, so a file listed with nothing needing it, saved and used, is one the rule clears at its next event.
    /// </summary>
    [HttpGet("staged")]
    public async Task<IActionResult> Staged(CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var uses = await references.ListStagedUsesAsync(workspace!.Id, ct);
        return uses.IsSuccess ? Ok(new StagedView(uses.Value!)) : Failure(uses.Error, uses.ErrorCode);
    }

    /// <summary>
    /// The app saved the file into the library under <see cref="SavedRequest.LibraryName"/>. 204; the same name again is 204; another
    /// name is 409. Then the staging rule runs for the file; its outcome never changes this answer.
    /// </summary>
    [HttpPost("{mediaId:guid}/saved")]
    public async Task<IActionResult> Saved(Guid mediaId, [FromBody] SavedRequest? request, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (MediaLibraryLimits.LibraryNameProblem(request?.LibraryName) is { } problem) return Failure(problem, StoreFailureCodes.InvalidRequest);

        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var saved = await staged.MarkSavedAsync(workspace!.Id, mediaId, new MarkSavedCommand(request!.LibraryName), ct);
        if (!saved.IsSuccess) return Failure(saved.Error, saved.ErrorCode);

        await staging.ClearIfDoneAsync(workspace.Id, mediaId, ct);
        return NoContent();
    }

    /// <summary>Renames one of the person's media files in place without re-uploading or changing its mediaId.</summary>
    [HttpPatch("{mediaId:guid}")]
    public async Task<IActionResult> Rename(Guid mediaId, [FromBody] RenameRequest? request, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var name = NameOf(request?.Name);
        if (name is null) return Failure("A valid file name is required.", StoreFailureCodes.InvalidRequest);

        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var renamed = await staged.RenameAsync(workspace!.Id, mediaId, new RenameMediaCommand(name), ct);
        return renamed.IsSuccess
            ? Ok(renamed.Value)
            : Failure(renamed.Error, renamed.ErrorCode);
    }

    /// <summary>
    /// Deletes one of the person's files from the media server. 409 while the file is not yet in the Media Library, has not finished
    /// arriving, or is still used by a run that has not finished or a post that has not been published; 404 for a file GeekAPI has no
    /// record of, or one already gone from staging. The record says when it was deleted.
    /// </summary>
    [HttpDelete("{mediaId:guid}")]
    public async Task<IActionResult> Delete(Guid mediaId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var read = await staged.GetAsync(workspace!.Id, mediaId, ct);
        if (!read.IsSuccess)
        {
            return read.ErrorCode == StoreFailureCodes.NotFound
                ? Failure("GeekAPI has no record of that file, so it cannot know the file is in your Media Library.", StoreFailureCodes.NotFound)
                : Failure(read.Error, read.ErrorCode);
        }

        var file = read.Value!;
        if (file.StagingDeletedAt is not null)
            return Failure("That file is no longer on the media server; it is in your Media Library.", StoreFailureCodes.NotFound);
        if (file.StoredAt is null)
            return Failure("That file has not finished arriving on the media server.", StoreFailureCodes.Conflict);
        if (file.SavedToLibraryAt is null)
            return Failure("That file is not in your Media Library yet, so the media server keeps it. Open the app to save it, then delete it.", StoreFailureCodes.Conflict);

        var reference = await references.IsMediaReferencedAsync(workspace.Id, mediaId, ct);
        if (!reference.IsSuccess) return Failure(reference.Error, reference.ErrorCode);
        if (reference.Value!.Referenced)
            return Failure("A run that has not finished, or a post that has not been published, still uses that file.", StoreFailureCodes.Conflict);

        // A file the media server no longer has is gone from staging either way: an earlier delete reached it but was not recorded.
        var deleted = await media.DeleteAsync(workspace.Id, mediaId, ct);
        if (!deleted.IsSuccess && deleted.ErrorCode != StoreFailureCodes.NotFound) return Failure(deleted.Error, deleted.ErrorCode);

        var marked = await staged.MarkStagingDeletedAsync(workspace.Id, mediaId, ct);
        return marked.IsSuccess
            ? NoContent()
            : Failure($"The file was deleted from the media server, but that could not be recorded: {marked.Error}", marked.ErrorCode);
    }

    /// <summary>The file's own name, without any folder the browser or the uploader left on it; null when nothing usable is left.</summary>
    internal static string? NameOf(string? fileName)
    {
        if (fileName is null) return null;
        var name = fileName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].Trim();
        return name.Length is > 0 and <= MediaUploadToken.MaxNameCharacters && !name.Any(char.IsControl) ? name : null;
    }

    private static string Size(long bytes) =>
        bytes >= 1_000_000_000 ? $"{bytes / 1_000_000_000d:0.##} GB" : $"{bytes / 1_000_000d:0.##} MB";

    private async Task<(Workspace? Workspace, IActionResult? Refusal)> WorkspaceAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var owner) || owner == Guid.Empty)
            return (null, Failure("The token's subject is not a user id.", StoreFailureCodes.Forbidden));

        var workspace = await workspaces.GetByOwnerAsync(owner, ct);
        if (workspace.IsSuccess) return (workspace.Value, null);
        return workspace.ErrorCode == StoreFailureCodes.NotFound
            ? (null, Failure("Create your workspace first.", StoreFailureCodes.Forbidden))
            : (null, Failure(workspace.Error, workspace.ErrorCode));
    }

    private ObjectResult Failure(string? error, string? code) =>
        StatusCode(StoreAnswers.StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });
}
