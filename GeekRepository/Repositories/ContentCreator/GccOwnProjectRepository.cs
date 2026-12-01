using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekRepository.Data;
using GeekRepository.Data.Entities.ContentCreator;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.ContentCreator;

/// <summary>One person's own projects, read from the log and from the saved briefs. Reads only.</summary>
public sealed class GccOwnProjectRepository(ContentCreatorDbContext db, IGccProjectRepository projects) : IGccOwnProjectRepository
{
    /// <summary>A brief a person saved. The other kind, a backfill, is an operator's copy of one.</summary>
    private const string SavedByAPerson = "manual";

    public async Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId)) return [];
        return await OwnedBy(userId)
            .OrderByDescending(p => p.StartDate)
            .ThenByDescending(p => p.CreatedAtUtc)
            .Select(p => new GccOwnProjectDto(p.Id, p.Name, p.Topic, p.Status, p.StartDate, p.CreatedAtUtc))
            .ToListAsync(ct);
    }

    public async Task<GccProjectDto?> GetAsync(Guid projectId, string userId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(userId) || !await OwnedBy(userId).AnyAsync(p => p.Id == projectId, ct)) return null;
        return await projects.GetByIdAsync(projectId, ct);
    }

    private IQueryable<GccProject> OwnedBy(string userId) =>
        db.GccProjects.AsNoTracking().Where(p => p.DeletedAtUtc == null
            && (db.GccProjectLog.Any(e => e.ProjectId == p.Id
                    && e.EventType == GccProjectLogEventTypes.ProjectCreated
                    && e.ActorUserId == userId)
                || db.GccProjectRevisions.Any(r => r.ProjectId == p.Id
                    && r.Kind == SavedByAPerson
                    && r.SavedBy == userId)));
}
