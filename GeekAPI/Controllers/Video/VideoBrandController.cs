using GeekAPI.Auth;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Video;

/// <summary>
/// Workspace tenant brand settings (<c>GET/PUT /api/geek-video/brand</c>), authenticated brand asset
/// upload token minting (<c>POST /api/geek-video/brand/upload-token</c>), and unauthenticated
/// white-label host theme and public logo/favicon lookup (<c>GET /api/geek-video/public/theme</c>,
/// <c>GET /api/geek-video/public/media/{mediaId}</c>).
/// </summary>
[ApiController]
[Route("api/geek-video")]
[Authorize(Policy = VideoAuthConstants.ManagePolicy)]
public sealed class VideoBrandController(
    IVideoRepositoryClient repo,
    IWorkspaceStore workspaces,
    IWorkspaceMemberStore? members = null,
    MediaUploadTokenSigner? uploadTokenSigner = null,
    RepurposingMediaSettings? mediaSettings = null,
    VideoDemoWorkspaceSeeder? demoSeeder = null,
    ILogger<VideoBrandController>? logger = null) : ControllerBase
{
    public const long MaxBrandAssetBytes = 15L * 1024 * 1024;

    /// <summary>
    /// Strict image MIME allowlist for brand assets (logos, favicons, watermarks, and render kit images),
    /// intersecting the media server's accepted image types (<see cref="MediaUploadToken.ContentTypes"/>).
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedBrandAssetContentTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "image/png",
        "image/jpeg",
        "image/webp",
        "image/svg+xml",
    };

    public sealed record BrandUploadTokenRequest(
        string? ContentType,
        string? Filename,
        long? MaxBytes = null);

    public sealed record BrandUploadTokenView(
        Guid MediaId,
        string UploadUrl,
        string Token,
        DateTimeOffset ExpiresAt,
        long MaxBytes);

    [HttpGet("brand")]
    public async Task<IActionResult> GetBrand(CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!))
            await TryEnsureDemoSeededAsync(workspace!.Id, userId, ct);

        return Answer(this, await repo.GetBrandAsync(workspace!.Id, ct));
    }

    [HttpPut("brand")]
    public async Task<IActionResult> UpsertBrand([FromBody] UpsertTenantBrandCommand? command, CancellationToken ct)
    {
        if (command is null)
            return Failure(this, "A brand payload is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!))
        {
            if (!string.IsNullOrWhiteSpace(command.CustomDomain))
            {
                return BrandFailure(
                    this,
                    "Demo workspaces are preview-only and cannot claim a custom domain.",
                    VideoFailureCodes.DemoPreviewOnly);
            }

            command = command with { CustomDomain = null };
        }

        return Answer(this, await repo.UpsertBrandAsync(workspace!.Id, command, ct));
    }

    /// <summary>
    /// Mints a short-lived ES256 upload token so an authenticated brand manager can stream a brand image
    /// directly to the media server (capped at 15 MB, strict image MIME allowlist).
    /// </summary>
    [HttpPost("brand/upload-token")]
    public async Task<IActionResult> MintBrandUploadToken([FromBody] BrandUploadTokenRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!))
        {
            return BrandFailure(
                this,
                "Demo workspaces are preview-only and cannot upload brand assets.",
                VideoFailureCodes.DemoPreviewOnly);
        }

        if (request is null)
            return BrandFailure(this, "An upload-token payload is required.", VideoFailureCodes.InvalidRequest);

        var normalizedContentType = request.ContentType?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalizedContentType) || !AllowedBrandAssetContentTypes.Contains(normalizedContentType))
        {
            return BrandFailure(
                this,
                $"contentType must be one of: {string.Join(", ", AllowedBrandAssetContentTypes.Order(StringComparer.Ordinal))}.",
                VideoFailureCodes.InvalidRequest);
        }

        var cleanName = SanitizeFilename(request.Filename);
        if (cleanName is null)
        {
            return BrandFailure(
                this,
                $"filename must be 1 to {MediaUploadToken.MaxNameCharacters} characters with no control characters.",
                VideoFailureCodes.InvalidRequest);
        }

        if (request.MaxBytes is <= 0)
            return BrandFailure(this, "maxBytes must be greater than zero.", VideoFailureCodes.InvalidRequest);

        var effectiveMaxBytes = request.MaxBytes ?? MaxBrandAssetBytes;
        if (effectiveMaxBytes > MaxBrandAssetBytes)
        {
            return BrandFailure(
                this,
                $"maxBytes for brand assets cannot exceed {MaxBrandAssetBytes} bytes.",
                VideoFailureCodes.InvalidRequest);
        }

        if (uploadTokenSigner is null || mediaSettings is not { Configured: true, BaseUrl: not null, SigningKey: not null })
            return BrandFailure(this, RepurposingMediaSettings.Unconfigured, VideoFailureCodes.NotConfigured);

        var quotaBytes = workspace.StorageQuotaBytes > 0
            ? workspace.StorageQuotaBytes
            : StoreLimits.DefaultStorageQuotaBytes;
        var mediaId = Guid.NewGuid();
        var signed = uploadTokenSigner.Create(
            workspace.Id,
            mediaId,
            normalizedContentType,
            effectiveMaxBytes,
            quotaBytes,
            cleanName);
        var uploadUrl = new Uri(mediaSettings.BaseUrl, VpsMediaClient.UploadRoute).AbsoluteUri;

        return Ok(new BrandUploadTokenView(
            mediaId,
            uploadUrl,
            signed.Token,
            signed.ExpiresAt,
            effectiveMaxBytes));
    }

    /// <summary>
    /// Pre-login white-label theme lookup by request host (custom domain or <c>&lt;slug&gt;.geek-video.geekatyourspot.com</c>).
    /// Returns only safe public branding fields via <see cref="PublicTenantThemeDto"/>.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("public/theme")]
    public async Task<IActionResult> GetPublicTheme([FromQuery] string? host, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host))
            return Failure(this, "A host query parameter is required.", VideoFailureCodes.InvalidRequest);

        var canonicalHost = VideoBrandRules.CanonicalHost(host);
        if (canonicalHost is null)
            return Failure(this, "The host query parameter is not a valid hostname.", VideoFailureCodes.InvalidRequest);

        return Answer(this, await repo.ResolveBrandByHostAsync(canonicalHost, ct));
    }

    /// <summary>
    /// Pre-login signed fetch URL for a host's public logo or favicon only.
    /// Strictly refuses watermarks, render videos, thumbnails, other brand assets, and cross-tenant media with 404.
    /// </summary>
    [AllowAnonymous]
    [HttpGet("public/media/{mediaId:guid}")]
    public async Task<IActionResult> GetPublicMedia(Guid mediaId, [FromQuery] string? host, CancellationToken ct)
    {
        if (mediaId == Guid.Empty)
            return BrandFailure(this, "A media id is required.", VideoFailureCodes.InvalidRequest);

        if (string.IsNullOrWhiteSpace(host))
            return BrandFailure(this, "A host query parameter is required.", VideoFailureCodes.InvalidRequest);

        var canonicalHost = VideoBrandRules.CanonicalHost(host);
        if (canonicalHost is null)
            return BrandFailure(this, "The host query parameter is not a valid hostname.", VideoFailureCodes.InvalidRequest);

        var resolved = await repo.ResolveBrandByHostAsync(canonicalHost, ct);
        if (!resolved.IsSuccess)
            return BrandFailure(this, resolved.Error, resolved.ErrorCode);

        var theme = resolved.Value!;
        if (mediaId != theme.LogoMediaId && mediaId != theme.FaviconMediaId)
            return BrandFailure(this, "Public brand media not found.", VideoFailureCodes.NotFound);

        if (uploadTokenSigner is null || mediaSettings is not { Configured: true, BaseUrl: not null, SigningKey: not null })
            return BrandFailure(this, "Public brand media storage is currently unavailable.", VideoFailureCodes.NotConfigured);

        var fetch = uploadTokenSigner.CreateFetchAddress(theme.WorkspaceId, mediaId);
        return Ok(new VideoRenderJobService.MediaFetchUrlView(mediaId, fetch.Address.AbsoluteUri, fetch.ExpiresAt));
    }

    private bool IsDemoWorkspace(Workspace workspace) =>
        workspace.Demo || DemoSignIn.Of(User) == true;

    private async Task TryEnsureDemoSeededAsync(Guid workspaceId, Guid userId, CancellationToken ct)
    {
        if (demoSeeder is null) return;

        try
        {
            var seeded = await demoSeeder.EnsureSeededAsync(workspaceId, userId, ct);
            if (!seeded.IsSuccess)
            {
                logger?.LogWarning(
                    "Best-effort demo workspace seeding failed on brand read for workspace {WorkspaceId}: {Code} {Error}",
                    workspaceId,
                    seeded.ErrorCode,
                    seeded.Error);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Best-effort demo workspace seeding threw on brand read for workspace {WorkspaceId}.", workspaceId);
        }
    }

    private static string? SanitizeFilename(string? filename)
    {
        if (filename is null) return null;
        var name = filename.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].Trim();
        if (name is "." or "..") return null;
        return name.Length is > 0 and <= MediaUploadToken.MaxNameCharacters && !name.Any(char.IsControl)
            ? name
            : null;
    }

    private static ObjectResult BrandFailure(ControllerBase controller, string? error, string? code) =>
        controller.StatusCode(StatusFor(code), new
        {
            error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error,
            code,
        });

    private static int StatusFor(string? code) => code switch
    {
        VideoFailureCodes.DemoPreviewOnly => StatusCodes.Status403Forbidden,
        _ => StoreAnswers.StatusFor(code),
    };
}
