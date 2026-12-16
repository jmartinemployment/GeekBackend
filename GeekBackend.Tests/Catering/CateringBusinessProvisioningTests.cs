using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Controllers.Catering;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.1/P1.2: creating a business records its creator as catering.admin in GeekOAuth, or leaves no business at all.</summary>
public class CateringBusinessProvisioningTests
{
    private sealed class FakeStore : ICateringBusinessStore
    {
        public readonly List<Guid> Created = [];
        public readonly List<Guid> Deleted = [];
        public Dictionary<Guid, CateringBusiness> Known { get; } = [];

        public Task<Result<ProvisionedCateringBusiness>> ProvisionAsync(ProvisionCateringBusinessCommand command, CancellationToken ct = default)
        {
            var b = new CateringBusiness(Guid.NewGuid(), command.Name, command.Slug, null, null, "{}", DateTime.UtcNow);
            Created.Add(b.Id);
            Known[b.Id] = b;
            return Task.FromResult(Result<ProvisionedCateringBusiness>.Success(new(b, new CateringLocation(Guid.NewGuid(), command.LocationName, null, null, 0))));
        }

        public Task<Result<CateringBusiness>> GetAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Result<CateringBusiness>.Success(Known[id]));

        public Task<Result<CateringBusiness>> FindByHostAsync(string host, CancellationToken ct = default) =>
            Task.FromResult(Known.Values.FirstOrDefault(b => CateringBusinessRules.PlatformHost(b.Slug) == host) is { } b
                ? Result<CateringBusiness>.Success(b)
                : Result<CateringBusiness>.Failure("No business.", CateringFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<CateringBusiness>>> GetManyAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<CateringBusiness>>.Success(ids.Where(Known.ContainsKey).Select(id => Known[id]).ToList()));

        public Task<Result<CateringBusiness>> UpdateSettingsAsync(Guid id, UpdateCateringBusinessCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<CateringBusiness>> SetAccountingLinkAsync(Guid id, CateringAccountingLink? link, CancellationToken ct = default) =>
            throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingSubscriptionAsync(Guid id, string subscriptionId, string sealedSecret, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<CateringBusiness>> SetAccountingTaxAsync(Guid id, string? taxId, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<Guid>> DeleteUnusedAsync(Guid id, CancellationToken ct = default)
        {
            Deleted.Add(id);
            Known.Remove(id);
            return Task.FromResult(Result<Guid>.Success(id));
        }
    }

    private sealed class FakeOAuth(bool succeeds) : IGeekOAuthCateringMemberships
    {
        public readonly List<(Guid Business, string User, IReadOnlyList<string> Scopes)> Grants = [];

        public Task<bool> GrantAsync(Guid businessId, string userId, IReadOnlyList<string> scopes, CancellationToken ct)
        {
            Grants.Add((businessId, userId, scopes));
            return Task.FromResult(succeeds);
        }

        public Task<bool> GrantClientAsync(Guid businessId, string userId, CancellationToken ct) => Task.FromResult(succeeds);

        public Task<bool> RevokeClientAsync(Guid businessId, string userId, CancellationToken ct) => Task.FromResult(succeeds);
    }

    private static CateringBusinessesController Controller(ICateringBusinessStore store, IGeekOAuthCateringMemberships oauth, params Claim[] claims) =>
        new(store, oauth, NullLogger<CateringBusinessesController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(claims.Append(new Claim("sub", "creator-1")), "Bearer")) },
            },
        };

    [Fact]
    public async Task The_creator_is_granted_catering_admin_on_the_new_business()
    {
        var store = new FakeStore();
        var oauth = new FakeOAuth(succeeds: true);
        var result = await Controller(store, oauth, new Claim("role", "superuser")).Create(new("Bayside Catering", "bayside", "Main kitchen"), CancellationToken.None);

        Assert.IsType<CreatedResult>(result);
        var grant = Assert.Single(oauth.Grants);
        Assert.Equal(Assert.Single(store.Created), grant.Business);
        Assert.Equal("creator-1", grant.User);
        Assert.Equal([CateringAuthConstants.AdminScope], grant.Scopes);
        Assert.Empty(store.Deleted);
    }

    [Fact]
    public async Task When_GeekOAuth_fails_the_business_is_removed_and_nothing_is_left_ownerless()
    {
        var store = new FakeStore();
        var result = await Controller(store, new FakeOAuth(succeeds: false), new Claim("role", "superuser")).Create(new("Bayside Catering", "bayside", "Main kitchen"), CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal(store.Created, store.Deleted);
        Assert.Empty(store.Known);
    }

    [Fact]
    public async Task Mine_lists_the_businesses_and_scopes_in_the_token()
    {
        var store = new FakeStore();
        var a = new CateringBusiness(Guid.NewGuid(), "A", "a-co", null, null, "{}", DateTime.UtcNow);
        store.Known[a.Id] = a;
        var controller = Controller(store, new FakeOAuth(true),
            new Claim(CateringMemberships.Claim, $"{a.Id:D}:{CateringAuthConstants.KitchenScope}"),
            new Claim(CateringMemberships.Claim, $"{a.Id:D}:{CateringAuthConstants.SalesScope}"));

        var ok = Assert.IsType<OkObjectResult>(await controller.Mine(CancellationToken.None));
        var mine = Assert.Single(Assert.IsAssignableFrom<IEnumerable<CateringBusinessesController.MyBusiness>>(ok.Value));
        Assert.Equal(a.Id, mine.Id);
        Assert.Equal([CateringAuthConstants.KitchenScope, CateringAuthConstants.SalesScope], mine.Scopes);
    }
}
