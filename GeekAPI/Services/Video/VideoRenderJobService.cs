using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Video;

/// <summary>
/// Compiles immutable <see cref="RenderSpecDto"/> snapshots (defaulting <c>scenePadMs</c> to 300),
/// enforces <c>demo_preview_only</c> and <see cref="VideoGuardrailValidator"/> hard render gates,
/// coordinates <c>re_export</c> and cancellation, and drives the worker lease/upload-token/completion protocol.
/// </summary>
public sealed class VideoRenderJobService(
    IVideoRepositoryClient repo,
    VideoGuardrailValidator? validator = null,
    VideoLiveEvents? liveEvents = null,
    MediaUploadTokenSigner? uploadTokenSigner = null,
    RepurposingMediaSettings? mediaSettings = null,
    IWorkspaceStore? workspaces = null,
    TimeProvider? clock = null,
    ILogger<VideoRenderJobService>? logger = null,
    VideoDemoSampleOptions? demoSamples = null,
    VideoBillingOutboxSignal? billingOutboxSignal = null)
{
    public const int MaxScenePadMs = 60_000;
    public const int MinLeaseSeconds = StoreLimits.MinLeaseSeconds;
    public const int MaxLeaseSeconds = StoreLimits.MaxLeaseSeconds;

    /// <summary>Response returned to an active render worker so it can stream an artifact directly to the media server.</summary>
    public sealed record WorkerUploadTokenView(
        Guid MediaId,
        string UploadUrl,
        string Token,
        DateTimeOffset ExpiresAt,
        long MaxBytes);

    /// <summary>Short-lived signed fetch URL returned to a workspace member for a workspace-owned video, thumbnail, or brand asset.</summary>
    public sealed record MediaFetchUrlView(
        Guid MediaId,
        string Url,
        DateTimeOffset ExpiresAt);

    private readonly VideoGuardrailValidator _validator = validator ?? new VideoGuardrailValidator();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // ----- Operator Enqueue, List & Cancel -----

    public async Task<Result<RenderJobDto>> EnqueueLongFormRenderAsync(
        Guid workspaceId,
        Guid projectId,
        bool isDemo,
        int? scenePadMs = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail("A project id is required.", VideoFailureCodes.InvalidRequest);

        var padResult = NormalizeScenePadMs(scenePadMs);
        if (!padResult.IsSuccess)
            return Fail(padResult.Error!, padResult.ErrorCode!);

        if (isDemo)
            return DemoRefusal();

        var projectResult = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectResult.IsSuccess)
            return Fail(projectResult.Error ?? "Video project not found.", projectResult.ErrorCode ?? VideoFailureCodes.NotFound);

        var project = projectResult.Value!;
        if (string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            return DemoRefusal();

        var storyboardResult = await LoadAndValidateStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!storyboardResult.IsSuccess)
            return Fail(storyboardResult.Error!, storyboardResult.ErrorCode!);
        var storyboard = storyboardResult.Value!;

        var scenes = CloneScenes(storyboard.Scenes);
        if (scenes.Count == 0)
            return Fail("Storyboard must contain at least one scene before rendering.", VideoFailureCodes.InvalidRequest);

        var brandResult = await LoadTenantBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (!brandResult.IsSuccess)
            return Fail(brandResult.Error!, brandResult.ErrorCode!);
        var brand = brandResult.Value!;

        var jobId = Guid.NewGuid();
        var aspectRatio = string.IsNullOrWhiteSpace(storyboard.AspectRatio)
            ? VideoAspectRatios.Landscape16x9
            : storyboard.AspectRatio.Trim();

        var spec = new RenderSpecDto(
            JobId: jobId,
            WorkspaceId: workspaceId,
            VideoProjectId: project.Id,
            VideoShortId: null,
            JobType: RenderJobTypes.LongForm,
            VoiceId: ResolveVoiceId(storyboard.VoiceId, brand.DefaultVoiceId),
            CanvasColor: ResolveCanvasColor(storyboard.CanvasColor, brand.ThemeTokens.CanvasColor),
            AspectRatio: aspectRatio,
            Fps: ResolveFps(storyboard.Fps, brand.DefaultFps),
            Resolution: ResolveResolution(aspectRatio, brand.DefaultResolution),
            ScenePadMs: padResult.Value,
            Scenes: scenes,
            BrandAssets: CloneBrandAssets(brand.BrandAssets),
            AppName: string.IsNullOrWhiteSpace(brand.AppName) ? null : brand.AppName.Trim(),
            LogoMediaId: brand.LogoMediaId,
            WatermarkMediaId: brand.WatermarkMediaId,
            AccentColor: string.IsNullOrWhiteSpace(brand.ThemeTokens.AccentColor) ? null : brand.ThemeTokens.AccentColor.Trim(),
            SlideBackgroundColor: string.IsNullOrWhiteSpace(brand.ThemeTokens.SlideBackgroundColor) ? null : brand.ThemeTokens.SlideBackgroundColor.Trim(),
            SourceUrl: string.IsNullOrWhiteSpace(project.SourceUrl) ? null : project.SourceUrl.Trim(),
            FooterText: string.IsNullOrWhiteSpace(brand.ThemeTokens.FooterText) ? null : brand.ThemeTokens.FooterText.Trim(),
            PresenterMode: string.IsNullOrWhiteSpace(brand.ThemeTokens.PresenterMode) ? null : brand.ThemeTokens.PresenterMode.Trim());

        return await EnqueueCompiledJobAsync(
            workspaceId,
            new EnqueueRenderJobCommand(project.Id, RenderJobTypes.LongForm, spec, JobId: jobId),
            ct).ConfigureAwait(false);
    }

    public async Task<Result<RenderJobDto>> EnqueueShortRenderAsync(
        Guid workspaceId,
        Guid projectId,
        Guid shortId,
        bool isDemo,
        int? scenePadMs = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail("A project id is required.", VideoFailureCodes.InvalidRequest);
        if (shortId == Guid.Empty)
            return Fail("A Short id is required.", VideoFailureCodes.InvalidRequest);

        var padResult = NormalizeScenePadMs(scenePadMs);
        if (!padResult.IsSuccess)
            return Fail(padResult.Error!, padResult.ErrorCode!);

        if (isDemo)
            return DemoRefusal();

        var projectResult = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectResult.IsSuccess)
            return Fail(projectResult.Error ?? "Video project not found.", projectResult.ErrorCode ?? VideoFailureCodes.NotFound);

        var project = projectResult.Value!;
        if (string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            return DemoRefusal();

        var shortResult = await repo.GetShortAsync(workspaceId, projectId, shortId, ct).ConfigureAwait(false);
        if (!shortResult.IsSuccess)
            return Fail(shortResult.Error ?? "Video Short not found.", shortResult.ErrorCode ?? VideoFailureCodes.NotFound);
        var shortDto = shortResult.Value!;

        var cropModeError = VideoShortsService.ValidateCropModeForSourceMode(shortDto.SourceMode, shortDto.CropMode);
        if (cropModeError is not null)
            return Fail(cropModeError, VideoFailureCodes.InvalidRequest);

        var brandResult = await LoadTenantBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (!brandResult.IsSuccess)
            return Fail(brandResult.Error!, brandResult.ErrorCode!);
        var brand = brandResult.Value!;

        var jobId = Guid.NewGuid();
        RenderSpecDto spec;

        if (string.Equals(shortDto.SourceMode, VideoShortSourceModes.VideoCrop, StringComparison.Ordinal))
        {
            if (project.LongFormMediaId is not { } sourceMediaId || sourceMediaId == Guid.Empty)
            {
                return Fail(
                    "Source video media is required before cropping a Short.",
                    VideoFailureCodes.Conflict);
            }

            IReadOnlyList<VideoSceneDto>? matchedScenes = null;
            if (shortDto.SceneIds.Count > 0)
            {
                var storyboardResult = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
                if (!storyboardResult.IsSuccess)
                {
                    if (storyboardResult.ErrorCode != VideoFailureCodes.NotFound)
                    {
                        return Fail(
                            storyboardResult.Error ?? "Storyboard could not be loaded.",
                            storyboardResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
                    }
                }
                else if (storyboardResult.Value?.Scenes is { Count: > 0 } boardScenes)
                {
                    var byId = new Dictionary<string, VideoSceneDto>(StringComparer.Ordinal);
                    foreach (var scene in boardScenes)
                    {
                        if (scene is not null && !string.IsNullOrWhiteSpace(scene.SceneId))
                            byId.TryAdd(scene.SceneId, scene);
                    }

                    var ordered = new List<VideoSceneDto>(shortDto.SceneIds.Count);
                    foreach (var sceneId in shortDto.SceneIds)
                    {
                        if (!string.IsNullOrWhiteSpace(sceneId) && byId.TryGetValue(sceneId, out var matched))
                            ordered.Add(matched);
                    }

                    if (ordered.Count > 0)
                        matchedScenes = CloneScenes(ordered);
                }
            }

            spec = new RenderSpecDto(
                JobId: jobId,
                WorkspaceId: workspaceId,
                VideoProjectId: project.Id,
                VideoShortId: shortDto.Id,
                JobType: RenderJobTypes.ShortRepurpose,
                VoiceId: ResolveVoiceId(null, brand.DefaultVoiceId),
                CanvasColor: ResolveCanvasColor(null, brand.ThemeTokens.CanvasColor),
                AspectRatio: VideoAspectRatios.Vertical9x16,
                Fps: ResolveFps(0, brand.DefaultFps),
                Resolution: ResolveResolution(VideoAspectRatios.Vertical9x16, null),
                ScenePadMs: padResult.Value,
                Scenes: matchedScenes,
                BrandAssets: CloneBrandAssets(brand.BrandAssets),
                CaptionStyle: shortDto.CaptionStyle,
                CtaText: shortDto.CtaText,
                HookText: shortDto.HookText,
                SourceMediaId: sourceMediaId,
                StartMs: shortDto.StartMs,
                EndMs: shortDto.EndMs,
                CropMode: shortDto.CropMode,
                AppName: string.IsNullOrWhiteSpace(brand.AppName) ? null : brand.AppName.Trim(),
                LogoMediaId: brand.LogoMediaId,
                WatermarkMediaId: brand.WatermarkMediaId);
        }
        else
        {
            var storyboardResult = await LoadAndValidateStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
            if (!storyboardResult.IsSuccess)
                return Fail(storyboardResult.Error!, storyboardResult.ErrorCode!);
            var storyboard = storyboardResult.Value!;

            var selectedResult = SelectShortScenes(storyboard, shortDto);
            if (!selectedResult.IsSuccess)
                return Fail(selectedResult.Error!, selectedResult.ErrorCode!);

            spec = new RenderSpecDto(
                JobId: jobId,
                WorkspaceId: workspaceId,
                VideoProjectId: project.Id,
                VideoShortId: shortDto.Id,
                JobType: RenderJobTypes.ShortRepurpose,
                VoiceId: ResolveVoiceId(storyboard.VoiceId, brand.DefaultVoiceId),
                CanvasColor: ResolveCanvasColor(storyboard.CanvasColor, brand.ThemeTokens.CanvasColor),
                AspectRatio: VideoAspectRatios.Vertical9x16,
                Fps: ResolveFps(storyboard.Fps, brand.DefaultFps),
                Resolution: ResolveResolution(VideoAspectRatios.Vertical9x16, null),
                ScenePadMs: padResult.Value,
                Scenes: CloneScenes(selectedResult.Value!),
                BrandAssets: CloneBrandAssets(brand.BrandAssets),
                CaptionStyle: shortDto.CaptionStyle,
                CtaText: shortDto.CtaText,
                HookText: shortDto.HookText,
                CropMode: shortDto.CropMode,
                AppName: string.IsNullOrWhiteSpace(brand.AppName) ? null : brand.AppName.Trim(),
                LogoMediaId: brand.LogoMediaId,
                WatermarkMediaId: brand.WatermarkMediaId);
        }

        return await EnqueueCompiledJobAsync(
            workspaceId,
            new EnqueueRenderJobCommand(project.Id, RenderJobTypes.ShortRepurpose, spec, VideoShortId: shortDto.Id, JobId: jobId),
            ct).ConfigureAwait(false);
    }

    public async Task<Result<RenderJobDto>> EnqueueReExportAsync(
        Guid workspaceId,
        Guid projectId,
        bool isDemo,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail("A project id is required.", VideoFailureCodes.InvalidRequest);

        if (isDemo)
            return DemoRefusal();

        var projectResult = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectResult.IsSuccess)
            return Fail(projectResult.Error ?? "Video project not found.", projectResult.ErrorCode ?? VideoFailureCodes.NotFound);

        var project = projectResult.Value!;
        if (string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            return DemoRefusal();

        if (string.IsNullOrWhiteSpace(project.LocalProjectPath))
        {
            return Fail(
                "This project does not have a saved local Concat project path yet. Render the project first before re-exporting.",
                VideoFailureCodes.Conflict);
        }

        var brandResult = await LoadTenantBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (!brandResult.IsSuccess)
            return Fail(brandResult.Error!, brandResult.ErrorCode!);
        var brand = brandResult.Value!;

        var localPath = project.LocalProjectPath.Trim();
        var jobId = Guid.NewGuid();
        var spec = new RenderSpecDto(
            JobId: jobId,
            WorkspaceId: workspaceId,
            VideoProjectId: project.Id,
            VideoShortId: null,
            JobType: RenderJobTypes.ReExport,
            VoiceId: ResolveVoiceId(null, brand.DefaultVoiceId),
            CanvasColor: ResolveCanvasColor(null, brand.ThemeTokens.CanvasColor),
            AspectRatio: VideoAspectRatios.Landscape16x9,
            Fps: ResolveFps(0, brand.DefaultFps),
            Resolution: ResolveResolution(VideoAspectRatios.Landscape16x9, brand.DefaultResolution),
            ScenePadMs: VideoBrandRules.DefaultScenePadMs,
            BrandAssets: CloneBrandAssets(brand.BrandAssets),
            LocalProjectPath: localPath,
            AppName: string.IsNullOrWhiteSpace(brand.AppName) ? null : brand.AppName.Trim(),
            LogoMediaId: brand.LogoMediaId,
            WatermarkMediaId: brand.WatermarkMediaId,
            AccentColor: string.IsNullOrWhiteSpace(brand.ThemeTokens.AccentColor) ? null : brand.ThemeTokens.AccentColor.Trim(),
            SlideBackgroundColor: string.IsNullOrWhiteSpace(brand.ThemeTokens.SlideBackgroundColor) ? null : brand.ThemeTokens.SlideBackgroundColor.Trim(),
            SourceUrl: string.IsNullOrWhiteSpace(project.SourceUrl) ? null : project.SourceUrl.Trim(),
            FooterText: string.IsNullOrWhiteSpace(brand.ThemeTokens.FooterText) ? null : brand.ThemeTokens.FooterText.Trim(),
            PresenterMode: string.IsNullOrWhiteSpace(brand.ThemeTokens.PresenterMode) ? null : brand.ThemeTokens.PresenterMode.Trim());

        return await EnqueueCompiledJobAsync(
            workspaceId,
            new EnqueueRenderJobCommand(project.Id, RenderJobTypes.ReExport, spec, JobId: jobId, LocalProjectPath: localPath),
            ct).ConfigureAwait(false);
    }

    public async Task<Result<IReadOnlyList<RenderJobDto>>> ListProjectJobsAsync(
        Guid workspaceId,
        Guid projectId,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Result<IReadOnlyList<RenderJobDto>>.Failure("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Result<IReadOnlyList<RenderJobDto>>.Failure("A project id is required.", VideoFailureCodes.InvalidRequest);

        var projectResult = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectResult.IsSuccess)
            return Result<IReadOnlyList<RenderJobDto>>.Failure(
                projectResult.Error ?? "Video project not found.",
                projectResult.ErrorCode ?? VideoFailureCodes.NotFound);

        return await repo.ListRenderJobsAsync(workspaceId, projectId, ct).ConfigureAwait(false);
    }

    public async Task<Result<RenderJobDto>> CancelJobAsync(
        Guid workspaceId,
        Guid jobId,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (jobId == Guid.Empty)
            return Fail("A job id is required.", VideoFailureCodes.InvalidRequest);

        var cancelled = await repo.CancelRenderJobAsync(workspaceId, jobId, ct).ConfigureAwait(false);
        if (!cancelled.IsSuccess)
            return Fail(cancelled.Error ?? "Render job could not be cancelled.", cancelled.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

        var job = cancelled.Value!;
        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                job.WorkspaceId,
                "JobCancelled",
                projectId: job.VideoProjectId,
                shortId: job.VideoShortId,
                jobId: job.Id,
                status: job.Status,
                progressPct: job.ProgressPct,
                jobType: job.JobType,
                ct: ct).ConfigureAwait(false);
        }

        return Result<RenderJobDto>.Success(job);
    }

    public Task<Result<MediaFetchUrlView>> GetMediaFetchUrlAsync(
        Guid workspaceId,
        Guid mediaId,
        CancellationToken ct = default) =>
        GetMediaFetchUrlAsync(workspaceId, mediaId, isDemo: false, ct);

    public async Task<Result<MediaFetchUrlView>> GetMediaFetchUrlAsync(
        Guid workspaceId,
        Guid mediaId,
        bool isDemo,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Result<MediaFetchUrlView>.Failure("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (mediaId == Guid.Empty)
            return Result<MediaFetchUrlView>.Failure("A media id is required.", VideoFailureCodes.InvalidRequest);

        if (uploadTokenSigner is null || mediaSettings is not { Configured: true, BaseUrl: not null, SigningKey: not null })
            return Result<MediaFetchUrlView>.Failure(RepurposingMediaSettings.Unconfigured, VideoFailureCodes.NotConfigured);

        var owned = await WorkspaceOwnsMediaAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        if (!owned.IsSuccess)
        {
            return Result<MediaFetchUrlView>.Failure(
                owned.Error ?? "Video media ownership could not be verified.",
                owned.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (!owned.Value)
            return Result<MediaFetchUrlView>.Failure("Video media not found.", VideoFailureCodes.NotFound);

        var signingWorkspaceId = isDemo && demoSamples is not null && demoSamples.IsSampleMedia(mediaId)
            ? demoSamples.ResolveSigningWorkspaceId(workspaceId, mediaId)
            : workspaceId;

        var fetch = uploadTokenSigner.CreateFetchAddress(signingWorkspaceId, mediaId);
        return Result<MediaFetchUrlView>.Success(new MediaFetchUrlView(mediaId, fetch.Address.AbsoluteUri, fetch.ExpiresAt));
    }

    public Task<Result<bool>> WorkspaceOwnsMediaAsync(
        Guid workspaceId,
        Guid mediaId,
        CancellationToken ct = default,
        Guid? preferredProjectId = null) =>
        CheckWorkspaceOwnsMediaAsync(repo, workspaceId, mediaId, preferredProjectId, ct);

    internal static async Task<Result<bool>> CheckWorkspaceOwnsMediaAsync(
        IVideoRepositoryClient repo,
        Guid workspaceId,
        Guid mediaId,
        Guid? preferredProjectId = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty || mediaId == Guid.Empty)
            return Result<bool>.Success(false);

        if (preferredProjectId is { } targetProjectId && targetProjectId != Guid.Empty)
        {
            var preferredHit = await ProjectOwnsStoryboardOrShortMediaAsync(repo, workspaceId, targetProjectId, mediaId, ct)
                .ConfigureAwait(false);
            if (!preferredHit.IsSuccess || preferredHit.Value)
                return preferredHit;
        }

        var projects = await repo.ListProjectsAsync(workspaceId, status: null, ct).ConfigureAwait(false);
        if (!projects.IsSuccess)
        {
            return Result<bool>.Failure(
                projects.Error ?? "Video projects could not be loaded.",
                projects.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (projects.Value!.Any(p => p.WorkspaceId == workspaceId && (p.LongFormMediaId == mediaId || p.ThumbnailMediaId == mediaId)))
            return Result<bool>.Success(true);

        var jobs = await repo.ListRenderJobsAsync(workspaceId, projectId: null, ct).ConfigureAwait(false);
        if (!jobs.IsSuccess)
        {
            return Result<bool>.Failure(
                jobs.Error ?? "Render jobs could not be loaded.",
                jobs.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (jobs.Value!.Any(j => j.WorkspaceId == workspaceId && (j.OutputMediaId == mediaId || j.ThumbnailMediaId == mediaId)))
            return Result<bool>.Success(true);

        var brand = await repo.GetBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (brand.IsSuccess)
        {
            if (BrandOwnsMedia(brand.Value!, workspaceId, mediaId))
                return Result<bool>.Success(true);
        }
        else if (brand.ErrorCode != VideoFailureCodes.NotFound)
        {
            return Result<bool>.Failure(
                brand.Error ?? "Tenant brand could not be loaded.",
                brand.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        foreach (var project in projects.Value!)
        {
            if (project.WorkspaceId != workspaceId) continue;
            if (preferredProjectId is { } checkedId && project.Id == checkedId) continue;

            var projectHit = await ProjectOwnsStoryboardOrShortMediaAsync(repo, workspaceId, project.Id, mediaId, ct)
                .ConfigureAwait(false);
            if (!projectHit.IsSuccess || projectHit.Value)
                return projectHit;
        }

        return Result<bool>.Success(false);
    }

    private static async Task<Result<bool>> ProjectOwnsStoryboardOrShortMediaAsync(
        IVideoRepositoryClient repo,
        Guid workspaceId,
        Guid projectId,
        Guid mediaId,
        CancellationToken ct)
    {
        var board = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (board.IsSuccess)
        {
            if (board.Value!.WorkspaceId == workspaceId && StoryboardOwnsMedia(board.Value, mediaId))
                return Result<bool>.Success(true);
        }
        else if (board.ErrorCode != VideoFailureCodes.NotFound)
        {
            return Result<bool>.Failure(
                board.Error ?? "Storyboard could not be loaded.",
                board.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var shorts = await repo.ListShortsAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (shorts.IsSuccess)
        {
            if (shorts.Value!.Any(s => s.WorkspaceId == workspaceId && (s.OutputMediaId == mediaId || s.ThumbnailMediaId == mediaId)))
                return Result<bool>.Success(true);
        }
        else if (shorts.ErrorCode != VideoFailureCodes.NotFound)
        {
            return Result<bool>.Failure(
                shorts.Error ?? "Video Shorts could not be loaded.",
                shorts.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        return Result<bool>.Success(false);
    }

    internal static bool BrandOwnsMedia(TenantBrandDto brand, Guid workspaceId, Guid mediaId)
    {
        if (brand.WorkspaceId != workspaceId) return false;
        if (brand.LogoMediaId == mediaId || brand.FaviconMediaId == mediaId || brand.WatermarkMediaId == mediaId)
            return true;

        if (brand.BrandAssets is { Count: > 0 } assets)
        {
            foreach (var raw in assets.Values)
            {
                if (!string.IsNullOrWhiteSpace(raw) && Guid.TryParse(raw.Trim(), out var parsed) && parsed == mediaId)
                    return true;
            }
        }

        return false;
    }

    private static bool StoryboardOwnsMedia(VideoStoryboardDto storyboard, Guid mediaId)
    {
        if (storyboard.Scenes is null) return false;
        foreach (var scene in storyboard.Scenes)
        {
            if (scene is null) continue;
            if (scene.GeneratedVisualMediaId == mediaId)
                return true;
            if (scene.Layers is not null && scene.Layers.Any(l => l is not null && l.MediaId == mediaId))
                return true;
        }

        return false;
    }

    public async Task<Result<MediaFetchUrlView>> GetWorkerMediaFetchUrlAsync(
        Guid jobId,
        Guid mediaId,
        string? workerId,
        Guid workspaceId,
        CancellationToken ct = default)
    {
        if (jobId == Guid.Empty)
            return Result<MediaFetchUrlView>.Failure("A job id is required.", VideoFailureCodes.InvalidRequest);
        if (mediaId == Guid.Empty)
            return Result<MediaFetchUrlView>.Failure("A media id is required.", VideoFailureCodes.InvalidRequest);
        if (workspaceId == Guid.Empty)
            return Result<MediaFetchUrlView>.Failure("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(workerId))
            return Result<MediaFetchUrlView>.Failure("workerId is required.", VideoFailureCodes.InvalidRequest);

        var trimmedWorkerId = workerId.Trim();
        var jobResult = await repo.GetRenderJobAsync(workspaceId, jobId, ct).ConfigureAwait(false);
        if (!jobResult.IsSuccess)
        {
            return Result<MediaFetchUrlView>.Failure(
                jobResult.Error ?? "Render job not found.",
                jobResult.ErrorCode ?? VideoFailureCodes.NotFound);
        }

        var job = jobResult.Value!;
        if (job.WorkspaceId != workspaceId)
            return Result<MediaFetchUrlView>.Failure("Render job not found.", VideoFailureCodes.NotFound);

        if (RenderJobStatuses.IsTerminal(job.Status) || !RenderJobStatuses.IsActive(job.Status))
        {
            return Result<MediaFetchUrlView>.Failure(
                $"Render job {jobId} is in status '{job.Status}' and does not hold an active worker lease.",
                VideoFailureCodes.LockLost);
        }

        if (!string.Equals(job.WorkerId, trimmedWorkerId, StringComparison.Ordinal))
        {
            return Result<MediaFetchUrlView>.Failure(
                $"Worker '{trimmedWorkerId}' does not hold the active lease for render job {jobId}.",
                VideoFailureCodes.LockLost);
        }

        if (job.LeaseExpiresAt is null || job.LeaseExpiresAt <= _clock.GetUtcNow())
        {
            return Result<MediaFetchUrlView>.Failure(
                $"Lease for render job {jobId} has expired; extend the lease before fetching media.",
                VideoFailureCodes.LockLost);
        }

        if (uploadTokenSigner is null || mediaSettings is not { Configured: true, BaseUrl: not null, SigningKey: not null })
            return Result<MediaFetchUrlView>.Failure(RepurposingMediaSettings.Unconfigured, VideoFailureCodes.NotConfigured);

        var owned = await WorkspaceOwnsMediaAsync(workspaceId, mediaId, ct, preferredProjectId: job.VideoProjectId)
            .ConfigureAwait(false);
        if (!owned.IsSuccess)
        {
            return Result<MediaFetchUrlView>.Failure(
                owned.Error ?? "Video media ownership could not be verified.",
                owned.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (!owned.Value)
            return Result<MediaFetchUrlView>.Failure("Video media not found.", VideoFailureCodes.NotFound);

        var fetch = uploadTokenSigner.CreateFetchAddress(workspaceId, mediaId);
        return Result<MediaFetchUrlView>.Success(new MediaFetchUrlView(mediaId, fetch.Address.AbsoluteUri, fetch.ExpiresAt));
    }

    // ----- Render Worker Protocol -----

    public async Task<Result<ClaimNextRenderJobResponse>> ClaimNextAsync(
        string? workerId,
        int? leaseSeconds = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(workerId))
            return Result<ClaimNextRenderJobResponse>.Failure("workerId is required.", VideoFailureCodes.InvalidRequest);

        var leaseResult = NormalizeLeaseSeconds(leaseSeconds);
        if (!leaseResult.IsSuccess)
            return Result<ClaimNextRenderJobResponse>.Failure(leaseResult.Error!, leaseResult.ErrorCode!);

        var claimedResult = await repo.ClaimNextRenderJobAsync(
            new ClaimNextRenderJobCommand(workerId.Trim(), leaseResult.Value),
            ct).ConfigureAwait(false);

        if (!claimedResult.IsSuccess)
        {
            return Result<ClaimNextRenderJobResponse>.Failure(
                claimedResult.Error ?? "Could not claim next render job.",
                claimedResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (claimedResult.Value is { } job && liveEvents is not null)
        {
            await PublishJobClaimedAsync(job, ct).ConfigureAwait(false);
        }

        return Result<ClaimNextRenderJobResponse>.Success(new ClaimNextRenderJobResponse(claimedResult.Value));
    }

    public async Task<Result<RenderJobDto>> ClaimJobAsync(
        Guid jobId,
        string? workerId,
        int? leaseSeconds = null,
        CancellationToken ct = default)
    {
        if (jobId == Guid.Empty)
            return Fail("A job id is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(workerId))
            return Fail("workerId is required.", VideoFailureCodes.InvalidRequest);

        var leaseResult = NormalizeLeaseSeconds(leaseSeconds);
        if (!leaseResult.IsSuccess)
            return Fail(leaseResult.Error!, leaseResult.ErrorCode!);

        var claimedResult = await repo.ClaimRenderJobAsync(
            jobId,
            new ClaimRenderJobCommand(workerId.Trim(), leaseResult.Value),
            ct).ConfigureAwait(false);

        if (!claimedResult.IsSuccess)
            return Fail(claimedResult.Error ?? "Render job could not be claimed.", claimedResult.ErrorCode ?? VideoFailureCodes.Conflict);

        if (liveEvents is not null)
            await PublishJobClaimedAsync(claimedResult.Value!, ct).ConfigureAwait(false);

        return Result<RenderJobDto>.Success(claimedResult.Value!);
    }

    public async Task<Result<RenderJobDto>> HeartbeatAsync(
        Guid jobId,
        string? workerId,
        int? progressPct = null,
        string? phase = null,
        int? extendSeconds = VideoBrandRules.DefaultLeaseSeconds,
        CancellationToken ct = default)
    {
        if (jobId == Guid.Empty)
            return Fail("A job id is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(workerId))
            return Fail("workerId is required.", VideoFailureCodes.InvalidRequest);
        if (progressPct is < 0 or > 100)
            return Fail("progressPct must be between 0 and 100.", VideoFailureCodes.InvalidRequest);

        string? normalizedPhase = null;
        if (phase is not null)
        {
            normalizedPhase = phase.Trim();
            if (!RenderJobStatuses.IsActive(normalizedPhase))
            {
                return Fail(
                    $"Heartbeat phase must be one of: {string.Join(", ", RenderJobStatuses.Active)}.",
                    VideoFailureCodes.InvalidRequest);
            }
        }

        var leaseResult = NormalizeLeaseSeconds(extendSeconds);
        if (!leaseResult.IsSuccess)
            return Fail(leaseResult.Error!, leaseResult.ErrorCode!);

        var updated = await repo.ExtendRenderJobLeaseAsync(
            jobId,
            new ExtendRenderJobLeaseCommand(workerId.Trim(), leaseResult.Value, normalizedPhase, progressPct),
            ct).ConfigureAwait(false);

        if (!updated.IsSuccess)
            return Fail(updated.Error ?? "Heartbeat rejected.", updated.ErrorCode ?? VideoFailureCodes.LockLost);

        var job = updated.Value!;
        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                job.WorkspaceId,
                "JobProgress",
                projectId: job.VideoProjectId,
                shortId: job.VideoShortId,
                jobId: job.Id,
                status: job.Status,
                progressPct: job.ProgressPct,
                jobType: job.JobType,
                ct: ct).ConfigureAwait(false);
        }

        return Result<RenderJobDto>.Success(job);
    }

    public async Task<Result<WorkerUploadTokenView>> MintUploadTokenAsync(
        Guid jobId,
        string? workerId,
        string? contentType,
        string? filename,
        long? maxBytes = null,
        CancellationToken ct = default)
    {
        if (jobId == Guid.Empty)
            return Result<WorkerUploadTokenView>.Failure("A job id is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(workerId))
            return Result<WorkerUploadTokenView>.Failure("workerId is required.", VideoFailureCodes.InvalidRequest);

        var normalizedContentType = contentType?.Trim().ToLowerInvariant();
        if (MediaUploadToken.KindOf(normalizedContentType) is not { } kind)
        {
            return Result<WorkerUploadTokenView>.Failure(
                $"contentType must be one of: {string.Join(", ", MediaUploadToken.ContentTypes.Order(StringComparer.Ordinal))}.",
                VideoFailureCodes.InvalidRequest);
        }

        var cleanName = SanitizeFilename(filename);
        if (cleanName is null)
        {
            return Result<WorkerUploadTokenView>.Failure(
                $"filename must be 1 to {MediaUploadToken.MaxNameCharacters} characters with no control characters.",
                VideoFailureCodes.InvalidRequest);
        }

        var kindMax = MediaUploadToken.MaxBytesFor(kind);
        if (maxBytes is <= 0)
            return Result<WorkerUploadTokenView>.Failure("maxBytes must be greater than zero.", VideoFailureCodes.InvalidRequest);
        var effectiveMaxBytes = maxBytes ?? kindMax;
        if (effectiveMaxBytes > kindMax)
        {
            return Result<WorkerUploadTokenView>.Failure(
                $"maxBytes for {kind} cannot exceed {kindMax} bytes.",
                VideoFailureCodes.InvalidRequest);
        }

        var trimmedWorkerId = workerId.Trim();
        var jobResult = await repo.GetWorkerRenderJobAsync(jobId, ct).ConfigureAwait(false);
        if (!jobResult.IsSuccess)
        {
            return Result<WorkerUploadTokenView>.Failure(
                jobResult.Error ?? "Render job not found.",
                jobResult.ErrorCode ?? VideoFailureCodes.NotFound);
        }

        var job = jobResult.Value!;
        if (RenderJobStatuses.IsTerminal(job.Status) || !RenderJobStatuses.IsActive(job.Status))
        {
            return Result<WorkerUploadTokenView>.Failure(
                $"Render job {jobId} is in status '{job.Status}' and cannot mint upload tokens.",
                VideoFailureCodes.Conflict);
        }

        if (!string.Equals(job.WorkerId, trimmedWorkerId, StringComparison.Ordinal))
        {
            return Result<WorkerUploadTokenView>.Failure(
                $"Worker '{trimmedWorkerId}' does not hold the lease for render job {jobId}.",
                VideoFailureCodes.Forbidden);
        }

        var now = _clock.GetUtcNow();
        if (job.LeaseExpiresAt is null || job.LeaseExpiresAt <= now)
        {
            return Result<WorkerUploadTokenView>.Failure(
                $"Lease for render job {jobId} has expired; extend the lease or reclaim before requesting an upload token.",
                VideoFailureCodes.LockLost);
        }

        if (uploadTokenSigner is null || mediaSettings is not { Configured: true, BaseUrl: not null, SigningKey: not null })
            return Result<WorkerUploadTokenView>.Failure(RepurposingMediaSettings.Unconfigured, VideoFailureCodes.NotConfigured);

        var quotaBytes = StoreLimits.DefaultStorageQuotaBytes;
        if (workspaces is not null)
        {
            var wsResult = await workspaces.GetAsync(job.WorkspaceId, ct).ConfigureAwait(false);
            if (!wsResult.IsSuccess)
            {
                return Result<WorkerUploadTokenView>.Failure(
                    wsResult.Error ?? "Workspace could not be resolved for media upload quota.",
                    wsResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }

            if (wsResult.Value!.StorageQuotaBytes > 0)
                quotaBytes = wsResult.Value.StorageQuotaBytes;
        }

        var mediaId = Guid.NewGuid();
        var signed = uploadTokenSigner.Create(job.WorkspaceId, mediaId, normalizedContentType!, effectiveMaxBytes, quotaBytes, cleanName);
        var uploadUrl = new Uri(mediaSettings.BaseUrl, VpsMediaClient.UploadRoute).AbsoluteUri;
        return Result<WorkerUploadTokenView>.Success(new WorkerUploadTokenView(
            mediaId,
            uploadUrl,
            signed.Token,
            signed.ExpiresAt,
            effectiveMaxBytes));
    }

    public async Task<Result<RenderJobDto>> CompleteJobAsync(
        Guid jobId,
        CompleteRenderJobCommand? command,
        CancellationToken ct = default)
    {
        if (jobId == Guid.Empty)
            return Fail("A job id is required.", VideoFailureCodes.InvalidRequest);
        if (command is null || string.IsNullOrWhiteSpace(command.WorkerId))
            return Fail("workerId is required.", VideoFailureCodes.InvalidRequest);
        if (command.DurationMs is < 0)
            return Fail("durationMs cannot be negative.", VideoFailureCodes.InvalidRequest);
        if (command.OutputMediaId == Guid.Empty)
            return Fail("outputMediaId cannot be an empty guid.", VideoFailureCodes.InvalidRequest);
        if (command.ThumbnailMediaId == Guid.Empty)
            return Fail("thumbnailMediaId cannot be an empty guid.", VideoFailureCodes.InvalidRequest);

        if (command.OutputMediaId is null)
        {
            var jobResult = await repo.GetWorkerRenderJobAsync(jobId, ct).ConfigureAwait(false);
            if (!jobResult.IsSuccess)
                return Fail(jobResult.Error ?? "Render job not found.", jobResult.ErrorCode ?? VideoFailureCodes.NotFound);

            if (!string.Equals(jobResult.Value!.JobType, RenderJobTypes.PreviewFrame, StringComparison.Ordinal))
            {
                return Fail(
                    $"outputMediaId is required for '{jobResult.Value.JobType}' render jobs.",
                    VideoFailureCodes.InvalidRequest);
            }
        }

        var normalized = command with
        {
            WorkerId = command.WorkerId.Trim(),
            LocalProjectPath = string.IsNullOrWhiteSpace(command.LocalProjectPath) ? null : command.LocalProjectPath.Trim(),
        };

        var completed = await repo.CompleteRenderJobAsync(jobId, normalized, ct).ConfigureAwait(false);
        if (!completed.IsSuccess)
            return Fail(completed.Error ?? "Render job completion was refused.", completed.ErrorCode ?? VideoFailureCodes.LockLost);

        var job = completed.Value!;
        await TryEnqueueBillingOutboxAsync(job, normalized.DurationMs, ct).ConfigureAwait(false);

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                job.WorkspaceId,
                "JobCompleted",
                projectId: job.VideoProjectId,
                shortId: job.VideoShortId,
                jobId: job.Id,
                status: job.Status,
                progressPct: job.ProgressPct,
                outputMediaId: job.OutputMediaId,
                localProjectPath: job.LocalProjectPath,
                jobType: job.JobType,
                ct: ct).ConfigureAwait(false);
        }

        return Result<RenderJobDto>.Success(job);
    }

    public async Task<Result<RenderJobDto>> FailJobAsync(
        Guid jobId,
        FailRenderJobCommand? command,
        CancellationToken ct = default)
    {
        if (jobId == Guid.Empty)
            return Fail("A job id is required.", VideoFailureCodes.InvalidRequest);
        if (command is null || string.IsNullOrWhiteSpace(command.WorkerId))
            return Fail("workerId is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(command.ErrorMessage))
            return Fail("errorMessage is required.", VideoFailureCodes.InvalidRequest);

        var failed = await repo.FailRenderJobAsync(
            jobId,
            new FailRenderJobCommand(command.WorkerId.Trim(), command.ErrorMessage.Trim()),
            ct).ConfigureAwait(false);

        if (!failed.IsSuccess)
            return Fail(failed.Error ?? "Render job failure report was refused.", failed.ErrorCode ?? VideoFailureCodes.LockLost);

        var job = failed.Value!;
        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                job.WorkspaceId,
                "JobFailed",
                projectId: job.VideoProjectId,
                shortId: job.VideoShortId,
                jobId: job.Id,
                status: job.Status,
                progressPct: job.ProgressPct,
                errorMessage: job.ErrorMessage,
                jobType: job.JobType,
                ct: ct).ConfigureAwait(false);
        }

        return Result<RenderJobDto>.Success(job);
    }

    // ----- Internal Helpers -----

    private async Task<Result<VideoStoryboardDto>> LoadAndValidateStoryboardAsync(
        Guid workspaceId,
        Guid projectId,
        CancellationToken ct)
    {
        var storyboardResult = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!storyboardResult.IsSuccess)
        {
            return storyboardResult.ErrorCode == VideoFailureCodes.NotFound
                ? Result<VideoStoryboardDto>.Failure(
                    "Save or generate a storyboard before queueing a render.",
                    VideoFailureCodes.InvalidRequest)
                : Result<VideoStoryboardDto>.Failure(
                    storyboardResult.Error ?? "Storyboard could not be loaded.",
                    storyboardResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var storyboard = storyboardResult.Value!;
        var guardrailResult = await _validator.ValidateForWorkspaceAsync(workspaceId, storyboard, ct).ConfigureAwait(false);
        if (!guardrailResult.IsSuccess)
        {
            return Result<VideoStoryboardDto>.Failure(
                guardrailResult.Error ?? "Brand guardrail validation failed closed.",
                guardrailResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var report = guardrailResult.Value!;
        if (!report.Passed || report.ErrorCount > 0)
        {
            var summary = string.Join("; ", report.Issues
                .Where(i => !string.Equals(i.Severity, "warning", StringComparison.OrdinalIgnoreCase))
                .Take(3)
                .Select(i => $"[{i.Field}] {i.Message}"));
            return Result<VideoStoryboardDto>.Failure(
                $"Storyboard failed brand copy guardrails ({report.ErrorCount} blocker error(s)): {summary}",
                VideoFailureCodes.InvalidRequest);
        }

        return Result<VideoStoryboardDto>.Success(storyboard);
    }

    private async Task<Result<TenantBrandDto>> LoadTenantBrandAsync(Guid workspaceId, CancellationToken ct)
    {
        var brandRes = await repo.GetBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (brandRes.IsSuccess)
            return brandRes;

        if (brandRes.ErrorCode == VideoFailureCodes.NotFound)
        {
            return Result<TenantBrandDto>.Success(new TenantBrandDto(
                WorkspaceId: workspaceId,
                Slug: "default",
                CustomDomain: null,
                AppName: string.Empty,
                LogoMediaId: null,
                FaviconMediaId: null,
                WatermarkMediaId: null,
                ThemeTokens: new ThemeTokensDto(),
                DefaultVoiceId: VideoBrandRules.DefaultVoiceId,
                DefaultFps: VideoBrandRules.DefaultFps,
                DefaultResolution: VideoBrandRules.DefaultResolution,
                BrandAssets: new Dictionary<string, string>(),
                UpdatedAt: _clock.GetUtcNow()));
        }

        return Result<TenantBrandDto>.Failure(
            brandRes.Error ?? "Tenant brand could not be loaded.",
            brandRes.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
    }

    private async Task<Result<RenderJobDto>> EnqueueCompiledJobAsync(
        Guid workspaceId,
        EnqueueRenderJobCommand command,
        CancellationToken ct)
    {
        var usageResult = await repo.GetRenderQuotaUsageAsync(workspaceId, ct).ConfigureAwait(false);
        if (usageResult.IsSuccess)
        {
            if (VideoQuotaRules.CheckQuotaExceeded(usageResult.Value!) is { } quotaMessage)
                return Fail(quotaMessage, VideoFailureCodes.RateLimited);
        }
        else if (usageResult.ErrorCode != VideoFailureCodes.NotConfigured)
        {
            return Fail(
                usageResult.Error ?? "Render quota could not be checked.",
                usageResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var enqueued = await repo.EnqueueRenderJobAsync(workspaceId, command, ct).ConfigureAwait(false);
        if (!enqueued.IsSuccess)
            return Fail(enqueued.Error ?? "Render job could not be queued.", enqueued.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

        var job = enqueued.Value!;
        if (liveEvents is not null)
        {
            await liveEvents.PublishRenderJobQueuedAsync(
                job.Id,
                job.WorkspaceId,
                job.VideoProjectId,
                job.JobType,
                ct).ConfigureAwait(false);

            await liveEvents.PublishWorkspaceEventAsync(
                job.WorkspaceId,
                "JobQueued",
                projectId: job.VideoProjectId,
                shortId: job.VideoShortId,
                jobId: job.Id,
                status: job.Status,
                progressPct: job.ProgressPct,
                jobType: job.JobType,
                ct: ct).ConfigureAwait(false);
        }
        else
        {
            logger?.LogDebug("Queued render job {JobId} without live event hub configured.", job.Id);
        }

        return Result<RenderJobDto>.Success(job);
    }

    private async Task TryEnqueueBillingOutboxAsync(RenderJobDto job, int? durationMs, CancellationToken ct)
    {
        try
        {
            if (workspaces is not null)
            {
                var wsResult = await workspaces.GetAsync(job.WorkspaceId, ct).ConfigureAwait(false);
                if (wsResult.IsSuccess && wsResult.Value!.Demo)
                    return;
            }

            var outboxCommand = VideoAccountingEventBuilder.BuildRenderCompleted(
                job,
                durationMs,
                job.CompletedAt ?? _clock.GetUtcNow());

            var enqueued = await repo.EnqueueBillingOutboxEventAsync(outboxCommand, ct).ConfigureAwait(false);
            if (enqueued.IsSuccess)
            {
                billingOutboxSignal?.Notify();
            }
            else if (enqueued.ErrorCode != VideoFailureCodes.NotConfigured)
            {
                logger?.LogWarning(
                    "Best-effort billing outbox enqueue failed for render job {JobId}: {Code} {Error}",
                    job.Id,
                    enqueued.ErrorCode,
                    enqueued.Error);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Render job is already committed; do not fail completion on post-commit outbox cancellation.
        }
        catch (Exception ex)
        {
            logger?.LogWarning(
                ex,
                "Best-effort billing outbox enqueue threw for render job {JobId}.",
                job.Id);
        }
    }

    private Task PublishJobClaimedAsync(RenderJobDto job, CancellationToken ct) =>
        liveEvents!.PublishWorkspaceEventAsync(
            job.WorkspaceId,
            "JobClaimed",
            projectId: job.VideoProjectId,
            shortId: job.VideoShortId,
            jobId: job.Id,
            status: job.Status,
            progressPct: job.ProgressPct,
            jobType: job.JobType,
            ct: ct);

    private static Result<IReadOnlyList<VideoSceneDto>> SelectShortScenes(VideoStoryboardDto storyboard, VideoShortDto shortDto)
    {
        if (storyboard.Scenes.Count == 0)
        {
            return Result<IReadOnlyList<VideoSceneDto>>.Failure(
                "Storyboard has no scenes to assemble into a Short.",
                VideoFailureCodes.InvalidRequest);
        }

        if (shortDto.SceneIds.Count > 0)
        {
            var byId = new Dictionary<string, VideoSceneDto>(StringComparer.Ordinal);
            foreach (var scene in storyboard.Scenes)
            {
                if (scene is null) continue;
                if (string.IsNullOrWhiteSpace(scene.SceneId))
                {
                    return Result<IReadOnlyList<VideoSceneDto>>.Failure(
                        "Storyboard contains a scene with a missing sceneId.",
                        VideoFailureCodes.InvalidRequest);
                }

                if (!byId.TryAdd(scene.SceneId, scene))
                {
                    return Result<IReadOnlyList<VideoSceneDto>>.Failure(
                        $"Storyboard contains duplicate sceneId '{scene.SceneId}'.",
                        VideoFailureCodes.InvalidRequest);
                }
            }

            var selected = new List<VideoSceneDto>(shortDto.SceneIds.Count);
            foreach (var sceneId in shortDto.SceneIds)
            {
                if (string.IsNullOrWhiteSpace(sceneId) || !byId.TryGetValue(sceneId, out var scene))
                {
                    return Result<IReadOnlyList<VideoSceneDto>>.Failure(
                        $"Short references unknown storyboard scene '{sceneId}'.",
                        VideoFailureCodes.InvalidRequest);
                }

                selected.Add(scene);
            }

            return Result<IReadOnlyList<VideoSceneDto>>.Success(selected);
        }

        var candidates = storyboard.Scenes.Where(s => s is not null && s.ShortCandidate).ToList();
        if (candidates.Count == 0)
        {
            return Result<IReadOnlyList<VideoSceneDto>>.Failure(
                "Short must specify sceneIds or reference at least one shortCandidate scene.",
                VideoFailureCodes.InvalidRequest);
        }

        return Result<IReadOnlyList<VideoSceneDto>>.Success(candidates);
    }

    private static Result<int> NormalizeScenePadMs(int? scenePadMs)
    {
        if (scenePadMs is < 0)
            return Result<int>.Failure("scenePadMs cannot be negative.", VideoFailureCodes.InvalidRequest);
        if (scenePadMs is > MaxScenePadMs)
            return Result<int>.Failure($"scenePadMs cannot exceed {MaxScenePadMs} milliseconds.", VideoFailureCodes.InvalidRequest);

        return Result<int>.Success(scenePadMs is > 0 ? scenePadMs.Value : VideoBrandRules.DefaultScenePadMs);
    }

    private static Result<int> NormalizeLeaseSeconds(int? leaseSeconds)
    {
        if (leaseSeconds is null)
            return Result<int>.Success(VideoBrandRules.DefaultLeaseSeconds);
        if (leaseSeconds <= 0)
            return Result<int>.Failure("leaseSeconds must be greater than zero.", VideoFailureCodes.InvalidRequest);

        return Result<int>.Success(Math.Clamp(leaseSeconds.Value, MinLeaseSeconds, MaxLeaseSeconds));
    }

    private static string ResolveVoiceId(string? storyboardVoiceId, string? brandVoiceId) =>
        !string.IsNullOrWhiteSpace(storyboardVoiceId)
            ? storyboardVoiceId.Trim()
            : !string.IsNullOrWhiteSpace(brandVoiceId)
                ? brandVoiceId.Trim()
                : VideoBrandRules.DefaultVoiceId;

    private static string ResolveCanvasColor(string? storyboardColor, string? brandColor) =>
        !string.IsNullOrWhiteSpace(storyboardColor)
            ? storyboardColor.Trim()
            : !string.IsNullOrWhiteSpace(brandColor)
                ? brandColor.Trim()
                : VideoBrandRules.DefaultCanvasColor;

    private static int ResolveFps(int storyboardFps, int brandFps) =>
        storyboardFps > 0 ? storyboardFps : (brandFps > 0 ? brandFps : VideoBrandRules.DefaultFps);

    private static string ResolveResolution(string aspectRatio, string? brandResolution) => aspectRatio switch
    {
        VideoAspectRatios.Vertical9x16 => "1080x1920",
        VideoAspectRatios.Square1x1 => "1080x1080",
        VideoAspectRatios.Portrait4x5 => "1080x1350",
        _ => !string.IsNullOrWhiteSpace(brandResolution) ? brandResolution.Trim() : VideoBrandRules.DefaultResolution,
    };

    private static IReadOnlyList<VideoSceneDto> CloneScenes(IReadOnlyList<VideoSceneDto> scenes) =>
        scenes
            .Where(scene => scene is not null)
            .Select(scene => scene with
            {
                Layers = scene.Layers?
                    .Where(layer => layer is not null)
                    .Select(layer => layer with { Props = layer.Props?.Clone() })
                    .ToArray(),
            })
            .ToArray();

    private static IReadOnlyDictionary<string, string> CloneBrandAssets(IReadOnlyDictionary<string, string>? assets) =>
        assets is null || assets.Count == 0
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(assets, StringComparer.Ordinal);

    private static string? SanitizeFilename(string? filename)
    {
        if (filename is null) return null;
        var name = filename.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..].Trim();
        return name.Length is > 0 and <= MediaUploadToken.MaxNameCharacters && !name.Any(char.IsControl)
            ? name
            : null;
    }

    private static Result<RenderJobDto> DemoRefusal() =>
        Fail("Demo workspaces are preview-only and cannot queue video renders.", VideoFailureCodes.DemoPreviewOnly);

    private static Result<RenderJobDto> Fail(string error, string code) =>
        Result<RenderJobDto>.Failure(error, code);
}
