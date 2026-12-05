using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekRepository.Data;
using GeekRepository.Data.Entities.ContentCreator;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.ContentCreator;

/// <summary>The live projects a person sees, by the one rule (<see cref="GccTenancy"/>). Reads only.</summary>
public sealed class GccOwnProjectRepository(ContentCreatorDbContext db, IGccProjectRepository projects) : IGccOwnProjectRepository
{
    public async Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default) =>
        await Seen(viewer)
            .OrderByDescending(p => p.StartDate)
            .ThenByDescending(p => p.CreatedAtUtc)
            .Select(p => new GccOwnProjectDto(p.Id, p.Name, p.Topic, p.Status, p.StartDate, p.CreatedAtUtc))
            .ToListAsync(ct);

    public async Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default)
    {
        if (!await Seen(viewer).AnyAsync(p => p.Id == projectId, ct)) return null;
        return await projects.GetByIdAsync(projectId, ct);
    }

    private IQueryable<GccProject> Seen(GccViewer viewer) =>
        GccTenancy.Projects(db, viewer).Where(p => p.DeletedAtUtc == null);
}
