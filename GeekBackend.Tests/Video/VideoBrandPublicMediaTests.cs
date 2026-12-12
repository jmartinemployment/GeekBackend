using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.HttpClients;
using GeekAPI.Middleware;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GeekBackend.Tests.Video;

/// <summary>
/// Sprint 4 Task 1 (stories 4.3 and 4.6): public brand logo/favicon fetch-URL lookup
/// (<c>GET /api/geek-video/public/media/{mediaId}?host=...</c>) and authenticated brand asset
/// upload-token minting (<c>POST /api/geek-video/brand/upload-token</c>).
/// </summary>
public sealed class VideoBrandPublicMediaTests
{
    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000401");
    private static readonly Guid AdminUser = Guid.Parse("22222222-0000-0000-0000-000000000402");
    private static readonly Guid EditorUser = Guid.Parse("33333333-0000-0000-0000-000000000403");
    private static readonly Guid ReviewerUser = Guid.Parse("44444444-0000-0000-0000-000000000404");
    private static readonly Guid ClientGuestUser = Guid.Parse("55555555-0000-0000-0000-000000000405");
    private static readonly Guid DemoUser = Guid.Parse("66666666-0000-0000-0000-000000000406");
    private static readonly Guid OtherOwnerUser = Guid.Parse("77777777-0000-0000-0000-000000000407");

    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000040a");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000040b");
    private static readonly Guid WorkspaceDemo = Guid.Parse("dddddddd-0000-0000-0000-00000000040d");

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

    private static RepurposingMediaSettings UnconfiguredMedia() =>
        RepurposingMediaSettings.From(_ => null, () => []);

    private static ClaimsPrincipal UserPrincipal(Guid userId, string? email = null)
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

    private static string? ErrorMessageOf(ObjectResult result)
    {
        var json = JsonSerializer.Serialize(result.Value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
    }

    private static string? ErrorCodeOf(ObjectResult result)
    {
        var json = JsonSerializer.Serialize(result.Value);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static Task<TokenValidationResult> ValidateJwtAsync(string token, string expectedAudience, DateTimeOffset now) =>
        new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = MediaUploadToken.Issuer,
            ValidAudience = expectedAudience,
            IssuerSigningKey = PublicKey,
            ValidAlgorithms = [MediaUploadToken.Algorithm],
            ClockSkew = TimeSpan.Zero,
            LifetimeValidator = (notBefore, expires, _, _) => notBefore <= now.UtcDateTime && now.UtcDateTime < expires,
        });

    private sealed class TestEnv(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "GeekAPI.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StubWorkspaceStore : IWorkspaceStore, IWorkspaceMemberStore
    {
        public static readonly Workspace AlphaWs = new(WorkspaceA, OwnerUser, "Alpha Studio", 12_000_000_000, DateTimeOffset.UnixEpoch, false);
        public static readonly Workspace BetaWs = new(WorkspaceB, OtherOwnerUser, "Beta Studio", 20_000_000_000, DateTimeOffset.UnixEpoch, false);
        public static readonly Workspace DemoWs = new(WorkspaceDemo, DemoUser, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, DateTimeOffset.UnixEpoch, true);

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
            if (userId == AdminUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, AdminUser, WorkspaceRoles.Admin, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == EditorUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, EditorUser, WorkspaceRoles.Editor, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == ReviewerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ReviewerUser, WorkspaceRoles.Reviewer, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == ClientGuestUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ClientGuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == DemoUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(DemoWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceDemo, DemoUser, WorkspaceRoles.Owner, DemoUser, DateTimeOffset.UnixEpoch))));
            if (userId == OtherOwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(BetaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceB, OtherOwnerUser, WorkspaceRoles.Owner, OtherOwnerUser, DateTimeOffset.UnixEpoch))));
            return Task.FromResult(Result<WorkspaceMembership>.Failure("No membership.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId switch
            {
                _ when workspaceId == WorkspaceA => Result<Workspace>.Success(AlphaWs),
                _ when workspaceId == WorkspaceB => Result<Workspace>.Success(BetaWs),
                _ when workspaceId == WorkspaceDemo => Result<Workspace>.Success(DemoWs),
                _ => Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound),
            });

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubBrandVideoRepository : IVideoRepositoryClient
    {
        public Dictionary<Guid, TenantBrandDto> Brands { get; } = new();

        public void SeedBrand(TenantBrandDto brand) => Brands[brand.WorkspaceId] = brand;

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Brands.TryGetValue(workspaceId, out var brand)
                ? Result<TenantBrandDto>.Success(brand)
                : Result<TenantBrandDto>.Failure("Brand not found.", VideoFailureCodes.NotFound));

        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default)
        {
            var canonical = VideoBrandRules.CanonicalHost(host);
            if (canonical is null)
                return Task.FromResult(Result<PublicTenantThemeDto>.Failure("Invalid host.", VideoFailureCodes.InvalidRequest));

            var match = Brands.Values.FirstOrDefault(b =>
                string.Equals(b.CustomDomain, canonical, StringComparison.OrdinalIgnoreCase)
                || string.Equals(VideoBrandRules.PlatformHost(b.Slug), canonical, StringComparison.OrdinalIgnoreCase));

            if (match is null)
                return Task.FromResult(Result<PublicTenantThemeDto>.Failure("No tenant brand matches that host.", VideoFailureCodes.NotFound));

            return Task.FromResult(Result<PublicTenantThemeDto>.Success(new PublicTenantThemeDto(
                match.WorkspaceId,
                match.Slug,
                match.AppName,
                match.LogoMediaId,
                match.FaviconMediaId,
                match.ThemeTokens)));
        }

        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static VideoBrandController CreateController(
        IVideoRepositoryClient repo,
        StubWorkspaceStore workspaces,
        RepurposingMediaSettings? mediaSettings,
        TimeProvider? time = null,
        ClaimsPrincipal? user = null)
    {
        var signer = mediaSettings is not null
            ? new MediaUploadTokenSigner(mediaSettings, time ?? TimeProvider.System)
            : null;
        return new VideoBrandController(repo, workspaces, workspaces, signer, mediaSettings)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = user ?? new ClaimsPrincipal(new ClaimsIdentity()),
                },
            },
        };
    }

    // ----- Authorization Attributes & Middleware -----

    [Fact]
    public async Task Public_media_is_anonymous_and_allowed_by_middleware_while_upload_token_requires_auth()
    {
        var type = typeof(VideoBrandController);
        var classAuth = Assert.Single(type.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(VideoAuthConstants.ManagePolicy, classAuth.Policy);

        var publicMediaMethod = type.GetMethod(nameof(VideoBrandController.GetPublicMedia))!;
        Assert.NotEmpty(publicMediaMethod.GetCustomAttributes<AllowAnonymousAttribute>());
        var publicMediaRoute = Assert.Single(publicMediaMethod.GetCustomAttributes<HttpGetAttribute>());
        Assert.Equal("public/media/{mediaId:guid}", publicMediaRoute.Template);

        var uploadTokenMethod = type.GetMethod(nameof(VideoBrandController.MintBrandUploadToken))!;
        Assert.Empty(uploadTokenMethod.GetCustomAttributes<AllowAnonymousAttribute>());
        var uploadTokenRoute = Assert.Single(uploadTokenMethod.GetCustomAttributes<HttpPostAttribute>());
        Assert.Equal("brand/upload-token", uploadTokenRoute.Template);

        var mediaId = Guid.NewGuid();

        // GET /api/geek-video/public/media/{guid} passes ApiKeyMiddleware without API key or JWT.
        var publicGetReached = false;
        var mwPublicGet = new ApiKeyMiddleware(_ => { publicGetReached = true; return Task.CompletedTask; }, new TestEnv("Production"), NullLogger<ApiKeyMiddleware>.Instance);
        var publicGetCtx = new DefaultHttpContext();
        publicGetCtx.Request.Method = HttpMethods.Get;
        publicGetCtx.Request.Path = $"/api/geek-video/public/media/{mediaId:D}";
        publicGetCtx.Request.QueryString = new QueryString("?host=studio.alpha.test");
        await mwPublicGet.InvokeAsync(publicGetCtx);
        Assert.True(publicGetReached);

        // Non-GET, malformed segments, extra segments, and brand/upload-token are refused by ApiKeyMiddleware with 401.
        foreach (var (method, path) in new[]
        {
            (HttpMethods.Post, $"/api/geek-video/public/media/{mediaId:D}"),
            (HttpMethods.Get, "/api/geek-video/public/media/not-a-guid"),
            (HttpMethods.Get, $"/api/geek-video/public/media/{mediaId:D}/extra"),
            (HttpMethods.Post, "/api/geek-video/brand/upload-token"),
        })
        {
            var reached = false;
            var mw = new ApiKeyMiddleware(_ => { reached = true; return Task.CompletedTask; }, new TestEnv("Production"), NullLogger<ApiKeyMiddleware>.Instance);
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            await mw.InvokeAsync(ctx);
            Assert.False(reached, $"Middleware should have blocked {method} {path}.");
            Assert.Equal(StatusCodes.Status401Unauthorized, ctx.Response.StatusCode);
        }
    }

    // ----- GET /api/geek-video/public/media/{mediaId}?host=... -----

    [Fact]
    public async Task Public_media_returns_signed_fetch_url_for_logo_and_favicon_only()
    {
        var now = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();

        var logoA = Guid.NewGuid();
        var faviconA = Guid.NewGuid();
        var watermarkA = Guid.NewGuid();
        var brandAssetA = Guid.NewGuid();
        var privateVideoA = Guid.NewGuid();
        var logoB = Guid.NewGuid();
        var faviconB = Guid.NewGuid();

        repo.SeedBrand(new TenantBrandDto(
            WorkspaceA, "alpha-studio", "studio.alpha.test", "Alpha Video Studio",
            logoA, faviconA, watermarkA,
            new ThemeTokensDto("#111111", "#2563eb"),
            VideoBrandRules.DefaultVoiceId, VideoBrandRules.DefaultFps, VideoBrandRules.DefaultResolution,
            new Dictionary<string, string> { ["outro_card"] = brandAssetA.ToString("D") },
            now));
        repo.SeedBrand(new TenantBrandDto(
            WorkspaceB, "beta-studio", "studio.beta.test", "Beta Video Studio",
            logoB, faviconB, null,
            new ThemeTokensDto("#ffffff", "#111111"),
            VideoBrandRules.DefaultVoiceId, VideoBrandRules.DefaultFps, VideoBrandRules.DefaultResolution,
            new Dictionary<string, string>(),
            now));

        var controller = CreateController(repo, workspaces, ConfiguredMedia(), clock);

        // Logo on custom domain (with uppercase, port, trailing dot canonicalization).
        var logoOk = Assert.IsType<OkObjectResult>(await controller.GetPublicMedia(logoA, "STUDIO.ALPHA.TEST.:443", CancellationToken.None));
        var logoView = Assert.IsType<VideoRenderJobService.MediaFetchUrlView>(logoOk.Value);
        Assert.Equal(logoA, logoView.MediaId);
        Assert.Equal(now + MediaFetchToken.Lifetime, logoView.ExpiresAt);
        Assert.StartsWith("https://media.studio.test/m/", logoView.Url, StringComparison.Ordinal);

        var logoToken = new Uri(logoView.Url).Segments[^1];
        var logoValidation = await ValidateJwtAsync(logoToken, MediaFetchToken.Audience, now);
        Assert.True(logoValidation.IsValid, logoValidation.Exception?.Message);
        var logoJwt = (JsonWebToken)logoValidation.SecurityToken;
        Assert.Equal(WorkspaceA.ToString("D"), logoJwt.GetClaim(MediaUploadToken.WorkspaceClaim).Value);
        Assert.Equal(logoA.ToString("D"), logoJwt.GetClaim(MediaUploadToken.MediaClaim).Value);

        // Favicon on platform subdomain.
        var faviconOk = Assert.IsType<OkObjectResult>(await controller.GetPublicMedia(faviconA, VideoBrandRules.PlatformHost("alpha-studio"), CancellationToken.None));
        var faviconView = Assert.IsType<VideoRenderJobService.MediaFetchUrlView>(faviconOk.Value);
        Assert.Equal(faviconA, faviconView.MediaId);
        var faviconValidation = await ValidateJwtAsync(new Uri(faviconView.Url).Segments[^1], MediaFetchToken.Audience, now);
        Assert.True(faviconValidation.IsValid, faviconValidation.Exception?.Message);
        var faviconJwt = (JsonWebToken)faviconValidation.SecurityToken;
        Assert.Equal(WorkspaceA.ToString("D"), faviconJwt.GetClaim(MediaUploadToken.WorkspaceClaim).Value);
        Assert.Equal(faviconA.ToString("D"), faviconJwt.GetClaim(MediaUploadToken.MediaClaim).Value);

        // Strictly refuses watermark, brandAssets, private video, and cross-tenant logo/favicon with 404.
        foreach (var forbiddenId in new[] { watermarkA, brandAssetA, privateVideoA, logoB, faviconB })
        {
            var denied = Assert.IsType<ObjectResult>(await controller.GetPublicMedia(forbiddenId, "studio.alpha.test", CancellationToken.None));
            Assert.Equal(StatusCodes.Status404NotFound, denied.StatusCode);
            Assert.Equal(VideoFailureCodes.NotFound, ErrorCodeOf(denied));
        }

        // Unknown host -> 404.
        var unknownHost = Assert.IsType<ObjectResult>(await controller.GetPublicMedia(logoA, "unknown.tenant.test", CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, unknownHost.StatusCode);
        Assert.Equal(VideoFailureCodes.NotFound, ErrorCodeOf(unknownHost));

        // Missing or invalid host -> 400.
        foreach (var badHost in new[] { null, "", "   ", "bad host/path", "studio.alpha.test/path", "studio@alpha.test" })
        {
            var invalid = Assert.IsType<ObjectResult>(await controller.GetPublicMedia(logoA, badHost, CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, invalid.StatusCode);
            Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(invalid));
        }

        // Empty media id -> 400.
        var emptyId = Assert.IsType<ObjectResult>(await controller.GetPublicMedia(Guid.Empty, "studio.alpha.test", CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, emptyId.StatusCode);
        Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(emptyId));
    }

    [Fact]
    public async Task Public_media_returns_503_when_media_server_is_unconfigured()
    {
        var now = DateTimeOffset.UtcNow;
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var logoA = Guid.NewGuid();
        var watermarkA = Guid.NewGuid();

        repo.SeedBrand(new TenantBrandDto(
            WorkspaceA, "alpha-studio", "studio.alpha.test", "Alpha Video Studio",
            logoA, null, watermarkA,
            new ThemeTokensDto(), VideoBrandRules.DefaultVoiceId, VideoBrandRules.DefaultFps, VideoBrandRules.DefaultResolution,
            new Dictionary<string, string>(), now));

        var unconfiguredController = CreateController(repo, workspaces, UnconfiguredMedia());

        // Valid logo returns 503 not_configured with a neutral message (never leaking env var names).
        var unconfigured = Assert.IsType<ObjectResult>(await unconfiguredController.GetPublicMedia(logoA, "studio.alpha.test", CancellationToken.None));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unconfigured.StatusCode);
        Assert.Equal(VideoFailureCodes.NotConfigured, ErrorCodeOf(unconfigured));
        var errorMessage = ErrorMessageOf(unconfigured);
        Assert.Equal("Public brand media storage is currently unavailable.", errorMessage);
        Assert.DoesNotContain(RepurposingMediaSettings.UrlVariable, errorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(RepurposingMediaSettings.SigningKeyVariable, errorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(RepurposingMediaSettings.ApiKeyVariable, errorMessage!, StringComparison.OrdinalIgnoreCase);

        // Non-logo still returns 404 even when unconfigured.
        var nonLogo = Assert.IsType<ObjectResult>(await unconfiguredController.GetPublicMedia(watermarkA, "studio.alpha.test", CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, nonLogo.StatusCode);
        Assert.Equal(VideoFailureCodes.NotFound, ErrorCodeOf(nonLogo));
    }

    // ----- POST /api/geek-video/brand/upload-token -----

    [Theory]
    [InlineData("image/png", "logo.png")]
    [InlineData("image/jpeg", "outro.jpg")]
    [InlineData("image/webp", "mascot.webp")]
    [InlineData("image/svg+xml", "mark.svg")]
    [InlineData("  IMAGE/PNG  ", "../../nested/path/brand-logo.png")]
    [InlineData("image/webp", @"C:\assets\favicon.webp")]
    public async Task Brand_upload_token_mints_valid_es256_token_for_allowed_image_types(string contentType, string filename)
    {
        var now = new DateTimeOffset(2026, 12, 12, 19, 30, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();

        var controller = CreateController(
            repo,
            workspaces,
            ConfiguredMedia(),
            clock,
            UserPrincipal(OwnerUser, "owner@alpha.test"));

        var result = Assert.IsType<OkObjectResult>(await controller.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest(contentType, filename, MaxBytes: 2_000_000),
            CancellationToken.None));

        var view = Assert.IsType<VideoBrandController.BrandUploadTokenView>(result.Value);
        Assert.NotEqual(Guid.Empty, view.MediaId);
        Assert.Equal("https://media.studio.test/upload", view.UploadUrl);
        Assert.Equal(2_000_000L, view.MaxBytes);
        Assert.Equal(now + MediaUploadToken.Lifetime, view.ExpiresAt);

        var validation = await ValidateJwtAsync(view.Token, MediaUploadToken.Audience, now);
        Assert.True(validation.IsValid, validation.Exception?.Message);
        var jwt = (JsonWebToken)validation.SecurityToken;
        Assert.Equal("ES256", jwt.Alg);
        Assert.Equal(WorkspaceA.ToString("D"), jwt.GetClaim(MediaUploadToken.WorkspaceClaim).Value);
        Assert.Equal(view.MediaId.ToString("D"), jwt.GetClaim(MediaUploadToken.MediaClaim).Value);
        Assert.Equal(contentType.Trim().ToLowerInvariant(), jwt.GetClaim(MediaUploadToken.ContentTypeClaim).Value);
        Assert.Equal(2_000_000L, jwt.GetPayloadValue<long>(MediaUploadToken.MaxBytesClaim));
        Assert.Equal(StubWorkspaceStore.AlphaWs.StorageQuotaBytes, jwt.GetPayloadValue<long>(MediaUploadToken.QuotaClaim));

        var expectedName = filename.Replace('\\', '/').Split('/')[^1];
        Assert.Equal(expectedName, jwt.GetClaim(MediaUploadToken.NameClaim).Value);
    }

    [Fact]
    public async Task Brand_upload_token_allows_admin_and_defaults_max_bytes_to_15mb()
    {
        var now = new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();

        var adminController = CreateController(
            repo,
            workspaces,
            ConfiguredMedia(),
            clock,
            UserPrincipal(AdminUser, "admin@alpha.test"));

        var result = Assert.IsType<OkObjectResult>(await adminController.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest("image/png", "watermark.png"),
            CancellationToken.None));

        var view = Assert.IsType<VideoBrandController.BrandUploadTokenView>(result.Value);
        Assert.Equal(VideoBrandController.MaxBrandAssetBytes, view.MaxBytes);
        Assert.Equal(15L * 1024 * 1024, view.MaxBytes);

        var validation = await ValidateJwtAsync(view.Token, MediaUploadToken.Audience, now);
        Assert.True(validation.IsValid, validation.Exception?.Message);
        var jwt = (JsonWebToken)validation.SecurityToken;
        Assert.Equal(15L * 1024 * 1024, jwt.GetPayloadValue<long>(MediaUploadToken.MaxBytesClaim));
    }

    [Fact]
    public async Task Brand_upload_token_refuses_demo_workspace_and_demo_signin_with_403_demo_preview_only()
    {
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();

        // Workspace marked demo = true -> 403 demo_preview_only.
        var demoWsController = CreateController(
            repo,
            workspaces,
            ConfiguredMedia(),
            user: UserPrincipal(DemoUser, "someone@example.test"));
        var wsRefusal = Assert.IsType<ObjectResult>(await demoWsController.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest("image/png", "logo.png"),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, wsRefusal.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, ErrorCodeOf(wsRefusal));

        // Non-demo workspace signed in with DemoSignIn email -> 403 demo_preview_only.
        var demoClaimController = CreateController(
            repo,
            workspaces,
            ConfiguredMedia(),
            user: UserPrincipal(OwnerUser, DemoSignIn.Email));
        var claimRefusal = Assert.IsType<ObjectResult>(await demoClaimController.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest("image/png", "logo.png"),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, claimRefusal.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, ErrorCodeOf(claimRefusal));
    }

    [Theory]
    [MemberData(nameof(NonBrandManagerUsers))]
    public async Task Brand_upload_token_refuses_roles_without_manage_brand_brain_permission(Guid userId)
    {
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var controller = CreateController(
            repo,
            workspaces,
            ConfiguredMedia(),
            user: UserPrincipal(userId, "member@alpha.test"));

        var refusal = Assert.IsType<ObjectResult>(await controller.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest("image/png", "logo.png"),
            CancellationToken.None));

        Assert.Equal(StatusCodes.Status403Forbidden, refusal.StatusCode);
        Assert.Equal(StoreFailureCodes.Forbidden, ErrorCodeOf(refusal));
    }

    public static IEnumerable<object[]> NonBrandManagerUsers()
    {
        yield return [ClientGuestUser];
        yield return [EditorUser];
        yield return [ReviewerUser];
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("video/mp4")]
    [InlineData("video/webm")]
    [InlineData("text/html")]
    [InlineData("application/javascript")]
    [InlineData("application/pdf")]
    [InlineData("image/gif")]
    [InlineData("image/x-icon")]
    [InlineData("image/vnd.microsoft.icon")]
    public async Task Brand_upload_token_refuses_disallowed_content_types_with_400(string? badContentType)
    {
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var controller = CreateController(
            repo,
            workspaces,
            ConfiguredMedia(),
            user: UserPrincipal(OwnerUser, "owner@alpha.test"));

        var refusal = Assert.IsType<ObjectResult>(await controller.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest(badContentType, "asset.bin"),
            CancellationToken.None));

        Assert.Equal(StatusCodes.Status400BadRequest, refusal.StatusCode);
        Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(refusal));
    }

    [Fact]
    public async Task Brand_upload_token_validates_payload_filename_and_max_bytes()
    {
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var controller = CreateController(
            repo,
            workspaces,
            ConfiguredMedia(),
            user: UserPrincipal(OwnerUser, "owner@alpha.test"));

        // Null body -> 400.
        var nullBody = Assert.IsType<ObjectResult>(await controller.MintBrandUploadToken(null, CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, nullBody.StatusCode);
        Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(nullBody));

        // Bad filenames (empty, path-only, dot-only, control characters, > 255 chars) -> 400.
        foreach (var badName in new[]
        {
            null,
            "",
            "   ",
            ".",
            "..",
            "folder/.",
            "folder/..",
            @"folder\..",
            "folder/only/",
            "bad\nlogo.png",
            "bad\0logo.png",
            "bad\tlogo.png",
            new string('a', MediaUploadToken.MaxNameCharacters + 1),
        })
        {
            var badFilename = Assert.IsType<ObjectResult>(await controller.MintBrandUploadToken(
                new VideoBrandController.BrandUploadTokenRequest("image/png", badName),
                CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, badFilename.StatusCode);
            Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(badFilename));
        }

        // Non-positive or oversized maxBytes -> 400.
        foreach (var badSize in new[] { 0L, -1L, VideoBrandController.MaxBrandAssetBytes + 1 })
        {
            var badMax = Assert.IsType<ObjectResult>(await controller.MintBrandUploadToken(
                new VideoBrandController.BrandUploadTokenRequest("image/png", "logo.png", badSize),
                CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, badMax.StatusCode);
            Assert.Equal(VideoFailureCodes.InvalidRequest, ErrorCodeOf(badMax));
        }
    }

    [Fact]
    public async Task Brand_upload_token_returns_503_when_media_server_is_unconfigured()
    {
        var repo = new StubBrandVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var controller = CreateController(
            repo,
            workspaces,
            UnconfiguredMedia(),
            user: UserPrincipal(OwnerUser, "owner@alpha.test"));

        var refusal = Assert.IsType<ObjectResult>(await controller.MintBrandUploadToken(
            new VideoBrandController.BrandUploadTokenRequest("image/png", "logo.png"),
            CancellationToken.None));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, refusal.StatusCode);
        Assert.Equal(VideoFailureCodes.NotConfigured, ErrorCodeOf(refusal));
    }

    [Fact]
    public void Allowed_brand_asset_types_are_all_accepted_by_media_upload_token_contract()
    {
        Assert.All(VideoBrandController.AllowedBrandAssetContentTypes, contentType =>
        {
            Assert.True(MediaUploadToken.ContentTypes.Contains(contentType));
            Assert.Equal(MediaFileKinds.Image, MediaUploadToken.KindOf(contentType));
        });
    }

    [Fact]
    public void VideoBrandController_resolves_media_signer_and_settings_from_DI()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("http://localhost:5050"));
        services.AddStoreClients();
        services.AddMultiAgentRuns(_ => null);
        services.AddVideoServices();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var controller = ActivatorUtilities.CreateInstance<VideoBrandController>(scope.ServiceProvider);
        Assert.NotNull(controller);
    }
}
