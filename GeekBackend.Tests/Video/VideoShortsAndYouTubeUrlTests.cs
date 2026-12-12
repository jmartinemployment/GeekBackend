using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GeekAPI;
using GeekAPI.Auth;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Controllers.Video;
using GeekAPI.Controllers.Video.Hubs;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Publishing.Queues;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Scheduling;
using GeekAPI.Services.Social.YouTube;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Video;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Middleware;
using GeekBackend.Tests.Repurposing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using GeekRepository.Controllers.Video;
using GeekRepository.Data;
using GeekRepository.Infrastructure.Video;
using static GeekBackend.Tests.Repurposing.PublisherTestKit;

namespace GeekBackend.Tests.Video;

[Collection(ApiKeyEnvironmentCollection.Name)]
public sealed class VideoShortsAndYouTubeUrlTests
{
    private static readonly Guid OwnerUser = Guid.Parse("11111111-0000-0000-0000-000000000601");
    private static readonly Guid EditorUser = Guid.Parse("22222222-0000-0000-0000-000000000602");
    private static readonly Guid ReviewerUser = Guid.Parse("33333333-0000-0000-0000-000000000603");
    private static readonly Guid ClientGuestUser = Guid.Parse("44444444-0000-0000-0000-000000000604");
    private static readonly Guid DemoUser = Guid.Parse("55555555-0000-0000-0000-000000000605");
    private static readonly Guid OtherUser = Guid.Parse("66666666-0000-0000-0000-000000000606");

    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000060a");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-0000-0000-0000-00000000060b");
    private static readonly Guid WorkspaceDemo = Guid.Parse("dddddddd-0000-0000-0000-00000000060d");
    private static readonly Guid BrandProfileA = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000060e");

    private static readonly Guid LongFormMediaId = Guid.Parse("10101010-0000-0000-0000-000000000001");
    private static readonly Guid ProjectThumbMediaId = Guid.Parse("20202020-0000-0000-0000-000000000002");
    private static readonly Guid ShortVideoMediaId = Guid.Parse("30303030-0000-0000-0000-000000000003");
    private static readonly Guid ShortThumbMediaId = Guid.Parse("40404040-0000-0000-0000-000000000004");

    private static ClaimsPrincipal Principal(Guid userId, string scope = VideoAuthConstants.ManageScope, string? email = null)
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
        public static readonly Workspace BetaWs = new(WorkspaceB, OtherUser, "Beta Studio", 10_000_000_000, DateTimeOffset.UnixEpoch, false);
        public static readonly Workspace DemoWs = new(WorkspaceDemo, DemoUser, "Demo Studio", StoreLimits.DefaultStorageQuotaBytes, DateTimeOffset.UnixEpoch, true);

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerUserId switch
            {
                _ when ownerUserId == OwnerUser => Result<Workspace>.Success(AlphaWs),
                _ when ownerUserId == OtherUser => Result<Workspace>.Success(BetaWs),
                _ when ownerUserId == DemoUser => Result<Workspace>.Success(DemoWs),
                _ => Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound),
            });

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            if (userId == OwnerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == EditorUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, EditorUser, WorkspaceRoles.Editor, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == ReviewerUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ReviewerUser, WorkspaceRoles.Reviewer, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == ClientGuestUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(AlphaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ClientGuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UnixEpoch))));
            if (userId == OtherUser)
                return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(BetaWs, new WorkspaceMember(Guid.NewGuid(), WorkspaceB, OtherUser, WorkspaceRoles.Owner, OtherUser, DateTimeOffset.UnixEpoch))));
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
        public Result<BrandProfile>? ProfileFailure { get; set; }
        public Result<IReadOnlyList<BrandPolicyRule>>? RulesFailure { get; set; }

        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(ProfileFailure ?? (Profile is not null && Profile.WorkspaceId == workspaceId
                ? Result<BrandProfile>.Success(Profile)
                : Result<BrandProfile>.Failure("No profile.", StoreFailureCodes.NotFound)));

        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(RulesFailure ?? Result<IReadOnlyList<BrandPolicyRule>>.Success(
                Rules.Where(r => r.WorkspaceId == workspaceId && (!activeOnly || r.IsActive)).ToList()));

        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class InMemoryVideoRepository(FakeTimeProvider clock) : IVideoRepositoryClient
    {
        public Dictionary<Guid, TenantBrandDto> Brands { get; } = new();
        public Dictionary<Guid, VideoProjectDto> Projects { get; } = new();
        public Dictionary<Guid, VideoStoryboardDto> Storyboards { get; } = new();
        public Dictionary<Guid, VideoShortDto> Shorts { get; } = new();
        public Dictionary<Guid, RenderJobDto> Jobs { get; } = new();

        public Task<Result<TenantBrandDto>> GetBrandAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Brands.TryGetValue(workspaceId, out var brand)
                ? Result<TenantBrandDto>.Success(brand)
                : Result<TenantBrandDto>.Failure("Not found.", VideoFailureCodes.NotFound));

        public Task<Result<TenantBrandDto>> UpsertBrandAsync(Guid workspaceId, UpsertTenantBrandCommand command, CancellationToken ct = default)
        {
            var dto = new TenantBrandDto(
                workspaceId, command.Slug, VideoBrandRules.CanonicalHost(command.CustomDomain), command.AppName,
                command.LogoMediaId, command.FaviconMediaId, command.WatermarkMediaId,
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
            if (!Projects.TryGetValue(projectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));
            if (project.Version != command.ExpectedVersion)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Project version mismatch.", VideoFailureCodes.Conflict));
            var updated = project with
            {
                SourceTitle = command.SourceTitle ?? project.SourceTitle,
                SourceUrl = command.SourceUrl ?? project.SourceUrl,
                ContentAngle = command.ContentAngle ?? project.ContentAngle,
                Status = command.Status ?? project.Status,
                LongFormMediaId = command.LongFormMediaId ?? project.LongFormMediaId,
                ThumbnailMediaId = command.ThumbnailMediaId ?? project.ThumbnailMediaId,
                DurationMs = command.DurationMs ?? project.DurationMs,
                LocalProjectPath = command.LocalProjectPath ?? project.LocalProjectPath,
                YouTubeDraftId = command.YouTubeDraftId ?? project.YouTubeDraftId,
                YouTubePostId = command.YouTubePostId ?? project.YouTubePostId,
                YouTubeUrl = command.YouTubeUrl ?? project.YouTubeUrl,
                Version = project.Version + 1,
                UpdatedAt = clock.GetUtcNow(),
            };
            Projects[projectId] = updated;
            return Task.FromResult(Result<VideoProjectDto>.Success(updated));
        }

        public Task<Result<VideoProjectDto>> SetProjectYouTubeAsync(Guid workspaceId, Guid projectId, SetVideoProjectYouTubeCommand command, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoProjectDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));
            var updated = project with
            {
                YouTubeDraftId = command.YouTubeDraftId ?? project.YouTubeDraftId,
                YouTubePostId = command.YouTubePostId ?? project.YouTubePostId,
                YouTubeUrl = command.YouTubeUrl ?? project.YouTubeUrl,
                Version = project.Version + 1,
                UpdatedAt = clock.GetUtcNow(),
            };
            Projects[projectId] = updated;
            return Task.FromResult(Result<VideoProjectDto>.Success(updated));
        }

        public Task<Result<bool>> DeleteProjectAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<bool>.Failure("Video project not found.", VideoFailureCodes.NotFound));
            Projects.Remove(projectId);
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<VideoStoryboardDto>> GetStoryboardAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default) =>
            Task.FromResult(Storyboards.TryGetValue(projectId, out var sb) && sb.WorkspaceId == workspaceId
                ? Result<VideoStoryboardDto>.Success(sb)
                : Result<VideoStoryboardDto>.Failure("Storyboard not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoStoryboardDto>> UpsertStoryboardAsync(Guid workspaceId, Guid projectId, UpsertVideoStoryboardCommand command, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoStoryboardDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));
            var now = clock.GetUtcNow();
            var dto = new VideoStoryboardDto(
                Guid.NewGuid(), workspaceId, projectId, command.Title, command.Description,
                command.Tags ?? [], command.VoiceId ?? VideoBrandRules.DefaultVoiceId,
                command.CanvasColor ?? VideoBrandRules.DefaultCanvasColor,
                command.AspectRatio ?? VideoAspectRatios.Landscape16x9,
                command.Fps ?? VideoBrandRules.DefaultFps,
                command.Scenes ?? [],
                command.GuardrailReport ?? GuardrailReportDto.Empty,
                1, now);
            Storyboards[projectId] = dto;
            return Task.FromResult(Result<VideoStoryboardDto>.Success(dto));
        }

        public Task<Result<IReadOnlyList<VideoShortDto>>> ListShortsAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<IReadOnlyList<VideoShortDto>>.Failure("Video project not found.", VideoFailureCodes.NotFound));
            var list = Shorts.Values
                .Where(s => s.WorkspaceId == workspaceId && s.VideoProjectId == projectId)
                .OrderBy(s => s.CreatedAt).ThenBy(s => s.Id)
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<VideoShortDto>>.Success(list));
        }

        public Task<Result<VideoShortDto>> GetShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default) =>
            Task.FromResult(Shorts.TryGetValue(shortId, out var s) && s.WorkspaceId == workspaceId && s.VideoProjectId == projectId
                ? Result<VideoShortDto>.Success(s)
                : Result<VideoShortDto>.Failure("Video Short not found.", VideoFailureCodes.NotFound));

        public Task<Result<VideoShortDto>> CreateShortAsync(Guid workspaceId, Guid projectId, CreateVideoShortCommand command, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(projectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<VideoShortDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));
            var now = clock.GetUtcNow();
            var dto = new VideoShortDto(
                Guid.NewGuid(), workspaceId, projectId, command.Title.Trim(), command.HookText.Trim(),
                command.SourceMode, command.SceneIds ?? [], command.StartMs, command.EndMs,
                command.CropMode, command.CaptionStyle, command.CtaText,
                null, null, null, VideoShortStatuses.Planned, now, now);
            Shorts[dto.Id] = dto;
            return Task.FromResult(Result<VideoShortDto>.Success(dto));
        }

        public Task<Result<VideoShortDto>> UpdateShortAsync(Guid workspaceId, Guid projectId, Guid shortId, UpdateVideoShortCommand command, CancellationToken ct = default)
        {
            if (!Shorts.TryGetValue(shortId, out var s) || s.WorkspaceId != workspaceId || s.VideoProjectId != projectId)
                return Task.FromResult(Result<VideoShortDto>.Failure("Video Short not found.", VideoFailureCodes.NotFound));
            if (command.ExpectedUpdatedAt is { } expected && s.UpdatedAt != expected)
                return Task.FromResult(Result<VideoShortDto>.Failure("Short version mismatch.", VideoFailureCodes.Conflict));
            var nextUpdated = clock.GetUtcNow();
            if (nextUpdated <= s.UpdatedAt) nextUpdated = s.UpdatedAt.AddTicks(10);
            var updated = s with
            {
                Title = command.Title?.Trim() ?? s.Title,
                HookText = command.HookText?.Trim() ?? s.HookText,
                SceneIds = command.SceneIds ?? s.SceneIds,
                StartMs = command.StartMs ?? s.StartMs,
                EndMs = command.EndMs ?? s.EndMs,
                CropMode = command.CropMode ?? s.CropMode,
                CaptionStyle = command.CaptionStyle ?? s.CaptionStyle,
                CtaText = command.CtaText ?? s.CtaText,
                Status = command.Status ?? s.Status,
                UpdatedAt = nextUpdated,
            };
            Shorts[shortId] = updated;
            return Task.FromResult(Result<VideoShortDto>.Success(updated));
        }

        public Task<Result<bool>> DeleteShortAsync(Guid workspaceId, Guid projectId, Guid shortId, CancellationToken ct = default)
        {
            if (!Shorts.TryGetValue(shortId, out var s) || s.WorkspaceId != workspaceId || s.VideoProjectId != projectId)
                return Task.FromResult(Result<bool>.Failure("Video Short not found.", VideoFailureCodes.NotFound));
            Shorts.Remove(shortId);
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<RenderJobDto>> EnqueueRenderJobAsync(Guid workspaceId, EnqueueRenderJobCommand command, CancellationToken ct = default)
        {
            if (!Projects.TryGetValue(command.VideoProjectId, out var project) || project.WorkspaceId != workspaceId)
                return Task.FromResult(Result<RenderJobDto>.Failure("Video project not found.", VideoFailureCodes.NotFound));
            var now = clock.GetUtcNow();
            var id = command.JobId ?? Guid.NewGuid();
            var job = new RenderJobDto(
                id, workspaceId, command.VideoProjectId, command.VideoShortId, command.JobType,
                command.RenderSpec, RenderJobStatuses.Queued, 0, null, null, command.LocalProjectPath,
                null, null, null, now, now, null);
            Jobs[id] = job;
            if (command.VideoShortId is { } sid && Shorts.TryGetValue(sid, out var s))
                Shorts[sid] = s with { Status = VideoShortStatuses.Queued, UpdatedAt = now };
            return Task.FromResult(Result<RenderJobDto>.Success(job));
        }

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

    private sealed class InMemoryDraftStore(FakeTimeProvider clock) : IAgentRunDraftStore
    {
        public Dictionary<Guid, AgentRunDraft> Drafts { get; } = new();

        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success(
                Drafts.Values.Where(d => d.WorkspaceId == workspaceId).OrderByDescending(d => d.CreatedAt).Take(limit).ToList()));

        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Drafts.TryGetValue(draftId, out var d) && d.WorkspaceId == workspaceId
                ? Result<AgentRunDraft>.Success(d)
                : Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));

        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default)
        {
            if (!Drafts.TryGetValue(draftId, out var current) || current.WorkspaceId != workspaceId)
                return Task.FromResult(Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));
            var updated = current with
            {
                Title = command.Title,
                BodyText = command.BodyText,
                ValidationReport = command.ValidationReport ?? current.ValidationReport,
                ValidationContentHash = command.ValidationContentHash ?? current.ValidationContentHash,
                RenderPreflightJson = command.RenderPreflightJson ?? current.RenderPreflightJson,
                UpdatedAt = clock.GetUtcNow(),
            };
            Drafts[draftId] = updated;
            return Task.FromResult(Result<AgentRunDraft>.Success(updated));
        }

        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default)
        {
            if (!Drafts.TryGetValue(draftId, out var current) || current.WorkspaceId != workspaceId)
                return Task.FromResult(Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));
            Drafts.Remove(draftId);
            return Task.FromResult(Result<AgentRunDraft>.Success(current));
        }

        public Task<Result<AgentRunDraft>> CreateStandaloneAsync(Guid workspaceId, CreateStandaloneDraftCommand command, CancellationToken ct = default)
        {
            var now = clock.GetUtcNow();
            var draft = new AgentRunDraft(
                Guid.NewGuid(), workspaceId, null, AgentRunDraftMethods.Repurpose,
                command.Platform, command.PostType, command.Title, command.BodyText,
                command.MediaId, null, command.Hashtags, now, now,
                LinkUrl: command.LinkUrl,
                Graphic: command.Graphic,
                ReviewState: command.ReviewState,
                ReviewedAt: command.ReviewState == DraftReviewStates.Approved ? now : null,
                ValidationReport: command.ValidationReport,
                ValidationContentHash: command.ValidationContentHash,
                RenderPreflightJson: command.RenderPreflightJson,
                SourceVideoProjectId: command.SourceVideoProjectId,
                AwaitingYouTubeUrl: command.AwaitingYouTubeUrl);
            Drafts[draft.Id] = draft;
            return Task.FromResult(Result<AgentRunDraft>.Success(draft));
        }

        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListByVideoProjectAsync(Guid workspaceId, Guid videoProjectId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success(
                Drafts.Values.Where(d => d.WorkspaceId == workspaceId && d.SourceVideoProjectId == videoProjectId).ToList()));

        public Task<Result<AgentRunDraft>> ResolveVideoYouTubeUrlAsync(Guid workspaceId, Guid draftId, ResolveDraftYouTubeUrlCommand command, CancellationToken ct = default)
        {
            if (!Drafts.TryGetValue(draftId, out var current) || current.WorkspaceId != workspaceId)
                return Task.FromResult(Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));
            var updated = current with
            {
                BodyText = command.BodyText ?? current.BodyText,
                LinkUrl = command.LinkUrl ?? current.LinkUrl,
                RenderPreflightJson = command.RenderPreflightJson ?? current.RenderPreflightJson,
                ValidationReport = command.ValidationReport ?? current.ValidationReport,
                ValidationContentHash = command.ValidationContentHash ?? current.ValidationContentHash,
                AwaitingYouTubeUrl = command.AwaitingYouTubeUrl,
                UpdatedAt = clock.GetUtcNow(),
            };
            Drafts[draftId] = updated;
            return Task.FromResult(Result<AgentRunDraft>.Success(updated));
        }
    }

    private sealed class InMemoryPostStore(FakeTimeProvider clock) : IPostStore
    {
        public List<Post> Posts { get; } = [];
        public List<NewPostCommand> Commands { get; } = [];

        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Post>>.Success(
                Posts.Where(p => p.WorkspaceId == workspaceId && (status is null || p.Status == status)).Take(limit).ToList()));

        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default)
        {
            var found = Posts.FirstOrDefault(p => p.WorkspaceId == workspaceId && p.Id == postId);
            return Task.FromResult(found is null
                ? Result<Post>.Failure("No post has that id.", StoreFailureCodes.NotFound)
                : Result<Post>.Success(found));
        }

        public Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default)
        {
            Commands.Add(command);
            var now = clock.GetUtcNow();
            var post = new Post(
                Guid.NewGuid(), workspaceId, command.DraftId, command.Platform, command.PostType,
                command.Title, command.BodyText, command.MediaId, command.CarouselSlides, command.Hashtags,
                PostStatuses.Scheduled, command.ScheduledFor, null, null, now, now, command.AccountId,
                YouTubePrivacy: command.YouTube?.Privacy,
                YouTubeMadeForKids: command.YouTube?.MadeForKids,
                YouTubeAlteredContent: command.YouTube?.AlteredContent,
                LinkUrl: command.LinkUrl,
                FirstCommentText: command.FirstCommentText,
                UtmParamsJson: command.UtmParamsJson,
                ValidationContentHash: command.ValidationContentHash,
                MediaPreflightJson: command.MediaPreflightJson);
            Posts.Add(post);
            return Task.FromResult(Result<Post>.Success(post));
        }

        public Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubPublishSchedule : IPublishSchedule
    {
        public List<SenderPost> Watched { get; } = [];
        public bool Sends(string network, string postType) => true;
        public bool NeedsPreparation(string network, string postType) =>
            postType == PostTypes.ShortVideo && network is PostPlatforms.Instagram or PostPlatforms.Facebook;
        public void Watch(SenderPost post) => Watched.Add(post);
        public void Forget(Guid heldPostId) { }
    }

    private sealed class RecordingPublishingNotifier : IPublishingNotifier
    {
        public List<(Guid WorkspaceId, Guid PostId, string Status)> PostUpdates { get; } = [];
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct)
        {
            PostUpdates.Add((workspaceId, postId, status));
            return Task.CompletedTask;
        }
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class RecordingAgentNotifier : IAgentRunNotifier
    {
        public List<Guid> DraftUpdates { get; } = [];
        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepSeq, CancellationToken ct) => Task.CompletedTask;
        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;
        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct) => Task.CompletedTask;
        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct)
        {
            DraftUpdates.Add(draftId);
            return Task.CompletedTask;
        }
        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Harness
    {
        public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 12, 0, 0, TimeSpan.Zero));
        public InMemoryVideoRepository Repo { get; }
        public InMemoryDraftStore Drafts { get; }
        public InMemoryPostStore Posts { get; }
        public StubWorkspaceStore Workspaces { get; } = new();
        public StubBrandBrainStore Brand { get; } = new();
        public RecordingHubContext Hub { get; } = new();
        public VideoLiveEvents LiveEvents { get; }
        public VideoRenderJobService RenderService { get; }
        public VideoShortsService ShortsService { get; }
        public DraftPosts DraftPosts { get; }
        public StubPublishSchedule PublishSchedule { get; } = new();
        public RecordingPublishingNotifier PublishingNotifier { get; } = new();
        public RecordingAgentNotifier AgentNotifier { get; } = new();

        public Harness()
        {
            Repo = new InMemoryVideoRepository(Clock);
            Drafts = new InMemoryDraftStore(Clock);
            Posts = new InMemoryPostStore(Clock);
            LiveEvents = new VideoLiveEvents(Hub);
            var guardrail = new VideoGuardrailValidator(Brand);
            RenderService = new VideoRenderJobService(Repo, guardrail, LiveEvents, workspaces: Workspaces, clock: Clock);
            ShortsService = new VideoShortsService(
                Repo,
                Drafts,
                RenderService,
                guardrail,
                new DraftCopyValidator(Brand),
                Brand,
                LiveEvents,
                AgentNotifier,
                Clock);
            DraftPosts = new DraftPosts(
                Posts,
                PublishSchedule,
                PublishingNotifier,
                new AccountAds(new PlatformTestKit.AccountStore(Clock), null!, null!, null!),
                Brand,
                Clock);
        }

        public VideoProjectsController ProjectsController(Guid userId, string? bodyJson = null, string? email = null)
        {
            var httpContext = new DefaultHttpContext
            {
                User = Principal(userId, email: email),
            };
            if (bodyJson is not null)
            {
                var bytes = Encoding.UTF8.GetBytes(bodyJson);
                httpContext.Request.Body = new MemoryStream(bytes);
                httpContext.Request.ContentType = "application/json";
                httpContext.Request.ContentLength = bytes.Length;
            }
            return new VideoProjectsController(
                Repo,
                Workspaces,
                Brand,
                Workspaces,
                LiveEvents,
                renderJobService: RenderService,
                shortsService: ShortsService)
            {
                ControllerContext = new ControllerContext { HttpContext = httpContext },
            };
        }

        public PostsController PublishingPostsController(Guid userId) =>
            new(Workspaces, Drafts, Posts, PublishSchedule, PublishingNotifier,
                new StubMediaStaging(), new StubPostRelease(), DraftPosts, Workspaces)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext { User = Principal(userId, PublishingAuthConstants.ManageScope) },
                },
            };

        public (VideoProjectDto Project, VideoStoryboardDto Storyboard) SeedProjectWithStoryboard(
            Guid? workspaceId = null,
            Guid? longFormMediaId = null,
            Guid? thumbnailMediaId = null,
            string? youTubeUrl = null,
            bool isDemo = false)
        {
            var ws = workspaceId ?? WorkspaceA;
            var now = Clock.GetUtcNow();
            var project = new VideoProjectDto(
                Guid.NewGuid(), ws, VideoSourceTypes.SitePage, null, "page-zapier",
                "https://geekatyourspot.com/tools/marketing/zapier", "Zapier Automation",
                VideoContentAngles.ToolOverview,
                isDemo ? VideoProjectStatuses.DemoPreviewOnly : (longFormMediaId is not null ? VideoProjectStatuses.Rendered : VideoProjectStatuses.StoryboardReady),
                1, longFormMediaId, thumbnailMediaId, longFormMediaId is not null ? 180_000 : null,
                longFormMediaId is not null ? "/Users/jeffmartin/Concat/zapier" : null,
                null, null, youTubeUrl, OwnerUser, now, now);
            Repo.Projects[project.Id] = project;

            var storyboard = new VideoStoryboardDto(
                Guid.NewGuid(), ws, project.Id,
                "Zapier Automation Guide for Small Businesses",
                "Step by step walkthrough of Zapier workflow triggers for small businesses.",
                ["zapier", "automation", "smallbusiness"],
                VideoBrandRules.DefaultVoiceId,
                VideoBrandRules.DefaultCanvasColor,
                VideoAspectRatios.Landscape16x9,
                VideoBrandRules.DefaultFps,
                [
                    new VideoSceneDto("scene-1", "Intro", "Meet Zapier for small businesses.", VideoVisualPresets.LogoIntro, ShortCandidate: false),
                    new VideoSceneDto("scene-2", "Trigger Setup", "Connect your CRM to automated alerts in minutes.", VideoVisualPresets.MascotExplainer, TitleOverlay: "Automate Lead Alerts", ShortCandidate: true, ShortHookHint: "Stop losing leads between forms."),
                    new VideoSceneDto("scene-3", "Action Flow", "Route every qualified lead directly into your pipeline.", VideoVisualPresets.FeatureCallout, TitleOverlay: "Instant Lead Routing", ShortCandidate: true, ShortHookHint: "Route leads in seconds."),
                    new VideoSceneDto("scene-4", "Pricing Check", "Compare starter tiers side by side before committing.", VideoVisualPresets.ComparisonCard, ShortCandidate: false),
                    new VideoSceneDto("scene-5", "Single Highlight", "Sync invoices cleanly without manual copy and paste.", VideoVisualPresets.MascotExplainer, TitleOverlay: "Zero Manual Entry", ShortCandidate: true, ShortHookHint: "Save hours on invoicing."),
                    new VideoSceneDto("scene-6", "Outro", "Get Your Free AI Assessment at geekatyourspot.com.", VideoVisualPresets.CtaOutro, ShortCandidate: false),
                ],
                GuardrailReportDto.Empty,
                1,
                now);
            Repo.Storyboards[project.Id] = storyboard;
            return (project, storyboard);
        }
    }

    private sealed class StubMediaStaging : IMediaStaging
    {
        public Task<MediaStagingOutcome> ClearIfDoneAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
            Task.FromResult(MediaStagingOutcome.Kept);
    }

    private sealed class StubPostRelease : IPostRelease
    {
        public Task<Result<Post>> ReleaseAsync(Post post) => throw new NotSupportedException();
    }

    [Fact]
    public async Task PlanShorts_and_render_short_create_native_scenes_9x16_shorts_with_scenePadMs_300_and_never_crop_16x9()
    {
        var h = new Harness();
        var (project, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId);
        var controller = h.ProjectsController(OwnerUser);

        var plannedRes = Assert.IsType<OkObjectResult>(await controller.PlanShorts(project.Id, CancellationToken.None));
        var planned = Assert.IsType<PlannedShortsResult>(plannedRes.Value);

        Assert.Equal(VideoBrandRules.DefaultScenePadMs, planned.ScenePadMs);
        Assert.Equal(300, planned.ScenePadMs);
        Assert.Equal(VideoAspectRatios.Vertical9x16, planned.AspectRatio);
        Assert.Equal(2, planned.Shorts.Count);

        // First contiguous run: scene-2 + scene-3; second contiguous run: scene-5.
        Assert.Equal(VideoShortSourceModes.NativeScenes, planned.Shorts[0].SourceMode);
        Assert.Equal(VideoShortCropModes.NativeVertical, planned.Shorts[0].CropMode);
        Assert.Equal(["scene-2", "scene-3"], planned.Shorts[0].SceneIds);
        Assert.Null(planned.Shorts[0].StartMs);
        Assert.Null(planned.Shorts[0].EndMs);
        Assert.Equal("Stop losing leads between forms.", planned.Shorts[0].HookText);

        Assert.Equal(VideoShortSourceModes.NativeScenes, planned.Shorts[1].SourceMode);
        Assert.Equal(["scene-5"], planned.Shorts[1].SceneIds);
        Assert.Equal("Save hours on invoicing.", planned.Shorts[1].HookText);

        // Live events published for planned Shorts.
        Assert.Contains(h.Hub.Sent, s => s.Method == "ShortsPlanned" && s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA));

        // Rendering the planned Short compiles native 1080x1920 9:16 RenderSpec with scenePadMs = 300 and queues RenderJobQueued.
        var renderController = h.ProjectsController(OwnerUser, "{}");
        var renderRes = Assert.IsType<CreatedResult>(await renderController.RenderShort(project.Id, planned.Shorts[0].Id, ct: CancellationToken.None));
        var job = Assert.IsType<RenderJobDto>(renderRes.Value);
        Assert.Equal(RenderJobTypes.ShortRepurpose, job.JobType);
        Assert.Equal(planned.Shorts[0].Id, job.VideoShortId);
        Assert.Equal(VideoAspectRatios.Vertical9x16, job.RenderSpec.AspectRatio);
        Assert.Equal("1080x1920", job.RenderSpec.Resolution);
        Assert.Equal(300, job.RenderSpec.ScenePadMs);
        Assert.Null(job.RenderSpec.SourceMediaId);
        Assert.Equal(["scene-2", "scene-3"], job.RenderSpec.Scenes!.Select(s => s.SceneId).ToArray());
        Assert.Contains(h.Hub.Sent, s => s.Method == "RenderJobQueued" && s.Group == VideoLiveEvents.WorkersGroup);

        // Demo workspace Short render is refused with 403 demo_preview_only and queues zero jobs.
        var (demoProject, _) = h.SeedProjectWithStoryboard(workspaceId: WorkspaceDemo, isDemo: true);
        var demoShort = (await h.Repo.CreateShortAsync(WorkspaceDemo, demoProject.Id, new CreateVideoShortCommand("Demo Short", SceneIds: ["scene-2"]))).Value!;
        var demoRender = Assert.IsType<ObjectResult>(await h.ProjectsController(DemoUser).RenderShort(demoProject.Id, demoShort.Id, ct: CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoRender.StatusCode);
        Assert.DoesNotContain(h.Repo.Jobs.Values, j => j.WorkspaceId == WorkspaceDemo);
    }

    [Fact]
    public async Task Shorts_crud_checks_rbac_before_validation_enforces_409_concurrency_and_blocks_cross_tenant()
    {
        var h = new Harness();
        var (project, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId);
        var planned = (await h.ShortsService.PlanShortsAsync(WorkspaceA, project.Id)).Value!;
        var target = planned.Shorts[0];

        // ClientGuest and Reviewer fail RBAC BEFORE Guid.Empty or body validation.
        var guestPatch = Assert.IsType<ObjectResult>(await h.ProjectsController(ClientGuestUser).UpdateShort(Guid.Empty, Guid.Empty, null, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestPatch.StatusCode);
        var reviewerPlan = Assert.IsType<ObjectResult>(await h.ProjectsController(ReviewerUser).PlanShorts(Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, reviewerPlan.StatusCode);
        var guestDelete = Assert.IsType<ObjectResult>(await h.ProjectsController(ClientGuestUser).DeleteShort(Guid.Empty, Guid.Empty, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, guestDelete.StatusCode);

        // Cross-tenant GET/PATCH/DELETE returns 404.
        var foreignList = Assert.IsType<ObjectResult>(await h.ProjectsController(OtherUser).ListShorts(project.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status404NotFound, foreignList.StatusCode);

        // Update with matching concurrency token succeeds, advances UpdatedAt, and stale token returns 409 without overwriting.
        var okPatch = Assert.IsType<OkObjectResult>(await h.ProjectsController(EditorUser).UpdateShort(
            project.Id,
            target.Id,
            new VideoProjectsController.UpdateShortRequest(
                Title: "Updated Crisp Hook",
                ExpectedVersion: target.UpdatedAt.ToString("O")),
            CancellationToken.None));
        var updated = Assert.IsType<VideoShortDto>(okPatch.Value);
        Assert.Equal("Updated Crisp Hook", updated.Title);

        var stalePatch = Assert.IsType<ObjectResult>(await h.ProjectsController(EditorUser).UpdateShort(
            project.Id,
            target.Id,
            new VideoProjectsController.UpdateShortRequest(
                Title: "Stale Overwrite",
                ExpectedVersion: target.UpdatedAt.ToString("O")),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, stalePatch.StatusCode);
        Assert.Equal("Updated Crisp Hook", h.Repo.Shorts[target.Id].Title);

        // Guardrail violation (em dash) is refused on Short update.
        var dashPatch = Assert.IsType<ObjectResult>(await h.ProjectsController(EditorUser).UpdateShort(
            project.Id,
            target.Id,
            new VideoProjectsController.UpdateShortRequest(HookText: "Automate everything \u2014 today!"),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, dashPatch.StatusCode);

        // EF Core Repo controller also enforces ExpectedUpdatedAt -> 409.
        var dbName = Guid.NewGuid().ToString("N");
        var dbOpts = new DbContextOptionsBuilder<VideoDbContext>().UseInMemoryDatabase(dbName).Options;
        await using (var db = new VideoDbContext(dbOpts, VideoTenant.For(WorkspaceA)))
        {
            var repoCtl = new VideoProjectsRepoController(db, VideoTenant.For(WorkspaceA));
            var createdProj = Assert.IsType<CreatedResult>(await repoCtl.CreateProject(new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Repo Project"), CancellationToken.None));
            var projDto = Assert.IsType<VideoProjectDto>(createdProj.Value);
            var createdShort = Assert.IsType<CreatedResult>(await repoCtl.CreateShort(projDto.Id, new CreateVideoShortCommand("Repo Short"), CancellationToken.None));
            var shortDto = Assert.IsType<VideoShortDto>(createdShort.Value);

            var firstRepoPatch = Assert.IsType<OkObjectResult>(await repoCtl.UpdateShort(projDto.Id, shortDto.Id,
                new UpdateVideoShortCommand(Title: "First Edit", ExpectedUpdatedAt: shortDto.UpdatedAt), CancellationToken.None));
            var updatedShortDto = Assert.IsType<VideoShortDto>(firstRepoPatch.Value);
            Assert.True(updatedShortDto.UpdatedAt > shortDto.UpdatedAt);

            var staleRepoPatch = Assert.IsType<ConflictObjectResult>(await repoCtl.UpdateShort(projDto.Id, shortDto.Id,
                new UpdateVideoShortCommand(Title: "Stale Edit", ExpectedUpdatedAt: shortDto.UpdatedAt), CancellationToken.None));
            Assert.Equal(StatusCodes.Status409Conflict, staleRepoPatch.StatusCode);
        }

        // Delete removes Short and publishes ShortRemoved.
        var deletedRes = Assert.IsType<OkObjectResult>(await h.ProjectsController(OwnerUser).DeleteShort(project.Id, target.Id, CancellationToken.None));
        Assert.True((bool)deletedRes.Value!);
        Assert.False(h.Repo.Shorts.ContainsKey(target.Id));
        Assert.Contains(h.Hub.Sent, s => s.Method == "ShortRemoved" && s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA));
    }

    [Fact]
    public async Task CreateYouTubeDraft_enforces_demo_media_and_explicit_youtube_answers_without_defaults()
    {
        var h = new Harness();

        // Missing LongFormMediaId -> 409 Conflict.
        var (unrenderedProject, _) = h.SeedProjectWithStoryboard(longFormMediaId: null);
        var noMediaRes = Assert.IsType<ObjectResult>(await h.ProjectsController(OwnerUser).CreateYouTubeDraft(
            unrenderedProject.Id,
            new VideoProjectsController.CreateYouTubeDraftHttpRequest(Privacy: YouTubePrivacies.Unlisted, MadeForKids: false, AlteredContent: false),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, noMediaRes.StatusCode);

        // Demo workspace -> 403 demo_preview_only.
        var (demoProject, _) = h.SeedProjectWithStoryboard(workspaceId: WorkspaceDemo, longFormMediaId: LongFormMediaId, isDemo: true);
        var demoRes = Assert.IsType<ObjectResult>(await h.ProjectsController(DemoUser).CreateYouTubeDraft(
            demoProject.Id,
            new VideoProjectsController.CreateYouTubeDraftHttpRequest(Privacy: YouTubePrivacies.Private, MadeForKids: false, AlteredContent: false),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoRes.StatusCode);

        // Missing any of the 3 explicit YouTube answers -> 400 invalid_request (never defaulted).
        var (project, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId);
        foreach (var bad in new[]
        {
            new VideoProjectsController.CreateYouTubeDraftHttpRequest(Privacy: null, MadeForKids: false, AlteredContent: false),
            new VideoProjectsController.CreateYouTubeDraftHttpRequest(Privacy: YouTubePrivacies.Unlisted, MadeForKids: null, AlteredContent: false),
            new VideoProjectsController.CreateYouTubeDraftHttpRequest(Privacy: YouTubePrivacies.Unlisted, MadeForKids: false, AlteredContent: null),
        })
        {
            var missingAns = Assert.IsType<ObjectResult>(await h.ProjectsController(OwnerUser).CreateYouTubeDraft(project.Id, bad, CancellationToken.None));
            Assert.Equal(StatusCodes.Status400BadRequest, missingAns.StatusCode);
        }

        // Valid request creates youtube + video_long_form draft and records project.YouTubeDraftId.
        var createdRes = Assert.IsType<CreatedResult>(await h.ProjectsController(OwnerUser).CreateYouTubeDraft(
            project.Id,
            new VideoProjectsController.CreateYouTubeDraftHttpRequest(
                Privacy: YouTubePrivacies.Unlisted,
                MadeForKids: false,
                AlteredContent: false),
            CancellationToken.None));
        var draft = Assert.IsType<AgentRunDraft>(createdRes.Value);
        Assert.Equal(PostPlatforms.YouTube, draft.Platform);
        Assert.Equal(PostTypes.VideoLongForm, draft.PostType);
        Assert.Equal(LongFormMediaId, draft.MediaId);
        Assert.Equal(project.Id, draft.SourceVideoProjectId);
        Assert.False(draft.AwaitingYouTubeUrl);
        Assert.Equal(draft.Id, h.Repo.Projects[project.Id].YouTubeDraftId);
        Assert.NotNull(draft.RenderPreflightJson);
        Assert.Equal(ProjectThumbMediaId.ToString("D"), draft.RenderPreflightJson!.Value.GetProperty("thumbnailMediaId").GetString());
        Assert.Equal(YouTubePrivacies.Unlisted, draft.RenderPreflightJson.Value.GetProperty("youtubePrivacy").GetString());
        Assert.False(draft.RenderPreflightJson.Value.GetProperty("youtubeMadeForKids").GetBoolean());
        Assert.False(draft.RenderPreflightJson.Value.GetProperty("youtubeAlteredContent").GetBoolean());

        // Scheduling the YouTube long-form draft reuses its explicit settings & thumbnail preflight cleanly.
        var ytScheduled = Assert.IsType<OkObjectResult>(await h.PublishingPostsController(OwnerUser).Schedule(
            new PostsController.SchedulePostRequest(draft.Id, Guid.NewGuid(), h.Clock.GetUtcNow().AddHours(1)),
            CancellationToken.None));
        var ytPost = Assert.IsType<Post>(ytScheduled.Value);
        Assert.Equal(YouTubePrivacies.Unlisted, ytPost.YouTubePrivacy);
        Assert.False(ytPost.YouTubeMadeForKids);
        Assert.False(ytPost.YouTubeAlteredContent);
        Assert.Equal(ProjectThumbMediaId.ToString("D"), ytPost.MediaPreflightJson!.Value.GetProperty("thumbnailMediaId").GetString());
    }

    [Fact]
    public async Task CreateShortDrafts_produces_exact_platform_matrix_and_awaiting_youtube_url_guard_blocks_409_unless_overridden()
    {
        var h = new Harness();
        var (project, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId, youTubeUrl: null);
        var planned = (await h.ShortsService.PlanShortsAsync(WorkspaceA, project.Id)).Value!;
        var shortUnrendered = planned.Shorts[0];

        // Unrendered Short (missing output_media_id) -> 409 Conflict for video platforms.
        var noMedia = Assert.IsType<ObjectResult>(await h.ProjectsController(
            OwnerUser,
            JsonSerializer.Serialize(new VideoProjectsController.CreateShortDraftsHttpRequest([PostPlatforms.LinkedIn]), GeekApiJsonOptions.ForBinding()))
            .CreateShortDrafts(project.Id, shortUnrendered.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, noMedia.StatusCode);

        // Google Business requires thumbnail_media_id; succeeds even if Short output_media_id is null when project thumbnail exists,
        // and refuses 409 if both Short and Project thumbnail_media_id are null.
        var (noThumbProject, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: null);
        var noThumbShort = (await h.Repo.CreateShortAsync(WorkspaceA, noThumbProject.Id, new CreateVideoShortCommand("No Thumb", SceneIds: ["scene-2"]))).Value!;
        var gbpNoThumb = Assert.IsType<ObjectResult>(await h.ProjectsController(
            OwnerUser,
            JsonSerializer.Serialize(new VideoProjectsController.CreateShortDraftsHttpRequest([PostPlatforms.GoogleBusiness]), GeekApiJsonOptions.ForBinding()))
            .CreateShortDrafts(noThumbProject.Id, noThumbShort.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status409Conflict, gbpNoThumb.StatusCode);

        // Demo workspace -> 403 demo_preview_only.
        var (demoProject, _) = h.SeedProjectWithStoryboard(workspaceId: WorkspaceDemo, longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId, isDemo: true);
        var demoShort = (await h.Repo.CreateShortAsync(WorkspaceDemo, demoProject.Id, new CreateVideoShortCommand("Demo", SceneIds: ["scene-2"]))).Value!;
        h.Repo.Shorts[demoShort.Id] = demoShort with { OutputMediaId = ShortVideoMediaId, Status = VideoShortStatuses.Rendered };
        var demoDrafts = Assert.IsType<ObjectResult>(await h.ProjectsController(DemoUser).CreateShortDrafts(
            demoProject.Id, demoShort.Id, CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, demoDrafts.StatusCode);

        // Mark Short rendered with output + thumbnail media.
        h.Repo.Shorts[shortUnrendered.Id] = shortUnrendered with
        {
            OutputMediaId = ShortVideoMediaId,
            ThumbnailMediaId = ShortThumbMediaId,
            Status = VideoShortStatuses.Rendered,
        };

        var createdRes = Assert.IsType<OkObjectResult>(await h.ProjectsController(
            OwnerUser,
            JsonSerializer.Serialize(
                new VideoProjectsController.CreateShortDraftsHttpRequest([
                    SocialAccountPlatforms.LinkedInOrganization,
                    PostPlatforms.Facebook,
                    PostPlatforms.Instagram,
                    PostPlatforms.GoogleBusiness,
                ]),
                GeekApiJsonOptions.ForBinding()))
            .CreateShortDrafts(project.Id, shortUnrendered.Id, CancellationToken.None));
        var drafts = Assert.IsType<IReadOnlyList<AgentRunDraft>>(createdRes.Value, exactMatch: false);
        Assert.Equal(4, drafts.Count);

        var li = drafts.Single(d => d.Platform == PostPlatforms.LinkedIn);
        Assert.Equal(PostTypes.ShortVideo, li.PostType);
        Assert.Equal(ShortVideoMediaId, li.MediaId);
        Assert.Null(li.LinkUrl);
        Assert.Equal(project.Id, li.SourceVideoProjectId);
        Assert.True(li.AwaitingYouTubeUrl);

        var fb = drafts.Single(d => d.Platform == PostPlatforms.Facebook);
        Assert.Equal(PostTypes.ShortVideo, fb.PostType);
        Assert.Equal(ShortVideoMediaId, fb.MediaId);
        Assert.Null(fb.LinkUrl);
        Assert.DoesNotContain("https://", fb.BodyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http://", fb.BodyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("www.", fb.BodyText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(project.Id, fb.SourceVideoProjectId);
        Assert.True(fb.AwaitingYouTubeUrl);

        var ig = drafts.Single(d => d.Platform == PostPlatforms.Instagram);
        Assert.Equal(PostTypes.ShortVideo, ig.PostType);
        Assert.Equal(ShortVideoMediaId, ig.MediaId);
        Assert.Null(ig.LinkUrl);
        Assert.DoesNotContain("http", ig.BodyText, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(project.Id, ig.SourceVideoProjectId);
        Assert.False(ig.AwaitingYouTubeUrl);

        var gbp = drafts.Single(d => d.Platform == PostPlatforms.GoogleBusiness);
        Assert.Equal(PostTypes.Graphic, gbp.PostType);
        Assert.Equal(ShortThumbMediaId, gbp.MediaId);
        Assert.Null(gbp.LinkUrl);
        Assert.Equal(project.Id, gbp.SourceVideoProjectId);
        Assert.True(gbp.AwaitingYouTubeUrl);

        // Brand copy invariants across all drafts: no em/en dashes, no SMB/SMBs.
        foreach (var d in drafts)
        {
            Assert.DoesNotContain('\u2014', d.BodyText);
            Assert.DoesNotContain('\u2013', d.BodyText);
            Assert.DoesNotContain("SMB", d.BodyText, StringComparison.OrdinalIgnoreCase);
        }

        // Schedule-time guard: LinkedIn/Facebook/GBP refused 409 awaiting_youtube_url unless allowWithoutYouTubeUrl: true.
        var postsController = h.PublishingPostsController(OwnerUser);
        var future = h.Clock.GetUtcNow().AddHours(2);

        foreach (var blocked in new[] { li, fb, gbp })
        {
            var blockedRes = Assert.IsType<ObjectResult>(await postsController.Schedule(
                new PostsController.SchedulePostRequest(blocked.Id, Guid.NewGuid(), future),
                CancellationToken.None));
            Assert.Equal(StatusCodes.Status409Conflict, blockedRes.StatusCode);
            var codeProp = blockedRes.Value!.GetType().GetProperty("code")!.GetValue(blockedRes.Value) as string;
            Assert.Equal(PublishingFailureCodes.AwaitingYouTubeUrl, codeProp);
        }
        Assert.Empty(h.Posts.Posts);

        // Instagram Reel is never awaiting_youtube_url -> schedules immediately.
        var igScheduled = Assert.IsType<OkObjectResult>(await postsController.Schedule(
            new PostsController.SchedulePostRequest(ig.Id, Guid.NewGuid(), future),
            CancellationToken.None));
        var igPost = Assert.IsType<Post>(igScheduled.Value);
        Assert.Null(igPost.LinkUrl);

        // Explicit allowWithoutYouTubeUrl: true overrides the 409 guard.
        var liOverride = Assert.IsType<OkObjectResult>(await postsController.Schedule(
            new PostsController.SchedulePostRequest(li.Id, Guid.NewGuid(), future, AllowWithoutYouTubeUrl: true),
            CancellationToken.None));
        Assert.IsType<Post>(liOverride.Value);

        // PostSendWork's existing 15-minute LateLimit remains untouched.
        Assert.Equal(TimeSpan.FromMinutes(15), PublishTimes.LateLimit);
    }

    [Fact]
    public async Task OnYouTubePublishedAsync_populates_youtube_url_unlocks_short_drafts_and_allows_scheduling_with_platform_links()
    {
        var h = new Harness();
        var (project, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId, youTubeUrl: null);
        var planned = (await h.ShortsService.PlanShortsAsync(WorkspaceA, project.Id)).Value!;
        var shortDto = planned.Shorts[0];
        h.Repo.Shorts[shortDto.Id] = shortDto with
        {
            OutputMediaId = ShortVideoMediaId,
            ThumbnailMediaId = ShortThumbMediaId,
            Status = VideoShortStatuses.Rendered,
        };

        var draftsRes = await h.ShortsService.CreateShortDraftsAsync(
            WorkspaceA, project.Id, shortDto.Id,
            new CreateVideoShortDraftsCommand([PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.Instagram, PostPlatforms.GoogleBusiness]));
        Assert.True(draftsRes.IsSuccess);

        // Trigger YouTube publish hook with video ID "dQw4w9WgXcQ".
        var resolved = await h.ShortsService.OnYouTubePublishedAsync(WorkspaceA, project.Id, "dQw4w9WgXcQ", ct: CancellationToken.None);
        Assert.True(resolved.IsSuccess);
        const string expectedWatchUrl = "https://www.youtube.com/watch?v=dQw4w9WgXcQ";
        Assert.Equal(expectedWatchUrl, h.Repo.Projects[project.Id].YouTubeUrl);

        var li = h.Drafts.Drafts.Values.Single(d => d.Platform == PostPlatforms.LinkedIn);
        var fb = h.Drafts.Drafts.Values.Single(d => d.Platform == PostPlatforms.Facebook);
        var ig = h.Drafts.Drafts.Values.Single(d => d.Platform == PostPlatforms.Instagram);
        var gbp = h.Drafts.Drafts.Values.Single(d => d.Platform == PostPlatforms.GoogleBusiness);

        Assert.False(li.AwaitingYouTubeUrl);
        Assert.Null(li.LinkUrl);
        Assert.DoesNotContain(expectedWatchUrl, li.BodyText, StringComparison.Ordinal);
        Assert.Contains(expectedWatchUrl, li.RenderPreflightJson!.Value.GetProperty("firstCommentText").GetString(), StringComparison.Ordinal);

        Assert.False(fb.AwaitingYouTubeUrl);
        Assert.Null(fb.LinkUrl);
        Assert.Contains("youtube.com/watch?v=dQw4w9WgXcQ", fb.BodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", fb.BodyText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("www.", fb.BodyText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedWatchUrl, fb.RenderPreflightJson!.Value.GetProperty("firstCommentText").GetString(), StringComparison.Ordinal);
        Assert.Equal(UnifiedCopyGuardrail.ComputeContentHash(PostPlatforms.Facebook, "bodyText", fb.BodyText), fb.ValidationContentHash);

        Assert.False(ig.AwaitingYouTubeUrl);
        Assert.Null(ig.LinkUrl);
        Assert.DoesNotContain("youtube.com", ig.BodyText, StringComparison.OrdinalIgnoreCase);

        Assert.False(gbp.AwaitingYouTubeUrl);
        Assert.Equal(expectedWatchUrl, gbp.LinkUrl);

        // Scheduling all previously blocked drafts now succeeds without override and preserves platform link formats.
        var postsController = h.PublishingPostsController(OwnerUser);
        var future = h.Clock.GetUtcNow().AddHours(3);

        var liPost = Assert.IsType<Post>(Assert.IsType<OkObjectResult>(
            await postsController.Schedule(new PostsController.SchedulePostRequest(li.Id, Guid.NewGuid(), future), CancellationToken.None)).Value);
        Assert.Null(liPost.LinkUrl);
        Assert.Contains(expectedWatchUrl, liPost.FirstCommentText, StringComparison.Ordinal);

        var fbPost = Assert.IsType<Post>(Assert.IsType<OkObjectResult>(
            await postsController.Schedule(new PostsController.SchedulePostRequest(fb.Id, Guid.NewGuid(), future), CancellationToken.None)).Value);
        Assert.Null(fbPost.LinkUrl);
        Assert.Contains(expectedWatchUrl, fbPost.FirstCommentText, StringComparison.Ordinal);
        Assert.DoesNotContain("https://", fbPost.BodyText, StringComparison.OrdinalIgnoreCase);

        var gbpPost = Assert.IsType<Post>(Assert.IsType<OkObjectResult>(
            await postsController.Schedule(new PostsController.SchedulePostRequest(gbp.Id, Guid.NewGuid(), future), CancellationToken.None)).Value);
        Assert.Equal(expectedWatchUrl, gbpPost.LinkUrl);
        var gbpPayload = GoogleBusinessGraphicPublisher.Body(gbpPost.BodyText, gbpPost.LinkUrl, new Uri("https://media.test/m/tok"));
        Assert.Equal("LEARN_MORE", gbpPayload.CallToAction!.ActionType);
        Assert.Equal(expectedWatchUrl, gbpPayload.CallToAction.Url);

        Assert.Contains(h.Hub.Sent, s => s.Method == "ProjectUpdated" && s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA));
    }

    [Fact]
    public async Task AddVideoServices_wires_IYouTubePublishHook_end_to_end_with_YouTubeLongFormPublisher()
    {
        var h = new Harness();
        var (project, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId, youTubeUrl: null);
        var ytDraft = (await h.ShortsService.CreateYouTubeDraftAsync(
            WorkspaceA, project.Id, isDemo: false,
            new CreateYouTubeDraftCommand(Privacy: YouTubePrivacies.Unlisted, MadeForKids: false, AlteredContent: false))).Value!;
        var shortDto = (await h.ShortsService.PlanShortsAsync(WorkspaceA, project.Id)).Value!.Shorts[0];
        h.Repo.Shorts[shortDto.Id] = shortDto with { OutputMediaId = ShortVideoMediaId, Status = VideoShortStatuses.Rendered };
        await h.ShortsService.CreateShortDraftsAsync(WorkspaceA, project.Id, shortDto.Id,
            new CreateVideoShortDraftsCommand([PostPlatforms.LinkedIn]));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IHubContext<VideoHub>>(h.Hub);
        services.AddSingleton<TimeProvider>(h.Clock);
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("https://repo.invalid/"));
        services.AddScoped<IVideoRepositoryClient>(_ => h.Repo);
        services.AddScoped<IAgentRunDraftStore>(_ => h.Drafts);
        services.AddScoped<IBrandBrainStore>(_ => h.Brand);
        services.AddScoped<IWorkspaceStore>(_ => h.Workspaces);
        services.AddVideoServices();
        // Override HttpVideoRepository registration with in-memory test repo while preserving AddVideoServices wiring of VideoShortsService + IYouTubePublishHook.
        services.AddScoped<IVideoRepositoryClient>(_ => h.Repo);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        using var scope = provider.CreateScope();
        var hook = scope.ServiceProvider.GetRequiredService<IYouTubePublishHook>();
        var resolvedService = scope.ServiceProvider.GetRequiredService<VideoShortsService>();
        Assert.Same(resolvedService, hook);

        await hook.OnYouTubeVideoPublishedAsync(
            WorkspaceA,
            Guid.NewGuid(),
            ytDraft.Id,
            "dQw4w9WgXcQ",
            "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            CancellationToken.None);

        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", h.Repo.Projects[project.Id].YouTubeUrl);
        var unlockedLi = h.Drafts.Drafts.Values.Single(d => d.Platform == PostPlatforms.LinkedIn);
        Assert.False(unlockedLi.AwaitingYouTubeUrl);
        Assert.Contains("https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            unlockedLi.RenderPreflightJson!.Value.GetProperty("firstCommentText").GetString(),
            StringComparison.Ordinal);
        Assert.Contains(h.Hub.Sent, s => s.Method == "ProjectUpdated" && s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA));
    }

    [Fact]
    public async Task Rbac_runs_before_validation_on_all_new_endpoints_and_http_draft_routes_send_workspace_header()
    {
        var h = new Harness();

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await h.ProjectsController(ClientGuestUser).ListShorts(Guid.Empty, CancellationToken.None)).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await h.ProjectsController(ReviewerUser).RenderShort(Guid.Empty, Guid.Empty, ct: CancellationToken.None)).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await h.ProjectsController(ReviewerUser).CreateYouTubeDraft(Guid.Empty, null, CancellationToken.None)).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await h.ProjectsController(ReviewerUser).CreateShortDrafts(Guid.Empty, Guid.Empty, CancellationToken.None)).StatusCode);

        var projectId = Guid.NewGuid();
        var draftId = Guid.NewGuid();
        var requests = new List<(HttpMethod Method, string Path, string? WorkspaceHeader)>();
        var handler = new RecordingHttpHandler(req =>
        {
            var header = req.Headers.TryGetValues("X-Workspace-Id", out var vals) ? vals.FirstOrDefault() : null;
            requests.Add((req.Method, req.RequestUri!.PathAndQuery, header));
            var json = req.Method == HttpMethod.Get ? "[]" : "{}";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://repo.invalid/") };
        IAgentRunDraftStore store = new HttpAgentRunStores(http, NullLogger<HttpAgentRunStores>.Instance);

        await store.CreateStandaloneAsync(WorkspaceA, new CreateStandaloneDraftCommand(PostPlatforms.LinkedIn, PostTypes.ShortVideo, "Hook", "Body copy.", ShortVideoMediaId, SourceVideoProjectId: projectId, AwaitingYouTubeUrl: true));
        await store.ListByVideoProjectAsync(WorkspaceA, projectId);
        await store.ResolveVideoYouTubeUrlAsync(WorkspaceA, draftId, new ResolveDraftYouTubeUrlCommand(AwaitingYouTubeUrl: false));

        Assert.Equal(
            [
                (HttpMethod.Post, "/repo/content-creator/drafts/standalone", WorkspaceA.ToString()),
                (HttpMethod.Get, $"/repo/content-creator/drafts/by-video-project/{projectId}", WorkspaceA.ToString()),
                (HttpMethod.Post, $"/repo/content-creator/drafts/{draftId}/resolve-youtube-url", WorkspaceA.ToString()),
            ],
            requests);
    }

    private sealed class RecordingHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    [Fact]
    public async Task PlanShorts_replace_existing_does_not_delete_when_later_scene_group_fails_validation()
    {
        var h = new Harness();
        var (project, storyboard) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId);

        var existingShort = (await h.Repo.CreateShortAsync(
            WorkspaceA,
            project.Id,
            new CreateVideoShortCommand("Keep Me Alive", "Solid opening hook.", SceneIds: ["scene-2"]),
            CancellationToken.None)).Value!;

        // Replace storyboard so group 1 (scene-2) passes validation, while group 2 (scene-5) fails copy guardrail (em dash).
        h.Repo.Storyboards[project.Id] = storyboard with
        {
            Scenes =
            [
                new VideoSceneDto("scene-1", "Intro", "Meet Zapier for small businesses.", VideoVisualPresets.LogoIntro, ShortCandidate: false),
                new VideoSceneDto("scene-2", "Valid Clip", "Automate lead alerts cleanly.", VideoVisualPresets.MascotExplainer, ShortCandidate: true, ShortHookHint: "Stop losing leads between forms."),
                new VideoSceneDto("scene-4", "Bridge", "Review the checklist before publishing.", VideoVisualPresets.ComparisonCard, ShortCandidate: false),
                new VideoSceneDto("scene-5", "Broken Clip", "Clean invoice sync.", VideoVisualPresets.MascotExplainer, ShortCandidate: true, ShortHookHint: "Automate everything \u2014 fast."),
            ],
        };

        var planned = await h.ShortsService.PlanShortsAsync(
            WorkspaceA,
            project.Id,
            new PlanShortsCommand(ReplaceExistingPlanned: true),
            CancellationToken.None);

        Assert.False(planned.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, planned.ErrorCode);
        Assert.Single(h.Repo.Shorts);
        Assert.True(h.Repo.Shorts.ContainsKey(existingShort.Id));
    }

    [Fact]
    public async Task OnYouTubePublishedAsync_fails_closed_on_brand_brain_errors_and_refuses_to_unlock_failed_guardrail_drafts()
    {
        var h = new Harness();
        var (project, _) = h.SeedProjectWithStoryboard(longFormMediaId: LongFormMediaId, thumbnailMediaId: ProjectThumbMediaId, youTubeUrl: null);
        var shortDto = (await h.ShortsService.PlanShortsAsync(WorkspaceA, project.Id)).Value!.Shorts[0];
        h.Repo.Shorts[shortDto.Id] = shortDto with
        {
            OutputMediaId = ShortVideoMediaId,
            ThumbnailMediaId = ShortThumbMediaId,
            Status = VideoShortStatuses.Rendered,
        };

        var createdDrafts = (await h.ShortsService.CreateShortDraftsAsync(
            WorkspaceA, project.Id, shortDto.Id,
            new CreateVideoShortDraftsCommand([PostPlatforms.LinkedIn, PostPlatforms.Facebook, PostPlatforms.GoogleBusiness]))).Value!;
        var li = createdDrafts.Single(d => d.Platform == PostPlatforms.LinkedIn);
        var fb = createdDrafts.Single(d => d.Platform == PostPlatforms.Facebook);
        var gbp = createdDrafts.Single(d => d.Platform == PostPlatforms.GoogleBusiness);

        // 1. Transient IBrandBrainStore profile/rule errors fail closed and keep all drafts locked.
        h.Brand.RulesFailure = Result<IReadOnlyList<BrandPolicyRule>>.Failure("Brand rules offline.", StoreFailureCodes.StoreUnavailable);
        var rulesDownRes = await h.ShortsService.OnYouTubePublishedAsync(WorkspaceA, project.Id, "dQw4w9WgXcQ", ct: CancellationToken.None);
        Assert.False(rulesDownRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, rulesDownRes.ErrorCode);
        Assert.True(h.Drafts.Drafts[li.Id].AwaitingYouTubeUrl);
        Assert.True(h.Drafts.Drafts[fb.Id].AwaitingYouTubeUrl);
        Assert.True(h.Drafts.Drafts[gbp.Id].AwaitingYouTubeUrl);
        h.Brand.RulesFailure = null;

        h.Brand.ProfileFailure = Result<BrandProfile>.Failure("Brand profile offline.", StoreFailureCodes.StoreUnavailable);
        var profileDownRes = await h.ShortsService.OnYouTubePublishedAsync(WorkspaceA, project.Id, "dQw4w9WgXcQ", ct: CancellationToken.None);
        Assert.False(profileDownRes.IsSuccess);
        Assert.Equal(VideoFailureCodes.StoreUnavailable, profileDownRes.ErrorCode);
        Assert.True(h.Drafts.Drafts[fb.Id].AwaitingYouTubeUrl);
        h.Brand.ProfileFailure = null;

        // 2. When Facebook caption fails UnifiedCopyGuardrail, AwaitingYouTubeUrl MUST remain true and ValidationReport.Passed == false,
        //    while valid sibling drafts (LinkedIn, GBP) still unlock cleanly.
        h.Brand.Rules.Add(new BrandPolicyRule(
            Guid.NewGuid(), WorkspaceA, BrandProfileA, BrandPolicyRuleTypes.BannedPhrase,
            PostPlatforms.Facebook, "Stop losing leads", "Replace hype claim on Facebook.", BrandPolicySeverities.Blocker,
            true, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch));

        var resolved = await h.ShortsService.OnYouTubePublishedAsync(WorkspaceA, project.Id, "dQw4w9WgXcQ", ct: CancellationToken.None);
        Assert.False(resolved.IsSuccess);
        Assert.Equal(VideoFailureCodes.InvalidRequest, resolved.ErrorCode);

        var fbAfter = h.Drafts.Drafts[fb.Id];
        Assert.True(fbAfter.AwaitingYouTubeUrl);
        Assert.NotNull(fbAfter.ValidationReport);
        Assert.False(fbAfter.ValidationReport!.Value.GetProperty("passed").GetBoolean());

        Assert.False(h.Drafts.Drafts[li.Id].AwaitingYouTubeUrl);
        Assert.False(h.Drafts.Drafts[gbp.Id].AwaitingYouTubeUrl);

        // 3. DraftPosts.ScheduleAsync refuses scheduling the failed Facebook draft even with allowWithoutYouTubeUrl: true,
        //    and also refuses any standalone draft whose stored ValidationReport has passed == false,
        //    while still allowing legacy drafts with ValidationReport == null.
        var future = h.Clock.GetUtcNow().AddHours(2);
        var postsController = h.PublishingPostsController(OwnerUser);
        var overrideBlocked = Assert.IsType<ObjectResult>(await postsController.Schedule(
            new PostsController.SchedulePostRequest(fbAfter.Id, Guid.NewGuid(), future, AllowWithoutYouTubeUrl: true),
            CancellationToken.None));
        Assert.Equal(StatusCodes.Status400BadRequest, overrideBlocked.StatusCode);

        var directRefusal = await h.DraftPosts.ScheduleAsync(
            WorkspaceA, fbAfter, Guid.NewGuid(), future, youTube: null, CancellationToken.None, allowWithoutYouTubeUrl: true);
        Assert.False(directRefusal.IsSuccess);
        Assert.Equal(StoreFailureCodes.InvalidRequest, directRefusal.ErrorCode);

        var legacyDraft = fb with { Id = Guid.NewGuid(), AwaitingYouTubeUrl = false, ValidationReport = null };
        var legacyAllowed = await h.DraftPosts.ScheduleAsync(
            WorkspaceA, legacyDraft, Guid.NewGuid(), future, youTube: null, CancellationToken.None);
        Assert.True(legacyAllowed.IsSuccess, legacyAllowed.Error);
    }

    [Fact]
    public async Task Schedule_distinguishes_omitted_firstCommentText_from_explicitly_cleared_firstCommentText()
    {
        var h = new Harness();
        var future = h.Clock.GetUtcNow().AddHours(2);
        const string storedComment = "Watch the full walkthrough: https://www.youtube.com/watch?v=dQw4w9WgXcQ";
        var preflight = JsonSerializer.SerializeToElement(new { videoShortId = "short-1", firstCommentText = storedComment });

        var draft = (await h.Drafts.CreateStandaloneAsync(
            WorkspaceA,
            new CreateStandaloneDraftCommand(
                PostPlatforms.LinkedIn,
                PostTypes.ShortVideo,
                "Fast Invoice Quotes",
                "Small businesses save hours every week with clean workflows.",
                ShortVideoMediaId,
                RenderPreflightJson: preflight,
                AwaitingYouTubeUrl: false),
            CancellationToken.None)).Value!;

        var postsController = h.PublishingPostsController(OwnerUser);

        // 1) Omitted firstCommentText (null) falls back to draft.RenderPreflightJson["firstCommentText"].
        var omittedRes = Assert.IsType<OkObjectResult>(await postsController.Schedule(
            new PostsController.SchedulePostRequest(draft.Id, Guid.NewGuid(), future, FirstCommentText: null),
            CancellationToken.None));
        var omittedPost = Assert.IsType<Post>(omittedRes.Value);
        Assert.Equal(storedComment, omittedPost.FirstCommentText);

        // 2) Explicitly cleared firstCommentText ("") schedules with FirstCommentText == null even when stored fallback exists.
        var clearedRes = Assert.IsType<OkObjectResult>(await postsController.Schedule(
            new PostsController.SchedulePostRequest(draft.Id, Guid.NewGuid(), future, FirstCommentText: ""),
            CancellationToken.None));
        var clearedPost = Assert.IsType<Post>(clearedRes.Value);
        Assert.Null(clearedPost.FirstCommentText);

        // 3) Whitespace-only firstCommentText also explicitly clears rather than falling back.
        var whitespaceRes = await h.DraftPosts.ScheduleAsync(
            WorkspaceA, draft, Guid.NewGuid(), future, youTube: null, CancellationToken.None, firstCommentText: "   ");
        Assert.True(whitespaceRes.IsSuccess, whitespaceRes.Error);
        Assert.Null(whitespaceRes.Value!.FirstCommentText);
    }
}
