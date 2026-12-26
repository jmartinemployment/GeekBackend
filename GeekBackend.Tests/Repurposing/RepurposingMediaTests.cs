using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The media server's GeekAPI side: settings that refuse to start half set, an upload token the server can check and nothing else can
/// forge, routes that keep a workspace to its own files and its quota, a delete refused while a file is used, internal routes only the
/// media server's own key opens, and a client that never reads a failure as "no files".
/// </summary>
public sealed class RepurposingMediaTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a1");
    private static readonly Guid Workspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
    private const long Quota = 50_000_000_000;

    private static readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private static readonly string KeyText = Convert.ToBase64String(Key.ExportPkcs8PrivateKey());

    private static Func<string, string?> Env(params (string Name, string? Value)[] values) =>
        name => values.FirstOrDefault(v => v.Name == name).Value;

    private static RepurposingMediaSettings Configured(string url = "https://media.site.test") => RepurposingMediaSettings.From(
        Env((RepurposingMediaSettings.UrlVariable, url), (RepurposingMediaSettings.ApiKeyVariable, "media-key"), (RepurposingMediaSettings.SigningKeyVariable, KeyText)),
        () => [RepurposingMediaSettings.Caller]);

    private static RepurposingMediaSettings Unconfigured() => RepurposingMediaSettings.From(_ => null, () => []);

    // ----- Settings -----

    [Fact]
    public void Nothing_set_is_a_GeekAPI_without_a_media_server()
    {
        var settings = Unconfigured();

        Assert.False(settings.Configured);
        Assert.Null(settings.BaseUrl);
    }

    [Fact]
    public void Everything_set_is_read_with_the_address_ending_in_a_slash()
    {
        var settings = Configured("https://media.site.test/base");

        Assert.True(settings.Configured);
        Assert.Equal("https://media.site.test/base/", settings.BaseUrl!.AbsoluteUri);
        Assert.Equal("media-key", settings.ApiKey);
    }

    [Fact]
    public void Half_set_stops_the_start_and_names_what_is_missing()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RepurposingMediaSettings.From(
            Env((RepurposingMediaSettings.UrlVariable, "https://media.site.test")), () => [RepurposingMediaSettings.Caller]));

        Assert.Contains(RepurposingMediaSettings.ApiKeyVariable, ex.Message);
        Assert.Contains(RepurposingMediaSettings.SigningKeyVariable, ex.Message);
        Assert.DoesNotContain("media-key", ex.Message);
    }

    [Theory]
    [InlineData("http://media.site.test")]
    [InlineData("media.site.test")]
    [InlineData("https://media.site.test/?key=1")]
    [InlineData("https://user:pass@media.site.test")]
    public void An_address_that_is_not_the_servers_https_address_stops_the_start(string url)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => Configured(url));
        Assert.Contains(RepurposingMediaSettings.UrlVariable, ex.Message);
    }

    [Fact]
    public void Plain_http_is_allowed_only_to_a_loopback_address()
    {
        Assert.True(Configured("http://127.0.0.1:8090").Configured);
    }

    [Fact]
    public void A_key_that_is_not_a_P256_private_key_stops_the_start()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        foreach (var key in new[] { "not base64!", Convert.ToBase64String(p384.ExportPkcs8PrivateKey()) })
        {
            var ex = Assert.Throws<InvalidOperationException>(() => RepurposingMediaSettings.From(
                Env((RepurposingMediaSettings.UrlVariable, "https://media.site.test"), (RepurposingMediaSettings.ApiKeyVariable, "k"),
                    (RepurposingMediaSettings.SigningKeyVariable, key)),
                () => [RepurposingMediaSettings.Caller]));
            Assert.Contains(RepurposingMediaSettings.SigningKeyVariable, ex.Message);
        }
    }

    [Fact]
    public void A_media_server_whose_caller_GeekAPI_does_not_list_stops_the_start()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => RepurposingMediaSettings.From(
            Env((RepurposingMediaSettings.UrlVariable, "https://media.site.test"), (RepurposingMediaSettings.ApiKeyVariable, "k"),
                (RepurposingMediaSettings.SigningKeyVariable, KeyText)),
            () => ["geek-crawler-rag"]));

        Assert.Contains(ApiCallerKeys.KeyVariableFor(RepurposingMediaSettings.Caller), ex.Message);
    }

    // ----- The upload token -----

    private static async Task<TokenValidationResult> ValidateAsync(string token, ECDsa key, DateTimeOffset now) =>
        await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = MediaUploadToken.Issuer,
            ValidAudience = MediaUploadToken.Audience,
            IssuerSigningKey = new ECDsaSecurityKey(ECDsa.Create(key.ExportParameters(false))),
            ValidAlgorithms = [MediaUploadToken.Algorithm],
            ClockSkew = TimeSpan.Zero,
            LifetimeValidator = (notBefore, expires, _, _) => notBefore <= now.UtcDateTime && now.UtcDateTime < expires,
        });

    [Fact]
    public async Task A_token_carries_the_one_file_it_is_for_and_lasts_fifteen_minutes()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.Zero));
        var media = Guid.NewGuid();
        var signed = new MediaUploadTokenSigner(Configured(), time).Create(Workspace, media, "video/mp4", 1234, Quota, "talk.mp4");

        Assert.Equal(new DateTimeOffset(2026, 12, 2, 20, 15, 0, TimeSpan.Zero), signed.ExpiresAt);
        var result = await ValidateAsync(signed.Token, Key, time.GetUtcNow());
        Assert.True(result.IsValid, result.Exception?.Message);
        var jwt = (JsonWebToken)result.SecurityToken;
        Assert.Equal("ES256", jwt.Alg);
        Assert.Equal(Workspace.ToString("D"), jwt.GetClaim(MediaUploadToken.WorkspaceClaim).Value);
        Assert.Equal(media.ToString("D"), jwt.GetClaim(MediaUploadToken.MediaClaim).Value);
        Assert.Equal("video/mp4", jwt.GetClaim(MediaUploadToken.ContentTypeClaim).Value);
        Assert.Equal(1234L, jwt.GetPayloadValue<long>(MediaUploadToken.MaxBytesClaim));
        Assert.Equal(Quota, jwt.GetPayloadValue<long>(MediaUploadToken.QuotaClaim));
        Assert.Equal("talk.mp4", jwt.GetClaim(MediaUploadToken.NameClaim).Value);

        Assert.False((await ValidateAsync(signed.Token, Key, time.GetUtcNow().AddMinutes(15))).IsValid);
    }

    [Fact]
    public async Task A_token_with_a_changed_workspace_or_signed_by_another_key_is_refused()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.Zero));
        var token = new MediaUploadTokenSigner(Configured(), time).Create(Workspace, Guid.NewGuid(), "video/mp4", 10, Quota, "a.mp4").Token;

        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1])).Replace(Workspace.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
        var tampered = $"{parts[0]}.{Base64UrlEncoder.Encode(payload)}.{parts[2]}";
        Assert.False((await ValidateAsync(tampered, Key, time.GetUtcNow())).IsValid);

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False((await ValidateAsync(token, other, time.GetUtcNow())).IsValid);
    }

    [Fact]
    public void Without_a_media_server_nothing_is_signed()
    {
        var signer = new MediaUploadTokenSigner(Unconfigured(), TimeProvider.System);
        Assert.Throws<InvalidOperationException>(() => signer.Create(Workspace, Guid.NewGuid(), "video/mp4", 10, Quota, "a.mp4"));
        Assert.Throws<InvalidOperationException>(() => signer.CreateFetchAddress(Workspace, Guid.NewGuid()));
    }

    [Fact]
    public async Task A_fetch_address_reads_one_file_for_an_hour_and_its_token_is_not_an_upload_token()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.Zero));
        var media = Guid.NewGuid();
        var fetch = new MediaUploadTokenSigner(Configured("https://media.site.test/"), time).CreateFetchAddress(Workspace, media);

        Assert.Equal(new DateTimeOffset(2026, 12, 2, 21, 0, 0, TimeSpan.Zero), fetch.ExpiresAt);
        Assert.StartsWith("https://media.site.test/m/", fetch.Address.AbsoluteUri, StringComparison.Ordinal);
        var token = fetch.Address.AbsolutePath["/m/".Length..];
        Assert.Equal(3, token.Split('.').Length);

        var asUpload = await ValidateAsync(token, Key, time.GetUtcNow());
        Assert.False(asUpload.IsValid);
        var result = await new JsonWebTokenHandler { MapInboundClaims = false }.ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = MediaUploadToken.Issuer,
            ValidAudience = MediaFetchToken.Audience,
            IssuerSigningKey = new ECDsaSecurityKey(ECDsa.Create(Key.ExportParameters(false))),
            ValidAlgorithms = [MediaUploadToken.Algorithm],
            ClockSkew = TimeSpan.Zero,
            LifetimeValidator = (notBefore, expires, _, _) => notBefore <= time.GetUtcNow().UtcDateTime && time.GetUtcNow().UtcDateTime < expires,
        });
        Assert.True(result.IsValid, result.Exception?.Message);
        var jwt = (JsonWebToken)result.SecurityToken;
        Assert.Equal(Workspace.ToString("D"), jwt.GetClaim(MediaUploadToken.WorkspaceClaim).Value);
        Assert.Equal(media.ToString("D"), jwt.GetClaim(MediaUploadToken.MediaClaim).Value);
        Assert.Equal(3600, jwt.GetPayloadValue<long>("exp") - jwt.GetPayloadValue<long>("iat"));
        Assert.False(jwt.TryGetPayloadValue<string>(MediaUploadToken.ContentTypeClaim, out _));
    }

    // ----- The routes -----

    private sealed class OneWorkspace(long quota = Quota) : IWorkspaceStore
    {
        public bool Exists { get; init; } = true;

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(Workspace, ownerUserId, "Geek", quota, DateTimeOffset.UtcNow, false)));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Exists && workspaceId == Workspace
                ? Result<Workspace>.Success(new Workspace(Workspace, Owner, "Geek", quota, DateTimeOffset.UtcNow, false))
                : Result<Workspace>.Failure("No workspace has that id.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Answers whether a file is used: yes, no, or a failure.</summary>
    private sealed class References(bool referenced, string? failure = null) : IMediaReferenceStore
    {
        public List<(Guid Workspace, Guid Media)> Asked { get; } = [];

        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default)
        {
            Asked.Add((workspaceId, mediaId));
            return Task.FromResult(failure is null
                ? Result<MediaReference>.Success(new MediaReference(mediaId, referenced, Used: true))
                : Result<MediaReference>.Failure("The store is down.", failure));
        }

        public Task<Result<IReadOnlyList<StagedMediaUse>>> ListStagedUsesAsync(Guid workspaceId, CancellationToken ct = default) =>
            throw new NotSupportedException("These tests never list the staged files.");
    }

    /// <summary>The media server as GeekAPI sees it: a list it answers or a failure, and every delete it was asked for.</summary>
    private sealed class Server(long used = 0, string? failure = null) : IVpsMediaClient
    {
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Dictionary<Guid, byte[]> StoredBytes { get; } = [];
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) =>
            Task.FromResult(StoredBytes.TryGetValue(mediaId, out var data)
                ? Result<byte[]>.Success(data)
                : Result<byte[]>.Failure("Not found.", StoreFailureCodes.NotFound));
        public List<(Guid Workspace, Guid Media)> Deleted { get; } = [];
        public List<Guid> Listed { get; } = [];

        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct)
        {
            Listed.Add(workspaceId);
            return Task.FromResult(failure is null
                ? Result<WorkspaceMedia>.Success(new WorkspaceMedia(
                    [new MediaItem(Guid.NewGuid(), MediaKinds.Source, "video/mp4", used, "talk.mp4", DateTimeOffset.UnixEpoch)], used))
                : Result<WorkspaceMedia>.Failure("The media server could not be reached just now.", failure));
        }

        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
        {
            Deleted.Add((workspaceId, mediaId));
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static MultiAgentMediaController Routes(
        Server server, References references, RepurposingMediaSettings? settings = null, long quota = Quota, StagedFiles? staged = null,
        StagingCalls? staging = null)
    {
        settings ??= Configured();
        return new MultiAgentMediaController(new OneWorkspace(quota), references, staged ?? new StagedFiles(), staging ?? new StagingCalls(), server,
            new MediaUploadTokenSigner(settings, TimeProvider.System), settings)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
            },
        };
    }

    private static (int Status, string? Code) Refusal(IActionResult result)
    {
        var refused = Assert.IsAssignableFrom<ObjectResult>(result);
        var code = refused.Value!.GetType().GetProperty("code")!.GetValue(refused.Value) as string;
        return (refused.StatusCode ?? 200, code);
    }

    private static readonly MultiAgentMediaController.UploadTokenRequest Talk = new("talk.mp4", "video/mp4", 2_000_000_000);

    [Fact]
    public async Task Without_a_media_server_every_route_says_so()
    {
        var server = new Server();
        var staged = new StagedFiles();
        var routes = Routes(server, new References(false), Unconfigured(), staged: staged);

        foreach (var answer in new[]
                 {
                     await routes.CreateUploadToken(Talk, CancellationToken.None),
                     await routes.List(CancellationToken.None),
                     await routes.Unsaved(CancellationToken.None),
                     await routes.Saved(Guid.NewGuid(), new("video/talk.mp4"), CancellationToken.None),
                     await routes.Delete(Guid.NewGuid(), CancellationToken.None),
                 })
        {
            Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.NotConfigured), Refusal(answer));
        }

        Assert.Empty(server.Listed);
        Assert.Empty(server.Deleted);
        Assert.Empty(staged.Calls);
    }

    [Fact]
    public async Task A_token_is_for_a_new_file_of_the_persons_own_workspace_sent_to_the_servers_upload_address()
    {
        var server = new Server(used: 1_000_000_000);

        var answer = await Routes(server, new References(false)).CreateUploadToken(Talk, CancellationToken.None);

        var view = Assert.IsType<MultiAgentMediaController.UploadTokenView>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal("https://media.site.test/upload", view.UploadUrl);
        Assert.Equal(Talk.Bytes, view.MaxBytes);
        Assert.NotEqual(Guid.Empty, view.MediaId);
        var jwt = new JsonWebToken(view.Token);
        Assert.Equal(Workspace.ToString("D"), jwt.GetClaim(MediaUploadToken.WorkspaceClaim).Value);
        Assert.Equal(view.MediaId.ToString("D"), jwt.GetClaim(MediaUploadToken.MediaClaim).Value);
        Assert.Equal([Workspace], server.Listed);
    }

    [Theory]
    [InlineData("talk.mp4", "video/x-msvideo", 10L)]
    [InlineData("talk.mp4", null, 10L)]
    [InlineData("talk.mp4", "video/mp4", 0L)]
    [InlineData("talk.mp4", "video/mp4", null)]
    [InlineData("talk.mp4", "video/mp4", MediaUploadToken.MaxUploadBytes + 1)]
    [InlineData("", "video/mp4", 10L)]
    [InlineData("folder/", "video/mp4", 10L)]
    [InlineData("bad\u0001name.mp4", "video/mp4", 10L)]
    public async Task A_file_the_server_would_not_take_is_refused_before_the_server_is_asked(string? name, string? type, long? bytes)
    {
        var server = new Server();

        var answer = await Routes(server, new References(false)).CreateUploadToken(new(name, type, bytes), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, StoreFailureCodes.InvalidRequest), Refusal(answer));
        Assert.Empty(server.Listed);
    }

    [Fact]
    public async Task A_file_that_would_take_the_workspace_past_its_quota_is_refused()
    {
        var answer = await Routes(new Server(used: Quota - 1_000_000_000), new References(false)).CreateUploadToken(Talk, CancellationToken.None);

        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), Refusal(answer));
    }

    [Fact]
    public async Task A_media_server_that_cannot_answer_is_said_and_no_token_is_signed()
    {
        var answer = await Routes(new Server(failure: StoreFailureCodes.MediaUnavailable), new References(false)).CreateUploadToken(Talk, CancellationToken.None);

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.MediaUnavailable), Refusal(answer));
    }

    [Fact]
    public async Task The_list_is_the_workspaces_files_with_its_quota()
    {
        var answer = await Routes(new Server(used: 42), new References(false)).List(CancellationToken.None);

        var view = Assert.IsType<MultiAgentMediaController.MediaView>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal(42, view.UsedBytes);
        Assert.Equal(Quota, view.QuotaBytes);
        Assert.Single(view.Media);
    }

    /// <summary>A file of the workspace's in the library and on the media server, as a delete needs it.</summary>
    private static (StagedFiles Staged, Guid Media) SavedFile()
    {
        var staged = new StagedFiles();
        var media = staged.Put(StagedFiles.File(Workspace, savedAs: "video/talk.mp4")).Id;
        return (staged, media);
    }

    [Fact]
    public async Task A_file_a_run_or_a_post_still_uses_is_not_deleted()
    {
        var server = new Server();
        var (staged, media) = SavedFile();

        var answer = await Routes(server, new References(referenced: true), staged: staged).Delete(media, CancellationToken.None);

        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), Refusal(answer));
        Assert.Empty(server.Deleted);
        Assert.Null(staged.Row(media)!.StagingDeletedAt);
    }

    [Fact]
    public async Task A_file_whose_use_cannot_be_read_is_not_deleted()
    {
        var server = new Server();
        var (staged, media) = SavedFile();

        var answer = await Routes(server, new References(false, StoreFailureCodes.StoreUnavailable), staged: staged).Delete(media, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Refusal(answer).Status);
        Assert.Empty(server.Deleted);
    }

    [Fact]
    public async Task A_file_in_the_library_that_nothing_uses_is_deleted_from_the_persons_own_workspace_and_recorded_so()
    {
        var server = new Server();
        var references = new References(false);
        var (staged, media) = SavedFile();

        var answer = await Routes(server, references, staged: staged).Delete(media, CancellationToken.None);

        Assert.IsType<NoContentResult>(answer);
        Assert.Equal([(Workspace, media)], references.Asked);
        Assert.Equal([(Workspace, media)], server.Deleted);
        Assert.NotNull(staged.Row(media)!.StagingDeletedAt);
    }

    [Theory]
    [InlineData("C:\\Users\\me\\Videos\\talk.mp4", "talk.mp4")]
    [InlineData("/home/me/talk.mov", "talk.mov")]
    [InlineData("  talk.webm  ", "talk.webm")]
    public void A_file_name_keeps_only_the_name(string given, string kept)
    {
        Assert.Equal(kept, MultiAgentMediaController.NameOf(given));
    }

    [Fact]
    public async Task Preview_streams_workspace_media_bytes_with_cache_header_and_refuses_deleted_or_unconfigured()
    {
        var server = new Server();
        var staged = new StagedFiles();
        var imageFile = staged.Put(StagedFiles.File(Workspace, contentType: "image/jpeg", savedAs: "images/card.jpg"));
        var jpegBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        server.StoredBytes[imageFile.Id] = jpegBytes;

        var routes = Routes(server, new References(false), staged: staged);
        var ok = Assert.IsType<FileContentResult>(await routes.Preview(imageFile.Id, CancellationToken.None));
        Assert.Equal("image/jpeg", ok.ContentType);
        Assert.Equal(jpegBytes, ok.FileContents);
        Assert.True(ok.EnableRangeProcessing);
        Assert.Equal("private, max-age=300", routes.Response.Headers.CacheControl.ToString());

        var deletedFile = staged.Put(StagedFiles.File(Workspace, contentType: "image/jpeg", stagingDeleted: true));
        var gone = await routes.Preview(deletedFile.Id, CancellationToken.None);
        Assert.Equal((StatusCodes.Status404NotFound, StoreFailureCodes.NotFound), Refusal(gone));

        var unconfigured = await Routes(server, new References(false), Unconfigured(), staged: staged).Preview(imageFile.Id, CancellationToken.None);
        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.NotConfigured), Refusal(unconfigured));
    }

    // ----- The internal routes -----

    internal sealed class Heard : IAgentRunNotifier, IPublishingNotifier
    {
        public List<(Guid Workspace, Guid Media)> Stored { get; } = [];

        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
        {
            Stored.Add((workspaceId, mediaId));
            return Task.CompletedTask;
        }

        /// <summary>Each AI-made file announced, in order.</summary>
        public List<(Guid Workspace, Guid Media, string Kind, string Origin)> Made { get; } = [];

        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct)
        {
            lock (Made) Made.Add((workspaceId, mediaId, kind, origin));
            return Task.CompletedTask;
        }

        /// <summary>Each draft change the screen was told of, in order: edited, or removed.</summary>
        public List<(Guid Draft, bool Removed)> Drafts { get; } = [];

        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct)
        {
            lock (Drafts) Drafts.Add((draftId, false));
            return Task.CompletedTask;
        }

        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct)
        {
            lock (Drafts) Drafts.Add((draftId, true));
            return Task.CompletedTask;
        }

        public List<(Guid Workflow, string Status, string Step)> Progress { get; } = [];

        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepLogSeq, CancellationToken ct)
        {
            Progress.Add((runId, status, currentStep));
            return Task.CompletedTask;
        }

        /// <summary>Each post change the screen was told of, in order; told from timer threads, so kept under a lock.</summary>
        public List<(Guid Post, string Status)> Posts { get; } = [];

        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct)
        {
            lock (Posts) Posts.Add((postId, status));
            return Task.CompletedTask;
        }

        /// <summary>Each post deletion the screen was told of, in order.</summary>
        public List<Guid> Removed { get; } = [];

        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct)
        {
            lock (Removed) Removed.Add(postId);
            return Task.CompletedTask;
        }
    }

    private static MediaServerInternalController Internal(string? caller, Heard heard, StagedFiles? staged = null)
    {
        var context = new DefaultHttpContext();
        if (caller is not null) context.Items[ApiCallerKeys.CallerItem] = caller;
        return new MediaServerInternalController(
            staged ?? new StagedFiles(), null!, heard, new RepurposeWorkQueue(), new Server(), new StagingCalls(),
            NullLogger<MediaServerInternalController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }

    [Theory]
    [InlineData(null)]
    [InlineData("geek-crawler-rag")]
    [InlineData("legacy")]
    public async Task Only_the_media_servers_own_key_opens_the_internal_routes(string? caller)
    {
        var heard = new Heard();
        var routes = Internal(caller, heard);

        var report = await routes.MediaEvents(new(MediaServerInternalController.MediaStoredEvent, Workspace, Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, Refusal(report).Status);
        Assert.Empty(heard.Stored);
    }

    [Fact]
    public async Task A_stored_upload_is_recorded_as_stored_and_told_to_its_workspace()
    {
        var heard = new Heard();
        var staged = new StagedFiles();
        var media = staged.Put(StagedFiles.File(Workspace, stored: false)).Id;
        var routes = Internal(RepurposingMediaSettings.Caller, heard, staged);

        var answer = await routes.MediaEvents(new(MediaServerInternalController.MediaStoredEvent, Workspace, media), CancellationToken.None);

        Assert.IsType<AcceptedResult>(answer);
        Assert.Equal(StagedFiles.Noon, staged.Row(media)!.StoredAt);
        Assert.Equal([(Workspace, media)], heard.Stored);

        // The same report again, a resend, changes nothing and is taken.
        Assert.IsType<AcceptedResult>(await routes.MediaEvents(new(MediaServerInternalController.MediaStoredEvent, Workspace, media), CancellationToken.None));
    }

    [Fact]
    public async Task A_stored_report_for_a_file_with_no_record_is_not_found_and_tells_no_one()
    {
        var heard = new Heard();
        var staged = new StagedFiles();
        var elsewhere = staged.Put(StagedFiles.File(Guid.NewGuid(), stored: false)).Id;

        foreach (var media in new[] { Guid.NewGuid(), elsewhere })
        {
            var answer = await Internal(RepurposingMediaSettings.Caller, heard, staged)
                .MediaEvents(new(MediaServerInternalController.MediaStoredEvent, Workspace, media), CancellationToken.None);

            Assert.Equal((StatusCodes.Status404NotFound, StoreFailureCodes.NotFound), Refusal(answer));
        }

        Assert.Null(staged.Row(elsewhere)!.StoredAt);
        Assert.Empty(heard.Stored);
    }

    [Fact]
    public async Task A_stored_report_the_store_cannot_write_is_503_so_the_server_sends_it_again()
    {
        var heard = new Heard();
        var staged = new StagedFiles { WriteRefusal = StoreFailureCodes.StoreUnavailable };

        var answer = await Internal(RepurposingMediaSettings.Caller, heard, staged)
            .MediaEvents(new(MediaServerInternalController.MediaStoredEvent, Workspace, Guid.NewGuid()), CancellationToken.None);

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.StoreUnavailable), Refusal(answer));
        Assert.Empty(heard.Stored);
    }

    [Theory]
    [InlineData("media_deleted", true, true)]
    [InlineData(null, true, true)]
    [InlineData(MediaServerInternalController.MediaStoredEvent, false, true)]
    [InlineData(MediaServerInternalController.MediaStoredEvent, true, false)]
    public async Task A_report_that_is_not_one_GeekAPI_takes_is_refused(string? type, bool withWorkspace, bool withMedia)
    {
        var heard = new Heard();

        var answer = await Internal(RepurposingMediaSettings.Caller, heard)
            .MediaEvents(new(type, withWorkspace ? Workspace : null, withMedia ? Guid.NewGuid() : null), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, StoreFailureCodes.InvalidRequest), Refusal(answer));
        Assert.Empty(heard.Stored);
    }

    // ----- The client -----

    private sealed class Answering(HttpStatusCode status, string? body = null, Exception? fault = null) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            if (fault is not null) throw fault;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"),
            });
        }
    }

    private static VpsMediaClient Client(Answering handler, RepurposingMediaSettings? settings = null)
    {
        settings ??= Configured();
        var http = new HttpClient(handler) { BaseAddress = settings.BaseUrl ?? new Uri("https://unused.test/") };
        return new VpsMediaClient(http, settings, new MediaUploadTokenSigner(settings, TimeProvider.System), NullLogger<VpsMediaClient>.Instance);
    }

    [Fact]
    public async Task The_client_reads_the_workspaces_files_newest_first()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var handler = new Answering(HttpStatusCode.OK, $$"""
            {"usedBytes": 30, "media": [
              {"mediaId": "{{older}}", "kind": "source", "contentType": "video/mp4", "bytes": 10, "name": "a.mp4", "createdAt": "2026-12-01T00:00:00Z"},
              {"mediaId": "{{newer}}", "kind": "derived", "contentType": "video/mp4", "bytes": 20, "name": "clip.mp4", "createdAt": "2026-12-02T00:00:00Z"}
            ]}
            """);

        var listed = await Client(handler).ListAsync(Workspace, CancellationToken.None);

        Assert.True(listed.IsSuccess, listed.Error);
        Assert.Equal(30, listed.Value!.UsedBytes);
        Assert.Equal([newer, older], listed.Value.Media.Select(m => m.MediaId));
        Assert.Equal($"https://media.site.test/internal/media/{Workspace:D}", handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{\"media\": []}")]
    [InlineData(HttpStatusCode.OK, "{\"usedBytes\": 1, \"media\": [{\"mediaId\": \"00000000-0000-0000-0000-000000000000\", \"kind\": \"source\", \"contentType\": \"video/mp4\", \"bytes\": 1, \"name\": \"a\", \"createdAt\": \"2026-12-01T00:00:00Z\"}]}")]
    [InlineData(HttpStatusCode.OK, "{\"usedBytes\": 1, \"media\": [{\"mediaId\": \"11111111-1111-1111-1111-111111111111\", \"kind\": \"other\", \"contentType\": \"video/mp4\", \"bytes\": 1, \"name\": \"a\", \"createdAt\": \"2026-12-01T00:00:00Z\"}]}")]
    [InlineData(HttpStatusCode.OK, "{\"usedBytes\": 1, \"media\": [{\"mediaId\": \"11111111-1111-1111-1111-111111111111\", \"kind\": \"source\", \"contentType\": \"video/mp4\", \"bytes\": 1, \"name\": \"a\"}]}")]
    public async Task A_list_the_client_cannot_read_is_media_unavailable_never_an_empty_list(HttpStatusCode status, string body)
    {
        var listed = await Client(new Answering(status, body)).ListAsync(Workspace, CancellationToken.None);

        Assert.False(listed.IsSuccess);
        Assert.Equal(StoreFailureCodes.MediaUnavailable, listed.ErrorCode);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_media_unavailable()
    {
        var listed = await Client(new Answering(HttpStatusCode.OK, fault: new HttpRequestException("refused"))).ListAsync(Workspace, CancellationToken.None);
        var deleted = await Client(new Answering(HttpStatusCode.OK, fault: new TaskCanceledException("late"))).DeleteAsync(Workspace, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(StoreFailureCodes.MediaUnavailable, listed.ErrorCode);
        Assert.Equal(StoreFailureCodes.MediaUnavailable, deleted.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, true, null)]
    [InlineData(HttpStatusCode.NotFound, false, StoreFailureCodes.NotFound)]
    [InlineData(HttpStatusCode.OK, false, StoreFailureCodes.MediaUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError, false, StoreFailureCodes.MediaUnavailable)]
    public async Task A_delete_is_done_only_on_the_servers_no_content(HttpStatusCode status, bool done, string? code)
    {
        var media = Guid.NewGuid();
        var handler = new Answering(status);

        var deleted = await Client(handler).DeleteAsync(Workspace, media, CancellationToken.None);

        Assert.Equal(done, deleted.IsSuccess);
        Assert.Equal(code, deleted.ErrorCode);
        Assert.Equal(HttpMethod.Delete, handler.Requests.Single().Method);
        Assert.EndsWith($"/internal/media/{Workspace:D}/{media:D}", handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Without_a_media_server_the_client_sends_nothing()
    {
        var handler = new Answering(HttpStatusCode.OK, "{}");

        var listed = await Client(handler, Unconfigured()).ListAsync(Workspace, CancellationToken.None);
        var uploaded = await Client(handler, Unconfigured()).UploadAsync(Workspace, Guid.NewGuid(), "application/pdf", [1], 10, "a.pdf", CancellationToken.None);
        var fetched = await Client(handler, Unconfigured()).FetchAsync(Workspace, Guid.NewGuid(), 10, CancellationToken.None);

        Assert.Equal(StoreFailureCodes.NotConfigured, listed.ErrorCode);
        Assert.Equal(StoreFailureCodes.NotConfigured, uploaded.ErrorCode);
        Assert.Equal(StoreFailureCodes.NotConfigured, fetched.ErrorCode);
        Assert.Empty(handler.Requests);
    }

    // ----- A file GeekAPI made: its upload and its fetch -----

    /// <summary>One request as the media server saw it, its body read before the client let go of it.</summary>
    private sealed record Sent(HttpMethod Method, Uri Address, string? Authorization, string? ContentType, long? Length, byte[] Body);

    private sealed class Capturing(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<Sent> Seen { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            Seen.Add(new Sent(request.Method, request.RequestUri!, request.Headers.Authorization?.ToString(), request.Content?.Headers.ContentType?.MediaType,
                request.Content?.Headers.ContentLength, body));
            return answer(request);
        }
    }

    private static VpsMediaClient Client(Capturing handler, LoggedLines<VpsMediaClient>? logged = null)
    {
        var settings = Configured();
        return new VpsMediaClient(new HttpClient(handler) { BaseAddress = settings.BaseUrl }, settings, new MediaUploadTokenSigner(settings, TimeProvider.System),
            (Microsoft.Extensions.Logging.ILogger<VpsMediaClient>?)logged ?? NullLogger<VpsMediaClient>.Instance);
    }

    private static HttpResponseMessage Refused(HttpStatusCode status, string error, string code) =>
        new(status) { Content = new StringContent($$"""{"error":"{{error}}","code":"{{code}}"}""", Encoding.UTF8, "application/json") };

    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7 a carousel GeekAPI drew");

    [Fact]
    public async Task GeekAPIs_own_upload_sends_the_file_whole_with_a_token_signed_for_that_file_alone()
    {
        var media = Guid.NewGuid();
        var handler = new Capturing(_ => new HttpResponseMessage(HttpStatusCode.Created));

        var uploaded = await Client(handler).UploadAsync(Workspace, media, "application/pdf", Pdf, 5_000, "Shorter close.pdf", CancellationToken.None);

        Assert.True(uploaded.IsSuccess, uploaded.Error);
        var sent = Assert.Single(handler.Seen);
        Assert.Equal((HttpMethod.Post, "https://media.site.test/upload", "application/pdf", (long?)Pdf.Length),
            (sent.Method, sent.Address.AbsoluteUri, sent.ContentType, sent.Length));
        Assert.Equal(Pdf, sent.Body);
        Assert.StartsWith("Bearer ", sent.Authorization, StringComparison.Ordinal);
        var token = new JsonWebToken(sent.Authorization!["Bearer ".Length..]);
        Assert.Equal(MediaUploadToken.Audience, Assert.Single(token.Audiences));
        Assert.Equal(
            (Workspace.ToString("D"), media.ToString("D"), "application/pdf", Pdf.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), "5000", "Shorter close.pdf"),
            (token.GetClaim(MediaUploadToken.WorkspaceClaim).Value, token.GetClaim(MediaUploadToken.MediaClaim).Value,
             token.GetClaim(MediaUploadToken.ContentTypeClaim).Value, token.GetClaim(MediaUploadToken.MaxBytesClaim).Value,
             token.GetClaim(MediaUploadToken.QuotaClaim).Value, token.GetClaim(MediaUploadToken.NameClaim).Value));
    }

    [Fact]
    public async Task An_upload_past_the_quota_is_a_conflict_in_the_servers_words()
    {
        const string words = "This file would take the workspace past its storage quota. Delete files you no longer need, then try again.";
        var handler = new Capturing(_ => Refused(HttpStatusCode.Conflict, words, "quota"));

        var uploaded = await Client(handler).UploadAsync(Workspace, Guid.NewGuid(), "application/pdf", Pdf, 5_000, "a.pdf", CancellationToken.None);

        Assert.Equal((words, StoreFailureCodes.Conflict), (uploaded.Error, uploaded.ErrorCode));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, "conflict")]
    [InlineData(HttpStatusCode.Unauthorized, "unauthorized")]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, "invalid_request")]
    [InlineData(HttpStatusCode.InsufficientStorage, "disk_full")]
    [InlineData(HttpStatusCode.InternalServerError, "failed")]
    public async Task Any_other_refused_upload_is_media_unavailable_with_the_status_and_the_servers_words(HttpStatusCode status, string code)
    {
        var logged = new LoggedLines<VpsMediaClient>();
        var handler = new Capturing(_ => Refused(status, "Nothing was stored.", code));

        var uploaded = await Client(handler, logged).UploadAsync(Workspace, Guid.NewGuid(), "application/pdf", Pdf, 5_000, "a.pdf", CancellationToken.None);

        Assert.Equal(StoreFailureCodes.MediaUnavailable, uploaded.ErrorCode);
        Assert.Equal($"The media server did not store the file (HTTP {(int)status}: Nothing was stored.).", uploaded.Error);
        var token = handler.Seen.Single().Authorization!["Bearer ".Length..];
        var line = Assert.Single(logged.Lines);
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Error, line.Level);
        Assert.DoesNotContain(token, line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_fetch_reads_the_whole_file_through_its_signed_one_hour_address()
    {
        var media = Guid.NewGuid();
        var handler = new Capturing(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Pdf) });

        var fetched = await Client(handler).FetchAsync(Workspace, media, 1_000, CancellationToken.None);

        Assert.Equal(Pdf, fetched.Value);
        var sent = Assert.Single(handler.Seen);
        Assert.Equal(HttpMethod.Get, sent.Method);
        Assert.StartsWith("https://media.site.test/m/", sent.Address.AbsoluteUri, StringComparison.Ordinal);
        var token = new JsonWebToken(sent.Address.Segments[^1]);
        Assert.Equal(MediaFetchToken.Audience, Assert.Single(token.Audiences));
        Assert.Equal((Workspace.ToString("D"), media.ToString("D")),
            (token.GetClaim(MediaUploadToken.WorkspaceClaim).Value, token.GetClaim(MediaUploadToken.MediaClaim).Value));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, 10, StoreFailureCodes.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized, 10, StoreFailureCodes.MediaUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError, 10, StoreFailureCodes.MediaUnavailable)]
    [InlineData(HttpStatusCode.OK, 0, StoreFailureCodes.MediaUnavailable)]
    [InlineData(HttpStatusCode.OK, 2_000, StoreFailureCodes.MediaUnavailable)]
    public async Task A_fetch_that_is_not_the_whole_file_within_its_limit_is_a_failure_never_bytes(HttpStatusCode status, int bytes, string code)
    {
        var logged = new LoggedLines<VpsMediaClient>();
        var handler = new Capturing(_ => new HttpResponseMessage(status) { Content = new ByteArrayContent(new byte[bytes]) });

        var fetched = await Client(handler, logged).FetchAsync(Workspace, Guid.NewGuid(), 1_000, CancellationToken.None);

        Assert.Equal(code, fetched.ErrorCode);
        Assert.Null(fetched.Value);
        var token = handler.Seen.Single().Address.Segments[^1];
        Assert.DoesNotContain(logged.Lines, line => line.Text.Contains(token, StringComparison.Ordinal));
    }
}
