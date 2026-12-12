using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Gcw;
using GeekApplication.Interfaces.Video;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Video;

/// <summary>
/// Generates grounded scene visuals and YouTube thumbnails through the sibling <see cref="HttpImageGeneratorClient"/>,
/// enforces <c>demo_preview_only</c>, <see cref="VideoGuardrailValidator"/>, and workspace media ownership on reference
/// images, stages assets via <see cref="DrawnMedia"/> (with rollback via <see cref="DrawnMedia.AbandonAsync"/> on
/// persistence failure), and publishes workspace SignalR events.
/// </summary>
public sealed class VideoVisualGenerator(
    IVideoRepositoryClient repo,
    HttpImageGeneratorClient? imageGenerator = null,
    RepurposingImageSettings? imageSettings = null,
    DrawnMedia? drawnMedia = null,
    VideoGuardrailValidator? guardrailValidator = null,
    VideoLiveEvents? liveEvents = null,
    TimeProvider? clock = null,
    ILogger<VideoVisualGenerator>? logger = null)
{
    public const string YouTubeThumbnailUseCase = "youtube-thumbnail";
    public const int MaxReferenceImageBytes = 3 * 1024 * 1024;
    private const int MaxFileNameStemLength = 80;

    private static readonly string[] MascotAssetSlots = ["mascot_front", "mascot_left", "mascot_right"];

    private readonly VideoGuardrailValidator _guardrailValidator = guardrailValidator ?? new VideoGuardrailValidator();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<Result<GeneratedSceneVisualDto>> GenerateSceneVisualAsync(
        Guid workspaceId,
        Guid projectId,
        string sceneId,
        bool isDemo,
        GenerateSceneVisualCommand? command = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Result<GeneratedSceneVisualDto>.Failure("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Result<GeneratedSceneVisualDto>.Failure("A project id is required.", VideoFailureCodes.InvalidRequest);
        if (string.IsNullOrWhiteSpace(sceneId))
            return Result<GeneratedSceneVisualDto>.Failure("A scene id is required.", VideoFailureCodes.InvalidRequest);
        if (command?.ReferenceMediaId == Guid.Empty)
            return Result<GeneratedSceneVisualDto>.Failure("referenceMediaId cannot be an empty guid.", VideoFailureCodes.InvalidRequest);

        if (isDemo)
            return DemoRefusal<GeneratedSceneVisualDto>();

        var infra = ResolveGenerationSetup(command?.Provider);
        if (!infra.IsSuccess)
            return Result<GeneratedSceneVisualDto>.Failure(infra.Error!, infra.ErrorCode!);
        var provider = infra.Value!;

        var projectResult = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectResult.IsSuccess)
        {
            return Result<GeneratedSceneVisualDto>.Failure(
                projectResult.Error ?? "Video project not found.",
                projectResult.ErrorCode ?? VideoFailureCodes.NotFound);
        }

        var project = projectResult.Value!;
        if (string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            return DemoRefusal<GeneratedSceneVisualDto>();

        var storyboardResult = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!storyboardResult.IsSuccess)
        {
            return Result<GeneratedSceneVisualDto>.Failure(
                storyboardResult.Error ?? "Storyboard not found.",
                storyboardResult.ErrorCode ?? VideoFailureCodes.NotFound);
        }

        var storyboard = storyboardResult.Value!;
        var trimmedSceneId = sceneId.Trim();
        var sceneIndex = FindSceneIndex(storyboard.Scenes, trimmedSceneId);
        if (sceneIndex < 0)
        {
            return Result<GeneratedSceneVisualDto>.Failure(
                $"Storyboard scene '{trimmedSceneId}' was not found.",
                VideoFailureCodes.NotFound);
        }

        var scene = storyboard.Scenes[sceneIndex];

        var brandResult = await LoadOptionalBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (!brandResult.IsSuccess)
            return Result<GeneratedSceneVisualDto>.Failure(brandResult.Error!, brandResult.ErrorCode!);
        var brand = brandResult.Value;

        var copyCheck = await ValidateUserFieldsAsync(
            workspaceId,
            command?.Prompt,
            command?.OverlayTitle,
            command?.OverlaySubtitle,
            ct).ConfigureAwait(false);
        if (!copyCheck.IsSuccess)
            return Result<GeneratedSceneVisualDto>.Failure(copyCheck.Error!, copyCheck.ErrorCode!);

        var useMascot = command?.UseMascotReference ?? true;
        var referenceResult = await ResolveReferenceImageBase64Async(
            workspaceId,
            projectId,
            brand,
            useMascot,
            command?.ReferenceMediaId,
            ct).ConfigureAwait(false);
        if (!referenceResult.IsSuccess)
            return Result<GeneratedSceneVisualDto>.Failure(referenceResult.Error!, referenceResult.ErrorCode!);

        var overlayTitle = NormalizeOptional(command?.OverlayTitle) ?? NormalizeOptional(scene.TitleOverlay);
        var overlaySubtitle = NormalizeOptional(command?.OverlaySubtitle);
        var prompt = BuildScenePrompt(project, scene, command?.Prompt, overlayTitle, referenceResult.Value is not null);
        var (width, height) = DimensionsForAspectRatio(storyboard.AspectRatio);

        var generated = await GenerateAndDecodeImageAsync(
            what: "Scene visual",
            prompt: prompt,
            useCase: null,
            provider: provider,
            overlayTitle: overlayTitle,
            overlaySubtitle: overlaySubtitle,
            width: width,
            height: height,
            referenceImageBase64: referenceResult.Value,
            ct: ct).ConfigureAwait(false);
        if (!generated.IsSuccess)
            return Result<GeneratedSceneVisualDto>.Failure(generated.Error!, generated.ErrorCode!);

        var (bytes, contentType, extension, actualProvider) = generated.Value;
        var safeFilename = $"{SafeFileStem(scene.ChapterTitle, scene.SceneId)}-visual{extension}";

        var staged = await drawnMedia!.StageAsync(
            workspaceId,
            runId: null,
            MediaFileKinds.Image,
            contentType,
            safeFilename,
            bytes,
            "Scene visual",
            ct).ConfigureAwait(false);
        if (!staged.IsSuccess)
        {
            return Result<GeneratedSceneVisualDto>.Failure(
                staged.Error ?? "Scene visual could not be staged.",
                MapMediaFailureCode(staged.ErrorCode));
        }

        var mediaId = staged.Value;
        var updatedScenes = storyboard.Scenes.ToArray();
        updatedScenes[sceneIndex] = scene with { GeneratedVisualMediaId = mediaId };

        var upsert = new UpsertVideoStoryboardCommand(
            ExpectedVersion: storyboard.Version,
            Title: storyboard.Title,
            Description: storyboard.Description,
            Tags: storyboard.Tags,
            VoiceId: storyboard.VoiceId,
            CanvasColor: storyboard.CanvasColor,
            AspectRatio: storyboard.AspectRatio,
            Fps: storyboard.Fps,
            Scenes: updatedScenes,
            GuardrailReport: storyboard.GuardrailReport);

        Result<VideoStoryboardDto> saved;
        try
        {
            saved = await repo.UpsertStoryboardAsync(workspaceId, projectId, upsert, ct).ConfigureAwait(false);
        }
        catch
        {
            await drawnMedia.AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (!saved.IsSuccess)
        {
            await drawnMedia.AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
            return Result<GeneratedSceneVisualDto>.Failure(
                saved.Error ?? "Storyboard could not be updated with the generated visual.",
                saved.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspaceId,
                "StoryboardUpdated",
                projectId: projectId,
                outputMediaId: mediaId,
                ct: ct).ConfigureAwait(false);
        }

        return Result<GeneratedSceneVisualDto>.Success(new GeneratedSceneVisualDto(
            ProjectId: projectId,
            SceneId: scene.SceneId,
            MediaId: mediaId,
            ContentType: contentType,
            Provider: actualProvider,
            StoryboardVersion: saved.Value!.Version,
            UpdatedAt: saved.Value.UpdatedAt));
    }

    public async Task<Result<GeneratedThumbnailDto>> GenerateThumbnailAsync(
        Guid workspaceId,
        Guid projectId,
        bool isDemo,
        GenerateThumbnailCommand? command = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Result<GeneratedThumbnailDto>.Failure("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Result<GeneratedThumbnailDto>.Failure("A project id is required.", VideoFailureCodes.InvalidRequest);
        if (command?.ReferenceMediaId == Guid.Empty)
            return Result<GeneratedThumbnailDto>.Failure("referenceMediaId cannot be an empty guid.", VideoFailureCodes.InvalidRequest);

        if (isDemo)
            return DemoRefusal<GeneratedThumbnailDto>();

        var infra = ResolveGenerationSetup(command?.Provider);
        if (!infra.IsSuccess)
            return Result<GeneratedThumbnailDto>.Failure(infra.Error!, infra.ErrorCode!);
        var provider = infra.Value!;

        var projectResult = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectResult.IsSuccess)
        {
            return Result<GeneratedThumbnailDto>.Failure(
                projectResult.Error ?? "Video project not found.",
                projectResult.ErrorCode ?? VideoFailureCodes.NotFound);
        }

        var project = projectResult.Value!;
        if (string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            return DemoRefusal<GeneratedThumbnailDto>();

        var storyboardResult = await LoadOptionalStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!storyboardResult.IsSuccess)
            return Result<GeneratedThumbnailDto>.Failure(storyboardResult.Error!, storyboardResult.ErrorCode!);
        var storyboard = storyboardResult.Value;

        var brandResult = await LoadOptionalBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (!brandResult.IsSuccess)
            return Result<GeneratedThumbnailDto>.Failure(brandResult.Error!, brandResult.ErrorCode!);
        var brand = brandResult.Value;

        var copyCheck = await ValidateUserFieldsAsync(
            workspaceId,
            command?.Prompt,
            command?.OverlayTitle,
            command?.OverlaySubtitle,
            ct).ConfigureAwait(false);
        if (!copyCheck.IsSuccess)
            return Result<GeneratedThumbnailDto>.Failure(copyCheck.Error!, copyCheck.ErrorCode!);

        var useMascot = command?.UseMascotReference ?? true;
        var referenceResult = await ResolveReferenceImageBase64Async(
            workspaceId,
            projectId,
            brand,
            useMascot,
            command?.ReferenceMediaId,
            ct).ConfigureAwait(false);
        if (!referenceResult.IsSuccess)
            return Result<GeneratedThumbnailDto>.Failure(referenceResult.Error!, referenceResult.ErrorCode!);

        var overlayTitle = NormalizeOptional(command?.OverlayTitle)
            ?? NormalizeOptional(storyboard?.Title)
            ?? NormalizeOptional(project.SourceTitle);
        var overlaySubtitle = NormalizeOptional(command?.OverlaySubtitle);
        var prompt = BuildThumbnailPrompt(project, storyboard, command?.Prompt, overlayTitle, referenceResult.Value is not null);

        var generated = await GenerateAndDecodeImageAsync(
            what: "Video thumbnail",
            prompt: prompt,
            useCase: YouTubeThumbnailUseCase,
            provider: provider,
            overlayTitle: overlayTitle,
            overlaySubtitle: overlaySubtitle,
            width: null,
            height: null,
            referenceImageBase64: referenceResult.Value,
            ct: ct).ConfigureAwait(false);
        if (!generated.IsSuccess)
            return Result<GeneratedThumbnailDto>.Failure(generated.Error!, generated.ErrorCode!);

        var (bytes, contentType, extension, actualProvider) = generated.Value;
        var safeFilename = $"{SafeFileStem(overlayTitle ?? project.SourceTitle, "thumbnail")}-thumbnail{extension}";

        var staged = await drawnMedia!.StageAsync(
            workspaceId,
            runId: null,
            MediaFileKinds.Image,
            contentType,
            safeFilename,
            bytes,
            "Video thumbnail",
            ct).ConfigureAwait(false);
        if (!staged.IsSuccess)
        {
            return Result<GeneratedThumbnailDto>.Failure(
                staged.Error ?? "Video thumbnail could not be staged.",
                MapMediaFailureCode(staged.ErrorCode));
        }

        var mediaId = staged.Value;
        var update = new UpdateVideoProjectCommand(
            ExpectedVersion: project.Version,
            ThumbnailMediaId: mediaId);

        Result<VideoProjectDto> updated;
        try
        {
            updated = await repo.UpdateProjectAsync(workspaceId, projectId, update, ct).ConfigureAwait(false);
        }
        catch
        {
            await drawnMedia.AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (!updated.IsSuccess)
        {
            await drawnMedia.AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
            return Result<GeneratedThumbnailDto>.Failure(
                updated.Error ?? "Video project could not be updated with the generated thumbnail.",
                updated.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        if (liveEvents is not null)
        {
            await liveEvents.PublishWorkspaceEventAsync(
                workspaceId,
                "ProjectUpdated",
                projectId: projectId,
                status: updated.Value!.Status,
                outputMediaId: mediaId,
                ct: ct).ConfigureAwait(false);
        }

        return Result<GeneratedThumbnailDto>.Success(new GeneratedThumbnailDto(
            ProjectId: projectId,
            ThumbnailMediaId: mediaId,
            ContentType: contentType,
            Provider: actualProvider,
            ProjectVersion: updated.Value!.Version,
            UpdatedAt: updated.Value.UpdatedAt));
    }

    private Result<string> ResolveGenerationSetup(string? requestedProvider)
    {
        if (imageGenerator is null)
        {
            return Result<string>.Failure(
                "Image generator client is not configured.",
                VideoFailureCodes.NotConfigured);
        }

        if (drawnMedia is null || !drawnMedia.IsConfigured)
        {
            return Result<string>.Failure(
                RepurposingMediaSettings.Unconfigured,
                VideoFailureCodes.NotConfigured);
        }

        if (!string.IsNullOrWhiteSpace(requestedProvider))
        {
            var candidate = requestedProvider.Trim();
            if (!RepurposingImageSettings.Providers.Contains(candidate, StringComparer.Ordinal))
            {
                return Result<string>.Failure(
                    $"provider must be one of: {string.Join(", ", RepurposingImageSettings.Providers)}.",
                    VideoFailureCodes.InvalidRequest);
            }

            return Result<string>.Success(candidate);
        }

        var defaultProvider = imageSettings?.Provider;
        if (string.IsNullOrWhiteSpace(defaultProvider))
        {
            return Result<string>.Failure(
                $"No image provider is configured for video visuals; set {RepurposingImageSettings.ProviderVariable} to one of: {string.Join(", ", RepurposingImageSettings.Providers)}.",
                VideoFailureCodes.NotConfigured);
        }

        return Result<string>.Success(defaultProvider.Trim());
    }

    private async Task<Result<TenantBrandDto?>> LoadOptionalBrandAsync(Guid workspaceId, CancellationToken ct)
    {
        var brandResult = await repo.GetBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (brandResult.IsSuccess)
            return Result<TenantBrandDto?>.Success(brandResult.Value);

        if (brandResult.ErrorCode == VideoFailureCodes.NotFound)
            return Result<TenantBrandDto?>.Success(null);

        return Result<TenantBrandDto?>.Failure(
            brandResult.Error ?? "Tenant brand could not be loaded.",
            brandResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
    }

    private async Task<Result<VideoStoryboardDto?>> LoadOptionalStoryboardAsync(
        Guid workspaceId,
        Guid projectId,
        CancellationToken ct)
    {
        var storyboardResult = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (storyboardResult.IsSuccess)
            return Result<VideoStoryboardDto?>.Success(storyboardResult.Value);

        if (storyboardResult.ErrorCode == VideoFailureCodes.NotFound)
            return Result<VideoStoryboardDto?>.Success(null);

        return Result<VideoStoryboardDto?>.Failure(
            storyboardResult.Error ?? "Storyboard could not be loaded.",
            storyboardResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
    }

    private async Task<Result<bool>> ValidateUserFieldsAsync(
        Guid workspaceId,
        string? prompt,
        string? overlayTitle,
        string? overlaySubtitle,
        CancellationToken ct)
    {
        var fields = new List<(string FieldPath, string Text)>(3);
        if (!string.IsNullOrWhiteSpace(prompt))
            fields.Add(("prompt", prompt));
        if (!string.IsNullOrWhiteSpace(overlayTitle))
            fields.Add(("overlayTitle", overlayTitle));
        if (!string.IsNullOrWhiteSpace(overlaySubtitle))
            fields.Add(("overlaySubtitle", overlaySubtitle));

        if (fields.Count == 0)
            return Result<bool>.Success(true);

        var reportResult = await _guardrailValidator.ValidateFieldsAsync(workspaceId, fields, ct).ConfigureAwait(false);
        if (!reportResult.IsSuccess)
        {
            return Result<bool>.Failure(
                reportResult.Error ?? "Brand guardrail validation failed closed.",
                reportResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var report = reportResult.Value!;
        if (!report.Passed || report.ErrorCount > 0)
        {
            var summary = string.Join("; ", report.Issues
                .Where(i => !string.Equals(i.Severity, "warning", StringComparison.OrdinalIgnoreCase))
                .Take(3)
                .Select(i => $"[{i.Field}] {i.Message}"));
            return Result<bool>.Failure(
                $"Visual request failed brand copy guardrails ({report.ErrorCount} blocker error(s)): {summary}",
                VideoFailureCodes.InvalidRequest);
        }

        return Result<bool>.Success(true);
    }

    private async Task<Result<string?>> ResolveReferenceImageBase64Async(
        Guid workspaceId,
        Guid preferredProjectId,
        TenantBrandDto? brand,
        bool useMascotReference,
        Guid? explicitReferenceMediaId,
        CancellationToken ct)
    {
        if (!useMascotReference)
            return Result<string?>.Success(null);

        if (explicitReferenceMediaId is { } referenceMediaId)
        {
            var owned = brand is not null && VideoRenderJobService.BrandOwnsMedia(brand, workspaceId, referenceMediaId);
            if (!owned)
            {
                var ownershipResult = await VideoRenderJobService.CheckWorkspaceOwnsMediaAsync(
                    repo,
                    workspaceId,
                    referenceMediaId,
                    preferredProjectId,
                    ct).ConfigureAwait(false);
                if (!ownershipResult.IsSuccess)
                {
                    return Result<string?>.Failure(
                        ownershipResult.Error ?? "Reference image ownership could not be verified.",
                        ownershipResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
                }

                owned = ownershipResult.Value;
            }

            if (!owned)
            {
                return Result<string?>.Failure(
                    "Reference image media not found.",
                    VideoFailureCodes.NotFound);
            }

            var read = await drawnMedia!.ReadAsync(workspaceId, referenceMediaId, MediaFileKinds.Image, ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                return Result<string?>.Failure(
                    read.Error ?? "Reference image could not be read.",
                    MapMediaFailureCode(read.ErrorCode));
            }

            var bytes = read.Value!;
            if (bytes.Length == 0)
            {
                return Result<string?>.Failure(
                    "Reference image is empty.",
                    VideoFailureCodes.InvalidRequest);
            }

            if (bytes.Length > MaxReferenceImageBytes)
            {
                return Result<string?>.Failure(
                    $"Reference image is {bytes.Length:N0} bytes; the maximum reference image size is {MaxReferenceImageBytes:N0} bytes (3 MB).",
                    VideoFailureCodes.InvalidRequest);
            }

            return Result<string?>.Success(Convert.ToBase64String(bytes));
        }

        if (brand?.BrandAssets is not { Count: > 0 } assets)
            return Result<string?>.Success(null);

        foreach (var slot in MascotAssetSlots)
        {
            if (!TryGetAssetGuid(assets, slot, out var mascotMediaId))
                continue;

            var read = await drawnMedia!.ReadAsync(workspaceId, mascotMediaId, MediaFileKinds.Image, ct).ConfigureAwait(false);
            if (!read.IsSuccess)
            {
                logger?.LogWarning(
                    "Configured mascot reference slot {Slot} ({MediaId}) for workspace {WorkspaceId} could not be read ({Code}): {Error}",
                    slot,
                    mascotMediaId,
                    workspaceId,
                    read.ErrorCode,
                    read.Error);
                continue;
            }

            var bytes = read.Value!;
            if (bytes.Length == 0 || bytes.Length > MaxReferenceImageBytes)
            {
                logger?.LogWarning(
                    "Configured mascot reference slot {Slot} ({MediaId}) for workspace {WorkspaceId} has invalid size {Bytes} bytes; skipping.",
                    slot,
                    mascotMediaId,
                    workspaceId,
                    bytes.Length);
                continue;
            }

            return Result<string?>.Success(Convert.ToBase64String(bytes));
        }

        return Result<string?>.Success(null);
    }

    private async Task<Result<(byte[] Bytes, string ContentType, string Extension, string Provider)>> GenerateAndDecodeImageAsync(
        string what,
        string prompt,
        string? useCase,
        string provider,
        string? overlayTitle,
        string? overlaySubtitle,
        int? width,
        int? height,
        string? referenceImageBase64,
        CancellationToken ct)
    {
        ImageGeneratorResponse response;
        try
        {
            response = await imageGenerator!.GenerateAsync(
                prompt: prompt,
                useCase: useCase,
                provider: provider,
                overlayTitle: overlayTitle,
                overlaySubtitle: overlaySubtitle,
                ct: ct,
                width: width,
                height: height,
                referenceImageBase64: referenceImageBase64).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or JsonException
            || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            logger?.LogWarning(ex, "{What} generation failed via provider {Provider} at {Timestamp}.", what, provider, _clock.GetUtcNow());
            return Result<(byte[], string, string, string)>.Failure(
                $"{what} could not be generated: {ex.Message}",
                VideoFailureCodes.StoreUnavailable);
        }

        var image = response.Images.FirstOrDefault(i => string.Equals(i.Provider, provider, StringComparison.OrdinalIgnoreCase))
            ?? response.Images.FirstOrDefault();
        if (image is null)
        {
            return Result<(byte[], string, string, string)>.Failure(
                $"{what} could not be generated because the image service returned no images.",
                VideoFailureCodes.StoreUnavailable);
        }

        var actualProvider = !string.IsNullOrWhiteSpace(image.Provider) ? image.Provider.Trim() : provider;

        if (image.Formats?.Webp is { BytesBase64.Length: > 0 } webp)
        {
            try
            {
                var webpBytes = Convert.FromBase64String(webp.BytesBase64);
                if (webpBytes.Length == 0)
                {
                    return Result<(byte[], string, string, string)>.Failure(
                        $"{what} could not be generated because the WebP payload was empty.",
                        VideoFailureCodes.StoreUnavailable);
                }

                return Result<(byte[], string, string, string)>.Success((webpBytes, "image/webp", ".webp", actualProvider));
            }
            catch (FormatException)
            {
                return Result<(byte[], string, string, string)>.Failure(
                    $"{what} could not be decoded because the WebP payload was not valid base64.",
                    VideoFailureCodes.StoreUnavailable);
            }
        }

        if (image.Formats?.Avif is { BytesBase64.Length: > 0 } avif)
        {
            try
            {
                var avifBytes = Convert.FromBase64String(avif.BytesBase64);
                if (avifBytes.Length == 0)
                {
                    return Result<(byte[], string, string, string)>.Failure(
                        $"{what} could not be generated because the AVIF payload was empty.",
                        VideoFailureCodes.StoreUnavailable);
                }

                using var magick = new MagickImage(avifBytes);
                var pngBytes = magick.ToByteArray(MagickFormat.Png);
                if (pngBytes.Length == 0)
                {
                    return Result<(byte[], string, string, string)>.Failure(
                        $"{what} could not be converted from AVIF to PNG.",
                        VideoFailureCodes.StoreUnavailable);
                }

                return Result<(byte[], string, string, string)>.Success((pngBytes, "image/png", ".png", actualProvider));
            }
            catch (Exception ex) when (ex is FormatException or MagickException)
            {
                return Result<(byte[], string, string, string)>.Failure(
                    $"{what} could not be converted from AVIF to PNG: {ex.Message}",
                    VideoFailureCodes.StoreUnavailable);
            }
        }

        return Result<(byte[], string, string, string)>.Failure(
            $"{what} could not be generated because the image service returned an empty image payload.",
            VideoFailureCodes.StoreUnavailable);
    }

    internal static string BuildScenePrompt(
        VideoProjectDto project,
        VideoSceneDto scene,
        string? customPrompt,
        string? overlayTitle,
        bool hasReferenceImage)
    {
        var sb = new StringBuilder();
        sb.Append("Create a clean, modern, high-contrast video scene visual with crisp lighting and clear focal depth.");

        if (!string.IsNullOrWhiteSpace(project.SourceTitle))
            sb.Append(" Project topic: ").Append(project.SourceTitle.Trim()).Append('.');

        if (!string.IsNullOrWhiteSpace(scene.ChapterTitle))
            sb.Append(" Chapter: ").Append(scene.ChapterTitle.Trim()).Append('.');

        if (!string.IsNullOrWhiteSpace(scene.VisualPreset))
            sb.Append(" Layout style: ").Append(scene.VisualPreset.Trim().Replace('_', ' ')).Append('.');

        if (!string.IsNullOrWhiteSpace(scene.NarrationText))
            sb.Append(" Scene context: ").Append(Truncate(scene.NarrationText.Trim(), 320)).Append('.');

        if (hasReferenceImage)
            sb.Append(" Keep the subject character and illustration style consistent with the reference image.");

        if (!string.IsNullOrWhiteSpace(customPrompt))
            sb.Append(" Creative direction: ").Append(customPrompt.Trim()).Append('.');

        if (!string.IsNullOrWhiteSpace(overlayTitle))
        {
            sb.Append(" Leave uncluttered space for an overlaid headline. Do not bake any letters, words, numbers, watermarks, or logos into the image.");
        }
        else
        {
            sb.Append(" Avoid watermarks, stray logos, and garbled text.");
        }

        return sb.ToString();
    }

    internal static string BuildThumbnailPrompt(
        VideoProjectDto project,
        VideoStoryboardDto? storyboard,
        string? customPrompt,
        string? overlayTitle,
        bool hasReferenceImage)
    {
        var sb = new StringBuilder();
        sb.Append("Create a bold, high-contrast YouTube thumbnail background with clean studio lighting and strong visual clarity.");

        var title = NormalizeOptional(storyboard?.Title) ?? NormalizeOptional(project.SourceTitle);
        if (title is not null)
            sb.Append(" Video topic: ").Append(title).Append('.');

        if (!string.IsNullOrWhiteSpace(project.ContentAngle))
            sb.Append(" Content angle: ").Append(project.ContentAngle.Trim().Replace('_', ' ')).Append('.');

        if (!string.IsNullOrWhiteSpace(storyboard?.Description))
            sb.Append(" Summary: ").Append(Truncate(storyboard.Description.Trim(), 240)).Append('.');

        if (hasReferenceImage)
            sb.Append(" Feature the subject from the reference image in the same illustration style.");

        if (!string.IsNullOrWhiteSpace(customPrompt))
            sb.Append(" Creative direction: ").Append(customPrompt.Trim()).Append('.');

        if (!string.IsNullOrWhiteSpace(overlayTitle))
        {
            sb.Append(" Leave dark, uncluttered space for overlaid title text. Do not render or bake any letters, words, numbers, watermarks, or logos into the image.");
        }
        else
        {
            sb.Append(" Avoid watermarks, stray logos, and garbled text.");
        }

        return sb.ToString();
    }

    internal static (int Width, int Height) DimensionsForAspectRatio(string? aspectRatio) =>
        aspectRatio?.Trim() switch
        {
            VideoAspectRatios.Vertical9x16 => (1080, 1920),
            VideoAspectRatios.Square1x1 => (1080, 1080),
            VideoAspectRatios.Portrait4x5 => (1080, 1350),
            _ => (1920, 1080),
        };

    private static int FindSceneIndex(IReadOnlyList<VideoSceneDto>? scenes, string sceneId)
    {
        if (scenes is null) return -1;

        for (var i = 0; i < scenes.Count; i++)
        {
            var s = scenes[i];
            if (s is not null && string.Equals(s.SceneId, sceneId, StringComparison.Ordinal))
                return i;
        }

        for (var i = 0; i < scenes.Count; i++)
        {
            var s = scenes[i];
            if (s is not null && string.Equals(s.SceneId, sceneId, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private static bool TryGetAssetGuid(IReadOnlyDictionary<string, string> assets, string slot, out Guid mediaId)
    {
        mediaId = Guid.Empty;
        if (!assets.TryGetValue(slot, out var raw) || string.IsNullOrWhiteSpace(raw))
            return false;

        return Guid.TryParse(raw.Trim(), out mediaId) && mediaId != Guid.Empty;
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static string SafeFileStem(string? primary, string fallback)
    {
        var source = string.IsNullOrWhiteSpace(primary) ? fallback : primary;
        var sb = new StringBuilder(Math.Min(source.Length, MaxFileNameStemLength));
        foreach (var ch in source)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (sb.Length > 0 && sb[^1] != '-')
            {
                sb.Append('-');
            }

            if (sb.Length >= MaxFileNameStemLength)
                break;
        }

        var stem = sb.ToString().Trim('-');
        return stem.Length > 0 ? stem : "visual";
    }

    private static string MapMediaFailureCode(string? code) => code switch
    {
        StoreFailureCodes.NotFound => VideoFailureCodes.NotFound,
        StoreFailureCodes.InvalidRequest => VideoFailureCodes.InvalidRequest,
        StoreFailureCodes.Conflict => VideoFailureCodes.Conflict,
        StoreFailureCodes.NotConfigured => VideoFailureCodes.NotConfigured,
        StoreFailureCodes.Forbidden => VideoFailureCodes.Forbidden,
        _ => VideoFailureCodes.StoreUnavailable,
    };

    private static Result<T> DemoRefusal<T>() =>
        Result<T>.Failure(
            "Demo workspaces are preview-only and cannot generate AI visuals.",
            VideoFailureCodes.DemoPreviewOnly);
}
