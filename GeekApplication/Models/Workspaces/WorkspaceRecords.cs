namespace GeekApplication.Models.Workspaces;

/// <summary>
/// One workspace per GeekOAuth user: <see cref="OwnerUserId"/> is the token's sub. GeekAPI finds the workspace from the signed-in user
/// and sends its id with every workspace-scoped call; GeekOAuth tokens carry no workspace claim. Content Creator's runs and Publishing's
/// posts both belong to a workspace. <see cref="Demo"/> is the demo account's workspace (<c>demo@geekatyourspot.com</c>): its posts are
/// never sent, it holds demo connections only, and it may start project runs. GeekAPI records it from the sign-in, because the sender
/// and the run worker, which have no sign-in, read it from here. <see cref="DemoFilledAt"/> is when the demo's own copy of the RAG
/// owner's data was finished (Geek-Social-v2 plans/screens.md, "The demo's data"); null until then, and always null on any other
/// workspace. <see cref="OperatorSince"/> is set while the owner holds GeekOAuth's operator role (who sees Jeff's Content Creator
/// projects), recorded by GeekAPI from the token on every read of the workspace for the run worker and the demo copy, which have
/// no token; null otherwise.
/// </summary>
public sealed record Workspace(
    Guid Id, Guid OwnerUserId, string Name, long StorageQuotaBytes, DateTimeOffset CreatedAt, bool Demo, DateTimeOffset? DemoFilledAt = null,
    DateTimeOffset? OperatorSince = null, DateTimeOffset? AiConsentAcceptedAt = null);

/// <summary>Sets or clears a workspace's operator mark (<see cref="Workspace.OperatorSince"/>).</summary>
public sealed record SetOperatorCommand(bool Operator);

/// <summary>
/// An explicit sign-up. A workspace is never made by reading; a second one for the same owner is a conflict. <see cref="Demo"/> is
/// whether the sign-in making it is the demo account's.
/// </summary>
public sealed record CreateWorkspaceCommand(Guid OwnerUserId, string Name, bool Demo);

/// <summary>
/// Whether a media file is still needed (<see cref="Referenced"/>): by a run that has not finished, by a draft none of whose posts has
/// been published or gone unsent (a demo post), or by a post that is scheduled, being sent or failed. And whether it has ever been used (<see cref="Used"/>): named by a run as
/// its source or among its clips, or by a draft or a post, whatever their state. A file staged and never used is not cleared from
/// staging.
/// </summary>
public sealed record MediaReference(Guid MediaId, bool Referenced, bool Used);

/// <summary>
/// The machine-readable reasons a workspace's store call is refused, for Content Creator's runs and Publishing's posts alike.
/// GeekRepository maps them to HTTP, and GeekAPI reads the code, never the wording.
/// </summary>
public static class StoreFailureCodes
{
    public const string InvalidRequest = "invalid_request";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";

    /// <summary>
    /// The caller's lock is no longer the run's: its lease lapsed and another worker claimed it, or it was released. Nothing was
    /// written; the caller stops the step.
    /// </summary>
    public const string LockLost = "lock_lost";

    /// <summary>
    /// GeekAPI's own, never GeekRepository's: GeekRepository could not be reached, answered late, or answered something GeekAPI
    /// could not read. Nothing is known to have been written, and the caller reports it rather than reading it as "nothing there".
    /// </summary>
    public const string StoreUnavailable = "store_unavailable";

    /// <summary>GeekAPI's own: the signed-in person may not do this (no workspace yet, or RAG for a workspace that is not Jeff's).</summary>
    public const string Forbidden = "forbidden";

    /// <summary>GeekAPI's own: a setting a run needs is missing (the agents' provider, the media server), so nothing was started.</summary>
    public const string NotConfigured = "not_configured";

    /// <summary>
    /// GeekAPI's own: the media server could not be reached, answered late, or answered something GeekAPI could not read. Nothing is
    /// known to have changed on it, and the caller reports it rather than reading it as "no files".
    /// </summary>
    public const string MediaUnavailable = "media_unavailable";
}

/// <summary>Limits the store enforces on every call that carries them.</summary>
public static class StoreLimits
{
    public const int DefaultListLimit = 50;
    public const int MaxListLimit = 200;

    /// <summary>
    /// The shortest and longest hold a worker or a sender may ask for. A hold is taken once and never renewed, so it covers the whole of
    /// the work: a run's phase is held for its limit, and a post's send for <c>PostSendWork.Hold</c>, the push of the largest Short
    /// included.
    /// </summary>
    public const int MinLeaseSeconds = 15;
    public const int MaxLeaseSeconds = 3600;

    /// <summary>The default quota: 50 GiB of media per workspace.</summary>
    public const long DefaultStorageQuotaBytes = 53_687_091_200;
}
