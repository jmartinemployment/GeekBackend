namespace GeekAPI.Services.Social.Realtime;

/// <summary>
/// Tells the GeekSocial screen that something changed, over SignalR (/hubs/social-realtime). A message
/// carries ids and states only, never comment or draft text: the screen reads the text through
/// api/social/*. A message goes only to the connections of the tenant it is about. A message that cannot be sent is logged by the implementation and does not undo or
/// fail the change it reports, which is already stored; the screen sees it at its next read.
/// </summary>
public interface ISocialRealtime
{
    Task DraftChangedAsync(Guid tenantId, Guid draftId, Guid accountId, string status, CancellationToken ct = default);
    Task CommentChangedAsync(Guid tenantId, Guid eventId, Guid accountId, string outcome, CancellationToken ct = default);
    Task AccountChangedAsync(Guid tenantId, Guid accountId, string status, CancellationToken ct = default);

    /// <summary>A held post moved: it was held, cancelled, claimed, or finished. Carries the post id and its state, never its text.</summary>
    Task HeldPostChangedAsync(Guid tenantId, Guid heldPostId, string status, CancellationToken ct = default);

    /// <summary>Something was written from one page of a project, or could not be. Carries ids, never its text.</summary>
    Task ContentChangedAsync(Guid tenantId, Guid projectId, Guid pageId, CancellationToken ct = default);
}
