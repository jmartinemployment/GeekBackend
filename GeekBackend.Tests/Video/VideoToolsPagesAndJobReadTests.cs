using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using GeekAPI;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Video;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using System.Text;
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

namespace GeekBackend.Tests.Video;

public sealed class VideoToolsPagesAndJobReadTests
{
    private static readonly Guid OwnerUserA = Guid.Parse("11111111-0000-0000-0000-000000000301");
    private static readonly Guid ReviewerUserA = Guid.Parse("22222222-0000-0000-0000-000000000302");
    private static readonly Guid ClientGuestUserA = Guid.Parse("22222222-0000-0000-0000-000000000309");
    private static readonly Guid OwnerUserB = Guid.Parse("33333333-0000-0000-0000-000000000303");
    private static readonly Guid StrangerUser = Guid.Parse("44444444-0000-0000-0000-000000000304");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000030a");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000030b");
    private static readonly ECDsa MediaSigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string MediaSigningKeyBase64 = Convert.ToBase64String(MediaSigningKey.ExportPkcs8PrivateKey());
    private static readonly ECDsaSecurityKey MediaPublicKey = new(ECDsa.Create(MediaSigningKey.ExportParameters(false)));

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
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

    private static RepurposingMediaSettings UnconfiguredMediaSettings() =>
        RepurposingMediaSettings.From(_ => null, () => []);

    private static ClaimsPrincipal Principal(Guid userId, string scope = VideoAuthConstants.ManageScope, string? role = null)
    {
        var claims = new List<Claim> { new("sub", userId.ToString("D")), new("scope", scope) };
        if (!string.IsNullOrWhiteSpace(role)) claims.Add(new Claim("role", role));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, JwtBearerDefaults.AuthenticationScheme));
    }

    private sealed class StubWorkspaces : IWorkspaceStore, IWorkspaceMemberStore
    {
        private static readonly Workspace WsA = new(WorkspaceA, OwnerUserA, "Alpha", 1, DateTimeOffset.UnixEpoch, false, OperatorSince: DateTimeOffset.UnixEpoch);
        private static readonly Workspace WsB = new(WorkspaceB, OwnerUserB, "Beta", 1, DateTimeOffset.UnixEpoch, false);

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId switch
            {
                _ when ownerUserId == OwnerUserA => Result<Workspace>.Success(WsA),
                _ when ownerUserId == OwnerUserB => Result<Workspace>.Success(WsB),
                _ => Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound),
            });

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            if (userId == OwnerUserA)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(WsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUserA, WorkspaceRoles.Owner, OwnerUserA, DateTimeOffset.UnixEpoch))));
            if (userId == ReviewerUserA)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(WsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ReviewerUserA, WorkspaceRoles.Reviewer, OwnerUserA, DateTimeOffset.UnixEpoch))));
            if (userId == ClientGuestUserA)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(WsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ClientGuestUserA, WorkspaceRoles.ClientGuest, OwnerUserA, DateTimeOffset.UnixEpoch))));
            if (userId == OwnerUserB)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(WsB, new WorkspaceMember(Guid.NewGuid(), WorkspaceB, OwnerUserB, WorkspaceRoles.Owner, OwnerUserB, DateTimeOffset.UnixEpoch))));
            return Task.FromResult(Result<WorkspaceMembership>.Failure("No membership.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId switch
            {
                _ when workspaceId == WorkspaceA => Result<Workspace>.Success(WsA),
                _ when workspaceId == WorkspaceB => Result<Workspace>.Success(WsB),
                _ => Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound),
            });

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubVideoRepo : IVideoRepositoryClient
    {
        public Dictionary<Guid, RenderJobDto> Jobs { get; } = new();
        public Dictionary<Guid, VideoProjectDto> Projects { get; } = new();
        public Dictionary<Guid, VideoStoryboardDto> Storyboards { get; } = new();
        public Dictionary<Guid, VideoShortDto> Shorts { get; } = new();
        public Dictionary<Guid, TenantBrandDto> Brands { get; } = new();

        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(Jobs.TryGetValue(jobId, out var job) && job.WorkspaceId == workspaceId
                ? Result<RenderJobDto>.Success(job)
                : Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Brands.TryGetValue(workspaceId, out var brand)
                ? Result<TenantBrandDto>.Success(brand)
                : Result<TenantBrandDto>.Failure("Tenant brand not found.", VideoFailureCodes.NotFound));
        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<VideoProjectDto>>.Success(
                Projects.Values
                    .Where(p => p.WorkspaceId == workspaceId && (status is null || string.Equals(p.Status, status, StringComparison.Ordinal)))
                    .ToList()));
        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Projects.TryGetValue(projectId, out var project) && project.WorkspaceId == workspaceId
                ? Result<VideoProjectDto>.Success(project)
                : Result<VideoProjectDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));
        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> UpdateProjectAsync(Guid workspaceId, Guid projectId, UpdateVideoProjectCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Storyboards.TryGetValue(projectId, out var board) && board.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(board)
                : Result<VideoStoryboardDto>.Failure("Storyboard not found.", VideoFailureCodes.NotFound));
        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<VideoShortDto>>.Success(
                Shorts.Values
                    .Where(s => s.WorkspaceId == workspaceId && s.VideoProjectId == projectId)
                    .ToList()));
        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) =>
            Task.FromResult(Shorts.TryGetValue(shortId, out var s) && s.WorkspaceId == workspaceId && s.VideoProjectId == projectId
                ? Result<VideoShortDto>.Success(s)
                : Result<VideoShortDto>.Failure("Video Short not found.", VideoFailureCodes.NotFound));
        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<RenderJobDto>>.Success(
                Jobs.Values
                    .Where(j => j.WorkspaceId == workspaceId && (projectId is null || j.VideoProjectId == projectId.Value))
                    .ToList()));
        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubOwnProjects : IGccOwnProjectRepository
    {
        public Dictionary<Guid, (Guid OwnerUserId, GccProjectDto Project)> Projects { get; } = new();
        public int ListCallCount { get; private set; }
        public Exception? ThrowOnList { get; set; }

        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default)
        {
            ListCallCount++;
            if (ThrowOnList is not null) throw ThrowOnList;
            var list = Projects.Values
                .Where(entry => entry.OwnerUserId == viewer.UserId)
                .OrderByDescending(entry => entry.Project.StartDate)
                .Select(entry => new GccOwnProjectDto(
                    entry.Project.Id, entry.Project.Name, entry.Project.Topic, entry.Project.Status,
                    entry.Project.StartDate, entry.Project.CreatedAtUtc))
                .ToList();
            return Task.FromResult<IReadOnlyList<GccOwnProjectDto>>(list);
        }

        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default)
        {
            if (Projects.TryGetValue(projectId, out var entry) && entry.OwnerUserId == viewer.UserId)
                return Task.FromResult<GccProjectDto?>(entry.Project);
            return Task.FromResult<GccProjectDto?>(null);
        }
    }

    private sealed class StubSiteCrawls : ISiteCrawls
    {
        public Dictionary<Guid, SiteCrawl> ByProjectRun { get; } = new();
        public Exception? ThrowOnNewest { get; set; }

        public Task<SiteCrawl> NewestAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct)
        {
            if (ThrowOnNewest is not null) throw ThrowOnNewest;
            return Task.FromResult(ByProjectRun.TryGetValue(projectRunId, out var crawl)
                ? crawl
                : new SiteCrawl(projectRunId, null));
        }
    }

    private sealed class StubCrawlPages : IGccCrawlPageReader
    {
        public Dictionary<Guid, List<GeekCrawlerPageDto>> PagesByRun { get; } = new();

        public Task<IReadOnlyList<GeekCrawlerPageDto>> ListPagesBySeedsAsync(Guid runId, IReadOnlyList<string> seedUrls, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GeekCrawlerPageDto>>([]);

        public Task<IReadOnlyList<GeekCrawlerPageDto>> ListPageBlocksAsync(Guid runId, int limit = 100, int offset = 0, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GeekCrawlerPageDto>>(
                PagesByRun.TryGetValue(runId, out var list) ? list.Skip(offset).Take(limit).ToList() : []);
    }

    private sealed class StubRagClient : IGeekCrawlerRagClient
    {
        public bool IsEnabled => true;
        public Task<GeekCrawlerRagIndexStatus?> EnqueueIndexAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagIndexStatus?>(null);
        public Task<GeekCrawlerRagIndexStatus?> GetIndexStatusAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagIndexStatus?>(null);
        public Task<IReadOnlyList<GeekCrawlerRagHostIndex>> HostsIndexedAsync(IReadOnlyList<string> urls, string crawlType, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<GeekCrawlerRagHostIndex>>([]);
        public Task<GeekCrawlerRagQueryResult?> QueryAsync(string need, Guid runId, string? crawlType = null, string? host = null, int topK = 8, bool? preferParent = null, bool? preferChild = null, IReadOnlyList<string>? entityNames = null, string? retrievalMode = null, IReadOnlyDictionary<string, string>? anchorToolLookup = null, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagQueryResult?>(null);
        public Task<GeekCrawlerRagQueryResult?> QueryAsync(GeekCrawlerRagQuery query, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagQueryResult?>(null);
        public Task<GeekCrawlerRagTemplateIndexResult?> IndexTemplatesAsync(IReadOnlyList<GeekCrawlerRagTemplateDto> templates, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagTemplateIndexResult?>(null);
        public Task<GeekCrawlerRagTemplateQueryResult?> QueryTemplatesAsync(string need, int topK = 5, string? channel = null, IReadOnlyList<string>? entityTags = null, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagTemplateQueryResult?>(null);
        public Task<GeekCrawlerRagPageText?> GetPageTextAsync(string pageId, CancellationToken ct = default, string? runId = null) => Task.FromResult<GeekCrawlerRagPageText?>(null);
    }

    private static RenderJobDto SampleJob(Guid workspaceId, Guid? jobId = null)
    {
        var id = jobId ?? Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var now = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);
        return new RenderJobDto(
            id, workspaceId, projectId, null, RenderJobTypes.LongForm,
            new RenderSpecDto(id, workspaceId, projectId, null, RenderJobTypes.LongForm),
            RenderJobStatuses.Exporting, 65, "mac-m4", now.AddMinutes(3),
            null, null, null, null, now, now, null);
    }

    private static GccProjectDto SampleRagProject(Guid projectId, string name, Guid? siteRunId, DateOnly startDate) =>
        new(
            projectId, Guid.NewGuid(), name, null, null, "active",
            "https://geekatyourspot.com", siteRunId, "marketing",
            [], [], startDate, null, null, null, null, null,
            DateTime.UtcNow, DateTime.UtcNow);

    private static VideoProjectsController BuildController(
        StubVideoRepo repo,
        StubWorkspaces workspaces,
        ClaimsPrincipal user,
        SitePages? sitePages = null,
        IGccOwnProjectRepository? ownProjects = null,
        string queryString = "",
        VideoRenderJobService? renderJobService = null)
    {
        var http = new DefaultHttpContext { User = user };
        if (!string.IsNullOrEmpty(queryString))
            http.Request.QueryString = new QueryString(queryString);

        return new VideoProjectsController(
            repo,
            workspaces,
            members: workspaces,
            renderJobService: renderJobService,
            sitePages: sitePages,
            ownProjects: ownProjects)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };
    }

    private sealed class TestBearerAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var header)
                || !AuthenticationHeaderValue.TryParse(header.ToString(), out var auth)
                || !string.Equals(auth.Scheme, "Bearer", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(auth.Parameter))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            // Test token format: "<userId>|<scope>"
            var parts = auth.Parameter.Split('|');
            var claims = new List<Claim> { new("sub", parts[0]) };
            if (parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]))
                claims.Add(new Claim("scope", parts[1]));
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }

    private sealed class OnlyVideoProjectsControllerFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(VideoProjectsController).GetTypeInfo());
        }
    }

    private sealed class StubDraftStore : IAgentRunDraftStore
    {
        public Task<Result<AgentRunDraft>> CreateStandaloneAsync(Guid workspaceId, CreateStandaloneDraftCommand command, CancellationToken ct = default)
        {
            var now = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);
            return Task.FromResult(Result<AgentRunDraft>.Success(new AgentRunDraft(
                Guid.NewGuid(), workspaceId, null, AgentRunDraftMethods.Repurpose,
                command.Platform, command.PostType, command.Title, command.BodyText,
                command.MediaId, null, command.Hashtags, now, now,
                LinkUrl: command.LinkUrl,
                Graphic: command.Graphic,
                ReviewState: command.ReviewState,
                ValidationReport: command.ValidationReport,
                ValidationContentHash: command.ValidationContentHash,
                RenderPreflightJson: command.RenderPreflightJson,
                SourceVideoProjectId: command.SourceVideoProjectId,
                AwaitingYouTubeUrl: command.AwaitingYouTubeUrl)));
        }

        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListByVideoProjectAsync(Guid workspaceId, Guid videoProjectId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> ResolveVideoYouTubeUrlAsync(Guid workspaceId, Guid draftId, ResolveDraftYouTubeUrlCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static async Task<WebApplication> StartTestApiAsync(
        StubVideoRepo repo,
        StubWorkspaces workspaces,
        StubOwnProjects ownProjects,
        SitePages sitePages,
        VideoShortsService? shortsService = null,
        VideoRenderJobService? renderJobService = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();

        builder.Services.AddSingleton<IVideoRepositoryClient>(repo);
        builder.Services.AddSingleton<IWorkspaceStore>(workspaces);
        builder.Services.AddSingleton<IWorkspaceMemberStore>(workspaces);
        builder.Services.AddSingleton<IGccOwnProjectRepository>(ownProjects);
        builder.Services.AddSingleton(sitePages);
        if (shortsService is not null)
            builder.Services.AddSingleton(shortsService);
        if (renderJobService is not null)
            builder.Services.AddSingleton(renderJobService);

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddScheme<AuthenticationSchemeOptions, TestBearerAuthHandler>(JwtBearerDefaults.AuthenticationScheme, _ => { });
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(VideoAuthConstants.ManagePolicy, policy =>
            {
                policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(ctx => VideoAuthConstants.Allows(ctx.User));
            });

        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(m =>
            {
                m.FeatureProviders.Clear();
                m.FeatureProviders.Add(new OnlyVideoProjectsControllerFeatureProvider());
            })
            .AddJsonOptions(o => GeekApiJsonOptions.Configure(o.JsonSerializerOptions))
            .AddControllersAsServices();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task GetJob_returns_200_for_same_workspace_and_404_for_cross_tenant_or_missing()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var jobA = SampleJob(WorkspaceA);
        repo.Jobs[jobA.Id] = jobA;

        var ownerCtrl = BuildController(repo, workspaces, Principal(OwnerUserA));
        var ok = Assert.IsType<OkObjectResult>(await ownerCtrl.GetJob(jobA.Id, CancellationToken.None));
        var dto = Assert.IsType<RenderJobDto>(ok.Value);
        Assert.Equal(jobA.Id, dto.Id);
        Assert.Equal(65, dto.ProgressPct);

        // Reviewer has ViewRunsAndDrafts -> allowed to read workspace job status
        var reviewerCtrl = BuildController(repo, workspaces, Principal(ReviewerUserA));
        var reviewerOk = Assert.IsType<OkObjectResult>(await reviewerCtrl.GetJob(jobA.Id, CancellationToken.None));
        Assert.Equal(jobA.Id, Assert.IsType<RenderJobDto>(reviewerOk.Value).Id);

        // ClientGuest lacks ViewRunsAndDrafts -> 403 Forbidden
        var guestCtrl = BuildController(repo, workspaces, Principal(ClientGuestUserA));
        var guestRefusal = Assert.IsType<ObjectResult>(await guestCtrl.GetJob(jobA.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestRefusal.StatusCode);

        // Cross-tenant owner gets 404 (never leaks existence)
        var otherCtrl = BuildController(repo, workspaces, Principal(OwnerUserB));
        var cross = Assert.IsType<ObjectResult>(await otherCtrl.GetJob(jobA.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, cross.StatusCode);

        // Missing job gets 404
        var missing = Assert.IsType<ObjectResult>(await ownerCtrl.GetJob(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task GetJob_enforces_workspace_rbac_before_jobId_validation()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();

        // ClientGuest lacks ViewRunsAndDrafts: must get 403 even when jobId == Guid.Empty
        var guestCtrl = BuildController(repo, workspaces, Principal(ClientGuestUserA));
        var guestRefusal = Assert.IsType<ObjectResult>(await guestCtrl.GetJob(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestRefusal.StatusCode);

        // Stranger has no workspace membership: must get 403 even when jobId == Guid.Empty
        var strangerCtrl = BuildController(repo, workspaces, Principal(StrangerUser));
        var refusal = Assert.IsType<ObjectResult>(await strangerCtrl.GetJob(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, refusal.StatusCode);

        // Authorized workspace member with Guid.Empty gets 400 invalid_request
        var ownerCtrl = BuildController(repo, workspaces, Principal(OwnerUserA));
        var invalid = Assert.IsType<ObjectResult>(await ownerCtrl.GetJob(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task ListToolsPages_defaults_to_tools_prefix_across_workspace_rag_projects_and_deduplicates()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var ownProjects = new StubOwnProjects();
        var crawls = new StubSiteCrawls();
        var crawlPages = new StubCrawlPages();
        var rag = new StubRagClient();
        var sitePages = new SitePages(ownProjects, crawls, crawlPages, rag);

        var proj1 = Guid.NewGuid();
        var proj2 = Guid.NewGuid();
        var projNoCrawl = Guid.NewGuid();
        var projOtherTenant = Guid.NewGuid();
        var run1 = Guid.NewGuid();
        var run2 = Guid.NewGuid();
        var runOther = Guid.NewGuid();
        var t1 = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

        ownProjects.Projects[proj1] = (OwnerUserA, SampleRagProject(proj1, "Older Crawl", run1, new DateOnly(2026, 12, 10)));
        ownProjects.Projects[proj2] = (OwnerUserA, SampleRagProject(proj2, "Newer Crawl", run2, new DateOnly(2026, 12, 12)));
        ownProjects.Projects[projNoCrawl] = (OwnerUserA, SampleRagProject(projNoCrawl, "Uncrawled", null, new DateOnly(2026, 12, 11)));
        ownProjects.Projects[projOtherTenant] = (OwnerUserB, SampleRagProject(projOtherTenant, "Beta Tenant", runOther, new DateOnly(2026, 12, 12)));

        crawls.ByProjectRun[run1] = new SiteCrawl(run1, t1);
        crawls.ByProjectRun[run2] = new SiteCrawl(run2, t2);
        crawls.ByProjectRun[runOther] = new SiteCrawl(runOther, t2);

        var zapierOldId = Guid.NewGuid();
        var zapierNewId = Guid.NewGuid();
        var hubspotId = Guid.NewGuid();
        var blogId = Guid.NewGuid();
        var otherToolId = Guid.NewGuid();

        crawlPages.PagesByRun[run1] =
        [
            new GeekCrawlerPageDto(zapierOldId, run1, "https://geekatyourspot.com", "https://geekatyourspot.com/tools/marketing/zapier", "https://geekatyourspot.com/tools/marketing/zapier", 200, true, null, null, t1, "Zapier Old"),
            new GeekCrawlerPageDto(hubspotId, run1, "https://geekatyourspot.com", "https://geekatyourspot.com/Tools/CRM/HubSpot", "https://geekatyourspot.com/Tools/CRM/HubSpot", 200, true, null, null, t1, "HubSpot CRM Guide"),
        ];
        crawlPages.PagesByRun[run2] =
        [
            new GeekCrawlerPageDto(zapierNewId, run2, "https://geekatyourspot.com", "https://geekatyourspot.com/tools/marketing/zapier/", "https://geekatyourspot.com/tools/marketing/zapier/", 200, true, null, null, t2, "Zapier Fresh"),
            new GeekCrawlerPageDto(blogId, run2, "https://geekatyourspot.com", "https://geekatyourspot.com/blog/automation-tips", "https://geekatyourspot.com/blog/automation-tips", 200, true, null, null, t2, "Automation Tips"),
        ];
        crawlPages.PagesByRun[runOther] =
        [
            new GeekCrawlerPageDto(otherToolId, runOther, "https://beta.example.com", "https://beta.example.com/tools/secret-tool", "https://beta.example.com/tools/secret-tool", 200, true, null, null, t2, "Beta Secret Tool"),
        ];

        var ctrl = BuildController(repo, workspaces, Principal(OwnerUserA), sitePages, ownProjects);
        var ok = Assert.IsType<OkObjectResult>(await ctrl.ListToolsPages(ct: CancellationToken.None));
        var payload = Assert.IsType<VideoProjectsController.VideoToolsPagesResponse>(ok.Value);

        Assert.Equal("/tools/", payload.PathPrefix);
        Assert.Equal(2, payload.TotalCount);
        Assert.Equal(2, payload.Pages.Count);
        Assert.DoesNotContain(payload.Pages, p => p.Url.Contains("/blog/", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(payload.Pages, p => p.Url.Contains("beta.example.com", StringComparison.OrdinalIgnoreCase));

        var hubspot = Assert.Single(payload.Pages, p => p.SitePageId == hubspotId);
        Assert.Equal(proj1, hubspot.RagProjectId);
        Assert.Equal(run1, hubspot.RunId);
        Assert.Equal("HubSpot CRM Guide", hubspot.Title);

        // Deduplicated by canonical URL preferring newer crawl
        var zapier = Assert.Single(payload.Pages, p => p.Url.Contains("zapier", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(zapierNewId, zapier.SitePageId);
        Assert.Equal(proj2, zapier.RagProjectId);
        Assert.Equal(t2, zapier.CrawledAt);

        // Search filter matches title or URL case-insensitively
        var searchOk = Assert.IsType<OkObjectResult>(await ctrl.ListToolsPages(search: "hubspot", ct: CancellationToken.None));
        var searchPayload = Assert.IsType<VideoProjectsController.VideoToolsPagesResponse>(searchOk.Value);
        Assert.Equal(1, searchPayload.TotalCount);
        Assert.Equal(hubspotId, Assert.Single(searchPayload.Pages).SitePageId);

        // Explicit pathPrefix="" or "/" returns all pages including /blog/
        var allOk = Assert.IsType<OkObjectResult>(await ctrl.ListToolsPages(pathPrefix: "", ct: CancellationToken.None));
        var allPayload = Assert.IsType<VideoProjectsController.VideoToolsPagesResponse>(allOk.Value);
        Assert.Equal("/", allPayload.PathPrefix);
        Assert.Equal(3, allPayload.TotalCount);
        Assert.Contains(allPayload.Pages, p => p.SitePageId == blogId);
    }

    [Fact]
    public async Task ListToolsPages_supports_explicit_ragProjectId_and_fails_closed_for_cross_tenant_or_unauthorized()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var ownProjects = new StubOwnProjects();
        var crawls = new StubSiteCrawls();
        var crawlPages = new StubCrawlPages();
        var sitePages = new SitePages(ownProjects, crawls, crawlPages, new StubRagClient());

        var projA = Guid.NewGuid();
        var projB = Guid.NewGuid();
        var runA = Guid.NewGuid();
        var runB = Guid.NewGuid();
        var t = new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero);

        ownProjects.Projects[projA] = (OwnerUserA, SampleRagProject(projA, "Alpha Site", runA, new DateOnly(2026, 12, 12)));
        ownProjects.Projects[projB] = (OwnerUserB, SampleRagProject(projB, "Beta Site", runB, new DateOnly(2026, 12, 12)));
        crawls.ByProjectRun[runA] = new SiteCrawl(runA, t);
        crawls.ByProjectRun[runB] = new SiteCrawl(runB, t);

        var pageA = Guid.NewGuid();
        crawlPages.PagesByRun[runA] =
        [
            new GeekCrawlerPageDto(pageA, runA, "https://geekatyourspot.com", "https://geekatyourspot.com/tools/seo/ahrefs", "https://geekatyourspot.com/tools/seo/ahrefs", 200, true, null, null, t, "Ahrefs Tool Review"),
        ];

        var ctrlA = BuildController(repo, workspaces, Principal(OwnerUserA), sitePages, ownProjects);
        var ok = Assert.IsType<OkObjectResult>(await ctrlA.ListToolsPages(ragProjectId: projA, ct: CancellationToken.None));
        var payload = Assert.IsType<VideoProjectsController.VideoToolsPagesResponse>(ok.Value);
        Assert.Equal(0, ownProjects.ListCallCount); // Explicit ragProjectId goes straight to SitePages.ListAsync
        Assert.Single(payload.Pages);
        Assert.Equal(pageA, payload.Pages[0].SitePageId);

        // Cross-tenant ragProjectId -> 404
        var cross = Assert.IsType<ObjectResult>(await ctrlA.ListToolsPages(ragProjectId: projB, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, cross.StatusCode);

        // RBAC runs BEFORE ragProjectId == Guid.Empty validation
        var strangerCtrl = BuildController(repo, workspaces, Principal(StrangerUser), sitePages, ownProjects);
        var strangerRefusal = Assert.IsType<ObjectResult>(await strangerCtrl.ListToolsPages(ragProjectId: Guid.Empty, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, strangerRefusal.StatusCode);

        // Authorized user with Guid.Empty -> 400
        var emptyRefusal = Assert.IsType<ObjectResult>(await ctrlA.ListToolsPages(ragProjectId: Guid.Empty, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, emptyRefusal.StatusCode);

        // Store outage fails closed with 503
        crawls.ThrowOnNewest = new HttpRequestException("crawler down");
        var unavailable = Assert.IsType<ObjectResult>(await ctrlA.ListToolsPages(ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.StatusCode);
    }

    [Fact]
    public async Task Http_routes_enforce_manage_policy_and_bind_query_parameters()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var ownProjects = new StubOwnProjects();
        var crawls = new StubSiteCrawls();
        var crawlPages = new StubCrawlPages();
        var sitePages = new SitePages(ownProjects, crawls, crawlPages, new StubRagClient());

        var jobA = SampleJob(WorkspaceA);
        repo.Jobs[jobA.Id] = jobA;

        var projA = Guid.NewGuid();
        var runA = Guid.NewGuid();
        var t = new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero);
        ownProjects.Projects[projA] = (OwnerUserA, SampleRagProject(projA, "Alpha", runA, new DateOnly(2026, 12, 12)));
        crawls.ByProjectRun[runA] = new SiteCrawl(runA, t);
        crawlPages.PagesByRun[runA] =
        [
            new GeekCrawlerPageDto(Guid.NewGuid(), runA, "https://geekatyourspot.com", "https://geekatyourspot.com/tools/crm/pipedrive", "https://geekatyourspot.com/tools/crm/pipedrive", 200, true, null, null, t, "Pipedrive"),
            new GeekCrawlerPageDto(Guid.NewGuid(), runA, "https://geekatyourspot.com", "https://geekatyourspot.com/about", "https://geekatyourspot.com/about", 200, true, null, null, t, "About"),
        ];

        await using var app = await StartTestApiAsync(repo, workspaces, ownProjects, sitePages);
        var client = app.GetTestClient();

        // Missing auth -> 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync($"/api/geek-video/jobs/{jobA.Id:D}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/geek-video/tools-pages")).StatusCode);

        // Wrong scope -> 403
        using (var wrongScopeReq = new HttpRequestMessage(HttpMethod.Get, $"/api/geek-video/jobs/{jobA.Id:D}"))
        {
            wrongScopeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|profile");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(wrongScopeReq)).StatusCode);
        }

        // Valid scope -> 200 for job
        using (var jobReq = new HttpRequestMessage(HttpMethod.Get, $"/api/geek-video/jobs/{jobA.Id:D}"))
        {
            jobReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|{VideoAuthConstants.ManageScope}");
            using var jobRes = await client.SendAsync(jobReq);
            Assert.Equal(HttpStatusCode.OK, jobRes.StatusCode);
            var job = await jobRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
            Assert.Equal(jobA.Id, job!.Id);
        }

        // Default tools-pages -> only /tools/
        using (var toolsReq = new HttpRequestMessage(HttpMethod.Get, "/api/geek-video/tools-pages"))
        {
            toolsReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|{VideoAuthConstants.ManageScope}");
            using var toolsRes = await client.SendAsync(toolsReq);
            Assert.Equal(HttpStatusCode.OK, toolsRes.StatusCode);
            using var doc = JsonDocument.Parse(await toolsRes.Content.ReadAsStringAsync());
            Assert.Equal("/tools/", doc.RootElement.GetProperty("pathPrefix").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("totalCount").GetInt32());
            Assert.Equal("Pipedrive", doc.RootElement.GetProperty("pages")[0].GetProperty("title").GetString());
        }

        // Empty query param ?pathPrefix= -> returns all pages with pathPrefix "/"
        using (var allReq = new HttpRequestMessage(HttpMethod.Get, "/api/geek-video/tools-pages?pathPrefix="))
        {
            allReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|{VideoAuthConstants.ManageScope}");
            using var allRes = await client.SendAsync(allReq);
            Assert.Equal(HttpStatusCode.OK, allRes.StatusCode);
            using var doc = JsonDocument.Parse(await allRes.Content.ReadAsStringAsync());
            Assert.Equal("/", doc.RootElement.GetProperty("pathPrefix").GetString());
            Assert.Equal(2, doc.RootElement.GetProperty("totalCount").GetInt32());
        }
    }

    [Fact]
    public async Task CreateShortDrafts_http_route_accepts_empty_body_and_empty_json_object_without_415()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var ownProjects = new StubOwnProjects();
        var sitePages = new SitePages(ownProjects, new StubSiteCrawls(), new StubCrawlPages(), new StubRagClient());
        var shortsService = new VideoShortsService(repo, new StubDraftStore());

        var now = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);
        var projectId = Guid.NewGuid();
        var shortId = Guid.NewGuid();
        var videoMediaId = Guid.NewGuid();
        var thumbMediaId = Guid.NewGuid();

        repo.Projects[projectId] = new VideoProjectDto(
            projectId, WorkspaceA, VideoSourceTypes.SitePage, null, "page-1",
            "https://geekatyourspot.com/tools/marketing/zapier", "Zapier Guide",
            VideoContentAngles.ToolOverview, VideoProjectStatuses.Rendered, 1,
            videoMediaId, thumbMediaId, 90_000, null, null, null, null, OwnerUserA, now, now);
        repo.Shorts[shortId] = new VideoShortDto(
            shortId, WorkspaceA, projectId, "Zapier Quick Tip", "Save hours automating workflows.",
            VideoShortSourceModes.NativeScenes, ["scene-1"], null, null,
            VideoShortCropModes.NativeVertical, "word_highlight", "Try it today.",
            null, videoMediaId, thumbMediaId, VideoShortStatuses.Rendered, now, now);

        await using var app = await StartTestApiAsync(repo, workspaces, ownProjects, sitePages, shortsService);
        var client = app.GetTestClient();
        var route = $"/api/geek-video/projects/{projectId:D}/shorts/{shortId:D}/drafts";

        // 1. Raw bodyless POST (no Content-Type, no body) must succeed with 200 OK (never 415 Unsupported Media Type)
        using (var emptyReq = new HttpRequestMessage(HttpMethod.Post, route))
        {
            emptyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|{VideoAuthConstants.ManageScope}");
            using var emptyRes = await client.SendAsync(emptyReq);
            Assert.Equal(HttpStatusCode.OK, emptyRes.StatusCode);
            var drafts = await emptyRes.Content.ReadFromJsonAsync<List<AgentRunDraft>>(GeekApiJsonOptions.ForBinding());
            Assert.NotNull(drafts);
            Assert.Equal(4, drafts!.Count);
        }

        // 2. Chunked empty-body POST (no Content-Length, no Content-Type) must also succeed with 200 OK (never 415)
        using (var chunkedEmptyReq = new HttpRequestMessage(HttpMethod.Post, route))
        {
            chunkedEmptyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|{VideoAuthConstants.ManageScope}");
            chunkedEmptyReq.Content = new StreamContent(new MemoryStream([]));
            chunkedEmptyReq.Headers.TransferEncodingChunked = true;
            using var chunkedEmptyRes = await client.SendAsync(chunkedEmptyReq);
            Assert.Equal(HttpStatusCode.OK, chunkedEmptyRes.StatusCode);
            var drafts = await chunkedEmptyRes.Content.ReadFromJsonAsync<List<AgentRunDraft>>(GeekApiJsonOptions.ForBinding());
            Assert.NotNull(drafts);
            Assert.Equal(4, drafts!.Count);
        }

        // 3. JSON '{}' POST (Content-Type: application/json) must also succeed with 200 OK
        using (var jsonReq = new HttpRequestMessage(HttpMethod.Post, route))
        {
            jsonReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|{VideoAuthConstants.ManageScope}");
            jsonReq.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var jsonRes = await client.SendAsync(jsonReq);
            Assert.Equal(HttpStatusCode.OK, jsonRes.StatusCode);
            var drafts = await jsonRes.Content.ReadFromJsonAsync<List<AgentRunDraft>>(GeekApiJsonOptions.ForBinding());
            Assert.NotNull(drafts);
            Assert.Equal(4, drafts!.Count);
        }
    }

    [Fact]
    public async Task GetMediaUrl_returns_200_with_signed_url_for_workspace_owned_project_job_and_brand_media()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var now = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);
        var mediaSettings = ConfiguredMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);
        var renderJobService = new VideoRenderJobService(repo, uploadTokenSigner: signer, mediaSettings: mediaSettings, workspaces: workspaces, clock: clock);

        var projectId = Guid.NewGuid();
        var longFormMediaId = Guid.NewGuid();
        var thumbnailMediaId = Guid.NewGuid();
        var shortId = Guid.NewGuid();
        var shortJobId = Guid.NewGuid();
        var shortOutputMediaId = Guid.NewGuid();
        var brandLogoMediaId = Guid.NewGuid();

        repo.Projects[projectId] = new VideoProjectDto(
            projectId, WorkspaceA, VideoSourceTypes.SitePage, null, "page-1",
            "https://geekatyourspot.com/tools/marketing/zapier", "Zapier Guide",
            VideoContentAngles.ToolOverview, VideoProjectStatuses.Rendered, 1,
            longFormMediaId, thumbnailMediaId, 90_000, null, null, null, null, OwnerUserA, now, now);

        repo.Jobs[shortJobId] = new RenderJobDto(
            shortJobId, WorkspaceA, projectId, shortId, RenderJobTypes.ShortRepurpose,
            new RenderSpecDto(shortJobId, WorkspaceA, projectId, shortId, RenderJobTypes.ShortRepurpose),
            RenderJobStatuses.Ready, 100, "mac-m4", null, null,
            shortOutputMediaId, null, null, now, now, now);

        repo.Brands[WorkspaceA] = new TenantBrandDto(
            WorkspaceA, "alpha", null, "Alpha Video",
            brandLogoMediaId, null, null, new ThemeTokensDto(),
            VideoBrandRules.DefaultVoiceId, VideoBrandRules.DefaultFps, VideoBrandRules.DefaultResolution,
            new Dictionary<string, string>(), now);

        var ownerCtrl = BuildController(repo, workspaces, Principal(OwnerUserA), renderJobService: renderJobService);
        var reviewerCtrl = BuildController(repo, workspaces, Principal(ReviewerUserA), renderJobService: renderJobService);
        var expectedExpiry = DateTimeOffset.FromUnixTimeSeconds((now + MediaFetchToken.Lifetime).ToUnixTimeSeconds());
        var tokenHandler = new JsonWebTokenHandler();

        async Task AssertSignedAsync(VideoProjectsController ctrl, Guid mediaId)
        {
            var ok = Assert.IsType<OkObjectResult>(await ctrl.GetMediaUrl(mediaId, CancellationToken.None));
            var view = Assert.IsType<VideoRenderJobService.MediaFetchUrlView>(ok.Value);
            Assert.Equal(mediaId, view.MediaId);
            Assert.StartsWith("https://geek-media.geekatyourspot.com/m/", view.Url, StringComparison.Ordinal);
            Assert.Equal(expectedExpiry, view.ExpiresAt);

            var token = view.Url["https://geek-media.geekatyourspot.com/m/".Length..];
            var validation = await tokenHandler.ValidateTokenAsync(token, new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = MediaUploadToken.Issuer,
                ValidateAudience = true,
                ValidAudience = MediaFetchToken.Audience,
                ValidateIssuerSigningKey = true,
                IssuerSigningKey = MediaPublicKey,
                ValidateLifetime = false,
            });
            Assert.True(validation.IsValid);
            Assert.Equal(WorkspaceA.ToString("D"), validation.Claims[MediaUploadToken.WorkspaceClaim].ToString());
            Assert.Equal(mediaId.ToString("D"), validation.Claims[MediaUploadToken.MediaClaim].ToString());
        }

        await AssertSignedAsync(ownerCtrl, longFormMediaId);
        await AssertSignedAsync(ownerCtrl, thumbnailMediaId);
        await AssertSignedAsync(ownerCtrl, shortOutputMediaId);
        await AssertSignedAsync(ownerCtrl, brandLogoMediaId);
        await AssertSignedAsync(reviewerCtrl, longFormMediaId);

        // Verify HTTP route binding, auth policy, and camelCase JSON response
        var ownProjects = new StubOwnProjects();
        var sitePages = new SitePages(ownProjects, new StubSiteCrawls(), new StubCrawlPages(), new StubRagClient());
        await using var app = await StartTestApiAsync(repo, workspaces, ownProjects, sitePages, renderJobService: renderJobService);
        var client = app.GetTestClient();
        var route = $"/api/geek-video/media/{longFormMediaId:D}/url";

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);

        using (var wrongScopeReq = new HttpRequestMessage(HttpMethod.Get, route))
        {
            wrongScopeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|profile");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(wrongScopeReq)).StatusCode);
        }

        using (var okReq = new HttpRequestMessage(HttpMethod.Get, route))
        {
            okReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", $"{OwnerUserA:D}|{VideoAuthConstants.ManageScope}");
            using var res = await client.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.Equal(longFormMediaId, doc.RootElement.GetProperty("mediaId").GetGuid());
            Assert.StartsWith("https://geek-media.geekatyourspot.com/m/", doc.RootElement.GetProperty("url").GetString(), StringComparison.Ordinal);
            Assert.Equal(expectedExpiry, doc.RootElement.GetProperty("expiresAt").GetDateTimeOffset());
        }
    }

    [Fact]
    public async Task GetMediaUrl_returns_404_for_cross_tenant_or_unknown_media()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var now = new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero);
        var clock = new FixedClock(now);
        var mediaSettings = ConfiguredMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, clock);
        var renderJobService = new VideoRenderJobService(repo, uploadTokenSigner: signer, mediaSettings: mediaSettings, workspaces: workspaces, clock: clock);

        var projectId = Guid.NewGuid();
        var longFormMediaId = Guid.NewGuid();
        var shortOutputMediaId = Guid.NewGuid();
        var brandLogoMediaId = Guid.NewGuid();

        repo.Projects[projectId] = new VideoProjectDto(
            projectId, WorkspaceA, VideoSourceTypes.SitePage, null, "page-1",
            "https://geekatyourspot.com/tools/marketing/zapier", "Zapier Guide",
            VideoContentAngles.ToolOverview, VideoProjectStatuses.Rendered, 1,
            longFormMediaId, null, 90_000, null, null, null, null, OwnerUserA, now, now);

        var jobId = Guid.NewGuid();
        repo.Jobs[jobId] = new RenderJobDto(
            jobId, WorkspaceA, projectId, Guid.NewGuid(), RenderJobTypes.ShortRepurpose,
            new RenderSpecDto(jobId, WorkspaceA, projectId, null, RenderJobTypes.ShortRepurpose),
            RenderJobStatuses.Ready, 100, "mac-m4", null, null,
            shortOutputMediaId, null, null, now, now, now);

        repo.Brands[WorkspaceA] = new TenantBrandDto(
            WorkspaceA, "alpha", null, "Alpha Video",
            brandLogoMediaId, null, null, new ThemeTokensDto(),
            VideoBrandRules.DefaultVoiceId, VideoBrandRules.DefaultFps, VideoBrandRules.DefaultResolution,
            new Dictionary<string, string>(), now);

        // Cross-tenant owner B must get 404 not_found for every Workspace A asset
        var otherCtrl = BuildController(repo, workspaces, Principal(OwnerUserB), renderJobService: renderJobService);
        foreach (var mediaId in new[] { longFormMediaId, shortOutputMediaId, brandLogoMediaId })
        {
            var cross = Assert.IsType<ObjectResult>(await otherCtrl.GetMediaUrl(mediaId, CancellationToken.None));
            Assert.Equal(StatusCodes.Status404NotFound, cross.StatusCode);
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(cross.Value));
            Assert.Equal(VideoFailureCodes.NotFound, doc.RootElement.GetProperty("code").GetString());
        }

        // Same-workspace owner requesting an unknown mediaId gets 404 not_found
        var ownerCtrl = BuildController(repo, workspaces, Principal(OwnerUserA), renderJobService: renderJobService);
        var unknown = Assert.IsType<ObjectResult>(await ownerCtrl.GetMediaUrl(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, unknown.StatusCode);
        using var unknownDoc = JsonDocument.Parse(JsonSerializer.Serialize(unknown.Value));
        Assert.Equal(VideoFailureCodes.NotFound, unknownDoc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task GetMediaUrl_enforces_workspace_rbac_before_mediaId_validation()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var mediaSettings = ConfiguredMediaSettings();
        var signer = new MediaUploadTokenSigner(mediaSettings, TimeProvider.System);
        var renderJobService = new VideoRenderJobService(repo, uploadTokenSigner: signer, mediaSettings: mediaSettings, workspaces: workspaces);

        // ClientGuest lacks ViewRunsAndDrafts -> 403 even when mediaId == Guid.Empty
        var guestCtrl = BuildController(repo, workspaces, Principal(ClientGuestUserA), renderJobService: renderJobService);
        var guestRefusal = Assert.IsType<ObjectResult>(await guestCtrl.GetMediaUrl(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestRefusal.StatusCode);

        // Stranger has no workspace membership -> 403 even when mediaId == Guid.Empty
        var strangerCtrl = BuildController(repo, workspaces, Principal(StrangerUser), renderJobService: renderJobService);
        var strangerRefusal = Assert.IsType<ObjectResult>(await strangerCtrl.GetMediaUrl(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, strangerRefusal.StatusCode);

        // Authorized workspace member with Guid.Empty -> 400 invalid_request
        var ownerCtrl = BuildController(repo, workspaces, Principal(OwnerUserA), renderJobService: renderJobService);
        var invalid = Assert.IsType<ObjectResult>(await ownerCtrl.GetMediaUrl(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, invalid.StatusCode);
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(invalid.Value));
        Assert.Equal(VideoFailureCodes.InvalidRequest, doc.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task GetMediaUrl_returns_503_not_configured_when_media_signing_is_not_configured()
    {
        var repo = new StubVideoRepo();
        var workspaces = new StubWorkspaces();
        var unconfiguredSettings = UnconfiguredMediaSettings();
        var unconfiguredSigner = new MediaUploadTokenSigner(unconfiguredSettings, TimeProvider.System);
        var unconfiguredService = new VideoRenderJobService(repo, uploadTokenSigner: unconfiguredSigner, mediaSettings: unconfiguredSettings, workspaces: workspaces);

        var ownerCtrlUnconfigured = BuildController(repo, workspaces, Principal(OwnerUserA), renderJobService: unconfiguredService);
        var unconfiguredResult = Assert.IsType<ObjectResult>(await ownerCtrlUnconfigured.GetMediaUrl(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unconfiguredResult.StatusCode);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(unconfiguredResult.Value)))
        {
            Assert.Equal(VideoFailureCodes.NotConfigured, doc.RootElement.GetProperty("code").GetString());
        }

        // Also when renderJobService is not wired at all
        var ownerCtrlNullService = BuildController(repo, workspaces, Principal(OwnerUserA), renderJobService: null);
        var nullServiceResult = Assert.IsType<ObjectResult>(await ownerCtrlNullService.GetMediaUrl(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, nullServiceResult.StatusCode);
        using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(nullServiceResult.Value)))
        {
            Assert.Equal(VideoFailureCodes.NotConfigured, doc.RootElement.GetProperty("code").GetString());
        }
    }
}
