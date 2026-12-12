using GeekApplication.Models.Video;
using GeekRepository.Controllers.Video;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Video;
using GeekRepository.Infrastructure.Video;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace GeekBackend.Tests.Video;

/// <summary>
/// P1.1: EF Core tenant isolation, middleware workspace-header enforcement,
/// and optimistic concurrency on project/storyboard updates.
/// </summary>
public sealed class VideoTenancyTests
{
    private static DbContextOptions<VideoDbContext> Options(string dbName) =>
        new DbContextOptionsBuilder<VideoDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

    [Fact]
    public async Task Every_tenant_entity_filters_by_workspace_id_and_cross_tenant_ids_return_null_or_empty()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspaceA = Guid.NewGuid();
        var workspaceB = Guid.NewGuid();

        var projectBId = Guid.NewGuid();
        var storyboardBId = Guid.NewGuid();
        var shortBId = Guid.NewGuid();
        var jobBId = Guid.NewGuid();

        await using (var seedA = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceA)))
        {
            var projectAId = Guid.NewGuid();
            seedA.TenantBrands.Add(new TenantBrandRow
            {
                Slug = "alpha-brand",
                AppName = "Alpha Studio",
                UpdatedAt = DateTime.UtcNow,
            });
            seedA.VideoProjects.Add(new VideoProjectRow
            {
                Id = projectAId,
                SourceType = VideoSourceTypes.SitePage,
                SourceTitle = "Alpha Zapier Tool",
                ContentAngle = VideoContentAngles.ToolOverview,
                Status = VideoProjectStatuses.Draft,
                Version = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seedA.VideoStoryboards.Add(new VideoStoryboardRow
            {
                Id = Guid.NewGuid(),
                VideoProjectId = projectAId,
                Title = "Alpha Storyboard",
                UpdatedAt = DateTime.UtcNow,
            });
            seedA.VideoShorts.Add(new VideoShortRow
            {
                Id = Guid.NewGuid(),
                VideoProjectId = projectAId,
                Title = "Alpha Short",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seedA.RenderJobs.Add(new RenderJobRow
            {
                Id = Guid.NewGuid(),
                VideoProjectId = projectAId,
                JobType = RenderJobTypes.LongForm,
                RenderSpecJson = "{}",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await seedA.SaveChangesAsync();
        }

        await using (var seedB = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceB)))
        {
            seedB.TenantBrands.Add(new TenantBrandRow
            {
                Slug = "beta-brand",
                AppName = "Beta Studio",
                UpdatedAt = DateTime.UtcNow,
            });
            seedB.VideoProjects.Add(new VideoProjectRow
            {
                Id = projectBId,
                SourceType = VideoSourceTypes.SitePage,
                SourceTitle = "Beta Secret Tool",
                ContentAngle = VideoContentAngles.Problem,
                Status = VideoProjectStatuses.Draft,
                Version = 1,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seedB.VideoStoryboards.Add(new VideoStoryboardRow
            {
                Id = storyboardBId,
                VideoProjectId = projectBId,
                Title = "Beta Storyboard",
                UpdatedAt = DateTime.UtcNow,
            });
            seedB.VideoShorts.Add(new VideoShortRow
            {
                Id = shortBId,
                VideoProjectId = projectBId,
                Title = "Beta Short",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seedB.RenderJobs.Add(new RenderJobRow
            {
                Id = jobBId,
                VideoProjectId = projectBId,
                JobType = RenderJobTypes.LongForm,
                RenderSpecJson = "{}",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await seedB.SaveChangesAsync();
        }

        await using var asA = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceA));
        Assert.Equal(["Alpha Studio"], await asA.TenantBrands.Select(x => x.AppName).ToListAsync());
        Assert.Null(await asA.TenantBrands.FirstOrDefaultAsync(x => x.WorkspaceId == workspaceB));

        Assert.Equal(["Alpha Zapier Tool"], await asA.VideoProjects.Select(x => x.SourceTitle).ToListAsync());
        Assert.Null(await asA.VideoProjects.FirstOrDefaultAsync(x => x.Id == projectBId));

        Assert.Equal(["Alpha Storyboard"], await asA.VideoStoryboards.Select(x => x.Title).ToListAsync());
        Assert.Null(await asA.VideoStoryboards.FirstOrDefaultAsync(x => x.Id == storyboardBId));

        Assert.Equal(["Alpha Short"], await asA.VideoShorts.Select(x => x.Title).ToListAsync());
        Assert.Null(await asA.VideoShorts.FirstOrDefaultAsync(x => x.Id == shortBId));

        Assert.Single(await asA.RenderJobs.ToListAsync());
        Assert.Null(await asA.RenderJobs.FirstOrDefaultAsync(x => x.Id == jobBId));
    }

    [Fact]
    public async Task With_no_active_workspace_nothing_is_readable_and_nothing_can_be_saved()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspace = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        await using (var seed = new VideoDbContext(Options(dbName), VideoTenant.For(workspace)))
        {
            seed.TenantBrands.Add(new TenantBrandRow { Slug = "brand-one", AppName = "Brand One", UpdatedAt = DateTime.UtcNow });
            seed.VideoProjects.Add(new VideoProjectRow
            {
                Id = projectId,
                SourceType = VideoSourceTypes.Script,
                SourceTitle = "Private Script",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seed.VideoStoryboards.Add(new VideoStoryboardRow
            {
                Id = Guid.NewGuid(),
                VideoProjectId = projectId,
                Title = "Private Board",
                UpdatedAt = DateTime.UtcNow,
            });
            seed.VideoShorts.Add(new VideoShortRow
            {
                Id = Guid.NewGuid(),
                VideoProjectId = projectId,
                Title = "Private Short",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            seed.RenderJobs.Add(new RenderJobRow
            {
                Id = Guid.NewGuid(),
                VideoProjectId = projectId,
                JobType = RenderJobTypes.LongForm,
                RenderSpecJson = "{}",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
        }

        await using var none = new VideoDbContext(Options(dbName), new VideoTenant());
        Assert.Empty(await none.TenantBrands.ToListAsync());
        Assert.Empty(await none.VideoProjects.ToListAsync());
        Assert.Empty(await none.VideoStoryboards.ToListAsync());
        Assert.Empty(await none.VideoShorts.ToListAsync());
        Assert.Empty(await none.RenderJobs.ToListAsync());

        none.VideoProjects.Add(new VideoProjectRow
        {
            Id = Guid.NewGuid(),
            SourceType = VideoSourceTypes.Script,
            SourceTitle = "Orphan",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => none.SaveChangesAsync());
    }

    [Fact]
    public async Task New_row_takes_active_workspace_and_refuses_smuggling_another_workspace()
    {
        var active = Guid.NewGuid();
        await using var db = new VideoDbContext(Options(Guid.NewGuid().ToString("N")), VideoTenant.For(active));
        var row = new VideoProjectRow
        {
            Id = Guid.NewGuid(),
            SourceType = VideoSourceTypes.SitePage,
            SourceTitle = "Valid Project",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        db.VideoProjects.Add(row);
        await db.SaveChangesAsync();
        Assert.Equal(active, row.WorkspaceId);

        db.VideoProjects.Add(new VideoProjectRow
        {
            Id = Guid.NewGuid(),
            WorkspaceId = Guid.NewGuid(),
            SourceType = VideoSourceTypes.SitePage,
            SourceTitle = "Smuggled Project",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
    }

    [Theory]
    [InlineData("/repo/video/projects", null, StatusCodes.Status400BadRequest, false)]
    [InlineData("/repo/video/projects", "", StatusCodes.Status400BadRequest, false)]
    [InlineData("/repo/video/projects", "not-a-guid", StatusCodes.Status400BadRequest, false)]
    [InlineData("/repo/video/projects", "00000000-0000-0000-0000-000000000000", StatusCodes.Status400BadRequest, false)]
    [InlineData("/repo/video/brand", null, StatusCodes.Status400BadRequest, false)]
    [InlineData("/repo/video/jobs", null, StatusCodes.Status400BadRequest, false)]
    [InlineData("/repo/video/public/brand-by-host", null, StatusCodes.Status200OK, true)]
    [InlineData("/repo/video/worker/claim-next", null, StatusCodes.Status200OK, true)]
    [InlineData("/repo/video/worker/jobs/00000000-0000-0000-0000-000000000001/complete", null, StatusCodes.Status200OK, true)]
    public async Task Middleware_enforces_workspace_header_except_public_and_worker_paths(
        string path,
        string? headerValue,
        int expectedStatus,
        bool shouldInvokeNext)
    {
        var nextCalled = false;
        var middleware = new VideoTenantMiddleware(ctx =>
        {
            nextCalled = true;
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        if (headerValue is not null)
        {
            context.Request.Headers[VideoTenantMiddleware.Header] = headerValue;
        }

        var tenant = new VideoTenant();
        await using var db = new VideoDbContext(Options(Guid.NewGuid().ToString("N")), tenant);

        await middleware.InvokeAsync(context, tenant, db);

        Assert.Equal(expectedStatus, context.Response.StatusCode);
        Assert.Equal(shouldInvokeNext, nextCalled);
        if (shouldInvokeNext)
        {
            Assert.Null(tenant.WorkspaceId);
        }
    }

    [Fact]
    public async Task Middleware_populates_tenant_when_valid_workspace_header_is_present()
    {
        var workspaceId = Guid.NewGuid();
        Guid? observed = null;
        var middleware = new VideoTenantMiddleware(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext();
        context.Request.Path = "/repo/video/projects";
        context.Request.Headers[VideoTenantMiddleware.Header] = workspaceId.ToString();

        var tenant = new VideoTenant();
        await using var db = new VideoDbContext(Options(Guid.NewGuid().ToString("N")), tenant);

        await middleware.InvokeAsync(context, tenant, db);
        observed = tenant.WorkspaceId;

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(workspaceId, observed);
    }

    [Fact]
    public async Task Projects_controller_enforces_optimistic_concurrency_and_tenant_isolation()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspaceA = Guid.NewGuid();
        var workspaceB = Guid.NewGuid();

        Guid projectId;
        await using (var dbA = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceA)))
        {
            var controller = new VideoProjectsRepoController(dbA, VideoTenant.For(workspaceA));
            var created = Assert.IsType<CreatedResult>(await controller.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Zapier Integration"),
                CancellationToken.None));
            var project = Assert.IsType<VideoProjectDto>(created.Value);
            projectId = project.Id;
            Assert.Equal(1, project.Version);

            // Stale expectedVersion -> 409 Conflict without modifying version
            var staleProjectUpdate = await controller.UpdateProject(
                projectId,
                new UpdateVideoProjectCommand(ExpectedVersion: 99, SourceTitle: "Stale Title"),
                CancellationToken.None);
            Assert.IsType<ConflictObjectResult>(staleProjectUpdate);

            // Matching expectedVersion -> 200 OK and version increments to 2
            var validProjectUpdate = Assert.IsType<OkObjectResult>(await controller.UpdateProject(
                projectId,
                new UpdateVideoProjectCommand(ExpectedVersion: 1, SourceTitle: "Updated Title"),
                CancellationToken.None));
            Assert.Equal(2, Assert.IsType<VideoProjectDto>(validProjectUpdate.Value).Version);

            // Initial storyboard save -> version 1
            var createdBoard = Assert.IsType<OkObjectResult>(await controller.UpsertStoryboard(
                projectId,
                new UpsertVideoStoryboardCommand(ExpectedVersion: 0, Title: "Zapier Overview", Description: "How Zapier helps."),
                CancellationToken.None));
            Assert.Equal(1, Assert.IsType<VideoStoryboardDto>(createdBoard.Value).Version);

            // Stale storyboard save -> 409 Conflict
            var staleBoard = await controller.UpsertStoryboard(
                projectId,
                new UpsertVideoStoryboardCommand(ExpectedVersion: 0, Title: "Stale Board", Description: "Should fail."),
                CancellationToken.None);
            Assert.IsType<ConflictObjectResult>(staleBoard);

            // Matching storyboard save -> 200 OK and version increments to 2
            var validBoard = Assert.IsType<OkObjectResult>(await controller.UpsertStoryboard(
                projectId,
                new UpsertVideoStoryboardCommand(ExpectedVersion: 1, Title: "Zapier Overview v2", Description: "Updated."),
                CancellationToken.None));
            Assert.Equal(2, Assert.IsType<VideoStoryboardDto>(validBoard.Value).Version);
        }

        // Cross-tenant access returns 404 NotFound
        await using var dbB = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceB));
        var controllerB = new VideoProjectsRepoController(dbB, VideoTenant.For(workspaceB));
        Assert.IsType<NotFoundObjectResult>(await controllerB.GetProject(projectId, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await controllerB.GetStoryboard(projectId, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await controllerB.ListShorts(projectId, CancellationToken.None));
    }

    [Theory]
    [InlineData("demo", true)]
    [InlineData("acme-video-1", true)]
    [InlineData("a", false)]
    [InlineData("-bad", false)]
    [InlineData("bad-", false)]
    [InlineData("Upper", false)]
    [InlineData("has space", false)]
    [InlineData("", false)]
    public void Slug_validation_matches_sql_check_constraint(string slug, bool expectedValid) =>
        Assert.Equal(expectedValid, VideoBrandRules.IsValidSlug(slug));

    [Theory]
    [InlineData("Studio.Client.com:443.", "studio.client.com")]
    [InlineData("  DEMO.geek-video.geekatyourspot.com ", "demo.geek-video.geekatyourspot.com")]
    [InlineData("bad host/path", null)]
    [InlineData("", null)]
    public void Canonical_host_normalizes_and_rejects_invalid_hosts(string? rawHost, string? expected) =>
        Assert.Equal(expected, VideoBrandRules.CanonicalHost(rawHost));

    [Fact]
    public async Task Brand_controller_upserts_resolves_public_theme_and_isolates_tenants()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspaceA = Guid.NewGuid();
        var workspaceB = Guid.NewGuid();
        var logoId = Guid.NewGuid();
        var watermarkId = Guid.NewGuid();

        await using (var dbA = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceA)))
        {
            var controllerA = new VideoBrandRepoController(dbA, VideoTenant.For(workspaceA));
            Assert.IsType<NotFoundObjectResult>(await controllerA.GetBrand(CancellationToken.None));

            Assert.IsType<BadRequestObjectResult>(await controllerA.UpsertBrand(
                new UpsertTenantBrandCommand("Bad Slug!", "Studio A"),
                CancellationToken.None));

            var upserted = Assert.IsType<OkObjectResult>(await controllerA.UpsertBrand(
                new UpsertTenantBrandCommand(
                    Slug: "studio-a",
                    AppName: "Studio A",
                    CustomDomain: "Video.ClientA.com:443",
                    LogoMediaId: logoId,
                    WatermarkMediaId: watermarkId,
                    ThemeTokens: new ThemeTokensDto("#0b162a", "#c83803")),
                CancellationToken.None));
            var dto = Assert.IsType<TenantBrandDto>(upserted.Value);
            Assert.Equal("video.clienta.com", dto.CustomDomain);
            Assert.Equal(workspaceA, dto.WorkspaceId);

            // Public host lookup works even with no active tenant (pre-login)
            await using var anonDb = new VideoDbContext(Options(dbName), new VideoTenant());
            var anonController = new VideoBrandRepoController(anonDb, new VideoTenant());

            var resolved = Assert.IsType<OkObjectResult>(
                await anonController.ResolveByHost("VIDEO.CLIENTA.COM", CancellationToken.None));
            var publicTheme = Assert.IsType<PublicTenantThemeDto>(resolved.Value);
            Assert.Equal(workspaceA, publicTheme.WorkspaceId);
            Assert.Equal("Studio A", publicTheme.AppName);
            Assert.Equal(logoId, publicTheme.LogoMediaId);

            var resolvedBySubdomain = Assert.IsType<OkObjectResult>(
                await anonController.ResolveByHost("studio-a.geek-video.geekatyourspot.com", CancellationToken.None));
            Assert.Equal(workspaceA, Assert.IsType<PublicTenantThemeDto>(resolvedBySubdomain.Value).WorkspaceId);

            Assert.IsType<NotFoundObjectResult>(
                await anonController.ResolveByHost("unknown.example.com", CancellationToken.None));
        }

        // Workspace B cannot read Workspace A's brand
        await using var dbB = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceB));
        var controllerB = new VideoBrandRepoController(dbB, VideoTenant.For(workspaceB));
        Assert.IsType<NotFoundObjectResult>(await controllerB.GetBrand(CancellationToken.None));
    }

    [Fact]
    public async Task Shorts_and_jobs_controllers_enforce_workspace_scoping_and_lifecycle()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspaceA = Guid.NewGuid();
        var workspaceB = Guid.NewGuid();

        Guid projectId;
        Guid shortId;
        Guid jobId;

        await using (var dbA = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceA)))
        {
            var tenantA = VideoTenant.For(workspaceA);
            var projects = new VideoProjectsRepoController(dbA, tenantA);
            var jobs = new VideoJobsRepoController(dbA, tenantA);

            var createdProject = Assert.IsType<CreatedResult>(await projects.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Zapier Guide"),
                CancellationToken.None));
            projectId = Assert.IsType<VideoProjectDto>(createdProject.Value).Id;

            var createdShort = Assert.IsType<CreatedResult>(await projects.CreateShort(
                projectId,
                new CreateVideoShortCommand("Quick Zapier Tip", "Stop manual copy-paste", SceneIds: ["scene-1", "scene-2"]),
                CancellationToken.None));
            var shortDto = Assert.IsType<VideoShortDto>(createdShort.Value);
            shortId = shortDto.Id;
            Assert.Equal(VideoShortStatuses.Planned, shortDto.Status);

            var enqueued = Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
                new EnqueueRenderJobCommand(
                    projectId,
                    RenderJobTypes.ShortRepurpose,
                    new RenderSpecDto(Guid.Empty, Guid.Empty, projectId, shortId, RenderJobTypes.ShortRepurpose, ScenePadMs: 0),
                    VideoShortId: shortId),
                CancellationToken.None));
            var jobDto = Assert.IsType<RenderJobDto>(enqueued.Value);
            jobId = jobDto.Id;
            Assert.Equal(VideoBrandRules.DefaultScenePadMs, jobDto.RenderSpec.ScenePadMs);
            Assert.Equal(RenderJobStatuses.Queued, jobDto.Status);

            // Short transitioned to queued
            var shortAfterQueue = Assert.IsType<OkObjectResult>(
                await projects.GetShort(projectId, shortId, CancellationToken.None));
            Assert.Equal(VideoShortStatuses.Queued, Assert.IsType<VideoShortDto>(shortAfterQueue.Value).Status);

            // Cancel transitions job to cancelled and reverts Short back to planned
            var cancelled = Assert.IsType<OkObjectResult>(await jobs.CancelJob(jobId, CancellationToken.None));
            Assert.Equal(RenderJobStatuses.Cancelled, Assert.IsType<RenderJobDto>(cancelled.Value).Status);

            var shortAfterCancel = Assert.IsType<OkObjectResult>(
                await projects.GetShort(projectId, shortId, CancellationToken.None));
            Assert.Equal(VideoShortStatuses.Planned, Assert.IsType<VideoShortDto>(shortAfterCancel.Value).Status);

            // Double cancel returns 409 Conflict
            Assert.IsType<ConflictObjectResult>(await jobs.CancelJob(jobId, CancellationToken.None));

            // Set YouTube URL stamps project
            var yt = Assert.IsType<OkObjectResult>(await projects.SetProjectYouTube(
                projectId,
                new SetVideoProjectYouTubeCommand(YouTubeUrl: "https://www.youtube.com/watch?v=dQw4w9WgXcQ"),
                CancellationToken.None));
            Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", Assert.IsType<VideoProjectDto>(yt.Value).YouTubeUrl);
        }

        // Cross-workspace access is strictly refused with 404
        await using var dbB = new VideoDbContext(Options(dbName), VideoTenant.For(workspaceB));
        var tenantB = VideoTenant.For(workspaceB);
        var projectsB = new VideoProjectsRepoController(dbB, tenantB);
        var jobsB = new VideoJobsRepoController(dbB, tenantB);

        Assert.IsType<NotFoundObjectResult>(await projectsB.GetShort(projectId, shortId, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await jobsB.GetJob(jobId, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(await jobsB.CancelJob(jobId, CancellationToken.None));
    }

    [Fact]
    public async Task Deleting_short_or_project_with_short_repurpose_render_jobs_cascades_cleanly()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspace = Guid.NewGuid();
        var tenant = VideoTenant.For(workspace);

        Guid projectId;
        Guid short1Id;
        Guid job1Id;
        Guid short2Id;
        Guid job2Id;

        await using (var db = new VideoDbContext(Options(dbName), tenant))
        {
            var projects = new VideoProjectsRepoController(db, tenant);
            var jobs = new VideoJobsRepoController(db, tenant);

            var createdProject = Assert.IsType<CreatedResult>(await projects.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Cascade Test"),
                CancellationToken.None));
            projectId = Assert.IsType<VideoProjectDto>(createdProject.Value).Id;

            await projects.UpsertStoryboard(
                projectId,
                new UpsertVideoStoryboardCommand(0, "Cascade Board", "Desc"),
                CancellationToken.None);

            short1Id = Assert.IsType<VideoShortDto>(Assert.IsType<CreatedResult>(await projects.CreateShort(
                projectId, new CreateVideoShortCommand("Short 1"), CancellationToken.None)).Value).Id;
            job1Id = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
                new EnqueueRenderJobCommand(
                    projectId,
                    RenderJobTypes.ShortRepurpose,
                    new RenderSpecDto(Guid.Empty, workspace, projectId, short1Id, RenderJobTypes.ShortRepurpose),
                    VideoShortId: short1Id),
                CancellationToken.None)).Value).Id;

            short2Id = Assert.IsType<VideoShortDto>(Assert.IsType<CreatedResult>(await projects.CreateShort(
                projectId, new CreateVideoShortCommand("Short 2"), CancellationToken.None)).Value).Id;
            job2Id = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
                new EnqueueRenderJobCommand(
                    projectId,
                    RenderJobTypes.ShortRepurpose,
                    new RenderSpecDto(Guid.Empty, workspace, projectId, short2Id, RenderJobTypes.ShortRepurpose),
                    VideoShortId: short2Id),
                CancellationToken.None)).Value).Id;
        }

        // DeleteShort removes the Short and its short_repurpose render job cleanly
        await using (var dbDeleteShort = new VideoDbContext(Options(dbName), tenant))
        {
            var projects = new VideoProjectsRepoController(dbDeleteShort, tenant);
            Assert.IsType<OkObjectResult>(await projects.DeleteShort(projectId, short1Id, CancellationToken.None));
        }

        await using (var verifyAfterShort = new VideoDbContext(Options(dbName), tenant))
        {
            Assert.Null(await verifyAfterShort.VideoShorts.FirstOrDefaultAsync(x => x.Id == short1Id));
            Assert.Null(await verifyAfterShort.RenderJobs.FirstOrDefaultAsync(x => x.Id == job1Id));
            Assert.NotNull(await verifyAfterShort.VideoShorts.FirstOrDefaultAsync(x => x.Id == short2Id));
            Assert.NotNull(await verifyAfterShort.RenderJobs.FirstOrDefaultAsync(x => x.Id == job2Id));
        }

        // DeleteProject removes project, remaining Short, storyboard, and remaining short_repurpose render job cleanly
        await using (var dbDeleteProject = new VideoDbContext(Options(dbName), tenant))
        {
            var projects = new VideoProjectsRepoController(dbDeleteProject, tenant);
            Assert.IsType<OkObjectResult>(await projects.DeleteProject(projectId, CancellationToken.None));
        }

        await using (var verifyAfterProject = new VideoDbContext(Options(dbName), tenant))
        {
            Assert.Null(await verifyAfterProject.VideoProjects.FirstOrDefaultAsync(x => x.Id == projectId));
            Assert.Null(await verifyAfterProject.VideoStoryboards.FirstOrDefaultAsync(x => x.VideoProjectId == projectId));
            Assert.Null(await verifyAfterProject.VideoShorts.FirstOrDefaultAsync(x => x.Id == short2Id));
            Assert.Null(await verifyAfterProject.RenderJobs.FirstOrDefaultAsync(x => x.Id == job2Id));
        }
    }

    [Fact]
    public async Task Cancel_job_returns_conflict_if_worker_completes_concurrently_between_read_and_write()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspace = Guid.NewGuid();
        var tenant = VideoTenant.For(workspace);

        Guid projectId;
        Guid jobId;
        await using (var seed = new VideoDbContext(Options(dbName), tenant))
        {
            var projects = new VideoProjectsRepoController(seed, tenant);
            var jobs = new VideoJobsRepoController(seed, tenant);

            projectId = Assert.IsType<VideoProjectDto>(Assert.IsType<CreatedResult>(await projects.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Race Test"),
                CancellationToken.None)).Value).Id;
            jobId = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await jobs.EnqueueJob(
                new EnqueueRenderJobCommand(
                    projectId,
                    RenderJobTypes.LongForm,
                    new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
                CancellationToken.None)).Value).Id;
        }

        var racer = new ConcurrentWorkerCompleteInterceptor(dbName, workspace, projectId, jobId);
        var racingOptions = new DbContextOptionsBuilder<VideoDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(racer)
            .Options;

        await using (var racingDb = new VideoDbContext(racingOptions, tenant))
        {
            var jobs = new VideoJobsRepoController(racingDb, tenant);
            var result = await jobs.CancelJob(jobId, CancellationToken.None);
            Assert.IsType<ConflictObjectResult>(result);
        }

        // Terminal worker outcome must be preserved, never overwritten to cancelled
        await using var verify = new VideoDbContext(Options(dbName), tenant);
        var job = await verify.RenderJobs.AsNoTracking().SingleAsync(x => x.Id == jobId);
        var project = await verify.VideoProjects.AsNoTracking().SingleAsync(x => x.Id == projectId);
        Assert.Equal(RenderJobStatuses.Ready, job.Status);
        Assert.Equal(VideoProjectStatuses.Rendered, project.Status);
    }

    private sealed class ConcurrentWorkerCompleteInterceptor(
        string dbName,
        Guid workspaceId,
        Guid projectId,
        Guid jobId) : SaveChangesInterceptor
    {
        private bool _triggered;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_triggered)
            {
                _triggered = true;
                var tenant = VideoTenant.For(workspaceId);
                await using var workerDb = new VideoDbContext(Options(dbName), tenant);
                var job = await workerDb.RenderJobs.SingleAsync(x => x.Id == jobId, cancellationToken);
                var project = await workerDb.VideoProjects.SingleAsync(x => x.Id == projectId, cancellationToken);
                job.Status = RenderJobStatuses.Ready;
                job.ProgressPct = 100;
                job.CompletedAt = DateTime.UtcNow;
                project.Status = VideoProjectStatuses.Rendered;
                project.LongFormMediaId = Guid.NewGuid();
                await workerDb.SaveChangesAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Update_short_returns_conflict_if_another_writer_commits_between_read_and_save()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspace = Guid.NewGuid();
        var tenant = VideoTenant.For(workspace);

        Guid projectId;
        VideoShortDto seededShort;
        await using (var seed = new VideoDbContext(Options(dbName), tenant))
        {
            var projects = new VideoProjectsRepoController(seed, tenant);
            projectId = Assert.IsType<VideoProjectDto>(Assert.IsType<CreatedResult>(await projects.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Short Concurrency Test"),
                CancellationToken.None)).Value).Id;
            seededShort = Assert.IsType<VideoShortDto>(Assert.IsType<CreatedResult>(await projects.CreateShort(
                projectId,
                new CreateVideoShortCommand("Initial Short Title"),
                CancellationToken.None)).Value);
        }

        var racer = new ConcurrentShortUpdateInterceptor(dbName, workspace, seededShort.Id);
        var racingOptions = new DbContextOptionsBuilder<VideoDbContext>()
            .UseInMemoryDatabase(dbName)
            .AddInterceptors(racer)
            .Options;

        await using (var racingDb = new VideoDbContext(racingOptions, tenant))
        {
            var projects = new VideoProjectsRepoController(racingDb, tenant);
            var result = await projects.UpdateShort(
                projectId,
                seededShort.Id,
                new UpdateVideoShortCommand(Title: "Loser Overwrite", ExpectedUpdatedAt: seededShort.UpdatedAt),
                CancellationToken.None);
            Assert.IsType<ConflictObjectResult>(result);
        }

        await using var verify = new VideoDbContext(Options(dbName), tenant);
        var row = await verify.VideoShorts.AsNoTracking().SingleAsync(x => x.Id == seededShort.Id);
        Assert.Equal("Winner Edit", row.Title);
    }

    private sealed class ConcurrentShortUpdateInterceptor(
        string dbName,
        Guid workspaceId,
        Guid shortId) : SaveChangesInterceptor
    {
        private bool _triggered;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_triggered)
            {
                _triggered = true;
                var tenant = VideoTenant.For(workspaceId);
                await using var concurrentDb = new VideoDbContext(Options(dbName), tenant);
                var row = await concurrentDb.VideoShorts.SingleAsync(x => x.Id == shortId, cancellationToken);
                row.Title = "Winner Edit";
                row.UpdatedAt = DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc).AddTicks(20);
                await concurrentDb.SaveChangesAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task DeleteProject_DeleteShort_and_EnqueueJob_return_409_VideoRefusal_on_concurrency_or_unique_violation()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var workspace = Guid.NewGuid();
        var tenant = VideoTenant.For(workspace);

        Guid projectId;
        Guid shortId;
        await using (var seed = new VideoDbContext(Options(dbName), tenant))
        {
            var projects = new VideoProjectsRepoController(seed, tenant);
            projectId = Assert.IsType<VideoProjectDto>(Assert.IsType<CreatedResult>(await projects.CreateProject(
                new CreateVideoProjectCommand(VideoSourceTypes.SitePage, "Concurrency Delete Test"),
                CancellationToken.None)).Value).Id;
            shortId = Assert.IsType<VideoShortDto>(Assert.IsType<CreatedResult>(await projects.CreateShort(
                projectId,
                new CreateVideoShortCommand("Short to race"),
                CancellationToken.None)).Value).Id;
        }

        DbContextOptions<VideoDbContext> ThrowingOptions(Exception ex) =>
            new DbContextOptionsBuilder<VideoDbContext>()
                .UseInMemoryDatabase(dbName)
                .AddInterceptors(new ThrowOnceOnSaveInterceptor(ex))
                .Options;

        static void AssertConflictRefusal(IActionResult actionResult)
        {
            var conflict = Assert.IsType<ConflictObjectResult>(actionResult);
            Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
            var refusal = Assert.IsType<VideoRefusal>(conflict.Value);
            Assert.Equal(VideoFailureCodes.Conflict, refusal.Code);
        }

        // 1. DeleteProject concurrency conflict -> 409 VideoRefusal
        await using (var db = new VideoDbContext(ThrowingOptions(new DbUpdateConcurrencyException("row gone")), tenant))
        {
            var ctrl = new VideoProjectsRepoController(db, tenant);
            AssertConflictRefusal(await ctrl.DeleteProject(projectId, CancellationToken.None));
        }

        // 2. DeleteShort concurrency conflict -> 409 VideoRefusal
        await using (var db = new VideoDbContext(ThrowingOptions(new DbUpdateConcurrencyException("short modified")), tenant))
        {
            var ctrl = new VideoProjectsRepoController(db, tenant);
            AssertConflictRefusal(await ctrl.DeleteShort(projectId, shortId, CancellationToken.None));
        }

        // 3. EnqueueJob concurrency conflict -> 409 VideoRefusal
        await using (var db = new VideoDbContext(ThrowingOptions(new DbUpdateConcurrencyException("short row race")), tenant))
        {
            var ctrl = new VideoJobsRepoController(db, tenant);
            AssertConflictRefusal(await ctrl.EnqueueJob(
                new EnqueueRenderJobCommand(
                    projectId,
                    RenderJobTypes.ShortRepurpose,
                    new RenderSpecDto(Guid.Empty, workspace, projectId, shortId, RenderJobTypes.ShortRepurpose),
                    VideoShortId: shortId),
                CancellationToken.None));
        }

        // 4. EnqueueJob duplicate JobId (Postgres 23505 unique_violation) -> 409 VideoRefusal
        var uniqueViolation = new DbUpdateException(
            "duplicate key value violates unique constraint",
            new PostgresException("duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation));
        await using (var db = new VideoDbContext(ThrowingOptions(uniqueViolation), tenant))
        {
            var ctrl = new VideoJobsRepoController(db, tenant);
            AssertConflictRefusal(await ctrl.EnqueueJob(
                new EnqueueRenderJobCommand(
                    projectId,
                    RenderJobTypes.LongForm,
                    new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm),
                    JobId: Guid.NewGuid()),
                CancellationToken.None));
        }

        // 5. VideoJobsRepoController.Complete rejects null/empty outputMediaId on non-preview jobs with 400 invalid_request.
        await using (var db = new VideoDbContext(Options(dbName), tenant))
        {
            var ctrl = new VideoJobsRepoController(db, tenant);
            var enqueued = Assert.IsType<RenderJobDto>(Assert.IsType<CreatedResult>(await ctrl.EnqueueJob(
                new EnqueueRenderJobCommand(
                    projectId,
                    RenderJobTypes.LongForm,
                    new RenderSpecDto(Guid.Empty, workspace, projectId, null, RenderJobTypes.LongForm)),
                CancellationToken.None)).Value);

            var badNull = Assert.IsType<BadRequestObjectResult>(await ctrl.Complete(
                enqueued.Id,
                new CompleteRenderJobCommand("mac-m4", OutputMediaId: null),
                CancellationToken.None));
            Assert.Equal(VideoFailureCodes.InvalidRequest, Assert.IsType<VideoRefusal>(badNull.Value).Code);

            var badEmpty = Assert.IsType<BadRequestObjectResult>(await ctrl.Complete(
                enqueued.Id,
                new CompleteRenderJobCommand("mac-m4", OutputMediaId: Guid.Empty),
                CancellationToken.None));
            Assert.Equal(VideoFailureCodes.InvalidRequest, Assert.IsType<VideoRefusal>(badEmpty.Value).Code);
        }
    }

    private sealed class ThrowOnceOnSaveInterceptor(Exception toThrow) : SaveChangesInterceptor
    {
        private bool _thrown;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_thrown)
            {
                _thrown = true;
                throw toThrow;
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
