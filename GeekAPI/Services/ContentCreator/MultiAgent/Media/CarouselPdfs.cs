using System.Text;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// A carousel's PDF, drawn once by GeekAPI and from then on a file like any other (Geek-Social-v2/plans/media-library.md, 1b). In the
/// plan's order: it is drawn from the slides and the company profile, its row is written (origin ai, kind pdf, the run's id) not yet
/// stored, and it is uploaded to the media server with an upload token of GeekAPI's own. The caller then writes the draft naming it,
/// and that same write marks the row stored (<c>AgentRunRepository.CompleteWithDraftsAsync</c>, <c>AgentRunDraftRepository.UpdateAsync</c>);
/// only after it does the caller send MediaMade. So the app can save, and the staging rule clear, only a PDF its draft already names.
/// <para>
/// A PDF that cannot be drawn, recorded or uploaded is a failure in words, and what was begun is taken back
/// (<see cref="AbandonAsync"/>). The preview and the publisher read the stored file (<see cref="ReadAsync"/>); nothing draws a carousel's
/// PDF anywhere else.
/// </para>
/// </summary>
public sealed partial class CarouselPdfs(
    IStagedMediaStore staged,
    IWorkspaceStore workspaces,
    IVpsMediaClient media,
    RepurposingMediaSettings settings,
    IOptions<CompanyProfileOptions> company,
    ILogger<CarouselPdfs> logger)
{
    public const string ContentType = "application/pdf";

    /// <summary>The most characters of a carousel's title its file's name keeps, before <c>.pdf</c>.</summary>
    public const int MaxNameTitleCharacters = 120;

    /// <summary>The most bytes a PDF on the media server may be, the limit its upload token is held to.</summary>
    public static long MaxBytes => MediaUploadToken.MaxBytesFor(MediaFileKinds.Pdf);

    /// <summary>
    /// Draws the carousel's PDF, records it not yet stored, and uploads it; answers its id on the media server. <paramref name="runId"/>
    /// is the run it is drawn for, null for a draft whose run no longer exists. A deck the renderer cannot draw is invalid_request with
    /// the renderer's words; a record or an upload that fails answers that failure's code, and the record is taken back.
    /// </summary>
    public async Task<Result<Guid>> StageAsync(Guid workspaceId, Guid? runId, string title, IReadOnlyList<CarouselSlide> slides, CancellationToken ct)
    {
        if (!settings.Configured) return Result<Guid>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);

        byte[] pdf;
        try
        {
            pdf = GccLinkedInDocumentPdfRenderer.Render(CarouselDeckFitter.DeckOf(new CarouselOutput(title, slides)), company.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogNotDrawn(ex, workspaceId, runId);
            return Result<Guid>.Failure($"The carousel's PDF could not be drawn ({ex.GetType().Name}: {ex.Message}).", StoreFailureCodes.InvalidRequest);
        }

        if (pdf.LongLength > MaxBytes)
            return Result<Guid>.Failure(
                $"The carousel's PDF is {pdf.LongLength:N0} bytes; a PDF on the media server is at most {MaxBytes:N0}.", StoreFailureCodes.InvalidRequest);

        var workspace = await workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false);
        if (!workspace.IsSuccess) return Result<Guid>.Failure($"The workspace could not be read: {workspace.Error}", workspace.ErrorCode!);

        var mediaId = Guid.NewGuid();
        var name = FileNameOf(title);
        try
        {
            var recorded = await staged.RecordDrawnAsync(workspaceId, new RecordDrawnMediaCommand(mediaId, runId, MediaFileKinds.Pdf, name, ContentType), ct)
                .ConfigureAwait(false);
            if (!recorded.IsSuccess)
            {
                // GeekRepository's answer was lost, so the row may be there: it is taken back. Any other refusal wrote nothing.
                if (recorded.ErrorCode == StoreFailureCodes.StoreUnavailable) await AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
                return Result<Guid>.Failure($"The carousel's PDF could not be recorded: {recorded.Error}", recorded.ErrorCode!);
            }

            var uploaded = await media.UploadAsync(workspaceId, mediaId, ContentType, pdf, workspace.Value!.StorageQuotaBytes, name, ct).ConfigureAwait(false);
            if (!uploaded.IsSuccess)
            {
                await AbandonAsync(workspaceId, mediaId, CancellationToken.None).ConfigureAwait(false);
                return Result<Guid>.Failure($"The carousel's PDF could not be put on the media server: {uploaded.Error}", uploaded.ErrorCode!);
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
    /// Takes back a PDF <see cref="StageAsync"/> staged whose draft was not written: its record is removed, and only then its file on the
    /// media server, so a PDF that a draft does name (a write whose answer was lost) keeps both. A step of this that fails is logged as an
    /// error naming the file; the failure that led here is the caller's to report.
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

    /// <summary>The PDF a draft or a post names, as the media server holds it: exactly its bytes, or the failure in words.</summary>
    public Task<Result<byte[]>> ReadAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        media.FetchAsync(workspaceId, mediaId, MaxBytes, ct);

    /// <summary>
    /// The file's name, as the app saves it into the library's Documents folder: the carousel's title with no character a file name
    /// cannot hold on macOS or Windows, no leading dot (which would hide it), at most <see cref="MaxNameTitleCharacters"/> characters,
    /// and <c>.pdf</c>. A title with nothing left is named <c>Carousel.pdf</c>. The app adds " (2)" to a name already taken.
    /// </summary>
    internal static string FileNameOf(string? title)
    {
        var kept = new StringBuilder();
        foreach (var c in title ?? "") kept.Append(char.IsControl(c) || "/\\:*?\"<>|".Contains(c) ? ' ' : c);

        var name = string.Join(' ', kept.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim('.', ' ');
        if (name.Length > MaxNameTitleCharacters)
        {
            var cut = char.IsHighSurrogate(name[MaxNameTitleCharacters - 1]) ? MaxNameTitleCharacters - 1 : MaxNameTitleCharacters;
            name = name[..cut].TrimEnd('.', ' ');
        }

        return (name.Length == 0 ? "Carousel" : name) + ".pdf";
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "A carousel's PDF for workspace {WorkspaceId} (run {RunId}) could not be drawn.")]
    private partial void LogNotDrawn(Exception ex, Guid workspaceId, Guid? runId);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A carousel's PDF {MediaId} of workspace {WorkspaceId}, whose draft was not written, kept its record ({Code}): {Error}. It stays on the media server.")]
    private partial void LogNotDiscarded(Guid mediaId, Guid workspaceId, string? code, string? error);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A carousel's PDF {MediaId} of workspace {WorkspaceId}, whose draft was not written, lost its record but not its file on the media server ({Code}): {Error}. Delete it from the Media Server page.")]
    private partial void LogNotDeleted(Guid mediaId, Guid workspaceId, string? code, string? error);
}
