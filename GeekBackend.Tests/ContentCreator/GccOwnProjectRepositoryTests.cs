using GeekApplication.Models.ContentCreator;
using GeekRepository.Controllers.ContentCreator;
using GeekRepository.Data;
using GeekRepository.Data.Entities.ContentCreator;
using GeekRepository.Repositories.ContentCreator;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GeekBackend.Tests.ContentCreator;

/// <summary>
/// What a person sees in Content Creator (Jeff, 2026-12-05), as GeekRepository's one query (<see cref="GccTenancy"/>) answers it: the
/// clients they own, and everything under them; the clients with no owner only for the operator; nothing of anyone else's. The same
/// query answers Geek-Social-v2's project reads (<see cref="GccOwnProjectRepository"/>), Content Creator's "may this route name this
/// id" (<see cref="GccTenancyRepository"/>) and the client list and name lookup (<see cref="GccClientRepository"/>).
/// </summary>
public sealed class GccOwnProjectRepositoryTests
{
    private static readonly Guid Me = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Someone = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid Operator = Guid.Parse("33333333-3333-3333-3333-333333333333");

    private static GccViewer As(Guid person) => new(person, Operator);

    /// <summary>One client and one of each thing under it: a project, its create, a page in that create, and the page's version.</summary>
    private sealed record Held(GccClient Client, GccProject Project, GccCreate Create, GccArtifact Page, GccArtifactVersion Version)
    {
        public IEnumerable<(GccHeld Held, Guid Id)> Each() =>
        [
            (GccHeld.Client, Client.Id), (GccHeld.Project, Project.Id), (GccHeld.Create, Create.Id), (GccHeld.Artifact, Page.Id),
            (GccHeld.Version, Version.Id),
        ];
    }

    // ----- the rule -----

    [Fact]
    public async Task A_person_sees_the_client_they_own_and_everything_under_it()
    {
        await using var db = Db();
        var mine = await HoldAsync(db, "Acme", Me);

        foreach (var (held, id) in mine.Each())
            Assert.True(await GccTenancy.SeesAsync(db, As(Me), held, id, default), $"{held} {id}");
        Assert.Equal(mine.Project.Id, Assert.Single(await Own(db).ListAsync(As(Me))).Id);
        Assert.Equal(mine.Project.Id, (await Own(db).GetAsync(mine.Project.Id, As(Me)))!.Id);
    }

    [Fact]
    public async Task Another_persons_client_and_everything_under_it_is_not_seen_even_by_the_operator()
    {
        await using var db = Db();
        var theirs = await HoldAsync(db, "Acme", Someone);

        foreach (var viewer in new[] { As(Me), As(Operator) })
        {
            foreach (var (held, id) in theirs.Each())
                Assert.False(await GccTenancy.SeesAsync(db, viewer, held, id, default), $"{viewer.UserId} {held}");
            Assert.Empty(await Own(db).ListAsync(viewer));
            Assert.Null(await Own(db).GetAsync(theirs.Project.Id, viewer));
        }
    }

    [Fact]
    public async Task A_client_with_no_owner_is_the_operators_and_seen_by_no_one_else()
    {
        await using var db = Db();
        var ownerless = await HoldAsync(db, "Geek At Your Spot", owner: null);
        var operatorsOwn = await HoldAsync(db, "Operator's own", Operator);

        foreach (var (held, id) in ownerless.Each())
        {
            Assert.True(await GccTenancy.SeesAsync(db, As(Operator), held, id, default), $"operator {held}");
            Assert.False(await GccTenancy.SeesAsync(db, As(Me), held, id, default), $"me {held}");
        }
        Assert.Equal(
            new[] { ownerless.Project.Id, operatorsOwn.Project.Id }.Order(),
            (await Own(db).ListAsync(As(Operator))).Select(p => p.Id).Order());
        Assert.Empty(await Own(db).ListAsync(As(Me)));
    }

    [Fact]
    public async Task With_no_operator_set_a_client_with_no_owner_is_seen_by_no_one_never_by_everyone()
    {
        await using var db = Db();
        var ownerless = await HoldAsync(db, "Geek At Your Spot", owner: null);

        foreach (var person in new[] { Me, Operator })
        {
            var viewer = new GccViewer(person, null);
            Assert.False(viewer.SeesOwnerless);
            foreach (var (held, id) in ownerless.Each())
                Assert.False(await GccTenancy.SeesAsync(db, viewer, held, id, default), $"{person} {held}");
            Assert.Empty(await Own(db).ListAsync(viewer));
        }
    }

    [Fact]
    public async Task No_person_sees_nothing_even_where_the_operator_is_no_person_too()
    {
        await using var db = Db();
        var ownerless = await HoldAsync(db, "Geek At Your Spot", owner: null);
        await HoldAsync(db, "Nobody's", Guid.Empty);

        var nobody = new GccViewer(Guid.Empty, Guid.Empty);
        Assert.False(nobody.SeesOwnerless);
        Assert.Empty(await GccTenancy.Clients(db, nobody).ToListAsync());
        Assert.Empty(await Own(db).ListAsync(nobody));
        Assert.Null(await Own(db).GetAsync(ownerless.Project.Id, nobody));
    }

    [Fact]
    public async Task An_id_that_is_nothing_is_not_seen_the_same_answer_as_one_that_is_not_theirs()
    {
        await using var db = Db();
        await HoldAsync(db, "Acme", Me);

        foreach (var held in Enum.GetValues<GccHeld>())
            Assert.False(await new GccTenancyRepository(db).SeesAsync(As(Me), held, Guid.NewGuid()), held.ToString());
    }

    [Fact]
    public async Task A_page_is_seen_through_its_creates_client_not_the_project_it_is_filed_under()
    {
        await using var db = Db();
        var mine = await HoldAsync(db, "Acme", Me);
        var theirs = await HoldAsync(db, "Theirs", Someone);
        var crossed = new GccArtifact { CreateId = theirs.Create.Id, ProjectId = mine.Project.Id, Type = "blog", Name = "Crossed" };
        db.GccArtifacts.Add(crossed);
        await db.SaveChangesAsync();

        Assert.False(await GccTenancy.SeesAsync(db, As(Me), GccHeld.Artifact, crossed.Id, default));
        Assert.True(await GccTenancy.SeesAsync(db, As(Someone), GccHeld.Artifact, crossed.Id, default));
    }

    // ----- the projects Geek-Social-v2 reads -----

    [Fact]
    public async Task A_deleted_project_is_gone_for_its_owner_too()
    {
        await using var db = Db();
        var mine = await HoldAsync(db, "Acme", Me);
        mine.Project.DeletedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync();

        Assert.Empty(await Own(db).ListAsync(As(Me)));
        Assert.Null(await Own(db).GetAsync(mine.Project.Id, As(Me)));
    }

    [Fact]
    public async Task Whose_a_project_is_follows_its_client_not_who_made_it_or_saved_its_brief()
    {
        await using var db = Db();
        var theirs = await HoldAsync(db, "Theirs", Someone);
        db.GccProjectLog.Add(new GccProjectLogEntry
        {
            ProjectId = theirs.Project.Id, ActorUserId = Me.ToString(), EventType = GccProjectLogEventTypes.ProjectCreated,
        });
        db.GccProjectRevisions.Add(new GccProjectRevision { ProjectId = theirs.Project.Id, SavedBy = Me.ToString(), Kind = "manual" });
        await db.SaveChangesAsync();

        Assert.Empty(await Own(db).ListAsync(As(Me)));
        Assert.Equal(theirs.Project.Id, Assert.Single(await Own(db).ListAsync(As(Someone))).Id);
    }

    [Fact]
    public async Task The_newest_started_comes_first()
    {
        await using var db = Db();
        var client = await ClientAsync(db, "Acme", Me);
        await ProjectAsync(db, client, "Older", new DateOnly(2026, 10, 1));
        await ProjectAsync(db, client, "Newer", new DateOnly(2026, 10, 29));

        Assert.Equal(["Newer", "Older"], (await Own(db).ListAsync(As(Me))).Select(p => p.Name));
    }

    // ----- the clients a person picks from -----

    [Fact]
    public async Task The_client_list_and_the_name_lookup_hold_only_the_clients_the_person_sees()
    {
        await using var db = Db();
        await ClientAsync(db, "Acme", Me);
        await ClientAsync(db, "Acme", Someone);
        await ClientAsync(db, "Geek At Your Spot", owner: null);
        var clients = new GccClientRepository(db);

        Assert.Equal(["Acme"], (await clients.ListAsync(As(Me))).Select(c => c.Name));
        // The operator sees the ownerless client, and neither person's Acme.
        Assert.Equal(["Geek At Your Spot"], (await clients.ListAsync(As(Operator))).Select(c => c.Name));
        Assert.Single(await clients.NamedAsync("  acme ", As(Me)));
        Assert.Empty(await clients.NamedAsync("Geek At Your Spot", As(Me)));
        Assert.Single(await clients.NamedAsync("geek at your spot", As(Operator)));
    }

    [Fact]
    public async Task A_new_client_is_owned_by_the_person_who_made_it_and_a_name_they_already_see_is_refused()
    {
        await using var db = Db();
        await ClientAsync(db, "Geek At Your Spot", owner: null);
        var clients = Clients(db);

        var made = Assert.IsType<CreatedAtActionResult>((await clients.Create(Command("Acme"), Me, Operator, default)).Result);
        var acme = Assert.IsType<GccClientDto>(made.Value);
        Assert.Equal(Me, (await db.GccClients.SingleAsync(c => c.Id == acme.Id)).OwnerUserId);

        // Another person may have an Acme of their own; neither sees the other's.
        Assert.IsType<CreatedAtActionResult>((await clients.Create(Command("Acme"), Someone, Operator, default)).Result);

        var twice = Assert.IsType<ConflictObjectResult>((await clients.Create(Command(" acme "), Me, Operator, default)).Result);
        Assert.Contains("You already have a client named \"acme\"", Assert.IsType<string>(twice.Value), StringComparison.Ordinal);
        // The operator sees the ownerless one, so cannot make a second of its name; another person can.
        Assert.IsType<ConflictObjectResult>((await clients.Create(Command("Geek At Your Spot"), Operator, Operator, default)).Result);
        Assert.IsType<CreatedAtActionResult>((await clients.Create(Command("Geek At Your Spot"), Me, Operator, default)).Result);
        Assert.Equal(3, await db.GccClients.CountAsync(c => c.OwnerUserId != null));
    }

    [Fact]
    public async Task A_client_is_made_listed_found_and_renamed_only_for_a_person()
    {
        await using var db = Db();
        var acme = await ClientAsync(db, "Acme", Me);
        var clients = Clients(db);

        Assert.IsType<BadRequestObjectResult>((await clients.Create(Command("Globex"), Guid.Empty, Operator, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await clients.List(Guid.Empty, Operator, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await clients.Named("Acme", Guid.Empty, Operator, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await clients.Update(acme.Id, Update(acme.Id, "Globex"), Guid.Empty, Operator, default)).Result);
        Assert.Equal(["Acme"], await db.GccClients.Select(c => c.Name).ToListAsync());
        await Assert.ThrowsAsync<ArgumentException>(() => new GccClientRepository(db).CreateAsync(Command("Globex"), Guid.Empty));
    }

    [Fact]
    public async Task A_rename_to_the_name_of_another_client_the_person_sees_is_refused_and_keeping_its_own_name_is_not()
    {
        await using var db = Db();
        var acme = await ClientAsync(db, "Acme", Me);
        await ClientAsync(db, "Globex", Me);
        await ClientAsync(db, "Initech", Someone);
        var clients = Clients(db);

        Assert.IsType<ConflictObjectResult>((await clients.Update(acme.Id, Update(acme.Id, "globex"), Me, Operator, default)).Result);
        Assert.IsType<OkObjectResult>((await clients.Update(acme.Id, Update(acme.Id, "Acme"), Me, Operator, default)).Result);
        Assert.IsType<OkObjectResult>((await clients.Update(acme.Id, Update(acme.Id, "Initech"), Me, Operator, default)).Result);
        Assert.Equal("Initech", (await db.GccClients.AsNoTracking().SingleAsync(c => c.Id == acme.Id)).Name);
    }

    [Fact]
    public async Task GeekRepository_answers_whether_a_person_sees_a_thing_204_yes_404_no()
    {
        await using var db = Db();
        var mine = await HoldAsync(db, "Acme", Me);
        var viewers = new GccViewersController(new GccTenancyRepository(db));

        Assert.IsType<NoContentResult>(await viewers.Sees(Me, GccHeld.Version, mine.Version.Id, Operator, default));
        Assert.IsType<NotFoundResult>(await viewers.Sees(Someone, GccHeld.Version, mine.Version.Id, Operator, default));
        Assert.IsType<BadRequestObjectResult>(await viewers.Sees(Me, (GccHeld)99, mine.Version.Id, Operator, default));
    }

    // ----- building it -----

    private static GccOwnProjectRepository Own(ContentCreatorDbContext db) => new(db, new GccProjectRepository(db));

    private static GccClientsController Clients(ContentCreatorDbContext db) =>
        new(new GccClientRepository(db), NullLogger<GccClientsController>.Instance);

    private static CreateGccClientCommand Command(string name) => new(name, "Pat", "pat@example.test", "billing@example.test", 30, "USD");

    private static UpdateGccClientCommand Update(Guid id, string name) =>
        new(id, name, "Pat", "pat@example.test", "billing@example.test", 30, "USD");

    private static async Task<Held> HoldAsync(ContentCreatorDbContext db, string name, Guid? owner)
    {
        var client = await ClientAsync(db, name, owner);
        var project = await ProjectAsync(db, client, $"{name} project", new DateOnly(2026, 10, 29));
        var create = new GccCreate { ClientId = client.Id, ProjectId = project.Id, OwnerUserId = owner ?? Guid.Empty, StartingContentType = "pillar" };
        db.GccCreates.Add(create);
        var page = new GccArtifact { CreateId = create.Id, ProjectId = project.Id, Type = "pillar", Name = $"{name} pillar" };
        db.GccArtifacts.Add(page);
        var version = new GccArtifactVersion { ArtifactId = page.Id, VersionNumber = 1 };
        db.GccArtifactVersions.Add(version);
        await db.SaveChangesAsync();
        return new Held(client, project, create, page, version);
    }

    private static async Task<GccClient> ClientAsync(ContentCreatorDbContext db, string name, Guid? owner)
    {
        var client = new GccClient
        {
            Name = name, OwnerUserId = owner, ContactName = "Pat", ContactEmail = "pat@example.test", BillingEmail = "billing@example.test",
            PaymentTermsDays = 30, Currency = "USD",
        };
        db.GccClients.Add(client);
        await db.SaveChangesAsync();
        return client;
    }

    private static async Task<GccProject> ProjectAsync(ContentCreatorDbContext db, GccClient client, string name, DateOnly started)
    {
        var project = new GccProject
        {
            ClientId = client.Id,
            IdempotencyKey = Guid.NewGuid(),
            Name = name,
            Status = GccProjectStatuses.Planned,
            StartDate = started,
            PartnerUrls = [],
            CompetitorUrls = [],
        };
        db.GccProjects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }

    private static ContentCreatorDbContext Db() => new(
        new DbContextOptionsBuilder<ContentCreatorDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
