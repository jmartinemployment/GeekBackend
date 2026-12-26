using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GeekAPI;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.Controllers.Video.Hubs;
using GeekAPI.HttpClients;
using GeekAPI.Middleware;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Gcw;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Middleware;
using ImageMagick;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GeekBackend.Tests.Video;

[Collection(ApiKeyEnvironmentCollection.Name)]
public sealed class VideoVisualGeneratorTests : IDisposable
{
    private static readonly string[] ManagedEnv =
    [
        "GEEK_API_CALLERS",
        "GEEK_BACKEND_API_KEY",
        "GEEK_API_KEY_GEEK_VIDEO_WORKER",
        "GEEK_API_KEY_GEEK_SOCIAL",
        "GEEK_API_KEY_GEEK_SOCIAL_MEDIA",
    ];

    private readonly Dictionary<string, string?> _savedEnv =
        ManagedEnv.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000301");
    private static readonly Guid ClientGuestUser = Guid.Parse("22222222-0000-0000-0000-000000000302");
    private static readonly Guid OtherOwnerUser = Guid.Parse("33333333-0000-0000-0000-000000000303");
    private static readonly Guid DemoUser = Guid.Parse("44444444-0000-0000-0000-000000000304");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000030a");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000030b");
    private static readonly Guid WorkspaceDemo = Guid.Parse("dddddddd-0000-0000-0000-00000000030d");
    private static readonly Guid BrandProfileA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000030e");

    private static readonly ECDsa MediaSigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string MediaSigningKeyBase64 = Convert.ToBase64String(MediaSigningKey.ExportPkcs8PrivateKey());
    private static readonly ECDsaSecurityKey MediaPublicKey = new(ECDsa.Create(MediaSigningKey.ExportParameters(false)));

    private static readonly byte[] SampleWebpBytes = [0x52, 0x49, 0x46, 0x46, 0x10, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50];
    private static readonly byte[] SampleMascotPngBytes = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03];

    public VideoVisualGeneratorTests()
    {
        foreach (var name in ManagedEnv) Environment.SetEnvironmentVariable(name, null);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv) Environment.SetEnvironmentVariable(name, value);
    }

    private static RepurposingMediaSettings ConfiguredMediaSettings() => RepurposingMediaSettings.From(
        name => name switch
        {
            RepurposingMediaSettings.UrlVariable => "https://geek-media.geekatyourspot.com",
            RepurposingMediaSettings.ApiKeyVariable => "media-internal-key",
            RepurposingMediaSettings.SigningKeyVariable => MediaSigningKeyBase64,
            _ => null,
        },
        () => [RepurposingMediaSettings.Caller]);

    private static RepurposingImageSettings ImageSettings(string? provider = "openai") =>
        RepurposingImageSettings.From(name => name == RepurposingImageSettings.ProviderVariable ? provider : null);

    private static byte[] CreateValidAvifBytes()
    {
        using var image = new MagickImage(MagickColors.Navy, 4, 4);
        return image.ToByteArray(MagickFormat.Avif);
    }

    private static HttpImageGeneratorClient CreateImageGeneratorClient(
        Func<HttpRequestMessage, string?, HttpResponseMessage> responder,
        List<JsonElement>? capturedBodies = null)
    {
        var handler = new FakeHttpMessageHandler(async (req, ct) =>
        {
            string? rawBody = null;
            if (req.Content is not null)
            {
                rawBody = await req.Content.ReadAsStringAsync(ct);
                if (capturedBodies is not null && !string.IsNullOrWhiteSpace(rawBody))
                {
                    using var doc = JsonDocument.Parse(rawBody);
                    capturedBodies.Add(doc.RootElement.Clone());
                }
            }

            return responder(req, rawBody);
        });

        var http = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://image-generator.test/"),
        };
        return new HttpImageGeneratorClient(http, NullLogger<HttpImageGeneratorClient>.Instance);
    }

    private static HttpResponseMessage WebpImageResponse(string provider = "openai", byte[]? bytes = null) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    images = new[]
                    {
                        new
                        {
                            provider,
                            durationMs = 1200,
                            formats = new
                            {
                                webp = new
                                {
                                    bytesBase64 = Convert.ToBase64String(bytes ?? SampleWebpBytes),
                                    contentType = "image/webp",
                                },
                            },
                        },
                    },
                }),
                Encoding.UTF8,
                "application/json"),
        };

    private static HttpResponseMessage AvifOnlyImageResponse(byte[] avifBytes, string provider = "openai") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    images = new[]
                    {
                        new
                        {
                            provider,
                            durationMs = 1500,
                            formats = new
                            {
                                avif = new
                                {
                                    bytesBase64 = Convert.ToBase64String(avifBytes),
                                    contentType = "image/avif",
                                },
                            },
                        },
                    },
                }),
                Encoding.UTF8,
                "application/json"),
        };

    private static async Task<(VideoProjectDto Project, VideoStoryboardDto Storyboard)> SeedProjectWithStoryboardAsync(
        InMemoryVideoRepository repo,
        Guid workspaceId,
        string aspectRatio = VideoAspectRatios.Landscape16x9,
        string? projectStatus = null)
    {
        var created = (await repo.CreateProjectAsync(
            workspaceId,
            new CreateVideoProjectCommand(
                VideoSourceTypes.SitePage,
                "Automated Invoice Follow-Ups for Small Businesses",
                VideoContentAngles.ToolOverview))).Value!;

        if (projectStatus is not null)
        {
            created = created with { Status = projectStatus };
            repo.Projects[created.Id] = created;
        }

        var board = (await repo.UpsertStoryboardAsync(
            workspaceId,
            created.Id,
            new UpsertVideoStoryboardCommand(
                ExpectedVersion: 0,
                Title: "Stop Chasing Late Invoices Automatically",
                Description: "How small businesses automate payment reminders in five minutes.",
                Tags: ["automation", "invoices"],
                AspectRatio: aspectRatio,
                Scenes:
                [
                    new VideoSceneDto(
                        SceneId: "scene-1",
                        ChapterTitle: "Opening Hook",
                        NarrationText: "Late invoices drain cash flow for small businesses every week.",
                        VisualPreset: VideoVisualPresets.MascotExplainer,
                        TitleOverlay: "Get Paid Faster",
                        ShortCandidate: true),
                    new VideoSceneDto(
                        SceneId: "scene-2",
                        ChapterTitle: "Call To Action",
                        NarrationText: "Book a quick walkthrough to automate your billing workflow.",
                        VisualPreset: VideoVisualPresets.CtaOutro),
                ]))).Value!;

        return (repo.Projects[created.Id], board);
    }

    // ----- 1. Scene Visual Generation Tests -----

    [Fact]
    public async Task GenerateSceneVisualAsync_stages_webp_persists_media_id_and_emits_live_event()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var hubContext = new RecordingHubContext();
        var liveEvents = new VideoLiveEvents(hubContext);
        var captured = new List<JsonElement>();
        var imgClient = CreateImageGeneratorClient((_, _) => WebpImageResponse("openai"), captured);

        var (project, board) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA, VideoAspectRatios.Vertical9x16);

        var generator = new VideoVisualGenerator(
            repo,
            imgClient,
            ImageSettings("openai"),
            drawnMedia,
            new VideoGuardrailValidator(),
            liveEvents,
            clock,
            NullLogger<VideoVisualGenerator>.Instance);

        var res = await generator.GenerateSceneVisualAsync(WorkspaceA, project.Id, "SCENE-1", isDemo: false);

        Assert.True(res.IsSuccess, res.Error);
        var dto = res.Value!;
        Assert.Equal(project.Id, dto.ProjectId);
        Assert.Equal("scene-1", dto.SceneId);
        Assert.Equal("image/webp", dto.ContentType);
        Assert.Equal("openai", dto.Provider);
        Assert.Equal(board.Version + 1, dto.StoryboardVersion);

        // Verify 9:16 dimensions, overlayTitle fallback from scene, and white-label neutral (no mascot reference)
        var reqBody = Assert.Single(captured);
        Assert.Equal(1080, reqBody.GetProperty("width").GetInt32());
        Assert.Equal(1920, reqBody.GetProperty("height").GetInt32());
        Assert.Equal("openai", reqBody.GetProperty("provider").GetString());
        Assert.Equal("Get Paid Faster", reqBody.GetProperty("overlayTitle").GetString());
        Assert.False(reqBody.TryGetProperty("useCase", out _));
        Assert.False(reqBody.TryGetProperty("referenceImageBase64", out _));
        Assert.DoesNotContain("\u2014", reqBody.GetProperty("prompt").GetString()!);
        Assert.DoesNotContain("\u2013", reqBody.GetProperty("prompt").GetString()!);

        // Verify persisted on storyboard & staged on media server
        var savedBoard = repo.Storyboards[project.Id];
        Assert.Equal(dto.MediaId, savedBoard.Scenes[0].GeneratedVisualMediaId);
        Assert.Null(savedBoard.Scenes[1].GeneratedVisualMediaId);
        Assert.True(vpsMedia.Stored.ContainsKey((WorkspaceA, dto.MediaId)));
        Assert.Equal(SampleWebpBytes, vpsMedia.Stored[(WorkspaceA, dto.MediaId)]);

        // Verify live event emitted
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "StoryboardUpdated"
            && s.Args[0] is VideoLiveEvent e
            && e.ProjectId == project.Id
            && e.OutputMediaId == dto.MediaId);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_converts_avif_fallback_to_png()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 5, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var avifBytes = CreateValidAvifBytes();
        var imgClient = CreateImageGeneratorClient((_, _) => AvifOnlyImageResponse(avifBytes, "google-imagen"));

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA, VideoAspectRatios.Landscape16x9);

        var generator = new VideoVisualGenerator(
            repo,
            imgClient,
            ImageSettings("openai"),
            drawnMedia,
            new VideoGuardrailValidator(),
            clock: clock);

        var res = await generator.GenerateSceneVisualAsync(
            WorkspaceA,
            project.Id,
            "scene-1",
            isDemo: false,
            new GenerateSceneVisualCommand(Provider: "google-imagen"));

        Assert.True(res.IsSuccess, res.Error);
        var dto = res.Value!;
        Assert.Equal("image/png", dto.ContentType);
        Assert.Equal("google-imagen", dto.Provider);

        var uploaded = vpsMedia.Stored[(WorkspaceA, dto.MediaId)];
        Assert.True(uploaded.Length > 8);
        // PNG magic header: 89 50 4E 47 0D 0A 1A 0A
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, uploaded[..8]);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_uses_custom_prompt_overlays_and_tenant_mascot_reference()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 10, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var captured = new List<JsonElement>();
        var imgClient = CreateImageGeneratorClient((_, _) => WebpImageResponse("ideogram"), captured);

        var mascotMediaId = Guid.NewGuid();
        vpsMedia.Stored[(WorkspaceA, mascotMediaId)] = SampleMascotPngBytes;
        await repo.UpsertBrandAsync(
            WorkspaceA,
            new UpsertTenantBrandCommand(
                "alpha-studio",
                "Alpha Studio",
                BrandAssets: new Dictionary<string, string> { ["mascot_front"] = mascotMediaId.ToString("D") }));

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA, VideoAspectRatios.Square1x1);

        var generator = new VideoVisualGenerator(
            repo,
            imgClient,
            ImageSettings("openai"),
            drawnMedia,
            new VideoGuardrailValidator(),
            clock: clock);

        var res = await generator.GenerateSceneVisualAsync(
            WorkspaceA,
            project.Id,
            "scene-1",
            isDemo: false,
            new GenerateSceneVisualCommand(
                Prompt: "Warm office desk with glowing dashboard charts",
                OverlayTitle: "Save 5 Hours Weekly",
                OverlaySubtitle: "Built for small businesses",
                Provider: "ideogram",
                UseMascotReference: true));

        Assert.True(res.IsSuccess, res.Error);
        var reqBody = Assert.Single(captured);
        Assert.Equal(1080, reqBody.GetProperty("width").GetInt32());
        Assert.Equal(1080, reqBody.GetProperty("height").GetInt32());
        Assert.Equal("ideogram", reqBody.GetProperty("provider").GetString());
        Assert.Equal("Save 5 Hours Weekly", reqBody.GetProperty("overlayTitle").GetString());
        Assert.Equal("Built for small businesses", reqBody.GetProperty("overlaySubtitle").GetString());
        Assert.Equal(Convert.ToBase64String(SampleMascotPngBytes), reqBody.GetProperty("referenceImageBase64").GetString());
        Assert.Contains("Warm office desk with glowing dashboard charts", reqBody.GetProperty("prompt").GetString()!);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_refuses_cross_tenant_or_oversized_explicit_reference_media()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 12, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var calls = 0;
        var imgClient = CreateImageGeneratorClient((_, _) => { calls++; return WebpImageResponse(); });

        var (projectA, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        var foreignMediaId = Guid.NewGuid();
        await repo.UpsertBrandAsync(WorkspaceB, new UpsertTenantBrandCommand("beta", "Beta", LogoMediaId: foreignMediaId));
        vpsMedia.Stored[(WorkspaceB, foreignMediaId)] = SampleMascotPngBytes;

        var oversizedMediaId = Guid.NewGuid();
        await repo.UpsertBrandAsync(WorkspaceA, new UpsertTenantBrandCommand("alpha", "Alpha", LogoMediaId: oversizedMediaId));
        vpsMedia.Stored[(WorkspaceA, oversizedMediaId)] = new byte[VideoVisualGenerator.MaxReferenceImageBytes + 1];

        var generator = new VideoVisualGenerator(repo, imgClient, ImageSettings("openai"), drawnMedia, clock: clock);

        var crossTenant = await generator.GenerateSceneVisualAsync(
            WorkspaceA,
            projectA.Id,
            "scene-1",
            isDemo: false,
            new GenerateSceneVisualCommand(ReferenceMediaId: foreignMediaId));
        Assert.False(crossTenant.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotFound, crossTenant.ErrorCode);

        var oversized = await generator.GenerateSceneVisualAsync(
            WorkspaceA,
            projectA.Id,
            "scene-1",
            isDemo: false,
            new GenerateSceneVisualCommand(ReferenceMediaId: oversizedMediaId));
        Assert.False(oversized.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, oversized.ErrorCode);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_refuses_demo_unconfigured_provider_and_guardrail_violations()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 15, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var brandBrain = new StubBrandBrainStore();
        brandBrain.Rules.Add(new BrandPolicyRule(
            Guid.NewGuid(),
            WorkspaceA,
            BrandProfileA,
            BrandPolicyRuleTypes.BannedPhrase,
            null,
            "guaranteed overnight riches",
            "Avoid unrealistic income promises.",
            BrandPolicySeverities.Blocker,
            true,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch));

        var calls = 0;
        var imgClient = CreateImageGeneratorClient((_, _) => { calls++; return WebpImageResponse(); });

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        var (demoProject, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA, projectStatus: VideoProjectStatuses.DemoPreviewOnly);

        // 1. Demo workspace flag -> demo_preview_only
        var generator = new VideoVisualGenerator(
            repo, imgClient, ImageSettings("openai"), drawnMedia, new VideoGuardrailValidator(brandBrain), clock: clock);
        var demoFlagRes = await generator.GenerateSceneVisualAsync(WorkspaceA, project.Id, "scene-1", isDemo: true);
        Assert.False(demoFlagRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, demoFlagRes.ErrorCode);

        // 2. Project status demo_preview_only -> demo_preview_only
        var demoStatusRes = await generator.GenerateSceneVisualAsync(WorkspaceA, demoProject.Id, "scene-1", isDemo: false);
        Assert.False(demoStatusRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, demoStatusRes.ErrorCode);

        // 3. Unconfigured provider -> not_configured (Geek-Video-neutral message, no Content Creator copy)
        var unconfiguredGen = new VideoVisualGenerator(
            repo, imgClient, ImageSettings(null), drawnMedia, new VideoGuardrailValidator(brandBrain), clock: clock);
        var unconfiguredRes = await unconfiguredGen.GenerateSceneVisualAsync(WorkspaceA, project.Id, "scene-1", isDemo: false);
        Assert.False(unconfiguredRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotConfigured, unconfiguredRes.ErrorCode);
        Assert.DoesNotContain("Untick Graphic", unconfiguredRes.Error ?? "", StringComparison.OrdinalIgnoreCase);

        // 4. Unknown provider -> invalid_request
        var badProviderRes = await generator.GenerateSceneVisualAsync(
            WorkspaceA, project.Id, "scene-1", isDemo: false, new GenerateSceneVisualCommand(Provider: "not-a-provider"));
        Assert.False(badProviderRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, badProviderRes.ErrorCode);

        // 5. Em dash in overlayTitle -> invalid_request
        var emDashRes = await generator.GenerateSceneVisualAsync(
            WorkspaceA, project.Id, "scene-1", isDemo: false,
            new GenerateSceneVisualCommand(OverlayTitle: "Fast billing \u2014 zero stress"));
        Assert.False(emDashRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, emDashRes.ErrorCode);

        // 6. Banned acronym in prompt -> invalid_request
        var acronym = "S" + "MBs";
        var smbRes = await generator.GenerateSceneVisualAsync(
            WorkspaceA, project.Id, "scene-1", isDemo: false,
            new GenerateSceneVisualCommand(Prompt: $"Office tools designed for {acronym}"));
        Assert.False(smbRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, smbRes.ErrorCode);

        // 7. Workspace BrandPolicyRule banned phrase -> invalid_request
        var policyRes = await generator.GenerateSceneVisualAsync(
            WorkspaceA, project.Id, "scene-1", isDemo: false,
            new GenerateSceneVisualCommand(OverlaySubtitle: "Try guaranteed overnight riches today"));
        Assert.False(policyRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, policyRes.ErrorCode);

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_and_GenerateThumbnailAsync_enforce_guardrails_on_fallback_overlayTitle()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 16, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var brandBrain = new StubBrandBrainStore();
        brandBrain.Rules.Add(new BrandPolicyRule(
            Guid.NewGuid(),
            WorkspaceA,
            BrandProfileA,
            BrandPolicyRuleTypes.BannedPhrase,
            null,
            "guaranteed overnight riches",
            "Avoid unrealistic income promises.",
            BrandPolicySeverities.Blocker,
            true,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch));

        var httpCalls = 0;
        var imgClient = CreateImageGeneratorClient((_, _) =>
        {
            httpCalls++;
            return WebpImageResponse();
        });

        var generator = new VideoVisualGenerator(
            repo, imgClient, ImageSettings("openai"), drawnMedia, new VideoGuardrailValidator(brandBrain), clock: clock);

        var acronym = "S" + "MBs";

        // 1. Scene fallback TitleOverlay with em dash, banned acronym, and BrandPolicyRule banned phrase
        var (sceneProject, sceneBoard) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        foreach (var badSceneTitle in new[]
        {
            "Fast billing \u2014 zero stress",
            $"Tools built for {acronym}",
            "Unlock guaranteed overnight riches",
        })
        {
            repo.Storyboards[sceneProject.Id] = sceneBoard with
            {
                Scenes =
                [
                    sceneBoard.Scenes[0] with { TitleOverlay = badSceneTitle },
                    sceneBoard.Scenes[1],
                ],
            };

            var res = await generator.GenerateSceneVisualAsync(WorkspaceA, sceneProject.Id, "scene-1", isDemo: false);
            Assert.False(res.IsSuccess, $"Expected guardrail rejection for fallback scene TitleOverlay '{badSceneTitle}'");
            Assert.Equal(VideoFailureCodes.InvalidRequest, res.ErrorCode);
        }

        // 2. Thumbnail fallback storyboard.Title with en dash
        repo.Storyboards[sceneProject.Id] = sceneBoard with { Title = "Invoices 2025 \u2013 2026 Guide" };
        var boardTitleRes = await generator.GenerateThumbnailAsync(WorkspaceA, sceneProject.Id, isDemo: false);
        Assert.False(boardTitleRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, boardTitleRes.ErrorCode);

        // 3. Thumbnail fallback project.SourceTitle (when storyboard does not exist) with em dash, SMBs, and BrandPolicyRule
        foreach (var badSourceTitle in new[]
        {
            "Invoice Guide \u2014 Complete Edition",
            $"Automation Playbook for {acronym}",
            "How to get guaranteed overnight riches",
        })
        {
            var projectWithoutBoard = (await repo.CreateProjectAsync(
                WorkspaceA,
                new CreateVideoProjectCommand(
                    VideoSourceTypes.SitePage,
                    badSourceTitle,
                    VideoContentAngles.ToolOverview))).Value!;

            var thumbRes = await generator.GenerateThumbnailAsync(WorkspaceA, projectWithoutBoard.Id, isDemo: false);
            Assert.False(thumbRes.IsSuccess, $"Expected guardrail rejection for fallback project SourceTitle '{badSourceTitle}'");
            Assert.Equal(VideoFailureCodes.InvalidRequest, thumbRes.ErrorCode);
        }

        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task GenerateVisual_and_Thumbnail_fail_fast_before_calling_image_generator_when_media_staging_unconfigured()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 18, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var unconfiguredMediaSettings = RepurposingMediaSettings.From(_ => null, () => []);
        var unconfiguredDrawnMedia = new DrawnMedia(
            stagedStore,
            workspaces,
            vpsMedia,
            unconfiguredMediaSettings,
            NullLogger<DrawnMedia>.Instance);
        Assert.False(unconfiguredDrawnMedia.IsConfigured);

        var httpCalls = 0;
        var imgClient = CreateImageGeneratorClient((_, _) =>
        {
            httpCalls++;
            return WebpImageResponse("openai");
        });

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        var generator = new VideoVisualGenerator(
            repo,
            imgClient,
            ImageSettings("openai"),
            unconfiguredDrawnMedia,
            new VideoGuardrailValidator(),
            clock: clock);

        var sceneRes = await generator.GenerateSceneVisualAsync(WorkspaceA, project.Id, "scene-1", isDemo: false);
        Assert.False(sceneRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotConfigured, sceneRes.ErrorCode);

        var thumbRes = await generator.GenerateThumbnailAsync(WorkspaceA, project.Id, isDemo: false);
        Assert.False(thumbRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotConfigured, thumbRes.ErrorCode);

        Assert.Equal(0, httpCalls);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_handles_null_formats_payload_without_throwing()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 19, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var imgClient = CreateImageGeneratorClient((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"images\":[{\"provider\":\"openai\",\"durationMs\":400,\"formats\":null}]}",
                Encoding.UTF8,
                "application/json"),
        });

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        var generator = new VideoVisualGenerator(repo, imgClient, ImageSettings("openai"), drawnMedia, clock: clock);

        var res = await generator.GenerateSceneVisualAsync(WorkspaceA, project.Id, "scene-1", isDemo: false);
        Assert.False(res.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, res.ErrorCode);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_abandons_staged_media_when_storyboard_persistence_fails()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 20, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var imgClient = CreateImageGeneratorClient((_, _) => WebpImageResponse("openai"));

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        repo.NextUpsertStoryboardFailure = Result<VideoStoryboardDto>.Failure("Version conflict.", VideoFailureCodes.Conflict);

        var generator = new VideoVisualGenerator(repo, imgClient, ImageSettings("openai"), drawnMedia, clock: clock);
        var res = await generator.GenerateSceneVisualAsync(WorkspaceA, project.Id, "scene-1", isDemo: false);

        Assert.False(res.IsSuccess);
        Assert.Equal(VideoFailureCodes.Conflict, res.ErrorCode);
        Assert.Single(stagedStore.DiscardedIds);
        Assert.Single(vpsMedia.DeletedIds);
        Assert.Empty(vpsMedia.Stored);
    }

    [Fact]
    public async Task GenerateSceneVisualAsync_rejects_empty_image_payload_with_store_unavailable()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 22, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var imgClient = CreateImageGeneratorClient((_, _) => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    images = new[]
                    {
                        new
                        {
                            provider = "openai",
                            durationMs = 500,
                            formats = new { },
                        },
                    },
                }),
                Encoding.UTF8,
                "application/json"),
        });

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        var generator = new VideoVisualGenerator(repo, imgClient, ImageSettings("openai"), drawnMedia, clock: clock);

        var res = await generator.GenerateSceneVisualAsync(WorkspaceA, project.Id, "scene-1", isDemo: false);
        Assert.False(res.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, res.ErrorCode);
        Assert.Empty(stagedStore.Records);
        Assert.Empty(vpsMedia.Stored);
    }

    // ----- 2. Thumbnail Generation Tests -----

    [Fact]
    public async Task GenerateThumbnailAsync_uses_youtube_thumbnail_usecase_persists_id_and_emits_event()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 25, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var hubContext = new RecordingHubContext();
        var liveEvents = new VideoLiveEvents(hubContext);
        var captured = new List<JsonElement>();
        var imgClient = CreateImageGeneratorClient((_, _) => WebpImageResponse("openai"), captured);

        var (project, board) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);

        var generator = new VideoVisualGenerator(
            repo, imgClient, ImageSettings("openai"), drawnMedia, new VideoGuardrailValidator(), liveEvents, clock);

        var res = await generator.GenerateThumbnailAsync(
            WorkspaceA,
            project.Id,
            isDemo: false,
            new GenerateThumbnailCommand(OverlaySubtitle: "5 Minute Setup"));

        Assert.True(res.IsSuccess, res.Error);
        var dto = res.Value!;
        Assert.Equal(project.Id, dto.ProjectId);
        Assert.Equal("image/webp", dto.ContentType);
        Assert.Equal("openai", dto.Provider);
        Assert.Equal(project.Version + 1, dto.ProjectVersion);

        var reqBody = Assert.Single(captured);
        Assert.Equal("youtube-thumbnail", reqBody.GetProperty("useCase").GetString());
        Assert.False(reqBody.TryGetProperty("width", out _));
        Assert.False(reqBody.TryGetProperty("height", out _));
        Assert.Equal(board.Title, reqBody.GetProperty("overlayTitle").GetString());
        Assert.Equal("5 Minute Setup", reqBody.GetProperty("overlaySubtitle").GetString());

        Assert.Equal(dto.ThumbnailMediaId, repo.Projects[project.Id].ThumbnailMediaId);
        Assert.True(vpsMedia.Stored.ContainsKey((WorkspaceA, dto.ThumbnailMediaId)));

        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "ProjectUpdated"
            && s.Args[0] is VideoLiveEvent e
            && e.ProjectId == project.Id
            && e.OutputMediaId == null);
    }

    [Fact]
    public async Task GenerateThumbnailAsync_abandons_staged_media_on_project_update_failure()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 30, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var drawnMedia = new DrawnMedia(stagedStore, workspaces, vpsMedia, ConfiguredMediaSettings(), NullLogger<DrawnMedia>.Instance);
        var imgClient = CreateImageGeneratorClient((_, _) => WebpImageResponse("openai"));

        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        repo.NextUpdateProjectFailure = Result<VideoProjectDto>.Failure("Version conflict.", VideoFailureCodes.Conflict);

        var generator = new VideoVisualGenerator(repo, imgClient, ImageSettings("openai"), drawnMedia, clock: clock);
        var res = await generator.GenerateThumbnailAsync(WorkspaceA, project.Id, isDemo: false);

        Assert.False(res.IsSuccess);
        Assert.Equal(VideoFailureCodes.Conflict, res.ErrorCode);
        Assert.Single(stagedStore.DiscardedIds);
        Assert.Single(vpsMedia.DeletedIds);
        Assert.Empty(vpsMedia.Stored);
    }

    [Fact]
    public async Task GetWorkerMediaFetchUrlAsync_rejects_queued_terminal_and_expired_lease_jobs_with_lock_lost()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 20, 32, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var repo = new InMemoryVideoRepository(clock);
        var mediaSettings = ConfiguredMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);
        var renderJobs = new VideoRenderJobService(
            repo,
            uploadTokenSigner: signer,
            mediaSettings: mediaSettings,
            clock: clock);

        var mediaId = Guid.NewGuid();
        var (project, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        repo.Projects[project.Id] = project with { LongFormMediaId = mediaId };

        RenderJobDto SeedJob(string status, DateTimeOffset? leaseExpiresAt)
        {
            var id = Guid.NewGuid();
            var spec = new RenderSpecDto(id, WorkspaceA, project.Id, null, RenderJobTypes.LongForm);
            var job = new RenderJobDto(
                id, WorkspaceA, project.Id, null, RenderJobTypes.LongForm, spec,
                status, 10, "mac-m4", leaseExpiresAt,
                null, null, null, null, t0, t0, null);
            repo.Jobs[id] = job;
            return job;
        }

        var queued = SeedJob(RenderJobStatuses.Queued, t0.AddMinutes(3));
        var ready = SeedJob(RenderJobStatuses.Ready, t0.AddMinutes(3));
        var expired = SeedJob(RenderJobStatuses.Assembling, t0.AddSeconds(-1));
        var nullLease = SeedJob(RenderJobStatuses.Assembling, null);

        foreach (var job in new[] { queued, ready, expired, nullLease })
        {
            var res = await renderJobs.GetWorkerMediaFetchUrlAsync(job.Id, mediaId, "mac-m4", WorkspaceA);
            Assert.False(res.IsSuccess);
            Assert.Equal(VideoFailureCodes.LockLost, res.ErrorCode);
        }

        // Explicit workspace mismatch check even if repo returned a job with another workspaceId.
        var mismatchedId = Guid.NewGuid();
        var mismatchedJob = new RenderJobDto(
            mismatchedId, WorkspaceB, project.Id, null, RenderJobTypes.LongForm,
            new RenderSpecDto(mismatchedId, WorkspaceB, project.Id, null, RenderJobTypes.LongForm),
            RenderJobStatuses.Assembling, 20, "mac-m4", t0.AddMinutes(3),
            null, null, null, null, t0, t0, null);
        repo.OverrideNextGetRenderJob = Result<RenderJobDto>.Success(mismatchedJob);
        var mismatchRes = await renderJobs.GetWorkerMediaFetchUrlAsync(mismatchedId, mediaId, "mac-m4", WorkspaceA);
        Assert.False(mismatchRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotFound, mismatchRes.ErrorCode);
    }

    [Fact]
    public async Task WorkspaceOwnsMediaAsync_prioritizes_preferredProjectId_and_avoids_scanning_unrelated_projects()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 20, 34, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var repo = new InMemoryVideoRepository(clock);
        var mediaSettings = ConfiguredMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);
        var renderJobs = new VideoRenderJobService(
            repo,
            uploadTokenSigner: signer,
            mediaSettings: mediaSettings,
            clock: clock);

        var (project1, board1) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        var (project2, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        var (project3, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);

        var targetVisualId = Guid.NewGuid();
        repo.Storyboards[project1.Id] = board1 with
        {
            Scenes =
            [
                board1.Scenes[0] with { GeneratedVisualMediaId = targetVisualId },
                board1.Scenes[1],
            ],
        };

        var jobId = Guid.NewGuid();
        repo.Jobs[jobId] = new RenderJobDto(
            jobId, WorkspaceA, project1.Id, null, RenderJobTypes.LongForm,
            new RenderSpecDto(jobId, WorkspaceA, project1.Id, null, RenderJobTypes.LongForm),
            RenderJobStatuses.Assembling, 40, "mac-m4", t0.AddMinutes(3),
            null, null, null, null, t0, t0, null);

        repo.StoryboardReadProjectIds.Clear();
        repo.ShortsListProjectIds.Clear();

        var fetchRes = await renderJobs.GetWorkerMediaFetchUrlAsync(jobId, targetVisualId, "mac-m4", WorkspaceA);
        Assert.True(fetchRes.IsSuccess, fetchRes.Error);
        Assert.Equal([project1.Id], repo.StoryboardReadProjectIds);
        Assert.Empty(repo.ShortsListProjectIds);
        Assert.DoesNotContain(project2.Id, repo.StoryboardReadProjectIds);
        Assert.DoesNotContain(project3.Id, repo.StoryboardReadProjectIds);
    }

    // ----- 3. WorkspaceOwnsMediaAsync Tests -----

    [Fact]
    public async Task WorkspaceOwnsMediaAsync_recognizes_scene_visuals_layers_brand_assets_and_shorts_and_blocks_cross_tenant()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 20, 35, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var renderJobs = new VideoRenderJobService(repo, clock: clock);

        var sceneVisualId = Guid.NewGuid();
        var layerMediaId = Guid.NewGuid();
        var mascotAssetId = Guid.NewGuid();
        var shortOutputId = Guid.NewGuid();
        var shortThumbId = Guid.NewGuid();

        await repo.UpsertBrandAsync(
            WorkspaceA,
            new UpsertTenantBrandCommand(
                "alpha",
                "Alpha",
                BrandAssets: new Dictionary<string, string>
                {
                    ["mascot_front"] = mascotAssetId.ToString("D"),
                    ["non_guid_slot"] = "https://example.com/asset.png",
                }));

        var project = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "Automation Guide"))).Value!;

        await repo.UpsertStoryboardAsync(
            WorkspaceA,
            project.Id,
            new UpsertVideoStoryboardCommand(
                ExpectedVersion: 0,
                Title: "Automation Guide",
                Description: "Clean walkthrough.",
                Scenes:
                [
                    new VideoSceneDto(
                        "scene-1",
                        "Intro",
                        "Welcome to the walkthrough.",
                        VideoVisualPresets.LogoIntro,
                        Layers: [new VideoSceneLayerDto("image", MediaId: layerMediaId)],
                        GeneratedVisualMediaId: sceneVisualId),
                ]));

        var createdShort = (await repo.CreateShortAsync(
            WorkspaceA,
            project.Id,
            new CreateVideoShortCommand("Quick Tip", SceneIds: ["scene-1"]))).Value!;
        repo.Shorts[createdShort.Id] = createdShort with
        {
            OutputMediaId = shortOutputId,
            ThumbnailMediaId = shortThumbId,
        };

        foreach (var mediaId in new[] { sceneVisualId, layerMediaId, mascotAssetId, shortOutputId, shortThumbId })
        {
            var ownedByA = await renderJobs.WorkspaceOwnsMediaAsync(WorkspaceA, mediaId);
            Assert.True(ownedByA.IsSuccess);
            Assert.True(ownedByA.Value, $"Expected WorkspaceA to own {mediaId}");

            var ownedByB = await renderJobs.WorkspaceOwnsMediaAsync(WorkspaceB, mediaId);
            Assert.True(ownedByB.IsSuccess);
            Assert.False(ownedByB.Value, $"Expected WorkspaceB NOT to own {mediaId}");
        }
    }

    // ----- 4. Worker Media Fetch-URL Service & Controller Tests -----

    [Fact]
    public async Task WorkerMediaFetchUrl_enforces_worker_key_active_lease_and_tenant_media_ownership()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-worker,geek-social");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_WORKER", "worker-key-31");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_SOCIAL", "social-key-31");

        var t0 = new DateTimeOffset(2026, 12, 12, 20, 40, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var mediaSettings = ConfiguredMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);

        var sceneVisualId = Guid.NewGuid();
        var foreignMediaId = Guid.NewGuid();

        var (projectA, boardA) = await SeedProjectWithStoryboardAsync(repo, WorkspaceA);
        repo.Storyboards[projectA.Id] = boardA with
        {
            Scenes =
            [
                boardA.Scenes[0] with { GeneratedVisualMediaId = sceneVisualId },
                boardA.Scenes[1],
            ],
        };
        await repo.UpsertBrandAsync(WorkspaceB, new UpsertTenantBrandCommand("beta", "Beta", LogoMediaId: foreignMediaId));

        var jobId = Guid.NewGuid();
        repo.Jobs[jobId] = new RenderJobDto(
            jobId,
            WorkspaceA,
            projectA.Id,
            null,
            RenderJobTypes.LongForm,
            new RenderSpecDto(jobId, WorkspaceA, projectA.Id, null, RenderJobTypes.LongForm),
            RenderJobStatuses.Assembling,
            35,
            "mac-m4",
            t0.AddMinutes(3),
            null,
            null,
            null,
            null,
            t0,
            t0,
            null);

        var stagedStore = new InMemoryStagedMediaStore();
        var vpsMedia = new InMemoryVpsMediaClient();
        var imgClient = CreateImageGeneratorClient((_, _) => WebpImageResponse("openai"));

        await using var app = await StartTestApiAsync(
            repo, workspaces, mediaSettings, signer, stagedStore, vpsMedia, imgClient, ImageSettings("openai"), clock);
        var client = app.GetTestClient();

        // 1. Happy path -> 200 OK with valid signed fetch URL
        using var okReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/worker/jobs/{jobId:D}/media/{sceneVisualId:D}/fetch-url")
        {
            Content = JsonContent.Create(new { workerId = "mac-m4", workspaceId = WorkspaceA }),
        };
        okReq.Headers.Add("X-API-Key", "worker-key-31");
        using var okRes = await client.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);

        var view = await okRes.Content.ReadFromJsonAsync<VideoRenderJobService.MediaFetchUrlView>(GeekApiJsonOptions.ForBinding());
        Assert.NotNull(view);
        Assert.Equal(sceneVisualId, view!.MediaId);
        Assert.StartsWith("https://geek-media.geekatyourspot.com/m/", view.Url, StringComparison.Ordinal);

        var token = view.Url["https://geek-media.geekatyourspot.com/m/".Length..];
        var validated = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            new TokenValidationParameters
            {
                ValidIssuer = MediaUploadToken.Issuer,
                ValidAudience = MediaFetchToken.Audience,
                IssuerSigningKey = MediaPublicKey,
                ValidateLifetime = false,
            });
        Assert.True(validated.IsValid);
        Assert.Equal(WorkspaceA.ToString("D"), validated.Claims[MediaUploadToken.WorkspaceClaim].ToString());
        Assert.Equal(sceneVisualId.ToString("D"), validated.Claims[MediaUploadToken.MediaClaim].ToString());

        // 2. Wrong workerId -> 409 Conflict (lock_lost)
        using var wrongWorkerReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/worker/jobs/{jobId:D}/media/{sceneVisualId:D}/fetch-url")
        {
            Content = JsonContent.Create(new { workerId = "other-worker", workspaceId = WorkspaceA }),
        };
        wrongWorkerReq.Headers.Add("X-API-Key", "worker-key-31");
        using var wrongWorkerRes = await client.SendAsync(wrongWorkerReq);
        Assert.Equal(HttpStatusCode.Conflict, wrongWorkerRes.StatusCode);
        var wrongWorkerBody = await wrongWorkerRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(VideoFailureCodes.LockLost, wrongWorkerBody.GetProperty("code").GetString());

        // 3. Cross-tenant mediaId -> 404 NotFound
        using var crossTenantReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/worker/jobs/{jobId:D}/media/{foreignMediaId:D}/fetch-url")
        {
            Content = JsonContent.Create(new { workerId = "mac-m4", workspaceId = WorkspaceA }),
        };
        crossTenantReq.Headers.Add("X-API-Key", "worker-key-31");
        using var crossTenantRes = await client.SendAsync(crossTenantReq);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantRes.StatusCode);

        // 4. Non-worker API key -> 403 Forbidden
        using var nonWorkerReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/worker/jobs/{jobId:D}/media/{sceneVisualId:D}/fetch-url")
        {
            Content = JsonContent.Create(new { workerId = "mac-m4", workspaceId = WorkspaceA }),
        };
        nonWorkerReq.Headers.Add("X-API-Key", "social-key-31");
        using var nonWorkerRes = await client.SendAsync(nonWorkerReq);
        Assert.Equal(HttpStatusCode.Forbidden, nonWorkerRes.StatusCode);

        // 5. Operator routes over HTTP: generate-visual & thumbnail/generate (and guest RBAC refusal)
        using var visualReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/projects/{projectA.Id:D}/scenes/scene-2/generate-visual")
        {
            Content = JsonContent.Create(new { overlayTitle = "Book a Demo" }),
        };
        visualReq.Headers.Add("Authorization", $"Bearer {OwnerUser:D}");
        using var visualRes = await client.SendAsync(visualReq);
        Assert.Equal(HttpStatusCode.OK, visualRes.StatusCode);
        var visualDto = await visualRes.Content.ReadFromJsonAsync<GeneratedSceneVisualDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal("scene-2", visualDto!.SceneId);

        using var thumbReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/projects/{projectA.Id:D}/thumbnail/generate");
        thumbReq.Headers.Add("Authorization", $"Bearer {OwnerUser:D}");
        using var thumbRes = await client.SendAsync(thumbReq);
        Assert.Equal(HttpStatusCode.OK, thumbRes.StatusCode);
        var thumbDto = await thumbRes.Content.ReadFromJsonAsync<GeneratedThumbnailDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(projectA.Id, thumbDto!.ProjectId);

        // ClientGuest lacks EditDrafts permission -> 403 Forbidden
        using var guestReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/projects/{projectA.Id:D}/thumbnail/generate");
        guestReq.Headers.Add("Authorization", $"Bearer {ClientGuestUser:D}");
        using var guestRes = await client.SendAsync(guestReq);
        Assert.Equal(HttpStatusCode.Forbidden, guestRes.StatusCode);

        // Demo workspace -> 403 demo_preview_only
        var (demoProject, _) = await SeedProjectWithStoryboardAsync(repo, WorkspaceDemo);
        using var demoReq = new HttpRequestMessage(
            HttpMethod.Post,
            $"/api/geek-video/projects/{demoProject.Id:D}/scenes/scene-1/generate-visual");
        demoReq.Headers.Add("Authorization", $"Bearer {DemoUser:D}");
        using var demoRes = await client.SendAsync(demoReq);
        Assert.Equal(HttpStatusCode.Forbidden, demoRes.StatusCode);
        var demoBody = await demoRes.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, demoBody.GetProperty("code").GetString());
    }

    [Fact]
    public void AddVideoServices_resolves_visual_generator_via_DI()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("http://localhost:5050"));
        services.AddStoreClients();
        services.AddVideoServices();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoVisualGenerator>());
        Assert.NotNull(ActivatorUtilities.CreateInstance<VideoProjectsController>(scope.ServiceProvider));
    }

    // ----- Test Host & Fakes -----

    private static async Task<WebApplication> StartTestApiAsync(
        InMemoryVideoRepository repo,
        StubWorkspaceStore workspaces,
        RepurposingMediaSettings mediaSettings,
        MediaUploadTokenSigner signer,
        InMemoryStagedMediaStore stagedStore,
        InMemoryVpsMediaClient vpsMedia,
        HttpImageGeneratorClient imgClient,
        RepurposingImageSettings imageSettings,
        TimeProvider clock)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services.AddSingleton(clock);
        builder.Services.AddSingleton<IVideoRepositoryClient>(repo);
        builder.Services.AddSingleton<IWorkspaceStore>(workspaces);
        builder.Services.AddSingleton<IWorkspaceMemberStore>(workspaces);
        builder.Services.AddSingleton(mediaSettings);
        builder.Services.AddSingleton(signer);
        builder.Services.AddSingleton(imageSettings);
        builder.Services.AddSingleton(imgClient);
        builder.Services.AddSingleton<IStagedMediaStore>(stagedStore);
        builder.Services.AddSingleton<IVpsMediaClient>(vpsMedia);
        builder.Services.AddScoped<DrawnMedia>();
        builder.Services.AddScoped<VideoGuardrailValidator>();
        builder.Services.AddSingleton<IHubContext<VideoHub>>(new RecordingHubContext());
        builder.Services.AddSingleton<VideoLiveEvents>();
        builder.Services.AddScoped(sp => new VideoRenderJobService(
            sp.GetRequiredService<IVideoRepositoryClient>(),
            sp.GetRequiredService<VideoGuardrailValidator>(),
            sp.GetRequiredService<VideoLiveEvents>(),
            sp.GetRequiredService<MediaUploadTokenSigner>(),
            sp.GetRequiredService<RepurposingMediaSettings>(),
            sp.GetRequiredService<IWorkspaceStore>(),
            sp.GetRequiredService<TimeProvider>()));
        builder.Services.AddScoped(sp => new VideoVisualGenerator(
            sp.GetRequiredService<IVideoRepositoryClient>(),
            sp.GetRequiredService<HttpImageGeneratorClient>(),
            sp.GetRequiredService<RepurposingImageSettings>(),
            sp.GetRequiredService<DrawnMedia>(),
            sp.GetRequiredService<VideoGuardrailValidator>(),
            sp.GetRequiredService<VideoLiveEvents>(),
            sp.GetRequiredService<TimeProvider>()));

        builder.Services.AddAuthentication("TestBearer")
            .AddScheme<AuthenticationSchemeOptions, TestBearerAuthHandler>("TestBearer", _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(VideoAuthConstants.ManagePolicy, policy =>
            {
                policy.AddAuthenticationSchemes("TestBearer");
                policy.RequireAuthenticatedUser();
            });

        builder.Services.AddControllers()
            .PartManager.ApplicationParts.Add(new AssemblyPart(typeof(VideoProjectsController).Assembly));

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<ApiKeyMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private sealed class TestBearerAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var header))
                return Task.FromResult(AuthenticateResult.NoResult());

            var value = header.ToString();
            if (!value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AuthenticateResult.NoResult());

            var sub = value["Bearer ".Length..].Trim();
            if (!Guid.TryParse(sub, out var userId))
                return Task.FromResult(AuthenticateResult.Fail("Invalid subject."));

            var claims = new List<Claim>
            {
                new("sub", userId.ToString("D")),
                new("scope", VideoAuthConstants.ManageScope),
            };
            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class FakeHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class RecordingHubContext : IHubContext<VideoHub>, IHubClients
    {
        public List<(string Group, string Method, object?[] Args)> Sent { get; } = [];
        public IHubClients Clients => this;
        public IGroupManager Groups => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => new Proxy(this, groupName);
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        IClientProxy IHubClients<IClientProxy>.Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();

        private sealed class Proxy(RecordingHubContext owner, string group) : IClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                owner.Sent.Add((group, method, args));
                return Task.CompletedTask;
            }
        }
    }

    private sealed class StubWorkspaceStore : IWorkspaceStore, IWorkspaceMemberStore
    {
        public static readonly Workspace AlphaWs = new(WorkspaceA, OwnerUser, "Alpha Studio", 10_000_000_000, DateTimeOffset.UnixEpoch, false);
        public static readonly Workspace BetaWs = new(WorkspaceB, OtherOwnerUser, "Beta Studio", 10_000_000_000, DateTimeOffset.UnixEpoch, false);
        public static readonly Workspace DemoWs = new(WorkspaceDemo, DemoUser, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, DateTimeOffset.UnixEpoch, true);

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId switch
            {
                _ when workspaceId == WorkspaceA => Result<Workspace>.Success(AlphaWs),
                _ when workspaceId == WorkspaceB => Result<Workspace>.Success(BetaWs),
                _ when workspaceId == WorkspaceDemo => Result<Workspace>.Success(DemoWs),
                _ => Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound),
            });

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId switch
            {
                _ when ownerUserId == OwnerUser => Result<Workspace>.Success(AlphaWs),
                _ when ownerUserId == OtherOwnerUser => Result<Workspace>.Success(BetaWs),
                _ when ownerUserId == DemoUser => Result<Workspace>.Success(DemoWs),
                _ => Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound),
            });

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            if (userId == OwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == ClientGuestUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ClientGuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == OtherOwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(BetaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceB, OtherOwnerUser, WorkspaceRoles.Owner, OtherOwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == DemoUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(DemoWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceDemo, DemoUser, WorkspaceRoles.Owner, DemoUser, DateTimeOffset.UnixEpoch))));
            return Task.FromResult(Result<WorkspaceMembership>.Failure("No membership.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubBrandBrainStore : IBrandBrainStore
    {
        public List<BrandPolicyRule> Rules { get; } = [];

        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<BrandProfile>.Failure("No profile.", StoreFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success(
                Rules.Where(r => r.WorkspaceId == workspaceId && (!activeOnly || r.IsActive)).ToList()));

        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryStagedMediaStore : IStagedMediaStore
    {
        public Dictionary<Guid, StagedMedia> Records { get; } = new();
        public List<Guid> DiscardedIds { get; } = [];

        public Task<Result<StagedMedia>> RecordDrawnAsync(Guid workspaceId, RecordDrawnMediaCommand command, CancellationToken ct = default)
        {
            var item = new StagedMedia(
                command.MediaId,
                workspaceId,
                command.Kind,
                MediaOrigins.Ai,
                command.RunId,
                command.Name,
                command.ContentType,
                DateTimeOffset.UtcNow,
                null,
                null,
                null,
                null);
            Records[command.MediaId] = item;
            return Task.FromResult(Result<StagedMedia>.Success(item));
        }

        public Task<Result<StagedMedia>> DiscardDrawnAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
        {
            if (!Records.TryGetValue(mediaId, out var item) || item.WorkspaceId != workspaceId)
                return Task.FromResult(Result<StagedMedia>.Failure("Not found.", StoreFailureCodes.NotFound));
            Records.Remove(mediaId);
            DiscardedIds.Add(mediaId);
            return Task.FromResult(Result<StagedMedia>.Success(item));
        }

        public Task<Result<StagedMedia>> GetAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> RecordUploadAsync(Guid workspaceId, RecordUploadCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<StagedMedia>>> RecordMadeAsync(Guid workspaceId, RecordMadeMediaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> RenameAsync(Guid workspaceId, Guid mediaId, RenameMediaCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<StagedMedia>> MarkStagingDeletedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<StagedMedia>>> ListUnsavedAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<StagedMedia>>> ListSavedOnStagingAsync(CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryVpsMediaClient : IVpsMediaClient
    {
        public Dictionary<(Guid WorkspaceId, Guid MediaId), byte[]> Stored { get; } = new();
        public List<Guid> DeletedIds { get; } = [];

        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct)
        {
            Stored[(workspaceId, mediaId)] = bytes;
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct)
        {
            if (!Stored.TryGetValue((workspaceId, mediaId), out var bytes))
                return Task.FromResult(Result<byte[]>.Failure("Media not found.", StoreFailureCodes.NotFound));
            if (bytes.LongLength > maxBytes)
                return Task.FromResult(Result<byte[]>.Failure("Media exceeds size limit.", StoreFailureCodes.InvalidRequest));
            return Task.FromResult(Result<byte[]>.Success(bytes));
        }

        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
        {
            DeletedIds.Add(mediaId);
            var removed = Stored.Remove((workspaceId, mediaId));
            return Task.FromResult(removed
                ? Result<bool>.Success(true)
                : Result<bool>.Failure("Not found.", StoreFailureCodes.NotFound));
        }

        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class InMemoryVideoRepository(TimeProvider clock) : IVideoRepositoryClient
    {
        public Dictionary<Guid, TenantBrandDto> Brands { get; } = new();
        public Dictionary<Guid, VideoProjectDto> Projects { get; } = new();
        public Dictionary<Guid, VideoStoryboardDto> Storyboards { get; } = new();
        public Dictionary<Guid, VideoShortDto> Shorts { get; } = new();
        public Dictionary<Guid, RenderJobDto> Jobs { get; } = new();

        public Result<VideoStoryboardDto>? NextUpsertStoryboardFailure { get; set; }
        public Result<VideoProjectDto>? NextUpdateProjectFailure { get; set; }
        public Result<RenderJobDto>? OverrideNextGetRenderJob { get; set; }
        public List<Guid> StoryboardReadProjectIds { get; } = [];
        public List<Guid> ShortsListProjectIds { get; } = [];

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Brands.TryGetValue(workspaceId, out var brand)
                ? Result<TenantBrandDto>.Success(brand)
                : Result<TenantBrandDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default)
        {
            var dto = new TenantBrandDto(
                workspaceId,
                command.Slug.Trim().ToLowerInvariant(),
                VideoBrandRules.CanonicalHost(command.CustomDomain),
                command.AppName.Trim(),
                command.LogoMediaId,
                command.FaviconMediaId,
                command.WatermarkMediaId,
                command.ThemeTokens ?? new ThemeTokensDto(),
                command.DefaultVoiceId ?? VideoBrandRules.DefaultVoiceId,
                command.DefaultFps ?? VideoBrandRules.DefaultFps,
                command.DefaultResolution ?? VideoBrandRules.DefaultResolution,
                command.BrandAssets ?? new Dictionary<string, string>(),
                clock.GetUtcNow());
            Brands[workspaceId] = dto;
            return Task.FromResult(Result<TenantBrandDto>.Success(dto));
        }

        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<VideoProjectDto>>.Success(
                Projects.Values.Where(p => p.WorkspaceId == workspaceId && (status is null || p.Status == status)).ToList()));

        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Projects.TryGetValue(projectId, out var p) && p.WorkspaceId == workspaceId
                ? Result<VideoProjectDto>.Success(p)
                : Result<VideoProjectDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default)
        {
            var now = clock.GetUtcNow();
            var dto = new VideoProjectDto(
                Guid.NewGuid(), workspaceId, command.SourceType, command.RagProjectId,
                command.SourcePageId, command.SourceUrl, command.SourceTitle, command.ContentAngle,
                VideoProjectStatuses.Draft, 1, command.LongFormMediaId, null, command.DurationMs,
                null, null, null, null, command.CreatedByUserId, now, now);
            Projects[dto.Id] = dto;
            return Task.FromResult(Result<VideoProjectDto>.Success(dto));
        }

        public Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default)
        {
            if (NextUpdateProjectFailure is { } failure)
            {
                NextUpdateProjectFailure = null;
                return Task.FromResult(failure);
            }

            if (!Projects.TryGetValue(projectId, out var p) || p.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Not found.", VideoFailureCodes.NotFound));
            if (p.Version != command.ExpectedVersion)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Version conflict.", VideoFailureCodes.Conflict));

            var updated = p with
            {
                SourceTitle = command.SourceTitle ?? p.SourceTitle,
                Status = command.Status ?? p.Status,
                LongFormMediaId = command.LongFormMediaId ?? p.LongFormMediaId,
                ThumbnailMediaId = command.ThumbnailMediaId ?? p.ThumbnailMediaId,
                DurationMs = command.DurationMs ?? p.DurationMs,
                LocalProjectPath = command.LocalProjectPath ?? p.LocalProjectPath,
                Version = p.Version + 1,
                UpdatedAt = clock.GetUtcNow(),
            };
            Projects[projectId] = updated;
            return Task.FromResult(Result<VideoProjectDto>.Success(updated));
        }

        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            StoryboardReadProjectIds.Add(projectId);
            return Task.FromResult(Storyboards.TryGetValue(projectId, out var board) && board.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(board)
                : Result<VideoStoryboardDto>.Failure("Storyboard not found.", VideoFailureCodes.NotFound));
        }

        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default)
        {
            if (NextUpsertStoryboardFailure is { } failure)
            {
                NextUpsertStoryboardFailure = null;
                return Task.FromResult(failure);
            }

            if (!Projects.TryGetValue(projectId, out var p) || p.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Not found.", VideoFailureCodes.NotFound));
            var existing = Storyboards.GetValueOrDefault(projectId);
            if (existing is null && command.ExpectedVersion != 0)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Version conflict.", VideoFailureCodes.Conflict));
            if (existing is not null && existing.Version != command.ExpectedVersion)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Version conflict.", VideoFailureCodes.Conflict));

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
                (existing?.Version ?? 0) + 1,
                clock.GetUtcNow());
            Storyboards[projectId] = dto;
            return Task.FromResult(Result<VideoStoryboardDto>.Success(dto));
        }

        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            ShortsListProjectIds.Add(projectId);
            return Task.FromResult(Result<IReadOnlyList<VideoShortDto>>.Success(
                Shorts.Values.Where(s => s.WorkspaceId == workspaceId && s.VideoProjectId == projectId).ToList()));
        }

        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default)
        {
            var now = clock.GetUtcNow();
            var dto = new VideoShortDto(
                Guid.NewGuid(), workspaceId, projectId, command.Title, command.HookText, command.SourceMode,
                command.SceneIds ?? [], command.StartMs, command.EndMs, command.CropMode, command.CaptionStyle,
                command.CtaText, null, null, null, VideoShortStatuses.Planned, now, now);
            Shorts[dto.Id] = dto;
            return Task.FromResult(Result<VideoShortDto>.Success(dto));
        }

        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<RenderJobDto>>.Success(
                Jobs.Values.Where(j => j.WorkspaceId == workspaceId && (projectId is null || j.VideoProjectId == projectId)).ToList()));

        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default)
        {
            if (OverrideNextGetRenderJob is { } overridden)
            {
                OverrideNextGetRenderJob = null;
                return Task.FromResult(overridden);
            }

            return Task.FromResult(Jobs.TryGetValue(jobId, out var j) && j.WorkspaceId == workspaceId
                ? Result<RenderJobDto>.Success(j)
                : Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));
        }

        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
