using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekRepository.Data;
using GeekRepository.Data.Entities.ContentCreator;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.ContentCreator;

/// <summary>
/// What a person sees in Content Creator (<see cref="GccViewer"/>): the clients they own, the ownerless clients too when they are
/// the operator, and everything under those clients and nothing else.
/// </summary>
/// <remarks>
/// The only place the rule is written as a query. Content Creator's routes ask it through <see cref="GccTenancyRepository"/>,
/// Geek-Social-v2's own-project reads through <see cref="GccOwnProjectRepository"/>, and the client list and name lookup through
/// <see cref="GccClientRepository"/>; each composes the queries here, so no second definition exists to drift. A project, a
/// create, a page and a version are seen through their client: a project and a create by their own client, a page by its
/// create's, a version by its page's.
/// </remarks>
public static class GccTenancy
{
    public static IQueryable<GccClient> Clients(ContentCreatorDbContext db, GccViewer viewer)
    {
        var user = viewer.UserId;
        var ownerless = viewer.SeesOwnerless;
        if (user == Guid.Empty) return db.GccClients.AsNoTracking().Where(c => false);
        return db.GccClients.AsNoTracking()
            .Where(c => c.OwnerUserId == user || (ownerless && c.OwnerUserId == null));
    }

    public static IQueryable<GccProject> Projects(ContentCreatorDbContext db, GccViewer viewer)
    {
        var clients = Clients(db, viewer);
        return db.GccProjects.AsNoTracking().Where(p => clients.Any(c => c.Id == p.ClientId));
    }

    public static IQueryable<GccCreate> Creates(ContentCreatorDbContext db, GccViewer viewer)
    {
        var clients = Clients(db, viewer);
        return db.GccCreates.AsNoTracking().Where(create => clients.Any(c => c.Id == create.ClientId));
    }

    public static IQueryable<GccArtifact> Artifacts(ContentCreatorDbContext db, GccViewer viewer)
    {
        var creates = Creates(db, viewer);
        return db.GccArtifacts.AsNoTracking().Where(a => creates.Any(c => c.Id == a.CreateId));
    }

    public static IQueryable<GccArtifactVersion> Versions(ContentCreatorDbContext db, GccViewer viewer)
    {
        var artifacts = Artifacts(db, viewer);
        return db.GccArtifactVersions.AsNoTracking().Where(v => artifacts.Any(a => a.Id == v.ArtifactId));
    }

    public static Task<bool> SeesAsync(
        ContentCreatorDbContext db, GccViewer viewer, GccHeld held, Guid id, CancellationToken ct) => held switch
    {
        GccHeld.Client => Clients(db, viewer).AnyAsync(c => c.Id == id, ct),
        GccHeld.Project => Projects(db, viewer).AnyAsync(p => p.Id == id, ct),
        GccHeld.Create => Creates(db, viewer).AnyAsync(c => c.Id == id, ct),
        GccHeld.Artifact => Artifacts(db, viewer).AnyAsync(a => a.Id == id, ct),
        GccHeld.Version => Versions(db, viewer).AnyAsync(v => v.Id == id, ct),
        _ => throw new ArgumentOutOfRangeException(nameof(held), held, "Content Creator holds no such thing."),
    };
}

/// <summary>Whether a person sees one thing in Content Creator, by <see cref="GccTenancy"/>.</summary>
public sealed class GccTenancyRepository(ContentCreatorDbContext db) : IGccTenancy
{
    public Task<bool> SeesAsync(GccViewer viewer, GccHeld held, Guid id, CancellationToken ct = default) =>
        GccTenancy.SeesAsync(db, viewer, held, id, ct);
}
