using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Controllers.Repurposing;

/// <summary>
/// The signed-in person's files on the media server (api/repurposing/media). The tenant is always the one the person owns, found from
/// the token's subject, so a route can never name another tenant's files. The media server is the record of what is stored; GeekAPI
/// signs the token an upload needs and refuses a delete while a run or a post still uses the file. Without a media server set up,
/// every route answers 503 not_configured.
/// </summary>
[ApiController]
[Route("api/repurposing/media")]
[Authorize(Policy = RepurposingAuthConstants.ManagePolicy)]
public sealed class RepurposingMediaController(
    IRepurposingTenantStore tenants,
    IRepurposeWorkflowStore workflows,
    IVpsMediaClient media,
    MediaUploadTokenSigner signer,
    RepurposingMediaSettings settings) : ControllerBase
{
    /// <summary>What the uploader sends before an upload: the file's name, its type and its exact size.</summary>
    public sealed record UploadTokenRequest(string? FileName, string? ContentType, long? Bytes);

    /// <summary>Where and with what to send the file. The token is good for one file, this one, until <see cref="ExpiresAt"/>.</summary>
    public sealed record UploadTokenView(Guid MediaId, string UploadUrl, string Token, DateTimeOffset ExpiresAt, long MaxBytes);

    /// <summary>The tenant's files and how much of its quota they take.</summary>
    public sealed record MediaView(IReadOnlyList<MediaItem> Media, long UsedBytes, long QuotaBytes);

    /// <summary>
    /// A token for one upload. Refused when the type is not a video the server takes, the size is not one an upload may be, or the file
    /// would take the workspace past its quota as the server counts it now; the server checks the quota again as the file arrives.
    /// </summary>
    [HttpPost("upload-tokens")]
    public async Task<IActionResult> CreateUploadToken([FromBody] UploadTokenRequest? request, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, RepurposingFailureCodes.NotConfigured);
        if (request is null) return Failure("Say which file is being uploaded.", RepurposingFailureCodes.InvalidRequest);
        if (request.ContentType is not { } contentType || !MediaUploadToken.ContentTypes.Contains(contentType))
            return Failure($"The file is one of {string.Join(", ", MediaUploadToken.ContentTypes.Order())}.", RepurposingFailureCodes.InvalidRequest);
        if (request.Bytes is not { } bytes || bytes <= 0)
            return Failure("The file's size is a number of bytes above nothing.", RepurposingFailureCodes.InvalidRequest);
        if (bytes > MediaUploadToken.MaxUploadBytes)
            return Failure($"One upload is at most {Gigabytes(MediaUploadToken.MaxUploadBytes)}.", RepurposingFailureCodes.InvalidRequest);
        if (NameOf(request.FileName) is not { } name)
            return Failure($"The file's name is 1 to {MediaUploadToken.MaxNameCharacters} characters with no control characters.", RepurposingFailureCodes.InvalidRequest);

        var (tenant, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;

        var stored = await media.ListAsync(tenant!.Id, ct);
        if (!stored.IsSuccess) return Failure(stored.Error, stored.ErrorCode);
        if (stored.Value!.UsedBytes + bytes > tenant.StorageQuotaBytes)
        {
            return Failure(
                $"That file would take your workspace past its {Gigabytes(tenant.StorageQuotaBytes)}: {Gigabytes(stored.Value.UsedBytes)} is in use. "
                + "Delete files you no longer need on Uploads, then try again.",
                RepurposingFailureCodes.Conflict);
        }

        var mediaId = Guid.NewGuid();
        var signed = signer.Create(tenant.Id, mediaId, contentType, bytes, tenant.StorageQuotaBytes, name);
        return Ok(new UploadTokenView(mediaId, new Uri(settings.BaseUrl!, "upload").AbsoluteUri, signed.Token, signed.ExpiresAt, bytes));
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, RepurposingFailureCodes.NotConfigured);
        var (tenant, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;

        var stored = await media.ListAsync(tenant!.Id, ct);
        return stored.IsSuccess
            ? Ok(new MediaView(stored.Value!.Media, stored.Value.UsedBytes, tenant.StorageQuotaBytes))
            : Failure(stored.Error, stored.ErrorCode);
    }

    /// <summary>Deletes one of the person's files. 409 while a run that has not finished or a post that has not been published uses it.</summary>
    [HttpDelete("{mediaId:guid}")]
    public async Task<IActionResult> Delete(Guid mediaId, CancellationToken ct)
    {
        if (!settings.Configured) return Failure(RepurposingMediaSettings.Unconfigured, RepurposingFailureCodes.NotConfigured);
        var (tenant, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;

        var reference = await workflows.IsMediaReferencedAsync(tenant!.Id, mediaId, ct);
        if (!reference.IsSuccess) return Failure(reference.Error, reference.ErrorCode);
        if (reference.Value!.Referenced)
            return Failure("A run that has not finished, or a post that has not been published, still uses that file.", RepurposingFailureCodes.Conflict);

        var deleted = await media.DeleteAsync(tenant.Id, mediaId, ct);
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

    private async Task<(RepurposingTenant? Tenant, IActionResult? Refusal)> TenantAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var owner) || owner == Guid.Empty)
            return (null, Failure("The token's subject is not a user id.", RepurposingFailureCodes.Forbidden));

        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        if (tenant.IsSuccess) return (tenant.Value, null);
        return tenant.ErrorCode == RepurposingFailureCodes.NotFound
            ? (null, Failure("Create your Geek-Social-v2 workspace first.", RepurposingFailureCodes.Forbidden))
            : (null, Failure(tenant.Error, tenant.ErrorCode));
    }

    private ObjectResult Failure(string? error, string? code) =>
        StatusCode(RepurposingController.StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });
}
