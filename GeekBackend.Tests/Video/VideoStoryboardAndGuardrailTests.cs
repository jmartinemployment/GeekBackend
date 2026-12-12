using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GeekAPI;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.HttpClients;
using GeekAPI.Middleware;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Video;

[Collection(ApiKeyEnvironmentCollection.Name)]
public sealed class VideoStoryboardAndGuardrailTests
{
    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000001");
    private static readonly Guid EditorUser = Guid.Parse("22222222-0000-0000-0000-000000000002");
    private static readonly Guid ClientGuestUser = Guid.Parse("33333333-0000-0000-0000-000000000003");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    private static readonly Guid BrandProfileA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000b");

    private static ClaimsPrincipal Principal(Guid userId, string scope = "geek-social-v2.manage") =>
        new(new ClaimsIdentity([new Claim("sub", userId.ToString("D")), new Claim("scope", scope)], "Bearer"));

    private sealed class StubWorkspaceStore : IWorkspaceStore, IWorkspaceMemberStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId == OwnerUser
                ? Result<Workspace>.Success(new Workspace(WorkspaceA, OwnerUser, "Alpha", 1, DateTimeOffset.UnixEpoch, false))
                : Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound));

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            var ws = new Workspace(WorkspaceA, OwnerUser, "Alpha", 1, DateTimeOffset.UnixEpoch, false);
            if (userId == OwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(ws, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == EditorUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(ws, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, EditorUser, WorkspaceRoles.Editor, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == ClientGuestUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(ws, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ClientGuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UnixEpoch))));
            return Task.FromResult(Result<WorkspaceMembership>.Failure("No membership.", StoreFailureCodes.NotFound));
        }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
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
}
