using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GeekAPI;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.Controllers.Video.Hubs;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.HttpClients;
using GeekAPI.Middleware;
using GeekAPI.Services.ContentCreator.Generation;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Video;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Middleware;
using GeekRepository.Controllers.Video;
using GeekRepository.Data;
using GeekRepository.Infrastructure.Video;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Encodings.Web;

namespace GeekBackend.Tests.Video;

[Collection(ApiKeyEnvironmentCollection.Name)]
public sealed class VideoStoryboardAndGuardrailTests
{
    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid EditorUser = Guid.Parse("22222222-0000-0000-0000-000000000002");
    private static readonly Guid ClientGuestUser = Guid.Parse("33333333-0000-0000-0000-000000000003");
    private static readonly Guid DemoUser = Guid.Parse("44444444-0000-0000-0000-000000000004");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid WorkspaceDemo = Guid.Parse("dddddddd-0000-0000-0000-00000000000d");
    private static readonly Guid BrandProfileA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000b");

    private static ClaimsPrincipal Principal(Guid userId, string scope = "geek-social-v2.manage", string? role = null, string? email = null)
    {
        var claims = new List<Claim> { new("sub", userId.ToString("D")), new("scope", scope) };
        if (!string.IsNullOrWhiteSpace(role)) claims.Add(new Claim("role", role));
        if (!string.IsNullOrWhiteSpace(email)) claims.Add(new Claim("email", email));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private sealed class StubWorkspaceStore : IWorkspaceStore, IWorkspaceMemberStore
    {
        private static readonly Workspace AlphaWs = new(WorkspaceA, OwnerUser, "Alpha", 1, DateTimeOffset.UnixEpoch, false, OperatorSince: DateTimeOffset.UnixEpoch);
        private static readonly Workspace DemoWs = new(WorkspaceDemo, DemoUser, "Demo", 1, DateTimeOffset.UnixEpoch, true);

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId switch
            {
                _ when ownerUserId == OwnerUser => Result<Workspace>.Success(AlphaWs),
                _ when ownerUserId == DemoUser => Result<Workspace>.Success(DemoWs),
                _ => Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound),
            });

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            if (userId == OwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == EditorUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, EditorUser, WorkspaceRoles.Editor, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == ClientGuestUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ClientGuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == DemoUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(DemoWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceDemo, DemoUser, WorkspaceRoles.Owner, DemoUser, DateTimeOffset.UnixEpoch))));
            return Task.FromResult(Result<WorkspaceMembership>.Failure("No membership.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId switch
            {
                _ when workspaceId == WorkspaceA => Result<Workspace>.Success(AlphaWs),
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

    private sealed class StubBrandBrainStore : IBrandBrainStore
    {
        public BrandProfile? Profile { get; set; } = new(
            BrandProfileA, WorkspaceA, null, BrandProfileKinds.BrandBase,
            "Geek @ Your Spot", "Geek @ Your Spot", "geekatyourspot.com",
            "Get Your Free AI Assessment", "https://geekatyourspot.com",
            JsonDocument.Parse("{}").RootElement, JsonDocument.Parse("{}").RootElement,
            null, null, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        public List<BrandPolicyRule> Rules { get; } = [];
        public bool FailRules { get; set; }

        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Profile is not null
                ? Result<BrandProfile>.Success(Profile)
                : Result<BrandProfile>.Failure("No profile.", StoreFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(FailRules
                ? Result<IReadOnlyList<BrandPolicyRule>>.Failure("Brand store offline.", StoreFailureCodes.StoreUnavailable)
                : Result<IReadOnlyList<BrandPolicyRule>>.Success(Rules.Where(r => !activeOnly || r.IsActive).ToList()));

        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryVideoRepository : IVideoRepositoryClient
    {
        public Dictionary<Guid, TenantBrandDto> Brands { get; } = new();
        public Dictionary<Guid, VideoProjectDto> Projects { get; } = new();
        public Dictionary<Guid, VideoStoryboardDto> Storyboards { get; } = new();

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Brands.TryGetValue(workspaceId, out var b)
                ? Result<TenantBrandDto>.Success(b)
                : Result<TenantBrandDto>.Failure("No brand.", VideoFailureCodes.NotFound));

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
                DateTimeOffset.UtcNow);
            Brands[workspaceId] = dto;
            return Task.FromResult(Result<TenantBrandDto>.Success(dto));
        }

        public Task<Result<PublicTenantThemeDto>> ResolveBrandByHostAsync(string host, CancellationToken ct = default)
        {
            var canonical = VideoBrandRules.CanonicalHost(host);
            if (canonical is null)
                return Task.FromResult(Result<PublicTenantThemeDto>.Failure("Invalid host.", VideoFailureCodes.InvalidRequest));

            var match = Brands.Values.FirstOrDefault(b =>
                b.CustomDomain == canonical || VideoBrandRules.PlatformHost(b.Slug) == canonical);
            return Task.FromResult(match is null
                ? Result<PublicTenantThemeDto>.Failure("Not found.", VideoFailureCodes.NotFound)
                : Result<PublicTenantThemeDto>.Success(new PublicTenantThemeDto(
                    match.WorkspaceId, match.Slug, match.AppName, match.LogoMediaId, match.FaviconMediaId, match.ThemeTokens)));
        }

        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default)
        {
            var list = Projects.Values.Where(p => p.WorkspaceId == workspaceId && (status is null || p.Status == status)).ToList();
            return Task.FromResult(Result<IReadOnlyList<VideoProjectDto>>.Success(list));
        }

        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Projects.TryGetValue(projectId, out var p) && p.WorkspaceId == workspaceId
                ? Result<VideoProjectDto>.Success(p)
                : Result<VideoProjectDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoProjectDto>> CreateProjectAsync(Guid workspaceId, CreateVideoProjectCommand command, CancellationToken ct = default)
        {
            var now = DateTimeOffset.UtcNow;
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
            if (!Projects.TryGetValue(projectId, out var p) || p.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Not found.", VideoFailureCodes.NotFound));
            if (p.Version != command.ExpectedVersion)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Version conflict.", VideoFailureCodes.Conflict));
            var updated = p with
            {
                SourceTitle = command.SourceTitle ?? p.SourceTitle,
                Status = command.Status ?? p.Status,
                Version = p.Version + 1,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            Projects[projectId] = updated;
            return Task.FromResult(Result<VideoProjectDto>.Success(updated));
        }

        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var p) || p.WorkspaceId != workspaceId)
                return Task.FromResult(Result<bool>.Failure("Not found.", VideoFailureCodes.NotFound));
            Projects.Remove(projectId);
            Storyboards.Remove(projectId);
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Storyboards.TryGetValue(projectId, out var b) && b.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(b)
                : Result<VideoStoryboardDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var p) || p.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Project not found.", VideoFailureCodes.NotFound));

            if (!Storyboards.TryGetValue(projectId, out var existing))
            {
                if (command.ExpectedVersion is not (0 or 1))
                    return Task.FromResult(Result<VideoStoryboardDto>.Failure("Storyboard version conflict.", VideoFailureCodes.Conflict));

                var created = new VideoStoryboardDto(
                    Guid.NewGuid(), workspaceId, projectId,
                    command.Title, command.Description, command.Tags ?? [],
                    command.VoiceId ?? VideoBrandRules.DefaultVoiceId,
                    command.CanvasColor ?? VideoBrandRules.DefaultCanvasColor,
                    command.AspectRatio ?? VideoAspectRatios.Landscape16x9,
                    command.Fps ?? VideoBrandRules.DefaultFps,
                    command.Scenes ?? [],
                    command.GuardrailReport ?? GuardrailReportDto.Empty,
                    1, DateTimeOffset.UtcNow);
                Storyboards[projectId] = created;
                if (command.ProjectStatus is not null)
                    Projects[projectId] = p with { Status = command.ProjectStatus, UpdatedAt = DateTimeOffset.UtcNow };
                return Task.FromResult(Result<VideoStoryboardDto>.Success(created));
            }

            if (command.ExpectedVersion != existing.Version)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Storyboard version conflict.", VideoFailureCodes.Conflict));

            var updated = existing with
            {
                Title = command.Title,
                Description = command.Description,
                Tags = command.Tags ?? existing.Tags,
                VoiceId = command.VoiceId ?? existing.VoiceId,
                CanvasColor = command.CanvasColor ?? existing.CanvasColor,
                AspectRatio = command.AspectRatio ?? existing.AspectRatio,
                Fps = command.Fps ?? existing.Fps,
                Scenes = command.Scenes ?? existing.Scenes,
                GuardrailReport = command.GuardrailReport ?? GuardrailReportDto.Empty,
                Version = existing.Version + 1,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            Storyboards[projectId] = updated;
            if (command.ProjectStatus is not null)
                Projects[projectId] = p with { Status = command.ProjectStatus, UpdatedAt = DateTimeOffset.UtcNow };
            return Task.FromResult(Result<VideoStoryboardDto>.Success(updated));
        }

        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default) => throw new NotSupportedException();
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

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string PathAndQuery, string? VideoWorkspaceHeader)> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var header = request.Headers.TryGetValues("X-Video-Workspace", out var values) ? values.Single() : null;
            Calls.Add((request.Method, request.RequestUri!.PathAndQuery, header));
            return Task.FromResult(respond(request));
        }
    }

    private sealed class TestEnv(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = null!;
    }

    [Fact]
    public void VideoGuardrailValidator_flags_dashes_smbs_and_workspace_rules_with_exact_field_paths()
    {
        var blockerRuleId = Guid.NewGuid();
        var warningRuleId = Guid.NewGuid();
        var inactiveRuleId = Guid.NewGuid();
        var linkedinOnlyRuleId = Guid.NewGuid();

        var rules = new List<BrandPolicyRule>
        {
            new(blockerRuleId, WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase, null,
                "guaranteed results", "Avoid absolute promises.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new(warningRuleId, WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase, "youtube",
                "synergy", "Prefer concrete terms.", BrandPolicySeverities.Warning, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new(inactiveRuleId, WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase, null,
                "Zapier", "Inactive rule should not fire.", BrandPolicySeverities.Blocker, false,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
            new(linkedinOnlyRuleId, WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase, "linkedin",
                "automation", "LinkedIn-only rule should not fire on YouTube storyboard.", BrandPolicySeverities.Blocker, true,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch),
        };

        var storyboard = new VideoStoryboardDto(
            Guid.NewGuid(),
            WorkspaceA,
            Guid.NewGuid(),
            Title: "Zapier \u2014 Workflow Guide",
            Description: "Compare pricing \u2013 save hours with automation.",
            Tags: ["zapier", "automation"],
            VoiceId: "am_mark",
            CanvasColor: "#0b162a",
            AspectRatio: VideoAspectRatios.Landscape16x9,
            Fps: 24,
            Scenes:
            [
                new VideoSceneDto(
                    "scene-1",
                    "Intro",
                    "Built for every SMB looking for guaranteed results.",
                    VideoVisualPresets.LogoIntro,
                    TitleOverlay: "Clean Intro"),
                new VideoSceneDto(
                    "scene-2",
                    "Benefits",
                    "Small businesses save ten hours each week with synergy.",
                    VideoVisualPresets.FeatureCallout,
                    TitleOverlay: "Built for SMBs"),
            ],
            GuardrailReport: GuardrailReportDto.Empty,
            Version: 1,
            UpdatedAt: DateTimeOffset.UtcNow);

        var report = VideoGuardrailValidator.ValidateStoryboard(storyboard, rules);

        Assert.False(report.Passed);
        Assert.Equal(5, report.ErrorCount);
        Assert.Equal(1, report.WarningCount);
        Assert.Contains(report.Issues, i => i.Field == "title" && i.Severity == BrandPolicySeverities.Blocker);
        Assert.Contains(report.Issues, i => i.Field == "description" && i.Severity == BrandPolicySeverities.Blocker);
        Assert.Contains(report.Issues, i => i.Field == "scenes[0].narrationText" && i.Severity == BrandPolicySeverities.Blocker && i.Message.Contains("small businesses", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(report.Issues, i => i.Field == "scenes[0].narrationText" && i.RuleId == blockerRuleId && i.Severity == BrandPolicySeverities.Blocker && i.Suggestion == "Avoid absolute promises.");
        Assert.Contains(report.Issues, i => i.Field == "scenes[1].titleOverlay" && i.Severity == BrandPolicySeverities.Blocker);
        Assert.Contains(report.Issues, i => i.Field == "scenes[1].narrationText" && i.RuleId == warningRuleId && i.Severity == BrandPolicySeverities.Warning);
        Assert.DoesNotContain(report.Issues, i => i.RuleId == inactiveRuleId || i.RuleId == linkedinOnlyRuleId);

        // Clean copy with warning-only rule passes.
        var cleanWithWarning = storyboard with
        {
            Title = "Zapier Workflow Guide",
            Description = "Compare pricing and save hours with automation.",
            Scenes =
            [
                new VideoSceneDto("scene-1", "Intro", "Built for small businesses with synergy.", VideoVisualPresets.LogoIntro, TitleOverlay: "Clean Intro"),
            ],
        };
        var warningOnlyReport = VideoGuardrailValidator.ValidateStoryboard(cleanWithWarning, rules);
        Assert.True(warningOnlyReport.Passed);
        Assert.Equal(0, warningOnlyReport.ErrorCount);
        Assert.Equal(1, warningOnlyReport.WarningCount);
    }

    [Fact]
    public async Task Patch_storyboard_runs_guardrails_immediately_persists_report_and_returns_409_on_stale_version()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        brand.Rules.Add(new BrandPolicyRule(
            Guid.NewGuid(), WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase, null,
            "magic bullet", "Be specific about how the tool works.", BrandPolicySeverities.Blocker, true,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

        var controller = new VideoProjectsController(repo, workspaces, brand, workspaces)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(OwnerUser) } },
        };

        var createdProject = Assert.IsType<CreatedResult>(await controller.CreateProject(
            new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Zapier Guide"),
            CancellationToken.None));
        var project = Assert.IsType<VideoProjectDto>(createdProject.Value);

        // Save initial storyboard containing an em dash and banned phrase -> 200 OK with computed GuardrailReport persisted.
        var firstSave = Assert.IsType<OkObjectResult>(await controller.UpsertStoryboard(
            project.Id,
            new UpsertVideoStoryboardCommand(
                ExpectedVersion: 0,
                Title: "Zapier \u2014 Guide",
                Description: "Automated workflows for small businesses.",
                Scenes: [new VideoSceneDto("s1", "Hook", "Not a magic bullet for SMBs.", VideoVisualPresets.MascotExplainer)]),
            CancellationToken.None));
        var saved = Assert.IsType<VideoStoryboardDto>(firstSave.Value);
        Assert.Equal(1, saved.Version);
        Assert.False(saved.GuardrailReport.Passed);
        Assert.True(saved.GuardrailReport.ErrorCount >= 3);
        Assert.Contains(saved.GuardrailReport.Issues, i => i.Field == "title");
        Assert.Contains(saved.GuardrailReport.Issues, i => i.Field == "scenes[0].narrationText");
        Assert.Equal(saved.GuardrailReport, repo.Storyboards[project.Id].GuardrailReport);

        // Stale expectedVersion -> 409 Conflict without modifying stored storyboard.
        var stale = await controller.UpsertStoryboard(
            project.Id,
            new UpsertVideoStoryboardCommand(ExpectedVersion: 0, Title: "Overwrite Attempt", Description: "Stale."),
            CancellationToken.None);
        var conflict = Assert.IsType<ObjectResult>(stale);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Equal("Zapier \u2014 Guide", repo.Storyboards[project.Id].Title);
        Assert.Equal(1, repo.Storyboards[project.Id].Version);

        // Matching expectedVersion=1 with clean copy -> 200 OK, Passed=true, version=2.
        var cleanSave = Assert.IsType<OkObjectResult>(await controller.UpsertStoryboard(
            project.Id,
            new UpsertVideoStoryboardCommand(
                ExpectedVersion: 1,
                Title: "Zapier Guide",
                Description: "Automated workflows for small businesses.",
                Scenes: [new VideoSceneDto("s1", "Hook", "Practical workflows for small businesses.", VideoVisualPresets.MascotExplainer)]),
            CancellationToken.None));
        var clean = Assert.IsType<VideoStoryboardDto>(cleanSave.Value);
        Assert.Equal(2, clean.Version);
        Assert.True(clean.GuardrailReport.Passed);
        Assert.Equal(0, clean.GuardrailReport.ErrorCount);

        // Brand store outage fails closed (503) rather than saving unvalidated copy.
        brand.FailRules = true;
        var outageResult = Assert.IsType<ObjectResult>(await controller.UpsertStoryboard(
            project.Id,
            new UpsertVideoStoryboardCommand(ExpectedVersion: 2, Title: "Zapier — Broken", Description: "Should fail closed."),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, outageResult.StatusCode);
        Assert.Equal(2, repo.Storyboards[project.Id].Version);
    }

    [Fact]
    public async Task Public_theme_is_anonymous_returns_only_public_fields_and_handles_missing_or_unknown_hosts()
    {
        // Verify authorization attributes directly.
        var brandControllerType = typeof(VideoBrandController);
        var classAuth = Assert.Single(brandControllerType.GetCustomAttributes<AuthorizeAttribute>());
        Assert.Equal(VideoAuthConstants.ManagePolicy, classAuth.Policy);
        var publicMethod = brandControllerType.GetMethod(nameof(VideoBrandController.GetPublicTheme))!;
        Assert.NotEmpty(publicMethod.GetCustomAttributes<AllowAnonymousAttribute>());

        // ApiKeyMiddleware allows GET /api/geek-video/public/theme without API key or JWT, while rejecting /api/geek-video/brand.
        var publicReached = false;
        var mwPublic = new ApiKeyMiddleware(_ => { publicReached = true; return Task.CompletedTask; }, new TestEnv("Production"), NullLogger<ApiKeyMiddleware>.Instance);
        var publicCtx = new DefaultHttpContext();
        publicCtx.Request.Method = HttpMethods.Get;
        publicCtx.Request.Path = "/api/geek-video/public/theme";
        publicCtx.Request.QueryString = new QueryString("?host=studio.acme.com");
        await mwPublic.InvokeAsync(publicCtx);
        Assert.True(publicReached);

        var brandReached = false;
        var mwBrand = new ApiKeyMiddleware(_ => { brandReached = true; return Task.CompletedTask; }, new TestEnv("Production"), NullLogger<ApiKeyMiddleware>.Instance);
        var brandCtx = new DefaultHttpContext();
        brandCtx.Request.Method = HttpMethods.Get;
        brandCtx.Request.Path = "/api/geek-video/brand";
        await mwBrand.InvokeAsync(brandCtx);
        Assert.False(brandReached);
        Assert.Equal(StatusCodes.Status401Unauthorized, brandCtx.Response.StatusCode);

        // Seed brand for WorkspaceA.
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var logoId = Guid.NewGuid();
        var faviconId = Guid.NewGuid();
        var watermarkId = Guid.NewGuid();
        await repo.UpsertBrandAsync(WorkspaceA, new UpsertTenantBrandCommand(
            Slug: "acme-studio",
            AppName: "Acme Studio",
            CustomDomain: "video.acme.test",
            LogoMediaId: logoId,
            FaviconMediaId: faviconId,
            WatermarkMediaId: watermarkId,
            ThemeTokens: new ThemeTokensDto("#0b162a", "#c83803", FooterText: "Acme LLC"),
            BrandAssets: new Dictionary<string, string> { ["mascot_front"] = "secret-internal-path" }));

        var anonController = new VideoBrandController(repo, workspaces, workspaces)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        // Missing or blank host -> 400
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(await anonController.GetPublicTheme(null, CancellationToken.None)).StatusCode);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(await anonController.GetPublicTheme("   ", CancellationToken.None)).StatusCode);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(await anonController.GetPublicTheme("bad host/path", CancellationToken.None)).StatusCode);

        // Unknown host -> 404
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(await anonController.GetPublicTheme("unknown.example.com", CancellationToken.None)).StatusCode);

        // Known custom domain -> 200 with ONLY PublicTenantThemeDto fields.
        var ok = Assert.IsType<OkObjectResult>(await anonController.GetPublicTheme("VIDEO.ACME.TEST:443", CancellationToken.None));
        var theme = Assert.IsType<PublicTenantThemeDto>(ok.Value);
        Assert.Equal(WorkspaceA, theme.WorkspaceId);
        Assert.Equal("acme-studio", theme.Slug);
        Assert.Equal("Acme Studio", theme.AppName);
        Assert.Equal(logoId, theme.LogoMediaId);
        Assert.Equal(faviconId, theme.FaviconMediaId);

        var json = JsonSerializer.Serialize(theme, GeekApiJsonOptions.ForBinding());
        using var doc = JsonDocument.Parse(json);
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(["appName", "faviconMediaId", "logoMediaId", "slug", "themeTokens", "workspaceId"], keys);
    }

    [Fact]
    public async Task HttpVideoRepository_sends_X_Video_Workspace_on_tenant_calls_only_and_maps_refusals()
    {
        var handler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/storyboard", StringComparison.Ordinal) && req.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("""{"code":"conflict","message":"Storyboard version mismatch."}""", Encoding.UTF8, "application/json"),
                };
            }

            if (path.EndsWith("/public/brand-by-host", StringComparison.Ordinal))
            {
                var dto = new PublicTenantThemeDto(WorkspaceA, "acme", "Acme", null, null, new ThemeTokensDto());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(dto, GeekApiJsonOptions.ForBinding()), Encoding.UTF8, "application/json"),
                };
            }

            if (path.EndsWith("/worker/claim-next", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"job":null}""", Encoding.UTF8, "application/json"),
                };
            }

            if (path.EndsWith("/projects", StringComparison.Ordinal) && req.Method == HttpMethod.Get)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("[]", Encoding.UTF8, "application/json"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var client = new HttpClient(handler, disposeHandler: false) { BaseAddress = new Uri("http://geek-repository.test/") };
        var repo = new HttpVideoRepository(client, NullLogger<HttpVideoRepository>.Instance);

        var projects = await repo.ListProjectsAsync(WorkspaceA, VideoProjectStatuses.Draft, CancellationToken.None);
        Assert.True(projects.IsSuccess);

        var conflict = await repo.UpsertStoryboardAsync(WorkspaceA, Guid.NewGuid(), new UpsertVideoStoryboardCommand(0, "Title", "Desc"), CancellationToken.None);
        Assert.False(conflict.IsSuccess);
        Assert.Equal(VideoFailureCodes.Conflict, conflict.ErrorCode);

        var theme = await repo.ResolveBrandByHostAsync("acme.geek-video.geekatyourspot.com", CancellationToken.None);
        Assert.True(theme.IsSuccess);
        Assert.Equal(WorkspaceA, theme.Value!.WorkspaceId);

        var nextJob = await repo.ClaimNextRenderJobAsync(new ClaimNextRenderJobCommand("mac-1"), CancellationToken.None);
        Assert.True(nextJob.IsSuccess);
        Assert.Null(nextJob.Value);

        // Bare 404 without VideoRefusal body -> StoreUnavailable (missing route, not missing row)
        var missingRoute = await repo.GetBrandAsync(WorkspaceA, CancellationToken.None);
        Assert.False(missingRoute.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, missingRoute.ErrorCode);

        Assert.Equal(WorkspaceA.ToString(), handler.Calls[0].VideoWorkspaceHeader);
        Assert.Equal("/repo/video/projects?status=draft", handler.Calls[0].PathAndQuery);
        Assert.Equal(WorkspaceA.ToString(), handler.Calls[1].VideoWorkspaceHeader);
        Assert.Null(handler.Calls[2].VideoWorkspaceHeader);
        Assert.Equal("/repo/video/public/brand-by-host?host=acme.geek-video.geekatyourspot.com", handler.Calls[2].PathAndQuery);
        Assert.Null(handler.Calls[3].VideoWorkspaceHeader);
        Assert.Equal("/repo/video/worker/claim-next", handler.Calls[3].PathAndQuery);
    }

    [Fact]
    public async Task Brand_and_projects_controllers_enforce_rbac_and_scope_to_authenticated_workspace()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brandStore = new StubBrandBrainStore();

        var ownerBrandCtrl = new VideoBrandController(repo, workspaces, workspaces)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(OwnerUser) } },
        };
        var editorBrandCtrl = new VideoBrandController(repo, workspaces, workspaces)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(EditorUser) } },
        };
        var guestProjectsCtrl = new VideoProjectsController(repo, workspaces, brandStore, workspaces)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(ClientGuestUser) } },
        };
        var ownerProjectsCtrl = new VideoProjectsController(repo, workspaces, brandStore, workspaces)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(OwnerUser) } },
        };

        // Owner updates brand (200); Editor cannot update brand (403) but can read it (200).
        Assert.IsType<OkObjectResult>(await ownerBrandCtrl.UpsertBrand(new UpsertTenantBrandCommand("alpha", "Alpha Video"), CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await editorBrandCtrl.UpsertBrand(new UpsertTenantBrandCommand("alpha", "Hack"), CancellationToken.None)).StatusCode);
        Assert.IsType<OkObjectResult>(await editorBrandCtrl.GetBrand(CancellationToken.None));

        // ClientGuest cannot list projects (403).
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await guestProjectsCtrl.ListProjects(null, CancellationToken.None)).StatusCode);

        // Owner creates project -> CreatedByUserId comes from JWT sub, ignoring spoofed value in body.
        var created = Assert.IsType<CreatedResult>(await ownerProjectsCtrl.CreateProject(
            new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Zapier", CreatedByUserId: Guid.NewGuid()),
            CancellationToken.None));
        var dto = Assert.IsType<VideoProjectDto>(created.Value);
        Assert.Equal(WorkspaceA, dto.WorkspaceId);
        Assert.Equal(OwnerUser, dto.CreatedByUserId);

        // Owner updates project with matching version, then deletes it.
        var patched = Assert.IsType<OkObjectResult>(await ownerProjectsCtrl.UpdateProject(
            dto.Id,
            new UpdateVideoProjectCommand(ExpectedVersion: 1, SourceTitle: "Zapier v2"),
            CancellationToken.None));
        Assert.Equal(2, Assert.IsType<VideoProjectDto>(patched.Value).Version);

        Assert.IsType<OkObjectResult>(await ownerProjectsCtrl.DeleteProject(dto.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(await ownerProjectsCtrl.GetProject(dto.Id, CancellationToken.None)).StatusCode);
    }

    // ----- Task 4: Grounded /tools/ Storyboard Generator & Demo Rate Limit -----

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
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

    private sealed class FakeOwnProjects : IGccOwnProjectRepository
    {
        public Dictionary<Guid, GccProjectDto> Projects { get; } = new();

        public Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GccOwnProjectDto>>(Projects.Values
                .Select(p => new GccOwnProjectDto(p.Id, p.Name, p.Topic, p.Status, p.StartDate, p.CreatedAtUtc))
                .ToList());

        public Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default) =>
            Task.FromResult(Projects.TryGetValue(projectId, out var p) ? p : null);
    }

    private sealed class FakeCrawlPages : IGccCrawlPageReader
    {
        public Dictionary<Guid, List<GeekCrawlerPageDto>> PagesByRun { get; } = new();
        public List<(Guid RunId, IReadOnlyList<string> Seeds)> SeedQueries { get; } = [];
        public List<(Guid RunId, int Limit, int Offset)> BlockScans { get; } = [];

        public Task<IReadOnlyList<GeekCrawlerPageDto>> ListPagesBySeedsAsync(Guid runId, IReadOnlyList<string> seedUrls, CancellationToken ct = default)
        {
            SeedQueries.Add((runId, seedUrls));
            if (!PagesByRun.TryGetValue(runId, out var list))
                return Task.FromResult<IReadOnlyList<GeekCrawlerPageDto>>([]);
            var wanted = seedUrls.ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Task.FromResult<IReadOnlyList<GeekCrawlerPageDto>>(
                list.Where(p => wanted.Contains(p.Url) || (!string.IsNullOrWhiteSpace(p.FinalUrl) && wanted.Contains(p.FinalUrl))).ToList());
        }

        public Task<IReadOnlyList<GeekCrawlerPageDto>> ListPageBlocksAsync(Guid runId, int limit = 100, int offset = 0, CancellationToken ct = default)
        {
            BlockScans.Add((runId, limit, offset));
            if (!PagesByRun.TryGetValue(runId, out var list))
                return Task.FromResult<IReadOnlyList<GeekCrawlerPageDto>>([]);
            return Task.FromResult<IReadOnlyList<GeekCrawlerPageDto>>(list.Skip(offset).Take(limit).ToList());
        }
    }

    private sealed class FakeCrawlRuns : IGeekCrawlerRunReader
    {
        public List<GeekCrawlerRunDto> Runs { get; } = [];

        public Task<IReadOnlyList<GeekCrawlerRunDto>> ListRunsForUserAsync(
            string ownerUserId,
            string? crawlType = null,
            int limit = 50,
            CancellationToken ct = default)
        {
            var matched = Runs
                .Where(r => string.Equals(r.OwnerUserId, ownerUserId, StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(crawlType) || string.Equals(r.CrawlType, crawlType, StringComparison.Ordinal)))
                .Take(limit)
                .ToList();
            return Task.FromResult<IReadOnlyList<GeekCrawlerRunDto>>(matched);
        }
    }

    private sealed class FakeSiteCrawls(Guid runId) : ISiteCrawls
    {
        public Task<SiteCrawl> NewestAsync(Guid projectRunId, Guid viewerUserId, CancellationToken ct) =>
            Task.FromResult(new SiteCrawl(runId, DateTimeOffset.UtcNow));
    }

    private sealed class FakeRagClient : IGeekCrawlerRagClient
    {
        public bool IsEnabled { get; set; } = true;
        public Dictionary<(string RunId, string PageId), GeekCrawlerRagPageText> PageTexts { get; } = new();
        public List<GeekCrawlerRagHostIndex> HostIndices { get; } = [];
        public Func<GeekCrawlerRagQuery, GeekCrawlerRagQueryResult?>? QueryHandler { get; set; }

        public Task<GeekCrawlerRagIndexStatus?> EnqueueIndexAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagIndexStatus?>(null);
        public Task<GeekCrawlerRagIndexStatus?> GetIndexStatusAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<GeekCrawlerRagIndexStatus?>(null);
        public Task<IReadOnlyList<GeekCrawlerRagHostIndex>> HostsIndexedAsync(IReadOnlyList<string> urls, string crawlType, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GeekCrawlerRagHostIndex>>(HostIndices.Where(h => string.Equals(h.CrawlType, crawlType, StringComparison.OrdinalIgnoreCase)).ToList());

        public Task<GeekCrawlerRagQueryResult?> QueryAsync(
            string need, Guid runId, string? crawlType = null, string? host = null, int topK = 8,
            bool? preferParent = null, bool? preferChild = null, IReadOnlyList<string>? entityNames = null,
            string? retrievalMode = null, IReadOnlyDictionary<string, string>? anchorToolLookup = null, CancellationToken ct = default) =>
            QueryAsync(new GeekCrawlerRagQuery(need, runId, crawlType, host, topK, null, anchorToolLookup), ct);

        public Task<GeekCrawlerRagQueryResult?> QueryAsync(GeekCrawlerRagQuery query, CancellationToken ct = default)
        {
            if (!IsEnabled) return Task.FromResult<GeekCrawlerRagQueryResult?>(null);
            if (QueryHandler is not null) return Task.FromResult(QueryHandler(query));
            return Task.FromResult<GeekCrawlerRagQueryResult?>(new GeekCrawlerRagQueryResult { RunId = query.RunId, Pages = [] });
        }

        public Task<GeekCrawlerRagTemplateIndexResult?> IndexTemplatesAsync(IReadOnlyList<GeekCrawlerRagTemplateDto> templates, CancellationToken ct = default) =>
            Task.FromResult<GeekCrawlerRagTemplateIndexResult?>(null);

        public Task<GeekCrawlerRagTemplateQueryResult?> QueryTemplatesAsync(string need, int topK = 5, string? channel = null, IReadOnlyList<string>? entityTags = null, CancellationToken ct = default) =>
            Task.FromResult<GeekCrawlerRagTemplateQueryResult?>(null);

        public Task<GeekCrawlerRagPageText?> GetPageTextAsync(string pageId, CancellationToken ct = default, string? runId = null)
        {
            if (!IsEnabled) return Task.FromResult<GeekCrawlerRagPageText?>(null);
            if (!string.IsNullOrWhiteSpace(runId) && PageTexts.TryGetValue((runId, pageId), out var hit))
                return Task.FromResult<GeekCrawlerRagPageText?>(hit);
            var any = PageTexts.Values.FirstOrDefault(p => string.Equals(p.PageId, pageId, StringComparison.OrdinalIgnoreCase));
            return Task.FromResult(any);
        }
    }

    private sealed class FakeLlmProvider(Func<ChatCompletionRequest, string> reply) : IContentGenerationProvider, IContentProviderFactory
    {
        public List<ChatCompletionRequest> Requests { get; } = [];
        public LlmProviderType ProviderType => LlmProviderType.OpenAi;
        public string ModelFor(ChatCompletionRequest request) => "gpt-4.1";
        public IContentGenerationProvider Get(LlmProviderType providerType) => this;
        public IContentGenerationProvider GetDefault() => this;

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ChatCompletionResult(reply(request), "gpt-4.1", 120, 340));
        }
    }

    private static readonly string[] DefaultStoryboardTags = ["zapier", "workflow automation", "small business tools"];
    private static readonly string[] IntroCalloutPoints = ["Automated Lead Routing"];
    private static readonly string[] BottleneckCalloutPoints = ["Instant CRM Sync"];
    private static readonly string[] FeatureCalloutPoints = ["Webhook triggers", "CRM contact updates", "Slack alerts"];
    private static readonly string[] ComparisonCalloutPoints = ["Hours saved weekly", "Zero missed follow ups"];
    private static readonly string[] OutroCalloutPoints = ["geekatyourspot.com"];

    private static string ValidGeneratedStoryboardJson(bool includeGuardrailViolations = false) =>
        JsonSerializer.Serialize(new
        {
            title = includeGuardrailViolations ? "Zapier \u2014 Automation for SMBs with guaranteed wins" : "Zapier Automation Guide for Small Businesses",
            description = includeGuardrailViolations
                ? "Connect W\u20112 and 1099\u2011NEC apps in 5\u201310 minutes for every SMB without writing glue code."
                : "Learn how Zapier connects your forms, CRM, and billing apps in minutes for small businesses.",
            tags = DefaultStoryboardTags,
            scenes = new object[]
            {
                new
                {
                    chapterTitle = "Welcome",
                    narrationText = "Manual copy and paste slows down every growing team.",
                    visualPreset = VideoVisualPresets.LogoIntro,
                    titleOverlay = "Zapier Integration Overview",
                    assetSlot = "logo_light",
                    calloutPoints = IntroCalloutPoints,
                    shortCandidate = false,
                    shortHookHint = "",
                },
                new
                {
                    chapterTitle = "The Bottleneck",
                    narrationText = includeGuardrailViolations
                        ? "Most SMBs lose hours moving leads between spreadsheets."
                        : "Small businesses lose hours copying leads from web forms into their CRM.",
                    visualPreset = VideoVisualPresets.MascotExplainer,
                    titleOverlay = "Stop Manual Copy and Paste",
                    assetSlot = "mascot_front",
                    calloutPoints = BottleneckCalloutPoints,
                    shortCandidate = true,
                    shortHookHint = "Stop copying web leads by hand.",
                },
                new
                {
                    chapterTitle = "Key Features",
                    narrationText = "Zapier watches new form submissions and updates customer records automatically.",
                    visualPreset = VideoVisualPresets.FeatureCallout,
                    titleOverlay = "Trigger Action Workflows",
                    assetSlot = "mascot_left",
                    calloutPoints = FeatureCalloutPoints,
                    shortCandidate = true,
                    shortHookHint = "Three steps to automate lead intake.",
                },
                new
                {
                    chapterTitle = "Before and After",
                    narrationText = "Instead of waiting until the end of the day, sales teams respond in seconds.",
                    visualPreset = VideoVisualPresets.ComparisonCard,
                    titleOverlay = "Manual Entry vs Automated Sync",
                    assetSlot = "mascot_right",
                    calloutPoints = ComparisonCalloutPoints,
                    shortCandidate = false,
                    shortHookHint = "",
                },
                new
                {
                    chapterTitle = "Next Step",
                    narrationText = "Visit our website to book your free AI assessment and map your workflows.",
                    visualPreset = VideoVisualPresets.CtaOutro,
                    titleOverlay = "Get Your Free AI Assessment",
                    assetSlot = "outro_card",
                    calloutPoints = OutroCalloutPoints,
                    shortCandidate = false,
                    shortHookHint = "",
                },
            },
        });

    [Fact]
    public async Task Generate_storyboard_produces_grounded_scenes_brand_slots_canvas_voice_metadata_and_short_candidates()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brandStore = new StubBrandBrainStore();
        var ownProjects = new FakeOwnProjects();
        var crawlPages = new FakeCrawlPages();
        var rag = new FakeRagClient();
        var hubContext = new RecordingHubContext();
        var liveEvents = new VideoLiveEvents(hubContext);
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
        var llm = new FakeLlmProvider(_ => ValidGeneratedStoryboardJson());

        var ragProjectId = Guid.NewGuid();
        var siteRunId = Guid.NewGuid();
        var partnerRunId = Guid.NewGuid();
        var pageId = Guid.NewGuid();
        const string toolUrl = "https://geekatyourspot.com/tools/marketing/zapier";

        await repo.UpsertBrandAsync(WorkspaceA, new UpsertTenantBrandCommand(
            Slug: "geekatyourspot",
            AppName: "Geek @ Your Spot",
            ThemeTokens: new ThemeTokensDto(CanvasColor: VideoBrandRules.DefaultCanvasColor, AccentColor: VideoBrandRules.DefaultAccentColor),
            DefaultVoiceId: VideoBrandRules.DefaultVoiceId,
            DefaultFps: 24,
            BrandAssets: new Dictionary<string, string>
            {
                ["logo_light"] = "library/logo-light.png",
                ["mascot_front"] = "library/mascot-front.png",
                ["mascot_left"] = "library/mascot-left.png",
                ["mascot_right"] = "library/mascot-right.png",
                ["outro_card"] = "library/outro-card.png",
            }));

        ownProjects.Projects[ragProjectId] = new GccProjectDto(
            ragProjectId, Guid.NewGuid(), "Zapier Workflow Project", null, null, "active",
            "https://geekatyourspot.com", siteRunId, "marketing",
            ["https://zapier.com"], [], new DateOnly(2026, 12, 1), null, null, null, null, null,
            DateTime.UtcNow, DateTime.UtcNow,
            BriefJson: """{"targetAudience":"South Florida small businesses","problem":"Manual lead routing"}""");

        rag.HostIndices.Add(new GeekCrawlerRagHostIndex("https://zapier.com", "zapier.com", true, partnerRunId.ToString("D"), CrawlTypes.Partner));
        rag.QueryHandler = q => new GeekCrawlerRagQueryResult
        {
            RunId = q.RunId,
            Pages = [new GccQuoteablePage("https://zapier.com/features", "Zapier Features", [], ["Zapier connects 7,000+ apps with multi-step automated workflows."])],
        };

        crawlPages.PagesByRun[siteRunId] =
        [
            new GeekCrawlerPageDto(pageId, siteRunId, "https://geekatyourspot.com", toolUrl, toolUrl, 200, true, null, null, DateTimeOffset.UtcNow, "Zapier Tool Guide"),
        ];
        rag.PageTexts[(siteRunId.ToString("D"), pageId.ToString("D"))] = new GeekCrawlerRagPageText
        {
            PageId = pageId.ToString("D"),
            RunId = siteRunId.ToString("D"),
            Url = toolUrl,
            Title = "Zapier Tool Guide",
            Text = "Zapier connects web forms, CRMs, and accounting tools so small businesses eliminate manual copy-paste work.",
        };

        var projectRes = await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage, "Zapier Tool Guide", VideoContentAngles.ToolOverview,
            RagProjectId: ragProjectId, SourcePageId: pageId.ToString("D"), SourceUrl: toolUrl));
        var project = projectRes.Value!;

        var generator = new VideoStoryboardGenerator(
            repo,
            new VideoGuardrailValidator(brandStore),
            brandStore,
            ownProjects,
            rag,
            crawlPages,
            new FakeSiteCrawls(siteRunId),
            new GccSchemaConstrainedGenerator(),
            llm,
            workspaces,
            new RepurposingRagAccess(() => Principal(OwnerUser, role: RepurposingRagAccess.OperatorRole)),
            liveEvents,
            new VideoDemoRateLimiter(clock),
            clock: clock);

        var controller = new VideoProjectsController(repo, workspaces, brandStore, workspaces, liveEvents, generator)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal(OwnerUser, role: RepurposingRagAccess.OperatorRole) },
            },
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.GenerateStoryboard(project.Id, CancellationToken.None));
        var storyboard = Assert.IsType<VideoStoryboardDto>(ok.Value);

        // Prompt actually carried grounded page text and strict JSON schema.
        var sentReq = Assert.Single(llm.Requests);
        Assert.False(string.IsNullOrWhiteSpace(sentReq.JsonSchema));
        Assert.False(string.IsNullOrWhiteSpace(sentReq.JsonSchemaName));
        var promptBody = string.Join('\n', sentReq.Messages.Select(m => m.Content));
        Assert.Contains("eliminate manual copy-paste work", promptBody, StringComparison.Ordinal);

        // Canvas, voice, metadata, presets, brand asset slots, and Short candidate group.
        Assert.Equal("#0b162a", storyboard.CanvasColor);
        Assert.Equal("am_mark", storyboard.VoiceId);
        Assert.Equal(VideoAspectRatios.Landscape16x9, storyboard.AspectRatio);
        Assert.Equal(24, storyboard.Fps);
        Assert.False(string.IsNullOrWhiteSpace(storyboard.Title));
        Assert.False(string.IsNullOrWhiteSpace(storyboard.Description));
        Assert.NotEmpty(storyboard.Tags);
        Assert.True(storyboard.GuardrailReport.Passed);

        Assert.Equal(5, storyboard.Scenes.Count);
        Assert.All(storyboard.Scenes, s => Assert.True(VideoVisualPresets.IsKnown(s.VisualPreset)));

        var allSlots = storyboard.Scenes
            .SelectMany(s => s.Layers ?? [])
            .Select(l => l.AssetSlot)
            .Where(slot => !string.IsNullOrWhiteSpace(slot))
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("logo_light", allSlots);
        Assert.Contains("mascot_front", allSlots);
        Assert.Contains("mascot_left", allSlots);
        Assert.Contains("mascot_right", allSlots);
        Assert.Contains("outro_card", allSlots);

        Assert.Contains(storyboard.Scenes, s => s.ShortCandidate && !string.IsNullOrWhiteSpace(s.ShortHookHint));

        // Structured JSON only (no Markdown/HTML markup).
        foreach (var scene in storyboard.Scenes)
        {
            Assert.DoesNotContain("```", scene.NarrationText, StringComparison.Ordinal);
            Assert.DoesNotContain("<div>", scene.NarrationText, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("**", scene.NarrationText, StringComparison.Ordinal);
        }

        // Storyboard persisted and live event emitted.
        Assert.Equal(storyboard.Id, repo.Storyboards[project.Id].Id);
        Assert.Equal(VideoProjectStatuses.StoryboardReady, repo.Projects[project.Id].Status);
        Assert.Contains(hubContext.Sent, s => s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA) && s.Method == "StoryboardUpdated");
    }

    [Fact]
    public async Task Generate_storyboard_fails_closed_when_source_page_or_rag_corpus_cannot_be_loaded()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brandStore = new StubBrandBrainStore();
        var ownProjects = new FakeOwnProjects();
        var crawlPages = new FakeCrawlPages();
        var rag = new FakeRagClient();
        var llm = new FakeLlmProvider(_ => ValidGeneratedStoryboardJson());

        var ragProjectId = Guid.NewGuid();
        var siteRunId = Guid.NewGuid();

        // 1. Missing RAG project -> fails closed without calling LLM or saving a storyboard.
        var pMissingRag = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage, "Missing Rag", RagProjectId: Guid.NewGuid(),
            SourceUrl: "https://geekatyourspot.com/tools/marketing/zapier"))).Value!;

        var generator = new VideoStoryboardGenerator(
            repo, new VideoGuardrailValidator(brandStore), brandStore, ownProjects, rag, crawlPages,
            new FakeSiteCrawls(siteRunId), new GccSchemaConstrainedGenerator(), llm, workspaces);

        var r1 = await generator.GenerateAsync(WorkspaceA, pMissingRag.Id, isDemo: false, CancellationToken.None);
        Assert.False(r1.IsSuccess);
        Assert.Empty(llm.Requests);
        Assert.False(repo.Storyboards.ContainsKey(pMissingRag.Id));

        // 2. Project exists with siteRunId, but crawled /tools/ page is missing / empty -> fails closed.
        ownProjects.Projects[ragProjectId] = new GccProjectDto(
            ragProjectId, Guid.NewGuid(), "Zapier", null, null, "active",
            "https://geekatyourspot.com", siteRunId, null, [], [], new DateOnly(2026, 12, 1),
            null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow);

        var pMissingPage = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage, "Missing Tool Page", RagProjectId: ragProjectId,
            SourceUrl: "https://geekatyourspot.com/tools/marketing/nonexistent"))).Value!;

        var r2 = await generator.GenerateAsync(WorkspaceA, pMissingPage.Id, isDemo: false, CancellationToken.None);
        Assert.False(r2.IsSuccess);
        Assert.Empty(llm.Requests);
        Assert.False(repo.Storyboards.ContainsKey(pMissingPage.Id));

        // 3. RAG disabled -> fails closed even for rag_project.
        rag.IsEnabled = false;
        var pRagOnly = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.RagProject, "Rag Offline", RagProjectId: ragProjectId))).Value!;

        var r3 = await generator.GenerateAsync(WorkspaceA, pRagOnly.Id, isDemo: false, CancellationToken.None);
        Assert.False(r3.IsSuccess);
        Assert.Empty(llm.Requests);
        Assert.False(repo.Storyboards.ContainsKey(pRagOnly.Id));
    }

    [Fact]
    public async Task Generate_storyboard_runs_guardrail_validator_and_enforces_demo_daily_rate_cap_and_rbac()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brandStore = new StubBrandBrainStore();
        brandStore.Rules.Add(
            new BrandPolicyRule(
                Guid.NewGuid(),
                WorkspaceDemo,
                Guid.NewGuid(),
                BrandPolicyRuleTypes.BannedPhrase,
                null,
                "guaranteed",
                "Avoid absolute guarantees in marketing claims.",
                BrandPolicySeverities.Blocker,
                true,
                DateTimeOffset.UtcNow,
                DateTimeOffset.UtcNow));
        var ownProjects = new FakeOwnProjects();
        var crawlPages = new FakeCrawlPages();
        var rag = new FakeRagClient();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero));
        var rateLimiter = new VideoDemoRateLimiter(clock, dailyLimit: 2);
        var llm = new FakeLlmProvider(_ => ValidGeneratedStoryboardJson(includeGuardrailViolations: true));

        var ragProjectId = Guid.NewGuid();
        var siteRunId = Guid.NewGuid();
        var pageId = Guid.NewGuid();
        const string toolUrl = "https://geekatyourspot.com/tools/marketing/zapier";

        ownProjects.Projects[ragProjectId] = new GccProjectDto(
            ragProjectId, Guid.NewGuid(), "Zapier Demo", null, null, "active",
            "https://geekatyourspot.com", siteRunId, null, [], [], new DateOnly(2026, 12, 1),
            null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow);
        crawlPages.PagesByRun[siteRunId] =
        [
            new GeekCrawlerPageDto(pageId, siteRunId, "https://geekatyourspot.com", toolUrl, toolUrl, 200, true, null, null, DateTimeOffset.UtcNow, "Zapier"),
        ];
        rag.PageTexts[(siteRunId.ToString("D"), pageId.ToString("D"))] = new GeekCrawlerRagPageText
        {
            PageId = pageId.ToString("D"),
            RunId = siteRunId.ToString("D"),
            Url = toolUrl,
            Title = "Zapier",
            Text = "Zapier automates CRM lead capture for small businesses.",
        };

        var demoProject = (await repo.CreateProjectAsync(WorkspaceDemo, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage, "Zapier Demo", RagProjectId: ragProjectId,
            SourcePageId: pageId.ToString("D"), SourceUrl: toolUrl))).Value!;

        var generator = new VideoStoryboardGenerator(
            repo, new VideoGuardrailValidator(brandStore), brandStore, ownProjects, rag, crawlPages,
            new FakeSiteCrawls(siteRunId), new GccSchemaConstrainedGenerator(), llm, workspaces,
            rateLimiter: rateLimiter, clock: clock);

        // RBAC checked before validation: ClientGuest gets 403 even with Guid.Empty project id.
        var guestController = new VideoProjectsController(repo, workspaces, brandStore, workspaces, storyboardGenerator: generator)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(ClientGuestUser) } },
        };
        var guestRes = Assert.IsType<ObjectResult>(await guestController.GenerateStoryboard(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestRes.StatusCode);

        var demoController = new VideoProjectsController(repo, workspaces, brandStore, workspaces, storyboardGenerator: generator)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = Principal(DemoUser, email: DemoSignIn.Email) },
            },
        };

        // Call 1 succeeds: LLM-emitted dashes and SMB abbreviations are sanitized cleanly before persistence,
        // while workspace BrandPolicyRule blockers (like "guaranteed") are still caught by VideoGuardrailValidator.
        var first = Assert.IsType<OkObjectResult>(await demoController.GenerateStoryboard(demoProject.Id, CancellationToken.None));
        var board1 = Assert.IsType<VideoStoryboardDto>(first.Value);
        Assert.Equal(1, board1.Version);
        Assert.Equal("Zapier, Automation for small businesses with guaranteed wins", board1.Title);
        Assert.Equal("Connect W-2 and 1099-NEC apps in 5 to 10 minutes for every small business without writing glue code.", board1.Description);
        Assert.Equal("Most small businesses lose hours moving leads between spreadsheets.", board1.Scenes[1].NarrationText);
        Assert.DoesNotContain(board1.GuardrailReport.Issues, i => i.Code == CopyViolationCodes.DashCharacter || i.Code == CopyViolationCodes.HyphenAsDash);
        Assert.DoesNotContain(board1.GuardrailReport.Issues, i => i.Code == CopyViolationCodes.BannedRegex);
        Assert.False(board1.GuardrailReport.Passed);
        Assert.Contains(board1.GuardrailReport.Issues, i => i.Field == "title" && i.Code == CopyViolationCodes.BannedPhrase);

        // Call 2 succeeds cleanly using expectedVersion = 1 (version increments to 2).
        var second = Assert.IsType<OkObjectResult>(await demoController.GenerateStoryboard(demoProject.Id, CancellationToken.None));
        var board2 = Assert.IsType<VideoStoryboardDto>(second.Value);
        Assert.Equal(2, board2.Version);

        // Call 3 exceeds daily demo rate cap -> 429 TooManyRequests with code = rate_limited, no LLM call.
        var callsBeforeCap = llm.Requests.Count;
        var capped = Assert.IsType<ObjectResult>(await demoController.GenerateStoryboard(demoProject.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status429TooManyRequests, capped.StatusCode);
        var cappedBody = JsonSerializer.SerializeToElement(capped.Value);
        Assert.Equal(VideoFailureCodes.RateLimited, cappedBody.GetProperty("code").GetString());
        Assert.Equal(callsBeforeCap, llm.Requests.Count);
        Assert.Equal(2, repo.Storyboards[demoProject.Id].Version);

        // Advancing clock past UTC midnight resets demo daily cap.
        clock.Now = clock.Now.AddDays(1);
        var afterReset = Assert.IsType<OkObjectResult>(await demoController.GenerateStoryboard(demoProject.Id, CancellationToken.None));
        Assert.Equal(3, Assert.IsType<VideoStoryboardDto>(afterReset.Value).Version);
    }

    [Fact]
    public async Task Generate_storyboard_supports_rag_project_crawl_blocks_fallback_markup_rejection_and_di()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brandStore = new StubBrandBrainStore();
        var ownProjects = new FakeOwnProjects();
        var crawlPages = new FakeCrawlPages();
        var rag = new FakeRagClient();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 12, 16, 0, 0, TimeSpan.Zero));
        var ragProjectId = Guid.NewGuid();
        var siteRunId = Guid.NewGuid();
        var pageId = Guid.NewGuid();
        const string toolUrl = "https://geekatyourspot.com/tools/operations/make";

        ownProjects.Projects[ragProjectId] = new GccProjectDto(
            ragProjectId, Guid.NewGuid(), "Make Integration", null, null, "active",
            "https://geekatyourspot.com", siteRunId, "operations", [], [],
            new DateOnly(2026, 12, 1), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow,
            BriefJson: """{"goal":"Automate invoice routing"}""");

        // 1. Crawl blocks fallback when rag.GetPageTextAsync returns null.
        object[] rawBlocks =
        [
            new { kind = "heading", level = 2, text = "Visual Workflow Builder" },
            new { kind = "paragraph", text = "Make connects payment notifications directly into your accounting ledger." },
            new { kind = "listItem", ordered = false, text = "Visual scenario canvas" },
        ];
        var blocks = JsonSerializer.SerializeToElement(rawBlocks);
        crawlPages.PagesByRun[siteRunId] =
        [
            new GeekCrawlerPageDto(
                pageId,
                siteRunId,
                "https://geekatyourspot.com",
                toolUrl,
                toolUrl,
                200,
                true,
                null,
                null,
                DateTimeOffset.UtcNow,
                Title: "Make Guide",
                Blocks: blocks),
        ];

        var siteProject = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage, "Make Guide", RagProjectId: ragProjectId, SourceUrl: toolUrl))).Value!;

        var llm = new FakeLlmProvider(_ => ValidGeneratedStoryboardJson());
        var generator = new VideoStoryboardGenerator(
            repo, new VideoGuardrailValidator(brandStore), brandStore, ownProjects, rag, crawlPages,
            new FakeSiteCrawls(siteRunId), new GccSchemaConstrainedGenerator(), llm, workspaces, clock: clock);

        var siteRes = await generator.GenerateAsync(WorkspaceA, siteProject.Id, isDemo: false, CancellationToken.None);
        Assert.True(siteRes.IsSuccess);
        Assert.Contains("Visual Workflow Builder", llm.Requests[0].Messages[^1].Content, StringComparison.Ordinal);
        Assert.Contains("accounting ledger", llm.Requests[0].Messages[^1].Content, StringComparison.Ordinal);

        // 2. rag_project without specific page grounds via ProjectCorpora + rag.QueryAsync.
        rag.QueryHandler = q => new GeekCrawlerRagQueryResult
        {
            RunId = q.RunId,
            Pages = [new GccQuoteablePage("https://geekatyourspot.com/tools/operations/make", "Make Tool", [], ["Visual scenario routing reduces billing delays for small businesses."])],
        };
        var ragProject = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.RagProject, "Make RAG Overview", RagProjectId: ragProjectId))).Value!;

        var ragRes = await generator.GenerateAsync(WorkspaceA, ragProject.Id, isDemo: false, CancellationToken.None);
        Assert.True(ragRes.IsSuccess);
        Assert.Contains("reduces billing delays", llm.Requests[1].Messages[^1].Content, StringComparison.Ordinal);

        // 3. Reject Markdown or HTML markup returned by LLM without saving anything.
        object[] badMarkupScenes =
        [
            new
            {
                chapterTitle = "Intro",
                narrationText = "<p>HTML narration</p>",
                visualPreset = VideoVisualPresets.LogoIntro,
                titleOverlay = "Intro",
                assetSlot = "logo_light",
                calloutPoints = IntroCalloutPoints,
                shortCandidate = true,
                shortHookHint = "Hook",
            },
        ];
        var badMarkupJson = JsonSerializer.Serialize(new
        {
            title = "# Markdown Title",
            description = "**Bold Markdown** description.",
            tags = DefaultStoryboardTags,
            scenes = badMarkupScenes,
        });
        var rejectingGenerator = new VideoStoryboardGenerator(
            repo, new VideoGuardrailValidator(brandStore), brandStore, ownProjects, rag, crawlPages,
            new FakeSiteCrawls(siteRunId), new GccSchemaConstrainedGenerator(),
            new FakeLlmProvider(_ => badMarkupJson), workspaces, clock: clock);

        var rejectedProject = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.RagProject, "Reject Markup", RagProjectId: ragProjectId))).Value!;
        var rejected = await rejectingGenerator.GenerateAsync(WorkspaceA, rejectedProject.Id, isDemo: false, CancellationToken.None);
        Assert.False(rejected.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, rejected.ErrorCode);
        Assert.False(repo.Storyboards.ContainsKey(rejectedProject.Id));

        // 4. AddVideoServices resolves VideoStoryboardGenerator & VideoDemoRateLimiter cleanly via DI.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("http://geek-repository.test/"));
        services.AddVideoServices();
        await using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoStoryboardGenerator>());
        Assert.Same(sp.GetRequiredService<VideoDemoRateLimiter>(), scope.ServiceProvider.GetRequiredService<VideoDemoRateLimiter>());
    }

    [Fact]
    public async Task Generate_storyboard_standalone_site_page_filters_runs_by_host_and_uses_expanded_url_seeds()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brandStore = new StubBrandBrainStore();
        var crawlPages = new FakeCrawlPages();
        var crawlRuns = new FakeCrawlRuns();
        var rag = new FakeRagClient();
        var clock = new MutableClock(new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero));
        var llm = new FakeLlmProvider(_ => ValidGeneratedStoryboardJson());

        var otherHostRunId = Guid.NewGuid();
        var incompleteRunId = Guid.NewGuid();
        var matchingHostRunId = Guid.NewGuid();
        var pageId = Guid.NewGuid();
        const string sourceUrl = "https://geekatyourspot.com/tools/marketing/zapier";
        const string crawledUrl = "http://www.geekatyourspot.com/tools/marketing/zapier/";
        var ownerIdString = OwnerUser.ToString("D");

        crawlRuns.Runs.AddRange(
        [
            new GeekCrawlerRunDto(
                otherHostRunId, ownerIdString, CrawlTypes.ProjectSite, GeekCrawlerRunStatuses.Complete,
                """["https://unrelated-client.example"]""", null, null, null,
                DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddMinutes(-55),
                ContentReadyAt: DateTimeOffset.UtcNow.AddMinutes(-50)),
            new GeekCrawlerRunDto(
                incompleteRunId, ownerIdString, CrawlTypes.ProjectSite, GeekCrawlerRunStatuses.Running,
                """["https://geekatyourspot.com"]""", null, null, null,
                DateTimeOffset.UtcNow.AddMinutes(-30), DateTimeOffset.UtcNow.AddMinutes(-30), null,
                ContentReadyAt: null),
            new GeekCrawlerRunDto(
                matchingHostRunId, ownerIdString, CrawlTypes.ProjectSite, GeekCrawlerRunStatuses.Complete,
                """["https://www.geekatyourspot.com"]""", null, null, null,
                DateTimeOffset.UtcNow.AddHours(-3), DateTimeOffset.UtcNow.AddHours(-3), DateTimeOffset.UtcNow.AddHours(-2),
                ContentReadyAt: DateTimeOffset.UtcNow.AddHours(-2)),
        ]);

        // Unrelated host even has a decoy page under its run; host filter must skip that run entirely.
        crawlPages.PagesByRun[otherHostRunId] =
        [
            new GeekCrawlerPageDto(Guid.NewGuid(), otherHostRunId, "https://unrelated-client.example", crawledUrl, crawledUrl, 200, true, null, null, DateTimeOffset.UtcNow, "Decoy"),
        ];
        crawlPages.PagesByRun[matchingHostRunId] =
        [
            new GeekCrawlerPageDto(pageId, matchingHostRunId, "https://www.geekatyourspot.com", crawledUrl, crawledUrl, 200, true, null, null, DateTimeOffset.UtcNow, "Zapier Tool Guide"),
        ];
        rag.PageTexts[(matchingHostRunId.ToString("D"), pageId.ToString("D"))] = new GeekCrawlerRagPageText
        {
            PageId = pageId.ToString("D"),
            RunId = matchingHostRunId.ToString("D"),
            Url = crawledUrl,
            Title = "Zapier Tool Guide",
            Text = "Zapier automates standalone site-page workflows for small businesses without manual handoffs.",
        };

        // Standalone site_page project with RagProjectId == null.
        var project = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage, "Zapier Standalone", SourceUrl: sourceUrl))).Value!;

        var generator = new VideoStoryboardGenerator(
            repo, new VideoGuardrailValidator(brandStore), brandStore, ownProjects: null, rag, crawlPages,
            siteCrawls: null, new GccSchemaConstrainedGenerator(), llm, workspaces,
            crawlRuns: crawlRuns, clock: clock);

        var result = await generator.GenerateAsync(WorkspaceA, project.Id, isDemo: false, CancellationToken.None);
        Assert.True(result.IsSuccess);
        Assert.Single(llm.Requests);
        Assert.Contains("standalone site-page workflows", llm.Requests[0].Messages[^1].Content, StringComparison.Ordinal);

        // Must only query the host-matched run, never unrelated-client.example or incomplete runs.
        var seedCall = Assert.Single(crawlPages.SeedQueries);
        Assert.Equal(matchingHostRunId, seedCall.RunId);
        Assert.Contains(crawledUrl, seedCall.Seeds, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("https://www.geekatyourspot.com/tools/marketing/zapier", seedCall.Seeds, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("http://geekatyourspot.com/tools/marketing/zapier/", seedCall.Seeds, StringComparer.OrdinalIgnoreCase);
        Assert.True(seedCall.Seeds.Count <= 32);

        // Matched via ListPagesBySeedsAsync -> zero ListPageBlocksAsync pagination scans!
        Assert.Empty(crawlPages.BlockScans);
    }

    [Fact]
    public async Task Generate_storyboard_bounds_multi_run_scans_when_host_matched_runs_miss()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brandStore = new StubBrandBrainStore();
        var crawlPages = new FakeCrawlPages();
        var crawlRuns = new FakeCrawlRuns();
        var rag = new FakeRagClient();
        var llm = new FakeLlmProvider(_ => ValidGeneratedStoryboardJson());
        var ownerIdString = OwnerUser.ToString("D");

        // 15 host-matched completed runs, each populated with 250 non-matching pages (would exceed PageBatch = 50 -> 5 calls * 15 runs if unbounded).
        for (var i = 0; i < 15; i++)
        {
            var runId = Guid.NewGuid();
            crawlRuns.Runs.Add(new GeekCrawlerRunDto(
                runId, ownerIdString, CrawlTypes.ProjectSite, GeekCrawlerRunStatuses.Complete,
                """["https://geekatyourspot.com"]""", null, null, null,
                DateTimeOffset.UtcNow.AddDays(-i), DateTimeOffset.UtcNow.AddDays(-i), DateTimeOffset.UtcNow.AddDays(-i).AddMinutes(10),
                ContentReadyAt: DateTimeOffset.UtcNow.AddDays(-i).AddMinutes(12)));

            var nonMatching = new List<GeekCrawlerPageDto>(250);
            for (var p = 0; p < 250; p++)
            {
                var otherUrl = $"https://geekatyourspot.com/blog/post-{i}-{p}";
                nonMatching.Add(new GeekCrawlerPageDto(
                    Guid.NewGuid(), runId, "https://geekatyourspot.com", otherUrl, otherUrl,
                    200, true, null, null, DateTimeOffset.UtcNow, $"Post {p}"));
            }
            crawlPages.PagesByRun[runId] = nonMatching;
        }

        var missingProject = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage, "Missing Standalone Page", SourceUrl: "https://geekatyourspot.com/tools/does-not-exist"))).Value!;

        var generator = new VideoStoryboardGenerator(
            repo, new VideoGuardrailValidator(brandStore), brandStore, ownProjects: null, rag, crawlPages,
            siteCrawls: null, new GccSchemaConstrainedGenerator(), llm, workspaces,
            crawlRuns: crawlRuns);

        var result = await generator.GenerateAsync(WorkspaceA, missingProject.Id, isDemo: false, CancellationToken.None);
        Assert.False(result.IsSuccess);
        Assert.Equal(VideoFailureCodes.NotFound, result.ErrorCode);
        Assert.Empty(llm.Requests);
        Assert.False(repo.Storyboards.ContainsKey(missingProject.Id));

        // Seed queries are bounded across recent host-matched runs, and fallback block scans never sweep across all 15 runs up to 5,000 pages each.
        Assert.InRange(crawlPages.SeedQueries.Count, 1, 12);
        Assert.InRange(crawlPages.BlockScans.Count, 0, 2);
        Assert.Single(crawlPages.BlockScans.Select(b => b.RunId).Distinct());
    }

    private sealed class ProjectsOnlyControllerFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(VideoProjectsController).GetTypeInfo());
        }
    }

    private sealed class StubJwtHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var ticket = new AuthenticationTicket(Principal(OwnerUser), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    [Fact]
    public async Task Patch_storyboard_rejects_null_scenes_or_layers_with_400_invalid_request_and_validator_handles_nulls_safely()
    {
        var repo = new InMemoryVideoRepository();
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var project = (await repo.CreateProjectAsync(WorkspaceA, new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Null Guard Test"))).Value!;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IVideoRepositoryClient>(repo);
        builder.Services.AddSingleton<IWorkspaceStore>(workspaces);
        builder.Services.AddSingleton<IWorkspaceMemberStore>(workspaces);
        builder.Services.AddSingleton<IBrandBrainStore>(brand);
        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddScheme<AuthenticationSchemeOptions, StubJwtHandler>(JwtBearerDefaults.AuthenticationScheme, _ => { });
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
                m.FeatureProviders.Add(new ProjectsOnlyControllerFeatureProvider());
            })
            .AddJsonOptions(o => GeekApiJsonOptions.Configure(o.JsonSerializerOptions))
            .AddControllersAsServices();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapControllers();
        await app.StartAsync();

        var client = app.GetTestClient();

        // 1. {"scenes":[null]} -> 400 invalid_request (NOT 500 NullReferenceException)
        using (var res = await client.PatchAsync(
            $"/api/geek-video/projects/{project.Id:D}/storyboard",
            new StringContent("""{"expectedVersion":0,"title":"Null Scene","description":"Desc","scenes":[null]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(VideoFailureCodes.InvalidRequest, body.GetProperty("code").GetString());
        }

        // 2. {"layers":[null]} -> 400 invalid_request (NOT 500 NullReferenceException)
        using (var res = await client.PatchAsync(
            $"/api/geek-video/projects/{project.Id:D}/storyboard",
            new StringContent("""{"expectedVersion":0,"title":"Null Layer","description":"Desc","scenes":[{"sceneId":"s1","chapterTitle":"Intro","narrationText":"Hello.","visualPreset":"logo_intro","layers":[null]}]}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var body = await res.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(VideoFailureCodes.InvalidRequest, body.GetProperty("code").GetString());
        }

        // 3. VideoProjectsRepoController.UpsertStoryboard also rejects null scenes/layers as 400 invalid_request.
        var dbOpts = new DbContextOptionsBuilder<VideoDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options;
        var tenant = VideoTenant.For(WorkspaceA);
        await using (var db = new VideoDbContext(dbOpts, tenant))
        {
            var repoCtrl = new VideoProjectsRepoController(db, tenant);
            var repoProj = Assert.IsType<VideoProjectDto>(Assert.IsType<CreatedResult>(await repoCtrl.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Repo Null Guard"),
                CancellationToken.None)).Value);

            var badSceneRes = Assert.IsType<BadRequestObjectResult>(await repoCtrl.UpsertStoryboard(
                repoProj.Id,
                new UpsertVideoStoryboardCommand(0, "Title", "Desc", Scenes: [null!]),
                CancellationToken.None));
            Assert.Equal(VideoFailureCodes.InvalidRequest, Assert.IsType<VideoRefusal>(badSceneRes.Value).Code);

            var badLayerRes = Assert.IsType<BadRequestObjectResult>(await repoCtrl.UpsertStoryboard(
                repoProj.Id,
                new UpsertVideoStoryboardCommand(0, "Title", "Desc", Scenes: [new VideoSceneDto("s1", "C", "N", VideoVisualPresets.LogoIntro, [null!])]),
                CancellationToken.None));
            Assert.Equal(VideoFailureCodes.InvalidRequest, Assert.IsType<VideoRefusal>(badLayerRes.Value).Code);
        }

        // 4. VideoGuardrailValidator.ValidateStoryboard handles null scenes/layers defensively without throwing.
        var legacyBoard = new VideoStoryboardDto(
            Guid.NewGuid(), WorkspaceA, project.Id, "Clean Title", "Clean Description.",
            ["zapier"], VideoBrandRules.DefaultVoiceId, VideoBrandRules.DefaultCanvasColor,
            VideoAspectRatios.Landscape16x9, VideoBrandRules.DefaultFps,
            [
                null!,
                new VideoSceneDto("s1", "Intro", "Clean narration.", VideoVisualPresets.LogoIntro, [null!, new VideoSceneLayerDto("text", Text: "Has \u2014 dash")]),
                null!,
            ],
            GuardrailReportDto.Empty, 1, DateTimeOffset.UtcNow);
        var report = VideoGuardrailValidator.ValidateStoryboard(legacyBoard, []);
        Assert.False(report.Passed);
        Assert.Contains(report.Issues, i => i.Field == "scenes[1].layers[1].text");
    }

    [Fact]
    public void ScreenClipIsAKnownPresetThatTheAiStoryboardWriterNeverPicks()
    {
        Assert.True(VideoVisualPresets.IsKnown(VideoVisualPresets.ScreenClip));
        Assert.Contains(VideoVisualPresets.ScreenClip, VideoVisualPresets.All);
        Assert.False(VideoVisualPresets.IsGeneratable(VideoVisualPresets.ScreenClip));
        Assert.DoesNotContain(VideoVisualPresets.ScreenClip, VideoVisualPresets.Generatable);

        var normalize = typeof(VideoStoryboardGenerator).GetMethod(
            "NormalizePreset",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(normalize);
        var middle = (string)normalize!.Invoke(null, ["screen_clip", 1, 5])!;
        Assert.True(VideoVisualPresets.IsGeneratable(middle));
        Assert.Equal(VideoVisualPresets.FeatureCallout, (string)normalize.Invoke(null, ["feature_callout", 2, 5])!);
    }
}
