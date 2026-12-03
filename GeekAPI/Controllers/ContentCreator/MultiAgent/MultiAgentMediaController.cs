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
/// The signed-in person's files on the media server (api/geek-content-creator/media), Content Creator's scope or Geek-Social-v2's. The workspace is always the one the person owns, found from
/// the token's subject, so a route can never name another workspace's files. The media server is the record of what is stored; GeekAPI
/// signs the token an upload needs and refuses a delete while a run or a post still uses the file. Without a media server set up,
/// every route answers 503 not_configured.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/media")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class MultiAgentMediaController(
    IWorkspaceStore workspaces,
    IMediaReferenceStore references,
    IVpsMediaClient media,
    MediaUploadTokenSigner signer,
    RepurposingMediaSettings settings) : ControllerBase
{
    /// <summary>What the uploader sends before an upload: the file's name, its type and its exact size.</summary>
    public sealed record UploadTokenRequest(string? FileName, string? ContentType, long? Bytes);

    /// <summary>Where and with what to send the file. The token is good for one file, this one, until <see cref="ExpiresAt"/>.</summary>
    public sealed record UploadTokenView(Guid MediaId, string UploadUrl, string Token, DateTimeOffset ExpiresAt, long MaxBytes);

    /// <summary>The workspace's files and how much of its quota they take.</summary>
    public sealed record MediaView(IReadOnlyList<MediaItem> Media, long UsedBytes, long QuotaBytes);

    /// <summary>
    /// A token for one upload. Refused when the type is not a video the server takes, the size is not one an upload may be, or the file
    /// would take the workspace past its quota as the server counts it now; the server checks the quota again as the file arrives.
    /// </summary>
    [HttpPost("upload-tokens")]
    public async Task<IActionResult> CreateUploadToken([FromBody] UploadTokenRequest? request, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (request is null) return Failure("Say which file is being uploaded.", StoreFailureCodes.InvalidRequest);
        if (request.ContentType is not { } contentType || !MediaUploadToken.ContentTypes.Contains(contentType))
            return Failure($"The file is one of {string.Join(", ", MediaUploadToken.ContentTypes.Order())}.", StoreFailureCodes.InvalidRequest);
        if (request.Bytes is not { } bytes || bytes <= 0)
            return Failure("The file's size is a number of bytes above nothing.", StoreFailureCodes.InvalidRequest);
        if (bytes > MediaUploadToken.MaxUploadBytes)
            return Failure($"One upload is at most {Gigabytes(MediaUploadToken.MaxUploadBytes)}.", StoreFailureCodes.InvalidRequest);
        if (NameOf(request.FileName) is not { } name)
            return Failure($"The file's name is 1 to {MediaUploadToken.MaxNameCharacters} characters with no control characters.", StoreFailureCodes.InvalidRequest);

        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var stored = await media.ListAsync(workspace!.Id, ct);
        if (!stored.IsSuccess) return Failure(stored.Error, stored.ErrorCode);
        if (stored.Value!.UsedBytes + bytes > workspace.StorageQuotaBytes)
        {
            return Failure(
                $"That file would take your workspace past its {Gigabytes(workspace.StorageQuotaBytes)}: {Gigabytes(stored.Value.UsedBytes)} is in use. "
                + "Delete files you no longer need on Uploads, then try again.",
                StoreFailureCodes.Conflict);
        }

        var mediaId = Guid.NewGuid();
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
        return stored.IsSuccess
            ? Ok(new MediaView(stored.Value!.Media, stored.Value.UsedBytes, workspace.StorageQuotaBytes))
            : Failure(stored.Error, stored.ErrorCode);
    }

    /// <summary>Deletes one of the person's files. 409 while a run that has not finished or a post that has not been published uses it.</summary>
    [HttpDelete("{mediaId:guid}")]
    public async Task<IActionResult> Delete(Guid mediaId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        var (workspace, refusal) = await WorkspaceAsync(ct);
        if (refusal is not null) return refusal;

        var reference = await references.IsMediaReferencedAsync(workspace!.Id, mediaId, ct);
        if (!reference.IsSuccess) return Failure(reference.Error, reference.ErrorCode);
        if (reference.Value!.Referenced)
            return Failure("A run that has not finished, or a post that has not been published, still uses that file.", StoreFailureCodes.Conflict);

        var deleted = await media.DeleteAsync(workspace.Id, mediaId, ct);
        return deleted.IsSuccess ? NoContent() : Failure(deleted.Error, deleted.ErrorCode);
    }

    /// <summary>The file's own name, without any folder the browser or the uploader left on it; null when nothing usable is left.</summary>
    internal static string? NameOf(string? fileName)
    {
        if (fileName is null) return null;
        var name = fileName.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].Trim();
        return name.Length is > 0 and <= MediaUploadToken.MaxNameCharacters && !name.Any(char.IsControl) ? name : null;
    }

    private static string Gigabytes(long bytes) => $"{bytes / 1_000_000_000d:0.##} GB";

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
