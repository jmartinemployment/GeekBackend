using System.Collections.Concurrent;
using GeekApplication.Interfaces.Video;
using GeekApplication.Models.Video;
using GeekApplication.Results;
using Microsoft.Extensions.Logging;

namespace GeekAPI.Services.Video;

/// <summary>
/// Process-wide per-workspace gate preventing concurrent requests for a demo workspace from seeding
/// duplicate sample projects, storyboards, or Shorts.
/// </summary>
public sealed class DemoVideoSeedGate
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<Guid, string> _completed = new();

    public bool IsCompleted(Guid workspaceId) => _completed.ContainsKey(workspaceId);

    public bool IsCompleted(Guid workspaceId, string fingerprint) =>
        _completed.TryGetValue(workspaceId, out var recorded)
        && string.Equals(recorded, fingerprint, StringComparison.Ordinal);

    public void MarkCompleted(Guid workspaceId, string fingerprint = "") => _completed[workspaceId] = fingerprint;

    public void ClearCompleted(Guid workspaceId) => _completed.TryRemove(workspaceId, out _);

    public async Task<IDisposable> AcquireAsync(Guid workspaceId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                gate.Release();
        }
    }
}

/// <summary>
/// Idempotently seeds a preview-only demo workspace with a neutral white-label tenant brand (if missing),
/// one <c>demo_preview_only</c> sample project, a grounded 4-scene storyboard validated by
/// <see cref="VideoGuardrailValidator"/>, and two native 9:16 sample Shorts. Never inserts a <c>render_jobs</c> row.
/// </summary>
public sealed class VideoDemoWorkspaceSeeder(
    IVideoRepositoryClient repo,
    VideoGuardrailValidator validator,
    VideoDemoSampleOptions? samples = null,
    DemoVideoSeedGate? gate = null,
    TimeProvider? clock = null,
    ILogger<VideoDemoWorkspaceSeeder>? logger = null)
{
    public const string SampleSourcePageId = "demo-sample-tool-overview";
    public const string SampleProjectTitle = "Automated Lead Intake Workflow for Small Businesses";
    public const string SampleSourceUrl = "https://demo.example.com/tools/automated-lead-intake";
    public const string DefaultDemoAppName = "Signal Studio Demo";
    public const string DefaultDemoFooterText = "Preview workspace for small businesses exploring automated video workflows.";
    public const int SampleProjectDurationMs = 185_000;
    public const int SampleShortOneDurationMs = 42_000;
    public const int SampleShortTwoDurationMs = 38_000;

    private readonly VideoDemoSampleOptions _samples = samples ?? VideoDemoSampleOptions.Empty;
    private readonly DemoVideoSeedGate _gate = gate ?? new DemoVideoSeedGate();
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<Result<VideoProjectDto>> EnsureSeededAsync(
        Guid workspaceId,
        Guid? userId = null,
        CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty)
            return Result<VideoProjectDto>.Failure("A workspace id is required.", VideoFailureCodes.InvalidRequest);

        var fingerprint = SampleFingerprint();

        if (_gate.IsCompleted(workspaceId, fingerprint))
        {
            var fastCheck = await repo.ListProjectsAsync(workspaceId, status: null, ct).ConfigureAwait(false);
            if (!fastCheck.IsSuccess)
            {
                return Result<VideoProjectDto>.Failure(
                    fastCheck.Error ?? "Existing demo projects could not be loaded.",
                    fastCheck.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }

            if (FindSampleProject(fastCheck.Value!) is { } alreadySeeded
                && !NeedsProjectMediaReconciliation(alreadySeeded))
            {
                return Result<VideoProjectDto>.Success(alreadySeeded);
            }

            _gate.ClearCompleted(workspaceId);
        }

        using var lease = await _gate.AcquireAsync(workspaceId, ct).ConfigureAwait(false);

        var doubleCheck = await repo.ListProjectsAsync(workspaceId, status: null, ct).ConfigureAwait(false);
        if (!doubleCheck.IsSuccess)
        {
            return Result<VideoProjectDto>.Failure(
                doubleCheck.Error ?? "Existing demo projects could not be loaded.",
                doubleCheck.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        await EnsureDefaultBrandAsync(workspaceId, ct).ConfigureAwait(false);

        VideoProjectDto project;
        if (FindSampleProject(doubleCheck.Value!) is { } existing)
        {
            project = existing;
            if (NeedsProjectMediaReconciliation(project))
            {
                var updatedProjectResult = await repo.UpdateProjectAsync(
                    workspaceId,
                    project.Id,
                    new UpdateVideoProjectCommand(
                        ExpectedVersion: project.Version,
                        LongFormMediaId: _samples.LongFormMediaId,
                        ThumbnailMediaId: _samples.ThumbnailMediaId),
                    ct).ConfigureAwait(false);

                if (!updatedProjectResult.IsSuccess)
                {
                    return Result<VideoProjectDto>.Failure(
                        updatedProjectResult.Error ?? "Sample demo project media could not be updated.",
                        updatedProjectResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
                }

                project = updatedProjectResult.Value!;
            }
        }
        else
        {
            var createdProjectResult = await repo.CreateProjectAsync(
                workspaceId,
                new CreateVideoProjectCommand(
                    SourceType: VideoSourceTypes.SitePage,
                    SourceTitle: SampleProjectTitle,
                    ContentAngle: VideoContentAngles.ToolOverview,
                    SourcePageId: SampleSourcePageId,
                    SourceUrl: SampleSourceUrl,
                    CreatedByUserId: userId,
                    LongFormMediaId: _samples.LongFormMediaId,
                    DurationMs: SampleProjectDurationMs,
                    Status: VideoProjectStatuses.DemoPreviewOnly,
                    ThumbnailMediaId: _samples.ThumbnailMediaId),
                ct).ConfigureAwait(false);

            if (!createdProjectResult.IsSuccess)
            {
                return Result<VideoProjectDto>.Failure(
                    createdProjectResult.Error ?? "Sample demo project could not be created.",
                    createdProjectResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }

            project = createdProjectResult.Value!;
        }

        var existingStoryboard = await repo.GetStoryboardAsync(workspaceId, project.Id, ct).ConfigureAwait(false);
        if (!existingStoryboard.IsSuccess)
        {
            if (existingStoryboard.ErrorCode != VideoFailureCodes.NotFound)
            {
                return Result<VideoProjectDto>.Failure(
                    existingStoryboard.Error ?? "Sample demo storyboard could not be checked.",
                    existingStoryboard.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }

            var scenes = BuildSampleScenes();
            IReadOnlyList<string> tags =
            [
                "lead intake",
                "small businesses",
                "workflow automation",
                "operations",
            ];

            var candidate = new VideoStoryboardDto(
                Id: Guid.Empty,
                WorkspaceId: workspaceId,
                VideoProjectId: project.Id,
                Title: SampleProjectTitle,
                Description: "See how small businesses capture inbound inquiries, qualify leads automatically, and route every request into a clear daily queue without manual spreadsheet work.",
                Tags: tags,
                VoiceId: VideoBrandRules.DefaultVoiceId,
                CanvasColor: VideoBrandRules.DefaultCanvasColor,
                AspectRatio: VideoAspectRatios.Landscape16x9,
                Fps: VideoBrandRules.DefaultFps,
                Scenes: scenes,
                GuardrailReport: GuardrailReportDto.Empty,
                Version: 0,
                UpdatedAt: _clock.GetUtcNow());

            var guardrailResult = await validator.ValidateForWorkspaceAsync(workspaceId, candidate, ct).ConfigureAwait(false);
            if (!guardrailResult.IsSuccess)
            {
                return Result<VideoProjectDto>.Failure(
                    guardrailResult.Error ?? "Sample demo storyboard could not be validated.",
                    guardrailResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }

            var storyboardResult = await repo.UpsertStoryboardAsync(
                workspaceId,
                project.Id,
                new UpsertVideoStoryboardCommand(
                    ExpectedVersion: 0,
                    Title: candidate.Title,
                    Description: candidate.Description,
                    Tags: candidate.Tags,
                    VoiceId: candidate.VoiceId,
                    CanvasColor: candidate.CanvasColor,
                    AspectRatio: candidate.AspectRatio,
                    Fps: candidate.Fps,
                    Scenes: candidate.Scenes,
                    GuardrailReport: guardrailResult.Value,
                    ProjectStatus: VideoProjectStatuses.DemoPreviewOnly),
                ct).ConfigureAwait(false);

            if (!storyboardResult.IsSuccess)
            {
                return Result<VideoProjectDto>.Failure(
                    storyboardResult.Error ?? "Sample demo storyboard could not be saved.",
                    storyboardResult.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }
        }

        var existingShorts = await repo.ListShortsAsync(workspaceId, project.Id, ct).ConfigureAwait(false);
        if (!existingShorts.IsSuccess)
        {
            return Result<VideoProjectDto>.Failure(
                existingShorts.Error ?? "Sample demo Shorts could not be checked.",
                existingShorts.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
        }

        var currentShorts = existingShorts.Value!.ToList();
        var existingShortTitles = currentShorts
            .Select(s => s.Title.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var shortStatus = _samples.ShortMediaId is not null
            ? VideoShortStatuses.Rendered
            : VideoShortStatuses.Planned;

        var shortCommands = new[]
        {
            new CreateVideoShortCommand(
                Title: "Capture Every Inbound Lead Automatically",
                HookText: "Stop losing inbound leads between email threads and spreadsheets.",
                SourceMode: VideoShortSourceModes.NativeScenes,
                SceneIds: ["scene_02"],
                CropMode: VideoShortCropModes.NativeVertical,
                CaptionStyle: "word_highlight",
                CtaText: "Watch the full workflow walkthrough for small businesses.",
                OutputMediaId: _samples.ShortMediaId,
                DurationMs: SampleShortOneDurationMs,
                Status: shortStatus),
            new CreateVideoShortCommand(
                Title: "Reply to New Leads in Minutes",
                HookText: "Manual follow up costs small businesses their best prospects.",
                SourceMode: VideoShortSourceModes.NativeScenes,
                SceneIds: ["scene_03"],
                CropMode: VideoShortCropModes.NativeVertical,
                CaptionStyle: "word_highlight",
                CtaText: "See the full step by step intake workflow.",
                OutputMediaId: _samples.ShortMediaId,
                DurationMs: SampleShortTwoDurationMs,
                Status: shortStatus),
        };

        var seededShortTitles = shortCommands
            .Select(c => c.Title.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var shortCmd in shortCommands)
        {
            if (existingShortTitles.Contains(shortCmd.Title.Trim()))
                continue;

            var createdShort = await repo.CreateShortAsync(workspaceId, project.Id, shortCmd, ct).ConfigureAwait(false);
            if (!createdShort.IsSuccess)
            {
                return Result<VideoProjectDto>.Failure(
                    createdShort.Error ?? "Sample demo Short could not be created.",
                    createdShort.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
            }

            currentShorts.Add(createdShort.Value!);
            existingShortTitles.Add(shortCmd.Title.Trim());
        }

        if (_samples.ShortMediaId is { } configuredShortMediaId
            && !currentShorts.Any(s => s.OutputMediaId == configuredShortMediaId))
        {
            var targets = currentShorts
                .Where(s => seededShortTitles.Contains(s.Title.Trim()))
                .ToList();
            if (targets.Count == 0)
                targets = currentShorts;

            foreach (var existingShort in targets)
            {
                var updatedShort = await repo.UpdateShortAsync(
                    workspaceId,
                    project.Id,
                    existingShort.Id,
                    new UpdateVideoShortCommand(
                        Status: VideoShortStatuses.Rendered,
                        ExpectedUpdatedAt: existingShort.UpdatedAt,
                        OutputMediaId: configuredShortMediaId),
                    ct).ConfigureAwait(false);
                if (!updatedShort.IsSuccess)
                {
                    return Result<VideoProjectDto>.Failure(
                        updatedShort.Error ?? "Sample demo Short media could not be updated.",
                        updatedShort.ErrorCode ?? VideoFailureCodes.StoreUnavailable);
                }
            }
        }

        _gate.MarkCompleted(workspaceId, fingerprint);
        return Result<VideoProjectDto>.Success(project);
    }

    private string SampleFingerprint() =>
        $"{_samples.SampleWorkspaceId:D}|{_samples.LongFormMediaId:D}|{_samples.ShortMediaId:D}|{_samples.ThumbnailMediaId:D}";

    private bool NeedsProjectMediaReconciliation(VideoProjectDto project) =>
        (_samples.LongFormMediaId is { } longFormId && project.LongFormMediaId != longFormId)
        || (_samples.ThumbnailMediaId is { } thumbId && project.ThumbnailMediaId != thumbId);

    private async Task EnsureDefaultBrandAsync(Guid workspaceId, CancellationToken ct)
    {
        var existingBrand = await repo.GetBrandAsync(workspaceId, ct).ConfigureAwait(false);
        if (existingBrand.IsSuccess)
            return;

        if (existingBrand.ErrorCode != VideoFailureCodes.NotFound)
        {
            logger?.LogWarning(
                "Skipping default demo brand seed for workspace {WorkspaceId} because brand lookup returned {Code}: {Error}",
                workspaceId,
                existingBrand.ErrorCode,
                existingBrand.Error);
            return;
        }

        var slug = $"demo-studio-{workspaceId.ToString("N")[..8]}";
        var upserted = await repo.UpsertBrandAsync(
            workspaceId,
            new UpsertTenantBrandCommand(
                Slug: slug,
                AppName: DefaultDemoAppName,
                CustomDomain: null,
                ThemeTokens: new ThemeTokensDto(
                    CanvasColor: VideoBrandRules.DefaultCanvasColor,
                    AccentColor: VideoBrandRules.DefaultAccentColor,
                    AccentHoverColor: "#a82e02",
                    HeadingFont: "Inter",
                    BodyFont: "Inter",
                    FooterText: DefaultDemoFooterText),
                DefaultVoiceId: VideoBrandRules.DefaultVoiceId,
                DefaultFps: VideoBrandRules.DefaultFps,
                DefaultResolution: VideoBrandRules.DefaultResolution),
            ct).ConfigureAwait(false);

        if (!upserted.IsSuccess)
        {
            logger?.LogWarning(
                "Default demo brand seed returned {Code} for workspace {WorkspaceId}: {Error}",
                upserted.ErrorCode,
                workspaceId,
                upserted.Error);
        }
    }

    private static VideoProjectDto? FindSampleProject(IReadOnlyList<VideoProjectDto> projects) =>
        projects.FirstOrDefault(p =>
            string.Equals(p.SourcePageId, SampleSourcePageId, StringComparison.Ordinal)
            || string.Equals(p.Status, VideoProjectStatuses.DemoPreviewOnly, StringComparison.Ordinal));

    private static IReadOnlyList<VideoSceneDto> BuildSampleScenes() =>
    [
        new VideoSceneDto(
            SceneId: "scene_01",
            ChapterTitle: "Why Manual Lead Intake Slows Teams Down",
            NarrationText: "Every missed inquiry costs small businesses real revenue. When requests arrive across email, phone calls, and web forms, manual follow up breaks down during busy hours.",
            VisualPreset: VideoVisualPresets.LogoIntro,
            TitleOverlay: "Automated Lead Intake",
            ShortCandidate: false,
            EstimatedDurationMs: 25_000),
        new VideoSceneDto(
            SceneId: "scene_02",
            ChapterTitle: "Instant Intake and Routing",
            NarrationText: "An automated intake workflow collects every form submission and message in one place. It tags each inquiry by service type, checks business hours, and sends a clear confirmation right away.",
            VisualPreset: VideoVisualPresets.FeatureCallout,
            TitleOverlay: "Capture Every Inquiry Automatically",
            ShortCandidate: true,
            ShortHookHint: "Capture every inbound inquiry in one clean queue.",
            EstimatedDurationMs: 60_000),
        new VideoSceneDto(
            SceneId: "scene_03",
            ChapterTitle: "Manual Tracking Versus Automated Follow Up",
            NarrationText: "Teams using manual spreadsheets often wait hours to reply to new leads. With structured routing and instant reminders, small businesses answer prospects in minutes while keeping every detail accurate.",
            VisualPreset: VideoVisualPresets.ComparisonCard,
            TitleOverlay: "Faster Response Times",
            ShortCandidate: true,
            ShortHookHint: "Compare manual spreadsheets with automated response times.",
            EstimatedDurationMs: 60_000),
        new VideoSceneDto(
            SceneId: "scene_04",
            ChapterTitle: "Next Steps for Your Team",
            NarrationText: "Start by connecting your highest volume contact form to a single shared queue. Review your response times after one week and expand the workflow to additional channels.",
            VisualPreset: VideoVisualPresets.CtaOutro,
            TitleOverlay: "Start With One Intake Workflow",
            ShortCandidate: false,
            EstimatedDurationMs: 40_000),
    ];
}
