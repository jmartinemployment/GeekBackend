using System.Security.Claims;
using GeekAPI.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;

namespace GeekBackend.Tests.Catering;

/// <summary>P1.2: GeekAPI reads memberships from the token's catering_membership claims, never from a call to GeekOAuth.</summary>
public class CateringScopeAuthorizationTests
{
    private static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static ClaimsPrincipal User(params string[] memberships) =>
        new(new ClaimsIdentity(memberships.Select(m => new Claim(CateringMemberships.Claim, m)).Append(new Claim("sub", "u1")), "Bearer"));

    private static async Task<(bool Passed, Guid? Business)> Authorize(ClaimsPrincipal user, string? header, params string[] scopes)
    {
        var http = new DefaultHttpContext();
        if (header is not null) http.Request.Headers[CateringAuthConstants.BusinessHeader] = header;
        var business = new CateringBusinessContext();
        var requirement = new CateringScopeRequirement(scopes);
        var context = new AuthorizationHandlerContext([requirement], user, null);
        await new CateringScopeHandler(new HttpContextAccessor { HttpContext = http }, business).HandleAsync(context);
        return (context.HasSucceeded, business.BusinessId);
    }

    [Fact]
    public async Task A_driver_passes_drive_and_fails_a_settings_write()
    {
        var driver = User($"{A:D}:{CateringAuthConstants.DriverScope}");
        Assert.True((await Authorize(driver, A.ToString(), CateringAuthConstants.DriverScope)).Passed);
        Assert.False((await Authorize(driver, A.ToString(), CateringAuthConstants.AdminScope)).Passed);
    }

    [Fact]
    public async Task Admin_satisfies_every_scope()
    {
        var admin = User($"{A:D}:{CateringAuthConstants.AdminScope}");
        foreach (var scope in new[] { CateringAuthConstants.SalesScope, CateringAuthConstants.KitchenScope, CateringAuthConstants.DriverScope, CateringAuthConstants.AdminScope })
            Assert.True((await Authorize(admin, A.ToString(), scope)).Passed);
    }

    [Fact]
    public async Task An_admin_of_two_businesses_switches_by_header_and_is_refused_a_business_they_do_not_belong_to()
    {
        var admin = User($"{A:D}:{CateringAuthConstants.AdminScope}", $"{B:D}:{CateringAuthConstants.AdminScope}");
        Assert.Equal((true, A), await Authorize(admin, A.ToString(), CateringAuthConstants.SalesScope));
        Assert.Equal((true, B), await Authorize(admin, B.ToString(), CateringAuthConstants.SalesScope));
        Assert.Equal((false, null), await Authorize(admin, Guid.NewGuid().ToString(), CateringAuthConstants.SalesScope));
    }

    [Fact]
    public async Task Scopes_are_per_business()
    {
        var person = User($"{A:D}:{CateringAuthConstants.AdminScope}", $"{B:D}:{CateringAuthConstants.KitchenScope}");
        Assert.False((await Authorize(person, B.ToString(), CateringAuthConstants.SalesScope)).Passed);
        Assert.True((await Authorize(person, B.ToString(), CateringAuthConstants.KitchenScope)).Passed);
    }

    [Fact]
    public async Task With_no_header_the_only_business_is_active_but_several_need_the_header()
    {
        Assert.Equal((true, A), await Authorize(User($"{A:D}:{CateringAuthConstants.SalesScope}"), null, CateringAuthConstants.SalesScope));
        var two = User($"{A:D}:{CateringAuthConstants.SalesScope}", $"{B:D}:{CateringAuthConstants.SalesScope}");
        Assert.False((await Authorize(two, null, CateringAuthConstants.SalesScope)).Passed);
    }

    [Fact]
    public async Task No_memberships_or_a_malformed_header_or_claim_is_refused()
    {
        Assert.False((await Authorize(User(), A.ToString(), CateringAuthConstants.SalesScope)).Passed);
        Assert.False((await Authorize(User($"{A:D}:{CateringAuthConstants.SalesScope}"), "not-a-guid", CateringAuthConstants.SalesScope)).Passed);
        Assert.False((await Authorize(User("garbage", $"{A:D}:", $":{CateringAuthConstants.SalesScope}"), A.ToString(), CateringAuthConstants.SalesScope)).Passed);
    }
}
