using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>What the staging rule did with one file.</summary>
public enum MediaStagingOutcome
{
    /// <summary>The staged copy was deleted from the media server and recorded so.</summary>
    Deleted,

    /// <summary>The file stays staged: not yet stored, not yet in the library, already deleted, never used, or still needed.</summary>
    Kept,

    /// <summary>The file has no record, so GeekAPI cannot know it is safe in the library; it stays staged.</summary>
    NotRecorded,

    /// <summary>Something the rule needed failed; it was logged as an error and the file is tried again at its next event.</summary>
    Failed,
}

/// <summary>
/// The staging rule (Geek-Social-v2/plans/media-library.md, 1a), one method for every kind of staged file: a file that is stored, saved
/// in the Media Library, not yet deleted from staging, that has been used, and that nothing needs now
/// (<see cref="IMediaReferenceStore.IsMediaReferencedAsync"/>) is deleted from the media server, and its record says so. Used means a
/// run named it as its source or among its clips, or a draft or a post named it, whatever their state; a clip AI made is used by
/// being made. A file staged and never used stays until the person deletes it, which they may once it is in the library: staging is
/// cleared once its content has been posted, not merely saved. It is run at each event that can make that true: the app saying a file
/// is saved; a post published, unscheduled or deleted; a draft deleted; a run finished or failed; and once at GeekAPI's start
/// (<see cref="MediaStagingStartPass"/>). Never on a day count, and never on a timer.
/// <para>
/// It never fails or undoes the event that ran it: every failure, a cancellation included, is logged as an error and answered
/// <see cref="MediaStagingOutcome.Failed"/>, and the file is tried again at its next event.
/// </para>
/// </summary>
public interface IMediaStaging
{
    Task<MediaStagingOutcome> ClearIfDoneAsync(Guid workspaceId, Guid mediaId, CancellationToken ct);
}

/// <summary>The staging rule for the files an event touched.</summary>
public static class MediaStagingEvents
{
    /// <summary>The rule for each file named, once each; a missing file (a post with none) is skipped.</summary>
    public static async Task ClearIfDoneAsync(this IMediaStaging staging, Guid workspaceId, IEnumerable<Guid?> mediaIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(staging);
        foreach (var mediaId in mediaIds.OfType<Guid>().Where(id => id != Guid.Empty).Distinct().ToList())
            await staging.ClearIfDoneAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
    }

    /// <summary>The rule for a run that finished or failed: its source, and every clip cut from it.</summary>
    public static Task ClearRunAsync(this IMediaStaging staging, AgentRun run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        return staging.ClearIfDoneAsync(run.WorkspaceId, run.DerivedMediaIds.Select(id => (Guid?)id).Prepend(run.SourceMediaId), ct);
    }
}

/// <summary>The staging rule over the media record, the reference check and the media server's <c>DELETE</c>. Logs carry ids and codes.</summary>
public sealed class MediaStagingRule(
    IStagedMediaStore staged,
    IMediaReferenceStore references,
    IVpsMediaClient server,
    ILogger<MediaStagingRule> logger) : IMediaStaging
{
    public async Task<MediaStagingOutcome> ClearIfDoneAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
    {
        try
        {
            return await ClearAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "The staging rule for file {MediaId} of workspace {WorkspaceId} stopped ({Fault}). Its staged copy is kept and is tried again at its next event.",
                mediaId, workspaceId, ex.GetType().Name);
            return MediaStagingOutcome.Failed;
        }
    }

    private async Task<MediaStagingOutcome> ClearAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
    {
        var read = await staged.GetAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        if (!read.IsSuccess)
        {
            if (read.ErrorCode == StoreFailureCodes.NotFound)
            {
                logger.LogWarning(
                    "File {MediaId} of workspace {WorkspaceId} has no Media Library record, so GeekAPI cannot know it is in the library; it stays on the media server.",
                    mediaId, workspaceId);
                return MediaStagingOutcome.NotRecorded;
            }

            return Failed(workspaceId, mediaId, "its record could not be read", read.ErrorCode, read.Error);
        }

        var file = read.Value!;
        if (file.StagingDeletedAt is not null || file.StoredAt is null || file.SavedToLibraryAt is null) return MediaStagingOutcome.Kept;

        var reference = await references.IsMediaReferencedAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        if (!reference.IsSuccess) return Failed(workspaceId, mediaId, "whether it is still needed could not be read", reference.ErrorCode, reference.Error);
        if (reference.Value!.Referenced) return MediaStagingOutcome.Kept;
        // A file never used stays until the person deletes it; a clip was made to be used, so it counts as used from the start.
        if (!reference.Value.Used && file.Origin != MediaOrigins.Ai) return MediaStagingOutcome.Kept;

        var deleted = await server.DeleteAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess)
        {
            if (deleted.ErrorCode != StoreFailureCodes.NotFound)
                return Failed(workspaceId, mediaId, "the media server did not delete it", deleted.ErrorCode, deleted.Error);

            // An earlier delete reached the media server but its record was not written; the file is gone, so the record says so now.
            logger.LogWarning(
                "File {MediaId} of workspace {WorkspaceId} was no longer on the media server; it is recorded as deleted from staging.", mediaId, workspaceId);
        }

        var marked = await staged.MarkStagingDeletedAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        if (!marked.IsSuccess)
            return Failed(workspaceId, mediaId, "it was deleted from the media server but that could not be recorded", marked.ErrorCode, marked.Error);

        logger.LogInformation("File {MediaId} of workspace {WorkspaceId} is in the Media Library and nothing needs it; it was deleted from staging.", mediaId, workspaceId);
        return MediaStagingOutcome.Deleted;
    }

    private MediaStagingOutcome Failed(Guid workspaceId, Guid mediaId, string what, string? code, string? error)
    {
        logger.LogError(
            "The staging rule for file {MediaId} of workspace {WorkspaceId} stopped: {What} ({Code}): {Error} Its staged copy is kept and is tried again at its next event.",
            mediaId, workspaceId, what, code, error);
        return MediaStagingOutcome.Failed;
    }
}
