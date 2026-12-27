using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using GeekRepository.Controllers.Aeo;
using GeekRepository.Repositories.Aeo;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using Xunit;

namespace GeekBackend.Tests.Aeo;

public sealed class AeoRepoControllerTests
{
    [Fact]
    public async Task CreateSite_returns_400_when_owner_domain_or_brand_missing()
    {
        var controller = new AeoRepoController(new StubAeoRepository());

        var missingOwner = await controller.CreateSite(new AeoSite { Domain = "example.com", BrandName = "Brand" });
        var missingDomain = await controller.CreateSite(new AeoSite { OwnerUserId = "u1", BrandName = "Brand" });
        var missingBrand = await controller.CreateSite(new AeoSite { OwnerUserId = "u1", Domain = "example.com" });

        Assert.IsType<BadRequestObjectResult>(missingOwner.Result);
        Assert.IsType<BadRequestObjectResult>(missingDomain.Result);
        Assert.IsType<BadRequestObjectResult>(missingBrand.Result);
    }

    [Fact]
    public async Task UpdateSite_returns_400_when_domain_or_brand_missing()
    {
        var controller = new AeoRepoController(new StubAeoRepository());

        var missingDomain = await controller.UpdateSite(Guid.NewGuid(), new AeoSite { OwnerUserId = "u1", BrandName = "Brand" });
        var missingBrand = await controller.UpdateSite(Guid.NewGuid(), new AeoSite { OwnerUserId = "u1", Domain = "example.com" });

        Assert.IsType<BadRequestObjectResult>(missingDomain.Result);
        Assert.IsType<BadRequestObjectResult>(missingBrand.Result);
    }

    [Fact]
    public async Task CreateSite_returns_409_when_repository_throws_conflict()
    {
        var repo = new StubAeoRepository
        {
            CreateSiteHandler = (_, _) => throw new AeoConflictException("Duplicate domain")
        };
        var controller = new AeoRepoController(repo);

        var result = await controller.CreateSite(new AeoSite
        {
            OwnerUserId = "u1",
            Domain = "example.com",
            BrandName = "Example"
        });

        var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Equal(409, conflict.StatusCode);
    }

    [Fact]
    public async Task UpsertGapAction_returns_404_when_repository_throws_key_not_found()
    {
        var repo = new StubAeoRepository
        {
            UpsertGapActionHandler = (_, _) => throw new KeyNotFoundException("Cross-site gap action")
        };
        var controller = new AeoRepoController(repo);

        var result = await controller.UpsertGapAction(new AeoGapAction
        {
            Id = Guid.NewGuid(),
            SiteId = Guid.NewGuid(),
            Title = "Fix schema"
        });

        var notFound = Assert.IsType<NotFoundObjectResult>(result.Result);
        Assert.Equal(404, notFound.StatusCode);
    }

    [Fact]
    public async Task CreatePrompt_returns_404_on_postgres_foreign_key_violation()
    {
        var repo = new StubAeoRepository
        {
            CreatePromptHandler = (_, _) => throw new PostgresException("fk", "ERROR", "ERROR", PostgresErrorCodes.ForeignKeyViolation)
        };
        var controller = new AeoRepoController(repo);

        var result = await controller.CreatePrompt(new AeoPrompt
        {
            SiteId = Guid.NewGuid(),
            PromptText = "best widget"
        });

        var notFound = Assert.IsType<NotFoundObjectResult>(result.Result);
        Assert.Equal(404, notFound.StatusCode);
    }

    [Fact]
    public async Task List_endpoints_clamp_limit_and_normalize_filters()
    {
        var repo = new StubAeoRepository();
        var controller = new AeoRepoController(repo);
        var siteId = Guid.NewGuid();

        await controller.ListSweepRuns(siteId, limit: 0);
        Assert.Equal(1, repo.LastLimit);

        await controller.ListSweepRuns(siteId, limit: 5000);
        Assert.Equal(AeoRepository.MaxListLimit, repo.LastLimit);

        await controller.ListSweepResultsBySite(siteId, conditionsHash: "  abc123  ", limit: 999);
        Assert.Equal("abc123", repo.LastConditionsHash);
        Assert.Equal(AeoRepository.MaxListLimit, repo.LastLimit);

        await controller.ListAuditSnapshots(siteId, limit: -5);
        Assert.Equal(1, repo.LastLimit);

        await controller.ListGapActions(siteId, status: "   ");
        Assert.Null(repo.LastStatus);

        await controller.ListChangeTags(siteId, limit: 1000);
        Assert.Equal(AeoRepository.MaxListLimit, repo.LastLimit);
    }

    [Fact]
    public async Task UpdateSite_assigns_route_id_and_delegates_to_repository()
    {
        var routeId = Guid.NewGuid();
        var repo = new StubAeoRepository();
        var controller = new AeoRepoController(repo);

        var result = await controller.UpdateSite(routeId, new AeoSite
        {
            OwnerUserId = "u1",
            Domain = "example.com",
            BrandName = "Example"
        });

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var site = Assert.IsType<AeoSite>(ok.Value);
        Assert.Equal(routeId, site.Id);
    }

    private sealed class StubAeoRepository : IAeoRepository
    {
        public int LastLimit { get; private set; }
        public string? LastConditionsHash { get; private set; }
        public string? LastStatus { get; private set; }

        public Func<AeoSite, CancellationToken, Task<AeoSite>>? CreateSiteHandler { get; init; }
        public Func<AeoPrompt, CancellationToken, Task<AeoPrompt>>? CreatePromptHandler { get; init; }
        public Func<AeoGapAction, CancellationToken, Task<AeoGapAction>>? UpsertGapActionHandler { get; init; }

        public Task<IReadOnlyList<AeoSite>> ListSitesAsync(string ownerUserId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoSite>>(Array.Empty<AeoSite>());

        public Task<IReadOnlyList<AeoSite>> ListWeeklyScheduledSitesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoSite>>(Array.Empty<AeoSite>());

        public Task<AeoSite?> GetSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default) =>
            Task.FromResult<AeoSite?>(null);

        public Task<AeoSite> CreateSiteAsync(AeoSite site, CancellationToken ct = default) =>
            CreateSiteHandler is not null ? CreateSiteHandler(site, ct) : Task.FromResult(site);

        public Task<AeoSite?> UpdateSiteAsync(AeoSite site, CancellationToken ct = default) =>
            Task.FromResult<AeoSite?>(site);

        public Task<bool> DeleteSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<AeoPrompt>> ListPromptsAsync(Guid siteId, bool activeOnly = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoPrompt>>(Array.Empty<AeoPrompt>());

        public Task<AeoPrompt?> GetPromptAsync(Guid promptId, CancellationToken ct = default) =>
            Task.FromResult<AeoPrompt?>(null);

        public Task<AeoPrompt> CreatePromptAsync(AeoPrompt prompt, CancellationToken ct = default) =>
            CreatePromptHandler is not null ? CreatePromptHandler(prompt, ct) : Task.FromResult(prompt);

        public Task<IReadOnlyList<AeoPrompt>> UpsertPromptsAsync(Guid siteId, IReadOnlyList<AeoPrompt> prompts, CancellationToken ct = default) =>
            Task.FromResult(prompts);

        public Task<AeoPrompt?> UpdatePromptAsync(AeoPrompt prompt, CancellationToken ct = default) =>
            Task.FromResult<AeoPrompt?>(prompt);

        public Task<bool> DeletePromptAsync(Guid promptId, Guid siteId, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<AeoSweepRun> CreateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default) =>
            Task.FromResult(run);

        public Task<AeoSweepRun?> GetSweepRunAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult<AeoSweepRun?>(null);

        public Task<IReadOnlyList<AeoSweepRun>> ListSweepRunsAsync(Guid siteId, int limit = 20, CancellationToken ct = default)
        {
            LastLimit = limit;
            return Task.FromResult<IReadOnlyList<AeoSweepRun>>(Array.Empty<AeoSweepRun>());
        }

        public Task UpdateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default) => Task.CompletedTask;

        public Task<int> FailStaleRunningSweepsAsync(string errorMessage, CancellationToken ct = default) =>
            Task.FromResult(0);

        public Task<AeoSweepResult> InsertSweepResultAsync(AeoSweepResult result, CancellationToken ct = default) =>
            Task.FromResult(result);

        public Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsByRunAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoSweepResult>>(Array.Empty<AeoSweepResult>());

        public Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsBySiteAsync(Guid siteId, string? conditionsHash = null, int limit = 500, CancellationToken ct = default)
        {
            LastConditionsHash = conditionsHash;
            LastLimit = limit;
            return Task.FromResult<IReadOnlyList<AeoSweepResult>>(Array.Empty<AeoSweepResult>());
        }

        public Task<IReadOnlyList<AeoScoreSummary>> GetScoreSummariesAsync(Guid siteId, string? conditionsHash = null, CancellationToken ct = default)
        {
            LastConditionsHash = conditionsHash;
            return Task.FromResult<IReadOnlyList<AeoScoreSummary>>(Array.Empty<AeoScoreSummary>());
        }

        public Task<AeoAuditSnapshot> InsertAuditSnapshotAsync(AeoAuditSnapshot snapshot, CancellationToken ct = default) =>
            Task.FromResult(snapshot);

        public Task<AeoAuditSnapshot?> GetLatestAuditSnapshotAsync(Guid siteId, CancellationToken ct = default) =>
            Task.FromResult<AeoAuditSnapshot?>(null);

        public Task<IReadOnlyList<AeoAuditSnapshot>> ListAuditSnapshotsAsync(Guid siteId, int limit = 20, CancellationToken ct = default)
        {
            LastLimit = limit;
            return Task.FromResult<IReadOnlyList<AeoAuditSnapshot>>(Array.Empty<AeoAuditSnapshot>());
        }

        public Task<IReadOnlyList<AeoGapAction>> ListGapActionsAsync(Guid siteId, string? status = null, CancellationToken ct = default)
        {
            LastStatus = status;
            return Task.FromResult<IReadOnlyList<AeoGapAction>>(Array.Empty<AeoGapAction>());
        }

        public Task<AeoGapAction> UpsertGapActionAsync(AeoGapAction action, CancellationToken ct = default) =>
            UpsertGapActionHandler is not null ? UpsertGapActionHandler(action, ct) : Task.FromResult(action);

        public Task<bool> UpdateGapActionStatusAsync(Guid actionId, Guid siteId, string status, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<IReadOnlyList<AeoChangeTag>> ListChangeTagsAsync(Guid siteId, int limit = 50, CancellationToken ct = default)
        {
            LastLimit = limit;
            return Task.FromResult<IReadOnlyList<AeoChangeTag>>(Array.Empty<AeoChangeTag>());
        }

        public Task<AeoChangeTag> CreateChangeTagAsync(AeoChangeTag tag, CancellationToken ct = default) =>
            Task.FromResult(tag);

        public Task<bool> DeleteChangeTagAsync(Guid tagId, Guid siteId, CancellationToken ct = default) =>
            Task.FromResult(true);
    }
}
