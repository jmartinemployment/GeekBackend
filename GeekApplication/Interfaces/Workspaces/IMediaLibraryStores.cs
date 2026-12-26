using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// geek_workspaces.media_libraries: where the workspace's Media Library is. Every method answers a Result: a request that cannot be right
/// is refused (invalid_request) before the database is touched, a missing row is not_found, and a database fault is raised, not hidden.
/// </summary>
public interface IMediaLibraryStore
{
    /// <summary>The workspace's library location; not_found when none is set.</summary>
    Task<Result<MediaLibrary>> GetAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Sets the location, replacing any the workspace had. not_found when the workspace does not exist.</summary>
    Task<Result<MediaLibrary>> SetAsync(Guid workspaceId, SetMediaLibraryCommand command, CancellationToken ct = default);

    /// <summary>
    /// Sets the folder inside the library the workspace's logos are in. invalid_request for one <c>MediaLibraryLimits.FolderProblem</c>
    /// refuses; not_found when the workspace has no library location yet.
    /// </summary>
    Task<Result<MediaLibrary>> SetLogosFolderAsync(Guid workspaceId, SetLogosFolderCommand command, CancellationToken ct = default);
}

/// <summary>
/// content_creator.media: one row per file staged on the media server, of any kind, one workspace at a time (the start's pass aside).
/// Every method answers a Result: a request that cannot be right is refused (invalid_request) before the database is touched, a missing
/// row is not_found, a write the row's state does not allow is conflict, and a database fault is raised, not hidden.
/// </summary>
public interface IStagedMediaStore
{
    Task<Result<StagedMedia>> GetAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default);

    /// <summary>
    /// Records a person's file as its upload token is issued; saved at once when it carries its library name. A conflict when the id is
    /// already recorded.
    /// </summary>
    Task<Result<StagedMedia>> RecordUploadAsync(Guid workspaceId, RecordUploadCommand command, CancellationToken ct = default);

    /// <summary>
    /// Records files AI made, which the media server already holds, as stored now; answers them in the command's order. A file already
    /// recorded as this run's AI-made file is kept as it is (a report sent again); one recorded as anything else is a conflict, and
    /// then nothing is written.
    /// </summary>
    Task<Result<IReadOnlyList<StagedMedia>>> RecordMadeAsync(Guid workspaceId, RecordMadeMediaCommand command, CancellationToken ct = default);

    /// <summary>
    /// Records a file GeekAPI drew, AI-made and not yet stored, before GeekAPI uploads it. A conflict when the id is already recorded;
    /// not_found when the workspace, or the run named, does not exist.
    /// </summary>
    Task<Result<StagedMedia>> RecordDrawnAsync(Guid workspaceId, RecordDrawnMediaCommand command, CancellationToken ct = default);

    /// <summary>
    /// Removes the record of a file GeekAPI drew whose draft was never written: only one that is AI-made, not yet stored, and named by
    /// no draft and no post. A conflict for any other file; not_found with no row.
    /// </summary>
    Task<Result<StagedMedia>> DiscardDrawnAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default);

    /// <summary>Sets when the media server had the whole file; a file already stored keeps its first time. not_found with no row.</summary>
    Task<Result<StagedMedia>> MarkStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default);

    /// <summary>
    /// Records the file saved in the library under its name. The same name again changes nothing; another name is a conflict.
    /// </summary>
    Task<Result<StagedMedia>> MarkSavedAsync(Guid workspaceId, Guid mediaId, MarkSavedCommand command, CancellationToken ct = default);

    /// <summary>Renames a file in place without moving or re-uploading it; not_found when no file of this workspace has that id.</summary>
    Task<Result<StagedMedia>> RenameAsync(Guid workspaceId, Guid mediaId, RenameMediaCommand command, CancellationToken ct = default);

    /// <summary>
    /// Records the staged copy deleted. Only a file stored and saved may be; any other is a conflict. A file already recorded deleted
    /// keeps its first time.
    /// </summary>
    Task<Result<StagedMedia>> MarkStagingDeletedAsync(Guid workspaceId, Guid mediaId, CancellationToken ct = default);

    /// <summary>Every file the media server has whole that is not yet in the library, a person's included; oldest first.</summary>
    Task<Result<IReadOnlyList<StagedMedia>>> ListUnsavedAsync(Guid workspaceId, CancellationToken ct = default);

    /// <summary>Every workspace's files stored, saved and still on the media server, for the staging rule's one pass at GeekAPI's start.</summary>
    Task<Result<IReadOnlyList<StagedMedia>>> ListSavedOnStagingAsync(CancellationToken ct = default);
}
