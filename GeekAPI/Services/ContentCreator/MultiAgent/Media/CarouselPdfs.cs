using System.Text;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// A carousel's PDF, drawn once by GeekAPI and from then on a file like any other (Geek-Social-v2/plans/media-library.md, 1b): drawn
/// from the slides and the company profile, then staged as every drawn file is (<see cref="DrawnMedia"/>): recorded not yet stored,
/// uploaded, and marked stored by the write that has its draft name it.
/// <para>
/// A PDF that cannot be drawn, recorded or uploaded is a failure in words, and what was begun is taken back
/// (<see cref="AbandonAsync"/>). The preview and the publisher read the stored file (<see cref="ReadAsync"/>); nothing draws a carousel's
/// PDF anywhere else.
/// </para>
/// </summary>
public sealed partial class CarouselPdfs(DrawnMedia drawn, IOptions<CompanyProfileOptions> company, ILogger<CarouselPdfs> logger)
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

        return await drawn.StageAsync(workspaceId, runId, MediaFileKinds.Pdf, ContentType, FileNameOf(title), pdf, "The carousel's PDF", ct).ConfigureAwait(false);
    }

    /// <summary>Takes back a PDF <see cref="StageAsync"/> staged whose draft was not written (<see cref="DrawnMedia.AbandonAsync"/>).</summary>
    public Task AbandonAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => drawn.AbandonAsync(workspaceId, mediaId, ct);

    /// <summary>The PDF a draft or a post names, as the media server holds it: exactly its bytes, or the failure in words.</summary>
    public Task<Result<byte[]>> ReadAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) =>
        drawn.ReadAsync(workspaceId, mediaId, MediaFileKinds.Pdf, ct);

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
}
