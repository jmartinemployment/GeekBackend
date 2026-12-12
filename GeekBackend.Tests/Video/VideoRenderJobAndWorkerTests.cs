using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.Controllers.Video.Hubs;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.HttpClients;
using GeekAPI.Middleware;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Middleware;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using System.Text.Encodings.Web;

namespace GeekBackend.Tests.Video;

[Collection(ApiKeyEnvironmentCollection.Name)]
public sealed class VideoRenderJobAndWorkerTests : IDisposable
{
    private static readonly string[] ManagedEnv =
    [
        "GEEK_API_CALLERS",
        "GEEK_BACKEND_API_KEY",
        "GEEK_API_KEY_GEEK_VIDEO_WORKER",
        "GEEK_API_KEY_GEEK_VIDEO_MCP",
        "GEEK_API_KEY_GEEK_SOCIAL",
        "GEEK_API_KEY_GEEK_SOCIAL_MEDIA",
    ];

    private readonly Dictionary<string, string?> _savedEnv =
        ManagedEnv.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000101");
    private static readonly Guid ClientGuestUser = Guid.Parse("33333333-0000-0000-0000-000000000103");
    private static readonly Guid DemoUser = Guid.Parse("44444444-0000-0000-0000-000000000104");
    private static readonly Guid OtherOwnerUser = Guid.Parse("55555555-0000-0000-0000-000000000105");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000010a");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000010b");
    private static readonly Guid WorkspaceDemo = Guid.Parse("dddddddd-0000-0000-0000-00000000010d");
    private static readonly Guid BrandProfileA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000010e");

    private static readonly ECDsa MediaSigningKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string MediaSigningKeyBase64 = Convert.ToBase64String(MediaSigningKey.ExportPkcs8PrivateKey());
    private static readonly ECDsaSecurityKey MediaPublicKey = new(ECDsa.Create(MediaSigningKey.ExportParameters(false)));

    public VideoRenderJobAndWorkerTests()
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

    private static ClaimsPrincipal UserPrincipal(Guid userId, string scope = VideoAuthConstants.ManageScope, string? email = null)
    {
        var claims = new List<Claim> { new("sub", userId.ToString("D")), new("scope", scope) };
        if (!string.IsNullOrWhiteSpace(email)) claims.Add(new Claim("email", email));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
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
            if (userId == ClientGuestUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ClientGuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == OtherOwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(BetaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceB, OtherOwnerUser, WorkspaceRoles.Owner, OtherOwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == DemoUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(DemoWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceDemo, DemoUser, WorkspaceRoles.Owner, DemoUser, DateTimeOffset.UnixEpoch))));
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

    private sealed class StubBrandBrainStore : IBrandBrainStore
    {
        public BrandProfile? Profile { get; set; } = new(
            BrandProfileA, WorkspaceA, null, BrandProfileKinds.BrandBase,
            "Geek @ Your Spot", "Geek @ Your Spot", "geekatyourspot.com",
            "Get Your Free AI Assessment", "https://geekatyourspot.com",
            JsonDocument.Parse("{}").RootElement, JsonDocument.Parse("{}").RootElement,
            null, null, 1, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch);

        public List<BrandPolicyRule> Rules { get; } = [];

        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Profile is not null && Profile.WorkspaceId == workspaceId
                ? Result<BrandProfile>.Success(Profile)
                : Result<BrandProfile>.Failure("No profile.", StoreFailureCodes.NotFound));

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

    private sealed class InMemoryVideoRepository(TimeProvider clock) : IVideoRepositoryClient
    {
        public Dictionary<Guid, TenantBrandDto> Brands { get; } = new();
        public Dictionary<Guid, VideoProjectDto> Projects { get; } = new();
        public Dictionary<Guid, VideoStoryboardDto> Storyboards { get; } = new();
        public Dictionary<Guid, VideoShortDto> Shorts { get; } = new();
        public Dictionary<Guid, RenderJobDto> Jobs { get; } = new();
        public HashSet<Guid> ScheduledOrPublishedMediaIds { get; } = [];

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

        public Task<Result<IReadOnlyList<VideoProjectDto>>> ListProjectsAsync(Guid workspaceId, string? status = null, CancellationToken ct = default)
        {
            var list = Projects.Values.Where(p => p.WorkspaceId == workspaceId && (status is null || p.Status == status)).ToList();
            return Task.FromResult(Result<IReadOnlyList<VideoProjectDto>>.Success(list));
        }

        public Task<Result<VideoProjectDto>> GetProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Projects.TryGetValue(projectId, out var project) && project.WorkspaceId == workspaceId
                ? Result<VideoProjectDto>.Success(project)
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

        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var p) || p.WorkspaceId != workspaceId)
                return Task.FromResult(Result<bool>.Failure("Not found.", VideoFailureCodes.NotFound));
            Projects.Remove(projectId);
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Storyboards.TryGetValue(projectId, out var board) && board.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(board)
                : Result<VideoStoryboardDto>.Failure("Storyboard not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var p) || p.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Not found.", VideoFailureCodes.NotFound));
            var now = clock.GetUtcNow();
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
                now);
            Storyboards[projectId] = dto;
            if (!string.IsNullOrWhiteSpace(command.ProjectStatus))
                Projects[projectId] = p with { Status = command.ProjectStatus, UpdatedAt = now };
            return Task.FromResult(Result<VideoStoryboardDto>.Success(dto));
        }

        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<VideoShortDto>>.Success(
                Shorts.Values.Where(s => s.WorkspaceId == workspaceId && s.VideoProjectId == projectId).ToList()));

        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) =>
            Task.FromResult(Shorts.TryGetValue(shortId, out var s) && s.WorkspaceId == workspaceId && s.VideoProjectId == projectId
                ? Result<VideoShortDto>.Success(s)
                : Result<VideoShortDto>.Failure("Video Short not found.", VideoFailureCodes.NotFound));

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

        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(command.VideoProjectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<RenderJobDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));

            var now = clock.GetUtcNow();
            var id = command.JobId is { } provided && provided != Guid.Empty ? provided : Guid.NewGuid();
            var spec = command.RenderSpec with
            {
                JobId = id,
                WorkspaceId = workspaceId,
                VideoProjectId = project.Id,
                VideoShortId = command.VideoShortId,
                JobType = command.JobType,
                ScenePadMs = command.RenderSpec.ScenePadMs > 0 ? command.RenderSpec.ScenePadMs : VideoBrandRules.DefaultScenePadMs,
            };
            var job = new RenderJobDto(
                id, workspaceId, project.Id, command.VideoShortId, command.JobType,
                spec, RenderJobStatuses.Queued, 0, null, null,
                command.LocalProjectPath ?? spec.LocalProjectPath, null, null, null, now, now, null);
            Jobs[id] = job;
            if (command.VideoShortId is { } sid && Shorts.TryGetValue(sid, out var s))
                Shorts[sid] = s with { Status = VideoShortStatuses.Queued, UpdatedAt = now };
            else if (command.JobType is RenderJobTypes.LongForm or RenderJobTypes.ReExport)
                Projects[project.Id] = project with { Status = VideoProjectStatuses.Queued, UpdatedAt = now };

            return Task.FromResult(Result<RenderJobDto>.Success(job));
        }

        public Task<Result<IReadOnlyList<RenderJobDto>>> ListRenderJobsAsync(Guid workspaceId, Guid? projectId = null, CancellationToken ct = default)
        {
            var list = Jobs.Values
                .Where(j => j.WorkspaceId == workspaceId && (projectId is null || j.VideoProjectId == projectId))
                .OrderByDescending(j => j.CreatedAt)
                .ThenBy(j => j.Id)
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<RenderJobDto>>.Success(list));
        }

        public Task<Result<RenderJobDto>> GetRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(Jobs.TryGetValue(jobId, out var job) && job.WorkspaceId == workspaceId
                ? Result<RenderJobDto>.Success(job)
                : Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));

        public Task<Result<RenderJobDto>> CancelRenderJobAsync(Guid workspaceId, Guid jobId, CancellationToken ct = default)
        {
            if (!Jobs.TryGetValue(jobId, out var job) || job.WorkspaceId != workspaceId)
                return Task.FromResult(Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));
            if (RenderJobStatuses.IsTerminal(job.Status))
                return Task.FromResult(Result<RenderJobDto>.Failure($"Render job is already {job.Status}.", VideoFailureCodes.Conflict));

            var now = clock.GetUtcNow();
            var cancelled = job with { Status = RenderJobStatuses.Cancelled, LeaseExpiresAt = null, CompletedAt = now, UpdatedAt = now };
            Jobs[jobId] = cancelled;
            return Task.FromResult(Result<RenderJobDto>.Success(cancelled));
        }

        public Task<Result<RenderJobDto?>> ClaimNextRenderJobAsync(ClaimNextRenderJobCommand command, CancellationToken ct = default)
        {
            var now = clock.GetUtcNow();
            var lease = Math.Clamp(command.LeaseSeconds, 15, 3600);
            var candidate = Jobs.Values
                .Where(j => j.Status == RenderJobStatuses.Queued
                    || (RenderJobStatuses.IsActive(j.Status) && (j.LeaseExpiresAt is null || j.LeaseExpiresAt <= now)))
                .OrderBy(j => j.CreatedAt)
                .ThenBy(j => j.Id)
                .FirstOrDefault();
            if (candidate is null)
                return Task.FromResult(Result<RenderJobDto?>.Success(null));

            var claimed = candidate with
            {
                Status = RenderJobStatuses.Claimed,
                WorkerId = command.WorkerId,
                LeaseExpiresAt = now.AddSeconds(lease),
                ErrorMessage = null,
                UpdatedAt = now,
            };
            Jobs[claimed.Id] = claimed;
            if (Projects.TryGetValue(claimed.VideoProjectId, out var p) && claimed.VideoShortId is null)
                Projects[p.Id] = p with { Status = VideoProjectStatuses.Rendering, UpdatedAt = now };
            return Task.FromResult(Result<RenderJobDto?>.Success(claimed));
        }

        public Task<Result<RenderJobDto>> ClaimRenderJobAsync(Guid jobId, ClaimRenderJobCommand command, CancellationToken ct = default)
        {
            if (!Jobs.TryGetValue(jobId, out var candidate))
                return Task.FromResult(Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));

            var now = clock.GetUtcNow();
            var canClaim = candidate.Status == RenderJobStatuses.Queued
                || (RenderJobStatuses.IsActive(candidate.Status)
                    && (candidate.LeaseExpiresAt is null || candidate.LeaseExpiresAt <= now || candidate.WorkerId == command.WorkerId));
            if (!canClaim)
                return Task.FromResult(Result<RenderJobDto>.Failure($"Render job {jobId} cannot be claimed in status '{candidate.Status}'.", VideoFailureCodes.Conflict));

            var lease = Math.Clamp(command.LeaseSeconds, 15, 3600);
            var claimed = candidate with
            {
                Status = RenderJobStatuses.Claimed,
                WorkerId = command.WorkerId,
                LeaseExpiresAt = now.AddSeconds(lease),
                ErrorMessage = null,
                UpdatedAt = now,
            };
            Jobs[jobId] = claimed;
            return Task.FromResult(Result<RenderJobDto>.Success(claimed));
        }

        public Task<Result<RenderJobDto>> GetWorkerRenderJobAsync(Guid jobId, CancellationToken ct = default) =>
            Task.FromResult(Jobs.TryGetValue(jobId, out var job)
                ? Result<RenderJobDto>.Success(job)
                : Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));

        public Task<Result<RenderJobDto>> ExtendRenderJobLeaseAsync(Guid jobId, ExtendRenderJobLeaseCommand command, CancellationToken ct = default)
        {
            if (!Jobs.TryGetValue(jobId, out var job))
                return Task.FromResult(Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));
            if (!string.Equals(job.WorkerId, command.WorkerId, StringComparison.Ordinal) || !RenderJobStatuses.IsActive(job.Status))
                return Task.FromResult(Result<RenderJobDto>.Failure($"Worker '{command.WorkerId}' no longer holds an active lease for job {jobId}.", VideoFailureCodes.LockLost));

            var now = clock.GetUtcNow();
            var extendSeconds = Math.Clamp(command.ExtendSeconds, 15, 3600);
            var updated = job with
            {
                LeaseExpiresAt = now.AddSeconds(extendSeconds),
                Status = command.Status ?? job.Status,
                ProgressPct = command.ProgressPct ?? job.ProgressPct,
                UpdatedAt = now,
            };
            Jobs[jobId] = updated;
            return Task.FromResult(Result<RenderJobDto>.Success(updated));
        }

        public Task<Result<RenderJobDto>> CompleteRenderJobAsync(Guid jobId, CompleteRenderJobCommand command, CancellationToken ct = default)
        {
            if (!Jobs.TryGetValue(jobId, out var job))
                return Task.FromResult(Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));
            // Mirrors 0152/0157/0177 complete_render_job: accepts matching worker_id even after momentary lease lapse if unclaimed.
            if (!string.Equals(job.WorkerId, command.WorkerId, StringComparison.Ordinal) || !RenderJobStatuses.IsActive(job.Status))
                return Task.FromResult(Result<RenderJobDto>.Failure($"Worker '{command.WorkerId}' cannot complete job {jobId}.", VideoFailureCodes.LockLost));
            if (job.JobType is RenderJobTypes.LongForm or RenderJobTypes.ShortRepurpose or RenderJobTypes.ReExport
                && (command.OutputMediaId is null || command.OutputMediaId == Guid.Empty))
                return Task.FromResult(Result<RenderJobDto>.Failure($"outputMediaId is required for '{job.JobType}' render jobs.", VideoFailureCodes.InvalidRequest));

            var now = clock.GetUtcNow();
            var completed = job with
            {
                Status = RenderJobStatuses.Ready,
                ProgressPct = 100,
                OutputMediaId = command.OutputMediaId,
                ThumbnailMediaId = command.ThumbnailMediaId ?? job.ThumbnailMediaId,
                LocalProjectPath = command.LocalProjectPath ?? job.LocalProjectPath,
                LeaseExpiresAt = null,
                ErrorMessage = null,
                CompletedAt = now,
                UpdatedAt = now,
            };
            Jobs[jobId] = completed;

            if (job.VideoShortId is { } sid && Shorts.TryGetValue(sid, out var s))
            {
                Shorts[sid] = s with
                {
                    Status = VideoShortStatuses.Rendered,
                    OutputMediaId = command.OutputMediaId ?? s.OutputMediaId,
                    ThumbnailMediaId = command.ThumbnailMediaId ?? s.ThumbnailMediaId,
                    LocalProjectPath = command.LocalProjectPath ?? s.LocalProjectPath,
                    UpdatedAt = now,
                };
            }
            else if (job.JobType is RenderJobTypes.LongForm or RenderJobTypes.ReExport && Projects.TryGetValue(job.VideoProjectId, out var p))
            {
                var prevMediaId = p.LongFormMediaId;
                Projects[p.Id] = p with
                {
                    Status = VideoProjectStatuses.Rendered,
                    LongFormMediaId = command.OutputMediaId ?? p.LongFormMediaId,
                    ThumbnailMediaId = p.ThumbnailMediaId ?? command.ThumbnailMediaId,
                    DurationMs = command.DurationMs,
                    LocalProjectPath = command.LocalProjectPath ?? p.LocalProjectPath,
                    UpdatedAt = now,
                };

                if (command.OutputMediaId is not null && prevMediaId != command.OutputMediaId)
                {
                    foreach (var shortKey in Shorts.Keys.ToList())
                    {
                        var sh = Shorts[shortKey];
                        if (sh.VideoProjectId != job.VideoProjectId) continue;
                        if ((prevMediaId is not null || sh.Status == VideoShortStatuses.Rendered)
                            && sh.Status is VideoShortStatuses.Planned or VideoShortStatuses.Rendered or VideoShortStatuses.Failed
                            && !(sh.OutputMediaId is { } om && ScheduledOrPublishedMediaIds.Contains(om)))
                        {
                            Shorts[shortKey] = sh with { Status = VideoShortStatuses.SourceChanged, UpdatedAt = now };
                        }
                    }
                }
            }

            return Task.FromResult(Result<RenderJobDto>.Success(completed));
        }

        public Task<Result<RenderJobDto>> FailRenderJobAsync(Guid jobId, FailRenderJobCommand command, CancellationToken ct = default)
        {
            if (!Jobs.TryGetValue(jobId, out var job))
                return Task.FromResult(Result<RenderJobDto>.Failure("Render job not found.", VideoFailureCodes.NotFound));
            if (!string.Equals(job.WorkerId, command.WorkerId, StringComparison.Ordinal) || !RenderJobStatuses.IsActive(job.Status))
                return Task.FromResult(Result<RenderJobDto>.Failure($"Worker '{command.WorkerId}' cannot fail job {jobId}.", VideoFailureCodes.LockLost));

            var now = clock.GetUtcNow();
            var failed = job with
            {
                Status = RenderJobStatuses.Failed,
                ErrorMessage = command.ErrorMessage,
                LeaseExpiresAt = null,
                CompletedAt = now,
                UpdatedAt = now,
            };
            Jobs[jobId] = failed;
            return Task.FromResult(Result<RenderJobDto>.Success(failed));
        }
    }

    private static VideoProjectsController BuildProjectsController(
        IVideoRepositoryClient repo,
        IWorkspaceStore workspaces,
        IBrandBrainStore brand,
        VideoRenderJobService renderJobs,
        ClaimsPrincipal user) =>
        new(repo, workspaces, brand, workspaces as IWorkspaceMemberStore, liveEvents: null, storyboardGenerator: null, renderJobService: renderJobs)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = user },
            },
        };

    private static async Task<(VideoProjectDto Project, VideoStoryboardDto Storyboard)> SeedValidProjectAsync(
        InMemoryVideoRepository repo,
        Guid workspaceId,
        string narration = "Zapier helps small businesses automate repetitive handoffs every day.",
        string title = "Zapier Automation Overview",
        string? localProjectPath = null)
    {
        var logoId = Guid.NewGuid();
        var watermarkId = Guid.NewGuid();
        await repo.UpsertBrandAsync(workspaceId, new UpsertTenantBrandCommand(
            Slug: "alpha-studio",
            AppName: "Alpha Studio",
            LogoMediaId: logoId,
            WatermarkMediaId: watermarkId,
            ThemeTokens: new ThemeTokensDto("#0b162a", "#c83803"),
            DefaultVoiceId: VideoBrandRules.DefaultVoiceId,
            DefaultFps: 24,
            DefaultResolution: "1920x1080",
            BrandAssets: new Dictionary<string, string>
            {
                ["logo_light"] = "brand/logo-light.png",
                ["mascot_front"] = "mascots/robot-front.png",
                ["outro_card"] = "brand/outro.png",
            }));

        var project = (await repo.CreateProjectAsync(workspaceId, new CreateVideoProjectCommand(
            VideoSourceTypes.SitePage,
            "Zapier Integration",
            SourceUrl: "https://geekatyourspot.com/tools/marketing/zapier"))).Value!;

        if (!string.IsNullOrWhiteSpace(localProjectPath))
            project = (await repo.UpdateProjectAsync(workspaceId, project.Id, new UpdateVideoProjectCommand(project.Version, LocalProjectPath: localProjectPath))).Value!;

        var storyboard = (await repo.UpsertStoryboardAsync(workspaceId, project.Id, new UpsertVideoStoryboardCommand(
            ExpectedVersion: 0,
            Title: title,
            Description: "See how small businesses connect apps without manual data entry.",
            Tags: ["zapier", "automation"],
            VoiceId: VideoBrandRules.DefaultVoiceId,
            CanvasColor: "#0b162a",
            AspectRatio: VideoAspectRatios.Landscape16x9,
            Fps: 24,
            Scenes:
            [
                new VideoSceneDto(
                    "scene-1",
                    "Intro",
                    narration,
                    VideoVisualPresets.LogoIntro,
                    [new VideoSceneLayerDto("image", AssetSlot: "logo_light")],
                    TitleOverlay: "Automate Workflows",
                    ShortCandidate: true,
                    ShortHookHint: "Stop copying data manually"),
                new VideoSceneDto(
                    "scene-2",
                    "Callout",
                    "Connect CRM and email workflows cleanly.",
                    VideoVisualPresets.FeatureCallout,
                    [new VideoSceneLayerDto("mascot", AssetSlot: "mascot_front")],
                    TitleOverlay: "Connect Apps",
                    ShortCandidate: false),
            ],
            ProjectStatus: VideoProjectStatuses.StoryboardReady))).Value!;

        return (project, storyboard);
    }

    private sealed class OnlyVideoControllersFeatureProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(VideoWorkerController).GetTypeInfo());
            feature.Controllers.Add(typeof(VideoProjectsController).GetTypeInfo());
        }
    }

    private static async Task<WebApplication> StartTestApiAsync(
        InMemoryVideoRepository repo,
        StubWorkspaceStore workspaces,
        StubBrandBrainStore brand,
        RecordingHubContext hubContext,
        TimeProvider clock,
        RepurposingMediaSettings? mediaSettings = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Production" });
        builder.WebHost.UseTestServer();
        var liveEvents = new VideoLiveEvents(hubContext);
        var validator = new VideoGuardrailValidator(brand);
        var settings = mediaSettings ?? ConfiguredMediaSettings();
        var signer = new MediaUploadTokenSigner(settings, clock);
        var renderJobs = new VideoRenderJobService(repo, validator, liveEvents, signer, settings, workspaces, clock);

        builder.Services.AddSingleton<IVideoRepositoryClient>(repo);
        builder.Services.AddSingleton<IWorkspaceStore>(workspaces);
        builder.Services.AddSingleton<IWorkspaceMemberStore>(workspaces);
        builder.Services.AddSingleton<IBrandBrainStore>(brand);
        builder.Services.AddSingleton(liveEvents);
        builder.Services.AddSingleton(validator);
        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(signer);
        builder.Services.AddSingleton(renderJobs);

        builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer();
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
                m.FeatureProviders.Add(new OnlyVideoControllersFeatureProvider());
            })
            .AddJsonOptions(o => GeekApiJsonOptions.Configure(o.JsonSerializerOptions))
            .AddControllersAsServices();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<ApiKeyMiddleware>();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task Render_hard_refuses_blocker_guardrails_and_demo_workspaces_with_zero_jobs_created()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        brand.Rules.Add(new BrandPolicyRule(
            Guid.NewGuid(), WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase,
            null, "guaranteed results", "Avoid absolute guarantee claims.", BrandPolicySeverities.Blocker,
            true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        var hubContext = new RecordingHubContext();
        var liveEvents = new VideoLiveEvents(hubContext);
        var renderJobs = new VideoRenderJobService(repo, new VideoGuardrailValidator(brand), liveEvents, clock: clock);

        // 1. Built-in guardrail blocker ("SMBs" + em-dash) + workspace BrandPolicyRule blocker -> 400, zero jobs created.
        var (badProject, _) = await SeedValidProjectAsync(
            repo,
            WorkspaceA,
            narration: "Our tool gives SMBs guaranteed results — fast.");
        var ownerController = BuildProjectsController(repo, workspaces, brand, renderJobs, UserPrincipal(OwnerUser));

        var badRender = Assert.IsType<ObjectResult>(await ownerController.Render(badProject.Id, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, badRender.StatusCode);
        var badJson = JsonSerializer.SerializeToElement(badRender.Value);
        Assert.Equal(VideoFailureCodes.InvalidRequest, badJson.GetProperty("code").GetString());
        Assert.Empty(repo.Jobs);
        Assert.Empty(hubContext.Sent);

        // 2. Warning-only rule does NOT block render.
        brand.Rules.Clear();
        brand.Rules.Add(new BrandPolicyRule(
            Guid.NewGuid(), WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase,
            null, "synergy", "Prefer plain language over synergy.", BrandPolicySeverities.Warning,
            true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));
        var (warnProject, _) = await SeedValidProjectAsync(
            repo,
            WorkspaceA,
            narration: "Small businesses gain clear synergy across billing tools.");
        var warnOk = Assert.IsType<CreatedResult>(await ownerController.Render(warnProject.Id, ct: CancellationToken.None));
        Assert.Single(repo.Jobs);
        repo.Jobs.Clear();
        hubContext.Sent.Clear();

        // 3. Demo workspace (workspace.Demo == true) -> demo_preview_only refusal, zero jobs created.
        var (demoProject, _) = await SeedValidProjectAsync(repo, WorkspaceDemo);
        var demoController = BuildProjectsController(
            repo, workspaces, brand, renderJobs,
            UserPrincipal(DemoUser, email: DemoSignIn.Email));
        var demoRefusal = Assert.IsType<ObjectResult>(await demoController.Render(demoProject.Id, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoRefusal.StatusCode);
        var demoJson = JsonSerializer.SerializeToElement(demoRefusal.Value);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, demoJson.GetProperty("code").GetString());
        Assert.Empty(repo.Jobs);
        Assert.Empty(hubContext.Sent);

        // 4. DemoSignIn email claim on an otherwise non-demo workspace also refuses with demo_preview_only.
        var (sneakyDemoProject, _) = await SeedValidProjectAsync(repo, WorkspaceA);
        var demoEmailController = BuildProjectsController(
            repo, workspaces, brand, renderJobs,
            UserPrincipal(OwnerUser, email: DemoSignIn.Email));
        var demoEmailRefusal = Assert.IsType<ObjectResult>(await demoEmailController.Render(sneakyDemoProject.Id, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoEmailRefusal.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, JsonSerializer.SerializeToElement(demoEmailRefusal.Value).GetProperty("code").GetString());
        Assert.Empty(repo.Jobs);

        // 5. RBAC runs BEFORE project ID validation (client_guest with Guid.Empty -> 403, not 400).
        var guestController = BuildProjectsController(repo, workspaces, brand, renderJobs, UserPrincipal(ClientGuestUser));
        var rbacRefusal = Assert.IsType<ObjectResult>(await guestController.Render(Guid.Empty, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, rbacRefusal.StatusCode);
    }

    [Fact]
    public async Task Render_compiles_immutable_spec_with_default_scenePadMs_300_and_pushes_RenderJobQueued()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var hubContext = new RecordingHubContext();
        var liveEvents = new VideoLiveEvents(hubContext);
        var renderJobs = new VideoRenderJobService(repo, new VideoGuardrailValidator(brand), liveEvents, clock: clock);

        var (project, storyboard) = await SeedValidProjectAsync(repo, WorkspaceA);
        var controller = BuildProjectsController(repo, workspaces, brand, renderJobs, UserPrincipal(OwnerUser));

        var created = Assert.IsType<CreatedResult>(await controller.Render(project.Id, ct: CancellationToken.None));
        var job = Assert.IsType<RenderJobDto>(created.Value);

        Assert.Equal(RenderJobTypes.LongForm, job.JobType);
        Assert.Equal(RenderJobStatuses.Queued, job.Status);
        Assert.Equal(VideoBrandRules.DefaultScenePadMs, job.RenderSpec.ScenePadMs);
        Assert.Equal(300, job.RenderSpec.ScenePadMs);
        Assert.Equal("am_mark", job.RenderSpec.VoiceId);
        Assert.Equal("#0b162a", job.RenderSpec.CanvasColor);
        Assert.Equal(24, job.RenderSpec.Fps);
        Assert.Equal("1920x1080", job.RenderSpec.Resolution);
        Assert.Equal("Alpha Studio", job.RenderSpec.AppName);
        Assert.Equal(repo.Brands[WorkspaceA].LogoMediaId, job.RenderSpec.LogoMediaId);
        Assert.Equal(repo.Brands[WorkspaceA].WatermarkMediaId, job.RenderSpec.WatermarkMediaId);
        Assert.Equal("brand/logo-light.png", job.RenderSpec.BrandAssets!["logo_light"]);
        Assert.Equal(2, job.RenderSpec.Scenes!.Count);

        // Mutating storyboard afterward does not affect compiled job render_spec snapshot.
        await repo.UpsertStoryboardAsync(WorkspaceA, project.Id, new UpsertVideoStoryboardCommand(
            storyboard.Version,
            "Changed After Enqueue",
            "Changed description",
            Scenes: [new VideoSceneDto("scene-99", "Changed", "Changed text.", VideoVisualPresets.CtaOutro)]));
        Assert.Equal(2, repo.Jobs[job.Id].RenderSpec.Scenes!.Count);
        Assert.Equal("scene-1", repo.Jobs[job.Id].RenderSpec.Scenes![0].SceneId);

        // Pushed RenderJobQueued to workers:video and JobQueued to workspace:{workspaceId}.
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkersGroup
            && s.Method == "RenderJobQueued"
            && s.Args[0] is RenderJobQueuedEvent evt
            && evt.JobId == job.Id
            && evt.WorkspaceId == WorkspaceA
            && evt.VideoProjectId == project.Id
            && evt.JobType == RenderJobTypes.LongForm);
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "JobQueued"
            && s.Args[0] is VideoLiveEvent evt
            && evt.JobId == job.Id
            && evt.JobType == RenderJobTypes.LongForm);

        // Reusable native 9:16 Short compilation compiles 1080x1920 and defaults scenePadMs = 300.
        // First verify unknown sceneId fails cleanly, then compile with current scene-99.
        var badShort = (await repo.CreateShortAsync(WorkspaceA, project.Id, new CreateVideoShortCommand(
            "Unknown Scene Short",
            HookText: "Missing scene",
            SourceMode: VideoShortSourceModes.NativeScenes,
            SceneIds: ["scene-missing"]))).Value!;
        var badShortRes = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, project.Id, badShort.Id, isDemo: false);
        Assert.False(badShortRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, badShortRes.ErrorCode);

        var shortDto = (await repo.CreateShortAsync(WorkspaceA, project.Id, new CreateVideoShortCommand(
            "Zapier Short",
            HookText: "Stop manual data entry",
            SourceMode: VideoShortSourceModes.NativeScenes,
            SceneIds: ["scene-99"],
            CropMode: VideoShortCropModes.NativeVertical,
            CaptionStyle: "word_highlight",
            CtaText: "Try the Zapier integration"))).Value!;
        var shortJobRes = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, project.Id, shortDto.Id, isDemo: false);
        Assert.True(shortJobRes.IsSuccess);
        var shortJob = shortJobRes.Value!;
        Assert.Equal(RenderJobTypes.ShortRepurpose, shortJob.JobType);
        Assert.Equal(shortDto.Id, shortJob.VideoShortId);
        Assert.Equal(VideoAspectRatios.Vertical9x16, shortJob.RenderSpec.AspectRatio);
        Assert.Equal("1080x1920", shortJob.RenderSpec.Resolution);
        Assert.Equal(300, shortJob.RenderSpec.ScenePadMs);
        Assert.Single(shortJob.RenderSpec.Scenes!);
        Assert.Equal("scene-99", shortJob.RenderSpec.Scenes![0].SceneId);
    }

    [Fact]
    public async Task VideoWorkerController_requires_worker_api_key_without_user_jwt_and_rejects_other_callers_with_403()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-worker,geek-video-mcp,geek-social");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_WORKER", "worker-key-001");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_MCP", "mcp-key-002");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_SOCIAL", "social-key-003");
        Environment.SetEnvironmentVariable("GEEK_BACKEND_API_KEY", "legacy-key-004");

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var hubContext = new RecordingHubContext();

        await using var app = await StartTestApiAsync(repo, workspaces, brand, hubContext, clock);
        var client = app.GetTestClient();
        var fakeJobId = Guid.NewGuid();

        // Missing API key -> 401
        using (var noKey = await client.PostAsJsonAsync("/api/geek-video/worker/claim-next", new { workerId = "mac-m4" }))
            Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        // Wrong caller API keys (geek-video-mcp, geek-social, legacy) -> 403 Forbidden across all worker routes
        var workerRoutes = new (string Path, object Payload)[]
        {
            ("/api/geek-video/worker/claim-next", new { workerId = "mac-m4" }),
            ($"/api/geek-video/worker/jobs/{fakeJobId:D}/claim", new { workerId = "mac-m4" }),
            ($"/api/geek-video/worker/jobs/{fakeJobId:D}/heartbeat", new { workerId = "mac-m4", progressPct = 10, phase = "assembling" }),
            ($"/api/geek-video/worker/jobs/{fakeJobId:D}/upload-token", new { workerId = "mac-m4", contentType = "video/mp4", filename = "out.mp4", maxBytes = 1024 }),
            ($"/api/geek-video/worker/jobs/{fakeJobId:D}/complete", new { workerId = "mac-m4", outputMediaId = Guid.NewGuid(), durationMs = 1234 }),
            ($"/api/geek-video/worker/jobs/{fakeJobId:D}/fail", new { workerId = "mac-m4", errorMessage = "boom" }),
        };

        foreach (var wrongKey in new[] { "mcp-key-002", "social-key-003", "legacy-key-004" })
        {
            foreach (var (path, payload) in workerRoutes)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(payload) };
                req.Headers.Add("X-API-Key", wrongKey);
                using var res = await client.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
            }
        }

        // Direct RequireApiKeyAttribute check rejects unverified user JWT requests with 401.
        Assert.NotEmpty(typeof(VideoWorkerController).GetCustomAttributes<RequireApiKeyAttribute>());

        // geek-video-worker API key succeeds WITHOUT any user JWT!
        using var okReq = new HttpRequestMessage(HttpMethod.Post, "/api/geek-video/worker/claim-next")
        {
            Content = JsonContent.Create(new { workerId = "mac-m4" }),
        };
        okReq.Headers.Add("X-API-Key", "worker-key-001");
        using var okRes = await client.SendAsync(okReq);
        Assert.Equal(HttpStatusCode.OK, okRes.StatusCode);
        var claimBody = await okRes.Content.ReadFromJsonAsync<ClaimNextRenderJobResponse>(GeekApiJsonOptions.ForBinding());
        Assert.NotNull(claimBody);
        Assert.Null(claimBody!.Job);
    }

    [Fact]
    public async Task Worker_protocol_extends_sliding_lease_mints_scoped_es256_token_and_completes_after_momentary_lapse()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-worker");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_WORKER", "worker-key-001");

        var t0 = new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var hubContext = new RecordingHubContext();

        var (project, _) = await SeedValidProjectAsync(repo, WorkspaceA);
        // Set an earlier durationMs and LongFormMediaId plus two Shorts (one unscheduled, one scheduled) to verify overwrite & source_changed!
        var oldLongFormId = Guid.NewGuid();
        project = (await repo.UpdateProjectAsync(WorkspaceA, project.Id, new UpdateVideoProjectCommand(
            project.Version, LongFormMediaId: oldLongFormId, DurationMs: 99999))).Value!;
        var unscheduledShort = (await repo.CreateShortAsync(WorkspaceA, project.Id, new CreateVideoShortCommand("Unscheduled Short"))).Value!;
        var scheduledMediaId = Guid.NewGuid();
        var scheduledShort = new VideoShortDto(
            Guid.NewGuid(), WorkspaceA, project.Id, "Scheduled Short", "Hook",
            VideoShortSourceModes.NativeScenes, ["scene-1"], null, null, VideoShortCropModes.NativeVertical,
            "word_highlight", null, null, scheduledMediaId, null, VideoShortStatuses.Rendered, t0, t0);
        repo.Shorts[scheduledShort.Id] = scheduledShort;
        repo.ScheduledOrPublishedMediaIds.Add(scheduledMediaId);

        await using var app = await StartTestApiAsync(repo, workspaces, brand, hubContext, clock);
        var services = app.Services;
        using var scope = services.CreateScope();
        var renderJobs = scope.ServiceProvider.GetRequiredService<VideoRenderJobService>();
        var enqueued = (await renderJobs.EnqueueLongFormRenderAsync(WorkspaceA, project.Id, isDemo: false)).Value!;

        var client = app.GetTestClient();
        async Task<HttpResponseMessage> PostWorkerAsync(string path, object body)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
            req.Headers.Add("X-API-Key", "worker-key-001");
            return await client.SendAsync(req);
        }

        // 1. Claim next job -> 3m lease, JobClaimed pushed
        using var claimRes = await PostWorkerAsync("/api/geek-video/worker/claim-next", new { workerId = "mac-m4" });
        Assert.Equal(HttpStatusCode.OK, claimRes.StatusCode);
        var claimed = (await claimRes.Content.ReadFromJsonAsync<ClaimNextRenderJobResponse>(GeekApiJsonOptions.ForBinding()))!.Job!;
        Assert.Equal(enqueued.Id, claimed.Id);
        Assert.Equal("mac-m4", claimed.WorkerId);
        Assert.Equal(t0.AddSeconds(180), claimed.LeaseExpiresAt);
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "JobClaimed"
            && s.Args[0] is VideoLiveEvent e
            && e.JobId == enqueued.Id
            && e.JobType == RenderJobTypes.LongForm);

        // 2. Advance 60s, send heartbeat -> extends lease_expires_at by +3 minutes from now, pushes JobProgress
        clock.Advance(TimeSpan.FromSeconds(60));
        var tHeartbeat = clock.GetUtcNow();
        using var hbRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued.Id:D}/heartbeat", new
        {
            workerId = "mac-m4",
            progressPct = 55,
            phase = RenderJobStatuses.Exporting,
        });
        Assert.Equal(HttpStatusCode.OK, hbRes.StatusCode);
        var hbJob = await hbRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(tHeartbeat.AddSeconds(180), hbJob!.LeaseExpiresAt);
        Assert.Equal(RenderJobStatuses.Exporting, hbJob.Status);
        Assert.Equal(55, hbJob.ProgressPct);
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "JobProgress"
            && s.Args[0] is VideoLiveEvent e
            && e.ProgressPct == 55
            && e.Status == RenderJobStatuses.Exporting
            && e.JobType == RenderJobTypes.LongForm);

        // 3. Mint upload token: fails closed (403) for wrong worker, succeeds for lease owner with valid ES256 JWT
        using var wrongOwnerTokenRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued.Id:D}/upload-token", new
        {
            workerId = "intruder-worker",
            contentType = "video/mp4",
            filename = "zapier.mp4",
            maxBytes = 5_000_000L,
        });
        Assert.Equal(HttpStatusCode.Forbidden, wrongOwnerTokenRes.StatusCode);

        using var tokenRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued.Id:D}/upload-token", new
        {
            workerId = "mac-m4",
            contentType = "video/mp4",
            filename = "/tmp/exports/zapier.mp4",
            maxBytes = 5_000_000L,
        });
        Assert.Equal(HttpStatusCode.OK, tokenRes.StatusCode);
        var tokenView = await tokenRes.Content.ReadFromJsonAsync<VideoRenderJobService.WorkerUploadTokenView>(GeekApiJsonOptions.ForBinding());
        Assert.NotNull(tokenView);
        Assert.Equal("https://geek-media.geekatyourspot.com/upload", tokenView!.UploadUrl);
        Assert.Equal(5_000_000L, tokenView.MaxBytes);

        var validation = await new JsonWebTokenHandler().ValidateTokenAsync(tokenView.Token, new TokenValidationParameters
        {
            ValidIssuer = MediaUploadToken.Issuer,
            ValidAudience = MediaUploadToken.Audience,
            IssuerSigningKey = MediaPublicKey,
            ValidateLifetime = false,
        });
        Assert.True(validation.IsValid);
        Assert.Equal(WorkspaceA.ToString("D"), validation.Claims[MediaUploadToken.WorkspaceClaim].ToString());
        Assert.Equal(tokenView.MediaId.ToString("D"), validation.Claims[MediaUploadToken.MediaClaim].ToString());
        Assert.Equal("video/mp4", validation.Claims[MediaUploadToken.ContentTypeClaim].ToString());
        Assert.Equal("zapier.mp4", validation.Claims[MediaUploadToken.NameClaim].ToString());
        Assert.Equal(StubWorkspaceStore.AlphaWs.StorageQuotaBytes.ToString(CultureInfo.InvariantCulture), validation.Claims[MediaUploadToken.QuotaClaim].ToString());

        // 4. Momentary lease lapse (advance +4 minutes past LeaseExpiresAt, unclaimed by any other worker):
        //    upload-token fails closed with 409 lock_lost, while complete STILL succeeds for matching worker_id!
        clock.Advance(TimeSpan.FromMinutes(4));
        using var lapsedTokenRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued.Id:D}/upload-token", new
        {
            workerId = "mac-m4",
            contentType = "video/mp4",
            filename = "zapier.mp4",
            maxBytes = 5_000_000L,
        });
        Assert.Equal(HttpStatusCode.Conflict, lapsedTokenRes.StatusCode);

        var newMediaId = tokenView.MediaId;
        var thumbMediaId = Guid.NewGuid();
        const string localConcatPath = "/Users/jeffmartin/GeekVideoProjects/alpha/zapier/project.concat";
        using var completeRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued.Id:D}/complete", new
        {
            workerId = "mac-m4",
            outputMediaId = newMediaId,
            thumbnailMediaId = thumbMediaId,
            durationMs = 42_550,
            localProjectPath = localConcatPath,
        });
        Assert.Equal(HttpStatusCode.OK, completeRes.StatusCode);
        var completed = await completeRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(RenderJobStatuses.Ready, completed!.Status);
        Assert.Equal(100, completed.ProgressPct);
        Assert.Equal(newMediaId, completed.OutputMediaId);

        // Overwrites video_projects.duration_ms with probed MP4 duration & sets local_project_path.
        var updatedProject = repo.Projects[project.Id];
        Assert.Equal(VideoProjectStatuses.Rendered, updatedProject.Status);
        Assert.Equal(42_550, updatedProject.DurationMs);
        Assert.Equal(newMediaId, updatedProject.LongFormMediaId);
        Assert.Equal(localConcatPath, updatedProject.LocalProjectPath);

        // Marks existing unscheduled Shorts source_changed while leaving scheduled/published Shorts untouched.
        Assert.Equal(VideoShortStatuses.SourceChanged, repo.Shorts[unscheduledShort.Id].Status);
        Assert.Equal(VideoShortStatuses.Rendered, repo.Shorts[scheduledShort.Id].Status);

        // Pushes JobCompleted to workspace:{workspaceId}.
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "JobCompleted"
            && s.Args[0] is VideoLiveEvent e
            && e.JobId == enqueued.Id
            && e.OutputMediaId == newMediaId
            && e.LocalProjectPath == localConcatPath
            && e.JobType == RenderJobTypes.LongForm);

        // Terminal job cannot mint upload tokens.
        using var terminalTokenRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued.Id:D}/upload-token", new
        {
            workerId = "mac-m4",
            contentType = "video/mp4",
            filename = "zapier.mp4",
            maxBytes = 5_000_000L,
        });
        Assert.Equal(HttpStatusCode.Conflict, terminalTokenRes.StatusCode);

        // 5. Explicit claim + fail pushes JobFailed and records error_message.
        var enqueued2 = (await renderJobs.EnqueueLongFormRenderAsync(WorkspaceA, project.Id, isDemo: false, scenePadMs: 450)).Value!;
        Assert.Equal(450, enqueued2.RenderSpec.ScenePadMs);

        using var specificClaimRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued2.Id:D}/claim", new { workerId = "mac-m4-b", leaseSeconds = 120 });
        Assert.Equal(HttpStatusCode.OK, specificClaimRes.StatusCode);

        // Competing worker cannot claim active lease
        using var competingClaimRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued2.Id:D}/claim", new { workerId = "intruder" });
        Assert.Equal(HttpStatusCode.Conflict, competingClaimRes.StatusCode);

        using var failRes = await PostWorkerAsync($"/api/geek-video/worker/jobs/{enqueued2.Id:D}/fail", new { workerId = "mac-m4-b", errorMessage = "Concat export exited 1" });
        Assert.Equal(HttpStatusCode.OK, failRes.StatusCode);
        var failedJob = await failRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(RenderJobStatuses.Failed, failedJob!.Status);
        Assert.Equal("Concat export exited 1", failedJob.ErrorMessage);
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "JobFailed"
            && s.Args[0] is VideoLiveEvent e
            && e.JobId == enqueued2.Id
            && e.ErrorMessage == "Concat export exited 1"
            && e.JobType == RenderJobTypes.LongForm);
    }

    [Fact]
    public async Task Operator_http_routes_bind_optional_render_body_reexport_jobs_and_absolute_cancel_route()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 15, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var hubContext = new RecordingHubContext();

        const string localPath = "/Users/jeffmartin/GeekVideoProjects/alpha/zapier/project.concat";
        var (project, _) = await SeedValidProjectAsync(repo, WorkspaceA, localProjectPath: localPath);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        var liveEvents = new VideoLiveEvents(hubContext);
        var validator = new VideoGuardrailValidator(brand);
        var renderJobs = new VideoRenderJobService(repo, validator, liveEvents, clock: clock);

        builder.Services.AddSingleton<IVideoRepositoryClient>(repo);
        builder.Services.AddSingleton<IWorkspaceStore>(workspaces);
        builder.Services.AddSingleton<IWorkspaceMemberStore>(workspaces);
        builder.Services.AddSingleton<IBrandBrainStore>(brand);
        builder.Services.AddSingleton(liveEvents);
        builder.Services.AddSingleton(validator);
        builder.Services.AddSingleton(renderJobs);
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
                m.FeatureProviders.Add(new OnlyVideoControllersFeatureProvider());
            })
            .AddJsonOptions(o => GeekApiJsonOptions.Configure(o.JsonSerializerOptions))
            .AddControllersAsServices();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseMiddleware<ApiKeyMiddleware>();
        app.MapControllers();
        await app.StartAsync();

        var client = app.GetTestClient();
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", OwnerUser.ToString("D"));

        // Empty POST to /render -> 201 Created with scenePadMs = 300
        using var emptyRenderRes = await client.PostAsync($"/api/geek-video/projects/{project.Id:D}/render", content: null);
        Assert.Equal(HttpStatusCode.Created, emptyRenderRes.StatusCode);
        var job1 = await emptyRenderRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(300, job1!.RenderSpec.ScenePadMs);

        // JSON POST to /render -> 201 Created with custom scenePadMs = 450
        using var jsonRenderRes = await client.PostAsJsonAsync($"/api/geek-video/projects/{project.Id:D}/render", new { scenePadMs = 450 });
        Assert.Equal(HttpStatusCode.Created, jsonRenderRes.StatusCode);
        var job2 = await jsonRenderRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(450, job2!.RenderSpec.ScenePadMs);

        // Malformed JSON POST to /render -> 400 invalid_request
        using var malformedRes = await client.PostAsync(
            $"/api/geek-video/projects/{project.Id:D}/render",
            new StringContent("{not-json", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, malformedRes.StatusCode);

        // Empty POST to /re-export -> 201 Created
        using var reExportRes = await client.PostAsync($"/api/geek-video/projects/{project.Id:D}/re-export", content: null);
        Assert.Equal(HttpStatusCode.Created, reExportRes.StatusCode);
        var job3 = await reExportRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(RenderJobTypes.ReExport, job3!.JobType);

        // GET /jobs -> 200 OK with 3 jobs
        using var listRes = await client.GetAsync($"/api/geek-video/projects/{project.Id:D}/jobs");
        Assert.Equal(HttpStatusCode.OK, listRes.StatusCode);
        var jobs = await listRes.Content.ReadFromJsonAsync<List<RenderJobDto>>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(3, jobs!.Count);

        // POST /api/geek-video/jobs/{jobId}/cancel -> 200 OK
        using var cancelRes = await client.PostAsync($"/api/geek-video/jobs/{job1.Id:D}/cancel", content: null);
        Assert.Equal(HttpStatusCode.OK, cancelRes.StatusCode);
        var cancelled = await cancelRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(RenderJobStatuses.Cancelled, cancelled!.Status);

        // Valid user JWT cannot access /api/geek-video/worker/* without X-API-Key (401 api_key_required).
        using var workerWithJwt = await client.PostAsJsonAsync("/api/geek-video/worker/claim-next", new { workerId = "mac-m4" });
        Assert.Equal(HttpStatusCode.Unauthorized, workerWithJwt.StatusCode);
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

            var ticket = new AuthenticationTicket(UserPrincipal(userId), Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    [Fact]
    public async Task ReExport_refuses_null_local_project_path_409_and_queues_re_export_without_modifying_storyboard()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 14, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var hubContext = new RecordingHubContext();
        var liveEvents = new VideoLiveEvents(hubContext);
        var renderJobs = new VideoRenderJobService(repo, new VideoGuardrailValidator(brand), liveEvents, clock: clock);

        var (projectNoPath, _) = await SeedValidProjectAsync(repo, WorkspaceA, localProjectPath: null);
        var controller = BuildProjectsController(repo, workspaces, brand, renderJobs, UserPrincipal(OwnerUser));

        // 1. Missing local_project_path -> 409 Conflict, zero jobs created.
        var missingPathRes = Assert.IsType<ObjectResult>(await controller.ReExport(projectNoPath.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, missingPathRes.StatusCode);
        Assert.Empty(repo.Jobs);

        // 2. Demo workspace -> demo_preview_only (403).
        var (demoProject, _) = await SeedValidProjectAsync(repo, WorkspaceDemo, localProjectPath: "/tmp/demo/project.concat");
        var demoController = BuildProjectsController(repo, workspaces, brand, renderJobs, UserPrincipal(DemoUser, email: DemoSignIn.Email));
        var demoRefusal = Assert.IsType<ObjectResult>(await demoController.ReExport(demoProject.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoRefusal.StatusCode);
        Assert.Equal(VideoFailureCodes.DemoPreviewOnly, JsonSerializer.SerializeToElement(demoRefusal.Value).GetProperty("code").GetString());

        // 3. Valid local_project_path -> creates re_export job WITHOUT modifying storyboard, pushes RenderJobQueued.
        const string localPath = "/Users/jeffmartin/GeekVideoProjects/alpha/zapier/project.concat";
        var (projectWithPath, originalBoard) = await SeedValidProjectAsync(repo, WorkspaceA, localProjectPath: localPath);
        var created = Assert.IsType<CreatedResult>(await controller.ReExport(projectWithPath.Id, CancellationToken.None));
        var reExportJob = Assert.IsType<RenderJobDto>(created.Value);

        Assert.Equal(RenderJobTypes.ReExport, reExportJob.JobType);
        Assert.Equal(localPath, reExportJob.LocalProjectPath);
        Assert.Equal(localPath, reExportJob.RenderSpec.LocalProjectPath);
        Assert.Equal(originalBoard, repo.Storyboards[projectWithPath.Id]);
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkersGroup
            && s.Method == "RenderJobQueued"
            && s.Args[0] is RenderJobQueuedEvent evt
            && evt.JobId == reExportJob.Id
            && evt.JobType == RenderJobTypes.ReExport);

        // 4. ListJobs and CancelJob enforce tenant scoping and push JobCancelled.
        var listRes = Assert.IsType<OkObjectResult>(await controller.ListJobs(projectWithPath.Id, CancellationToken.None));
        var listed = Assert.IsAssignableFrom<IReadOnlyList<RenderJobDto>>(listRes.Value);
        Assert.Single(listed);

        var otherController = BuildProjectsController(repo, workspaces, brand, renderJobs, UserPrincipal(OtherOwnerUser));
        var crossList = Assert.IsType<ObjectResult>(await otherController.ListJobs(projectWithPath.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, crossList.StatusCode);

        var crossCancel = Assert.IsType<ObjectResult>(await otherController.CancelJob(reExportJob.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, crossCancel.StatusCode);

        var cancelOk = Assert.IsType<OkObjectResult>(await controller.CancelJob(reExportJob.Id, CancellationToken.None));
        var cancelledJob = Assert.IsType<RenderJobDto>(cancelOk.Value);
        Assert.Equal(RenderJobStatuses.Cancelled, cancelledJob.Status);
        Assert.Contains(hubContext.Sent, s =>
            s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA)
            && s.Method == "JobCancelled"
            && s.Args[0] is VideoLiveEvent e
            && e.JobId == reExportJob.Id
            && e.JobType == RenderJobTypes.ReExport);

        // Double cancel -> 409 Conflict
        var doubleCancel = Assert.IsType<ObjectResult>(await controller.CancelJob(reExportJob.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, doubleCancel.StatusCode);
    }

    [Fact]
    public void AddVideoServices_resolves_render_job_service_and_worker_controller_via_DI()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("http://localhost:5050"));
        services.AddStoreClients();
        services.AddVideoServices();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoRenderJobService>());
        Assert.NotNull(ActivatorUtilities.CreateInstance<VideoProjectsController>(scope.ServiceProvider));
        Assert.NotNull(ActivatorUtilities.CreateInstance<VideoWorkerController>(scope.ServiceProvider));
    }

    [Fact]
    public async Task CompleteJobAsync_rejects_null_outputMediaId_for_non_preview_jobs_and_allows_preview_frame()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-worker");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_WORKER", "worker-key-001");

        var t0 = new DateTimeOffset(2026, 12, 12, 18, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var hubContext = new RecordingHubContext();

        var (project, _) = await SeedValidProjectAsync(repo, WorkspaceA, localProjectPath: "/tmp/project.concat");
        var shortDto = (await repo.CreateShortAsync(WorkspaceA, project.Id, new CreateVideoShortCommand("Short", SceneIds: ["scene-1"]))).Value!;

        await using var app = await StartTestApiAsync(repo, workspaces, brand, hubContext, clock);
        using var scope = app.Services.CreateScope();
        var renderJobs = scope.ServiceProvider.GetRequiredService<VideoRenderJobService>();
        var client = app.GetTestClient();

        RenderJobDto SeedActiveJob(string jobType, Guid? shortId = null)
        {
            var id = Guid.NewGuid();
            var spec = new RenderSpecDto(id, WorkspaceA, project.Id, shortId, jobType);
            var job = new RenderJobDto(
                id, WorkspaceA, project.Id, shortId, jobType, spec,
                RenderJobStatuses.Claimed, 50, "mac-m4", t0.AddMinutes(3),
                null, null, null, null, t0, t0, null);
            repo.Jobs[id] = job;
            return job;
        }

        var longForm = SeedActiveJob(RenderJobTypes.LongForm);
        var shortJob = SeedActiveJob(RenderJobTypes.ShortRepurpose, shortDto.Id);
        var reExport = SeedActiveJob(RenderJobTypes.ReExport);
        var previewFrame = SeedActiveJob(RenderJobTypes.PreviewFrame);

        foreach (var job in new[] { longForm, shortJob, reExport })
        {
            var serviceRes = await renderJobs.CompleteJobAsync(
                job.Id,
                new CompleteRenderJobCommand("mac-m4", OutputMediaId: null, DurationMs: 12_000),
                CancellationToken.None);
            Assert.False(serviceRes.IsSuccess);
            Assert.Equal(VideoFailureCodes.InvalidRequest, serviceRes.ErrorCode);
            Assert.Equal(RenderJobStatuses.Claimed, repo.Jobs[job.Id].Status);

            using var req = new HttpRequestMessage(HttpMethod.Post, $"/api/geek-video/worker/jobs/{job.Id:D}/complete")
            {
                Content = JsonContent.Create(new { workerId = "mac-m4", durationMs = 12_000 }),
            };
            req.Headers.Add("X-API-Key", "worker-key-001");
            using var httpRes = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, httpRes.StatusCode);
            Assert.Equal(RenderJobStatuses.Claimed, repo.Jobs[job.Id].Status);
        }

        Assert.NotEqual(VideoProjectStatuses.Rendered, repo.Projects[project.Id].Status);
        Assert.NotEqual(VideoShortStatuses.Rendered, repo.Shorts[shortDto.Id].Status);

        // preview_frame is allowed to complete with outputMediaId: null
        using var previewReq = new HttpRequestMessage(HttpMethod.Post, $"/api/geek-video/worker/jobs/{previewFrame.Id:D}/complete")
        {
            Content = JsonContent.Create(new { workerId = "mac-m4", thumbnailMediaId = Guid.NewGuid() }),
        };
        previewReq.Headers.Add("X-API-Key", "worker-key-001");
        using var previewRes = await client.SendAsync(previewReq);
        Assert.Equal(HttpStatusCode.OK, previewRes.StatusCode);
        var completedPreview = await previewRes.Content.ReadFromJsonAsync<RenderJobDto>(GeekApiJsonOptions.ForBinding());
        Assert.Equal(RenderJobStatuses.Ready, completedPreview!.Status);
        Assert.Null(completedPreview.OutputMediaId);
    }

    [Fact]
    public async Task Render_handles_null_scenes_layers_and_duplicate_sceneIds_without_throwing()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 12, 19, 0, 0, TimeSpan.Zero));
        var repo = new InMemoryVideoRepository(clock);
        var workspaces = new StubWorkspaceStore();
        var brand = new StubBrandBrainStore();
        var renderJobs = new VideoRenderJobService(repo, new VideoGuardrailValidator(brand), clock: clock);

        var (project, board) = await SeedValidProjectAsync(repo, WorkspaceA);

        // Legacy/corrupt storyboard containing null scene and null layer must not throw NullReferenceException during CloneScenes.
        repo.Storyboards[project.Id] = board with
        {
            Scenes =
            [
                null!,
                new VideoSceneDto(
                    "scene-valid",
                    "Valid Scene",
                    "Clean narration for small businesses.",
                    VideoVisualPresets.LogoIntro,
                    [null!, new VideoSceneLayerDto("image", AssetSlot: "logo_light")]),
            ],
        };

        var longFormRes = await renderJobs.EnqueueLongFormRenderAsync(WorkspaceA, project.Id, isDemo: false);
        Assert.True(longFormRes.IsSuccess, longFormRes.Error);
        var compiledScene = Assert.Single(longFormRes.Value!.RenderSpec.Scenes!);
        Assert.Equal("scene-valid", compiledScene.SceneId);
        Assert.Single(compiledScene.Layers!);

        // Duplicate sceneId in storyboard must return 400 invalid_request instead of throwing ArgumentException.
        repo.Storyboards[project.Id] = board with
        {
            Scenes =
            [
                new VideoSceneDto("dup-scene", "First", "First clean scene.", VideoVisualPresets.LogoIntro, ShortCandidate: true),
                new VideoSceneDto("dup-scene", "Second", "Second clean scene.", VideoVisualPresets.FeatureCallout, ShortCandidate: true),
            ],
        };
        var shortDto = (await repo.CreateShortAsync(WorkspaceA, project.Id, new CreateVideoShortCommand("Dup Short", SceneIds: ["dup-scene"]))).Value!;
        var shortRes = await renderJobs.EnqueueShortRenderAsync(WorkspaceA, project.Id, shortDto.Id, isDemo: false);
        Assert.False(shortRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, shortRes.ErrorCode);
    }

    [Fact]
    public async Task VideoRenderJobService_emits_and_replays_JobType_across_all_job_lifecycle_events()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var repo = new InMemoryVideoRepository(clock);
        var brand = new StubBrandBrainStore();
        var hubContext = new RecordingHubContext();
        var liveEvents = new VideoLiveEvents(hubContext);
        var renderJobs = new VideoRenderJobService(repo, new VideoGuardrailValidator(brand), liveEvents, clock: clock);

        var (project, _) = await SeedValidProjectAsync(repo, WorkspaceA, localProjectPath: "/tmp/geek-video/project.concat");
        var shortDto = (await repo.CreateShortAsync(WorkspaceA, project.Id, new CreateVideoShortCommand("Vertical Short", SceneIds: ["scene-1"]))).Value!;

        // 1. long_form: enqueue -> claim-next -> heartbeat -> complete
        var longForm = (await renderJobs.EnqueueLongFormRenderAsync(WorkspaceA, project.Id, isDemo: false)).Value!;
        Assert.True((await renderJobs.ClaimNextAsync("mac-m4")).IsSuccess);
        Assert.True((await renderJobs.HeartbeatAsync(longForm.Id, "mac-m4", progressPct: 40, phase: RenderJobStatuses.Assembling)).IsSuccess);
        Assert.True((await renderJobs.CompleteJobAsync(longForm.Id, new CompleteRenderJobCommand("mac-m4", OutputMediaId: Guid.NewGuid(), DurationMs: 25_000))).IsSuccess);

        // 2. short_repurpose: enqueue -> explicit claim -> heartbeat -> fail
        var shortJob = (await renderJobs.EnqueueShortRenderAsync(WorkspaceA, project.Id, shortDto.Id, isDemo: false)).Value!;
        Assert.True((await renderJobs.ClaimJobAsync(shortJob.Id, "mac-m4")).IsSuccess);
        Assert.True((await renderJobs.HeartbeatAsync(shortJob.Id, "mac-m4", progressPct: 25, phase: RenderJobStatuses.Exporting)).IsSuccess);
        Assert.True((await renderJobs.FailJobAsync(shortJob.Id, new FailRenderJobCommand("mac-m4", "Encoder exited 1"))).IsSuccess);

        // 3. re_export: enqueue -> cancel
        var reExportJob = (await renderJobs.EnqueueReExportAsync(WorkspaceA, project.Id, isDemo: false)).Value!;
        Assert.True((await renderJobs.CancelJobAsync(WorkspaceA, reExportJob.Id)).IsSuccess);

        // 4. preview_frame: seeded queued job -> explicit claim -> heartbeat -> complete (null outputMediaId allowed)
        var previewId = Guid.NewGuid();
        var previewSpec = new RenderSpecDto(previewId, WorkspaceA, project.Id, null, RenderJobTypes.PreviewFrame);
        var previewQueued = (await repo.EnqueueRenderJobAsync(
            WorkspaceA,
            new EnqueueRenderJobCommand(project.Id, RenderJobTypes.PreviewFrame, previewSpec, JobId: previewId))).Value!;
        Assert.True((await renderJobs.ClaimJobAsync(previewQueued.Id, "mac-m4")).IsSuccess);
        Assert.True((await renderJobs.HeartbeatAsync(previewQueued.Id, "mac-m4", progressPct: 80, phase: RenderJobStatuses.Exporting)).IsSuccess);
        Assert.True((await renderJobs.CompleteJobAsync(previewQueued.Id, new CompleteRenderJobCommand("mac-m4", OutputMediaId: null, ThumbnailMediaId: Guid.NewGuid()))).IsSuccess);

        var replayed = liveEvents.Since(WorkspaceA, 0);
        Assert.NotNull(replayed);

        var expected = new (string Name, Guid JobId, string JobType)[]
        {
            ("JobQueued", longForm.Id, RenderJobTypes.LongForm),
            ("JobClaimed", longForm.Id, RenderJobTypes.LongForm),
            ("JobProgress", longForm.Id, RenderJobTypes.LongForm),
            ("JobCompleted", longForm.Id, RenderJobTypes.LongForm),
            ("JobQueued", shortJob.Id, RenderJobTypes.ShortRepurpose),
            ("JobClaimed", shortJob.Id, RenderJobTypes.ShortRepurpose),
            ("JobProgress", shortJob.Id, RenderJobTypes.ShortRepurpose),
            ("JobFailed", shortJob.Id, RenderJobTypes.ShortRepurpose),
            ("JobQueued", reExportJob.Id, RenderJobTypes.ReExport),
            ("JobCancelled", reExportJob.Id, RenderJobTypes.ReExport),
            ("JobClaimed", previewQueued.Id, RenderJobTypes.PreviewFrame),
            ("JobProgress", previewQueued.Id, RenderJobTypes.PreviewFrame),
            ("JobCompleted", previewQueued.Id, RenderJobTypes.PreviewFrame),
        };

        Assert.Equal(expected, replayed!.Select(e => (e.Name, e.JobId!.Value, e.JobType!)).ToArray());

        // Every broadcast workspace SignalR event carries the exact same JobType as the replay ring buffer.
        var workspaceBroadcasts = hubContext.Sent
            .Where(s => s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA))
            .Select(s => Assert.IsType<VideoLiveEvent>(s.Args[0]))
            .Select(e => (e.Name, e.JobId!.Value, e.JobType!))
            .ToArray();
        Assert.Equal(expected, workspaceBroadcasts);
    }

    [Fact]
    public async Task CompleteJobAsync_preserves_custom_project_thumbnail_across_long_form_and_re_export_and_adopts_when_null()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 21, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(t0);
        var repo = new InMemoryVideoRepository(clock);
        var brand = new StubBrandBrainStore();
        var renderJobs = new VideoRenderJobService(repo, new VideoGuardrailValidator(brand), clock: clock);

        // 1. Project with pre-existing custom AI thumbnail preserves it on long_form and re_export completion,
        //    while render_jobs.ThumbnailMediaId still stores the worker's preview_frame.
        var (customProject, _) = await SeedValidProjectAsync(repo, WorkspaceA, localProjectPath: "/tmp/geek-video/custom.concat");
        var customThumbnailId = Guid.NewGuid();
        var updateThumb = await repo.UpdateProjectAsync(
            WorkspaceA,
            customProject.Id,
            new UpdateVideoProjectCommand(ExpectedVersion: customProject.Version, ThumbnailMediaId: customThumbnailId));
        Assert.True(updateThumb.IsSuccess, updateThumb.Error);
        Assert.Equal(customThumbnailId, repo.Projects[customProject.Id].ThumbnailMediaId);

        var longFormJob = (await renderJobs.EnqueueLongFormRenderAsync(WorkspaceA, customProject.Id, isDemo: false)).Value!;
        Assert.True((await renderJobs.ClaimJobAsync(longFormJob.Id, "mac-m4")).IsSuccess);
        var workerPreviewThumb1 = Guid.NewGuid();
        var longComplete = await renderJobs.CompleteJobAsync(
            longFormJob.Id,
            new CompleteRenderJobCommand("mac-m4", OutputMediaId: Guid.NewGuid(), ThumbnailMediaId: workerPreviewThumb1, DurationMs: 42_000, LocalProjectPath: "/tmp/geek-video/custom.concat"));
        Assert.True(longComplete.IsSuccess, longComplete.Error);
        Assert.Equal(workerPreviewThumb1, longComplete.Value!.ThumbnailMediaId);
        Assert.Equal(customThumbnailId, repo.Projects[customProject.Id].ThumbnailMediaId);

        var reExportJob = (await renderJobs.EnqueueReExportAsync(WorkspaceA, customProject.Id, isDemo: false)).Value!;
        Assert.True((await renderJobs.ClaimJobAsync(reExportJob.Id, "mac-m4")).IsSuccess);
        var workerPreviewThumb2 = Guid.NewGuid();
        var reExportComplete = await renderJobs.CompleteJobAsync(
            reExportJob.Id,
            new CompleteRenderJobCommand("mac-m4", OutputMediaId: Guid.NewGuid(), ThumbnailMediaId: workerPreviewThumb2, DurationMs: 43_000, LocalProjectPath: "/tmp/geek-video/custom.concat"));
        Assert.True(reExportComplete.IsSuccess, reExportComplete.Error);
        Assert.Equal(workerPreviewThumb2, reExportComplete.Value!.ThumbnailMediaId);
        Assert.Equal(customThumbnailId, repo.Projects[customProject.Id].ThumbnailMediaId);

        // 2. Project with NULL ThumbnailMediaId adopts worker's preview_frame on long_form completion.
        var (nullThumbProject, _) = await SeedValidProjectAsync(repo, WorkspaceA);
        Assert.Null(repo.Projects[nullThumbProject.Id].ThumbnailMediaId);

        var freshJob = (await renderJobs.EnqueueLongFormRenderAsync(WorkspaceA, nullThumbProject.Id, isDemo: false)).Value!;
        Assert.True((await renderJobs.ClaimJobAsync(freshJob.Id, "mac-m4")).IsSuccess);
        var adoptedThumbId = Guid.NewGuid();
        var freshComplete = await renderJobs.CompleteJobAsync(
            freshJob.Id,
            new CompleteRenderJobCommand("mac-m4", OutputMediaId: Guid.NewGuid(), ThumbnailMediaId: adoptedThumbId, DurationMs: 30_000));
        Assert.True(freshComplete.IsSuccess, freshComplete.Error);
        Assert.Equal(adoptedThumbId, freshComplete.Value!.ThumbnailMediaId);
        Assert.Equal(adoptedThumbId, repo.Projects[nullThumbProject.Id].ThumbnailMediaId);
    }
}
