using System.Reflection;
using GeekAPI.Auth;
using GeekAPI.Controllers.Catering;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;

namespace GeekBackend.Tests.Catering;

/// <summary>
/// The route side of the scope matrix (P1.2, as Jeff set it on 2026-12-11). ASP.NET requires every [Authorize] on the class and the
/// action, so a person passes an action only when each named policy admits their scope. catering.admin passes every policy.
/// </summary>
public class CateringRouteScopeMatrixTests
{
    private static readonly Dictionary<string, string[]> PolicyScopes = new()
    {
        [CateringAuthConstants.AdminPolicy] = [CateringAuthConstants.AdminScope],
        [CateringAuthConstants.SalesPolicy] = [CateringAuthConstants.SalesScope],
        [CateringAuthConstants.KitchenPolicy] = [CateringAuthConstants.KitchenScope],
        [CateringAuthConstants.DriverPolicy] = [CateringAuthConstants.DriverScope],
        [CateringAuthConstants.SalesOrKitchenPolicy] = [CateringAuthConstants.SalesScope, CateringAuthConstants.KitchenScope],
        [CateringAuthConstants.KitchenOrDriverPolicy] = [CateringAuthConstants.KitchenScope, CateringAuthConstants.DriverScope],
        [CateringAuthConstants.AnyStaffPolicy] =
            [CateringAuthConstants.SalesScope, CateringAuthConstants.KitchenScope, CateringAuthConstants.DriverScope],
    };

    private static readonly Type[] Controllers =
    [
        typeof(CateringItemsController), typeof(CateringJobsController), typeof(CateringLedgerController),
        typeof(CateringBooksController), typeof(CateringProductionController), typeof(CateringFilesController),
        typeof(CateringCustomersController), typeof(CateringFrameController), typeof(CateringStorefrontOrdersController),
    ];

    private static IEnumerable<(string Route, MethodInfo Action)> Actions() =>
        from controller in Controllers
        from method in controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
        let http = method.GetCustomAttribute<HttpMethodAttribute>()
        where http is not null
        select ($"{http.HttpMethods.Single()} {http.Template}", method);

    private static bool Passes(MethodInfo action, string scope)
    {
        var policies = action.DeclaringType!.GetCustomAttributes<AuthorizeAttribute>()
            .Concat(action.GetCustomAttributes<AuthorizeAttribute>())
            .Select(a => a.Policy!)
            .ToList();
        Assert.NotEmpty(policies);
        return policies.All(p => scope == CateringAuthConstants.AdminScope || PolicyScopes[p].Contains(scope));
    }

    private static MethodInfo Route(string route) => Actions().Single(a => a.Route == route).Action;

    [Fact]
    public void Every_catering_action_names_only_known_policies_and_admin_passes_all()
    {
        foreach (var (_, action) in Actions())
            Assert.True(Passes(action, CateringAuthConstants.AdminScope));
    }

    [Theory]
    [InlineData("GET drive", true)]
    [InlineData("POST jobs/{id:guid}/proof", true)]
    [InlineData("POST proofs/{id:guid}/void", true)]
    [InlineData("GET kitchen", false)]
    [InlineData("GET jobs", false)]
    [InlineData("GET items", false)]
    [InlineData("PUT locations/{id:guid}", false)]
    public void A_driver_reaches_drive_and_nothing_else(string route, bool allowed) =>
        Assert.Equal(allowed, Passes(Route(route), CateringAuthConstants.DriverScope));

    [Theory]
    [InlineData("GET kitchen", true)]
    [InlineData("PUT recipes", true)]
    [InlineData("POST stations", true)]
    [InlineData("POST jobs/{id:guid}/labels", true)]
    [InlineData("POST jobs/{id:guid}/production", true)]
    [InlineData("GET jobs", true)]
    [InlineData("GET jobs/{id:guid}", true)]
    [InlineData("GET items", true)]
    [InlineData("GET locations", true)]
    [InlineData("PUT jobs/{id:guid}", false)]
    [InlineData("POST jobs", false)]
    [InlineData("GET quotes", false)]
    [InlineData("GET customers", false)]
    [InlineData("POST items", false)]
    [InlineData("GET drive", false)]
    public void Kitchen_edits_the_kitchen_and_reads_jobs_and_the_menu(string route, bool allowed) =>
        Assert.Equal(allowed, Passes(Route(route), CateringAuthConstants.KitchenScope));

    [Theory]
    [InlineData("GET jobs", true)]
    [InlineData("PUT jobs/{id:guid}", true)]
    [InlineData("POST quotes", true)]
    [InlineData("GET customers", true)]
    [InlineData("GET items", true)]
    [InlineData("POST items", false)]
    [InlineData("PUT locations/{id:guid}", false)]
    [InlineData("POST zones", false)]
    [InlineData("GET kitchen", false)]
    [InlineData("GET drive", false)]
    public void Sales_works_jobs_quotes_and_accounts_and_reads_the_menu(string route, bool allowed) =>
        Assert.Equal(allowed, Passes(Route(route), CateringAuthConstants.SalesScope));

    [Theory]
    [InlineData("GET retention")]
    [InlineData("PUT retention")]
    public void Only_an_admin_reads_or_sets_file_retention(string route)
    {
        Assert.True(Passes(Route(route), CateringAuthConstants.AdminScope));
        Assert.False(Passes(Route(route), CateringAuthConstants.SalesScope));
        Assert.False(Passes(Route(route), CateringAuthConstants.KitchenScope));
        Assert.False(Passes(Route(route), CateringAuthConstants.DriverScope));
    }

    [Fact]
    public void Every_staff_scope_may_view_its_own_files() =>
        Assert.All([CateringAuthConstants.SalesScope, CateringAuthConstants.KitchenScope, CateringAuthConstants.DriverScope],
            scope => Assert.True(Passes(Route("GET view"), scope)));
}
