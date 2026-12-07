using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;

namespace GeekApplication.Models.Workspaces;

/// <summary>A run that names a file as its source or among the clips it cut.</summary>
public sealed record MediaRunUse(Guid RunId, string Status);

/// <summary>A draft that holds a file, and whether one of its posts is published or not sent.</summary>
public sealed record MediaDraftUse(Guid DraftId, string Platform, string PostType, string? Title, bool Done);

/// <summary>A post that holds a file.</summary>
public sealed record MediaPostUse(Guid PostId, string Platform, string PostType, string Status, DateTimeOffset ScheduledFor);

/// <summary>
/// One file on the media server, and what keeps it there: <see cref="Runs"/>, <see cref="Drafts"/> and <see cref="Posts"/> are only
/// those that still need it, and <see cref="Logos"/> the colours it is chosen as the workspace's logo in (a chosen logo is needed for
/// as long as it is chosen). <see cref="Used"/> is whether any run, draft, post or logo choice has ever named it, whatever their state.
/// <see cref="LibraryName"/> is its name in the Media Library, or null while it is not saved there. This is the one rule for whether a
/// file is needed: the staging rule's <see cref="MediaReference"/> and the Media Server page's reasons are both read from it.
/// </summary>
public sealed record StagedMediaUse(
    Guid MediaId,
    string? LibraryName,
    bool Used,
    IReadOnlyList<MediaRunUse> Runs,
    IReadOnlyList<MediaDraftUse> Drafts,
    IReadOnlyList<MediaPostUse> Posts,
    IReadOnlyList<string> Logos)
{
    /// <summary>
    /// Whether anything still needs the file: a run that has not finished, a draft with no post published or not sent, a post still
    /// scheduled, being sent or failed, or a logo choice.
    /// </summary>
    public bool Needed => Runs.Count > 0 || Drafts.Count > 0 || Posts.Count > 0 || Logos.Count > 0;

    /// <summary>
    /// The file's state from every run, draft and post that names it. A run needs it until it finishes or fails; a draft until one of its
    /// posts is published or not sent; a post while it is scheduled, being sent or failed (it may be scheduled again). A published post does not.
    /// </summary>
    public static StagedMediaUse From(
        Guid mediaId,
        string? libraryName,
        IReadOnlyCollection<MediaRunUse> runs,
        IReadOnlyCollection<MediaDraftUse> drafts,
        IReadOnlyCollection<MediaPostUse> posts,
        IReadOnlyCollection<string>? logos = null) =>
        new(
            mediaId,
            libraryName,
            Used: runs.Count > 0 || drafts.Count > 0 || posts.Count > 0 || logos is { Count: > 0 },
            runs.Where(run => AgentRunStatuses.Unfinished.Contains(run.Status)).ToList(),
            drafts.Where(draft => !draft.Done).ToList(),
            posts.Where(post => PostStatuses.HoldingMedia.Contains(post.Status)).ToList(),
            logos?.ToList() ?? []);

    /// <summary>What the staging rule asks: needed now, and used at all.</summary>
    public MediaReference ToReference() => new(MediaId, Needed, Used);
}
