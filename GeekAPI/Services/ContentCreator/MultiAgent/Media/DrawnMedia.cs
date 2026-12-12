using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// A file GeekAPI draws (a carousel's PDF, a graphic at one size), staged on the media server like any other file
/// (Geek-Social-v2/plans/media-library.md, 1b). In the plan's order: its row is written (origin ai, its kind, the run's id) not yet
/// stored, and it is uploaded with an upload token of GeekAPI's own. The caller then writes the draft naming it, and that same write
/// marks the row stored (<c>AgentRunRepository.CompleteWithDraftsAsync</c>, <c>AgentRunDraftRepository.UpdateAsync</c>); only after it
/// does the caller send MediaMade. So the app can save, and the staging rule clear, only a file its draft already names.
/// <para>
/// A file that cannot be recorded or uploaded is a failure in words, and what was begun is taken back (<see cref="AbandonAsync"/>).
/// </para>
/// </summary>
public sealed partial class DrawnMedia(
    IStagedMediaStore staged,
    IWorkspaceStore workspaces,
    IVpsMediaClient media,
    RepurposingMediaSettings settings,
    ILogger<DrawnMedia> logger)
{
    /// <summary>Whether media server staging settings are configured for this service instance.</summary>
    public bool IsConfigured => settings.Configured;

    /// <summary>
    /// Records a file just drawn not yet stored, and uploads it; answers its id on the media server. <paramref name="what"/> names it in
    /// every failure ("The carousel's PDF"). <paramref name="runId"/> is the run it is drawn for, null for a draft whose run no longer
    /// exists. A file over its kind's limit is invalid_request; a record or an upload that fails answers that failure's code, and the
    /// record is taken back.
    /// </summary>
    public async Task<Result<Guid>> StageAsync(
        Guid workspaceId, Guid? runId, string kind, string contentType, string name, byte[] bytes, string what, CancellationToken ct)
    {
        if (!settings.Configured) return Result<Guid>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        var max = MediaUploadToken.MaxBytesFor(kind);
        if (bytes.LongLength > max)
            return Result<Guid>.Failure(
                $"{what} is {bytes.LongLength:N0} bytes; {(kind == MediaFileKinds.Image ? "an image" : "a " + kind.ToUpperInvariant())} on the media server is at most {max:N0}.",
                StoreFailureCodes.InvalidRequest);

        var workspace = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        if (!workspace.IsSuccess) return Result<Guid>.Failure($"The workspace could not be read: {workspace.Error}", workspace.ErrorCode!);

        var mediaId = Guid.NewGuid();
        try
        {
            var recorded = await staged.RecordDrawnAsync(workspaceId, new RecordDrawnMediaCommand(mediaId, runId, kind, name, contentType), ct)
                .ConfigureAwait(false);
            if (!recorded.IsSuccess)
            {
                // GeekRepository's answer was lost, so the row may be there: it is taken back. Any other refusal wrote nothing.
                if (recorded.ErrorCode == StoreFailureCodes.StoreUnavailable) await AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
                return Result<Guid>.Failure($"{what} could not be recorded: {recorded.Error}", recorded.ErrorCode!);
            }

            var uploaded = await media.UploadAsync(workspaceId, mediaId, contentType, bytes, workspace.Value!.StorageQuotaBytes, name, ct).ConfigureAwait(false);
            if (!uploaded.IsSuccess)
            {
                await AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
                return Result<Guid>.Failure($"{what} could not be put on the media server: {uploaded.Error}", uploaded.ErrorCode!);
            }
        }
        catch (OperationCanceledException)
        {
            // A stop part way: what was begun is taken back before the stop goes on.
            await AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return Result<Guid>.Success(mediaId);
    }

    /// <summary>
    /// Takes back a file <see cref="StageAsync"/> staged whose draft was not written: its record is removed, and only then its file on the
    /// media server, so a file that a draft does name (a write whose answer was lost) keeps both. A step of this that fails is logged as
    /// an error naming the file; the failure that led here is the caller's to report.
    /// </summary>
    public async Task AbandonAsync(Guid workspaceId, Guid mediaId, CancellationToken ct)
    {
        var discarded = await staged.DiscardDrawnAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        // No record: it was never written, so nothing was uploaded either (the upload follows the record).
        if (discarded.ErrorCode == StoreFailureCodes.NotFound) return;
        if (!discarded.IsSuccess)
        {
            LogNotDiscarded(mediaId, workspaceId, discarded.ErrorCode, discarded.Error);
            return;
        }

        var deleted = await media.DeleteAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
        if (!deleted.IsSuccess && deleted.ErrorCode != StoreFailureCodes.NotFound)
            LogNotDeleted(mediaId, workspaceId, deleted.ErrorCode, deleted.Error);
    }

    /// <summary>A drawn file a draft or a post names, as the media server holds it: exactly its bytes, or the failure in words.</summary>
    public Task<Result<byte[]>> ReadAsync(Guid workspaceId, Guid mediaId, string kind, CancellationToken ct) =>
        media.FetchAsync(workspaceId, mediaId, MediaUploadToken.MaxBytesFor(kind), ct);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A drawn file {MediaId} of workspace {WorkspaceId}, whose draft was not written, kept its record ({Code}): {Error}. It stays on the media server.")]
    private partial void LogNotDiscarded(Guid mediaId, Guid workspaceId, string? code, string? error);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A drawn file {MediaId} of workspace {WorkspaceId}, whose draft was not written, lost its record but not its file on the media server ({Code}): {Error}. Delete it from the Media Server page.")]
    private partial void LogNotDeleted(Guid mediaId, Guid workspaceId, string? code, string? error);
}
