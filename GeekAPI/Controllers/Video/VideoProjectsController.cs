using System.Globalization;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Social;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Logging;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Video;

/// <summary>
/// Workspace-scoped video project CRUD, storyboard saving with optimistic concurrency (<c>409</c>),
/// native 9:16 Short planning, multi-platform draft generation, and immediate server-side
/// <see cref="VideoGuardrailValidator"/> evaluation.
/// </summary>
[ApiController]
[Route("api/geek-video/projects")]
[Authorize(Policy = VideoAuthConstants.ManagePolicy)]
public sealed class VideoProjectsController(
    IVideoRepositoryClient repo,
    IWorkspaceStore workspaces,
    IBrandBrainStore? brand = null,
    IWorkspaceMemberStore? members = null,
    VideoLiveEvents? liveEvents = null,
    VideoStoryboardGenerator? storyboardGenerator = null,
    VideoRenderJobService? renderJobService = null,
    VideoShortsService? shortsService = null,
    SitePages? sitePages = null,
    IGccOwnProjectRepository? ownProjects = null,
    VideoVisualGenerator? visualGenerator = null,
    IHttpClientFactory? httpClients = null,
    MediaUploadTokenSigner? uploadTokenSigner = null,
    RepurposingMediaSettings? mediaSettings = null,
    TimeProvider? clock = null,
    VideoDemoWorkspaceSeeder? demoSeeder = null,
    VideoDemoSampleOptions? demoSamples = null,
    VideoDemoRateLimiter? demoRateLimiter = null,
    ILogger<VideoProjectsController>? logger = null) : ControllerBase
{
    private const int MaxRenderRequestBytes = 16_384;
    public const long DefaultProjectVideoMaxBytes = 500L * 1024 * 1024;

    public static readonly IReadOnlySet<string> AllowedProjectVideoContentTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "video/mp4",
        "video/quicktime",
        "video/webm",
    };

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public sealed record RenderProjectRequest(int? ScenePadMs = null);

    public sealed record ProjectUploadTokenRequest(
        string? ContentType,
        string? Filename,
        long? MaxBytes = null);

    public sealed record ProjectUploadTokenView(
        Guid MediaId,
        string UploadUrl,
        string Token,
        DateTimeOffset ExpiresAt,
        long MaxBytes);

    public sealed record UpdateShortRequest(
        string? Title = null,
        string? HookText = null,
        IReadOnlyList<string>? SceneIds = null,
        int? StartMs = null,
        int? EndMs = null,
        string? CropMode = null,
        string? CaptionStyle = null,
        string? CtaText = null,
        string? Status = null,
        string? ExpectedVersion = null,
        DateTimeOffset? ExpectedUpdatedAt = null);

    public sealed record CreateYouTubeDraftHttpRequest(
        string? Privacy,
        bool? MadeForKids,
        bool? AlteredContent,
        string? Title = null,
        string? Description = null,
        IReadOnlyList<string>? Tags = null,
        Guid? ThumbnailMediaId = null);

    public sealed record CreateShortDraftsHttpRequest(
        IReadOnlyList<string>? Platforms = null,
        string? CtaText = null,
        IReadOnlyDictionary<string, string>? Captions = null);

    public sealed record VideoToolsPageDto(
        Guid RagProjectId,
        Guid RunId,
        Guid SitePageId,
        string Url,
        string Title,
        string Section,
        DateTimeOffset? CrawledAt);

    public sealed record VideoToolsPagesResponse(
        string PathPrefix,
        int TotalCount,
        IReadOnlyList<VideoToolsPageDto> Pages);
    [HttpGet("/api/geek-video/demo/status")]
    public async Task<IActionResult> GetDemoStatus(CancellationToken ct = default)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        if (!IsDemoWorkspace(workspace!))
        {
            return Ok(new VideoDemoStatusDto(
                IsDemo: false,
                DailyStoryboardLimit: 0,
                RemainingStoryboardsToday: 0,
                SampleProjectId: null,
                SampleLongFormMediaId: null,
                SampleShortMediaId: null,
                SampleThumbnailMediaId: null));
        }

        var seeded = await TryEnsureDemoSeededAsync(workspace!.Id, userId, ct);
        var sampleProjectId = seeded?.Id;
        if (sampleProjectId is null)
        {
            var listed = await repo.ListProjectsAsync(workspace.Id, status: null, ct);
            if (listed.IsSuccess)
            {
                sampleProjectId = listed.Value!
                    .FirstOrDefault(p =>
                        string.Equals(p.SourcePageId, VideoDemoWorkspaceSeeder.SampleSourcePageId, StringComparison.Ordinal)
                        || string.Equals(p.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
                    ?.Id;
            }
        }

        var samples = demoSamples ?? VideoDemoSampleOptions.Empty;
        var limit = demoRateLimiter?.DailyLimit ?? samples.DailyStoryboardLimit;
        var remaining = demoRateLimiter?.Remaining(workspace.Id) ?? limit;

        return Ok(new VideoDemoStatusDto(
            IsDemo: true,
            DailyStoryboardLimit: limit,
            RemainingStoryboardsToday: remaining,
            SampleProjectId: sampleProjectId,
            SampleLongFormMediaId: samples.LongFormMediaId,
            SampleShortMediaId: samples.ShortMediaId,
            SampleThumbnailMediaId: samples.ThumbnailMediaId));
    }

    [HttpGet]
    public async Task<IActionResult> ListProjects([FromQuery] string? status, CancellationToken ct)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var normalizedStatus = string.IsNullOrWhiteSpace(status) ? null : status.Trim();
        if (normalizedStatus is not null && !VideoProjectStatuses.IsKnown(normalizedStatus))
            return Failure(this, "Unknown project status.", VideoFailureCodes.InvalidRequest);

        if (IsDemoWorkspace(workspace!))
            await TryEnsureDemoSeededAsync(workspace!.Id, userId, ct);

        return Answer(this, await repo.ListProjectsAsync(workspace!.Id, normalizedStatus, ct));
    }

    [HttpPost]
    public async Task<IActionResult> CreateProject([FromBody] CreateVideoProjectCommand? command, CancellationToken ct)
    {
        if (command is null)
            return Failure(this, "A video project payload is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!) && command.LongFormMediaId is not null)
        {
            return VideoFailure(
                this,
                "Demo workspaces are preview-only and cannot attach video media to projects.",
                VideoFailureCodes.DemoPreviewOnly);
        }

        var sanitized = command with
        {
            CreatedByUserId = userId,
            Status = null,
            ThumbnailMediaId = null,
        };

        var created = await repo.CreateProjectAsync(
            workspace!.Id,
            sanitized,
            ct);
        if (!created.IsSuccess)
            return Failure(this, created.Error, created.ErrorCode);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspace.Id,
                "ProjectUpdated",
                projectId: created.Value!.Id,
                status: created.Value.Status,
                ct: ct);
        }

        return Created($"/api/geek-video/projects/{created.Value!.Id:D}", created.Value);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetProject(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await repo.GetProjectAsync(workspace!.Id, id, ct));
    }

    [HttpPatch("{id:guid}")]
    public async Task<IActionResult> UpdateProject(Guid id, [FromBody] UpdateVideoProjectCommand? command, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (command is null)
            return Failure(this, "An update payload is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        var isDemo = IsDemoWorkspace(workspace!);
        if (isDemo && HasRestrictedDemoProjectMutation(command))
        {
            return VideoFailure(
                this,
                "Demo workspaces are preview-only and cannot modify media links, publishing metadata, or project status.",
                VideoFailureCodes.DemoPreviewOnly);
        }

        if (!isDemo && command.Status is not null)
        {
            var existing = await repo.GetProjectAsync(workspace!.Id, id, ct);
            if (existing.IsSuccess
                && string.Equals(existing.Value!.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal)
                && !string.Equals(command.Status.Trim(), VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            {
                return VideoFailure(
                    this,
                    "Demo preview projects cannot change status.",
                    VideoFailureCodes.DemoPreviewOnly);
            }
        }

        var updated = await repo.UpdateProjectAsync(workspace!.Id, id, command, ct);
        if (!updated.IsSuccess)
            return Failure(this, updated.Error, updated.ErrorCode);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspace.Id,
                "ProjectUpdated",
                projectId: updated.Value!.Id,
                status: updated.Value.Status,
                ct: ct);
        }

        return Ok(updated.Value);
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> DeleteProject(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.DeleteDrafts, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!))
        {
            var existingProject = await repo.GetProjectAsync(workspace!.Id, id, ct);
            if (!existingProject.IsSuccess)
                return VideoFailure(this, existingProject.Error, existingProject.ErrorCode);

            if (IsSeededDemoSampleProject(existingProject.Value!))
            {
                return VideoFailure(
                    this,
                    "Demo sample projects cannot be deleted.",
                    VideoFailureCodes.DemoPreviewOnly);
            }
        }

        var deleted = await repo.DeleteProjectAsync(workspace!.Id, id, ct);
        if (!deleted.IsSuccess)
            return Failure(this, deleted.Error, deleted.ErrorCode);

        if (liveEvents is not null)
            await liveEvents.PublishWorkspaceEventAsync(workspace.Id, "ProjectRemoved", projectId: id, ct: ct);

        return Ok(deleted.Value);
    }

    [HttpGet("{id:guid}/storyboard")]
    public async Task<IActionResult> GetStoryboard(Guid id, CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        return Answer(this, await repo.GetStoryboardAsync(workspace!.Id, id, ct));
    }

    [HttpPatch("{id:guid}/storyboard")]
    public async Task<IActionResult> UpsertStoryboard(
        Guid id,
        [FromBody] UpsertVideoStoryboardCommand? command,
        CancellationToken ct)
    {
        if (id == Guid.Empty)
            return Failure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (command is null)
            return Failure(this, "A storyboard payload is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(command.Title))
            return Failure(this, "Storyboard title must be 1 to 300 characters.", VideoFailureCodes.InvalidRequest);

        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!) && command.ProjectStatus is not null)
        {
            return VideoFailure(
                this,
                "Demo workspaces are preview-only and cannot change project status.",
                VideoFailureCodes.DemoPreviewOnly);
        }

        if (VideoBrandRules.StoryboardScenesProblem(command.Scenes) is { } sceneProblem)
            return Failure(this, sceneProblem, VideoFailureCodes.InvalidRequest);

        var candidate = new VideoStoryboardDto(
            Id: Guid.Empty,
            WorkspaceId: workspace!.Id,
            VideoProjectId: id,
            Title: command.Title.Trim(),
            Description: command.Description ?? "",
            Tags: command.Tags ?? [],
            VoiceId: string.IsNullOrWhiteSpace(command.VoiceId) ? VideoBrandRules.DefaultVoiceId : command.VoiceId.Trim(),
            CanvasColor: string.IsNullOrWhiteSpace(command.CanvasColor) ? VideoBrandRules.DefaultCanvasColor : command.CanvasColor.Trim(),
            AspectRatio: string.IsNullOrWhiteSpace(command.AspectRatio) ? VideoAspectRatios.Landscape16x9 : command.AspectRatio.Trim(),
            Fps: command.Fps ?? VideoBrandRules.DefaultFps,
            Scenes: command.Scenes ?? [],
            GuardrailReport: GuardrailReportDto.Empty,
            Version: command.ExpectedVersion,
            UpdatedAt: DateTimeOffset.UtcNow);

        var validator = new VideoGuardrailValidator(brand);
        var guardrailResult = await validator.ValidateForWorkspaceAsync(workspace.Id, candidate, ct);
        if (!guardrailResult.IsSuccess)
            return Failure(this, guardrailResult.Error, guardrailResult.ErrorCode);

        var saved = await repo.UpsertStoryboardAsync(
            workspace.Id,
            id,
            command with { GuardrailReport = guardrailResult.Value },
            ct);
        if (!saved.IsSuccess)
            return Failure(this, saved.Error, saved.ErrorCode);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspace.Id,
                "StoryboardUpdated",
                projectId: id,
                ct: ct);
        }

        return Ok(saved.Value);
    }

    [NonAction]
    public Task<IActionResult> GenerateStoryboard(Guid id, CancellationToken ct) =>
        GenerateStoryboard(id, command: null, ct);

    [HttpPost("{id:guid}/storyboard/generate")]
    public async Task<IActionResult> GenerateStoryboard(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] GenerateStoryboardCommand? command = null,
        CancellationToken ct = default)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (storyboardGenerator is null)
            return VideoFailure(this, "Storyboard generator is not configured.", VideoFailureCodes.NotConfigured);

        var isDemo = IsDemoWorkspace(workspace!);
        var ragOwnerId = workspace!.OwnerUserId != Guid.Empty ? workspace.OwnerUserId : userId;
        var isOperator = workspace.OperatorSince is not null || RepurposingRagAccess.HoldsOperatorRole(User);
        var viewer = RepurposingRagAccess.ViewerOf(ragOwnerId, isOperator);

        var generated = await storyboardGenerator.GenerateAsync(workspace.Id, id, isDemo, viewer, command, ct);
        return generated.IsSuccess
            ? Ok(generated.Value)
            : VideoFailure(this, generated.Error, generated.ErrorCode);
    }

    [HttpPost("upload-token")]
    public async Task<IActionResult> MintProjectUploadToken(
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] ProjectUploadTokenRequest? request,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!))
        {
            return VideoFailure(
                this,
                "Demo workspaces are preview-only and cannot upload source videos.",
                VideoFailureCodes.DemoPreviewOnly);
        }

        if (request is null)
            return VideoFailure(this, "An upload-token payload is required.", VideoFailureCodes.InvalidRequest);

        var normalizedContentType = request.ContentType?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(normalizedContentType) || !AllowedProjectVideoContentTypes.Contains(normalizedContentType))
        {
            return VideoFailure(
                this,
                $"contentType must be one of: {string.Join(", ", AllowedProjectVideoContentTypes.Order(StringComparer.Ordinal))}.",
                VideoFailureCodes.InvalidRequest);
        }

        var cleanName = SanitizeFilename(request.Filename);
        if (cleanName is null)
        {
            return VideoFailure(
                this,
                $"filename must be 1 to {MediaUploadToken.MaxNameCharacters} characters with no control characters.",
                VideoFailureCodes.InvalidRequest);
        }

        if (request.MaxBytes is <= 0)
            return VideoFailure(this, "maxBytes must be greater than zero.", VideoFailureCodes.InvalidRequest);

        var effectiveMaxBytes = request.MaxBytes ?? DefaultProjectVideoMaxBytes;
        if (effectiveMaxBytes > MediaUploadToken.MaxUploadBytes)
        {
            return VideoFailure(
                this,
                $"maxBytes for uploaded videos cannot exceed {MediaUploadToken.MaxUploadBytes} bytes.",
                VideoFailureCodes.InvalidRequest);
        }

        if (uploadTokenSigner is null || mediaSettings is not { Configured: true, BaseUrl: not null, SigningKey: not null })
            return VideoFailure(this, RepurposingMediaSettings.Unconfigured, VideoFailureCodes.NotConfigured);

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

        return Ok(new ProjectUploadTokenView(
            mediaId,
            uploadUrl,
            signed.Token,
            signed.ExpiresAt,
            effectiveMaxBytes));
    }

    [HttpPost("{id:guid}/scenes/{sceneId}/generate-visual")]
    public async Task<IActionResult> GenerateSceneVisual(Guid id, string sceneId, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(sceneId))
            return VideoFailure(this, "A scene id is required.", VideoFailureCodes.InvalidRequest);
        var isDemo = IsDemoWorkspace(workspace!);
        if (visualGenerator is null)
        {
            return isDemo
                ? VideoFailure(this, "Demo workspaces are preview-only and cannot generate visual assets.", VideoFailureCodes.DemoPreviewOnly)
                : VideoFailure(this, "Visual generator is not configured.", VideoFailureCodes.NotConfigured);
        }

        var (body, bodyError) = await ReadOptionalJsonRequestAsync<GenerateSceneVisualCommand>(
            "Scene visual generation request",
            ct);
        if (bodyError is not null) return bodyError;

        var generated = await visualGenerator.GenerateSceneVisualAsync(workspace!.Id, id, sceneId, isDemo, body, ct);
        return generated.IsSuccess
            ? Ok(generated.Value)
            : VideoFailure(this, generated.Error, generated.ErrorCode);
    }

    [HttpPost("{id:guid}/thumbnail/generate")]
    public async Task<IActionResult> GenerateThumbnail(Guid id, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        var isDemo = IsDemoWorkspace(workspace!);
        if (visualGenerator is null)
        {
            return isDemo
                ? VideoFailure(this, "Demo workspaces are preview-only and cannot generate thumbnails.", VideoFailureCodes.DemoPreviewOnly)
                : VideoFailure(this, "Visual generator is not configured.", VideoFailureCodes.NotConfigured);
        }

        var (body, bodyError) = await ReadOptionalJsonRequestAsync<GenerateThumbnailCommand>(
            "Thumbnail generation request",
            ct);
        if (bodyError is not null) return bodyError;

        var generated = await visualGenerator.GenerateThumbnailAsync(workspace!.Id, id, isDemo, body, ct);
        return generated.IsSuccess
            ? Ok(generated.Value)
            : VideoFailure(this, generated.Error, generated.ErrorCode);
    }

    [HttpPost("{id:guid}/render")]
    public async Task<IActionResult> Render(Guid id, [FromQuery] int? scenePadMs = null, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        var isDemo = IsDemoWorkspace(workspace!);
        if (renderJobService is null)
        {
            return isDemo
                ? RenderFailure("Demo workspaces are preview-only and cannot queue video renders.", VideoFailureCodes.DemoPreviewOnly, isDemo: true, demoSamples?.LongFormMediaId)
                : VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);
        }

        var (body, bodyError) = await ReadOptionalJsonRequestAsync<RenderProjectRequest>("Render request", ct);
        if (bodyError is not null) return bodyError;

        var effectiveScenePadMs = body?.ScenePadMs ?? scenePadMs;
        var queued = await renderJobService.EnqueueLongFormRenderAsync(workspace!.Id, id, isDemo, effectiveScenePadMs, ct);
        return queued.IsSuccess
            ? Created($"/api/geek-video/jobs/{queued.Value!.Id:D}", queued.Value)
            : RenderFailure(queued.Error, queued.ErrorCode, isDemo, demoSamples?.LongFormMediaId);
    }

    [HttpGet("{id:guid}/shorts")]
    public async Task<IActionResult> ListShorts(Guid id, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);

        var listed = shortsService is not null
            ? await shortsService.ListShortsAsync(workspace!.Id, id, ct)
            : await repo.ListShortsAsync(workspace!.Id, id, ct);
        return listed.IsSuccess
            ? Ok(listed.Value)
            : VideoFailure(this, listed.Error, listed.ErrorCode);
    }

    [HttpPost("{id:guid}/shorts/plan")]
    public async Task<IActionResult> PlanShorts(Guid id, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (shortsService is null)
            return VideoFailure(this, "Shorts service is not configured.", VideoFailureCodes.NotConfigured);

        var (body, bodyError) = await ReadOptionalJsonRequestAsync<PlanShortsCommand>("Short plan request", ct);
        if (bodyError is not null) return bodyError;

        var planned = await shortsService.PlanShortsAsync(workspace!.Id, id, body, ct);
        return planned.IsSuccess
            ? Ok(planned.Value)
            : VideoFailure(this, planned.Error, planned.ErrorCode);
    }

    [HttpPatch("{id:guid}/shorts/{shortId:guid}")]
    public async Task<IActionResult> UpdateShort(
        Guid id,
        Guid shortId,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] UpdateShortRequest? request,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.EditDrafts, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty || shortId == Guid.Empty)
            return VideoFailure(this, "A project id and a Short id are required.", VideoFailureCodes.InvalidRequest);
        if (request is null)
            return VideoFailure(this, "A Short update payload is required.", VideoFailureCodes.InvalidRequest);
        if (IsDemoWorkspace(workspace!) && request.Status is not null)
        {
            return VideoFailure(
                this,
                "Demo workspaces are preview-only and cannot change Short status.",
                VideoFailureCodes.DemoPreviewOnly);
        }
        if (shortsService is null)
            return VideoFailure(this, "Shorts service is not configured.", VideoFailureCodes.NotConfigured);

        var expectedUpdatedAt = request.ExpectedUpdatedAt;
        if (expectedUpdatedAt is null)
        {
            var token = !string.IsNullOrWhiteSpace(request.ExpectedVersion)
                ? request.ExpectedVersion
                : TryReadIfMatchHeader();
            if (!string.IsNullOrWhiteSpace(token))
            {
                if (!DateTimeOffset.TryParse(token.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
                    return VideoFailure(this, "expectedVersion must be a valid ISO-8601 timestamp.", VideoFailureCodes.InvalidRequest);
                expectedUpdatedAt = parsed;
            }
        }

        var updated = await shortsService.UpdateShortAsync(
            workspace!.Id,
            id,
            shortId,
            new UpdateVideoShortCommand(
                Title: request.Title,
                HookText: request.HookText,
                SceneIds: request.SceneIds,
                StartMs: request.StartMs,
                EndMs: request.EndMs,
                CropMode: request.CropMode,
                CaptionStyle: request.CaptionStyle,
                CtaText: request.CtaText,
                Status: request.Status,
                ExpectedUpdatedAt: expectedUpdatedAt,
                OutputMediaId: null),
            ct);
        return updated.IsSuccess
            ? Ok(updated.Value)
            : VideoFailure(this, updated.Error, updated.ErrorCode);
    }

    [HttpDelete("{id:guid}/shorts/{shortId:guid}")]
    public async Task<IActionResult> DeleteShort(Guid id, Guid shortId, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.DeleteDrafts, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty || shortId == Guid.Empty)
            return VideoFailure(this, "A project id and a Short id are required.", VideoFailureCodes.InvalidRequest);

        if (IsDemoWorkspace(workspace!))
        {
            var existingProject = await repo.GetProjectAsync(workspace!.Id, id, ct);
            if (!existingProject.IsSuccess)
                return VideoFailure(this, existingProject.Error, existingProject.ErrorCode);

            if (IsSeededDemoSampleProject(existingProject.Value!))
            {
                return VideoFailure(
                    this,
                    "Demo sample Shorts cannot be deleted.",
                    VideoFailureCodes.DemoPreviewOnly);
            }
        }

        if (shortsService is null)
            return VideoFailure(this, "Shorts service is not configured.", VideoFailureCodes.NotConfigured);

        var deleted = await shortsService.DeleteShortAsync(workspace!.Id, id, shortId, ct);
        return deleted.IsSuccess
            ? Ok(deleted.Value)
            : VideoFailure(this, deleted.Error, deleted.ErrorCode);
    }

    [HttpPost("{id:guid}/shorts/{shortId:guid}/render")]
    public async Task<IActionResult> RenderShort(
        Guid id,
        Guid shortId,
        [FromQuery] int? scenePadMs = null,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty || shortId == Guid.Empty)
            return VideoFailure(this, "A project id and a Short id are required.", VideoFailureCodes.InvalidRequest);

        var (body, bodyError) = await ReadOptionalJsonRequestAsync<RenderProjectRequest>("Render request", ct);
        if (bodyError is not null) return bodyError;

        var isDemo = IsDemoWorkspace(workspace!);
        var effectiveScenePadMs = body?.ScenePadMs ?? scenePadMs;

        Result<RenderJobDto> queued;
        if (shortsService is not null)
            queued = await shortsService.RenderShortAsync(workspace!.Id, id, shortId, isDemo, effectiveScenePadMs, ct);
        else if (renderJobService is not null)
            queued = await renderJobService.EnqueueShortRenderAsync(workspace!.Id, id, shortId, isDemo, effectiveScenePadMs, ct);
        else if (isDemo)
            return RenderFailure("Demo workspaces are preview-only and cannot queue video renders.", VideoFailureCodes.DemoPreviewOnly, isDemo: true, demoSamples?.ShortMediaId);
        else
            return VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);

        return queued.IsSuccess
            ? Created($"/api/geek-video/jobs/{queued.Value!.Id:D}", queued.Value)
            : RenderFailure(queued.Error, queued.ErrorCode, isDemo, demoSamples?.ShortMediaId);
    }

    [HttpPost("{id:guid}/youtube-draft")]
    public async Task<IActionResult> CreateYouTubeDraft(
        Guid id,
        [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] CreateYouTubeDraftHttpRequest? request,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (request is null)
            return VideoFailure(this, "A YouTube draft payload is required.", VideoFailureCodes.InvalidRequest);
        var isDemo = IsDemoWorkspace(workspace!);
        if (shortsService is null)
        {
            return isDemo
                ? VideoFailure(this, "Demo workspaces are preview-only and cannot create publishing drafts.", VideoFailureCodes.DemoPreviewOnly)
                : VideoFailure(this, "Shorts service is not configured.", VideoFailureCodes.NotConfigured);
        }

        var created = await shortsService.CreateYouTubeDraftAsync(
            workspace!.Id,
            id,
            isDemo,
            new CreateYouTubeDraftCommand(
                Privacy: request.Privacy,
                MadeForKids: request.MadeForKids,
                AlteredContent: request.AlteredContent,
                Title: request.Title,
                Description: request.Description,
                Tags: request.Tags,
                ThumbnailMediaId: request.ThumbnailMediaId),
            ct);
        return created.IsSuccess
            ? Created($"/api/geek-content-creator/drafts/{created.Value!.Id:D}", created.Value)
            : VideoFailure(this, created.Error, created.ErrorCode);
    }

    [HttpPost("{id:guid}/shorts/{shortId:guid}/drafts")]
    public async Task<IActionResult> CreateShortDrafts(
        Guid id,
        Guid shortId,
        CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty || shortId == Guid.Empty)
            return VideoFailure(this, "A project id and a Short id are required.", VideoFailureCodes.InvalidRequest);
        var isDemo = IsDemoWorkspace(workspace!);
        if (shortsService is null)
        {
            return isDemo
                ? VideoFailure(this, "Demo workspaces are preview-only and cannot create publishing drafts.", VideoFailureCodes.DemoPreviewOnly)
                : VideoFailure(this, "Shorts service is not configured.", VideoFailureCodes.NotConfigured);
        }

        var (request, bodyError) = await ReadOptionalJsonRequestAsync<CreateShortDraftsHttpRequest>("Short drafts request", ct);
        if (bodyError is not null) return bodyError;

        var created = await shortsService.CreateShortDraftsAsync(
            workspace!.Id,
            id,
            shortId,
            isDemo,
            request is null
                ? null
                : new CreateVideoShortDraftsCommand(request.Platforms, request.CtaText, request.Captions),
            ct);
        return created.IsSuccess
            ? Ok(created.Value)
            : VideoFailure(this, created.Error, created.ErrorCode);
    }

    [HttpPost("{id:guid}/re-export")]
    public async Task<IActionResult> ReExport(Guid id, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        var isDemo = IsDemoWorkspace(workspace!);
        if (renderJobService is null)
        {
            return isDemo
                ? RenderFailure("Demo workspaces are preview-only and cannot queue video renders.", VideoFailureCodes.DemoPreviewOnly, isDemo: true, demoSamples?.LongFormMediaId)
                : VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);
        }

        var queued = await renderJobService.EnqueueReExportAsync(workspace!.Id, id, isDemo, ct);
        return queued.IsSuccess
            ? Created($"/api/geek-video/jobs/{queued.Value!.Id:D}", queued.Value)
            : RenderFailure(queued.Error, queued.ErrorCode, isDemo, demoSamples?.LongFormMediaId);
    }

    [HttpGet("{id:guid}/jobs")]
    public async Task<IActionResult> ListJobs(Guid id, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        if (id == Guid.Empty)
            return VideoFailure(this, "A project id is required.", VideoFailureCodes.InvalidRequest);
        if (renderJobService is null)
            return VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);

        var listed = await renderJobService.ListProjectJobsAsync(workspace!.Id, id, ct);
        return listed.IsSuccess
            ? Ok(listed.Value)
            : VideoFailure(this, listed.Error, listed.ErrorCode);
    }

    [HttpPost("/api/geek-video/jobs/{jobId:guid}/cancel")]
    public async Task<IActionResult> CancelJob(Guid jobId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.StartRuns, ct);
        if (refusal is not null) return refusal;

        if (jobId == Guid.Empty)
            return VideoFailure(this, "A job id is required.", VideoFailureCodes.InvalidRequest);
        if (renderJobService is null)
            return VideoFailure(this, "Render job service is not configured.", VideoFailureCodes.NotConfigured);

        var cancelled = await renderJobService.CancelJobAsync(workspace!.Id, jobId, ct);
        return cancelled.IsSuccess
            ? Ok(cancelled.Value)
            : VideoFailure(this, cancelled.Error, cancelled.ErrorCode);
    }

    [HttpGet("/api/geek-video/jobs/{jobId:guid}")]
    public async Task<IActionResult> GetJob(Guid jobId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        if (jobId == Guid.Empty)
            return VideoFailure(this, "A job id is required.", VideoFailureCodes.InvalidRequest);

        var found = await repo.GetRenderJobAsync(workspace!.Id, jobId, ct);
        return found.IsSuccess
            ? Ok(found.Value)
            : VideoFailure(this, found.Error, found.ErrorCode);
    }

    [HttpGet("/api/geek-video/quota")]
    public async Task<IActionResult> GetQuota(CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var usage = await repo.GetRenderQuotaUsageAsync(workspace!.Id, ct);
        return usage.IsSuccess
            ? Ok(usage.Value)
            : VideoFailure(this, usage.Error, usage.ErrorCode);
    }

    [HttpPut("/api/geek-video/quota")]
    public async Task<IActionResult> UpsertQuota([FromBody] UpsertTenantRenderQuotaCommand? command, CancellationToken ct = default)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ManageBrandBrain, ct);
        if (refusal is not null) return refusal;

        if (IsDemoWorkspace(workspace!))
        {
            return VideoFailure(
                this,
                "Demo workspaces are preview-only and cannot change render quotas.",
                VideoFailureCodes.DemoPreviewOnly);
        }

        if (VideoQuotaRules.Validate(command) is { } validationError)
            return VideoFailure(this, validationError, VideoFailureCodes.InvalidRequest);

        var updated = await repo.UpsertRenderQuotaAsync(workspace!.Id, command!, ct);
        return updated.IsSuccess
            ? Ok(updated.Value)
            : VideoFailure(this, updated.Error, updated.ErrorCode);
    }

    [HttpGet("/api/geek-video/media/{mediaId:guid}/url")]
    public async Task<IActionResult> GetMediaUrl(Guid mediaId, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        if (mediaId == Guid.Empty)
            return VideoFailure(this, "A media id is required.", VideoFailureCodes.InvalidRequest);
        if (renderJobService is null)
            return VideoFailure(this, RepurposingMediaSettings.Unconfigured, VideoFailureCodes.NotConfigured);

        var isDemo = IsDemoWorkspace(workspace!);
        var resolved = await renderJobService.GetMediaFetchUrlAsync(workspace!.Id, mediaId, isDemo, ct);
        return resolved.IsSuccess
            ? Ok(resolved.Value)
            : VideoFailure(this, resolved.Error, resolved.ErrorCode);
    }

    [HttpGet("/api/geek-video/tools-pages")]
    public async Task<IActionResult> ListToolsPages(
        [FromQuery] string? pathPrefix = "/tools/",
        [FromQuery] Guid? ragProjectId = null,
        [FromQuery] string? search = null,
        CancellationToken ct = default)
    {
        var (workspace, _, userId, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        if (ragProjectId is { } explicitId && explicitId == Guid.Empty)
            return VideoFailure(this, "ragProjectId cannot be an empty guid.", VideoFailureCodes.InvalidRequest);

        if (sitePages is null)
            return VideoFailure(this, "Site pages service is not configured.", VideoFailureCodes.NotConfigured);

        var effectivePrefix = HttpContext?.Request?.Query.TryGetValue("pathPrefix", out var rawQueryPrefix) == true
            ? rawQueryPrefix.ToString()
            : pathPrefix;
        var normalizedPrefix = NormalizeToolsPathPrefix(effectivePrefix);
        var needle = string.IsNullOrWhiteSpace(search) ? null : search.Trim();

        var ragOwnerId = workspace!.OwnerUserId != Guid.Empty ? workspace.OwnerUserId : userId;
        var isOperator = workspace.OperatorSince is not null || RepurposingRagAccess.HoldsOperatorRole(User);
        var viewer = RepurposingRagAccess.ViewerOf(ragOwnerId, isOperator);

        var collected = new List<VideoToolsPageDto>();
        if (ragProjectId is { } targetProjectId)
        {
            var listed = await sitePages.ListAsync(viewer, targetProjectId, ct);
            if (!listed.IsSuccess)
                return VideoFailure(this, listed.Error, listed.ErrorCode);

            AppendSitePages(collected, targetProjectId, listed.Value!);
        }
        else
        {
            if (ownProjects is null)
                return VideoFailure(this, "RAG project directory is not configured.", VideoFailureCodes.NotConfigured);

            IReadOnlyList<GccOwnProjectDto> owned;
            try
            {
                owned = await ownProjects.ListAsync(viewer, ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return VideoFailure(
                    this,
                    $"RAG projects could not be listed just now ({ex.GetType().Name}).",
                    VideoFailureCodes.StoreUnavailable);
            }

            foreach (var project in owned)
            {
                var listed = await sitePages.ListAsync(viewer, project.Id, ct);
                if (!listed.IsSuccess)
                {
                    if (listed.ErrorCode is SocialFailureCodes.InvalidRequest or SocialFailureCodes.NotFound)
                        continue;
                    return VideoFailure(this, listed.Error, listed.ErrorCode);
                }

                AppendSitePages(collected, project.Id, listed.Value!);
            }
        }

        var deduplicated = collected
            .OrderByDescending(p => p.CrawledAt ?? DateTimeOffset.MinValue)
            .DistinctBy(p => p.Url.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
            .Where(p => MatchesToolsPrefix(p.Url, normalizedPrefix)
                && (needle is null
                    || p.Title.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || p.Url.Contains(needle, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(p => p.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return Ok(new VideoToolsPagesResponse(normalizedPrefix, deduplicated.Count, deduplicated));
    }

    [HttpGet("/api/geek-video/news-articles")]
    public async Task<IActionResult> ListNewsArticles(
        [FromQuery] string? topic = VideoStoryboardGenerator.DefaultNewsTopic,
        [FromQuery] int days = VideoStoryboardGenerator.DefaultNewsDays,
        CancellationToken ct = default)
    {
        var (_, _, _, refusal) = await WorkspaceMemberOfAsync(
            this, workspaces, members, WorkspacePermission.ViewRunsAndDrafts, ct);
        if (refusal is not null) return refusal;

        var effectiveTopic = string.IsNullOrWhiteSpace(topic)
            ? VideoStoryboardGenerator.DefaultNewsTopic
            : topic.Trim();
        if (effectiveTopic.Length > 100 || effectiveTopic.Any(char.IsControl))
            return VideoFailure(this, "topic must be 1 to 100 printable characters.", VideoFailureCodes.InvalidRequest);

        var effectiveDays = Math.Clamp(days, VideoStoryboardGenerator.MinNewsDays, VideoStoryboardGenerator.MaxNewsDays);
        if (httpClients is null)
            return VideoFailure(this, "Verified news store is not configured.", VideoFailureCodes.NotConfigured);

        var fetched = await VideoStoryboardGenerator.FetchVerifiedNewsArticlesAsync(
            httpClients,
            effectiveTopic,
            effectiveDays,
            _clock.GetUtcNow(),
            ct);
        if (!fetched.IsSuccess)
            return VideoFailure(this, fetched.Error, fetched.ErrorCode);

        return Ok(new VerifiedNewsArticlesResponse(effectiveTopic, effectiveDays, fetched.Value!));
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

    private static void AppendSitePages(List<VideoToolsPageDto> destination, Guid ragProjectId, SitePageList list)
    {
        foreach (var page in list.Pages)
        {
            destination.Add(new VideoToolsPageDto(
                RagProjectId: ragProjectId,
                RunId: list.RunId,
                SitePageId: page.PageId,
                Url: page.Url,
                Title: page.Title,
                Section: page.Section,
                CrawledAt: list.CrawledAt));
        }
    }

    private static string NormalizeToolsPathPrefix(string? pathPrefix)
    {
        if (pathPrefix is null)
            return "/tools/";

        var trimmed = pathPrefix.Trim();
        if (trimmed.Length == 0 || trimmed == "/")
            return "/";

        return trimmed.StartsWith('/') ? trimmed : "/" + trimmed;
    }

    private static bool MatchesToolsPrefix(string url, string normalizedPrefix)
    {
        if (normalizedPrefix == "/")
            return true;

        return Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            && parsed.AbsolutePath.StartsWith(normalizedPrefix, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<(TRequest? Body, IActionResult? Refusal)> ReadOptionalJsonRequestAsync<TRequest>(
        string label,
        CancellationToken ct) where TRequest : class
    {
        if (HttpContext?.Request is not { } request)
            return (null, null);

        if (request.ContentLength is > MaxRenderRequestBytes)
            return (null, VideoFailure(this, $"{label} body is too large.", VideoFailureCodes.InvalidRequest));

        if (request.Body is null || !request.Body.CanRead || (request.ContentLength is null or 0 && string.IsNullOrWhiteSpace(request.ContentType)))
            return (null, null);

        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var buffer = new char[MaxRenderRequestBytes + 1];
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct);
            if (read == 0) break;
            totalRead += read;
        }

        if (totalRead > MaxRenderRequestBytes)
            return (null, VideoFailure(this, $"{label} body is too large.", VideoFailureCodes.InvalidRequest));
        if (totalRead == 0)
            return (null, null);

        var raw = new string(buffer, 0, totalRead);
        if (string.IsNullOrWhiteSpace(raw))
            return (null, null);

        try
        {
            var parsed = JsonSerializer.Deserialize<TRequest>(raw, GeekApiJsonOptions.ForBinding());
            return (parsed, null);
        }
        catch (JsonException)
        {
            return (null, VideoFailure(this, $"{label} JSON payload is malformed.", VideoFailureCodes.InvalidRequest));
        }
    }

    private string? TryReadIfMatchHeader()
    {
        var raw = HttpContext?.Request?.Headers.IfMatch.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..].Trim();
        return trimmed.Trim('"');
    }

    private bool IsDemoWorkspace(Workspace workspace) =>
        workspace.Demo || DemoSignIn.Of(User) == true;

    private static bool IsSeededDemoSampleProject(VideoProjectDto project) =>
        string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal)
        || string.Equals(project.SourcePageId, VideoDemoWorkspaceSeeder.SampleSourcePageId, StringComparison.Ordinal);

    private static bool HasRestrictedDemoProjectMutation(UpdateVideoProjectCommand command) =>
        command.LongFormMediaId is not null
        || command.ThumbnailMediaId is not null
        || command.LocalProjectPath is not null
        || command.YouTubeDraftId is not null
        || command.YouTubePostId is not null
        || command.YouTubeUrl is not null
        || command.Status is not null;

    private async Task<VideoProjectDto?> TryEnsureDemoSeededAsync(Guid workspaceId, Guid userId, CancellationToken ct)
    {
        if (demoSeeder is null) return null;

        try
        {
            var seeded = await demoSeeder.EnsureSeededAsync(workspaceId, userId, ct);
            if (seeded.IsSuccess)
                return seeded.Value;

            logger?.LogWarning(
                "Best-effort demo workspace seeding failed for workspace {WorkspaceId}: {Code} {Error}",
                workspaceId,
                seeded.ErrorCode,
                seeded.Error);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Best-effort demo workspace seeding threw for workspace {WorkspaceId}.", workspaceId);
            return null;
        }
    }

    private ObjectResult RenderFailure(string? error, string? code, bool isDemo, Guid? sampleMediaId)
    {
        if (isDemo && string.Equals(code, VideoFailureCodes.DemoPreviewOnly, StringComparison.Ordinal))
        {
            var sampleThumbnailMediaId = demoSamples?.ThumbnailMediaId;
            if (sampleMediaId is not null || sampleThumbnailMediaId is not null)
            {
                var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["error"] = string.IsNullOrWhiteSpace(error)
                        ? "Demo workspaces are preview-only and cannot queue video renders."
                        : error,
                    ["code"] = code,
                };
                if (sampleMediaId is { } sampleId)
                    payload["sampleMediaId"] = sampleId;
                if (sampleThumbnailMediaId is { } thumbId)
                    payload["sampleThumbnailMediaId"] = thumbId;
                return StatusCode(StatusCodes.Status403Forbidden, payload);
            }
        }

        return VideoFailure(this, error, code);
    }

    private static ObjectResult VideoFailure(ControllerBase controller, string? error, string? code) =>
        controller.StatusCode(StatusFor(code), new
        {
            error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error,
            code,
        });

    private static int StatusFor(string? code) => code switch
    {
        VideoFailureCodes.RateLimited => StatusCodes.Status429TooManyRequests,
        VideoFailureCodes.DemoPreviewOnly => StatusCodes.Status403Forbidden,
        _ => StoreAnswers.StatusFor(code),
    };
}
