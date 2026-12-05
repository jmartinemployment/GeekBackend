using GeekApplication.Models.ContentCreator;

namespace GeekApplication.Interfaces.ContentCreator;

/// <summary>
/// The projects a person sees: those under the clients they own, and for the operator also those under the clients that have
/// no owner (<see cref="GccViewer"/>).
/// </summary>
/// <remarks>
/// This is the same rule Content Creator's own routes refuse by (<see cref="IGccTenancy"/>), applied by the same query in
/// GeekRepository, so Geek-Social-v2 and Content Creator cannot disagree about whose a project is. The person is the token's
/// subject, never what a caller says of itself.
/// </remarks>
public interface IGccOwnProjectRepository
{
    /// <summary>The live projects the viewer sees, newest start date first.</summary>
    Task<IReadOnlyList<GccOwnProjectDto>> ListAsync(GccViewer viewer, CancellationToken ct = default);

    /// <summary>The project, or null when there is no such live project or the viewer does not see it.</summary>
    Task<GccProjectDto?> GetAsync(Guid projectId, GccViewer viewer, CancellationToken ct = default);
}

/// <summary>Whether a person sees one client, project, create, page or version in Content Creator.</summary>
public interface IGccTenancy
{
    /// <summary>
    /// True when the thing exists and its client is one the viewer sees (<see cref="GccViewer"/>); false when there is no such
    /// thing or it is under a client the viewer does not see. The two are one answer on purpose: a route answers both 404.
    /// </summary>
    Task<bool> SeesAsync(GccViewer viewer, GccHeld held, Guid id, CancellationToken ct = default);
}
