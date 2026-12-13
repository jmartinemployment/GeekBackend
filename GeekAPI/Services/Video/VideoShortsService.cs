using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Video;

/// <summary>
/// Orchestrates native 9:16 Short planning (<c>native_scenes</c> with <c>scenePadMs = 300</c>),
/// YouTube <c>video_long_form</c> and multi-platform Short draft creation, and automatic backfill of
/// dependent <c>awaiting_youtube_url</c> drafts when YouTube publishes.
/// </summary>
public sealed partial class VideoShortsService(
    IVideoRepositoryClient repo,
    IAgentRunDraftStore? drafts = null,
    VideoRenderJobService? renderJobService = null,
    VideoGuardrailValidator? guardrailValidator = null,
    DraftCopyValidator? draftCopyValidator = null,
    IBrandBrainStore? brand = null,
    VideoLiveEvents? liveEvents = null,
    IAgentRunNotifier? agentNotifier = null,
    TimeProvider? clock = null,
    ILogger<VideoShortsService>? logger = null) : IYouTubePublishHook
{
    private static readonly string[] DefaultShortDraftPlatforms =
    [
        PostPlatforms.LinkedIn,
        PostPlatforms.Facebook,
        PostPlatforms.Instagram,
        PostPlatforms.GoogleBusiness,
    ];

    private static readonly IReadOnlySet<string> SupportedShortDraftPlatforms = new HashSet<string>(
        [PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.Instagram, PostPlatforms.GoogleBusiness],
        StringComparer.Ordinal);

    private readonly VideoGuardrailValidator _guardrail = guardrailValidator ?? new VideoGuardrailValidator(brand);
    private readonly DraftCopyValidator _copyValidator = draftCopyValidator ?? new DraftCopyValidator(brand);
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // ----- Shorts CRUD & Native 9:16 Planning -----

    public async Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(
        Guid workspaceId,
        Guid projectId,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail<IReadOnlyList<VideoShortDto>>("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail<IReadOnlyList<VideoShortDto>>("A project id is required.", VideoFailureCodes.InvalidRequest);

        return await repo.ListShortsAsync(workspaceId, projectId, ct).ConfigureAwait(false);
    }

    public async Task<Result<PlannedShortsResult>> PlanShortsAsync(
        Guid workspaceId,
        Guid projectId,
        PlanShortsCommand? command = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail<PlannedShortsResult>("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail<PlannedShortsResult>("A project id is required.", VideoFailureCodes.InvalidRequest);

        var projectRes = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectRes.IsSuccess)
            return Fail<PlannedShortsResult>(projectRes.Error ?? "Video project not found.", projectRes.ErrorCode ?? VideoFailureCodes.NotFound);
        var project = projectRes.Value!;

        var isUploadedVideo = string.Equals(project.SourceType, VideoSourceTypes.UploadedVideo, StringComparison.Ordinal);
        string cropMode;
        if (isUploadedVideo)
        {
            var requestedCrop = TrimOrNull(command?.CropMode)?.ToLowerInvariant();
            if (requestedCrop is null)
            {
                cropMode = VideoShortCropModes.CenterReframe;
            }
            else if (requestedCrop is VideoShortCropModes.CenterReframe or VideoShortCropModes.BrandedSplit)
            {
                cropMode = requestedCrop;
            }
            else
            {
                return Fail<PlannedShortsResult>(
                    $"Uploaded video Shorts require cropMode '{VideoShortCropModes.CenterReframe}' or '{VideoShortCropModes.BrandedSplit}'.",
                    VideoFailureCodes.InvalidRequest);
            }
        }
        else
        {
            var requestedCrop = TrimOrNull(command?.CropMode)?.ToLowerInvariant();
            if (requestedCrop is not null && !string.Equals(requestedCrop, VideoShortCropModes.NativeVertical, StringComparison.Ordinal))
            {
                return Fail<PlannedShortsResult>(
                    $"Non-uploaded video projects render native 9:16 vertical scenes and only support cropMode '{VideoShortCropModes.NativeVertical}'.",
                    VideoFailureCodes.InvalidRequest);
            }
            cropMode = VideoShortCropModes.NativeVertical;
        }

        var storyboardRes = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!storyboardRes.IsSuccess)
            return Fail<PlannedShortsResult>(storyboardRes.Error ?? "Storyboard not found.", storyboardRes.ErrorCode ?? VideoFailureCodes.NotFound);

        var storyboard = storyboardRes.Value!;
        if (storyboard.Scenes.Count == 0)
            return Fail<PlannedShortsResult>("Storyboard must contain at least one scene before planning Shorts.", VideoFailureCodes.InvalidRequest);

        var ctaOverride = TrimOrNull(command?.CtaText);
        if (ctaOverride is not null)
        {
            var ctaValidation = await ValidateVideoCopyAsync(workspaceId, [("ctaText", ctaOverride)], ct).ConfigureAwait(false);
            if (!ctaValidation.IsSuccess)
                return Fail<PlannedShortsResult>(ctaValidation.Error!, ctaValidation.ErrorCode!);
        }

        var groupsResult = ResolveSceneGroups(storyboard, command?.SceneGroups);
        if (!groupsResult.IsSuccess)
            return Fail<PlannedShortsResult>(groupsResult.Error!, groupsResult.ErrorCode!);

        var captionStyle = string.IsNullOrWhiteSpace(command?.CaptionStyle)
            ? "word_highlight"
            : command.CaptionStyle.Trim();

        var fallbackMaxDurationMs = project.DurationMs is > 0
            ? project.DurationMs.Value
            : VideoStoryboardGenerator.DefaultUploadedVideoDurationMs;
        var cumulativeOffsets = isUploadedVideo
            ? ComputeCumulativeSceneOffsets(storyboard.Scenes, fallbackMaxDurationMs)
            : null;

        // Build and copy-validate every Short command BEFORE deleting or inserting anything.
        var preparedCommands = new List<CreateVideoShortCommand>(groupsResult.Value!.Count);
        for (var i = 0; i < groupsResult.Value.Count; i++)
        {
            var scenes = groupsResult.Value[i];
            var sceneIds = scenes.Select(s => s.SceneId).ToList();
            var rawTitle = scenes.Count == 1
                ? $"{storyboard.Title}: {scenes[0].ChapterTitle}"
                : $"{storyboard.Title} Clip {i + 1}";
            var title = ClampText(rawTitle.Trim(), 300);
            var hook = ResolveHookText(scenes);
            var copyFields = new List<(string, string)> { ("title", title) };
            if (!string.IsNullOrWhiteSpace(hook))
                copyFields.Add(("hookText", hook));

            var copyValidation = await ValidateVideoCopyAsync(workspaceId, copyFields, ct).ConfigureAwait(false);
            if (!copyValidation.IsSuccess)
                return Fail<PlannedShortsResult>(copyValidation.Error!, copyValidation.ErrorCode!);

            int? startMs = null;
            int? endMs = null;
            var sourceMode = VideoShortSourceModes.NativeScenes;
            if (isUploadedVideo)
            {
                sourceMode = VideoShortSourceModes.VideoCrop;
                var range = ResolveUploadedVideoRange(scenes, cumulativeOffsets!, project.DurationMs);
                startMs = range.StartMs;
                endMs = range.EndMs;
            }

            preparedCommands.Add(new CreateVideoShortCommand(
                Title: title,
                HookText: hook,
                SourceMode: sourceMode,
                SceneIds: sceneIds,
                StartMs: startMs,
                EndMs: endMs,
                CropMode: cropMode,
                CaptionStyle: captionStyle,
                CtaText: ctaOverride));
        }

        if (command?.ReplaceExistingPlanned == true)
        {
            var existingShortsRes = await repo.ListShortsAsync(workspaceId, projectId, ct).ConfigureAwait(false);
            if (!existingShortsRes.IsSuccess)
                return Fail<PlannedShortsResult>(existingShortsRes.Error ?? "Could not inspect existing Shorts.", existingShortsRes.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

            foreach (var existing in existingShortsRes.Value!.Where(s => string.Equals(s.Status, VideoShortStatuses.Planned, StringComparison.Ordinal)))
            {
                var deleted = await repo.DeleteShortAsync(workspaceId, projectId, existing.Id, ct).ConfigureAwait(false);
                if (!deleted.IsSuccess && deleted.ErrorCode != VideoFailureCodes.NotFound)
                    return Fail<PlannedShortsResult>(deleted.Error ?? "Could not replace existing planned Short.", deleted.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }
        }

        var created = new List<VideoShortDto>(preparedCommands.Count);
        foreach (var shortCommand in preparedCommands)
        {
            var shortRes = await repo.CreateShortAsync(workspaceId, projectId, shortCommand, ct).ConfigureAwait(false);
            if (!shortRes.IsSuccess)
                return Fail<PlannedShortsResult>(shortRes.Error ?? "Could not create planned Short.", shortRes.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

            created.Add(shortRes.Value!);
        }

        await PublishLiveAsync(workspaceId, "ShortsPlanned", projectId: projectId, ct: ct).ConfigureAwait(false);
        return Result<PlannedShortsResult>.Success(new PlannedShortsResult(
            projectId,
            VideoAspectRatios.Vertical9x16,
            VideoBrandRules.DefaultScenePadMs,
            created));
    }

    public async Task<Result<VideoShortDto>> UpdateShortAsync(
        Guid workspaceId,
        Guid projectId,
        Guid shortId,
        UpdateVideoShortCommand command,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail<VideoShortDto>("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail<VideoShortDto>("A project id is required.", VideoFailureCodes.InvalidRequest);
        if (shortId == Guid.Empty)
            return Fail<VideoShortDto>("A Short id is required.", VideoFailureCodes.InvalidRequest);
        ArgumentNullException.ThrowIfNull(command);

        // Public Short updates cannot inject or spoof rendered OutputMediaId.
        command = command with { OutputMediaId = null };

        if (command.CropMode is not null)
        {
            var existingShortRes = await repo.GetShortAsync(workspaceId, projectId, shortId, ct).ConfigureAwait(false);
            if (!existingShortRes.IsSuccess)
                return Fail<VideoShortDto>(existingShortRes.Error ?? "Video Short not found.", existingShortRes.ErrorCode ?? VideoFailureCodes.NotFound);

            var cropError = ValidateCropModeForSourceMode(existingShortRes.Value!.SourceMode, command.CropMode);
            if (cropError is not null)
                return Fail<VideoShortDto>(cropError, VideoFailureCodes.InvalidRequest);

            command = command with { CropMode = command.CropMode.Trim().ToLowerInvariant() };
        }

        var fields = new List<(string, string)>();
        if (command.Title is not null) fields.Add(("title", command.Title));
        if (command.HookText is not null) fields.Add(("hookText", command.HookText));
        if (command.CtaText is not null) fields.Add(("ctaText", command.CtaText));

        if (fields.Count > 0)
        {
            var copyValidation = await ValidateVideoCopyAsync(workspaceId, fields, ct).ConfigureAwait(false);
            if (!copyValidation.IsSuccess)
                return Fail<VideoShortDto>(copyValidation.Error!, copyValidation.ErrorCode!);
        }

        var updated = await repo.UpdateShortAsync(workspaceId, projectId, shortId, command, ct).ConfigureAwait(false);
        if (!updated.IsSuccess)
            return Fail<VideoShortDto>(updated.Error ?? "Could not update Video Short.", updated.ErrorCode ?? VideoFailureCodes.NotFound);

        await PublishLiveAsync(
            workspaceId,
            "ShortUpdated",
            projectId: projectId,
            shortId: updated.Value!.Id,
            status: updated.Value.Status,
            ct: ct).ConfigureAwait(false);
        return updated;
    }

    public async Task<Result<bool>> DeleteShortAsync(
        Guid workspaceId,
        Guid projectId,
        Guid shortId,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail<bool>("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail<bool>("A project id is required.", VideoFailureCodes.InvalidRequest);
        if (shortId == Guid.Empty)
            return Fail<bool>("A Short id is required.", VideoFailureCodes.InvalidRequest);

        var deleted = await repo.DeleteShortAsync(workspaceId, projectId, shortId, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess)
            return Fail<bool>(deleted.Error ?? "Video Short not found.", deleted.ErrorCode ?? VideoFailureCodes.NotFound);

        await PublishLiveAsync(workspaceId, "ShortRemoved", projectId: projectId, shortId: shortId, ct: ct).ConfigureAwait(false);
        return deleted;
    }

    public async Task<Result<RenderJobDto>> RenderShortAsync(
        Guid workspaceId,
        Guid projectId,
        Guid shortId,
        bool isDemo,
        int? scenePadMs = null,
        CancellationToken ct = default)
    {
        if (isDemo)
            return DemoRefusal<RenderJobDto>();
        if (renderJobService is null)
            return Fail<RenderJobDto>("Render job service is not configured.", VideoFailureCodes.NotConfigured);

        return await renderJobService.EnqueueShortRenderAsync(workspaceId, projectId, shortId, isDemo, scenePadMs, ct).ConfigureAwait(false);
    }

    // ----- YouTube Long-Form Draft & Multi-Platform Short Drafts -----

    public async Task<Result<AgentRunDraft>> CreateYouTubeDraftAsync(
        Guid workspaceId,
        Guid projectId,
        bool isDemo,
        CreateYouTubeDraftCommand command,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail<AgentRunDraft>("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail<AgentRunDraft>("A project id is required.", VideoFailureCodes.InvalidRequest);
        if (isDemo)
            return DemoRefusal<AgentRunDraft>();
        if (drafts is null)
            return Fail<AgentRunDraft>("Draft store is not configured.", VideoFailureCodes.NotConfigured);
        ArgumentNullException.ThrowIfNull(command);

        if (YouTubeShortRules.AnswersProblem(command.Privacy, command.MadeForKids, command.AlteredContent) is { } answersProblem)
            return Fail<AgentRunDraft>(answersProblem, VideoFailureCodes.InvalidRequest);

        var projectRes = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectRes.IsSuccess)
            return Fail<AgentRunDraft>(projectRes.Error ?? "Video project not found.", projectRes.ErrorCode ?? VideoFailureCodes.NotFound);

        var project = projectRes.Value!;
        if (string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            return DemoRefusal<AgentRunDraft>();

        if (project.LongFormMediaId is not { } longFormMediaId || longFormMediaId == Guid.Empty)
            return Fail<AgentRunDraft>("Long-form video media must be rendered or uploaded before creating a YouTube draft.", VideoFailureCodes.Conflict);

        var storyboardRes = await repo.GetStoryboardAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        var storyboard = storyboardRes.IsSuccess ? storyboardRes.Value : null;

        var title = !string.IsNullOrWhiteSpace(command.Title)
            ? command.Title.Trim()
            : (!string.IsNullOrWhiteSpace(storyboard?.Title) ? storyboard.Title.Trim() : project.SourceTitle.Trim());
        var description = !string.IsNullOrWhiteSpace(command.Description)
            ? command.Description.Trim()
            : BuildYouTubeDescription(project, storyboard);

        if (YouTubeShortRules.WordsProblem(title, description) is { } wordsProblem)
            return Fail<AgentRunDraft>(wordsProblem, VideoFailureCodes.InvalidRequest);

        var guardrailCheck = await ValidateVideoCopyAsync(workspaceId, [("title", title), ("bodyText", description)], ct).ConfigureAwait(false);
        if (!guardrailCheck.IsSuccess)
            return Fail<AgentRunDraft>(guardrailCheck.Error!, guardrailCheck.ErrorCode!);

        var copyCheck = await _copyValidator.ValidateAsync(
            workspaceId,
            PostPlatforms.YouTube,
            title,
            description,
            null,
            longFormMediaId,
            null,
            null,
            ct).ConfigureAwait(false);
        if (!copyCheck.IsSuccess)
            return Fail<AgentRunDraft>(copyCheck.Error!, copyCheck.ErrorCode!);
        if (!copyCheck.Value!.Passed)
            return Fail<AgentRunDraft>(FormatCopyBlockers(copyCheck.Value), VideoFailureCodes.InvalidRequest);

        var thumbnailMediaId = command.ThumbnailMediaId is { } explicitThumb && explicitThumb != Guid.Empty
            ? explicitThumb
            : (project.ThumbnailMediaId is { } projThumb && projThumb != Guid.Empty ? projThumb : (Guid?)null);

        var tags = (command.Tags is { Count: > 0 } explicitTags ? explicitTags : storyboard?.Tags)
            ?.Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var preflightMeta = new JsonObject
        {
            ["youtubePrivacy"] = command.Privacy!,
            ["youtubeMadeForKids"] = command.MadeForKids!.Value,
            ["youtubeAlteredContent"] = command.AlteredContent!.Value,
        };
        if (thumbnailMediaId is { } thumbId)
            preflightMeta["thumbnailMediaId"] = thumbId.ToString("D");
        if (tags is { Count: > 0 })
        {
            var tagArray = new JsonArray();
            foreach (var tag in tags) tagArray.Add(tag);
            preflightMeta["tags"] = tagArray;
        }

        var bodyHash = UnifiedCopyGuardrail.ComputeContentHash(PostPlatforms.YouTube, "bodyText", description);
        var created = await drafts.CreateStandaloneAsync(
            workspaceId,
            new CreateStandaloneDraftCommand(
                Platform: PostPlatforms.YouTube,
                PostType: PostTypes.VideoLongForm,
                Title: title,
                BodyText: description,
                MediaId: longFormMediaId,
                Hashtags: null,
                LinkUrl: null,
                ReviewState: DraftReviewStates.Approved,
                ValidationReport: DraftCopyValidator.ToJson(copyCheck.Value),
                ValidationContentHash: bodyHash,
                RenderPreflightJson: JsonSerializer.SerializeToElement(preflightMeta),
                SourceVideoProjectId: project.Id,
                AwaitingYouTubeUrl: false),
            ct).ConfigureAwait(false);
        if (!created.IsSuccess)
            return Fail<AgentRunDraft>(created.Error ?? "Could not create YouTube draft.", created.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

        var linked = await repo.SetProjectYouTubeAsync(
            workspaceId,
            project.Id,
            new SetVideoProjectYouTubeCommand(YouTubeDraftId: created.Value!.Id),
            ct).ConfigureAwait(false);
        if (!linked.IsSuccess)
            return Fail<AgentRunDraft>(linked.Error ?? "Could not link YouTube draft to video project.", linked.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

        await NotifyDraftUpdatedAsync(workspaceId, created.Value.Id, ct).ConfigureAwait(false);
        await PublishLiveAsync(workspaceId, "ProjectUpdated", projectId: project.Id, status: linked.Value!.Status, ct: ct).ConfigureAwait(false);
        return created;
    }

    public Task<Result<IReadOnlyList<AgentRunDraft>>> CreateShortDraftsAsync(
        Guid workspaceId,
        Guid projectId,
        Guid shortId,
        CreateVideoShortDraftsCommand? command = null,
        CancellationToken ct = default) =>
        CreateShortDraftsAsync(workspaceId, projectId, shortId, isDemo: false, command, ct);

    public async Task<Result<IReadOnlyList<AgentRunDraft>>> CreateShortDraftsAsync(
        Guid workspaceId,
        Guid projectId,
        Guid shortId,
        bool isDemo,
        CreateVideoShortDraftsCommand? command = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail<IReadOnlyList<AgentRunDraft>>("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail<IReadOnlyList<AgentRunDraft>>("A project id is required.", VideoFailureCodes.InvalidRequest);
        if (shortId == Guid.Empty)
            return Fail<IReadOnlyList<AgentRunDraft>>("A Short id is required.", VideoFailureCodes.InvalidRequest);
        if (isDemo)
            return DemoRefusal<IReadOnlyList<AgentRunDraft>>();
        if (drafts is null)
            return Fail<IReadOnlyList<AgentRunDraft>>("Draft store is not configured.", VideoFailureCodes.NotConfigured);

        var platformsResult = NormalizeTargetPlatforms(command?.Platforms);
        if (!platformsResult.IsSuccess)
            return Fail<IReadOnlyList<AgentRunDraft>>(platformsResult.Error!, platformsResult.ErrorCode!);
        var platforms = platformsResult.Value!;

        var projectRes = await repo.GetProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
        if (!projectRes.IsSuccess)
            return Fail<IReadOnlyList<AgentRunDraft>>(projectRes.Error ?? "Video project not found.", projectRes.ErrorCode ?? VideoFailureCodes.NotFound);

        var project = projectRes.Value!;
        if (string.Equals(project.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal))
            return DemoRefusal<IReadOnlyList<AgentRunDraft>>();

        var shortRes = await repo.GetShortAsync(workspaceId, projectId, shortId, ct).ConfigureAwait(false);
        if (!shortRes.IsSuccess)
            return Fail<IReadOnlyList<AgentRunDraft>>(shortRes.Error ?? "Video Short not found.", shortRes.ErrorCode ?? VideoFailureCodes.NotFound);

        var shortDto = shortRes.Value!;
        var needsVideoMedia = platforms.Any(p => p is PostPlatforms.LinkedIn or PostPlatforms.Facebook or PostPlatforms.Instagram);
        if (needsVideoMedia && (shortDto.OutputMediaId is not { } videoMediaId || videoMediaId == Guid.Empty))
        {
            return Fail<IReadOnlyList<AgentRunDraft>>(
                "The Short must finish rendering before social video drafts can be created.",
                VideoFailureCodes.Conflict);
        }

        var thumbMediaId = shortDto.ThumbnailMediaId is { } shortThumb && shortThumb != Guid.Empty
            ? shortThumb
            : (project.ThumbnailMediaId is { } projThumb && projThumb != Guid.Empty ? projThumb : (Guid?)null);
        if (platforms.Contains(PostPlatforms.GoogleBusiness, StringComparer.Ordinal) && thumbMediaId is null)
        {
            return Fail<IReadOnlyList<AgentRunDraft>>(
                "A branded thumbnail image is required before creating a Google Business Profile draft.",
                VideoFailureCodes.Conflict);
        }

        var brandProfile = await LoadBrandProfileAsync(workspaceId, ct).ConfigureAwait(false);
        var resolvedWatchUrl = NormalizeYouTubeWatchUrl(project.YouTubeUrl);
        var resolvedVideoId = resolvedWatchUrl is null ? null : ExtractYouTubeVideoId(resolvedWatchUrl);
        var ctaOverride = TrimOrNull(command?.CtaText) ?? TrimOrNull(shortDto.CtaText);

        var prepared = new List<CreateStandaloneDraftCommand>(platforms.Count);
        foreach (var platform in platforms)
        {
            var customCaption = command?.Captions is not null && command.Captions.TryGetValue(platform, out var cap)
                ? TrimOrNull(cap)
                : null;

            var built = BuildPlatformDraftCommand(
                platform,
                project,
                shortDto,
                brandProfile,
                thumbMediaId,
                ctaOverride,
                customCaption,
                resolvedWatchUrl,
                resolvedVideoId);

            if (!built.IsSuccess)
                return Fail<IReadOnlyList<AgentRunDraft>>(built.Error!, built.ErrorCode!);

            var cmd = built.Value!;
            var fields = new List<(string, string)> { ("bodyText", cmd.BodyText) };
            if (!string.IsNullOrWhiteSpace(cmd.Title)) fields.Add(("title", cmd.Title));

            var guardrailRes = await ValidateVideoCopyAsync(workspaceId, fields, ct).ConfigureAwait(false);
            if (!guardrailRes.IsSuccess)
                return Fail<IReadOnlyList<AgentRunDraft>>(guardrailRes.Error!, guardrailRes.ErrorCode!);

            var copyRes = await _copyValidator.ValidateAsync(
                workspaceId,
                cmd.Platform,
                cmd.Title,
                cmd.BodyText,
                null,
                cmd.MediaId,
                null,
                cmd.LinkUrl,
                ct).ConfigureAwait(false);
            if (!copyRes.IsSuccess)
                return Fail<IReadOnlyList<AgentRunDraft>>(copyRes.Error!, copyRes.ErrorCode!);
            if (!copyRes.Value!.Passed)
                return Fail<IReadOnlyList<AgentRunDraft>>(FormatCopyBlockers(copyRes.Value), VideoFailureCodes.InvalidRequest);

            var bodyHash = UnifiedCopyGuardrail.ComputeContentHash(cmd.Platform, "bodyText", cmd.BodyText);
            prepared.Add(cmd with
            {
                ValidationReport = DraftCopyValidator.ToJson(copyRes.Value),
                ValidationContentHash = bodyHash,
            });
        }

        var createdDrafts = new List<AgentRunDraft>(prepared.Count);
        foreach (var cmd in prepared)
        {
            var created = await drafts.CreateStandaloneAsync(workspaceId, cmd, ct).ConfigureAwait(false);
            if (!created.IsSuccess)
                return Fail<IReadOnlyList<AgentRunDraft>>(created.Error ?? "Could not create Short draft.", created.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

            var savedDraft = created.Value!;
            createdDrafts.Add(savedDraft);
            await NotifyDraftUpdatedAsync(workspaceId, savedDraft.Id, ct).ConfigureAwait(false);
        }

        await PublishLiveAsync(workspaceId, "ProjectUpdated", projectId: projectId, status: project.Status, ct: ct).ConfigureAwait(false);
        return Result<IReadOnlyList<AgentRunDraft>>.Success(createdDrafts);
    }

    // ----- YouTube Publish Hook & Backfill -----

    public async Task OnYouTubeVideoPublishedAsync(
        Guid workspaceId,
        Guid postId,
        Guid? draftId,
        string platformPostId,
        string watchUrl,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return;

        Guid? projectId = null;
        if (draftId is { } knownDraftId && knownDraftId != Guid.Empty && drafts is not null)
        {
            var draftRes = await drafts.GetAsync(workspaceId, knownDraftId, ct).ConfigureAwait(false);
            if (draftRes.IsSuccess && draftRes.Value?.SourceVideoProjectId is { } srcProjectId && srcProjectId != Guid.Empty)
                projectId = srcProjectId;
        }

        if (projectId is null)
        {
            var listRes = await repo.ListProjectsAsync(workspaceId, ct: ct).ConfigureAwait(false);
            if (listRes.IsSuccess && listRes.Value is not null)
            {
                var matched = listRes.Value.FirstOrDefault(p =>
                    (postId != Guid.Empty && p.YouTubePostId == postId)
                    || (draftId is { } did && did != Guid.Empty && p.YouTubeDraftId == did));
                if (matched is not null)
                    projectId = matched.Id;
            }
        }

        if (projectId is not { } targetProjectId)
            return;

        var idOrUrl = !string.IsNullOrWhiteSpace(watchUrl) ? watchUrl : platformPostId;
        var resolved = await OnYouTubePublishedAsync(workspaceId, targetProjectId, idOrUrl, postId == Guid.Empty ? null : postId, ct).ConfigureAwait(false);
        if (!resolved.IsSuccess)
            logger?.LogWarning("YouTube publish hook could not backfill project {ProjectId}: {Error}", targetProjectId, resolved.Error);
    }

    public async Task<Result<VideoProjectDto>> OnYouTubePublishedAsync(
        Guid workspaceId,
        Guid projectId,
        string platformPostIdOrUrl,
        Guid? postId = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Fail<VideoProjectDto>("A workspace id is required.", VideoFailureCodes.InvalidRequest);
        if (projectId == Guid.Empty)
            return Fail<VideoProjectDto>("A project id is required.", VideoFailureCodes.InvalidRequest);

        var watchUrl = NormalizeYouTubeWatchUrl(platformPostIdOrUrl);
        if (watchUrl is null || ExtractYouTubeVideoId(watchUrl) is not { } videoId)
            return Fail<VideoProjectDto>("A valid YouTube video id or watch URL is required.", VideoFailureCodes.InvalidRequest);

        var updatedProject = await repo.SetProjectYouTubeAsync(
            workspaceId,
            projectId,
            new SetVideoProjectYouTubeCommand(YouTubePostId: postId, YouTubeUrl: watchUrl),
            ct).ConfigureAwait(false);
        if (!updatedProject.IsSuccess)
            return Fail<VideoProjectDto>(updatedProject.Error ?? "Could not update project YouTube URL.", updatedProject.ErrorCode ?? VideoFailureCodes.NotFound);

        if (drafts is not null)
        {
            var projectDrafts = await drafts.ListByVideoProjectAsync(workspaceId, projectId, ct).ConfigureAwait(false);
            if (!projectDrafts.IsSuccess)
                return Fail<VideoProjectDto>(projectDrafts.Error ?? "Could not list dependent video drafts.", projectDrafts.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

            var policyResult = await LoadBrandPolicyAsync(workspaceId, ct).ConfigureAwait(false);
            if (!policyResult.IsSuccess)
                return Fail<VideoProjectDto>(policyResult.Error ?? "Brand Brain could not be read.", policyResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

            var policy = policyResult.Value!;
            var now = _clock.GetUtcNow();
            var blockedDraftErrors = new List<string>();

            foreach (var draft in projectDrafts.Value!.Where(d => d.AwaitingYouTubeUrl))
            {
                var (command, report) = BuildResolvedDraftCommand(draft, watchUrl, videoId, policy, now);
                var saved = await drafts.ResolveVideoYouTubeUrlAsync(workspaceId, draft.Id, command, ct).ConfigureAwait(false);
                if (!saved.IsSuccess)
                    return Fail<VideoProjectDto>(saved.Error ?? $"Could not unlock draft {draft.Id:D}.", saved.ErrorCode ?? VideoFailureCodes.StoreUnavailable);

                await NotifyDraftUpdatedAsync(workspaceId, draft.Id, ct).ConfigureAwait(false);
                if (!report.Passed)
                {
                    logger?.LogWarning(
                        "Dependent {Platform} draft {DraftId} for video project {ProjectId} failed copy guardrail during YouTube backfill and remains locked.",
                        draft.Platform,
                        draft.Id,
                        projectId);
                    blockedDraftErrors.Add($"{draft.Platform} draft {draft.Id:D}: {FormatCopyBlockers(report)}");
                }
            }

            if (blockedDraftErrors.Count > 0)
            {
                await PublishLiveAsync(
                    workspaceId,
                    "ProjectUpdated",
                    projectId: projectId,
                    status: updatedProject.Value!.Status,
                    ct: ct).ConfigureAwait(false);

                return Fail<VideoProjectDto>(
                    $"One or more dependent drafts failed copy guardrails and remain locked awaiting review: {string.Join(" ", blockedDraftErrors)}",
                    VideoFailureCodes.InvalidRequest);
            }
        }

        await PublishLiveAsync(
            workspaceId,
            "ProjectUpdated",
            projectId: projectId,
            status: updatedProject.Value!.Status,
            ct: ct).ConfigureAwait(false);

        return updatedProject;
    }

    // ----- Helpers -----

    internal static string? ValidateCropModeForSourceMode(string sourceMode, string? cropMode)
    {
        var normalizedCrop = string.IsNullOrWhiteSpace(cropMode) ? null : cropMode.Trim().ToLowerInvariant();
        if (string.Equals(sourceMode, VideoShortSourceModes.VideoCrop, StringComparison.Ordinal))
        {
            return normalizedCrop is VideoShortCropModes.CenterReframe or VideoShortCropModes.BrandedSplit
                ? null
                : $"Shorts with sourceMode '{VideoShortSourceModes.VideoCrop}' require cropMode '{VideoShortCropModes.CenterReframe}' or '{VideoShortCropModes.BrandedSplit}'.";
        }

        if (string.Equals(sourceMode, VideoShortSourceModes.NativeScenes, StringComparison.Ordinal))
        {
            return string.Equals(normalizedCrop, VideoShortCropModes.NativeVertical, StringComparison.Ordinal)
                ? null
                : $"Shorts with sourceMode '{VideoShortSourceModes.NativeScenes}' require cropMode '{VideoShortCropModes.NativeVertical}'.";
        }

        return $"Unsupported Short sourceMode '{sourceMode}'.";
    }

    private Result<CreateStandaloneDraftCommand> BuildPlatformDraftCommand(
        string platform,
        VideoProjectDto project,
        VideoShortDto shortDto,
        BrandProfile? brandProfile,
        Guid? thumbMediaId,
        string? ctaOverride,
        string? customCaption,
        string? resolvedWatchUrl,
        string? resolvedVideoId)
    {
        var hookSentence = EnsureFullSentence(string.IsNullOrWhiteSpace(shortDto.HookText) ? shortDto.Title : shortDto.HookText);
        var ctaSentence = EnsureFullSentence(
            ctaOverride
            ?? TrimOrNull(brandProfile?.PrimaryCtaText)
            ?? "Visit our channel to see the complete step by step breakdown.");
        var baseCaption = customCaption ?? $"{hookSentence} {ctaSentence}";
        var awaitingUrl = platform != PostPlatforms.Instagram && resolvedWatchUrl is null;

        var preflightMeta = new JsonObject
        {
            ["videoShortId"] = shortDto.Id.ToString("D"),
        };

        switch (platform)
        {
            case PostPlatforms.LinkedIn:
            {
                var caption = StripUrls(baseCaption);
                if (resolvedWatchUrl is not null)
                    preflightMeta["firstCommentText"] = $"Watch the full video on YouTube: {resolvedWatchUrl}";

                return Result<CreateStandaloneDraftCommand>.Success(new CreateStandaloneDraftCommand(
                    Platform: PostPlatforms.LinkedIn,
                    PostType: PostTypes.ShortVideo,
                    Title: ClampText(shortDto.Title, 255),
                    BodyText: caption,
                    MediaId: shortDto.OutputMediaId!.Value,
                    LinkUrl: null,
                    RenderPreflightJson: JsonSerializer.SerializeToElement(preflightMeta),
                    SourceVideoProjectId: project.Id,
                    AwaitingYouTubeUrl: awaitingUrl));
            }

            case PostPlatforms.Facebook:
            {
                var caption = StripUrls(baseCaption);
                if (resolvedVideoId is not null && resolvedWatchUrl is not null)
                {
                    caption = AppendFacebookPlainTextUrl(caption, resolvedVideoId);
                    preflightMeta["firstCommentText"] = $"Watch the full video here: {resolvedWatchUrl}";
                }

                return Result<CreateStandaloneDraftCommand>.Success(new CreateStandaloneDraftCommand(
                    Platform: PostPlatforms.Facebook,
                    PostType: PostTypes.ShortVideo,
                    Title: ClampText(shortDto.Title, 255),
                    BodyText: caption,
                    MediaId: shortDto.OutputMediaId!.Value,
                    LinkUrl: null,
                    RenderPreflightJson: JsonSerializer.SerializeToElement(preflightMeta),
                    SourceVideoProjectId: project.Id,
                    AwaitingYouTubeUrl: awaitingUrl));
            }

            case PostPlatforms.Instagram:
            {
                var cleanCaption = StripUrls(baseCaption);
                if (!cleanCaption.Contains("bio", StringComparison.OrdinalIgnoreCase))
                    cleanCaption = $"{cleanCaption} Find the full video link in our bio.";

                return Result<CreateStandaloneDraftCommand>.Success(new CreateStandaloneDraftCommand(
                    Platform: PostPlatforms.Instagram,
                    PostType: PostTypes.ShortVideo,
                    Title: ClampText(shortDto.Title, 255),
                    BodyText: cleanCaption,
                    MediaId: shortDto.OutputMediaId!.Value,
                    LinkUrl: null,
                    RenderPreflightJson: JsonSerializer.SerializeToElement(preflightMeta),
                    SourceVideoProjectId: project.Id,
                    AwaitingYouTubeUrl: false));
            }

            case PostPlatforms.GoogleBusiness:
            {
                var summary = ClampText(StripUrls(baseCaption), MediaPreflightInspector.GoogleBusinessMaxSummaryCharacters);
                preflightMeta["ctaActionType"] = "LEARN_MORE";

                return Result<CreateStandaloneDraftCommand>.Success(new CreateStandaloneDraftCommand(
                    Platform: PostPlatforms.GoogleBusiness,
                    PostType: PostTypes.Graphic,
                    Title: ClampText(shortDto.Title, 255),
                    BodyText: summary,
                    MediaId: thumbMediaId!.Value,
                    LinkUrl: resolvedWatchUrl,
                    RenderPreflightJson: JsonSerializer.SerializeToElement(preflightMeta),
                    SourceVideoProjectId: project.Id,
                    AwaitingYouTubeUrl: awaitingUrl));
            }

            default:
                return Fail<CreateStandaloneDraftCommand>($"Unsupported Short draft platform: {platform}.", VideoFailureCodes.InvalidRequest);
        }
    }

    private static (ResolveDraftYouTubeUrlCommand Command, CopyValidationReport Report) BuildResolvedDraftCommand(
        AgentRunDraft draft,
        string watchUrl,
        string videoId,
        WorkspaceBrandPolicy policy,
        DateTimeOffset now)
    {
        var meta = draft.RenderPreflightJson is { ValueKind: JsonValueKind.Object } existing
            ? (JsonNode.Parse(existing.GetRawText()) as JsonObject ?? new JsonObject())
            : new JsonObject();

        string? nextBodyText = null;
        string? nextLinkUrl = null;

        switch (draft.Platform)
        {
            case PostPlatforms.LinkedIn:
                meta["firstCommentText"] = $"Watch the full video on YouTube: {watchUrl}";
                break;

            case PostPlatforms.Facebook:
                nextBodyText = AppendFacebookPlainTextUrl(draft.BodyText, videoId);
                meta["firstCommentText"] = $"Watch the full video here: {watchUrl}";
                break;

            case PostPlatforms.GoogleBusiness:
                nextLinkUrl = watchUrl;
                meta["ctaActionType"] = "LEARN_MORE";
                break;

            case PostPlatforms.Instagram:
                nextLinkUrl = null;
                break;
        }

        var effectiveBodyText = nextBodyText ?? draft.BodyText;
        var report = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput(draft.Platform, "bodyText", effectiveBodyText, EnforcePiiChecks: true),
            policy,
            now);
        var reportJson = DraftCopyValidator.ToJson(report);

        if (!report.Passed)
        {
            return (
                new ResolveDraftYouTubeUrlCommand(
                    BodyText: null,
                    LinkUrl: null,
                    RenderPreflightJson: null,
                    ValidationReport: reportJson,
                    ValidationContentHash: null,
                    AwaitingYouTubeUrl: true),
                report);
        }

        var bodyHash = UnifiedCopyGuardrail.ComputeContentHash(draft.Platform, "bodyText", effectiveBodyText);
        return (
            new ResolveDraftYouTubeUrlCommand(
                BodyText: nextBodyText,
                LinkUrl: nextLinkUrl,
                RenderPreflightJson: JsonSerializer.SerializeToElement(meta),
                ValidationReport: reportJson,
                ValidationContentHash: bodyHash,
                AwaitingYouTubeUrl: false),
            report);
    }

    private async Task<Result<bool>> ValidateVideoCopyAsync(
        Guid workspaceId,
        IReadOnlyList<(string FieldPath, string Text)> fields,
        CancellationToken ct)
    {
        var reportResult = await _guardrail.ValidateFieldsAsync(workspaceId, fields, ct).ConfigureAwait(false);
        if (!reportResult.IsSuccess)
            return Fail<bool>(reportResult.Error!, reportResult.ErrorCode!);

        if (!reportResult.Value!.Passed)
        {
            var blockers = string.Join(" ", reportResult.Value.Issues
                .Where(i => !string.Equals(i.Severity, BrandPolicySeverities.Warning, StringComparison.OrdinalIgnoreCase))
                .Select(i => i.Message)
                .Distinct(StringComparer.Ordinal));
            return Fail<bool>(
                string.IsNullOrWhiteSpace(blockers) ? "Copy guardrail check failed." : blockers,
                VideoFailureCodes.InvalidRequest);
        }

        return Result<bool>.Success(true);
    }

    private async Task<BrandProfile?> LoadBrandProfileAsync(Guid workspaceId, CancellationToken ct)
    {
        if (brand is null) return null;
        var profile = await brand.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        return profile.IsSuccess ? profile.Value : null;
    }

    private async Task<Result<WorkspaceBrandPolicy>> LoadBrandPolicyAsync(Guid workspaceId, CancellationToken ct)
    {
        if (brand is null)
            return Result<WorkspaceBrandPolicy>.Success(WorkspaceBrandPolicy.Empty);

        var profile = await brand.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
        {
            return Result<WorkspaceBrandPolicy>.Failure(
                $"Brand Brain could not be read, so copy validation failed closed: {profile.Error}",
                profile.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var active = profile.IsSuccess ? profile.Value : null;
        var rules = await brand.ListPolicyRulesAsync(workspaceId, active?.Id, activeOnly: true, ct).ConfigureAwait(false);
        if (!rules.IsSuccess)
        {
            return Result<WorkspaceBrandPolicy>.Failure(
                $"Brand policy rules could not be read, so copy validation failed closed: {rules.Error}",
                rules.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        return Result<WorkspaceBrandPolicy>.Success(WorkspaceBrandPolicy.FromBrandBrain(active, rules.Value));
    }

    private async Task NotifyDraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct)
    {
        if (agentNotifier is null) return;
        try
        {
            await agentNotifier.DraftUpdatedAsync(workspaceId, draftId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger?.LogError(ex, "DraftUpdated notification failed for workspace {WorkspaceId}, draft {DraftId}.", workspaceId, draftId);
        }
    }

    private async Task PublishLiveAsync(
        Guid workspaceId,
        string name,
        Guid? projectId = null,
        Guid? shortId = null,
        string? status = null,
        CancellationToken ct = default)
    {
        if (liveEvents is null) return;
        await liveEvents.PublishWorkspaceEventAsync(
            workspaceId,
            name,
            projectId: projectId,
            shortId: shortId,
            status: status,
            ct: ct).ConfigureAwait(false);
    }

    private static Dictionary<string, (int StartMs, int EndMs)> ComputeCumulativeSceneOffsets(
        IReadOnlyList<VideoSceneDto> scenes,
        int maxDurationMs)
    {
        var result = new Dictionary<string, (int StartMs, int EndMs)>(StringComparer.Ordinal);
        var nonNullCount = Math.Max(1, scenes.Count(s => s is not null));
        var defaultSlice = Math.Max(1_000, maxDurationMs / nonNullCount);
        var cursor = 0;

        foreach (var scene in scenes)
        {
            if (scene is null || string.IsNullOrWhiteSpace(scene.SceneId)) continue;
            var duration = scene.EstimatedDurationMs is > 0 ? scene.EstimatedDurationMs.Value : defaultSlice;
            var start = Math.Clamp(cursor, 0, Math.Max(0, maxDurationMs - 1));
            var end = Math.Clamp(cursor + duration, start + 1, maxDurationMs);
            result[scene.SceneId] = (start, end);
            cursor += duration;
        }

        return result;
    }

    private static (int StartMs, int EndMs) ResolveUploadedVideoRange(
        IReadOnlyList<VideoSceneDto> scenes,
        IReadOnlyDictionary<string, (int StartMs, int EndMs)> cumulativeOffsets,
        int? projectDurationMs)
    {
        var explicitRanges = new List<(int StartMs, int EndMs)>();
        foreach (var scene in scenes)
        {
            if (TryReadSourceSegment(scene, out var segment))
                explicitRanges.Add(segment);
        }

        int startMs;
        int endMs;
        if (explicitRanges.Count > 0)
        {
            startMs = explicitRanges.Min(r => r.StartMs);
            endMs = explicitRanges.Max(r => r.EndMs);
            if (projectDurationMs is { } limit && limit > 0)
            {
                startMs = Math.Clamp(startMs, 0, Math.Max(0, limit - 1));
                endMs = Math.Clamp(endMs, startMs + 1, limit);
            }
            return (startMs, endMs);
        }

        var maxDuration = projectDurationMs is > 0
            ? projectDurationMs.Value
            : VideoStoryboardGenerator.DefaultUploadedVideoDurationMs;
        var fallbackRanges = scenes
            .Where(s => cumulativeOffsets.ContainsKey(s.SceneId))
            .Select(s => cumulativeOffsets[s.SceneId])
            .ToList();
        if (fallbackRanges.Count == 0)
            return (0, maxDuration);

        startMs = Math.Clamp(fallbackRanges.Min(r => r.StartMs), 0, Math.Max(0, maxDuration - 1));
        endMs = Math.Clamp(fallbackRanges.Max(r => r.EndMs), startMs + 1, maxDuration);
        return (startMs, endMs);
    }

    private static bool TryReadSourceSegment(VideoSceneDto scene, out (int StartMs, int EndMs) range)
    {
        range = default;
        if (scene.Layers is null) return false;
        foreach (var layer in scene.Layers)
        {
            if (layer is null
                || !string.Equals(layer.Kind, VideoStoryboardGenerator.SourceSegmentLayerKind, StringComparison.OrdinalIgnoreCase)
                || layer.Props is not { ValueKind: JsonValueKind.Object } props)
            {
                continue;
            }

            if (TryGetIntProperty(props, "startMs", out var startMs)
                && TryGetIntProperty(props, "endMs", out var endMs)
                && startMs >= 0
                && endMs > startMs)
            {
                range = (startMs, endMs);
                return true;
            }
        }

        return false;
    }

    private static bool TryGetIntProperty(JsonElement obj, string name, out int value)
    {
        value = 0;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)
                && prop.Value.ValueKind == JsonValueKind.Number
                && prop.Value.TryGetInt32(out value))
            {
                return true;
            }
        }
        return false;
    }

    private static Result<IReadOnlyList<IReadOnlyList<VideoSceneDto>>> ResolveSceneGroups(
        VideoStoryboardDto storyboard,
        IReadOnlyList<IReadOnlyList<string>>? requestedGroups)
    {
        var sceneById = new Dictionary<string, VideoSceneDto>(StringComparer.Ordinal);
        foreach (var scene in storyboard.Scenes)
        {
            if (scene is null) continue;
            if (string.IsNullOrWhiteSpace(scene.SceneId))
                return Fail<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>("Storyboard contains a scene with a missing sceneId.", VideoFailureCodes.InvalidRequest);
            if (!sceneById.TryAdd(scene.SceneId, scene))
                return Fail<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>($"Storyboard contains duplicate sceneId '{scene.SceneId}'.", VideoFailureCodes.InvalidRequest);
        }

        var groups = new List<IReadOnlyList<VideoSceneDto>>();

        if (requestedGroups is { Count: > 0 })
        {
            foreach (var rawGroup in requestedGroups)
            {
                if (rawGroup is null || rawGroup.Count == 0)
                    return Fail<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>("Each requested Short scene group must name at least one scene.", VideoFailureCodes.InvalidRequest);

                var resolved = new List<VideoSceneDto>(rawGroup.Count);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var sceneId in rawGroup)
                {
                    if (string.IsNullOrWhiteSpace(sceneId) || !sceneById.TryGetValue(sceneId.Trim(), out var scene))
                        return Fail<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>($"Storyboard scene '{sceneId}' does not exist.", VideoFailureCodes.InvalidRequest);
                    if (seen.Add(scene.SceneId))
                        resolved.Add(scene);
                }

                groups.Add(resolved);
            }

            return Result<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>.Success(groups);
        }

        // Auto-group contiguous shortCandidate runs in storyboard order without ever cropping 16:9 video.
        var current = new List<VideoSceneDto>();
        foreach (var scene in storyboard.Scenes)
        {
            if (scene is null) continue;
            if (scene.ShortCandidate)
            {
                current.Add(scene);
            }
            else if (current.Count > 0)
            {
                groups.Add(current);
                current = [];
            }
        }
        if (current.Count > 0)
            groups.Add(current);

        if (groups.Count > 0)
            return Result<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>.Success(groups);

        // Fallback if a manual storyboard omitted shortCandidate flags: pick non-intro/non-outro scenes.
        var contentScenes = storyboard.Scenes
            .Where(s => s is not null && s.VisualPreset is not (VideoVisualPresets.LogoIntro or VideoVisualPresets.CtaOutro))
            .ToList();
        var fallback = contentScenes.Count > 0
            ? contentScenes
            : storyboard.Scenes.Where(s => s is not null).ToList();
        if (fallback.Count == 0)
            return Fail<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>("Storyboard must contain at least one scene before planning Shorts.", VideoFailureCodes.InvalidRequest);

        groups.Add(fallback);
        return Result<IReadOnlyList<IReadOnlyList<VideoSceneDto>>>.Success(groups);
    }

    private static Result<IReadOnlyList<string>> NormalizeTargetPlatforms(IReadOnlyList<string>? requested)
    {
        if (requested is null || requested.Count == 0)
            return Result<IReadOnlyList<string>>.Success(DefaultShortDraftPlatforms);

        var normalized = new List<string>(requested.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in requested)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return Fail<IReadOnlyList<string>>("Target platforms cannot contain blank values.", VideoFailureCodes.InvalidRequest);

            var platform = SocialAccountPlatforms.Network(raw.Trim().ToLowerInvariant());
            if (!SupportedShortDraftPlatforms.Contains(platform))
                return Fail<IReadOnlyList<string>>($"Short drafts support linkedin, facebook, instagram, and google_business; got '{raw}'.", VideoFailureCodes.InvalidRequest);

            if (seen.Add(platform))
                normalized.Add(platform);
        }

        return Result<IReadOnlyList<string>>.Success(normalized);
    }

    private static string ResolveHookText(IReadOnlyList<VideoSceneDto> scenes)
    {
        var hook = scenes.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.ShortHookHint))?.ShortHookHint
            ?? scenes.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s.TitleOverlay))?.TitleOverlay
            ?? scenes[0].ChapterTitle;
        return hook.Trim();
    }

    private static string BuildYouTubeDescription(VideoProjectDto project, VideoStoryboardDto? storyboard)
    {
        var sbDesc = TrimOrNull(storyboard?.Description);
        var parts = new List<string>();
        if (sbDesc is not null)
        {
            parts.Add(EnsureFullSentence(sbDesc));
        }
        else
        {
            parts.Add(EnsureFullSentence($"{project.SourceTitle.Trim()} walkthrough for small businesses."));
        }

        if (!string.IsNullOrWhiteSpace(project.SourceUrl))
            parts.Add($"Learn more: {project.SourceUrl.Trim()}");

        return string.Join("\n\n", parts);
    }

    private static string AppendFacebookPlainTextUrl(string bodyText, string videoId)
    {
        var cleanBody = StripUrls(bodyText).TrimEnd();
        var plainWatch = $"youtube.com/watch?v={videoId}";
        if (cleanBody.Contains(plainWatch, StringComparison.OrdinalIgnoreCase))
            return cleanBody;
        return string.IsNullOrEmpty(cleanBody)
            ? $"Watch the full video at {plainWatch}."
            : $"{cleanBody}\n\nWatch the full video at {plainWatch}.";
    }

    private static string StripUrls(string text)
    {
        var cleaned = BareUrlPattern().Replace(text, "").Trim();
        return MultiSpacePattern().Replace(cleaned, " ").Trim();
    }

    private static string EnsureFullSentence(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0) return trimmed;
        return trimmed[^1] is '.' or '!' or '?' ? trimmed : $"{trimmed}.";
    }

    private static string? NormalizeYouTubeWatchUrl(string? idOrUrl)
    {
        if (string.IsNullOrWhiteSpace(idOrUrl)) return null;
        var videoId = ExtractYouTubeVideoId(idOrUrl);
        return videoId is null ? null : $"https://www.youtube.com/watch?v={Uri.EscapeDataString(videoId)}";
    }

    private static string? ExtractYouTubeVideoId(string idOrUrl)
    {
        var trimmed = idOrUrl.Trim();
        if (trimmed.Length == 0 || trimmed.Any(char.IsWhiteSpace) || trimmed.Any(char.IsControl))
            return null;

        if (!trimmed.Contains('/', StringComparison.Ordinal) && !trimmed.Contains('?', StringComparison.Ordinal))
            return YouTubeIdPattern().IsMatch(trimmed) ? trimmed : null;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return null;

        if (uri.Host.EndsWith("youtu.be", StringComparison.OrdinalIgnoreCase))
        {
            var seg = uri.AbsolutePath.Trim('/');
            return YouTubeIdPattern().IsMatch(seg) ? seg : null;
        }

        if (uri.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase))
        {
            if (uri.AbsolutePath.StartsWith("/shorts/", StringComparison.OrdinalIgnoreCase))
            {
                var seg = uri.AbsolutePath["/shorts/".Length..].Trim('/');
                return YouTubeIdPattern().IsMatch(seg) ? seg : null;
            }

            var query = uri.Query.TrimStart('?');
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0 && string.Equals(pair[..eq], "v", StringComparison.OrdinalIgnoreCase))
                {
                    var val = Uri.UnescapeDataString(pair[(eq + 1)..]);
                    return YouTubeIdPattern().IsMatch(val) ? val : null;
                }
            }
        }

        return null;
    }

    private static string FormatCopyBlockers(CopyValidationReport report)
    {
        var msg = string.Join(" ", report.Violations
            .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
            .Select(v => v.Message)
            .Distinct(StringComparer.Ordinal));
        return string.IsNullOrWhiteSpace(msg) ? "Draft copy failed Brand Brain guardrail check." : msg;
    }

    private static string ClampText(string text, int maxLength) =>
        text.Length <= maxLength ? text : text[..maxLength].TrimEnd();

    private static string? TrimOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Result<T> Fail<T>(string error, string code) => Result<T>.Failure(error, code);

    private static Result<T> DemoRefusal<T>() =>
        Result<T>.Failure(
            "Demo workspaces are preview-only and cannot enqueue renders or create publishing drafts.",
            VideoFailureCodes.DemoPreviewOnly);

    [GeneratedRegex(@"\b(?:https?://|www\.)\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareUrlPattern();

    [GeneratedRegex(@"[ \t]{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpacePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{4,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex YouTubeIdPattern();
}
