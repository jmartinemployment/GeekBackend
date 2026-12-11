using System.Security.Claims;
using GeekAPI.Controllers.GeekCrawler.Hubs;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.GeekCrawler;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Workspaces;

public sealed class BrandMonitorsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 18, 0, 0, TimeSpan.Zero);
    private static readonly Guid WorkspaceId = Guid.Parse("aaaaaaaa-1010-4000-8000-000000000001");
    private static readonly Guid OwnerId = Guid.Parse("11111111-1010-4000-8000-000000000001");
    private static readonly Guid EditorId = Guid.Parse("22222222-1010-4000-8000-000000000002");

    private static string FindBackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("GeekBackend root not found.");
    }

    [Fact]
    public void Migration_0144_creates_brand_monitors_with_zero_banned_terms_and_no_postgres_crawl_tables()
    {
        var sql = File.ReadAllText(Path.Combine(
            FindBackendRoot(), "GeekRepository", "Migrations", "Sql", "0144_brand_competitor_monitors.sql"));

        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_workspaces.brand_monitors", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (kind IN ('brand_site', 'competitor'))", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (cadence IN ('weekly', 'biweekly', 'monthly'))", sql, StringComparison.Ordinal);
        Assert.Contains("UNIQUE (workspace_id, kind, seed_url)", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("CREATE SCHEMA", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("crawl_runs", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("tenant", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("http://127.0.0.1/admin")]
    [InlineData("http://localhost:8080/secret")]
    [InlineData("http://169.254.169.254/latest/meta-data")]
    [InlineData("http://10.0.0.1/internal")]
    [InlineData("http://192.168.1.10/router")]
    [InlineData("ftp://example.com/file")]
    public void BrandMonitorLimits_refuses_ssrf_and_non_http_urls(string blockedUrl)
    {
        var (normalized, problem) = BrandMonitorLimits.ValidateCreate(
            new CreateBrandMonitorCommand(BrandMonitorKinds.Competitor, "Blocked Target", blockedUrl, BrandMonitorCadences.Weekly));
        Assert.Null(normalized);
        Assert.NotNull(problem);
    }

    [Fact]
    public void BrandMonitorLimits_accepts_public_https_urls_and_validates_kind_and_cadence()
    {
        var (normalized, problem) = BrandMonitorLimits.ValidateCreate(
            new CreateBrandMonitorCommand(BrandMonitorKinds.BrandSite, "Primary Site", "https://geekatyourspot.com", BrandMonitorCadences.Biweekly));
        Assert.Null(problem);
        Assert.NotNull(normalized);

        var (_, badKind) = BrandMonitorLimits.ValidateCreate(
            new CreateBrandMonitorCommand("invalid_kind", "Site", "https://geekatyourspot.com", BrandMonitorCadences.Weekly));
        Assert.NotNull(badKind);

        var (_, badCadence) = BrandMonitorLimits.ValidateCreate(
            new CreateBrandMonitorCommand(BrandMonitorKinds.Competitor, "Site", "https://geekatyourspot.com", "hourly"));
        Assert.NotNull(badCadence);
    }

    [Fact]
    public async Task WorkspaceBrandController_enforces_rbac_cap_of_10_monitors_and_pushes_WakeCrawlSchedule_on_crawl_now()
    {
        var ws = new Workspace(WorkspaceId, OwnerId, "Geek @ Your Spot", StoreLimits.DefaultStorageQuotaBytes, Now, false);
        var memberships = new Dictionary<Guid, WorkspaceMembership>
        {
            [OwnerId] = new(ws, new WorkspaceMember(Guid.NewGuid(), WorkspaceId, OwnerId, WorkspaceRoles.Owner, null, Now)),
            [EditorId] = new(ws, new WorkspaceMember(Guid.NewGuid(), WorkspaceId, EditorId, WorkspaceRoles.Editor, OwnerId, Now)),
        };

        var monitorStore = new InMemoryBrandMonitorStore();
        var hub = new RecordingHubContext();
        var notifier = new GeekCrawlerProgressNotifier(hub);

        // Editor can view monitors, but cannot create, delete, or crawl-now (403)
        var editorController = new WorkspaceBrandController(
            new StubWorkspaceStore(ws), new StubBrandBrainStore(), new StubMemberStore(memberships),
            monitorStore, null, notifier, new FakeTimeProvider(Now))
        {
            ControllerContext = ContextFor(EditorId),
        };
        Assert.IsType<OkObjectResult>(await editorController.ListMonitors(CancellationToken.None));
        var editorCreate = await editorController.CreateMonitor(
            new CreateBrandMonitorCommand(BrandMonitorKinds.Competitor, "Comp", "https://example.com", BrandMonitorCadences.Weekly),
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(editorCreate).StatusCode);

        // Owner can create up to 10 monitors; 11th returns 409 Conflict
        var ownerController = new WorkspaceBrandController(
            new StubWorkspaceStore(ws), new StubBrandBrainStore(), new StubMemberStore(memberships),
            monitorStore, null, notifier, new FakeTimeProvider(Now))
        {
            ControllerContext = ContextFor(OwnerId),
        };

        Guid firstId = Guid.Empty;
        for (var i = 1; i <= BrandMonitorLimits.MaxActiveMonitorsPerWorkspace; i++)
        {
            var created = await ownerController.CreateMonitor(
                new CreateBrandMonitorCommand(BrandMonitorKinds.Competitor, $"Competitor {i}", $"https://comp{i}.example.com", BrandMonitorCadences.Weekly),
                CancellationToken.None);
            var ok = Assert.IsType<OkObjectResult>(created);
            var monitor = Assert.IsType<BrandMonitor>(ok.Value);
            if (i == 1) firstId = monitor.Id;
        }

        var eleventh = await ownerController.CreateMonitor(
            new CreateBrandMonitorCommand(BrandMonitorKinds.Competitor, "Competitor 11", "https://comp11.example.com", BrandMonitorCadences.Weekly),
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(eleventh).StatusCode);

        // Crawl Now triggers WakeCrawlSchedule over /hubs/geek-crawler-realtime
        var wakeRes = await ownerController.CrawlMonitorNow(firstId, CancellationToken.None);
        Assert.IsType<OkObjectResult>(wakeRes);
        var sent = Assert.Single(hub.Sent);
        Assert.Equal($"group:{GeekCrawlerRealtimeHub.ScheduleWakeGroup}", sent.Target);
        Assert.Equal("WakeCrawlSchedule", sent.Method);
        var wakePayload = Assert.IsType<WakeCrawlScheduleEvent>(sent.Args[0]);
        Assert.Equal(firstId, wakePayload.ScheduleId);
        Assert.Equal(CrawlTypes.Competitors, wakePayload.CrawlType);
    }

    private static ControllerContext ContextFor(Guid userId) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString("D"))], "test")),
        },
    };

    private sealed class InMemoryBrandMonitorStore : IBrandMonitorStore
    {
        private readonly List<BrandMonitor> _items = [];

        public Task<Result<IReadOnlyList<BrandMonitor>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandMonitor>>.Success(_items.Where(x => x.WorkspaceId == workspaceId).ToList()));

        public Task<Result<BrandMonitor>> GetAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default)
        {
            var found = _items.FirstOrDefault(x => x.WorkspaceId == workspaceId && x.Id == monitorId);
            return Task.FromResult(found is null
                ? Result<BrandMonitor>.Failure("Not found.", StoreFailureCodes.NotFound)
                : Result<BrandMonitor>.Success(found));
        }

        public Task<Result<BrandMonitor>> CreateAsync(Guid workspaceId, CreateBrandMonitorCommand command, CancellationToken ct = default)
        {
            var (normalized, problem) = BrandMonitorLimits.ValidateCreate(command);
            if (problem is not null) return Task.FromResult(Result<BrandMonitor>.Failure(problem, StoreFailureCodes.InvalidRequest));

            if (_items.Count(x => x.WorkspaceId == workspaceId && x.IsActive) >= BrandMonitorLimits.MaxActiveMonitorsPerWorkspace)
                return Task.FromResult(Result<BrandMonitor>.Failure("Active monitor cap reached.", StoreFailureCodes.Conflict));

            var item = new BrandMonitor(
                Guid.NewGuid(), workspaceId, command.Kind, command.Label.Trim(), normalized!,
                command.Cadence, true, null, null, Now.AddDays(7), Now, Now);
            _items.Add(item);
            return Task.FromResult(Result<BrandMonitor>.Success(item));
        }

        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default)
        {
            var removed = _items.RemoveAll(x => x.WorkspaceId == workspaceId && x.Id == monitorId) > 0;
            return Task.FromResult(removed
                ? Result<bool>.Success(true)
                : Result<bool>.Failure("Not found.", StoreFailureCodes.NotFound));
        }

        public Task<Result<BrandMonitor>> MarkCrawledAsync(Guid workspaceId, Guid monitorId, MarkBrandMonitorCrawledCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<IReadOnlyList<BrandMonitor>>> FindActiveBySeedUrlAsync(string seedUrl, string kind, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandMonitor>>.Success(_items.Where(x => x.IsActive && x.Kind == kind && x.SeedUrl == seedUrl).ToList()));
    }

    private sealed class StubWorkspaceStore(Workspace ws) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(ws));
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(ws));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubMemberStore(Dictionary<Guid, WorkspaceMembership> memberships) : IWorkspaceMemberStore
    {
        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(memberships.TryGetValue(userId, out var m)
                ? Result<WorkspaceMembership>.Success(m)
                : Result<WorkspaceMembership>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubBrandBrainStore : IBrandBrainStore
    {
        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class RecordingHubContext : IHubContext<GeekCrawlerRealtimeHub>
    {
        public List<(string Target, string Method, object?[] Args)> Sent { get; } = [];
        public IHubClients Clients => new RecordingHubClients(Sent);
        public IGroupManager Groups => throw new NotSupportedException();
    }

    private sealed class RecordingHubClients(List<(string Target, string Method, object?[] Args)> sent) : IHubClients
    {
        public IClientProxy All => new RecordingProxy("all", sent);
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => new RecordingProxy("all-except", sent);
        public IClientProxy Client(string connectionId) => new RecordingProxy($"client:{connectionId}", sent);
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => new RecordingProxy("clients", sent);
        public IClientProxy Group(string groupName) => new RecordingProxy($"group:{groupName}", sent);
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new RecordingProxy($"group:{groupName}", sent);
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => new RecordingProxy("groups", sent);
        public IClientProxy User(string userId) => new RecordingProxy($"user:{userId}", sent);
        public IClientProxy Users(IReadOnlyList<string> userIds) => new RecordingProxy("users", sent);
    }

    private sealed class RecordingProxy(string target, List<(string Target, string Method, object?[] Args)> sent) : IClientProxy
    {
        public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
        {
            sent.Add((target, method, args));
            return Task.CompletedTask;
        }
    }
}
