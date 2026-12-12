using System.Reflection;
using System.Security.Claims;
using GeekAPI;
using GeekAPI.Auth;
using GeekAPI.Controllers.Video;
using GeekAPI.Controllers.Video.Hubs;
using GeekAPI.HttpClients;
using GeekAPI.Services.Video;
using GeekApplication.Interfaces.Video;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GeekBackend.Tests.Video;

[Collection(ApiKeyEnvironmentCollection.Name)]
public sealed class VideoLiveHubTests : IDisposable
{
    private static readonly string[] ManagedEnv =
    [
        "GEEK_API_CALLERS",
        "GEEK_BACKEND_API_KEY",
        "GEEK_API_KEY_GEEK_VIDEO_WORKER",
        "GEEK_API_KEY_GEEK_VIDEO_MCP",
    ];

    private readonly Dictionary<string, string?> _savedEnv =
        ManagedEnv.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    private static readonly Guid UserA = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-1111-0000-0000-000000000001");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-1111-0000-0000-000000000002");

    public VideoLiveHubTests()
    {
        foreach (var name in ManagedEnv) Environment.SetEnvironmentVariable(name, null);
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv) Environment.SetEnvironmentVariable(name, value);
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class StubHubContextFeature(HttpContext httpContext)
        : Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature
    {
        public HttpContext? HttpContext { get; set; } = httpContext;
    }

    private sealed class TestCaller(string connectionId, HttpContext httpContext) : HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId => connectionId;
        public override string? UserIdentifier => null;
        public override ClaimsPrincipal? User => httpContext.User;
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = BuildFeatures(httpContext);
        public override CancellationToken ConnectionAborted => CancellationToken.None;

        public override void Abort() => Aborted = true;

        private static FeatureCollection BuildFeatures(HttpContext httpContext)
        {
            var features = new FeatureCollection();
            features.Set<Microsoft.AspNetCore.Http.Connections.Features.IHttpContextFeature>(new StubHubContextFeature(httpContext));
            return features;
        }
    }

    private sealed class RecordingGroups : IGroupManager
    {
        public List<(string ConnectionId, string GroupName)> Joined { get; } = [];

        public Task AddToGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default)
        {
            Joined.Add((connectionId, groupName));
            return Task.CompletedTask;
        }

        public Task RemoveFromGroupAsync(string connectionId, string groupName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class RecordingCallerClients : IHubCallerClients
    {
        public List<(string Method, object?[] Args)> SentToCaller { get; } = [];

        private sealed class CallerProxy(RecordingCallerClients owner) : ISingleClientProxy
        {
            public Task SendCoreAsync(string method, object?[] args, CancellationToken cancellationToken = default)
            {
                owner.SentToCaller.Add((method, args));
                return Task.CompletedTask;
            }

            public Task<T> InvokeCoreAsync<T>(string method, object?[] args, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();
        }

        public ISingleClientProxy Caller => new CallerProxy(this);
        IClientProxy IHubCallerClients<IClientProxy>.Caller => Caller;
        public IClientProxy All => throw new NotSupportedException();
        public IClientProxy AllExcept(IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Client(string connectionId) => throw new NotSupportedException();
        public IClientProxy Clients(IReadOnlyList<string> connectionIds) => throw new NotSupportedException();
        public IClientProxy Group(string groupName) => throw new NotSupportedException();
        public IClientProxy GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => throw new NotSupportedException();
        public IClientProxy Groups(IReadOnlyList<string> groupNames) => throw new NotSupportedException();
        public IClientProxy Others => throw new NotSupportedException();
        public IClientProxy OthersInGroup(string groupName) => throw new NotSupportedException();
        public IClientProxy User(string userId) => throw new NotSupportedException();
        public IClientProxy Users(IReadOnlyList<string> userIds) => throw new NotSupportedException();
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

    private sealed class StubWorkspaces(Guid? ownerId, Guid workspaceId) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(ownerId == ownerUserId
                ? Result<Workspace>.Success(new Workspace(workspaceId, ownerUserId, "Studio", 1, DateTimeOffset.UnixEpoch, false))
                : Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId1, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId1, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId1, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public void VideoLiveTickets_redeem_succeeds_once_and_rejects_replay_expiry_and_tampering()
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero));
        var tickets = new VideoLiveTickets(new EphemeralDataProtectionProvider(), clock);
        var raw = tickets.Mint(UserA.ToString("D"), WorkspaceA);

        var redeemed = tickets.Redeem(raw);
        Assert.NotNull(redeemed);
        Assert.Equal(UserA.ToString("D"), redeemed!.UserId);
        Assert.Equal(WorkspaceA, redeemed.WorkspaceId);

        // Single-use: replay is rejected.
        Assert.Null(tickets.Redeem(raw));

        // Expiry is rejected.
        var expiring = tickets.Mint(UserA.ToString("D"), WorkspaceA);
        clock.Now += VideoLiveTickets.Lifetime + TimeSpan.FromSeconds(1);
        Assert.Null(tickets.Redeem(expiring));

        // Wrong protector, missing, or malformed tickets are rejected.
        var foreign = new VideoLiveTickets(new EphemeralDataProtectionProvider(), clock);
        Assert.Null(foreign.Redeem(tickets.Mint(UserA.ToString("D"), WorkspaceA)));
        Assert.Null(tickets.Redeem(null));
        Assert.Null(tickets.Redeem(""));
        Assert.Null(tickets.Redeem("not-a-valid-ticket"));
    }

    [Theory]
    [InlineData("openid geek-video.manage", true)]
    [InlineData("geek-social-v2.manage", true)]
    [InlineData("content-creator.manage", true)]
    [InlineData("openid profile", false)]
    [InlineData("geeksocial.manage", false)]
    [InlineData("catering.admin", false)]
    public void VideoAuthConstants_allows_video_content_creator_and_social_scopes_only(string scopes, bool allowed)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("scope", scopes)], "Bearer"));
        Assert.Equal(allowed, VideoAuthConstants.Allows(user));
    }

    [Theory]
    [InlineData("ticket_query")]
    [InlineData("access_token_query")]
    [InlineData("bearer_header")]
    public async Task VideoHub_accepts_valid_browser_ticket_and_rejects_replay(string mode)
    {
        var tickets = new VideoLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System);
        var events = new VideoLiveEvents(new RecordingHubContext());
        var raw = tickets.Mint(UserA.ToString("D"), WorkspaceA);

        var http = new DefaultHttpContext();
        switch (mode)
        {
            case "ticket_query":
                http.Request.QueryString = new QueryString($"?ticket={Uri.EscapeDataString(raw)}");
                break;
            case "access_token_query":
                http.Request.QueryString = new QueryString($"?access_token={Uri.EscapeDataString(raw)}");
                break;
            case "bearer_header":
                http.Request.Headers.Authorization = $"Bearer {raw}";
                break;
        }

        var groups = new RecordingGroups();
        var caller = new TestCaller("browser-1", http);
        var hub = new VideoHub(tickets, events)
        {
            Context = caller,
            Groups = groups,
            Clients = new RecordingCallerClients(),
        };

        await hub.OnConnectedAsync();

        Assert.False(caller.Aborted);
        Assert.Equal([("browser-1", VideoLiveEvents.WorkspaceGroup(WorkspaceA))], groups.Joined);
        Assert.StartsWith("workspace:", groups.Joined[0].GroupName, StringComparison.Ordinal);

        // Replaying the same ticket is rejected and aborts the connection.
        var replayHttp = new DefaultHttpContext();
        replayHttp.Request.QueryString = new QueryString($"?ticket={Uri.EscapeDataString(raw)}");
        var replayGroups = new RecordingGroups();
        var replayCaller = new TestCaller("browser-replay", replayHttp);
        var replayHub = new VideoHub(tickets, events)
        {
            Context = replayCaller,
            Groups = replayGroups,
            Clients = new RecordingCallerClients(),
        };

        await Assert.ThrowsAsync<HubException>(() => replayHub.OnConnectedAsync());
        Assert.True(replayCaller.Aborted);
        Assert.Empty(replayGroups.Joined);
    }

    [Fact]
    public async Task VideoHub_accepts_worker_api_key_and_rejects_mcp_unknown_or_missing_auth()
    {
        Environment.SetEnvironmentVariable("GEEK_API_CALLERS", "geek-video-worker,geek-video-mcp");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_WORKER", "worker-secret-123");
        Environment.SetEnvironmentVariable("GEEK_API_KEY_GEEK_VIDEO_MCP", "mcp-secret-456");

        var tickets = new VideoLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System);
        var events = new VideoLiveEvents(new RecordingHubContext());

        // Valid geek-video-worker key -> joins workers:video
        var workerHttp = new DefaultHttpContext();
        workerHttp.Request.Headers["X-API-Key"] = "worker-secret-123";
        var workerGroups = new RecordingGroups();
        var workerCaller = new TestCaller("worker-1", workerHttp);
        var workerHub = new VideoHub(tickets, events)
        {
            Context = workerCaller,
            Groups = workerGroups,
            Clients = new RecordingCallerClients(),
        };

        await workerHub.OnConnectedAsync();
        Assert.False(workerCaller.Aborted);
        Assert.Equal([("worker-1", VideoLiveEvents.WorkersGroup)], workerGroups.Joined);
        Assert.Equal("workers:video", VideoLiveEvents.WorkersGroup);

        // Non-worker caller keys (geek-video-mcp, random string) and missing auth are rejected.
        foreach (var badKey in new[] { "mcp-secret-456", "random-invalid-key", "", null })
        {
            var badHttp = new DefaultHttpContext();
            if (badKey is not null) badHttp.Request.Headers["X-API-Key"] = badKey;
            var badGroups = new RecordingGroups();
            var badCaller = new TestCaller("bad-conn", badHttp);
            var badHub = new VideoHub(tickets, events)
            {
                Context = badCaller,
                Groups = badGroups,
                Clients = new RecordingCallerClients(),
            };

            await Assert.ThrowsAsync<HubException>(() => badHub.OnConnectedAsync());
            Assert.True(badCaller.Aborted);
            Assert.Empty(badGroups.Joined);
        }
    }

    [Fact]
    public async Task VideoLiveEvents_isolates_workspaces_replays_missed_events_and_sends_resync_when_too_old()
    {
        var hubContext = new RecordingHubContext();
        var events = new VideoLiveEvents(hubContext);
        var tickets = new VideoLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System);

        var projectId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        await events.PublishWorkspaceEventAsync(WorkspaceA, "StoryboardUpdated", projectId: projectId);
        await events.PublishWorkspaceEventAsync(WorkspaceB, "StoryboardUpdated", projectId: Guid.NewGuid());
        await events.PublishWorkspaceEventAsync(WorkspaceA, "JobProgress", projectId: projectId, jobId: jobId, status: "assembling", progressPct: 45);
        await events.PublishRenderJobQueuedAsync(jobId, WorkspaceA, projectId, "long_form");

        Assert.Contains(hubContext.Sent, s => s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceA) && s.Method == "StoryboardUpdated");
        Assert.DoesNotContain(hubContext.Sent, s => s.Group == VideoLiveEvents.WorkspaceGroup(WorkspaceB) && s.Args.Any(a => a?.ToString()?.Contains(projectId.ToString()) == true));
        Assert.Contains(hubContext.Sent, s => s.Group == VideoLiveEvents.WorkersGroup && s.Method == "RenderJobQueued");

        // Reconnect with lastSeq=1 receives event 2 only.
        var raw = tickets.Mint(UserA.ToString("D"), WorkspaceA);
        var reconnectHttp = new DefaultHttpContext();
        reconnectHttp.Request.QueryString = new QueryString($"?ticket={Uri.EscapeDataString(raw)}&lastSeq=1");
        var callerClients = new RecordingCallerClients();
        var hub = new VideoHub(tickets, events)
        {
            Context = new TestCaller("browser-reconnect", reconnectHttp),
            Groups = new RecordingGroups(),
            Clients = callerClients,
        };

        await hub.OnConnectedAsync();
        var replayed = Assert.Single(callerClients.SentToCaller);
        Assert.Equal("JobProgress", replayed.Method);

        // Overflow ring buffer -> lastSeq=1 triggers Resync.
        for (var i = 0; i < VideoLiveEvents.Kept + 5; i++)
            await events.PublishWorkspaceEventAsync(WorkspaceA, "JobProgress", projectId: projectId, jobId: jobId, progressPct: i % 100);

        var raw2 = tickets.Mint(UserA.ToString("D"), WorkspaceA);
        var staleHttp = new DefaultHttpContext();
        staleHttp.Request.QueryString = new QueryString($"?ticket={Uri.EscapeDataString(raw2)}&lastSeq=1");
        var staleClients = new RecordingCallerClients();
        var staleHub = new VideoHub(tickets, events)
        {
            Context = new TestCaller("browser-stale", staleHttp),
            Groups = new RecordingGroups(),
            Clients = staleClients,
        };

        await staleHub.OnConnectedAsync();
        var resync = Assert.Single(staleClients.SentToCaller);
        Assert.Equal("Resync", resync.Method);
    }

    [Fact]
    public async Task VideoLiveEvents_records_and_replays_JobType_for_all_render_job_types()
    {
        var hubContext = new RecordingHubContext();
        var events = new VideoLiveEvents(hubContext);
        var tickets = new VideoLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System);
        var projectId = Guid.NewGuid();
        var shortId = Guid.NewGuid();

        await events.PublishWorkspaceEventAsync(WorkspaceA, "StoryboardUpdated", projectId: projectId);
        await events.PublishWorkspaceEventAsync(WorkspaceA, "JobQueued", projectId: projectId, jobId: Guid.NewGuid(), status: "queued", progressPct: 0, jobType: "long_form");
        await events.PublishWorkspaceEventAsync(WorkspaceA, "JobClaimed", projectId: projectId, shortId: shortId, jobId: Guid.NewGuid(), status: "claimed", progressPct: 0, jobType: "short_repurpose");
        await events.PublishWorkspaceEventAsync(WorkspaceA, "JobProgress", projectId: projectId, jobId: Guid.NewGuid(), status: "exporting", progressPct: 60, jobType: "re_export");
        await events.PublishWorkspaceEventAsync(WorkspaceA, "JobCompleted", projectId: projectId, jobId: Guid.NewGuid(), status: "ready", progressPct: 100, jobType: "preview_frame");

        var buffered = events.Since(WorkspaceA, 0);
        Assert.NotNull(buffered);
        Assert.Equal(5, buffered!.Count);
        Assert.Null(buffered[0].JobType);
        Assert.Equal("long_form", buffered[1].JobType);
        Assert.Equal("short_repurpose", buffered[2].JobType);
        Assert.Equal("re_export", buffered[3].JobType);
        Assert.Equal("preview_frame", buffered[4].JobType);

        // Reconnect catch-up after seq=1 replays all four job events with JobType intact.
        var raw = tickets.Mint(UserA.ToString("D"), WorkspaceA);
        var reconnectHttp = new DefaultHttpContext();
        reconnectHttp.Request.QueryString = new QueryString($"?ticket={Uri.EscapeDataString(raw)}&lastSeq=1");
        var callerClients = new RecordingCallerClients();
        var hub = new VideoHub(tickets, events)
        {
            Context = new TestCaller("browser-jobtype-replay", reconnectHttp),
            Groups = new RecordingGroups(),
            Clients = callerClients,
        };

        await hub.OnConnectedAsync();
        Assert.Equal(4, callerClients.SentToCaller.Count);
        Assert.Equal(
            [("JobQueued", "long_form"), ("JobClaimed", "short_repurpose"), ("JobProgress", "re_export"), ("JobCompleted", "preview_frame")],
            callerClients.SentToCaller.Select(call => (call.Method, Assert.IsType<VideoLiveEvent>(call.Args[0]).JobType)).ToArray());
    }

    [Fact]
    public void VideoHub_is_AllowAnonymous_has_no_client_methods_and_Program_disables_long_polling()
    {
        Assert.NotEmpty(typeof(VideoHub).GetCustomAttributes<AllowAnonymousAttribute>());

        var callable = typeof(VideoHub)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .ToArray();
        Assert.Equal([nameof(VideoHub.OnConnectedAsync)], callable);

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj")))
            dir = dir.Parent;
        var root = dir?.FullName ?? throw new InvalidOperationException("GeekAPI/GeekAPI.csproj not found.");
        var program = File.ReadAllText(Path.Combine(root, "GeekAPI", "Program.cs"));

        Assert.Contains("AddVideoServices()", program, StringComparison.Ordinal);
        var mapStart = program.IndexOf("MapHub<GeekAPI.Controllers.Video.Hubs.VideoHub>", StringComparison.Ordinal);
        Assert.True(mapStart >= 0, "VideoHub is not mapped in GeekAPI/Program.cs.");
        var mapEnd = program.IndexOf(';', mapStart);
        var mapCall = program[mapStart..mapEnd];
        Assert.Contains("HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents", mapCall, StringComparison.Ordinal);
        Assert.DoesNotContain("LongPolling", mapCall, StringComparison.Ordinal);
        Assert.Contains(".RequireCors(\"VideoRealtimeHub\")", mapCall, StringComparison.Ordinal);
        Assert.Contains("options.AddPolicy(\"VideoRealtimeHub\"", program, StringComparison.Ordinal);
        Assert.Equal("/hubs/video-realtime", VideoHub.Path);
    }

    [Fact]
    public async Task VideoHub_negotiate_cors_preflight_allows_custom_white_label_origin_without_credentials()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddCors(options =>
        {
            options.AddDefaultPolicy(policy =>
                policy
                    .WithOrigins("https://only-primary.example")
                    .AllowAnyMethod()
                    .AllowAnyHeader()
                    .AllowCredentials());
            options.AddPolicy("VideoRealtimeHub", policy =>
                policy
                    .AllowAnyOrigin()
                    .AllowAnyMethod()
                    .AllowAnyHeader());
        });
        builder.Services.AddSignalR();
        builder.Services.AddDataProtection();
        builder.Services.AddSingleton<VideoLiveTickets>();
        builder.Services.AddSingleton<VideoLiveEvents>();

        await using var app = builder.Build();
        app.UseCors();
        app.MapHub<VideoHub>(VideoHub.Path,
            options => options.Transports = HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents)
            .RequireCors("VideoRealtimeHub");
        await app.StartAsync();

        var client = app.GetTestClient();
        using var preflight = new HttpRequestMessage(HttpMethod.Options, $"{VideoHub.Path}/negotiate?negotiateVersion=1");
        preflight.Headers.Add("Origin", "https://studio.custom-tenant.example");
        preflight.Headers.Add("Access-Control-Request-Method", "POST");
        preflight.Headers.Add("Access-Control-Request-Headers", "x-requested-with,x-signalr-user-agent,authorization");

        using var response = await client.SendAsync(preflight);

        Assert.Equal(System.Net.HttpStatusCode.NoContent, response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allowOrigin));
        Assert.Equal("*", Assert.Single(allowOrigin));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
    }

    [Fact]
    public async Task VideoLiveController_mints_ticket_for_authenticated_workspace_and_refuses_missing_subject()
    {
        var tickets = new VideoLiveTickets(new EphemeralDataProtectionProvider(), TimeProvider.System);
        var controller = new VideoLiveController(tickets, new StubWorkspaces(UserA, WorkspaceA))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", UserA.ToString("D"))], "Bearer")),
                },
            },
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.Ticket(CancellationToken.None));
        var payload = Assert.IsType<VideoLiveController.LiveTicket>(ok.Value);
        Assert.Equal(VideoHub.Path, payload.HubPath);
        Assert.Equal((int)VideoLiveTickets.Lifetime.TotalSeconds, payload.ExpiresInSeconds);
        var redeemed = tickets.Redeem(payload.Ticket);
        Assert.NotNull(redeemed);
        Assert.Equal(WorkspaceA, redeemed!.WorkspaceId);

        // User with no workspace -> 403
        var noWorkspaceController = new VideoLiveController(tickets, new StubWorkspaces(UserA, WorkspaceA))
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Guid.NewGuid().ToString("D"))], "Bearer")),
                },
            },
        };
        var forbidden = Assert.IsType<ObjectResult>(await noWorkspaceController.Ticket(CancellationToken.None));
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public void AddVideoServices_resolves_video_services_and_controllers_via_DI()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSignalR();
        services.AddHttpClient("GeekRepository", c => c.BaseAddress = new Uri("http://localhost:5050"));
        services.AddStoreClients();
        services.AddVideoServices();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        Assert.IsType<HttpVideoRepository>(scope.ServiceProvider.GetRequiredService<IVideoRepositoryClient>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoGuardrailValidator>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoLiveTickets>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<VideoLiveEvents>());
        Assert.NotNull(ActivatorUtilities.CreateInstance<VideoBrandController>(scope.ServiceProvider));
        Assert.NotNull(ActivatorUtilities.CreateInstance<VideoProjectsController>(scope.ServiceProvider));
        Assert.NotNull(ActivatorUtilities.CreateInstance<VideoLiveController>(scope.ServiceProvider));
        Assert.NotNull(ActivatorUtilities.CreateInstance<VideoHub>(scope.ServiceProvider));
    }
}
