using GeekApplication.Models.ContentCreator;
using GeekRepository.Data;
using GeekRepository.Data.Entities.ContentCreator;
using GeekRepository.Repositories.ContentCreator;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace GeekBackend.Tests.ContentCreator;

/// <summary>Which projects are a person's own: those they created and those whose brief they saved, and no other.</summary>
public sealed class GccOwnProjectRepositoryTests
{
    private const string Me = "11111111-1111-1111-1111-111111111111";
    private const string Someone = "22222222-2222-2222-2222-222222222222";

    [Fact]
    public async Task A_project_I_created_is_mine()
    {
        await using var db = Db();
        var mine = await Project(db, "Ad Spend Optimization");
        await Created(db, mine, Me);

        var listed = Assert.Single(await Own(db).ListAsync(Me));
        Assert.Equal(mine.Id, listed.Id);
        Assert.Equal("Ad Spend Optimization", listed.Name);
        Assert.Equal(mine.Id, (await Own(db).GetAsync(mine.Id, Me))!.Id);
    }

    [Fact]
    public async Task A_project_whose_brief_I_saved_is_mine()
    {
        await using var db = Db();
        var project = await Project(db, "Payroll");
        await Created(db, project, Someone);
        await Saved(db, project, Me, "manual");

        Assert.Equal(project.Id, Assert.Single(await Own(db).ListAsync(Me)).Id);
    }

    [Fact]
    public async Task Another_persons_project_is_not_listed_and_not_read()
    {
        await using var db = Db();
        var theirs = await Project(db, "Theirs");
        await Created(db, theirs, Someone);
        await Saved(db, theirs, Someone, "manual");

        Assert.Empty(await Own(db).ListAsync(Me));
        Assert.Null(await Own(db).GetAsync(theirs.Id, Me));
    }

    [Fact]
    public async Task Changing_a_project_or_copying_its_brief_for_someone_does_not_make_it_mine()
    {
        await using var db = Db();
        var project = await Project(db, "Theirs");
        await Created(db, project, Someone);
        await Log(db, project, Me, GccProjectLogEventTypes.ProjectUpdated);
        await Saved(db, project, Me, "backfill");

        Assert.Empty(await Own(db).ListAsync(Me));
        Assert.Null(await Own(db).GetAsync(project.Id, Me));
    }

    [Fact]
    public async Task A_deleted_project_is_gone_for_its_owner_too()
    {
        await using var db = Db();
        var project = await Project(db, "Deleted");
        await Created(db, project, Me);
        project.DeletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        Assert.Empty(await Own(db).ListAsync(Me));
        Assert.Null(await Own(db).GetAsync(project.Id, Me));
    }

    [Fact]
    public async Task Nobody_owns_anything()
    {
        await using var db = Db();
        var project = await Project(db, "Blank");
        await Created(db, project, "");

        Assert.Empty(await Own(db).ListAsync(""));
        Assert.Null(await Own(db).GetAsync(project.Id, "  "));
    }

    [Fact]
    public async Task The_newest_started_comes_first()
    {
        await using var db = Db();
        var older = await Project(db, "Older", new DateOnly(2026, 10, 1));
        var newer = await Project(db, "Newer", new DateOnly(2026, 10, 29));
        await Created(db, older, Me);
        await Created(db, newer, Me);

        Assert.Equal(["Newer", "Older"], (await Own(db).ListAsync(Me)).Select(p => p.Name));
    }

    private static GccOwnProjectRepository Own(ContentCreatorDbContext db) => new(db, new GccProjectRepository(db));

    private static async Task<GccProject> Project(ContentCreatorDbContext db, string name, DateOnly? started = null)
    {
        var project = new GccProject
        {
            ClientId = Guid.NewGuid(),
            IdempotencyKey = Guid.NewGuid(),
            Name = name,
            Status = GccProjectStatuses.Planned,
            StartDate = started ?? new DateOnly(2026, 10, 29),
            PartnerUrls = [],
            CompetitorUrls = [],
        };
        db.GccProjects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private static Task Created(ContentCreatorDbContext db, GccProject project, string by) =>
        Log(db, project, by, GccProjectLogEventTypes.ProjectCreated);

    private static async Task Log(ContentCreatorDbContext db, GccProject project, string by, string eventType)
    {
        db.GccProjectLog.Add(new GccProjectLogEntry { ProjectId = project.Id, ActorUserId = by, EventType = eventType });
        await db.SaveChangesAsync();
    }

    private static async Task Saved(ContentCreatorDbContext db, GccProject project, string by, string kind)
    {
        db.GccProjectRevisions.Add(new GccProjectRevision { ProjectId = project.Id, SavedBy = by, Kind = kind });
        await db.SaveChangesAsync();
    }

    private static ContentCreatorDbContext Db() => new(
        new DbContextOptionsBuilder<ContentCreatorDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
