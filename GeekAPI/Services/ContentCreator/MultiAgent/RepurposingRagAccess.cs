namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// Who may use the RAG library from Geek-Social-v2: the one workspace whose owner is <c>REPURPOSING_RAG_OWNER_USER_ID</c>, Jeff's
/// GeekOAuth subject (Jeff, 2026-12-02: "Other workspaces do not have access to Rag"; the library holds his own crawls). Every other
/// workspace uses <c>video</c> and <c>text</c> only. An unset setting allows no one, never everyone; a set one that is not a user id
/// stops the service from starting, because a typo would otherwise read as "no one" and look like a working service.
/// </summary>
public sealed class RepurposingRagAccess
{
    public const string OwnerVariable = "REPURPOSING_RAG_OWNER_USER_ID";

    private readonly Guid? _owner;

    private RepurposingRagAccess(Guid? owner) => _owner = owner;

    /// <summary>Whether any owner is set. False means every RAG request is refused.</summary>
    public bool Configured => _owner is not null;

    /// <summary>The RAG owner's user id, or null when none is set. The demo's data is a copy of this person's (<c>DemoData</c>).</summary>
    public Guid? Owner => _owner;

    /// <summary>
    /// The person as Content Creator sees them (<see cref="GeekApplication.Models.ContentCreator.GccViewer"/>): this owner is its operator,
    /// who also sees the clients that have no owner (Jeff, 2026-12-05). The one place GeekAPI builds a viewer, so every question it asks
    /// GeekRepository about whose a thing is names the same operator.
    /// </summary>
    public GeekApplication.Models.ContentCreator.GccViewer ViewerOf(Guid userId) => new(userId, _owner);

    public bool Allows(Guid ownerUserId) => _owner is { } owner && ownerUserId != Guid.Empty && ownerUserId == owner;

    public static RepurposingRagAccess From(Func<string, string?> readEnvironment)
    {
        var raw = readEnvironment(OwnerVariable)?.Trim();
        if (string.IsNullOrEmpty(raw)) return new RepurposingRagAccess(null);
        if (!Guid.TryParse(raw, out var owner) || owner == Guid.Empty)
            throw new InvalidOperationException($"{OwnerVariable} is set but is not a user id.");
        return new RepurposingRagAccess(owner);
    }
}
