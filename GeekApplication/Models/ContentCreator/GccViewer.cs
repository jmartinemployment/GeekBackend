namespace GeekApplication.Models.ContentCreator;

/// <summary>
/// A person looking at Content Creator, and who its operator is.
/// </summary>
/// <remarks>
/// <para>
/// What a person sees (Jeff, 2026-12-05): the clients they own, and only the projects under those clients. The clients made
/// before clients had owners have none, and they are the operator's: only the operator sees them. A project, a create, a page
/// and a version are seen exactly when their client is. The query that applies this is GeekRepository's <c>GccTenancy</c>,
/// and every reader of "whose is this" goes through it: Content Creator's routes and Geek-Social-v2's own-project reads alike.
/// </para>
/// <para>
/// The operator is <c>REPURPOSING_RAG_OWNER_USER_ID</c>, read by GeekAPI and sent with every question, because GeekRepository
/// does not hold that setting. Unset, it is nobody: an ownerless client is then seen by no one, never by everyone.
/// </para>
/// </remarks>
/// <param name="UserId">The token's subject.</param>
/// <param name="Operator">The operator's user id; null when the setting is not set.</param>
public sealed record GccViewer(Guid UserId, Guid? Operator)
{
    /// <summary>Whether this person is the operator, and so also sees the clients that have no owner.</summary>
    public bool SeesOwnerless => UserId != Guid.Empty && Operator == UserId;
}

/// <summary>The things in Content Creator a person may or may not see, each by its own id.</summary>
public enum GccHeld
{
    Client,
    Project,
    Create,
    Artifact,
    Version,
}
