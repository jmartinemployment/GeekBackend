using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.Services.ContentCreator.Generation;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Video;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekAPI.Services.Workflow.Domain.Enums;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GeekBackend.Tests.Video;

/// <summary>
/// Sprint 5 Task 1 (stories 5.1, 5.2, 5.3): script, uploaded_video, and verified news_article
/// storyboard pipelines, uploaded_video upload-token minting, video_crop Short planning,
/// and GET /api/geek-video/news-articles.
/// </summary>
public sealed class VideoAdditionalInputsTests
{
    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000501");
    private static readonly Guid ReviewerUser = Guid.Parse("22222222-0000-0000-0000-000000000502");
    private static readonly Guid DemoUser = Guid.Parse("33333333-0000-0000-0000-000000000503");

    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000050a");
    private static readonly Guid WorkspaceDemo = Guid.Parse("dddddddd-0000-0000-0000-00000000050d");

    private static readonly DateTimeOffset FixedNow = new(2026, 4, 21, 15, 0, 0, TimeSpan.Zero);

    private static readonly ECDsa SigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string SigningKeyBase64 = Convert.ToBase64String(SigningKey.ExportPkcs8PrivateKey());
    private static readonly ECDsaSecurityKey PublicKey = new(ECDsa.Create(SigningKey.ExportParameters(false)));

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

    private static ClaimsPrincipal PrincipalOf(Guid userId, bool demoSignIn = false)
    {
        var claims = new List<Claim>
        {
            new("sub", userId.ToString("D")),
            new("scope", VideoAuthConstants.ManageScope),
        };
        if (demoSignIn)
            claims.Add(new Claim("email", "demo@example.com"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, JwtBearerDefaults.AuthenticationScheme));
    }

    private static string? ErrorCodeOf(ObjectResult result)
    {
        var json = JsonSerializer.Serialize(result.Value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static Task<TokenValidationResult> ValidateJwtAsync(string token, DateTimeOffset now) =>
        new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = MediaUploadToken.Issuer,
            ValidAudience = MediaUploadToken.Audience,
            IssuerSigningKey = PublicKey,
            ValidAlgorithms = [MediaUploadToken.Algorithm],
            ClockSkew = TimeSpan.Zero,
            LifetimeValidator = (notBefore, expires, _, _) => notBefore <= now.UtcDateTime && now.UtcDateTime < expires,
        });

    // ----- Software tutorials -----

    private sealed class LessonLlm(string reply) : IContentGenerationProvider, IContentProviderFactory
    {
        public List<ChatCompletionRequest> Requests { get; } = [];
        public LlmProviderType ProviderType => LlmProviderType.OpenAi;
        public string ModelFor(ChatCompletionRequest request) => "test";
        public IContentGenerationProvider Get(LlmProviderType providerType) => this;
        public IContentGenerationProvider GetDefault() => this;

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ChatCompletionResult(reply, "test", 1, 1));
        }
    }

    private static VideoStoryboardGenerator.GeneratedLessonScene LessonScene(
        string kind,
        int[]? lines = null,
        string narration = "",
        string heading = "",
        string screenshot = "",
        VideoStoryboardGenerator.GeneratedLessonPart[]? parts = null,
        string item = "",
        string target = "",
        string motionCue = "",
        string[]? pictures = null) =>
        new(kind, "", [.. lines ?? []], narration, heading, "", "", screenshot, [.. parts ?? []], item, target, motionCue, [.. pictures ?? []]);

    private static VideoStoryboardGenerator.GeneratedLessonPart LessonPart(string text, string cue = "", string marker = "", params string[] lines) =>
        new(text, cue, marker, [.. lines]);

    [Fact]
    public async Task Software_tutorial_script_keeps_every_word_and_asks_for_the_pictures_it_needs()
    {
        var repo = new InMemoryVideoRepo();
        const string script = """
            # Welcome
            This is Sample App. You can do this yourself.

            # Install it
            First, install the app. Drag the icon into your Applications folder. Then open it.
            """;
        var reply = JsonSerializer.Serialize(new
        {
            title = "Sample App",
            description = "Learn to install Sample App.",
            tags = new[] { "tutorial" },
            scenes = new object[]
            {
                // The model rewrites the narration, skips line 2, and repeats line 4. None of that may reach the video.
                LessonScene("title", [1], narration: "Reworded.", heading: "Sample App", pictures: ["Sample App icon"]),
                LessonScene("chapter", [3], heading: "Install it"),
                LessonScene("drag_to_target", [4], heading: "Install the app", item: "Sample App", target: "Applications", motionCue: "Drag the icon", pictures: ["Sample App icon", "A folder"]),
                LessonScene("screenshot", [4, 5], heading: "Open it", screenshot: "Sample App, just opened", parts: [LessonPart("Open the app", "Then open")]),
            },
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var llm = new LessonLlm(reply);
        var generator = new VideoStoryboardGenerator(
            repo, new VideoGuardrailValidator(), schemaGenerator: new GccSchemaConstrainedGenerator(), providers: llm, clock: new FakeTimeProvider(FixedNow));
        var project = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "Sample App", VideoContentAngles.SoftwareTutorial))).Value!;
        Assert.Equal(VideoContentAngles.SoftwareTutorial, project.ContentAngle);

        var result = await generator.GenerateAsync(
            WorkspaceA, project.Id, isDemo: false, viewer: null, new GenerateStoryboardCommand(ScriptText: script));

        Assert.True(result.IsSuccess, result.Error);
        var scenes = result.Value!.Scenes;
        Assert.Equal(
            "This is Sample App. You can do this yourself. First, install the app. Drag the icon into your Applications folder. Then open it.",
            string.Join(" ", scenes.Select(s => s.NarrationText)));
        Assert.All(scenes, s => Assert.Equal(VideoVisualPresets.ScreenClip, s.VisualPreset));
        Assert.All(scenes, s => Assert.False(s.ShortCandidate));

        var drag = scenes[2].Layers!;
        Assert.Equal(["lesson_card", "lesson_image", "lesson_image"], drag.Select(l => l.Kind));
        Assert.Equal("Install the app", drag[0].Text);
        Assert.Equal("Drag the icon", drag[0].Props!.Value.GetProperty("cue").GetString());
        Assert.Equal(1, drag[0].Props!.Value.GetProperty("target").GetProperty("image").GetInt32());
        Assert.Null(drag[1].MediaId);
        Assert.Equal("Sample App icon", drag[1].Props!.Value.GetProperty("request").GetString());

        var shot = Assert.Single(scenes[3].Layers!);
        Assert.Equal("screen_image", shot.Kind);
        Assert.Equal("Sample App, just opened", shot.Props!.Value.GetProperty("request").GetString());
        Assert.Equal("Then open", shot.Props!.Value.GetProperty("callouts")[0].GetProperty("cue").GetString());

        var request = Assert.Single(llm.Requests);
        var prompt = JsonSerializer.Serialize(request);
        Assert.Contains("3. First, install the app.", prompt, StringComparison.Ordinal);
        Assert.Contains("Plans and prices come after that, never before", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void Software_tutorial_script_lines_are_each_spoken_once_in_order_whatever_the_model_returns()
    {
        IReadOnlyList<int>?[][] answers =
        [
            [[1], [2, 3], [4]],
            [[4], [1], null],
            [[], [], []],
            [[2, 2, 99, -1], [1, 3]],
        ];
        foreach (var answer in answers)
            Assert.Equal([1, 2, 3, 4], VideoStoryboardGenerator.AssignScriptLines(answer, 4).SelectMany(l => l));
    }

    [Fact]
    public void Software_tutorial_steps_are_numbered_and_incomplete_cards_become_lists()
    {
        var scenes = VideoStoryboardGenerator.BuildLessonScenes(
        [
            LessonScene("title", narration: "Hello.", heading: "Hello"),
            LessonScene("chapter", narration: "Step one.", heading: "First"),
            LessonScene("columns", narration: "Pick one.", heading: "Plans", parts: [LessonPart("Only one")]),
            LessonScene("connect_nodes", narration: "Connect them.", heading: "Connect", item: "Kettle"),
            LessonScene("chapter", narration: "", heading: "Nothing is said here"),
            LessonScene("chapter", narration: "Step two.", heading: "Second"),
            LessonScene("columns", narration: "Compare.", heading: "Compare", parts: [LessonPart("A", "", "", "one"), LessonPart("B", "", "", "two", "three")]),
        ],
        scriptLines: null);

        JsonElement Props(int i) => scenes[i].Layers![0].Props!.Value;
        Assert.Equal(6, scenes.Count);
        Assert.True(Props(0).GetProperty("music").GetBoolean());
        Assert.Equal((1, 2), (Props(1).GetProperty("step").GetInt32(), Props(1).GetProperty("stepCount").GetInt32()));
        Assert.Equal((2, 2), (Props(4).GetProperty("step").GetInt32(), Props(4).GetProperty("stepCount").GetInt32()));
        Assert.Equal("list", Props(2).GetProperty("template").GetString());
        Assert.Equal("list", Props(3).GetProperty("template").GetString());
        Assert.Equal(2, Props(5).GetProperty("columns")[1].GetProperty("items").GetArrayLength());
        Assert.Equal(["Hello", "First", "First", "First", "Second", "Second"], scenes.Select((s, i) => i == 0 ? "Hello" : s.ChapterTitle));
    }

    // ----- 5.1 Script Input Pipeline -----

    [Fact]
    public async Task Script_storyboard_generation_builds_timed_scenes_and_surfaces_brand_policy_guardrails()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var profileId = Guid.NewGuid();
        var emptyJson = JsonDocument.Parse("{}").RootElement.Clone();
        var brandStore = new StubBrandBrainStore(
            new BrandProfile(
                profileId,
                WorkspaceA,
                null,
                BrandProfileKinds.BrandBase,
                "Acme Studio",
                "Acme Studio",
                "acme.example.com",
                "Visit acme.example.com for a walkthrough.",
                "https://acme.example.com/start",
                emptyJson,
                emptyJson,
                null,
                null,
                1,
                FixedNow,
                FixedNow),
            [
                new BrandPolicyRule(
                    Guid.NewGuid(),
                    WorkspaceA,
                    profileId,
                    BrandPolicyRuleTypes.BannedPhrase,
                    null,
                    "guaranteed results",
                    "Do not promise guaranteed results.",
                    BrandPolicySeverities.Blocker,
                    true,
                    FixedNow,
                    FixedNow),
            ]);
        var validator = new VideoGuardrailValidator(brandStore);
        var generator = new VideoStoryboardGenerator(repo, validator, brandStore, clock: clock);

        var project = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "Weekly Automation Script"))).Value!;

        var emptyResult = await generator.GenerateAsync(
            WorkspaceA, project.Id, isDemo: false, viewer: null, new GenerateStoryboardCommand(ScriptText: "   "));
        Assert.False(emptyResult.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, emptyResult.ErrorCode);

        var oversizedResult = await generator.GenerateAsync(
            WorkspaceA,
            project.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(ScriptText: new string('a', VideoStoryboardGenerator.MaxScriptCharacters + 1)));
        Assert.False(oversizedResult.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, oversizedResult.ErrorCode);

        var cleanScript = """
            # Opening Hook
            Small businesses spend hours each week copying lead details between intake forms and spreadsheets.

            # Step One
            Connect your intake form directly to your customer tracker so every new inquiry arrives cleanly in seconds.

            # Step Two
            Trigger a friendly confirmation email automatically so no prospective customer waits for a reply.

            # Call To Action
            Visit acme.example.com to map out your first workflow today.
            """;

        var ok = await generator.GenerateAsync(
            WorkspaceA,
            project.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(ScriptText: cleanScript));

        Assert.True(ok.IsSuccess, ok.Error);
        var storyboard = ok.Value!;
        Assert.Equal(VideoAspectRatios.Landscape16x9, storyboard.AspectRatio);
        Assert.True(storyboard.GuardrailReport.Passed);
        Assert.Equal(4, storyboard.Scenes.Count);
        Assert.Equal(VideoVisualPresets.LogoIntro, storyboard.Scenes[0].VisualPreset);
        Assert.Equal(VideoVisualPresets.MascotExplainer, storyboard.Scenes[1].VisualPreset);
        Assert.Equal(VideoVisualPresets.FeatureCallout, storyboard.Scenes[2].VisualPreset);
        Assert.Equal(VideoVisualPresets.CtaOutro, storyboard.Scenes[3].VisualPreset);
        Assert.True(storyboard.Scenes[1].ShortCandidate);
        Assert.True(storyboard.Scenes[2].ShortCandidate);
        Assert.All(storyboard.Scenes, s => Assert.True(s.EstimatedDurationMs >= 3_000));

        var updatedProject = (await repo.GetProjectAsync(WorkspaceA, project.Id)).Value!;
        Assert.Equal(VideoProjectStatuses.StoryboardReady, updatedProject.Status);

        // Now submit a script violating workspace BrandPolicyRule, em dash, and banned abbreviation.
        const string emDash = "\u2014";
        var bannedAbbrev = "SM" + "Bs";
        var violatingScript = $"""
            # Hook
            This workflow delivers guaranteed results for {bannedAbbrev} {emDash} every single day.

            # Next Step
            Book a session today.
            """;
        var flagged = await generator.GenerateAsync(
            WorkspaceA,
            project.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(ScriptText: violatingScript));

        Assert.True(flagged.IsSuccess, flagged.Error);
        var report = flagged.Value!.GuardrailReport;
        Assert.False(report.Passed);
        Assert.True(report.ErrorCount >= 3, $"Expected at least 3 guardrail errors, got {report.ErrorCount}.");
        Assert.Contains(report.Issues, i => i.Code == CopyViolationCodes.BannedPhrase);
        Assert.Contains(report.Issues, i => i.Code == CopyViolationCodes.BannedRegex);
        Assert.Contains(report.Issues, i => i.Code == CopyViolationCodes.DashCharacter);
    }

    // ----- 5.3 Verified News Article Pipeline -----

    [Fact]
    public async Task News_articles_endpoint_queries_GeekRepository_and_clamps_days_and_generates_grounded_storyboard()
    {
        var clock = new FakeTimeProvider(FixedNow);
        var capturedRequests = new List<Uri>();
        var handler = new StubHttpMessageHandler(req =>
        {
            capturedRequests.Add(req.RequestUri!);
            var payload = new[]
            {
                new
                {
                    id = Guid.NewGuid(),
                    topic = "ai-news",
                    resolvedUrl = "https://news.example.com/ai-bookkeeping-release",
                    metadata = new
                    {
                        headline = "New automated bookkeeping assistant launches for small businesses",
                        publisherName = "Tech Chronicle",
                        datePublished = "2026-04-20T12:00:00Z",
                    },
                },
                new
                {
                    id = Guid.NewGuid(),
                    topic = "ai-news",
                    resolvedUrl = "https://news.example.com/older-item",
                    metadata = new
                    {
                        headline = "Cloud vendors expand local support programs",
                        publisherName = "Business Wire",
                        datePublished = "2026-04-18T08:00:00Z",
                    },
                },
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
        });
        var httpFactory = new StubHttpClientFactory(handler);

        var repo = new InMemoryVideoRepo();
        var workspaces = new StubWorkspaceStore();
        var validator = new VideoGuardrailValidator();
        var generator = new VideoStoryboardGenerator(repo, validator, clock: clock, httpClients: httpFactory);

        var controller = new VideoProjectsController(
            repo,
            workspaces,
            members: workspaces,
            storyboardGenerator: generator,
            httpClients: httpFactory,
            clock: clock)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(ReviewerUser) },
            },
        };

        var listRes = Assert.IsType<OkObjectResult>(await controller.ListNewsArticles(topic: "ai-news", days: 99, CancellationToken.None));
        var newsResp = Assert.IsType<VerifiedNewsArticlesResponse>(listRes.Value);
        Assert.Equal("ai-news", newsResp.Topic);
        Assert.Equal(30, newsResp.Days);
        Assert.Equal(2, newsResp.Articles.Count);
        Assert.Equal("New automated bookkeeping assistant launches for small businesses", newsResp.Articles[0].Headline);
        Assert.Equal("Tech Chronicle", newsResp.Articles[0].PublisherName);
        Assert.Contains("repo/news/verified?topic=ai-news&since=2026-03-22", capturedRequests[0].ToString(), StringComparison.Ordinal);

        // Create news_article project and generate storyboard grounded strictly in verified article.
        var project = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.NewsArticle,
                "Bookkeeping Assistant News",
                VideoContentAngles.News,
                SourceUrl: "https://news.example.com/ai-bookkeeping-release"))).Value!;

        var generated = await generator.GenerateAsync(WorkspaceA, project.Id, isDemo: false);
        Assert.True(generated.IsSuccess, generated.Error);
        var storyboard = generated.Value!;
        Assert.True(storyboard.GuardrailReport.Passed);
        Assert.Contains("New automated bookkeeping assistant launches for small businesses", storyboard.Description, StringComparison.Ordinal);
        Assert.Contains("Tech Chronicle", storyboard.Description, StringComparison.Ordinal);
        Assert.Contains("https://news.example.com/ai-bookkeeping-release", storyboard.Description, StringComparison.Ordinal);
        Assert.Contains(storyboard.Scenes, s => s.NarrationText.Contains("Tech Chronicle", StringComparison.Ordinal));
        Assert.Contains(storyboard.Scenes, s => s.ShortCandidate);

        // Unmatched news URL without explicit verified headline must fail closed (404 not_found).
        var missingProject = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.NewsArticle,
                "Unverified Story",
                VideoContentAngles.News,
                SourceUrl: "https://news.example.com/not-in-verified-feed"))).Value!;

        var failed = await generator.GenerateAsync(WorkspaceA, missingProject.Id, isDemo: false);
        Assert.False(failed.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotFound, failed.ErrorCode);

        // Explicit verified news fields work cleanly when GeekRepository HTTP client is not injected.
        var offlineGenerator = new VideoStoryboardGenerator(repo, validator, clock: clock);
        var offlineMissing = await offlineGenerator.GenerateAsync(WorkspaceA, missingProject.Id, isDemo: false);
        Assert.False(offlineMissing.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, offlineMissing.ErrorCode);

        var explicitOk = await offlineGenerator.GenerateAsync(
            WorkspaceA,
            missingProject.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(
                NewsHeadline: "Open source voice models speed up local workflows",
                NewsPublisher: "AI Weekly",
                NewsUrl: "https://news.example.com/open-voice",
                NewsPublishedAt: FixedNow));
        Assert.True(explicitOk.IsSuccess, explicitOk.Error);
        Assert.True(explicitOk.Value!.GuardrailReport.Passed);
        Assert.Contains("AI Weekly", explicitOk.Value.Description, StringComparison.Ordinal);
    }

    // ----- 5.2 Uploaded Video Upload Token, Chapter Storyboard & video_crop Shorts -----

    [Fact]
    public async Task Project_upload_token_enforces_video_mime_types_filename_sanitization_and_demo_refusal()
    {
        var clock = new FakeTimeProvider(FixedNow);
        var mediaSettings = ConfiguredMedia();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);
        var repo = new InMemoryVideoRepo();
        var workspaces = new StubWorkspaceStore();

        VideoProjectsController BuildCtrl(Guid userId, bool demoSignIn = false) => new(
            repo,
            workspaces,
            members: workspaces,
            uploadTokenSigner: signer,
            mediaSettings: mediaSettings,
            clock: clock)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = PrincipalOf(userId, demoSignIn) },
            },
        };

        var ownerCtrl = BuildCtrl(OwnerUser);

        foreach (var mime in new[] { "video/mp4", "video/quicktime", "video/webm" })
        {
            var ok = Assert.IsType<OkObjectResult>(await ownerCtrl.MintProjectUploadToken(
                new VideoProjectsController.ProjectUploadTokenRequest(mime, @"C:\clips\demo-recording.mp4"),
                CancellationToken.None));
            var view = Assert.IsType<VideoProjectsController.ProjectUploadTokenView>(ok.Value);
            Assert.NotEqual(Guid.Empty, view.MediaId);
            Assert.Equal("https://media.studio.test/upload", view.UploadUrl);
            Assert.Equal(VideoProjectsController.DefaultProjectVideoMaxBytes, view.MaxBytes);

            var validated = await ValidateJwtAsync(view.Token, FixedNow);
            Assert.True(validated.IsValid, validated.Exception?.Message);
            Assert.Equal(WorkspaceA.ToString("D"), validated.Claims[MediaUploadToken.WorkspaceClaim]?.ToString());
            Assert.Equal(view.MediaId.ToString("D"), validated.Claims[MediaUploadToken.MediaClaim]?.ToString());
            Assert.Equal(mime, validated.Claims[MediaUploadToken.ContentTypeClaim]?.ToString());
            Assert.Equal("demo-recording.mp4", validated.Claims[MediaUploadToken.NameClaim]?.ToString());
        }

        // Disallowed MIME types (image/png, text/html) -> 400 invalid_request
        foreach (var badMime in new[] { "image/png", "text/html", "application/pdf", "" })
        {
            var bad = Assert.IsType<ObjectResult>(await ownerCtrl.MintProjectUploadToken(
                new VideoProjectsController.ProjectUploadTokenRequest(badMime, "clip.mp4"),
                CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, bad.StatusCode);
            Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(bad));
        }

        // Bad filenames (. / ..) -> 400 invalid_request
        foreach (var badName in new[] { ".", "..", "nested/..", "bad\nname.mp4" })
        {
            var bad = Assert.IsType<ObjectResult>(await ownerCtrl.MintProjectUploadToken(
                new VideoProjectsController.ProjectUploadTokenRequest("video/mp4", badName),
                CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, bad.StatusCode);
            Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(bad));
        }

        // Bad maxBytes -> 400 invalid_request
        var overMax = Assert.IsType<ObjectResult>(await ownerCtrl.MintProjectUploadToken(
            new VideoProjectsController.ProjectUploadTokenRequest("video/mp4", "clip.mp4", MediaUploadToken.MaxUploadBytes + 1),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, overMax.StatusCode);
        Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(overMax));

        // Demo workspace -> 403 demo_preview_only
        var demoCtrl = BuildCtrl(DemoUser);
        var demoRefusal = Assert.IsType<ObjectResult>(await demoCtrl.MintProjectUploadToken(
            new VideoProjectsController.ProjectUploadTokenRequest("video/mp4", "clip.mp4"),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoRefusal.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, ErrorCodeOf(demoRefusal));

        // Reviewer lacks StartRuns -> 403
        var reviewerCtrl = BuildCtrl(ReviewerUser);
        var reviewerRefusal = Assert.IsType<ObjectResult>(await reviewerCtrl.MintProjectUploadToken(
            new VideoProjectsController.ProjectUploadTokenRequest("video/mp4", "clip.mp4"),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, reviewerRefusal.StatusCode);
    }

    [Fact]
    public async Task Uploaded_video_generates_chapterized_storyboard_and_plans_video_crop_shorts_without_affecting_native_projects()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var validator = new VideoGuardrailValidator();
        var generator = new VideoStoryboardGenerator(repo, validator, clock: clock);
        var shortsService = new VideoShortsService(repo, guardrailValidator: validator, clock: clock);

        // Missing LongFormMediaId -> 409 conflict
        var unuploaded = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.UploadedVideo, "No Media Yet"))).Value!;
        var missingMedia = await generator.GenerateAsync(
            WorkspaceA,
            unuploaded.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(Chapters: [new TranscriptChapterInput(0, 10_000, "Intro", "Hello.")]));
        Assert.False(missingMedia.IsSuccess);
        Assert.Equal(VideoFailureCodes.Conflict, missingMedia.ErrorCode);

        // Uploaded project with LongFormMediaId
        var mediaId = Guid.NewGuid();
        var uploaded = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Webinar Recording",
                LongFormMediaId: mediaId,
                DurationMs: 90_000))).Value!;

        // Invalid chapter range (startMs >= endMs) -> 400 invalid_request
        var badRange = await generator.GenerateAsync(
            WorkspaceA,
            uploaded.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(Chapters: [new TranscriptChapterInput(15_000, 15_000, "Bad")]));
        Assert.False(badRange.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, badRange.ErrorCode);

        // Valid chapters -> source_segment layers + exact durations
        var chapterResult = await generator.GenerateAsync(
            WorkspaceA,
            uploaded.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(Chapters:
            [
                new TranscriptChapterInput(0, 15_000, "Intro", "Welcome to the small businesses workflow session."),
                new TranscriptChapterInput(15_000, 45_000, "Core Demo", "Here is how automated routing saves two hours every day."),
                new TranscriptChapterInput(45_000, 90_000, "Wrap Up", "Thanks for watching today."),
            ]));
        Assert.True(chapterResult.IsSuccess, chapterResult.Error);
        var board = chapterResult.Value!;
        Assert.Equal(3, board.Scenes.Count);
        Assert.Equal(30_000, board.Scenes[1].EstimatedDurationMs);
        var segmentLayer = Assert.Single(board.Scenes[1].Layers!, l => l.Kind == VideoStoryboardGenerator.SourceSegmentLayerKind);
        Assert.Equal(mediaId, segmentLayer.MediaId);
        Assert.Equal(15_000, segmentLayer.Props!.Value.GetProperty("startMs").GetInt32());
        Assert.Equal(45_000, segmentLayer.Props!.Value.GetProperty("endMs").GetInt32());

        // Plan Shorts default cropMode -> video_crop + center_reframe with extracted startMs/endMs
        var defaultPlan = await shortsService.PlanShortsAsync(WorkspaceA, uploaded.Id);
        Assert.True(defaultPlan.IsSuccess, defaultPlan.Error);
        var cropShort = Assert.Single(defaultPlan.Value!.Shorts);
        Assert.Equal(VideoShortSourceModes.VideoCrop, cropShort.SourceMode);
        Assert.Equal(VideoShortCropModes.CenterReframe, cropShort.CropMode);
        Assert.Equal(15_000, cropShort.StartMs);
        Assert.Equal(45_000, cropShort.EndMs);

        // Plan Shorts with branded_split cropMode
        var splitPlan = await shortsService.PlanShortsAsync(
            WorkspaceA,
            uploaded.Id,
            new PlanShortsCommand(ReplaceExistingPlanned: true, CropMode: VideoShortCropModes.BrandedSplit));
        Assert.True(splitPlan.IsSuccess, splitPlan.Error);
        var splitShort = Assert.Single(splitPlan.Value!.Shorts);
        Assert.Equal(VideoShortSourceModes.VideoCrop, splitShort.SourceMode);
        Assert.Equal(VideoShortCropModes.BrandedSplit, splitShort.CropMode);
        Assert.Equal(15_000, splitShort.StartMs);
        Assert.Equal(45_000, splitShort.EndMs);

        // Reject native_vertical or unknown cropMode on uploaded_video
        var badCrop = await shortsService.PlanShortsAsync(
            WorkspaceA,
            uploaded.Id,
            new PlanShortsCommand(CropMode: VideoShortCropModes.NativeVertical));
        Assert.False(badCrop.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, badCrop.ErrorCode);

        // Transcript-only uploaded_video splits evenly across DurationMs
        var transcriptUploaded = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Transcript Clip",
                LongFormMediaId: mediaId,
                DurationMs: 60_000))).Value!;
        var transcriptBoard = await generator.GenerateAsync(
            WorkspaceA,
            transcriptUploaded.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(TranscriptText: "First paragraph for intro.\n\nSecond paragraph for main demo.\n\nThird paragraph for outro."));
        Assert.True(transcriptBoard.IsSuccess, transcriptBoard.Error);
        Assert.Equal(3, transcriptBoard.Value!.Scenes.Count);
        Assert.Equal(20_000, transcriptBoard.Value.Scenes[0].EstimatedDurationMs);
        Assert.Equal(20_000, transcriptBoard.Value.Scenes[1].EstimatedDurationMs);
        Assert.Equal(20_000, transcriptBoard.Value.Scenes[2].EstimatedDurationMs);

        // Non-uploaded project (script) MUST stay native_scenes + native_vertical and reject video_crop modes
        var scriptProject = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "Native Script Project"))).Value!;
        var scriptBoard = await generator.GenerateAsync(
            WorkspaceA,
            scriptProject.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(ScriptText: "Intro beat.\n\nMiddle highlight for small businesses.\n\nOutro call to action."));
        Assert.True(scriptBoard.IsSuccess, scriptBoard.Error);

        var nativePlan = await shortsService.PlanShortsAsync(WorkspaceA, scriptProject.Id);
        Assert.True(nativePlan.IsSuccess, nativePlan.Error);
        var nativeShort = Assert.Single(nativePlan.Value!.Shorts);
        Assert.Equal(VideoShortSourceModes.NativeScenes, nativeShort.SourceMode);
        Assert.Equal(VideoShortCropModes.NativeVertical, nativeShort.CropMode);
        Assert.Null(nativeShort.StartMs);
        Assert.Null(nativeShort.EndMs);

        var forbiddenCropOnNative = await shortsService.PlanShortsAsync(
            WorkspaceA,
            scriptProject.Id,
            new PlanShortsCommand(CropMode: VideoShortCropModes.CenterReframe));
        Assert.False(forbiddenCropOnNative.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, forbiddenCropOnNative.ErrorCode);
    }

    // ----- HTTP Pipeline Backward Compatibility (Empty Body & JSON Body) -----

    [Fact]
    public async Task Generate_storyboard_endpoint_accepts_empty_body_without_content_type_and_json_command_body()
    {
        var clock = new FakeTimeProvider(FixedNow);
        var repo = new InMemoryVideoRepo();
        var workspaces = new StubWorkspaceStore();
        var newsHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new[]
                {
                    new
                    {
                        id = Guid.NewGuid(),
                        topic = "ai-news",
                        resolvedUrl = "https://news.example.com/empty-body-news",
                        metadata = new
                        {
                            headline = "AI calendar tools simplify scheduling for small businesses",
                            publisherName = "Daily Brief",
                            datePublished = "2026-04-21T09:00:00Z",
                        },
                    },
                }),
                Encoding.UTF8,
                "application/json"),
        });
        var httpFactory = new StubHttpClientFactory(newsHandler);
        var mediaSettings = ConfiguredMedia();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("Test")
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("Test", _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(VideoAuthConstants.ManagePolicy, p => p.RequireAuthenticatedUser());
        builder.Services.AddSingleton<IVideoRepositoryClient>(repo);
        builder.Services.AddSingleton<IWorkspaceStore>(workspaces);
        builder.Services.AddSingleton<IWorkspaceMemberStore>(workspaces);
        builder.Services.AddSingleton<IHttpClientFactory>(httpFactory);
        builder.Services.AddSingleton(mediaSettings);
        builder.Services.AddSingleton(signer);
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddSingleton<VideoGuardrailValidator>();
        builder.Services.AddSingleton(sp => new VideoStoryboardGenerator(
            repo,
            sp.GetRequiredService<VideoGuardrailValidator>(),
            clock: clock,
            httpClients: httpFactory));
        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(m =>
            {
                m.ApplicationParts.Clear();
                m.ApplicationParts.Add(new AssemblyPart(typeof(VideoProjectsController).Assembly));
                m.FeatureProviders.Clear();
                m.FeatureProviders.Add(new OnlyVideoProjectsControllerFeatureProvider());
            });

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Test", OwnerUser.ToString("D"));

        // 1. Empty body with NO Content-Type header (backward compatible with existing callers!)
        var newsProject = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.NewsArticle,
                "Calendar News",
                VideoContentAngles.News,
                SourceUrl: "https://news.example.com/empty-body-news"))).Value!;

        using var emptyReq = new HttpRequestMessage(HttpMethod.Post, $"/api/geek-video/projects/{newsProject.Id:D}/storyboard/generate");
        using var emptyRes = await client.SendAsync(emptyReq);
        Assert.Equal(HttpStatusCode.OK, emptyRes.StatusCode);
        var newsBoard = await emptyRes.Content.ReadFromJsonAsync<VideoStoryboardDto>();
        Assert.NotNull(newsBoard);
        Assert.Contains("Daily Brief", newsBoard!.Description, StringComparison.Ordinal);

        // 2. JSON body with scriptText
        var scriptProject = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "HTTP Script"))).Value!;

        using var scriptRes = await client.PostAsJsonAsync(
            $"/api/geek-video/projects/{scriptProject.Id:D}/storyboard/generate",
            new GenerateStoryboardCommand(ScriptText: "Intro line.\n\nMain walkthrough for small businesses.\n\nWrap up."));
        Assert.Equal(HttpStatusCode.OK, scriptRes.StatusCode);
        var scriptBoard = await scriptRes.Content.ReadFromJsonAsync<VideoStoryboardDto>();
        Assert.NotNull(scriptBoard);
        Assert.Equal(3, scriptBoard!.Scenes.Count);

        // 3. GET /api/geek-video/news-articles
        using var newsListRes = await client.GetAsync("/api/geek-video/news-articles?topic=ai-news&days=7");
        Assert.Equal(HttpStatusCode.OK, newsListRes.StatusCode);
        var listedNews = await newsListRes.Content.ReadFromJsonAsync<VerifiedNewsArticlesResponse>();
        Assert.NotNull(listedNews);
        Assert.Single(listedNews!.Articles);

        // 4. POST /api/geek-video/projects/upload-token
        using var tokenRes = await client.PostAsJsonAsync(
            "/api/geek-video/projects/upload-token",
            new VideoProjectsController.ProjectUploadTokenRequest("video/mp4", "recording.mp4"));
        Assert.Equal(HttpStatusCode.OK, tokenRes.StatusCode);
    }

    // ----- Sprint 5 Final Review Invariants & Video-Crop Scenes -----

    [Fact]
    public async Task Short_cropMode_sourceMode_invariant_enforced_in_UpdateShort_and_EnqueueShortRender()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var validator = new VideoGuardrailValidator();
        var shortsService = new VideoShortsService(repo, guardrailValidator: validator, clock: clock);
        var renderJobs = new VideoRenderJobService(repo, validator, clock: clock);

        var mediaId = Guid.NewGuid();
        var uploaded = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Uploaded Clip",
                LongFormMediaId: mediaId,
                DurationMs: 60_000))).Value!;

        var videoCropShort = (await repo.CreateShortAsync(
            WorkspaceA,
            uploaded.Id,
            new CreateVideoShortCommand(
                "Crop Short",
                HookText: "Watch this workflow",
                SourceMode: VideoShortSourceModes.VideoCrop,
                StartMs: 0,
                EndMs: 25_000,
                CropMode: VideoShortCropModes.CenterReframe))).Value!;

        // video_crop rejects native_vertical on UpdateShortAsync
        var badCropUpdate = await shortsService.UpdateShortAsync(
            WorkspaceA,
            uploaded.Id,
            videoCropShort.Id,
            new UpdateVideoShortCommand(CropMode: VideoShortCropModes.NativeVertical));
        Assert.False(badCropUpdate.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, badCropUpdate.ErrorCode);

        // video_crop accepts branded_split on UpdateShortAsync
        var okCropUpdate = await shortsService.UpdateShortAsync(
            WorkspaceA,
            uploaded.Id,
            videoCropShort.Id,
            new UpdateVideoShortCommand(CropMode: VideoShortCropModes.BrandedSplit));
        Assert.True(okCropUpdate.IsSuccess, okCropUpdate.Error);
        Assert.Equal(VideoShortCropModes.BrandedSplit, okCropUpdate.Value!.CropMode);

        // native_scenes rejects center_reframe and branded_split on UpdateShortAsync
        var scriptProject = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "Native Script"))).Value!;
        var nativeShort = (await repo.CreateShortAsync(
            WorkspaceA,
            scriptProject.Id,
            new CreateVideoShortCommand(
                "Native Short",
                HookText: "Quick tip",
                SourceMode: VideoShortSourceModes.NativeScenes,
                SceneIds: ["scene-1"],
                CropMode: VideoShortCropModes.NativeVertical))).Value!;

        foreach (var forbiddenCrop in new[] { VideoShortCropModes.CenterReframe, VideoShortCropModes.BrandedSplit })
        {
            var badNativeUpdate = await shortsService.UpdateShortAsync(
                WorkspaceA,
                scriptProject.Id,
                nativeShort.Id,
                new UpdateVideoShortCommand(CropMode: forbiddenCrop));
            Assert.False(badNativeUpdate.IsSuccess);
            Assert.Equal(VideoFailureCodes.InvalidRequest, badNativeUpdate.ErrorCode);
        }

        // Defensive check in EnqueueShortRenderAsync rejects incompatible persisted cropMode vs sourceMode
        var corruptVideoCrop = (await repo.CreateShortAsync(
            WorkspaceA,
            uploaded.Id,
            new CreateVideoShortCommand(
                "Corrupt Video Crop",
                SourceMode: VideoShortSourceModes.VideoCrop,
                CropMode: VideoShortCropModes.NativeVertical))).Value!;
        var corruptVideoCropRender = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, uploaded.Id, corruptVideoCrop.Id, isDemo: false);
        Assert.False(corruptVideoCropRender.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, corruptVideoCropRender.ErrorCode);

        var corruptNative = (await repo.CreateShortAsync(
            WorkspaceA,
            scriptProject.Id,
            new CreateVideoShortCommand(
                "Corrupt Native",
                SourceMode: VideoShortSourceModes.NativeScenes,
                SceneIds: ["scene-1"],
                CropMode: VideoShortCropModes.CenterReframe))).Value!;
        var corruptNativeRender = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, scriptProject.Id, corruptNative.Id, isDemo: false);
        Assert.False(corruptNativeRender.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, corruptNativeRender.ErrorCode);
    }

    [Fact]
    public async Task EnqueueShortRenderAsync_attaches_matched_chapter_scenes_for_video_crop_and_tolerates_missing_storyboard()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var validator = new VideoGuardrailValidator();
        var generator = new VideoStoryboardGenerator(repo, validator, clock: clock);
        var renderJobs = new VideoRenderJobService(repo, validator, clock: clock);

        var mediaId = Guid.NewGuid();
        var uploadedWithBoard = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Chapterized Demo",
                LongFormMediaId: mediaId,
                DurationMs: 90_000))).Value!;

        var boardRes = await generator.GenerateAsync(
            WorkspaceA,
            uploadedWithBoard.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(Chapters:
            [
                new TranscriptChapterInput(0, 15_000, "Intro", "Opening welcome transcript."),
                new TranscriptChapterInput(15_000, 45_000, "Automation Setup", "Connect your intake forms in two clicks."),
                new TranscriptChapterInput(45_000, 90_000, "Live Result", "Watch every lead sync cleanly into your tracker."),
            ]));
        Assert.True(boardRes.IsSuccess, boardRes.Error);

        // Short references scene-3 then scene-2: RenderSpec.Scenes must preserve SceneIds order.
        var cropShort = (await repo.CreateShortAsync(
            WorkspaceA,
            uploadedWithBoard.Id,
            new CreateVideoShortCommand(
                "Ordered Chapters Clip",
                HookText: "Two clicks to automate intake",
                SourceMode: VideoShortSourceModes.VideoCrop,
                SceneIds: ["scene-3", "scene-2", "scene-missing"],
                StartMs: 15_000,
                EndMs: 60_000,
                CropMode: VideoShortCropModes.BrandedSplit))).Value!;

        var jobWithScenes = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, uploadedWithBoard.Id, cropShort.Id, isDemo: false);
        Assert.True(jobWithScenes.IsSuccess, jobWithScenes.Error);
        var attachedScenes = jobWithScenes.Value!.RenderSpec.Scenes;
        Assert.NotNull(attachedScenes);
        Assert.Equal(["scene-3", "scene-2"], attachedScenes!.Select(s => s.SceneId).ToArray());
        Assert.Equal("Watch every lead sync cleanly into your tracker.", attachedScenes[0].NarrationText);
        Assert.Equal("Connect your intake forms in two clicks.", attachedScenes[1].NarrationText);
        Assert.Equal(mediaId, jobWithScenes.Value.RenderSpec.SourceMediaId);
        Assert.Equal(VideoShortCropModes.BrandedSplit, jobWithScenes.Value.RenderSpec.CropMode);

        // Fail closed when storyboard store returns StoreUnavailable
        repo.StoryboardReadErrorCode = VideoFailureCodes.StoreUnavailable;
        var unavailableRes = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, uploadedWithBoard.Id, cropShort.Id, isDemo: false);
        Assert.False(unavailableRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, unavailableRes.ErrorCode);
        repo.StoryboardReadErrorCode = null;

        // Storyboard-less uploaded_video Short (NotFound) still succeeds with Scenes == null
        var uploadedWithoutBoard = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Raw Upload Without Storyboard",
                LongFormMediaId: mediaId,
                DurationMs: 45_000))).Value!;

        var storyboardlessShort = (await repo.CreateShortAsync(
            WorkspaceA,
            uploadedWithoutBoard.Id,
            new CreateVideoShortCommand(
                "No Storyboard Clip",
                HookText: "Direct crop without storyboard",
                SourceMode: VideoShortSourceModes.VideoCrop,
                SceneIds: ["scene-1"],
                StartMs: 5_000,
                EndMs: 30_000,
                CropMode: VideoShortCropModes.CenterReframe))).Value!;

        var jobWithoutScenes = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, uploadedWithoutBoard.Id, storyboardlessShort.Id, isDemo: false);
        Assert.True(jobWithoutScenes.IsSuccess, jobWithoutScenes.Error);
        Assert.Null(jobWithoutScenes.Value!.RenderSpec.Scenes);
        Assert.Equal(mediaId, jobWithoutScenes.Value.RenderSpec.SourceMediaId);
    }

    [Fact]
    public async Task Storyboard_generator_caps_uploaded_chapters_and_deterministic_script_segments_at_100()
    {
        var repo = new InMemoryVideoRepo();
        var clock = new FakeTimeProvider(FixedNow);
        var validator = new VideoGuardrailValidator();
        var generator = new VideoStoryboardGenerator(repo, validator, clock: clock);

        var uploaded = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(
                VideoSourceTypes.UploadedVideo,
                "Many Chapters Video",
                LongFormMediaId: Guid.NewGuid(),
                DurationMs: 200_000))).Value!;

        var tooManyChapters = Enumerable.Range(0, VideoStoryboardGenerator.MaxChapters + 1)
            .Select(i => new TranscriptChapterInput(i * 1_000, (i + 1) * 1_000, $"Chapter {i + 1}", $"Text {i + 1}."))
            .ToList();
        var rejected = await generator.GenerateAsync(
            WorkspaceA,
            uploaded.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(Chapters: tooManyChapters));
        Assert.False(rejected.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, rejected.ErrorCode);

        var scriptProject = (await repo.CreateProjectAsync(
            WorkspaceA,
            new CreateVideoProjectCommand(VideoSourceTypes.Script, "Many Segments Script"))).Value!;
        var longParagraphScript = string.Join("\n\n", Enumerable.Range(1, 120).Select(i => $"Beat number {i} for small businesses."));
        var capped = await generator.GenerateAsync(
            WorkspaceA,
            scriptProject.Id,
            isDemo: false,
            viewer: null,
            new GenerateStoryboardCommand(ScriptText: longParagraphScript));
        Assert.True(capped.IsSuccess, capped.Error);
        Assert.Equal(VideoStoryboardGenerator.MaxDeterministicSegments, capped.Value!.Scenes.Count);
        Assert.Contains("Beat number 120", capped.Value.Scenes[^1].NarrationText, StringComparison.Ordinal);
    }

    // ----- Test Doubles -----

    private sealed class OnlyVideoProjectsControllerFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Add(typeof(VideoProjectsController).GetTypeInfo());
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var raw = Request.Headers.Authorization.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("Test ", StringComparison.Ordinal))
                return Task.FromResult(AuthenticateResult.NoResult());

            var userId = Guid.Parse(raw["Test ".Length..].Trim());
            var principal = PrincipalOf(userId);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, "Test")));
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri("https://repo.studio.test/") };
    }

    private sealed class StubWorkspaceStore : IWorkspaceStore, IWorkspaceMemberStore
    {
        private static readonly Workspace AlphaWs = new(WorkspaceA, OwnerUser, "Alpha Studio", 12_000_000_000, FixedNow, false);
        private static readonly Workspace DemoWs = new(WorkspaceDemo, DemoUser, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, FixedNow, true);

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId == OwnerUser
                ? Result<Workspace>.Success(AlphaWs)
                : ownerUserId == DemoUser
                    ? Result<Workspace>.Success(DemoWs)
                    : Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound));

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            if (userId == OwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, OwnerUser, FixedNow))));
            if (userId == ReviewerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ReviewerUser, WorkspaceRoles.Reviewer, OwnerUser, FixedNow))));
            if (userId == DemoUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(DemoWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceDemo, DemoUser, WorkspaceRoles.Owner, DemoUser, FixedNow))));
            return Task.FromResult(Result<WorkspaceMembership>.Failure("No membership.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId == WorkspaceA
                ? Result<Workspace>.Success(AlphaWs)
                : workspaceId == WorkspaceDemo
                    ? Result<Workspace>.Success(DemoWs)
                    : Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubBrandBrainStore(BrandProfile? profile, IReadOnlyList<BrandPolicyRule> rules) : IBrandBrainStore
    {
        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandProfile>>.Success(profile is not null ? [profile] : []));

        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(profile is not null
                ? Result<BrandProfile>.Success(profile)
                : Result<BrandProfile>.Failure("Not found.", StoreFailureCodes.NotFound));

        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success(rules));

        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryVideoRepo : IVideoRepositoryClient
    {
        private readonly Dictionary<Guid, VideoProjectDto> _projects = new();
        private readonly Dictionary<Guid, VideoStoryboardDto> _storyboards = new();
        private readonly Dictionary<Guid, List<VideoShortDto>> _shorts = new();
        private readonly Dictionary<Guid, RenderJobDto> _jobs = new();

        public string? StoryboardReadErrorCode { get; set; }

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<TenantBrandDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<VideoProjectDto>>.Success(
                _projects.Values.Where(p => p.WorkspaceId == workspaceId).ToList()));

        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(_projects.TryGetValue(projectId, out var p) && p.WorkspaceId == workspaceId
                ? Result<VideoProjectDto>.Success(p)
                : Result<VideoProjectDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default)
        {
            var project = new VideoProjectDto(
                Id: Guid.NewGuid(),
                WorkspaceId: workspaceId,
                SourceType: command.SourceType,
                RagProjectId: command.RagProjectId,
                SourcePageId: command.SourcePageId,
                SourceUrl: command.SourceUrl,
                SourceTitle: command.SourceTitle,
                ContentAngle: command.ContentAngle,
                Status: VideoProjectStatuses.Draft,
                Version: 1,
                LongFormMediaId: command.LongFormMediaId,
                ThumbnailMediaId: null,
                DurationMs: command.DurationMs,
                LocalProjectPath: null,
                YouTubeDraftId: null,
                YouTubePostId: null,
                YouTubeUrl: null,
                CreatedByUserId: command.CreatedByUserId,
                CreatedAt: FixedNow,
                UpdatedAt: FixedNow);
            _projects[project.Id] = project;
            return Task.FromResult(Result<VideoProjectDto>.Success(project));
        }

        public Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            if (StoryboardReadErrorCode is not null)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Storyboard store error.", StoryboardReadErrorCode));

            return Task.FromResult(_storyboards.TryGetValue(projectId, out var sb) && sb.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(sb)
                : Result<VideoStoryboardDto>.Failure("Storyboard not found.", VideoFailureCodes.NotFound));
        }

        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default)
        {
            var currentVersion = _storyboards.TryGetValue(projectId, out var existing) ? existing.Version : 0;
            if (command.ExpectedVersion != currentVersion)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Version conflict.", VideoFailureCodes.Conflict));

            var saved = new VideoStoryboardDto(
                Id: existing?.Id ?? Guid.NewGuid(),
                WorkspaceId: workspaceId,
                VideoProjectId: projectId,
                Title: command.Title,
                Description: command.Description,
                Tags: command.Tags ?? [],
                VoiceId: command.VoiceId ?? VideoBrandRules.DefaultVoiceId,
                CanvasColor: command.CanvasColor ?? VideoBrandRules.DefaultCanvasColor,
                AspectRatio: command.AspectRatio ?? VideoAspectRatios.Landscape16x9,
                Fps: command.Fps ?? VideoBrandRules.DefaultFps,
                Scenes: command.Scenes ?? [],
                GuardrailReport: command.GuardrailReport ?? GuardrailReportDto.Empty,
                Version: currentVersion + 1,
                UpdatedAt: FixedNow);
            _storyboards[projectId] = saved;

            if (command.ProjectStatus is not null && _projects.TryGetValue(projectId, out var project))
                _projects[projectId] = project with { Status = command.ProjectStatus, Version = project.Version + 1 };

            return Task.FromResult(Result<VideoStoryboardDto>.Success(saved));
        }

        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<VideoShortDto>>.Success(
                _shorts.TryGetValue(projectId, out var list) ? list.ToList() : []));

        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default)
        {
            if (_shorts.TryGetValue(projectId, out var list))
            {
                var found = list.FirstOrDefault(s => s.Id == shortId && s.WorkspaceId == workspaceId);
                if (found is not null)
                    return Task.FromResult(Result<VideoShortDto>.Success(found));
            }
            return Task.FromResult(Result<VideoShortDto>.Failure("Video Short not found.", VideoFailureCodes.NotFound));
        }

        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default)
        {
            var item = new VideoShortDto(
                Id: Guid.NewGuid(),
                WorkspaceId: workspaceId,
                VideoProjectId: projectId,
                Title: command.Title,
                HookText: command.HookText,
                SourceMode: command.SourceMode,
                SceneIds: command.SceneIds ?? [],
                StartMs: command.StartMs,
                EndMs: command.EndMs,
                CropMode: command.CropMode,
                CaptionStyle: command.CaptionStyle,
                CtaText: command.CtaText,
                LocalProjectPath: null,
                OutputMediaId: null,
                ThumbnailMediaId: null,
                Status: VideoShortStatuses.Planned,
                CreatedAt: FixedNow,
                UpdatedAt: FixedNow);
            if (!_shorts.TryGetValue(projectId, out var list))
            {
                list = [];
                _shorts[projectId] = list;
            }
            list.Add(item);
            return Task.FromResult(Result<VideoShortDto>.Success(item));
        }

        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default)
        {
            if (_shorts.TryGetValue(projectId, out var list))
            {
                var idx = list.FindIndex(s => s.Id == shortId && s.WorkspaceId == workspaceId);
                if (idx >= 0)
                {
                    var current = list[idx];
                    var updated = current with
                    {
                        Title = command.Title ?? current.Title,
                        HookText = command.HookText ?? current.HookText,
                        SceneIds = command.SceneIds ?? current.SceneIds,
                        StartMs = command.StartMs ?? current.StartMs,
                        EndMs = command.EndMs ?? current.EndMs,
                        CropMode = command.CropMode ?? current.CropMode,
                        CaptionStyle = command.CaptionStyle ?? current.CaptionStyle,
                        CtaText = command.CtaText ?? current.CtaText,
                        UpdatedAt = FixedNow,
                    };
                    list[idx] = updated;
                    return Task.FromResult(Result<VideoShortDto>.Success(updated));
                }
            }
            return Task.FromResult(Result<VideoShortDto>.Failure("Video Short not found.", VideoFailureCodes.NotFound));
        }

        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default)
        {
            if (_shorts.TryGetValue(projectId, out var list))
            {
                var removed = list.RemoveAll(s => s.Id == shortId) > 0;
                return Task.FromResult(removed
                    ? Result<bool>.Success(true)
                    : Result<bool>.Failure("Not found.", VideoFailureCodes.NotFound));
            }
            return Task.FromResult(Result<bool>.Failure("Not found.", VideoFailureCodes.NotFound));
        }

        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default)
        {
            var id = command.JobId ?? Guid.NewGuid();
            var job = new RenderJobDto(
                Id: id,
                WorkspaceId: workspaceId,
                VideoProjectId: command.VideoProjectId,
                VideoShortId: command.VideoShortId,
                JobType: command.JobType,
                RenderSpec: command.RenderSpec,
                Status: RenderJobStatuses.Queued,
                ProgressPct: 0,
                WorkerId: null,
                LeaseExpiresAt: null,
                LocalProjectPath: command.LocalProjectPath,
                OutputMediaId: null,
                ThumbnailMediaId: null,
                ErrorMessage: null,
                CreatedAt: FixedNow,
                UpdatedAt: FixedNow,
                CompletedAt: null);
            _jobs[id] = job;
            return Task.FromResult(Result<RenderJobDto>.Success(job));
        }
        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
