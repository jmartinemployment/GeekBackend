using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Controllers.Video;
using GeekRepository.Data;
using GeekRepository.Infrastructure.Video;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GeekBackend.Tests.Video;

/// <summary>
/// Sprint 6 Task 1 (Stories 6.1, 6.2, 6.4): comprehensive security and seeding test suite for
/// preview-only demo workspaces (<c>workspace.demo == true</c> and <c>demo@geekatyourspot.com</c>).
/// </summary>
public sealed class VideoDemoSecurityTests
{
    private static readonly Guid DemoWorkspaceId = Guid.Parse("dddddddd-0000-0000-0000-000000000601");
    private static readonly Guid NonDemoWorkspaceId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000602");
    private static readonly Guid SampleOwnerWorkspaceId = Guid.Parse("55555555-0000-0000-0000-000000000603");
    private static readonly Guid DemoUserId = Guid.Parse("11111111-0000-0000-0000-000000000604");
    private static readonly Guid RegularUserId = Guid.Parse("22222222-0000-0000-0000-000000000605");

    private static readonly Guid SampleLongFormMediaId = Guid.Parse("33333333-0000-0000-0000-000000000611");
    private static readonly Guid SampleShortMediaId = Guid.Parse("33333333-0000-0000-0000-000000000612");
    private static readonly Guid SampleThumbnailMediaId = Guid.Parse("33333333-0000-0000-0000-000000000613");
    private static readonly DateTimeOffset FixedNow = new(2026, 4, 20, 15, 0, 0, TimeSpan.Zero);

    private static readonly ECDsa SigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string SigningKeyBase64 = Convert.ToBase64String(SigningKey.ExportPkcs8PrivateKey());
    private static readonly ECDsaSecurityKey PublicKey = new(ECDsa.Create(SigningKey.ExportParameters(false)));

    private static VideoDemoSampleOptions SampleOptions(int dailyLimit = 5) => new(
        SampleWorkspaceId: SampleOwnerWorkspaceId,
        LongFormMediaId: SampleLongFormMediaId,
        ShortMediaId: SampleShortMediaId,
        ThumbnailMediaId: SampleThumbnailMediaId,
        DailyStoryboardLimit: dailyLimit);

    private static RepurposingMediaSettings ConfiguredMedia(string url = "https://media.studio.test") =>
        RepurposingMediaSettings.From(
            name => name switch
            {
                RepurposingMediaSettings.UrlVariable => url,
                RepurposingMediaSettings.ApiKeyVariable => "media-internal-key",
                RepurposingMediaSettings.SigningKeyVariable => SigningKeyBase64,
                _ => null,
            },
            () => [RepurposingMediaSettings.Caller]);

    private static ClaimsPrincipal PrincipalOf(Guid userId, string? email = null)
    {
        var claims = new List<Claim>
        {
            new("sub", userId.ToString("D")),
            new("scope", VideoAuthConstants.ManageScope),
        };
        if (!string.IsNullOrWhiteSpace(email))
            claims.Add(new Claim("email", email));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static JsonElement JsonOf(ObjectResult result) =>
        JsonSerializer.SerializeToElement(result.Value);

    private static string? CodeOf(ObjectResult result) =>
        JsonOf(result).TryGetProperty("code", out var prop) ? prop.GetString() : null;

    // ----- 1. Repository support for optional seeded project & Short fields -----

    [Fact]
    public async Task VideoProjectsRepoController_honors_optional_seed_fields_and_validates_bounds()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<VideoDbContext>().UseInMemoryDatabase(dbName).Options;

        await using var db = new VideoDbContext(options, VideoTenant.For(DemoWorkspaceId));
        var controller = new VideoProjectsRepoController(db, VideoTenant.For(DemoWorkspaceId));

        var badProjectStatus = await controller.CreateProject(
            new CreateVideoProjectCommand(
                VideoSourceTypes.SitePage,
                "Bad Status",
                Status: "not_a_real_status"),
            CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badProjectStatus);

        var createdProjectRes = await controller.CreateProject(
            new CreateVideoProjectCommand(
                VideoSourceTypes.SitePage,
                VideoDemoWorkspaceSeeder.SampleProjectTitle,
                VideoContentAngles.ToolOverview,
                SourcePageId: VideoDemoWorkspaceSeeder.SampleSourcePageId,
                LongFormMediaId: SampleLongFormMediaId,
                DurationMs: 185_000,
                Status: VideoProjectStatuses.DemoPreviewOnly,
                ThumbnailMediaId: SampleThumbnailMediaId),
            CancellationToken.None);

        var createdProject = Assert.IsType<VideoProjectDto>(Assert.IsType<CreatedResult>(createdProjectRes).Value);
        Assert.Equal(VideoProjectStatuses.DemoPreviewOnly, createdProject.Status);
        Assert.Equal(SampleThumbnailMediaId, createdProject.ThumbnailMediaId);
        Assert.Equal(SampleLongFormMediaId, createdProject.LongFormMediaId);

        var badShortDuration = await controller.CreateShort(
            createdProject.Id,
            new CreateVideoShortCommand("Bad Short", DurationMs: -5),
            CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badShortDuration);

        var badShortStatus = await controller.CreateShort(
            createdProject.Id,
            new CreateVideoShortCommand("Bad Short Status", Status: "bogus"),
            CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badShortStatus);

        var createdShortRes = await controller.CreateShort(
            createdProject.Id,
            new CreateVideoShortCommand(
                Title: "Seeded Short",
                HookText: "Quick intake overview.",
                SourceMode: VideoShortSourceModes.NativeScenes,
                SceneIds: ["scene_02"],
                CropMode: VideoShortCropModes.NativeVertical,
                OutputMediaId: SampleShortMediaId,
                DurationMs: 42_000,
                Status: VideoShortStatuses.Rendered),
            CancellationToken.None);

        var createdShort = Assert.IsType<VideoShortDto>(Assert.IsType<CreatedResult>(createdShortRes).Value);
        Assert.Equal(SampleShortMediaId, createdShort.OutputMediaId);
        Assert.Equal(VideoShortStatuses.Rendered, createdShort.Status);
        Assert.Equal(0, createdShort.StartMs);
        Assert.Equal(42_000, createdShort.EndMs);

        var badUpdateOutput = await controller.UpdateShort(
            createdProject.Id,
            createdShort.Id,
            new UpdateVideoShortCommand(OutputMediaId: Guid.Empty),
            CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(badUpdateOutput);

        var rotatedShortMediaId = Guid.NewGuid();
        var updatedShortRes = await controller.UpdateShort(
            createdProject.Id,
            createdShort.Id,
            new UpdateVideoShortCommand(
                Status: VideoShortStatuses.Rendered,
                ExpectedUpdatedAt: createdShort.UpdatedAt,
                OutputMediaId: rotatedShortMediaId),
            CancellationToken.None);
        var updatedShort = Assert.IsType<VideoShortDto>(Assert.IsType<OkObjectResult>(updatedShortRes).Value);
        Assert.Equal(rotatedShortMediaId, updatedShort.OutputMediaId);
        Assert.Equal(VideoShortStatuses.Rendered, updatedShort.Status);
    }

    // ----- 2. Idempotent & concurrent demo seeding (0 render_jobs rows) -----

    [Fact]
    public async Task Seeder_is_idempotent_under_concurrency_creates_grounded_storyboard_2_shorts_and_0_render_jobs()
    {
        var repo = new InMemoryVideoRepo();
        var validator = new VideoGuardrailValidator();
        var samples = SampleOptions();
        var gate = new DemoVideoSeedGate();
        var seeder = new VideoDemoWorkspaceSeeder(repo, validator, samples, gate, new FakeTimeProvider(FixedNow));

        var results = await Task.WhenAll(
            Enumerable.Range(0, 8).Select(_ => seeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None)));

        Assert.All(results, r => Assert.True(r.IsSuccess, r.Error));
        var firstProjectId = results[0].Value!.Id;
        Assert.All(results, r => Assert.Equal(firstProjectId, r.Value!.Id));

        var projects = (await repo.ListProjectsAsync(DemoWorkspaceId, null, CancellationToken.None)).Value!;
        var project = Assert.Single(projects);
        Assert.Equal(VideoDemoWorkspaceSeeder.SampleSourcePageId, project.SourcePageId);
        Assert.Equal(VideoDemoWorkspaceSeeder.SampleProjectTitle, project.SourceTitle);
        Assert.Equal(VideoProjectStatuses.DemoPreviewOnly, project.Status);
        Assert.Equal(185_000, project.DurationMs);
        Assert.Equal(SampleLongFormMediaId, project.LongFormMediaId);
        Assert.Equal(SampleThumbnailMediaId, project.ThumbnailMediaId);

        var storyboard = (await repo.GetStoryboardAsync(DemoWorkspaceId, project.Id, CancellationToken.None)).Value!;
        Assert.Equal(4, storyboard.Scenes.Count);
        Assert.True(storyboard.GuardrailReport.Passed);
        Assert.Equal(0, storyboard.GuardrailReport.ErrorCount);
        var serializedBoard = JsonSerializer.Serialize(storyboard);
        Assert.DoesNotContain("\u2014", serializedBoard, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2013", serializedBoard, StringComparison.Ordinal);
        Assert.DoesNotContain("SMB", serializedBoard, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Geek", serializedBoard, StringComparison.OrdinalIgnoreCase);

        var shorts = (await repo.ListShortsAsync(DemoWorkspaceId, project.Id, CancellationToken.None)).Value!;
        Assert.Equal(2, shorts.Count);
        Assert.All(shorts, s =>
        {
            Assert.Equal(VideoShortSourceModes.NativeScenes, s.SourceMode);
            Assert.Equal(VideoShortCropModes.NativeVertical, s.CropMode);
            Assert.Equal(SampleShortMediaId, s.OutputMediaId);
            Assert.Equal(VideoShortStatuses.Rendered, s.Status);
        });
        Assert.Equal(42_000, shorts[0].EndMs);
        Assert.Equal(38_000, shorts[1].EndMs);

        var brand = (await repo.GetBrandAsync(DemoWorkspaceId, CancellationToken.None)).Value!;
        Assert.Equal(VideoDemoWorkspaceSeeder.DefaultDemoAppName, brand.AppName);
        Assert.Null(brand.CustomDomain);

        // Zero render_jobs rows must ever be inserted during demo seeding.
        var jobs = (await repo.ListRenderJobsAsync(DemoWorkspaceId, null, CancellationToken.None)).Value!;
        Assert.Empty(jobs);
        Assert.Equal(0, repo.EnqueueRenderJobCalls);
    }

    [Fact]
    public async Task Seeder_recovers_from_partial_storyboard_and_short_failures_without_duplicates_and_serializes_initial_seed()
    {
        var repo = new InMemoryVideoRepo
        {
            FailStoryboardUpsertCount = 1,
            FailSecondShortCreateCount = 1,
        };
        var validator = new VideoGuardrailValidator();
        var samples = SampleOptions();
        var gate = new DemoVideoSeedGate();
        var seeder = new VideoDemoWorkspaceSeeder(repo, validator, samples, gate, new FakeTimeProvider(FixedNow));

        // Attempt 1: project created, storyboard upsert fails transiently.
        var attempt1 = await seeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None);
        Assert.False(attempt1.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, attempt1.ErrorCode);
        Assert.False(gate.IsCompleted(DemoWorkspaceId));
        var projectsAfter1 = (await repo.ListProjectsAsync(DemoWorkspaceId, null, CancellationToken.None)).Value!;
        var projectId = Assert.Single(projectsAfter1).Id;
        Assert.False((await repo.GetStoryboardAsync(DemoWorkspaceId, projectId, CancellationToken.None)).IsSuccess);

        // Attempt 2: reuses existing project, saves storyboard, creates Short #1, then Short #2 fails transiently.
        var attempt2 = await seeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None);
        Assert.False(attempt2.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, attempt2.ErrorCode);
        Assert.False(gate.IsCompleted(DemoWorkspaceId));
        Assert.Single((await repo.ListProjectsAsync(DemoWorkspaceId, null, CancellationToken.None)).Value!);
        Assert.True((await repo.GetStoryboardAsync(DemoWorkspaceId, projectId, CancellationToken.None)).IsSuccess);
        Assert.Single((await repo.ListShortsAsync(DemoWorkspaceId, projectId, CancellationToken.None)).Value!);

        // Attempt 3: repairs only missing Short #2 without duplicating Short #1, then marks completed.
        var attempt3 = await seeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None);
        Assert.True(attempt3.IsSuccess, attempt3.Error);
        Assert.Equal(projectId, attempt3.Value!.Id);
        Assert.True(gate.IsCompleted(DemoWorkspaceId));

        var finalProjects = (await repo.ListProjectsAsync(DemoWorkspaceId, null, CancellationToken.None)).Value!;
        Assert.Single(finalProjects);
        var finalBoard = (await repo.GetStoryboardAsync(DemoWorkspaceId, projectId, CancellationToken.None)).Value!;
        Assert.Equal(4, finalBoard.Scenes.Count);
        var finalShorts = (await repo.ListShortsAsync(DemoWorkspaceId, projectId, CancellationToken.None)).Value!;
        Assert.Equal(2, finalShorts.Count);
        Assert.Equal(2, finalShorts.Select(s => s.Title).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(0, repo.EnqueueRenderJobCalls);

        // If the sample project is later deleted, the next EnsureSeededAsync clears completion and re-seeds cleanly.
        await repo.DeleteProjectAsync(DemoWorkspaceId, projectId, CancellationToken.None);
        var reseeded = await seeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None);
        Assert.True(reseeded.IsSuccess, reseeded.Error);
        Assert.NotEqual(projectId, reseeded.Value!.Id);
        Assert.True((await repo.GetStoryboardAsync(DemoWorkspaceId, reseeded.Value.Id, CancellationToken.None)).IsSuccess);
        Assert.Equal(2, (await repo.ListShortsAsync(DemoWorkspaceId, reseeded.Value.Id, CancellationToken.None)).Value!.Count);
        Assert.Equal(0, repo.EnqueueRenderJobCalls);
    }

    [Fact]
    public async Task Seeder_never_overwrites_existing_brand_and_marks_shorts_planned_when_sample_short_not_configured()
    {
        var repo = new InMemoryVideoRepo();
        await repo.UpsertBrandAsync(
            DemoWorkspaceId,
            new UpsertTenantBrandCommand(
                Slug: "custom-demo-brand",
                AppName: "Prospect Custom Studio",
                ThemeTokens: new ThemeTokensDto(CanvasColor: "#112233", AccentColor: "#445566")),
            CancellationToken.None);

        var seeder = new VideoDemoWorkspaceSeeder(
            repo,
            new VideoGuardrailValidator(),
            VideoDemoSampleOptions.Empty,
            new DemoVideoSeedGate(),
            new FakeTimeProvider(FixedNow));

        var seeded = await seeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None);
        Assert.True(seeded.IsSuccess);

        var brand = (await repo.GetBrandAsync(DemoWorkspaceId, CancellationToken.None)).Value!;
        Assert.Equal("Prospect Custom Studio", brand.AppName);
        Assert.Equal("custom-demo-brand", brand.Slug);

        var shorts = (await repo.ListShortsAsync(DemoWorkspaceId, seeded.Value!.Id, CancellationToken.None)).Value!;
        Assert.Equal(2, shorts.Count);
        Assert.All(shorts, s =>
        {
            Assert.Null(s.OutputMediaId);
            Assert.Equal(VideoShortStatuses.Planned, s.Status);
        });
    }

    // ----- 3. Exhaustive demo endpoint refusals for BOTH workspace.Demo == true AND DemoSignIn email -----

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task All_restricted_endpoints_return_403_demo_preview_only_and_never_queue_jobs_or_mint_tokens(
        bool workspaceDemoFlag,
        bool demoSignInEmail)
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var samples = SampleOptions();
        var mediaSettings = ConfiguredMedia();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);
        var validator = new VideoGuardrailValidator();
        var rateLimiter = new VideoDemoRateLimiter(clock, samples.DailyStoryboardLimit);
        var seeder = new VideoDemoWorkspaceSeeder(repo, validator, samples, new DemoVideoSeedGate(), clock);
        var renderService = new VideoRenderJobService(repo, validator, uploadTokenSigner: signer, mediaSettings: mediaSettings, clock: clock, demoSamples: samples);
        var shortsService = new VideoShortsService(repo, drafts: null, renderJobService: renderService, guardrailValidator: validator, clock: clock);
        var visualGenerator = new VideoVisualGenerator(repo, guardrailValidator: validator, clock: clock);

        var workspaceId = workspaceDemoFlag ? DemoWorkspaceId : NonDemoWorkspaceId;
        var userId = workspaceDemoFlag ? DemoUserId : RegularUserId;
        var email = demoSignInEmail ? DemoSignIn.Email : "operator@example.com";
        var wsStore = new StubWorkspaceStore(
            new Workspace(workspaceId, userId, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, workspaceDemoFlag));

        var seededProject = (await seeder.EnsureSeededAsync(workspaceId, userId, CancellationToken.None)).Value!;
        var seededShort = (await repo.ListShortsAsync(workspaceId, seededProject.Id, CancellationToken.None)).Value![0];

        var projectsController = new VideoProjectsController(
            repo,
            wsStore,
            renderJobService: renderService,
            shortsService: shortsService,
            visualGenerator: visualGenerator,
            uploadTokenSigner: signer,
            mediaSettings: mediaSettings,
            clock: clock,
            demoSeeder: seeder,
            demoSamples: samples,
            demoRateLimiter: rateLimiter)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(userId, email) },
            },
        };

        var brandController = new VideoBrandController(
            repo,
            wsStore,
            uploadTokenSigner: signer,
            mediaSettings: mediaSettings)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(userId, email) },
            },
        };

        // 1. Render Long-Form -> 403 demo_preview_only + sampleMediaId & sampleThumbnailMediaId
        var renderRes = Assert.IsType<ObjectResult>(await projectsController.Render(seededProject.Id, null, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, renderRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(renderRes));
        Assert.Equal(SampleLongFormMediaId.ToString("D"), JsonOf(renderRes).GetProperty("sampleMediaId").GetString());
        Assert.Equal(SampleThumbnailMediaId.ToString("D"), JsonOf(renderRes).GetProperty("sampleThumbnailMediaId").GetString());

        // 2. Render Short -> 403 demo_preview_only + sampleMediaId (Short) & sampleThumbnailMediaId
        var renderShortRes = Assert.IsType<ObjectResult>(await projectsController.RenderShort(seededProject.Id, seededShort.Id, null, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, renderShortRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(renderShortRes));
        Assert.Equal(SampleShortMediaId.ToString("D"), JsonOf(renderShortRes).GetProperty("sampleMediaId").GetString());
        Assert.Equal(SampleThumbnailMediaId.ToString("D"), JsonOf(renderShortRes).GetProperty("sampleThumbnailMediaId").GetString());

        // 3. ReExport -> 403 demo_preview_only + sampleMediaId (Long-Form)
        var reExportRes = Assert.IsType<ObjectResult>(await projectsController.ReExport(seededProject.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, reExportRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(reExportRes));
        Assert.Equal(SampleLongFormMediaId.ToString("D"), JsonOf(reExportRes).GetProperty("sampleMediaId").GetString());

        // 4. MintProjectUploadToken -> 403 demo_preview_only
        var projUploadRes = Assert.IsType<ObjectResult>(await projectsController.MintProjectUploadToken(
            new VideoProjectsController.ProjectUploadTokenRequest("video/mp4", "raw.mp4"), CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, projUploadRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(projUploadRes));

        // 5. MintBrandUploadToken -> 403 demo_preview_only
        var brandUploadRes = Assert.IsType<ObjectResult>(await brandController.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest("image/png", "logo.png"), CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, brandUploadRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(brandUploadRes));

        // 6. GenerateSceneVisual -> 403 demo_preview_only
        var sceneVisualRes = Assert.IsType<ObjectResult>(await projectsController.GenerateSceneVisual(seededProject.Id, "scene_01", CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, sceneVisualRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(sceneVisualRes));

        // 7. GenerateThumbnail -> 403 demo_preview_only
        var thumbRes = Assert.IsType<ObjectResult>(await projectsController.GenerateThumbnail(seededProject.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, thumbRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(thumbRes));

        // 8. CreateYouTubeDraft -> 403 demo_preview_only
        var ytDraftRes = Assert.IsType<ObjectResult>(await projectsController.CreateYouTubeDraft(
            seededProject.Id,
            new VideoProjectsController.CreateYouTubeDraftHttpRequest("unlisted", false, false),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, ytDraftRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(ytDraftRes));

        // 9. CreateShortDrafts -> 403 demo_preview_only
        var shortDraftsRes = Assert.IsType<ObjectResult>(await projectsController.CreateShortDrafts(
            seededProject.Id,
            seededShort.Id,
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, shortDraftsRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(shortDraftsRes));

        // 10. CreateProject with LongFormMediaId -> 403 demo_preview_only
        var createWithMediaRes = Assert.IsType<ObjectResult>(await projectsController.CreateProject(
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Uploaded Demo Attempt",
                LongFormMediaId: Guid.NewGuid()),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, createWithMediaRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(createWithMediaRes));

        // 11. UpdateProject spoofing media / local path / YouTube / status -> 403 demo_preview_only
        var spoofUpdates = new[]
        {
            new UpdateVideoProjectCommand(seededProject.Version, LongFormMediaId: Guid.NewGuid()),
            new UpdateVideoProjectCommand(seededProject.Version, ThumbnailMediaId: Guid.NewGuid()),
            new UpdateVideoProjectCommand(seededProject.Version, LocalProjectPath: "/tmp/p.concat"),
            new UpdateVideoProjectCommand(seededProject.Version, YouTubeDraftId: Guid.NewGuid()),
            new UpdateVideoProjectCommand(seededProject.Version, YouTubePostId: Guid.NewGuid()),
            new UpdateVideoProjectCommand(seededProject.Version, YouTubeUrl: "https://youtube.com/watch?v=123"),
            new UpdateVideoProjectCommand(seededProject.Version, Status: VideoProjectStatuses.Rendered),
        };
        foreach (var spoof in spoofUpdates)
        {
            var spoofRes = Assert.IsType<ObjectResult>(await projectsController.UpdateProject(seededProject.Id, spoof, CancellationToken.None));
            Assert.Equal(StatusCodes.Status403Forbidden, spoofRes.StatusCode);
            Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(spoofRes));
        }

        // 12. UpsertStoryboard spoofing ProjectStatus -> 403 demo_preview_only
        var boardSpoofRes = Assert.IsType<ObjectResult>(await projectsController.UpsertStoryboard(
            seededProject.Id,
            new UpsertVideoStoryboardCommand(1, "Spoofed", "Body.", ProjectStatus: VideoProjectStatuses.Rendered),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, boardSpoofRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(boardSpoofRes));

        // 13. UpsertBrand with CustomDomain -> 403 demo_preview_only
        var domainRes = Assert.IsType<ObjectResult>(await brandController.UpsertBrand(
            new UpsertTenantBrandCommand(
                Slug: "demo-custom",
                AppName: "Hijack Studio",
                CustomDomain: "video.hijack.example"),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, domainRes.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(domainRes));

        // Zero render_jobs rows must exist across all attempts.
        Assert.Equal(0, repo.EnqueueRenderJobCalls);
        Assert.Empty((await repo.ListRenderJobsAsync(workspaceId, null, CancellationToken.None)).Value!);
    }

    // ----- 4. Public CreateProject sanitizes Status/ThumbnailMediaId & Demo brand customization works -----

    [Fact]
    public async Task CreateProject_strips_untrusted_status_and_thumbnail_and_demo_brand_customization_succeeds_without_custom_domain()
    {
        var repo = new InMemoryVideoRepo();
        var wsStore = new StubWorkspaceStore(
            new Workspace(DemoWorkspaceId, DemoUserId, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: true));

        var projectsController = new VideoProjectsController(repo, wsStore)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(DemoUserId, DemoSignIn.Email) },
            },
        };

        var createdRes = Assert.IsType<CreatedResult>(await projectsController.CreateProject(
            new CreateVideoProjectCommand(
                VideoSourceTypes.Script,
                "Prospect Script Test",
                Status: VideoProjectStatuses.Rendered,
                ThumbnailMediaId: Guid.NewGuid()),
            CancellationToken.None));
        var created = Assert.IsType<VideoProjectDto>(createdRes.Value);
        Assert.Equal(VideoProjectStatuses.Draft, created.Status);
        Assert.Null(created.ThumbnailMediaId);

        // Non-demo workspaces must also have untrusted Status and ThumbnailMediaId stripped to null.
        var nonDemoStore = new StubWorkspaceStore(
            new Workspace(NonDemoWorkspaceId, RegularUserId, "Production Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: false));
        var nonDemoController = new VideoProjectsController(repo, nonDemoStore)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(RegularUserId, "owner@acme.test") },
            },
        };
        var nonDemoCreatedRes = Assert.IsType<CreatedResult>(await nonDemoController.CreateProject(
            new CreateVideoProjectCommand(
                VideoSourceTypes.Script,
                "Production Script Test",
                Status: VideoProjectStatuses.DemoPreviewOnly,
                ThumbnailMediaId: Guid.NewGuid()),
            CancellationToken.None));
        var nonDemoCreated = Assert.IsType<VideoProjectDto>(nonDemoCreatedRes.Value);
        Assert.Equal(VideoProjectStatuses.Draft, nonDemoCreated.Status);
        Assert.Null(nonDemoCreated.ThumbnailMediaId);

        // Non-demo workspace hitting a demo_preview_only project refusal must never receive sampleMediaId.
        var seededNonDemoPreview = (await repo.CreateProjectAsync(
            NonDemoWorkspaceId,
            new CreateVideoProjectCommand(
                VideoSourceTypes.Script,
                "Legacy Preview Project",
                Status: VideoProjectStatuses.DemoPreviewOnly),
            CancellationToken.None)).Value!;
        var nonDemoRenderController = new VideoProjectsController(
            repo,
            nonDemoStore,
            renderJobService: new VideoRenderJobService(repo, new VideoGuardrailValidator()),
            demoSamples: SampleOptions())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(RegularUserId, "owner@acme.test") },
            },
        };
        var nonDemoRenderRefusal = Assert.IsType<ObjectResult>(await nonDemoRenderController.Render(seededNonDemoPreview.Id, null, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, nonDemoRenderRefusal.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(nonDemoRenderRefusal));
        Assert.False(JsonOf(nonDemoRenderRefusal).TryGetProperty("sampleMediaId", out _));
        Assert.False(JsonOf(nonDemoRenderRefusal).TryGetProperty("sampleThumbnailMediaId", out _));

        // VideoShortsService.RenderShortAsync fails closed with demo_preview_only even when renderJobService is null.
        var shortsWithoutRender = new VideoShortsService(repo, drafts: null, renderJobService: null);
        var nullRenderRefusal = await shortsWithoutRender.RenderShortAsync(DemoWorkspaceId, created.Id, Guid.NewGuid(), isDemo: true, ct: CancellationToken.None);
        Assert.False(nullRenderRefusal.IsSuccess);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, nullRenderRefusal.ErrorCode);

        var brandController = new VideoBrandController(repo, wsStore)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(DemoUserId, DemoSignIn.Email) },
            },
        };

        var brandRes = Assert.IsType<OkObjectResult>(await brandController.UpsertBrand(
            new UpsertTenantBrandCommand(
                Slug: "northstar-demo",
                AppName: "Northstar Video Preview",
                CustomDomain: null,
                ThemeTokens: new ThemeTokensDto(
                    CanvasColor: "#14213d",
                    AccentColor: "#fca311",
                    AccentHoverColor: "#d9880b",
                    HeadingFont: "Plus Jakarta Sans",
                    BodyFont: "Inter",
                    FooterText: "Custom footer for small businesses."),
                DefaultVoiceId: "af_bella",
                DefaultFps: 30,
                DefaultResolution: "1920x1080"),
            CancellationToken.None));

        var savedBrand = Assert.IsType<TenantBrandDto>(brandRes.Value);
        Assert.Equal("Northstar Video Preview", savedBrand.AppName);
        Assert.Equal("#14213d", savedBrand.ThemeTokens.CanvasColor);
        Assert.Equal("af_bella", savedBrand.DefaultVoiceId);
        Assert.Equal(30, savedBrand.DefaultFps);
        Assert.Null(savedBrand.CustomDomain);
    }

    // ----- 5. Daily storyboard rate limiter (5/day, 6th returns 429, next UTC day resets) + demo_preview_only preserved -----

    [Fact]
    public async Task Daily_storyboard_rate_limit_enforces_5_per_utc_day_tracks_remaining_in_demo_status_and_preserves_demo_preview_only()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var samples = SampleOptions(dailyLimit: 5);
        var rateLimiter = new VideoDemoRateLimiter(clock, samples.DailyStoryboardLimit);
        var validator = new VideoGuardrailValidator();
        var seeder = new VideoDemoWorkspaceSeeder(repo, validator, samples, new DemoVideoSeedGate(), clock);
        var generator = new VideoStoryboardGenerator(
            repo,
            validator,
            rateLimiter: rateLimiter,
            clock: clock);

        var wsStore = new StubWorkspaceStore(
            new Workspace(DemoWorkspaceId, DemoUserId, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: true));

        var controller = new VideoProjectsController(
            repo,
            wsStore,
            storyboardGenerator: generator,
            clock: clock,
            demoSeeder: seeder,
            demoSamples: samples,
            demoRateLimiter: rateLimiter)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(DemoUserId, DemoSignIn.Email) },
            },
        };

        // Initial GET /api/geek-video/demo/status seeds workspace and reports 5 remaining.
        var initialStatus = Assert.IsType<VideoDemoStatusDto>(
            Assert.IsType<OkObjectResult>(await controller.GetDemoStatus(CancellationToken.None)).Value);
        Assert.True(initialStatus.IsDemo);
        Assert.Equal(5, initialStatus.DailyStoryboardLimit);
        Assert.Equal(5, initialStatus.RemainingStoryboardsToday);
        Assert.NotNull(initialStatus.SampleProjectId);
        Assert.Equal(SampleLongFormMediaId, initialStatus.SampleLongFormMediaId);
        Assert.Equal(SampleShortMediaId, initialStatus.SampleShortMediaId);
        Assert.Equal(SampleThumbnailMediaId, initialStatus.SampleThumbnailMediaId);

        // Create a script project with demo_preview_only status to verify regeneration preserves demo_preview_only.
        var scriptProject = (await repo.CreateProjectAsync(
            DemoWorkspaceId,
            new CreateVideoProjectCommand(
                VideoSourceTypes.Script,
                "Daily Quota Script",
                Status: VideoProjectStatuses.DemoPreviewOnly),
            CancellationToken.None)).Value!;

        var scriptBody = new GenerateStoryboardCommand(
            ScriptText: "Small businesses save hours every week by automating routine intake tasks. Connect one web form and review clean summaries each morning.");

        for (var i = 1; i <= 5; i++)
        {
            var genRes = Assert.IsType<OkObjectResult>(await controller.GenerateStoryboard(scriptProject.Id, scriptBody, CancellationToken.None));
            Assert.IsType<VideoStoryboardDto>(genRes.Value);

            var statusNow = Assert.IsType<VideoDemoStatusDto>(
                Assert.IsType<OkObjectResult>(await controller.GetDemoStatus(CancellationToken.None)).Value);
            Assert.Equal(5 - i, statusNow.RemainingStoryboardsToday);
        }

        // Project status stayed demo_preview_only instead of downgrading to storyboard_ready.
        var afterRegen = (await repo.GetProjectAsync(DemoWorkspaceId, scriptProject.Id, CancellationToken.None)).Value!;
        Assert.Equal(VideoProjectStatuses.DemoPreviewOnly, afterRegen.Status);

        // 6th call same UTC day -> 429 rate_limited.
        var sixthRes = Assert.IsType<ObjectResult>(await controller.GenerateStoryboard(scriptProject.Id, scriptBody, CancellationToken.None));
        Assert.Equal(StatusCodes.Status429TooManyRequests, sixthRes.StatusCode);
        Assert.Equal(VideoFailureCodes.RateLimited, CodeOf(sixthRes));

        // Advance to next UTC day -> resets cleanly to 5.
        clock.Advance(TimeSpan.FromHours(12));
        var nextDayStatus = Assert.IsType<VideoDemoStatusDto>(
            Assert.IsType<OkObjectResult>(await controller.GetDemoStatus(CancellationToken.None)).Value);
        Assert.Equal(5, nextDayStatus.RemainingStoryboardsToday);

        var seventhRes = Assert.IsType<OkObjectResult>(await controller.GenerateStoryboard(scriptProject.Id, scriptBody, CancellationToken.None));
        Assert.IsType<VideoStoryboardDto>(seventhRes.Value);
    }

    [Fact]
    public async Task DemoStatus_for_non_demo_workspace_returns_isDemo_false_and_never_seeds()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var samples = SampleOptions();
        var seeder = new VideoDemoWorkspaceSeeder(repo, new VideoGuardrailValidator(), samples, new DemoVideoSeedGate(), clock);
        var wsStore = new StubWorkspaceStore(
            new Workspace(NonDemoWorkspaceId, RegularUserId, "Production Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: false));

        var controller = new VideoProjectsController(
            repo,
            wsStore,
            clock: clock,
            demoSeeder: seeder,
            demoSamples: samples,
            demoRateLimiter: new VideoDemoRateLimiter(clock, samples.DailyStoryboardLimit))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(RegularUserId, "owner@acme.test") },
            },
        };

        var status = Assert.IsType<VideoDemoStatusDto>(
            Assert.IsType<OkObjectResult>(await controller.GetDemoStatus(CancellationToken.None)).Value);
        Assert.False(status.IsDemo);
        Assert.Equal(0, status.DailyStoryboardLimit);
        Assert.Equal(0, status.RemainingStoryboardsToday);
        Assert.Null(status.SampleProjectId);
        Assert.Null(status.SampleLongFormMediaId);
        Assert.Null(status.SampleShortMediaId);
        Assert.Null(status.SampleThumbnailMediaId);

        var listed = Assert.IsType<List<VideoProjectDto>>(
            Assert.IsType<OkObjectResult>(await controller.ListProjects(null, CancellationToken.None)).Value);
        Assert.Empty(listed);
    }

    // ----- 6. GetMediaFetchUrlAsync sample media signing & isolation -----

    [Fact]
    public async Task GetMediaFetchUrlAsync_signs_allowlisted_sample_media_with_sample_workspace_for_demo_only_and_refuses_unowned()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var samples = SampleOptions();
        var mediaSettings = ConfiguredMedia();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);
        var seeder = new VideoDemoWorkspaceSeeder(repo, new VideoGuardrailValidator(), samples, new DemoVideoSeedGate(), clock);
        var renderService = new VideoRenderJobService(
            repo,
            new VideoGuardrailValidator(),
            uploadTokenSigner: signer,
            mediaSettings: mediaSettings,
            clock: clock,
            demoSamples: samples);

        // Before seeding, demo workspace does NOT own SampleLongFormMediaId -> 404 even though it's in SampleOptions.
        var unownedDemo = await renderService.GetMediaFetchUrlAsync(DemoWorkspaceId, SampleLongFormMediaId, isDemo: true, CancellationToken.None);
        Assert.False(unownedDemo.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotFound, unownedDemo.ErrorCode);

        // Seed demo workspace so it owns SampleLongFormMediaId, SampleShortMediaId, SampleThumbnailMediaId.
        var seeded = await seeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None);
        Assert.True(seeded.IsSuccess);

        var demoUrl = await renderService.GetMediaFetchUrlAsync(DemoWorkspaceId, SampleLongFormMediaId, isDemo: true, CancellationToken.None);
        Assert.True(demoUrl.IsSuccess);
        Assert.Equal(SampleOwnerWorkspaceId.ToString("D"), await ExtractSignedWorkspaceClaimAsync(demoUrl.Value!.Url, FixedNow));

        // Non-demo workspace cannot access SampleOwnerWorkspaceId when it doesn't own the media -> 404.
        var nonDemoUnowned = await renderService.GetMediaFetchUrlAsync(NonDemoWorkspaceId, SampleLongFormMediaId, isDemo: false, CancellationToken.None);
        Assert.False(nonDemoUnowned.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotFound, nonDemoUnowned.ErrorCode);

        // Even if a non-demo workspace somehow referenced the same GUID, signing ALWAYS uses NonDemoWorkspaceId, NEVER SampleOwnerWorkspaceId.
        await repo.CreateProjectAsync(
            NonDemoWorkspaceId,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Regular Video",
                LongFormMediaId: SampleLongFormMediaId),
            CancellationToken.None);
        var nonDemoOwned = await renderService.GetMediaFetchUrlAsync(NonDemoWorkspaceId, SampleLongFormMediaId, isDemo: false, CancellationToken.None);
        Assert.True(nonDemoOwned.IsSuccess);
        Assert.Equal(NonDemoWorkspaceId.ToString("D"), await ExtractSignedWorkspaceClaimAsync(nonDemoOwned.Value!.Url, FixedNow));

        // Demo workspace requesting a non-sample media ID returns 404 when unowned, and signs with DemoWorkspaceId (never SampleOwnerWorkspaceId) when owned.
        var nonSampleMediaId = Guid.NewGuid();
        var demoUnownedNonSample = await renderService.GetMediaFetchUrlAsync(DemoWorkspaceId, nonSampleMediaId, isDemo: true, CancellationToken.None);
        Assert.False(demoUnownedNonSample.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotFound, demoUnownedNonSample.ErrorCode);

        await repo.CreateProjectAsync(
            DemoWorkspaceId,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Demo Owned Non Sample",
                LongFormMediaId: nonSampleMediaId),
            CancellationToken.None);
        var demoOwnedNonSample = await renderService.GetMediaFetchUrlAsync(DemoWorkspaceId, nonSampleMediaId, isDemo: true, CancellationToken.None);
        Assert.True(demoOwnedNonSample.IsSuccess);
        Assert.Equal(DemoWorkspaceId.ToString("D"), await ExtractSignedWorkspaceClaimAsync(demoOwnedNonSample.Value!.Url, FixedNow));

        // VideoProjectsController.GetMediaUrl passes isDemo: true for DemoSignIn (workspace.Demo == false, demo@geekatyourspot.com).
        var signInWsStore = new StubWorkspaceStore(
            new Workspace(NonDemoWorkspaceId, RegularUserId, "SignIn Demo WS", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: false));
        var signInController = new VideoProjectsController(
            repo,
            signInWsStore,
            renderJobService: renderService,
            demoSamples: samples)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(RegularUserId, DemoSignIn.Email) },
            },
        };
        var signInUrlRes = Assert.IsType<OkObjectResult>(await signInController.GetMediaUrl(SampleLongFormMediaId, CancellationToken.None));
        var signInUrlView = Assert.IsType<VideoRenderJobService.MediaFetchUrlView>(signInUrlRes.Value);
        Assert.Equal(SampleOwnerWorkspaceId.ToString("D"), await ExtractSignedWorkspaceClaimAsync(signInUrlView.Url, FixedNow));
    }

    // ----- 7. End-to-end PostSendWork demo security test (video_long_form & short_video) -----

    [Theory]
    [InlineData(PostPlatforms.YouTube, SocialAccountPlatforms.YouTube, PostTypes.VideoLongForm)]
    [InlineData(PostPlatforms.LinkedIn, SocialAccountPlatforms.LinkedInOrganization, PostTypes.ShortVideo)]
    public async Task PostSendWork_finishes_demo_video_posts_as_not_sent_with_zero_outbound_publisher_calls(
        string postPlatform,
        string accountPlatform,
        string postType)
    {
        var post = new Post(
            Id: Guid.NewGuid(),
            WorkspaceId: DemoWorkspaceId,
            DraftId: Guid.NewGuid(),
            Platform: postPlatform,
            PostType: postType,
            Title: "Automated Lead Intake Workflow for Small Businesses",
            BodyText: "Clean walkthrough for small businesses.",
            MediaId: SampleLongFormMediaId,
            CarouselSlides: null,
            Hashtags: null,
            PlatformPostId: null,
            Status: PostStatuses.Scheduled,
            ScheduledFor: FixedNow.AddMinutes(5),
            PublishedAt: null,
            ErrorMessage: null,
            CreatedAt: FixedNow,
            UpdatedAt: FixedNow,
            AccountId: Guid.NewGuid());

        var account = new SocialAccountTokens(
            post.AccountId!.Value,
            DemoWorkspaceId,
            accountPlatform,
            "demo-channel-1",
            "Demo Channel",
            false,
            "sealed-access",
            null,
            FixedNow.AddDays(30),
            null,
            SocialAccountStatuses.Connected,
            null,
            FixedNow,
            FixedNow);

        var sendingStore = new FakePostSendingStore(post, account);
        var notifier = new FakePublishingNotifier();
        var publisher = new RecordingPublisher(accountPlatform, postType);
        var wsStore = new StubWorkspaceStore(
            new Workspace(DemoWorkspaceId, DemoUserId, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: true));

        var services = new ServiceCollection();
        services.AddScoped<IPostSendingStore>(_ => sendingStore);
        services.AddScoped<IPublishingNotifier>(_ => notifier);
        services.AddScoped<IWorkspaceStore>(_ => wsStore);
        services.AddScoped<IMediaStaging>(_ => new NoopMediaStaging());

        await using var provider = services.BuildServiceProvider();
        var sender = new PostSendWork(
            provider.GetRequiredService<IServiceScopeFactory>(),
            new PostPublishers([publisher]),
            NullLogger<PostSendWork>.Instance);

        var released = await sender.ReleaseAsync(post);

        Assert.True(released.IsSuccess);
        Assert.Equal(PostStatuses.NotSent, released.Value!.Status);
        Assert.Equal(PostStatuses.NotSent, sendingStore.LastFinish?.Status);
        Assert.Equal(0, publisher.PublishCalls);
        Assert.Contains(notifier.Updates, u => u.PostId == post.Id && u.Status == PostStatuses.NotSent);
    }

    // ----- 8. DI registration & VideoDemoSampleOptions parsing -----

    [Fact]
    public void AddVideoServices_registers_demo_seeder_options_and_rate_limiter_cleanly()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"{VideoDemoSampleOptions.ConfigSection}:SampleWorkspaceId"] = SampleOwnerWorkspaceId.ToString("D"),
                [$"{VideoDemoSampleOptions.ConfigSection}:LongFormMediaId"] = SampleLongFormMediaId.ToString("D"),
                [$"{VideoDemoSampleOptions.ConfigSection}:ShortMediaId"] = SampleShortMediaId.ToString("D"),
                [$"{VideoDemoSampleOptions.ConfigSection}:ThumbnailMediaId"] = SampleThumbnailMediaId.ToString("D"),
                [$"{VideoDemoSampleOptions.ConfigSection}:DailyStoryboardLimit"] = "7",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddSignalR();
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("https://repo.test"));
        services.AddVideoServices();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var opts = provider.GetRequiredService<VideoDemoSampleOptions>();
        Assert.Equal(SampleOwnerWorkspaceId, opts.SampleWorkspaceId);
        Assert.Equal(SampleLongFormMediaId, opts.LongFormMediaId);
        Assert.Equal(SampleShortMediaId, opts.ShortMediaId);
        Assert.Equal(SampleThumbnailMediaId, opts.ThumbnailMediaId);
        Assert.Equal(7, opts.DailyStoryboardLimit);
        Assert.True(opts.IsSampleMedia(SampleLongFormMediaId));
        Assert.False(opts.IsSampleMedia(Guid.NewGuid()));

        var limiter = provider.GetRequiredService<VideoDemoRateLimiter>();
        Assert.Equal(7, limiter.DailyLimit);
        Assert.Equal(7, limiter.Remaining(DemoWorkspaceId));

        Assert.NotNull(provider.GetRequiredService<DemoVideoSeedGate>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoDemoWorkspaceSeeder>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoRenderJobService>());
    }

    // ----- 9. Sprint 6 Final Review Fixes: delete protection, Short status/OutputMediaId guards, media reconciliation & cold GetBrand seeding -----

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Demo_delete_protects_sample_project_and_shorts_while_allowing_own_draft_deletion_and_failing_closed_on_store_errors(
        bool workspaceDemoFlag,
        bool demoSignInEmail)
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var samples = SampleOptions();
        var validator = new VideoGuardrailValidator();
        var seeder = new VideoDemoWorkspaceSeeder(repo, validator, samples, new DemoVideoSeedGate(), clock);
        var shortsService = new VideoShortsService(repo, guardrailValidator: validator, clock: clock);

        var workspaceId = workspaceDemoFlag ? DemoWorkspaceId : NonDemoWorkspaceId;
        var userId = workspaceDemoFlag ? DemoUserId : RegularUserId;
        var email = demoSignInEmail ? DemoSignIn.Email : "operator@example.com";
        var wsStore = new StubWorkspaceStore(
            new Workspace(workspaceId, userId, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, workspaceDemoFlag));

        var sampleProject = (await seeder.EnsureSeededAsync(workspaceId, userId, CancellationToken.None)).Value!;
        var sampleShort = (await repo.ListShortsAsync(workspaceId, sampleProject.Id, CancellationToken.None)).Value![0];

        var controller = new VideoProjectsController(
            repo,
            wsStore,
            shortsService: shortsService,
            clock: clock,
            demoSeeder: seeder,
            demoSamples: samples)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(userId, email) },
            },
        };

        // Sample project & its Shorts cannot be deleted -> 403 demo_preview_only.
        var delSampleProject = Assert.IsType<ObjectResult>(await controller.DeleteProject(sampleProject.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, delSampleProject.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(delSampleProject));
        Assert.True((await repo.GetProjectAsync(workspaceId, sampleProject.Id, CancellationToken.None)).IsSuccess);

        var delSampleShort = Assert.IsType<ObjectResult>(await controller.DeleteShort(sampleProject.Id, sampleShort.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, delSampleShort.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(delSampleShort));
        Assert.True((await repo.GetShortAsync(workspaceId, sampleProject.Id, sampleShort.Id, CancellationToken.None)).IsSuccess);

        // Missing project returns 404.
        var delMissingProject = Assert.IsType<ObjectResult>(await controller.DeleteProject(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, delMissingProject.StatusCode);
        var delMissingShort = Assert.IsType<ObjectResult>(await controller.DeleteShort(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, delMissingShort.StatusCode);

        // Demo user's own non-sample draft project and Short CAN still be deleted.
        var ownDraft = Assert.IsType<VideoProjectDto>(
            Assert.IsType<CreatedResult>(await controller.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.Script, "My Draft Script"),
                CancellationToken.None)).Value);
        var ownShort = (await repo.CreateShortAsync(
            workspaceId,
            ownDraft.Id,
            new CreateVideoShortCommand("My Draft Short", "Quick hook."),
            CancellationToken.None)).Value!;

        var delOwnShort = Assert.IsType<OkObjectResult>(await controller.DeleteShort(ownDraft.Id, ownShort.Id, CancellationToken.None));
        Assert.Equal(true, delOwnShort.Value);
        Assert.False((await repo.GetShortAsync(workspaceId, ownDraft.Id, ownShort.Id, CancellationToken.None)).IsSuccess);

        var delOwnProject = Assert.IsType<OkObjectResult>(await controller.DeleteProject(ownDraft.Id, CancellationToken.None));
        Assert.Equal(true, delOwnProject.Value);
        Assert.False((await repo.GetProjectAsync(workspaceId, ownDraft.Id, CancellationToken.None)).IsSuccess);

        // Store error during GetProjectAsync fails closed (503) instead of deleting.
        repo.FailNextGetProjectCount = 2;
        var failedProjectDel = Assert.IsType<ObjectResult>(await controller.DeleteProject(sampleProject.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, failedProjectDel.StatusCode);
        var failedShortDel = Assert.IsType<ObjectResult>(await controller.DeleteShort(sampleProject.Id, sampleShort.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, failedShortDel.StatusCode);
        Assert.True((await repo.GetProjectAsync(workspaceId, sampleProject.Id, CancellationToken.None)).IsSuccess);
    }

    [Fact]
    public async Task UpdateShort_refuses_status_mutation_on_demo_workspaces_and_strips_untrusted_output_media_id()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var validator = new VideoGuardrailValidator();
        var shortsService = new VideoShortsService(repo, guardrailValidator: validator, clock: clock);
        var wsStore = new StubWorkspaceStore(
            new Workspace(DemoWorkspaceId, DemoUserId, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: true));

        var project = (await repo.CreateProjectAsync(
            DemoWorkspaceId,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "Demo Script"),
            CancellationToken.None)).Value!;
        var shortDto = (await repo.CreateShortAsync(
            DemoWorkspaceId,
            project.Id,
            new CreateVideoShortCommand("Initial Short", "Initial hook."),
            CancellationToken.None)).Value!;

        var controller = new VideoProjectsController(
            repo,
            wsStore,
            shortsService: shortsService,
            clock: clock)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(DemoUserId, DemoSignIn.Email) },
            },
        };

        // Status mutation on demo workspace -> 403 demo_preview_only.
        var statusRefusal = Assert.IsType<ObjectResult>(await controller.UpdateShort(
            project.Id,
            shortDto.Id,
            new VideoProjectsController.UpdateShortRequest(Status: VideoShortStatuses.Rendered),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, statusRefusal.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, CodeOf(statusRefusal));

        // Normal copy edit succeeds and never sets OutputMediaId.
        var okEdit = Assert.IsType<OkObjectResult>(await controller.UpdateShort(
            project.Id,
            shortDto.Id,
            new VideoProjectsController.UpdateShortRequest(Title: "Updated Demo Short"),
            CancellationToken.None));
        var editedShort = Assert.IsType<VideoShortDto>(okEdit.Value);
        Assert.Equal("Updated Demo Short", editedShort.Title);
        Assert.Null(editedShort.OutputMediaId);

        // Even if VideoShortsService.UpdateShortAsync is called directly with an untrusted OutputMediaId, it strips OutputMediaId to null.
        var directResult = await shortsService.UpdateShortAsync(
            DemoWorkspaceId,
            project.Id,
            shortDto.Id,
            new UpdateVideoShortCommand(
                Title: "Stripped Media Attempt",
                OutputMediaId: Guid.NewGuid()),
            CancellationToken.None);
        Assert.True(directResult.IsSuccess, directResult.Error);
        Assert.Equal("Stripped Media Attempt", directResult.Value!.Title);
        Assert.Null(directResult.Value.OutputMediaId);
    }

    [Fact]
    public async Task Seeder_reconciles_existing_sample_project_and_shorts_when_sample_media_ids_are_added_or_rotated()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var validator = new VideoGuardrailValidator();
        var gate = new DemoVideoSeedGate();
        var mediaSettings = ConfiguredMedia();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);

        // Phase 1: Initial seed BEFORE GEEK_VIDEO_DEMO_* media IDs are configured.
        var initialSeeder = new VideoDemoWorkspaceSeeder(repo, validator, VideoDemoSampleOptions.Empty, gate, clock);
        var initialProject = (await initialSeeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None)).Value!;
        Assert.Null(initialProject.LongFormMediaId);
        Assert.Null(initialProject.ThumbnailMediaId);
        var initialShorts = (await repo.ListShortsAsync(DemoWorkspaceId, initialProject.Id, CancellationToken.None)).Value!;
        Assert.Equal(2, initialShorts.Count);
        Assert.All(initialShorts, s =>
        {
            Assert.Null(s.OutputMediaId);
            Assert.Equal(VideoShortStatuses.Planned, s.Status);
        });

        // Phase 2: Sample media IDs configured (even reusing the same gate -> fingerprint mismatch triggers reconciliation).
        var firstSamples = SampleOptions();
        var configuredSeeder = new VideoDemoWorkspaceSeeder(repo, validator, firstSamples, gate, clock);
        var reconciled1 = (await configuredSeeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None)).Value!;
        Assert.Equal(initialProject.Id, reconciled1.Id);
        Assert.Equal(SampleLongFormMediaId, reconciled1.LongFormMediaId);
        Assert.Equal(SampleThumbnailMediaId, reconciled1.ThumbnailMediaId);
        Assert.Single((await repo.ListProjectsAsync(DemoWorkspaceId, null, CancellationToken.None)).Value!);

        var shortsAfter1 = (await repo.ListShortsAsync(DemoWorkspaceId, initialProject.Id, CancellationToken.None)).Value!;
        Assert.Equal(2, shortsAfter1.Count);
        Assert.All(shortsAfter1, s =>
        {
            Assert.Equal(SampleShortMediaId, s.OutputMediaId);
            Assert.Equal(VideoShortStatuses.Rendered, s.Status);
        });

        // Phase 3: Rotate all three sample media IDs -> updates in-place with zero duplicates & GetMediaFetchUrlAsync succeeds.
        var rotatedLongId = Guid.Parse("77777777-0000-0000-0000-000000000701");
        var rotatedShortId = Guid.Parse("77777777-0000-0000-0000-000000000702");
        var rotatedThumbId = Guid.Parse("77777777-0000-0000-0000-000000000703");
        var rotatedSamples = new VideoDemoSampleOptions(
            SampleWorkspaceId: SampleOwnerWorkspaceId,
            LongFormMediaId: rotatedLongId,
            ShortMediaId: rotatedShortId,
            ThumbnailMediaId: rotatedThumbId,
            DailyStoryboardLimit: 5);

        var rotatedSeeder = new VideoDemoWorkspaceSeeder(repo, validator, rotatedSamples, gate, clock);
        var reconciled2 = (await rotatedSeeder.EnsureSeededAsync(DemoWorkspaceId, DemoUserId, CancellationToken.None)).Value!;
        Assert.Equal(initialProject.Id, reconciled2.Id);
        Assert.Equal(rotatedLongId, reconciled2.LongFormMediaId);
        Assert.Equal(rotatedThumbId, reconciled2.ThumbnailMediaId);
        Assert.Single((await repo.ListProjectsAsync(DemoWorkspaceId, null, CancellationToken.None)).Value!);

        var shortsAfter2 = (await repo.ListShortsAsync(DemoWorkspaceId, initialProject.Id, CancellationToken.None)).Value!;
        Assert.Equal(2, shortsAfter2.Count);
        Assert.All(shortsAfter2, s =>
        {
            Assert.Equal(rotatedShortId, s.OutputMediaId);
            Assert.Equal(VideoShortStatuses.Rendered, s.Status);
        });
        Assert.Equal(0, repo.EnqueueRenderJobCalls);

        var renderService = new VideoRenderJobService(
            repo,
            validator,
            uploadTokenSigner: signer,
            mediaSettings: mediaSettings,
            clock: clock,
            demoSamples: rotatedSamples);

        foreach (var mediaId in new[] { rotatedLongId, rotatedShortId, rotatedThumbId })
        {
            var fetch = await renderService.GetMediaFetchUrlAsync(DemoWorkspaceId, mediaId, isDemo: true, CancellationToken.None);
            Assert.True(fetch.IsSuccess, fetch.Error);
            Assert.Equal(SampleOwnerWorkspaceId.ToString("D"), await ExtractSignedWorkspaceClaimAsync(fetch.Value!.Url, FixedNow));
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task VideoBrandController_GetBrand_seeds_demo_workspace_on_cold_login_without_racing_GetDemoStatus(
        bool workspaceDemoFlag,
        bool demoSignInEmail)
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var seeder = new VideoDemoWorkspaceSeeder(repo, new VideoGuardrailValidator(), SampleOptions(), new DemoVideoSeedGate(), clock);

        var workspaceId = workspaceDemoFlag ? DemoWorkspaceId : NonDemoWorkspaceId;
        var userId = workspaceDemoFlag ? DemoUserId : RegularUserId;
        var email = demoSignInEmail ? DemoSignIn.Email : "operator@example.com";
        var wsStore = new StubWorkspaceStore(
            new Workspace(workspaceId, userId, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, workspaceDemoFlag));

        var brandController = new VideoBrandController(repo, wsStore, demoSeeder: seeder)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(userId, email) },
            },
        };

        var res = Assert.IsType<OkObjectResult>(await brandController.GetBrand(CancellationToken.None));
        var brand = Assert.IsType<TenantBrandDto>(res.Value);
        Assert.Equal(VideoDemoWorkspaceSeeder.DefaultDemoAppName, brand.AppName);
        Assert.Null(brand.CustomDomain);
        Assert.Single((await repo.ListProjectsAsync(workspaceId, null, CancellationToken.None)).Value!);
    }

    [Fact]
    public async Task VideoBrandController_GetBrand_does_not_seed_non_demo_workspace()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var seeder = new VideoDemoWorkspaceSeeder(repo, new VideoGuardrailValidator(), SampleOptions(), new DemoVideoSeedGate(), clock);
        var wsStore = new StubWorkspaceStore(
            new Workspace(NonDemoWorkspaceId, RegularUserId, "Production Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, Demo: false));

        var brandController = new VideoBrandController(repo, wsStore, demoSeeder: seeder)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(RegularUserId, "owner@acme.test") },
            },
        };

        var res = Assert.IsType<ObjectResult>(await brandController.GetBrand(CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, res.StatusCode);
        Assert.Empty((await repo.ListProjectsAsync(NonDemoWorkspaceId, null, CancellationToken.None)).Value!);
    }

    // ----- Helpers & Fakes -----

    private static async Task<string?> ExtractSignedWorkspaceClaimAsync(string fetchUrl, DateTimeOffset now)
    {
        var uri = new Uri(fetchUrl);
        Assert.StartsWith("/m/", uri.AbsolutePath, StringComparison.Ordinal);
        var token = uri.AbsolutePath["/m/".Length..];
        Assert.False(string.IsNullOrWhiteSpace(token));

        var validated = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(
            token!,
            new TokenValidationParameters
            {
                ValidIssuer = MediaUploadToken.Issuer,
                ValidAudience = MediaFetchToken.Audience,
                IssuerSigningKey = PublicKey,
                ValidAlgorithms = [MediaUploadToken.Algorithm],
                ClockSkew = TimeSpan.Zero,
                LifetimeValidator = (notBefore, expires, _, _) => notBefore <= now.UtcDateTime && now.UtcDateTime < expires,
            });
        Assert.True(validated.IsValid, validated.Exception?.Message);
        return validated.Claims.TryGetValue(MediaUploadToken.WorkspaceClaim, out var ws) ? ws?.ToString() : null;
    }

    private sealed class StubWorkspaceStore(params Workspace[] list) : IWorkspaceStore, IWorkspaceMemberStore
    {
        private readonly Dictionary<Guid, Workspace> _byId = list.ToDictionary(w => w.Id);
        private readonly Dictionary<Guid, Workspace> _byOwner = list.ToDictionary(w => w.OwnerUserId);

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(_byOwner.TryGetValue(ownerUserId, out var ws)
                ? Result<Workspace>.Success(ws)
                : Result<Workspace>.Failure("Workspace not found.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_byId.TryGetValue(workspaceId, out var ws)
                ? Result<Workspace>.Success(ws)
                : Result<Workspace>.Failure("Workspace not found.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(_byOwner.TryGetValue(userId, out var ws)
                ? Result<WorkspaceMembership>.Success(new WorkspaceMembership(
                    ws,
                    new WorkspaceMember(Guid.NewGuid(), ws.Id, userId, WorkspaceRoles.Owner, userId, FixedNow)))
                : Result<WorkspaceMembership>.Failure("Not a member.", StoreFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class RecordingPublisher(string accountPlatform, string postType) : IPostPublisher
    {
        public int PublishCalls { get; private set; }
        public bool Sends(string p, string t) => p == accountPlatform && t == postType;
        public bool NeedsPreparation => false;
        public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => Task.FromResult("prep-1");
        public Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
        {
            PublishCalls++;
            return Task.FromResult(PublishOutcome.Done("platform-id-1"));
        }
    }

    private sealed class FakePostSendingStore(Post post, SocialAccountTokens account) : IPostSendingStore
    {
        public FinishPostCommand? LastFinish { get; private set; }

        public Task<Result<IReadOnlyList<SenderPost>>> ListForSenderAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<SenderPost>>.Success((IReadOnlyList<SenderPost>)[]));

        public Task<Result<PostForSending>> ReadScheduledAsync(Guid postId, ReadScheduledPostCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<PostForSending>.Success(new PostForSending(post, account)));

        public Task<Result<Post>> PrepareAsync(Guid postId, PreparePostCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<Post>.Success(post));

        public Task<Result<PostForSending>> ClaimAsync(Guid postId, ClaimPostCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<PostForSending>.Success(new PostForSending(post with { Status = PostStatuses.Publishing, ClaimId = command.ClaimId }, account)));

        public Task<Result<Post>> FinishAsync(Guid postId, FinishPostCommand command, CancellationToken ct = default)
        {
            LastFinish = command;
            return Task.FromResult(Result<Post>.Success(post with
            {
                Status = command.Status,
                PlatformPostId = command.PlatformPostId,
                ErrorMessage = command.Error,
                FailureKind = command.FailureKind,
            }));
        }

        public Task<Result<IReadOnlyList<Post>>> FailStaleAsync(FailStalePostsCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Post>>.Success((IReadOnlyList<Post>)[]));
    }

    private sealed class FakePublishingNotifier : IPublishingNotifier
    {
        public List<(Guid WorkspaceId, Guid PostId, string Status)> Updates { get; } = [];
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct = default)
        {
            Updates.Add((workspaceId, postId, status));
            return Task.CompletedTask;
        }
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoopMediaStaging : IMediaStaging
    {
        public Task<MediaStagingOutcome> ClearIfDoneAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
            Task.FromResult(MediaStagingOutcome.Kept);
    }

    private sealed class InMemoryVideoRepo : IVideoRepositoryClient
    {
        private readonly ConcurrentDictionary<Guid, TenantBrandDto> _brands = new();
        private readonly ConcurrentDictionary<Guid, VideoProjectDto> _projects = new();
        private readonly ConcurrentDictionary<Guid, VideoStoryboardDto> _storyboards = new();
        private readonly ConcurrentDictionary<Guid, VideoShortDto> _shorts = new();
        private readonly ConcurrentDictionary<Guid, RenderJobDto> _jobs = new();
        private int _enqueueCalls;
        private int _storyboardUpsertFailuresRemaining;
        private int _secondShortCreateFailuresRemaining;
        private int _getProjectFailuresRemaining;
        private int _createShortCalls;

        public int EnqueueRenderJobCalls => Volatile.Read(ref _enqueueCalls);

        public int FailStoryboardUpsertCount
        {
            set => _storyboardUpsertFailuresRemaining = value;
        }

        public int FailSecondShortCreateCount
        {
            set => _secondShortCreateFailuresRemaining = value;
        }

        public int FailNextGetProjectCount
        {
            set => _getProjectFailuresRemaining = value;
        }

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_brands.TryGetValue(workspaceId, out var brand)
                ? Result<TenantBrandDto>.Success(brand)
                : Result<TenantBrandDto>.Failure("Brand not found.", VideoFailureCodes.NotFound));

        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default)
        {
            var dto = new TenantBrandDto(
                workspaceId,
                command.Slug,
                command.CustomDomain,
                command.AppName,
                command.LogoMediaId,
                command.FaviconMediaId,
                command.WatermarkMediaId,
                command.ThemeTokens ?? new ThemeTokensDto(),
                command.DefaultVoiceId ?? VideoBrandRules.DefaultVoiceId,
                command.DefaultFps ?? VideoBrandRules.DefaultFps,
                command.DefaultResolution ?? VideoBrandRules.DefaultResolution,
                command.BrandAssets ?? new Dictionary<string, string>(StringComparer.Ordinal),
                FixedNow);
            _brands[workspaceId] = dto;
            return Task.FromResult(Result<TenantBrandDto>.Success(dto));
        }

        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default) =>
            Task.FromResult(Result<PublicTenantThemeDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default)
        {
            IReadOnlyList<VideoProjectDto> list = _projects.Values
                .Where(p => p.WorkspaceId == workspaceId && (status is null || p.Status == status))
                .OrderByDescending(p => p.UpdatedAt)
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<VideoProjectDto>>.Success(list));
        }

        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            if (Interlocked.Decrement(ref _getProjectFailuresRemaining) >= 0)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Transient project store outage.", VideoFailureCodes.StoreUnavailable));

            return Task.FromResult(_projects.TryGetValue(projectId, out var project) && project.WorkspaceId == workspaceId
                ? Result<VideoProjectDto>.Success(project)
                : Result<VideoProjectDto>.Failure("Project not found.", VideoFailureCodes.NotFound));
        }

        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default)
        {
            var dto = new VideoProjectDto(
                Guid.NewGuid(),
                workspaceId,
                command.SourceType,
                command.RagProjectId,
                command.SourcePageId,
                command.SourceUrl,
                command.SourceTitle,
                command.ContentAngle,
                command.Status ?? VideoProjectStatuses.Draft,
                1,
                command.LongFormMediaId,
                command.ThumbnailMediaId,
                command.DurationMs,
                null,
                null,
                null,
                null,
                command.CreatedByUserId,
                FixedNow,
                FixedNow);
            _projects[dto.Id] = dto;
            return Task.FromResult(Result<VideoProjectDto>.Success(dto));
        }

        public Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default)
        {
            if (!_projects.TryGetValue(projectId, out var existing) || existing.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Project not found.", VideoFailureCodes.NotFound));

            var updated = existing with
            {
                SourceTitle = command.SourceTitle ?? existing.SourceTitle,
                SourceUrl = command.SourceUrl ?? existing.SourceUrl,
                ContentAngle = command.ContentAngle ?? existing.ContentAngle,
                Status = command.Status ?? existing.Status,
                LongFormMediaId = command.LongFormMediaId ?? existing.LongFormMediaId,
                ThumbnailMediaId = command.ThumbnailMediaId ?? existing.ThumbnailMediaId,
                DurationMs = command.DurationMs ?? existing.DurationMs,
                LocalProjectPath = command.LocalProjectPath ?? existing.LocalProjectPath,
                YouTubeDraftId = command.YouTubeDraftId ?? existing.YouTubeDraftId,
                YouTubePostId = command.YouTubePostId ?? existing.YouTubePostId,
                YouTubeUrl = command.YouTubeUrl ?? existing.YouTubeUrl,
                Version = existing.Version + 1,
                UpdatedAt = FixedNow,
            };
            _projects[projectId] = updated;
            return Task.FromResult(Result<VideoProjectDto>.Success(updated));
        }

        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(_projects.TryRemove(projectId, out _)));

        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(_storyboards.TryGetValue(projectId, out var board) && board.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(board)
                : Result<VideoStoryboardDto>.Failure("Storyboard not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default)
        {
            if (Interlocked.Decrement(ref _storyboardUpsertFailuresRemaining) >= 0)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Transient storyboard save failure.", VideoFailureCodes.StoreUnavailable));

            var nextVersion = _storyboards.TryGetValue(projectId, out var existing) ? existing.Version + 1 : 1;
            var dto = new VideoStoryboardDto(
                existing?.Id ?? Guid.NewGuid(),
                workspaceId,
                projectId,
                command.Title,
                command.Description,
                command.Tags ?? [],
                command.VoiceId ?? VideoBrandRules.DefaultVoiceId,
                command.CanvasColor ?? VideoBrandRules.DefaultCanvasColor,
                command.AspectRatio ?? VideoAspectRatios.Landscape16x9,
                command.Fps ?? VideoBrandRules.DefaultFps,
                command.Scenes ?? [],
                command.GuardrailReport ?? GuardrailReportDto.Empty,
                nextVersion,
                FixedNow);
            _storyboards[projectId] = dto;

            if (command.ProjectStatus is not null && _projects.TryGetValue(projectId, out var project))
                _projects[projectId] = project with { Status = command.ProjectStatus };

            return Task.FromResult(Result<VideoStoryboardDto>.Success(dto));
        }

        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            IReadOnlyList<VideoShortDto> list = _shorts.Values
                .Where(s => s.WorkspaceId == workspaceId && s.VideoProjectId == projectId)
                .OrderBy(s => s.CreatedAt)
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<VideoShortDto>>.Success(list));
        }

        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) =>
            Task.FromResult(_shorts.TryGetValue(shortId, out var s) && s.WorkspaceId == workspaceId && s.VideoProjectId == projectId
                ? Result<VideoShortDto>.Success(s)
                : Result<VideoShortDto>.Failure("Short not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default)
        {
            var callNumber = Interlocked.Increment(ref _createShortCalls);
            if (callNumber == 2 && Interlocked.Decrement(ref _secondShortCreateFailuresRemaining) >= 0)
                return Task.FromResult(Result<VideoShortDto>.Failure("Transient short create failure.", VideoFailureCodes.StoreUnavailable));

            var startMs = command.StartMs;
            var endMs = command.EndMs;
            if (startMs is null && endMs is null && command.DurationMs is > 0)
            {
                startMs = 0;
                endMs = command.DurationMs;
            }

            var dto = new VideoShortDto(
                Guid.NewGuid(),
                workspaceId,
                projectId,
                command.Title,
                command.HookText,
                command.SourceMode,
                command.SceneIds ?? [],
                startMs,
                endMs,
                command.CropMode,
                command.CaptionStyle,
                command.CtaText,
                null,
                command.OutputMediaId,
                null,
                command.Status ?? VideoShortStatuses.Planned,
                FixedNow.AddTicks(_shorts.Count),
                FixedNow.AddTicks(_shorts.Count));
            _shorts[dto.Id] = dto;
            return Task.FromResult(Result<VideoShortDto>.Success(dto));
        }

        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default)
        {
            if (!_shorts.TryGetValue(shortId, out var existing) || existing.WorkspaceId != workspaceId || existing.VideoProjectId != projectId)
                return Task.FromResult(Result<VideoShortDto>.Failure("Short not found.", VideoFailureCodes.NotFound));

            if (command.OutputMediaId == Guid.Empty)
                return Task.FromResult(Result<VideoShortDto>.Failure("outputMediaId cannot be an empty guid.", VideoFailureCodes.InvalidRequest));

            var updated = existing with
            {
                Title = command.Title?.Trim() ?? existing.Title,
                HookText = command.HookText?.Trim() ?? existing.HookText,
                SceneIds = command.SceneIds ?? existing.SceneIds,
                StartMs = command.StartMs ?? existing.StartMs,
                EndMs = command.EndMs ?? existing.EndMs,
                CropMode = command.CropMode ?? existing.CropMode,
                CaptionStyle = command.CaptionStyle?.Trim() ?? existing.CaptionStyle,
                CtaText = command.CtaText is not null ? (string.IsNullOrWhiteSpace(command.CtaText) ? null : command.CtaText.Trim()) : existing.CtaText,
                Status = command.Status ?? existing.Status,
                OutputMediaId = command.OutputMediaId ?? existing.OutputMediaId,
                UpdatedAt = existing.UpdatedAt.AddTicks(10),
            };
            _shorts[shortId] = updated;
            return Task.FromResult(Result<VideoShortDto>.Success(updated));
        }

        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(_shorts.TryRemove(shortId, out _)));

        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default)
        {
            IReadOnlyList<RenderJobDto> list = _jobs.Values
                .Where(j => j.WorkspaceId == workspaceId && (projectId is null || j.VideoProjectId == projectId))
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<RenderJobDto>>.Success(list));
        }

        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(_jobs.TryGetValue(jobId, out var job) && job.WorkspaceId == workspaceId
                ? Result<RenderJobDto>.Success(job)
                : Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));

        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _enqueueCalls);
            var dto = new RenderJobDto(
                command.JobId ?? Guid.NewGuid(),
                workspaceId,
                command.VideoProjectId,
                command.VideoShortId,
                command.JobType,
                command.RenderSpec,
                RenderJobStatuses.Queued,
                0,
                null,
                null,
                command.LocalProjectPath,
                null,
                null,
                null,
                FixedNow,
                FixedNow,
                null);
            _jobs[dto.Id] = dto;
            return Task.FromResult(Result<RenderJobDto>.Success(dto));
        }

        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();

        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default) =>
            throw new NotImplementedException();
    }
}
