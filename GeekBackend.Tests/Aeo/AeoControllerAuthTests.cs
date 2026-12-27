using System.Reflection;
using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Controllers.Aeo;
using GeekAPI.Controllers.Aeo.Hubs;
using GeekAPI.Services.Aeo;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GeekBackend.Tests.Aeo;

public sealed class AeoControllerAuthTests
{
    [Fact]
    public void Every_action_on_AeoController_requires_AeoOperator_policy()
    {
        var controllerPolicy = typeof(AeoController).GetCustomAttribute<AuthorizeAttribute>()?.Policy;
        Assert.Equal(AeoAuthConstants.OperatorPolicy, controllerPolicy);

        var actions = typeof(AeoController)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && m.GetCustomAttributes().OfType<HttpMethodAttribute>().Any())
            .ToList();

        Assert.NotEmpty(actions);

        foreach (var action in actions)
        {
            Assert.Null(action.GetCustomAttribute<AllowAnonymousAttribute>());
            var effectivePolicy = action.GetCustomAttribute<AuthorizeAttribute>()?.Policy ?? controllerPolicy;
            Assert.Equal(AeoAuthConstants.OperatorPolicy, effectivePolicy);
        }
    }

    [Fact]
    public void AeoRealtimeHub_requires_AeoOperator_policy()
    {
        var hubPolicy = typeof(AeoRealtimeHub).GetCustomAttribute<AuthorizeAttribute>()?.Policy;
        Assert.Equal(AeoAuthConstants.OperatorPolicy, hubPolicy);
    }

    [Theory]
    [InlineData(null, "user-123", false)]
    [InlineData("user", "user-123", false)]
    [InlineData("viewer", "user-123", false)]
    [InlineData("operator", null, false)]
    [InlineData("operator", "user-123", true)]
    [InlineData("admin", "user-123", true)]
    [InlineData("superuser", "user-123", true)]
    public async Task Operator_policy_allows_only_operator_or_admin_roles_with_sub(string? role, string? sub, bool expectedAllowed)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorizationBuilder()
            .AddPolicy(AeoAuthConstants.OperatorPolicy, policy =>
            {
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(ctx =>
                    AeoAuthConstants.IsOperatorOrAdmin(ctx.User) &&
                    AeoAuthConstants.GetOwnerUserId(ctx.User) is not null);
            });

        await using var provider = services.BuildServiceProvider();
        var auth = provider.GetRequiredService<IAuthorizationService>();

        var claims = new List<Claim>();
        if (sub is not null)
            claims.Add(new Claim("sub", sub));
        if (role is not null)
            claims.Add(new Claim("role", role));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        var result = await auth.AuthorizeAsync(principal, null, AeoAuthConstants.OperatorPolicy);

        Assert.Equal(expectedAllowed, result.Succeeded);
    }

    [Fact]
    public async Task Controller_scopes_sites_and_nested_resources_by_ownerUserId()
    {
        var siteOwnedByOther = new AeoSite
        {
            Id = Guid.NewGuid(),
            OwnerUserId = "owner-b",
            Domain = "other.com",
            BrandName = "Other"
        };

        var siteOwnedByCaller = new AeoSite
        {
            Id = Guid.NewGuid(),
            OwnerUserId = "owner-a",
            Domain = "mine.com",
            BrandName = "Mine"
        };

        var repo = new ScopedStubRepo([siteOwnedByOther, siteOwnedByCaller]);
        var controller = BuildController(repo, callerSub: "owner-a", role: "operator");

        var getOther = await controller.GetSite(siteOwnedByOther.Id);
        Assert.IsType<NotFoundResult>(getOther.Result);

        var promptsOther = await controller.ListPrompts(siteOwnedByOther.Id);
        Assert.IsType<NotFoundResult>(promptsOther.Result);

        var sweepsOther = await controller.ListSweeps(siteOwnedByOther.Id);
        Assert.IsType<NotFoundResult>(sweepsOther.Result);

        var summaryOther = await controller.GetSummary(siteOwnedByOther.Id);
        Assert.IsType<NotFoundResult>(summaryOther.Result);

        var gapsOther = await controller.ListGaps(siteOwnedByOther.Id);
        Assert.IsType<NotFoundResult>(gapsOther.Result);

        var changesOther = await controller.ListChanges(siteOwnedByOther.Id);
        Assert.IsType<NotFoundResult>(changesOther.Result);

        var getMine = await controller.GetSite(siteOwnedByCaller.Id);
        var ok = Assert.IsType<OkObjectResult>(getMine.Result);
        var returned = Assert.IsType<AeoSite>(ok.Value);
        Assert.Equal(siteOwnedByCaller.Id, returned.Id);
    }

    private static AeoController BuildController(IAeoRepository repo, string callerSub, string role)
    {
        var sweepWorker = new AeoSweepWorker(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new StubHubContext(),
            NullLogger<AeoSweepWorker>.Instance);

        var auditor = new AeoSiteAuditorService(
            repo,
            new DummyHttpClientFactory(),
            NullLogger<AeoSiteAuditorService>.Instance);

        var discovery = new AeoQuestionDiscoveryService(
            repo,
            null,
            null,
            null,
            NullLogger<AeoQuestionDiscoveryService>.Instance);

        var controller = new AeoController(repo, discovery, auditor, sweepWorker);
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", callerSub), new Claim("role", role)],
            "Bearer"));

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user }
        };

        return controller;
    }

    private sealed class DummyHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private sealed class StubHubContext : IHubContext<AeoRealtimeHub>
    {
        public IHubClients Clients => throw new NotImplementedException();
        public IGroupManager Groups => throw new NotImplementedException();
    }

    private sealed class ScopedStubRepo(IReadOnlyList<AeoSite> sites) : IAeoRepository
    {
        public Task<IReadOnlyList<AeoSite>> ListSitesAsync(string ownerUserId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoSite>>(
                sites.Where(s => string.Equals(s.OwnerUserId, ownerUserId, StringComparison.Ordinal)).ToList());

        public Task<IReadOnlyList<AeoSite>> ListWeeklyScheduledSitesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoSite>>(sites);

        public Task<AeoSite?> GetSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(sites.FirstOrDefault(s =>
                s.Id == siteId && string.Equals(s.OwnerUserId, ownerUserId, StringComparison.Ordinal)));

        public Task<AeoSite> CreateSiteAsync(AeoSite site, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSite?> UpdateSiteAsync(AeoSite site, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoPrompt>> ListPromptsAsync(Guid siteId, bool activeOnly = false, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoPrompt?> GetPromptAsync(Guid promptId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoPrompt> CreatePromptAsync(AeoPrompt prompt, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoPrompt>> UpsertPromptsAsync(Guid siteId, IReadOnlyList<AeoPrompt> prompts, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoPrompt?> UpdatePromptAsync(AeoPrompt prompt, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeletePromptAsync(Guid promptId, Guid siteId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSweepRun> CreateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSweepRun?> GetSweepRunAsync(Guid runId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoSweepRun>> ListSweepRunsAsync(Guid siteId, int limit = 20, CancellationToken ct = default) => throw new NotImplementedException();
        public Task UpdateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<int> FailStaleRunningSweepsAsync(string errorMessage, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSweepResult> InsertSweepResultAsync(AeoSweepResult result, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsByRunAsync(Guid runId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsBySiteAsync(Guid siteId, string? conditionsHash = null, int limit = 500, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoScoreSummary>> GetScoreSummariesAsync(Guid siteId, string? conditionsHash = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoAuditSnapshot> InsertAuditSnapshotAsync(AeoAuditSnapshot snapshot, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoAuditSnapshot?> GetLatestAuditSnapshotAsync(Guid siteId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoAuditSnapshot>> ListAuditSnapshotsAsync(Guid siteId, int limit = 20, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoGapAction>> ListGapActionsAsync(Guid siteId, string? status = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoGapAction> UpsertGapActionAsync(AeoGapAction action, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> UpdateGapActionStatusAsync(Guid actionId, Guid siteId, string status, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoChangeTag>> ListChangeTagsAsync(Guid siteId, int limit = 50, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoChangeTag> CreateChangeTagAsync(AeoChangeTag tag, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteChangeTagAsync(Guid tagId, Guid siteId, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
