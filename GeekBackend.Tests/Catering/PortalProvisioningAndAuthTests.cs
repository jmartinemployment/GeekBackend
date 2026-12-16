using System.Security.Claims;
using System.Text;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Catering;
using GeekAPI.HttpClients;
using GeekAPI.Services.Catering;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GeekBackend.Tests.Catering;

public sealed class PortalProvisioningAndAuthTests
{
    private sealed class FakeBusinessStore : ICateringBusinessStore
    {
        public Dictionary<Guid, CateringBusiness> Businesses { get; } = [];
        public Dictionary<string, CateringPortalAlias> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<(string Hash, string Kind), Guid> TokenIndex { get; } = [];
        public Dictionary<string, Guid> SaasProvisions { get; } = new(StringComparer.Ordinal);
        public int ProvisionCalls { get; private set; }

        public Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default)
        {
            ProvisionCalls++;
            var id = Guid.NewGuid();
            var b = new CateringBusiness(id, command.Name, command.Slug, null, command.OwnerEmail, $"{{\"displayName\":\"{command.Name}\"}}", DateTime.UtcNow);
            var loc = new CateringLocation(Guid.NewGuid(), command.LocationName, null, null, 0, command.TimeZone);
            Businesses[id] = b;
            return Task.FromResult(Result<ProvisionedCateringBusiness>.Success(new(b, loc)));
        }

        public Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Businesses.TryGetValue(id, out var b)
                ? Result<CateringBusiness>.Success(b)
                : Result<CateringBusiness>.Failure("Not found", CateringFailureCodes.NotFound));

        public Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default) =>
            Task.FromResult(Result<CateringBusiness>.Failure("Retired", CateringFailureCodes.NotFound));

        public Task<Result<CateringBusiness>> FindByVerifiedAliasAsync(string host, CancellationToken ct = default)
        {
            if (Aliases.TryGetValue(host, out var alias) && alias.Verified && Businesses.TryGetValue(alias.BusinessId, out var b))
                return Task.FromResult(Result<CateringBusiness>.Success(b));
            return Task.FromResult(Result<CateringBusiness>.Failure("No verified portal is served at that domain.", CateringFailureCodes.NotFound));
        }

        public Task<Result<IReadOnlyList<CateringBusiness>>> ListAllAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringBusiness>>.Success(Businesses.Values.ToList()));

        public Task<Result<IReadOnlyList<CateringPortalAlias>>> ListAliasesAsync(Guid businessId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringPortalAlias>>.Success(Aliases.Values.Where(a => a.BusinessId == businessId).ToList()));

        public Task<Result<CateringPortalAlias>> UpsertAliasAsync(Guid businessId, CateringPortalAliasCommand command, CancellationToken ct = default)
        {
            var alias = new CateringPortalAlias(command.Host, businessId, "custom", command.VerifiedAt, command.IsPrimary, command.VerificationJson, DateTime.UtcNow);
            Aliases[command.Host] = alias;
            return Task.FromResult(Result<CateringPortalAlias>.Success(alias));
        }

        public Task<Result<CateringPortalAlias>> MarkAliasVerifiedAsync(Guid businessId, string host, bool setPrimary, CancellationToken ct = default)
        {
            if (!Aliases.TryGetValue(host, out var existing) || existing.BusinessId != businessId)
                return Task.FromResult(Result<CateringPortalAlias>.Failure("Not found", CateringFailureCodes.NotFound));
            var updated = existing with { VerifiedAt = DateTime.UtcNow, IsPrimary = setPrimary || existing.IsPrimary };
            Aliases[host] = updated;
            return Task.FromResult(Result<CateringPortalAlias>.Success(updated));
        }

        public Task<Result<string>> RemoveAliasAsync(Guid businessId, string host, CancellationToken ct = default) =>
            Task.FromResult(Aliases.Remove(host)
                ? Result<string>.Success(host)
                : Result<string>.Failure("Not found", CateringFailureCodes.NotFound));

        public Task<Result<bool>> RecordTokenBusinessAsync(string tokenHash, string kind, Guid businessId, CancellationToken ct = default)
        {
            TokenIndex[(tokenHash, kind)] = businessId;
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<Guid>> FindBusinessByTokenHashAsync(string tokenHash, string kind, CancellationToken ct = default) =>
            Task.FromResult(TokenIndex.TryGetValue((tokenHash, kind), out var id)
                ? Result<Guid>.Success(id)
                : Result<Guid>.Failure("Not found", CateringFailureCodes.NotFound));

        public Task<Result<Guid>> FindSaasProvisionAsync(string idempotencyKey, CancellationToken ct = default) =>
            Task.FromResult(SaasProvisions.TryGetValue(idempotencyKey, out var id)
                ? Result<Guid>.Success(id)
                : Result<Guid>.Failure("Not found", CateringFailureCodes.NotFound));

        public Task<Result<bool>> RecordSaasProvisionAsync(string idempotencyKey, Guid businessId, string? ownerEmail, CancellationToken ct = default)
        {
            SaasProvisions[idempotencyKey] = businessId;
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringBusiness>>.Success(ids.Where(Businesses.ContainsKey).Select(id => Businesses[id]).ToList()));
        public Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default)
        {
            Businesses.Remove(id);
            return Task.FromResult(Result<Guid>.Success(id));
        }
    }

    private sealed class FakeOAuth : IGeekOAuthCateringMemberships
    {
        public int InviteCount { get; private set; }
        public Task<bool> GrantAsync(Guid businessId, string userId, IReadOnlyList<string> scopes, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> GrantClientAsync(Guid businessId, string userId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> RevokeClientAsync(Guid businessId, string userId, CancellationToken ct) => Task.FromResult(true);
        public Task<string?> InviteStaffAsync(Guid businessId, string email, IReadOnlyList<string> scopes, string? invitedByUserId, CancellationToken ct)
        {
            InviteCount++;
            return Task.FromResult<string?>("invite-token-123");
        }
    }

    [Fact]
    public void Migration_0194_exists_with_alias_verification_token_index_and_saas_provisions()
    {
        var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..",
            "GeekRepository", "Migrations", "Sql", "0194_geek_catering_portal_aliases_and_tokens.sql"));
        Assert.True(File.Exists(path), $"Expected migration at {path}");
        var sql = File.ReadAllText(path);
        Assert.Contains("verified_at", sql);
        Assert.Contains("is_primary", sql);
        Assert.Contains("token_business_index", sql);
        Assert.Contains("saas_provision_requests", sql);
        Assert.Contains("encode(pl.token_hash, 'base64')", sql);
    }

    [Fact]
    public async Task Ordinary_user_cannot_create_portal_and_SuperUser_can()
    {
        var store = new FakeBusinessStore();
        var oauth = new FakeOAuth();

        var ordinary = new CateringBusinessesController(store, oauth, NullLogger<CateringBusinessesController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-1")], "jwt")) },
            },
        };
        var denied = await ordinary.Create(new("Rogue Caterer", "rogue", "Main", "America/New_York"), CancellationToken.None);
        Assert.IsType<ForbidResult>(denied);
        Assert.Equal(0, store.ProvisionCalls);

        var super = new CateringBusinessesController(store, oauth, NullLogger<CateringBusinessesController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "super-1"), new Claim("role", "superuser")], "jwt")),
                },
            },
        };
        var created = await super.Create(new("XYZ Catering", "xyz-catering", "Main", "America/New_York", "owner@xyz.com"), CancellationToken.None);
        Assert.IsType<CreatedResult>(created);
        Assert.Equal(1, store.ProvisionCalls);
        Assert.Equal(1, oauth.InviteCount);
    }

    [Fact]
    public async Task Replayed_SaaS_provision_webhook_is_idempotent_and_rejects_bad_signatures()
    {
        var store = new FakeBusinessStore();
        var oauth = new FakeOAuth();
        var provisioner = new CateringPortalProvisioner(store, oauth, NullLogger<CateringPortalProvisioner>.Instance);
        var secret = "test-saas-webhook-secret-32chars!";
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CATERING_SAAS_WEBHOOK_SECRET"] = secret,
        }).Build();

        var payload = JsonSerializer.Serialize(new
        {
            name = "XYZ Catering",
            slug = "xyz-catering",
            locationName = "Main Kitchen",
            timeZone = "America/New_York",
            ownerEmail = "owner@xyzcatering.com",
        });

        CateringSaasController MakeController(string key, string sig)
        {
            var http = new DefaultHttpContext();
            http.Request.Headers[CateringSaasController.IdempotencyHeader] = key;
            http.Request.Headers[CateringSaasController.SignatureHeader] = sig;
            http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
            return new CateringSaasController(provisioner, config) { ControllerContext = new ControllerContext { HttpContext = http } };
        }

        Assert.IsType<UnauthorizedObjectResult>(await MakeController("order-1", "v1=deadbeef").Provision(CancellationToken.None));

        var sig = CateringSaasController.ComputeSignature(secret, "order-1", payload);
        var first = Assert.IsType<CreatedResult>(await MakeController("order-1", sig).Provision(CancellationToken.None));
        var firstVal = Assert.IsType<SaasProvisionResult>(first.Value);
        Assert.False(firstVal.AlreadyProvisioned);

        var replay = Assert.IsType<OkObjectResult>(await MakeController("order-1", sig).Provision(CancellationToken.None));
        var replayVal = Assert.IsType<SaasProvisionResult>(replay.Value);
        Assert.True(replayVal.AlreadyProvisioned);
        Assert.Equal(firstVal.Provisioned.Business.Id, replayVal.Provisioned.Business.Id);
        Assert.Equal(1, store.ProvisionCalls);
        Assert.Equal(1, oauth.InviteCount);
    }

    [Fact]
    public async Task Custom_portal_alias_validation_rejects_platform_subdomains_and_unverified_aliases_return_not_found()
    {
        var store = new FakeBusinessStore();
        var svc = new CateringPortalAliasService(store);
        var bizId = (await store.ProvisionAsync(new("XYZ Catering", "xyz-catering", "Main", "America/New_York"))).Value!.Business.Id;

        Assert.False((await svc.AddAsync(bizId, "xyz.geek-cater.geekatyourspot.com", true, CancellationToken.None)).IsSuccess);
        Assert.False((await svc.AddAsync(bizId, "127.0.0.1", true, CancellationToken.None)).IsSuccess);

        var added = await svc.AddAsync(bizId, "order.xyzcatering.com", true, CancellationToken.None);
        Assert.True(added.IsSuccess);
        Assert.False(added.Value!.Verified);
        Assert.False((await store.FindByVerifiedAliasAsync("order.xyzcatering.com")).IsSuccess);

        var verified = await svc.VerifyAsync(bizId, "order.xyzcatering.com", true, forceVerify: true, CancellationToken.None);
        Assert.True(verified.IsSuccess);
        Assert.True(verified.Value!.Verified);
        Assert.True((await store.FindByVerifiedAliasAsync("order.xyzcatering.com")).IsSuccess);
    }

    [Fact]
    public async Task SuperUser_satisfies_staff_policy_for_any_business_while_normal_user_gets_denied()
    {
        var biz = Guid.NewGuid();
        var ctx = new CateringBusinessContext();
        var http = new DefaultHttpContext();
        http.Request.Headers[CateringAuthConstants.BusinessHeader] = biz.ToString();
        var accessor = new HttpContextAccessor { HttpContext = http };
        var handler = new CateringScopeHandler(accessor, ctx);

        var req = new CateringScopeRequirement(CateringAuthConstants.AdminScope);
        var normalAuth = new AuthorizationHandlerContext([req], new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "u1")], "jwt")), null);
        await handler.HandleAsync(normalAuth);
        Assert.False(normalAuth.HasSucceeded);

        var superAuth = new AuthorizationHandlerContext([req], new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "s1"), new Claim("role", "superuser")], "jwt")), null);
        await handler.HandleAsync(superAuth);
        Assert.True(superAuth.HasSucceeded);
        Assert.Equal(biz, ctx.BusinessId);
    }
}
