using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Middleware;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The names the media server and GeekAPI share (plan Step 6): its reports arrive at <c>api/geek-content-creator/internal</c> and name
/// the workspace and the run; GeekAPI's calls and tokens name the workspace; and GeekAPI tells the server, once, that it has started,
/// so the server sends what it held instead of either side asking on a timer.
/// </summary>
public sealed class MediaServerContractTests
{
    private static readonly Guid Workspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000c2");
    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string KeyText = Convert.ToBase64String(Key.ExportPkcs8PrivateKey());

    private static RepurposingMediaSettings Configured() => RepurposingMediaSettings.From(
        name => name switch
        {
            RepurposingMediaSettings.UrlVariable => "https://media.site.test",
            RepurposingMediaSettings.ApiKeyVariable => "media-key",
            RepurposingMediaSettings.SigningKeyVariable => KeyText,
            _ => null,
        },
        () => [RepurposingMediaSettings.Caller]);

    private static RepurposingMediaSettings Unconfigured() => RepurposingMediaSettings.From(_ => null, () => []);

    // ----- The routes the media server calls -----

    /// <summary>Only the controller under test is mapped, so a route this test finds is that controller's and nothing else's.</summary>
    private sealed class OnlyTheMediaServerRoutes : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Clear();
            feature.Controllers.Add(typeof(MediaServerInternalController).GetTypeInfo());
        }
    }

    /// <summary>
    /// A host with the real routing and JSON binding of <see cref="MediaServerInternalController"/>. ApiKeyMiddleware is stood in for by
    /// marking every request as the media server's own key, which is what it records for that key.
    /// </summary>
    private static async Task<WebApplication> StartAsync(RepurposingMediaTests.Heard heard, StagedFiles? staged = null)
    {
        staged ??= new StagedFiles();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddTransient(_ => new MediaServerInternalController(
            staged, null!, heard, new RepurposeWorkQueue(), new StagingServer(), new StagingCalls(), NullLogger<MediaServerInternalController>.Instance));
        builder.Services.AddControllers()
            .ConfigureApplicationPartManager(manager =>
            {
                manager.FeatureProviders.Clear();
                manager.FeatureProviders.Add(new OnlyTheMediaServerRoutes());
            })
            .AddControllersAsServices();
        var app = builder.Build();
        app.Use((context, next) =>
        {
            context.Items[ApiCallerKeys.CallerItem] = RepurposingMediaSettings.Caller;
            return next(context);
        });
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> PostAsync(WebApplication app, string path, object body)
    {
        using var response = await app.GetTestClient().PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [Fact]
    public async Task A_stored_file_is_reported_at_content_creators_internal_route_naming_its_workspace()
    {
        var heard = new RepurposingMediaTests.Heard();
        var staged = new StagedFiles();
        var media = staged.Put(StagedFiles.File(Workspace, stored: false)).Id;
        await using var app = await StartAsync(heard, staged);

        var (status, _) = await PostAsync(app, "/api/geek-content-creator/internal/media-events", new { type = "media_stored", workspaceId = Workspace, mediaId = media });

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal([(Workspace, media)], heard.Stored);
        Assert.NotNull(staged.Row(media)!.StoredAt);
    }

    [Fact]
    public async Task A_report_in_the_old_names_names_no_workspace_and_the_old_route_is_gone()
    {
        var heard = new RepurposingMediaTests.Heard();
        await using var app = await StartAsync(heard);

        var (oldName, body) = await PostAsync(app, "/api/geek-content-creator/internal/media-events", new { type = "media_stored", tenantId = Workspace, mediaId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, oldName);
        Assert.Equal("A report names its workspace.", body.GetProperty("error").GetString());

        var (oldRoute, _) = await PostAsync(app, "/api/repurposing/internal/media-events", new { type = "media_stored", workspaceId = Workspace, mediaId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.NotFound, oldRoute);
        Assert.Empty(heard.Stored);
    }

    [Fact]
    public async Task A_jobs_report_names_its_run_as_runId()
    {
        await using var app = await StartAsync(new RepurposingMediaTests.Heard());

        // The state is checked before the run is read, so these reach no store: which refusal comes back shows which name was read.
        var (named, namedBody) = await PostAsync(app, "/api/geek-content-creator/internal/media-events",
            new { type = "slice", workspaceId = Workspace, runId = Guid.NewGuid(), stepLogId = Guid.NewGuid(), state = "bogus" });
        Assert.Equal(HttpStatusCode.BadRequest, named);
        Assert.Equal("\"bogus\" is not a slicing state.", namedBody.GetProperty("error").GetString());

        var (oldName, oldBody) = await PostAsync(app, "/api/geek-content-creator/internal/media-events",
            new { type = "slice", workspaceId = Workspace, workflowId = Guid.NewGuid(), stepLogId = Guid.NewGuid(), state = "bogus" });
        Assert.Equal(HttpStatusCode.BadRequest, oldName);
        Assert.Equal("A slicing report names its run.", oldBody.GetProperty("error").GetString());
    }

    [Fact]
    public async Task The_media_server_is_asked_nothing_about_a_files_use_because_it_never_deletes_media_itself()
    {
        await using var app = await StartAsync(new RepurposingMediaTests.Heard());
        var media = Guid.NewGuid();

        using var response = await app.GetTestClient().GetAsync($"/api/geek-content-creator/internal/media/{Workspace:D}/{media:D}/referenced");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("/api/geek-content-creator/internal/media-events")]
    public void The_new_routes_are_internal_paths_so_only_a_callers_key_opens_them(string path)
    {
        var isInternal = typeof(ApiKeyMiddleware).GetMethod("IsInternalApiPath", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.True((bool)isInternal.Invoke(null, [path])!);
    }

    /// <summary>
    /// The content types staging takes. The media server's <c>geek-social-vps/media/token.js</c> <c>CONTENT_TYPES</c> is the same nine,
    /// held there by <c>test/token.test.js</c>; a type added on one side and not the other is refused by the other.
    /// </summary>
    [Fact]
    public void Staging_takes_the_ten_content_types_the_media_server_takes()
    {
        // SVG is a logo's, kept in the Media Library's Logos folder (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase D).
        Assert.Equal(
            ["application/pdf", "image/avif", "image/gif", "image/jpeg", "image/png", "image/svg+xml", "image/webp", "video/mp4", "video/quicktime", "video/webm"],
            MediaUploadToken.ContentTypes.Order(StringComparer.Ordinal));
        Assert.Equal(MediaUploadToken.ContentTypes.Order(StringComparer.Ordinal), MediaUploadToken.KindByContentType.Keys.Order(StringComparer.Ordinal));
        Assert.All(MediaUploadToken.KindByContentType, pair => Assert.Contains(pair.Value, MediaFileKinds.All));
    }

    // ----- What GeekAPI sends the media server -----

    [Fact]
    public void Upload_and_fetch_tokens_name_the_workspace_as_workspace_id()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-03T12:00:00Z"));
        var signer = new MediaUploadTokenSigner(Configured(), time);
        var media = Guid.NewGuid();

        var upload = new JsonWebToken(signer.Create(Workspace, media, "video/mp4", 10, 100, "a.mp4").Token);
        var fetchAddress = signer.CreateFetchAddress(Workspace, media).Address;
        var fetch = new JsonWebToken(fetchAddress.Segments[^1]);

        Assert.Equal("workspace_id", MediaUploadToken.WorkspaceClaim);
        foreach (var token in new[] { upload, fetch })
        {
            Assert.Equal(Workspace.ToString("D"), token.GetClaim("workspace_id").Value);
            Assert.False(token.TryGetClaim("tenant_id", out _));
        }
    }

    private sealed class Answering(HttpStatusCode status, Exception? fault = null) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Address, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.Method, request.RequestUri!, request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));
            if (fault is not null) throw fault;
            return new HttpResponseMessage(status);
        }
    }

    private static VpsMediaClient Client(Answering handler, RepurposingMediaSettings settings)
    {
        var http = new HttpClient(handler) { BaseAddress = settings.BaseUrl ?? new Uri("https://unused.test/") };
        return new VpsMediaClient(http, settings, new MediaUploadTokenSigner(settings, TimeProvider.System), NullLogger<VpsMediaClient>.Instance);
    }

    [Fact]
    public async Task Announcing_that_geekapi_started_is_one_post_with_no_body_taken_when_the_server_accepts_it()
    {
        var handler = new Answering(HttpStatusCode.Accepted);

        var told = await Client(handler, Configured()).AnnounceReadyAsync(CancellationToken.None);

        Assert.True(told.IsSuccess, told.Error);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://media.site.test/internal/geekapi-ready", request.Address.AbsoluteUri);
        Assert.Null(request.Body);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Any_answer_but_accepted_is_media_unavailable(HttpStatusCode status)
    {
        var told = await Client(new Answering(status), Configured()).AnnounceReadyAsync(CancellationToken.None);

        Assert.False(told.IsSuccess);
        Assert.Equal(StoreFailureCodes.MediaUnavailable, told.ErrorCode);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_media_unavailable()
    {
        var told = await Client(new Answering(HttpStatusCode.Accepted, new HttpRequestException("refused")), Configured()).AnnounceReadyAsync(CancellationToken.None);

        Assert.False(told.IsSuccess);
        Assert.Equal(StoreFailureCodes.MediaUnavailable, told.ErrorCode);
    }

    [Fact]
    public async Task With_no_media_server_set_up_nothing_is_sent_and_it_says_not_configured()
    {
        var handler = new Answering(HttpStatusCode.Accepted);

        var told = await Client(handler, Unconfigured()).AnnounceReadyAsync(CancellationToken.None);

        Assert.False(told.IsSuccess);
        Assert.Equal(StoreFailureCodes.NotConfigured, told.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    // ----- The announcement at GeekAPI's start -----

    private sealed class Lifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource started = new();
        public CancellationToken ApplicationStarted => started.Token;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => throw new NotSupportedException();
        public void Start() => started.Cancel();
    }

    /// <summary>A media server that answers the announcement as told, and counts how often it was made.</summary>
    private sealed class Announced(Func<Result<bool>> answer) : IVpsMediaClient
    {
        public int Calls;

        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(answer());
        }

        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Logged : ILogger<MediaServerReadyAnnouncement>
    {
        public List<(LogLevel Level, string Text)> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Lines) Lines.Add((logLevel, formatter(state, exception)));
        }
    }

    [Fact]
    public async Task The_server_is_told_once_and_only_after_geekapi_has_started()
    {
        var lifetime = new Lifetime();
        var media = new Announced(() => Result<bool>.Success(true));
        var log = new Logged();
        using var announcement = new MediaServerReadyAnnouncement(lifetime, Configured(), media, log);

        await announcement.StartAsync(CancellationToken.None);
        Assert.Equal(0, media.Calls);

        lifetime.Start();
        await announcement.ExecuteTask!;

        Assert.Equal(1, media.Calls);
        Assert.DoesNotContain(log.Lines, line => line.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task With_no_media_server_set_up_nothing_is_announced()
    {
        var lifetime = new Lifetime();
        var media = new Announced(() => Result<bool>.Success(true));
        var log = new Logged();
        using var announcement = new MediaServerReadyAnnouncement(lifetime, Unconfigured(), media, log);

        await announcement.StartAsync(CancellationToken.None);
        await announcement.ExecuteTask!;
        lifetime.Start();

        Assert.Equal(0, media.Calls);
        Assert.Contains(log.Lines, line => line.Level == LogLevel.Information && line.Text.Contains("No media server is set up", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_server_that_was_not_told_is_logged_as_an_error_once_and_never_asked_again()
    {
        var lifetime = new Lifetime();
        var media = new Announced(() => Result<bool>.Failure("The media server could not be reached just now. Nothing was changed.", StoreFailureCodes.MediaUnavailable));
        var log = new Logged();
        using var announcement = new MediaServerReadyAnnouncement(lifetime, Configured(), media, log);

        await announcement.StartAsync(CancellationToken.None);
        lifetime.Start();
        await announcement.ExecuteTask!;

        Assert.Equal(1, media.Calls);
        var error = Assert.Single(log.Lines, line => line.Level == LogLevel.Error);
        Assert.Contains("media_unavailable", error.Text, StringComparison.Ordinal);
        Assert.Contains("wait for its next report or its own start", error.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fault_in_the_announcement_is_logged_and_never_reaches_geekapis_host()
    {
        var lifetime = new Lifetime();
        var media = new Announced(() => throw new InvalidOperationException("broken"));
        var log = new Logged();
        using var announcement = new MediaServerReadyAnnouncement(lifetime, Configured(), media, log);

        await announcement.StartAsync(CancellationToken.None);
        lifetime.Start();
        await announcement.ExecuteTask!;

        Assert.Equal(1, media.Calls);
        Assert.Single(log.Lines, line => line.Level == LogLevel.Error);
    }

    [Fact]
    public async Task Geekapi_stopping_before_it_started_announces_nothing()
    {
        var lifetime = new Lifetime();
        var media = new Announced(() => Result<bool>.Success(true));
        using var announcement = new MediaServerReadyAnnouncement(lifetime, Configured(), media, new Logged());

        await announcement.StartAsync(CancellationToken.None);
        await announcement.StopAsync(CancellationToken.None);

        Assert.True(announcement.ExecuteTask!.IsCompleted);
        Assert.Equal(0, media.Calls);
    }
}
