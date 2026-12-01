using GeekApplication.Models.ContentCreator;

namespace GeekApplication.Interfaces.ContentCreator;

/// <summary>
/// One person's own projects: those they created, and those whose brief they saved.
/// </summary>
/// <remarks>
/// A project belongs to a client and not to a person, and Content Creator's own routes show every project to
/// whoever holds content-creator.manage. A caller without that scope may read only its own person's projects,
/// and this is where "own" is decided: from the record of who did it, which is written with the change and is
/// the token's subject, never from what a caller says of itself.
/// </remarks>
public interface IGccOwnProjectRepository
{
    /// <summary>The person's own live projects, newest start date first.</summary>
    Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(string userId, CancellationToken ct = default);

    /// <summary>The project, or null when there is no such live project or it is not this person's own.</summary>
    Task<GccProjectDto?> GetAsync(Guid projectId, string userId, CancellationToken ct = default);
}
