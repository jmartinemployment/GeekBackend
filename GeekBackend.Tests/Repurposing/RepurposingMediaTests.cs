using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using GeekAPI.Auth;
using GeekAPI.Controllers.Repurposing;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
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
/// forge, routes that keep a tenant to its own files and its quota, a delete refused while a file is used, internal routes only the
/// media server's own key opens, and a client that never reads a failure as "no files".
/// </summary>
public sealed class RepurposingMediaTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a1");
    private static readonly Guid Tenant = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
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
        var signed = new MediaUploadTokenSigner(Configured(), time).Create(Tenant, media, "video/mp4", 1234, Quota, "talk.mp4");

        Assert.Equal(new DateTimeOffset(2026, 12, 2, 20, 15, 0, TimeSpan.Zero), signed.ExpiresAt);
        var result = await ValidateAsync(signed.Token, Key, time.GetUtcNow());
        Assert.True(result.IsValid, result.Exception?.Message);
        var jwt = (JsonWebToken)result.SecurityToken;
        Assert.Equal("ES256", jwt.Alg);
        Assert.Equal(Tenant.ToString("D"), jwt.GetClaim(MediaUploadToken.TenantClaim).Value);
        Assert.Equal(media.ToString("D"), jwt.GetClaim(MediaUploadToken.MediaClaim).Value);
        Assert.Equal("video/mp4", jwt.GetClaim(MediaUploadToken.ContentTypeClaim).Value);
        Assert.Equal(1234L, jwt.GetPayloadValue<long>(MediaUploadToken.MaxBytesClaim));
        Assert.Equal(Quota, jwt.GetPayloadValue<long>(MediaUploadToken.QuotaClaim));
        Assert.Equal("talk.mp4", jwt.GetClaim(MediaUploadToken.NameClaim).Value);

        Assert.False((await ValidateAsync(signed.Token, Key, time.GetUtcNow().AddMinutes(15))).IsValid);
    }

    [Fact]
    public async Task A_token_with_a_changed_tenant_or_signed_by_another_key_is_refused()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.Zero));
        var token = new MediaUploadTokenSigner(Configured(), time).Create(Tenant, Guid.NewGuid(), "video/mp4", 10, Quota, "a.mp4").Token;

        var parts = token.Split('.');
        var payload = Encoding.UTF8.GetString(Base64UrlEncoder.DecodeBytes(parts[1])).Replace(Tenant.ToString("D"), Guid.NewGuid().ToString("D"), StringComparison.Ordinal);
        var tampered = $"{parts[0]}.{Base64UrlEncoder.Encode(payload)}.{parts[2]}";
        Assert.False((await ValidateAsync(tampered, Key, time.GetUtcNow())).IsValid);

        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False((await ValidateAsync(token, other, time.GetUtcNow())).IsValid);
    }

    [Fact]
    public void Without_a_media_server_nothing_is_signed()
    {
        var signer = new MediaUploadTokenSigner(Unconfigured(), TimeProvider.System);
        Assert.Throws<InvalidOperationException>(() => signer.Create(Tenant, Guid.NewGuid(), "video/mp4", 10, Quota, "a.mp4"));
        Assert.Throws<InvalidOperationException>(() => signer.CreateFetchAddress(Tenant, Guid.NewGuid()));
    }

    [Fact]
    public async Task A_fetch_address_reads_one_file_for_an_hour_and_its_token_is_not_an_upload_token()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 12, 2, 20, 0, 0, TimeSpan.Zero));
        var media = Guid.NewGuid();
        var fetch = new MediaUploadTokenSigner(Configured("https://media.site.test/"), time).CreateFetchAddress(Tenant, media);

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
        Assert.Equal(Tenant.ToString("D"), jwt.GetClaim(MediaUploadToken.TenantClaim).Value);
        Assert.Equal(media.ToString("D"), jwt.GetClaim(MediaUploadToken.MediaClaim).Value);
        Assert.Equal(3600, jwt.GetPayloadValue<long>("exp") - jwt.GetPayloadValue<long>("iat"));
        Assert.False(jwt.TryGetPayloadValue<string>(MediaUploadToken.ContentTypeClaim, out _));
    }

    // ----- The routes -----

    private sealed class OneTenant(long quota = Quota) : IRepurposingTenantStore
    {
        public bool Exists { get; init; } = true;

        public Task<Result<RepurposingTenant>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<RepurposingTenant>.Success(new RepurposingTenant(Tenant, ownerUserId, "Geek", quota, DateTimeOffset.UtcNow)));

        public Task<Result<RepurposingTenant>> GetAsync(Guid tenantId, CancellationToken ct = default) =>
            Task.FromResult(Exists && tenantId == Tenant
                ? Result<RepurposingTenant>.Success(new RepurposingTenant(Tenant, Owner, "Geek", quota, DateTimeOffset.UtcNow))
                : Result<RepurposingTenant>.Failure("No tenant has that id.", RepurposingFailureCodes.NotFound));

        public Task<Result<RepurposingTenant>> CreateAsync(CreateRepurposingTenantCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>Answers whether a file is used: yes, no, or a failure.</summary>
    private sealed class References(bool referenced, string? failure = null) : IRepurposeWorkflowStore
    {
        public List<(Guid Tenant, Guid Media)> Asked { get; } = [];

        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default)
        {
            Asked.Add((tenantId, mediaId));
            return Task.FromResult(failure is null
                ? Result<MediaReference>.Success(new MediaReference(mediaId, referenced))
                : Result<MediaReference>.Failure("The store is down.", failure));
        }

        public Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The media server as GeekAPI sees it: a list it answers or a failure, and every delete it was asked for.</summary>
    private sealed class Server(long used = 0, string? failure = null) : IVpsMediaClient
    {
        public List<(Guid Tenant, Guid Media)> Deleted { get; } = [];
        public List<Guid> Listed { get; } = [];

        public Task<Result<TenantMedia>> ListAsync(Guid tenantId, CancellationToken ct)
        {
            Listed.Add(tenantId);
            return Task.FromResult(failure is null
                ? Result<TenantMedia>.Success(new TenantMedia(
                    [new MediaItem(Guid.NewGuid(), MediaKinds.Source, "video/mp4", used, "talk.mp4", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch.AddDays(14))], used))
                : Result<TenantMedia>.Failure("The media server could not be reached just now.", failure));
        }

        public Task<Result<bool>> DeleteAsync(Guid tenantId, Guid mediaId, CancellationToken ct)
        {
            Deleted.Add((tenantId, mediaId));
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<bool>> QueueTranscriptionAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Result<bool>> QueueSliceAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static RepurposingMediaController Routes(Server server, References references, RepurposingMediaSettings? settings = null, long quota = Quota)
    {
        settings ??= Configured();
        return new RepurposingMediaController(new OneTenant(quota), references, server, new MediaUploadTokenSigner(settings, TimeProvider.System), settings)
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

    private static readonly RepurposingMediaController.UploadTokenRequest Talk = new("talk.mp4", "video/mp4", 2_000_000_000);

    [Fact]
    public async Task Without_a_media_server_every_route_says_so()
    {
        var server = new Server();
        var routes = Routes(server, new References(false), Unconfigured());

        foreach (var answer in new[]
                 {
                     await routes.CreateUploadToken(Talk, CancellationToken.None),
                     await routes.List(CancellationToken.None),
                     await routes.Delete(Guid.NewGuid(), CancellationToken.None),
                 })
        {
            Assert.Equal((StatusCodes.Status503ServiceUnavailable, RepurposingFailureCodes.NotConfigured), Refusal(answer));
        }

        Assert.Empty(server.Listed);
        Assert.Empty(server.Deleted);
    }

    [Fact]
    public async Task A_token_is_for_a_new_file_of_the_persons_own_tenant_sent_to_the_servers_upload_address()
    {
        var server = new Server(used: 1_000_000_000);

        var answer = await Routes(server, new References(false)).CreateUploadToken(Talk, CancellationToken.None);

        var view = Assert.IsType<RepurposingMediaController.UploadTokenView>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal("https://media.site.test/upload", view.UploadUrl);
        Assert.Equal(Talk.Bytes, view.MaxBytes);
        Assert.NotEqual(Guid.Empty, view.MediaId);
        var jwt = new JsonWebToken(view.Token);
        Assert.Equal(Tenant.ToString("D"), jwt.GetClaim(MediaUploadToken.TenantClaim).Value);
        Assert.Equal(view.MediaId.ToString("D"), jwt.GetClaim(MediaUploadToken.MediaClaim).Value);
        Assert.Equal([Tenant], server.Listed);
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

        Assert.Equal((StatusCodes.Status400BadRequest, RepurposingFailureCodes.InvalidRequest), Refusal(answer));
        Assert.Empty(server.Listed);
    }

    [Fact]
    public async Task A_file_that_would_take_the_workspace_past_its_quota_is_refused()
    {
        var answer = await Routes(new Server(used: Quota - 1_000_000_000), new References(false)).CreateUploadToken(Talk, CancellationToken.None);

        Assert.Equal((StatusCodes.Status409Conflict, RepurposingFailureCodes.Conflict), Refusal(answer));
    }

    [Fact]
    public async Task A_media_server_that_cannot_answer_is_said_and_no_token_is_signed()
    {
        var answer = await Routes(new Server(failure: RepurposingFailureCodes.MediaUnavailable), new References(false)).CreateUploadToken(Talk, CancellationToken.None);

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, RepurposingFailureCodes.MediaUnavailable), Refusal(answer));
    }

    [Fact]
    public async Task The_list_is_the_tenants_files_with_its_quota()
    {
        var answer = await Routes(new Server(used: 42), new References(false)).List(CancellationToken.None);

        var view = Assert.IsType<RepurposingMediaController.MediaView>(Assert.IsType<OkObjectResult>(answer).Value);
        Assert.Equal(42, view.UsedBytes);
        Assert.Equal(Quota, view.QuotaBytes);
        Assert.Single(view.Media);
    }

    [Fact]
    public async Task A_file_a_run_or_a_post_still_uses_is_not_deleted()
    {
        var server = new Server();
        var media = Guid.NewGuid();

        var answer = await Routes(server, new References(referenced: true)).Delete(media, CancellationToken.None);

        Assert.Equal((StatusCodes.Status409Conflict, RepurposingFailureCodes.Conflict), Refusal(answer));
        Assert.Empty(server.Deleted);
    }

    [Fact]
    public async Task A_file_whose_use_cannot_be_read_is_not_deleted()
    {
        var server = new Server();

        var answer = await Routes(server, new References(false, RepurposingFailureCodes.StoreUnavailable)).Delete(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Refusal(answer).Status);
        Assert.Empty(server.Deleted);
    }

    [Fact]
    public async Task A_file_nothing_uses_is_deleted_from_the_persons_own_tenant()
    {
        var server = new Server();
        var references = new References(false);
        var media = Guid.NewGuid();

        var answer = await Routes(server, references).Delete(media, CancellationToken.None);

        Assert.IsType<NoContentResult>(answer);
        Assert.Equal([(Tenant, media)], references.Asked);
        Assert.Equal([(Tenant, media)], server.Deleted);
    }

    [Theory]
    [InlineData("C:\\Users\\me\\Videos\\talk.mp4", "talk.mp4")]
    [InlineData("/home/me/talk.mov", "talk.mov")]
    [InlineData("  talk.webm  ", "talk.webm")]
    public void A_file_name_keeps_only_the_name(string given, string kept)
    {
        Assert.Equal(kept, RepurposingMediaController.NameOf(given));
    }

    // ----- The internal routes -----

    internal sealed class Heard : IRepurposeProgressNotifier, IPublishingNotifier
    {
        public List<(Guid Tenant, Guid Media)> Stored { get; } = [];

        public Task MediaStoredAsync(Guid tenantId, Guid mediaId, CancellationToken ct)
        {
            Stored.Add((tenantId, mediaId));
            return Task.CompletedTask;
        }

        public List<(Guid Workflow, string Status, string Step)> Progress { get; } = [];

        public Task WorkflowProgressAsync(Guid tenantId, Guid workflowId, string status, string currentStep, long? stepLogSeq, CancellationToken ct)
        {
            Progress.Add((workflowId, status, currentStep));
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

    private static RepurposingMediaInternalController Internal(string? caller, Heard heard, References? references = null, bool tenantExists = true)
    {
        var context = new DefaultHttpContext();
        if (caller is not null) context.Items[ApiCallerKeys.CallerItem] = caller;
        return new RepurposingMediaInternalController(
            new OneTenant { Exists = tenantExists }, references ?? new References(false), heard, new RepurposeWorkQueue(),
            NullLogger<RepurposingMediaInternalController>.Instance)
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
        var references = new References(false);
        var routes = Internal(caller, heard, references);

        var report = await routes.MediaEvents(new(RepurposingMediaInternalController.MediaStoredEvent, Tenant, Guid.NewGuid()), CancellationToken.None);
        var referenced = await routes.Referenced(Tenant, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, Refusal(report).Status);
        Assert.Equal(StatusCodes.Status403Forbidden, Refusal(referenced).Status);
        Assert.Empty(heard.Stored);
        Assert.Empty(references.Asked);
    }

    [Fact]
    public async Task A_stored_upload_is_told_to_its_tenant()
    {
        var heard = new Heard();
        var media = Guid.NewGuid();

        var answer = await Internal(RepurposingMediaSettings.Caller, heard).MediaEvents(new(RepurposingMediaInternalController.MediaStoredEvent, Tenant, media), CancellationToken.None);

        Assert.IsType<AcceptedResult>(answer);
        Assert.Equal([(Tenant, media)], heard.Stored);
    }

    [Fact]
    public async Task A_report_for_a_tenant_that_does_not_exist_is_not_found_and_tells_no_one()
    {
        var heard = new Heard();

        var answer = await Internal(RepurposingMediaSettings.Caller, heard, tenantExists: false)
            .MediaEvents(new(RepurposingMediaInternalController.MediaStoredEvent, Tenant, Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(StatusCodes.Status404NotFound, Refusal(answer).Status);
        Assert.Empty(heard.Stored);
    }

    [Theory]
    [InlineData("media_deleted", true, true)]
    [InlineData(null, true, true)]
    [InlineData(RepurposingMediaInternalController.MediaStoredEvent, false, true)]
    [InlineData(RepurposingMediaInternalController.MediaStoredEvent, true, false)]
    public async Task A_report_that_is_not_one_GeekAPI_takes_is_refused(string? type, bool withTenant, bool withMedia)
    {
        var heard = new Heard();

        var answer = await Internal(RepurposingMediaSettings.Caller, heard)
            .MediaEvents(new(type, withTenant ? Tenant : null, withMedia ? Guid.NewGuid() : null), CancellationToken.None);

        Assert.Equal((StatusCodes.Status400BadRequest, RepurposingFailureCodes.InvalidRequest), Refusal(answer));
        Assert.Empty(heard.Stored);
    }

    [Fact]
    public async Task The_sweep_hears_whether_a_file_is_used_and_a_store_fault_is_never_read_as_no()
    {
        var used = await Internal(RepurposingMediaSettings.Caller, new Heard(), new References(true)).Referenced(Tenant, Guid.NewGuid(), CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(used);
        Assert.True((bool)ok.Value!.GetType().GetProperty("referenced")!.GetValue(ok.Value)!);

        var down = await Internal(RepurposingMediaSettings.Caller, new Heard(), new References(false, RepurposingFailureCodes.StoreUnavailable))
            .Referenced(Tenant, Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Refusal(down).Status);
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
        return new VpsMediaClient(http, settings, NullLogger<VpsMediaClient>.Instance);
    }

    [Fact]
    public async Task The_client_reads_the_tenants_files_newest_first()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var handler = new Answering(HttpStatusCode.OK, $$"""
            {"usedBytes": 30, "media": [
              {"mediaId": "{{older}}", "kind": "source", "contentType": "video/mp4", "bytes": 10, "name": "a.mp4", "createdAt": "2026-12-01T00:00:00Z", "deletesAt": "2026-12-15T00:00:00Z"},
              {"mediaId": "{{newer}}", "kind": "derived", "contentType": "video/mp4", "bytes": 20, "name": "clip.mp4", "createdAt": "2026-12-02T00:00:00Z", "deletesAt": null}
            ]}
            """);

        var listed = await Client(handler).ListAsync(Tenant, CancellationToken.None);

        Assert.True(listed.IsSuccess, listed.Error);
        Assert.Equal(30, listed.Value!.UsedBytes);
        Assert.Equal([newer, older], listed.Value.Media.Select(m => m.MediaId));
        Assert.Equal($"https://media.site.test/internal/media/{Tenant:D}", handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.NotFound, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{\"media\": []}")]
    [InlineData(HttpStatusCode.OK, "{\"usedBytes\": 1, \"media\": [{\"mediaId\": \"00000000-0000-0000-0000-000000000000\", \"kind\": \"source\", \"contentType\": \"video/mp4\", \"bytes\": 1, \"name\": \"a\", \"createdAt\": \"2026-12-01T00:00:00Z\"}]}")]
    [InlineData(HttpStatusCode.OK, "{\"usedBytes\": 1, \"media\": [{\"mediaId\": \"11111111-1111-1111-1111-111111111111\", \"kind\": \"other\", \"contentType\": \"video/mp4\", \"bytes\": 1, \"name\": \"a\", \"createdAt\": \"2026-12-01T00:00:00Z\"}]}")]
    public async Task A_list_the_client_cannot_read_is_media_unavailable_never_an_empty_list(HttpStatusCode status, string body)
    {
        var listed = await Client(new Answering(status, body)).ListAsync(Tenant, CancellationToken.None);

        Assert.False(listed.IsSuccess);
        Assert.Equal(RepurposingFailureCodes.MediaUnavailable, listed.ErrorCode);
    }

    [Fact]
    public async Task A_server_that_cannot_be_reached_is_media_unavailable()
    {
        var listed = await Client(new Answering(HttpStatusCode.OK, fault: new HttpRequestException("refused"))).ListAsync(Tenant, CancellationToken.None);
        var deleted = await Client(new Answering(HttpStatusCode.OK, fault: new TaskCanceledException("late"))).DeleteAsync(Tenant, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(RepurposingFailureCodes.MediaUnavailable, listed.ErrorCode);
        Assert.Equal(RepurposingFailureCodes.MediaUnavailable, deleted.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.NoContent, true, null)]
    [InlineData(HttpStatusCode.NotFound, false, RepurposingFailureCodes.NotFound)]
    [InlineData(HttpStatusCode.OK, false, RepurposingFailureCodes.MediaUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError, false, RepurposingFailureCodes.MediaUnavailable)]
    public async Task A_delete_is_done_only_on_the_servers_no_content(HttpStatusCode status, bool done, string? code)
    {
        var media = Guid.NewGuid();
        var handler = new Answering(status);

        var deleted = await Client(handler).DeleteAsync(Tenant, media, CancellationToken.None);

        Assert.Equal(done, deleted.IsSuccess);
        Assert.Equal(code, deleted.ErrorCode);
        Assert.Equal(HttpMethod.Delete, handler.Requests.Single().Method);
        Assert.EndsWith($"/internal/media/{Tenant:D}/{media:D}", handler.Requests.Single().RequestUri!.AbsoluteUri);
    }

    [Fact]
    public async Task Without_a_media_server_the_client_sends_nothing()
    {
        var handler = new Answering(HttpStatusCode.OK, "{}");

        var listed = await Client(handler, Unconfigured()).ListAsync(Tenant, CancellationToken.None);

        Assert.Equal(RepurposingFailureCodes.NotConfigured, listed.ErrorCode);
        Assert.Empty(handler.Requests);
    }
}
