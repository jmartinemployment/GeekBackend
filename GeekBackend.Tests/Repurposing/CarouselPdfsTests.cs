using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.Logging;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// A carousel's PDF as GeekAPI stages it (Geek-Social-v2/plans/media-library.md, 1b): drawn, recorded not yet stored, uploaded; named
/// for the library's Documents folder from its title; and taken back when its draft was not written, record first, so a PDF a draft
/// does name is never deleted from under it.
/// </summary>
public sealed class CarouselPdfsTests
{
    private static readonly Guid Workspace = Guid.Parse("cccccccc-0000-0000-0000-0000000000c1");
    private static readonly Guid Run = Guid.Parse("cccccccc-0000-0000-0000-0000000000c2");

    private static readonly IReadOnlyList<CarouselSlide> Slides =
        [new CarouselSlide("Close in three days", "Reconcile every day."), new CarouselSlide("Why it works", "Less rework at month end.")];

    [Theory]
    [InlineData("Shorter close", "Shorter close.pdf")]
    [InlineData("Q3: what/why?", "Q3 what why.pdf")]
    [InlineData("  ...hidden title. ", "hidden title.pdf")]
    [InlineData("Line one\nline two", "Line one line two.pdf")]
    [InlineData("", "Carousel.pdf")]
    [InlineData(null, "Carousel.pdf")]
    [InlineData("<|>", "Carousel.pdf")]
    public void A_pdfs_name_is_its_title_as_a_file_name_any_computer_takes(string? title, string name) =>
        Assert.Equal(name, CarouselPdfs.FileNameOf(title));

    [Fact]
    public void A_long_title_is_cut_to_its_width_and_never_through_a_character()
    {
        var name = CarouselPdfs.FileNameOf(new string('a', CarouselPdfs.MaxNameTitleCharacters - 1) + "\U0001F600 and more");

        Assert.Equal(new string('a', CarouselPdfs.MaxNameTitleCharacters - 1) + ".pdf", name);
    }

    [Fact]
    public async Task A_staged_pdf_is_recorded_unstored_for_its_run_and_held_by_the_media_server()
    {
        var staged = new StagedFiles();
        var server = new StagingServer();

        var made = await CarouselPdfKit.Pdfs(staged, server).StageAsync(Workspace, Run, "Shorter close", Slides, CancellationToken.None);

        Assert.True(made.IsSuccess, made.Error);
        var row = staged.Row(made.Value)!;
        Assert.Equal((MediaFileKinds.Pdf, MediaOrigins.Ai, (Guid?)Run, "Shorter close.pdf", "application/pdf", (DateTimeOffset?)null),
            (row.Kind, row.Origin, row.RunId, row.Name, row.ContentType, row.StoredAt));
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(server.Bytes(made.Value)!, 0, 4));
    }

    [Fact]
    public async Task A_workspace_that_cannot_be_read_stages_nothing()
    {
        var staged = new StagedFiles();
        var server = new StagingServer();
        var workspaces = new QuotaWorkspaces { Refusal = GeekApplication.Models.Workspaces.StoreFailureCodes.StoreUnavailable };

        var made = await CarouselPdfKit.Pdfs(staged, server, workspaces: workspaces).StageAsync(Workspace, Run, "Shorter close", Slides, CancellationToken.None);

        Assert.Equal(StoreFailureCodes.StoreUnavailable, made.ErrorCode);
        Assert.Empty(staged.Calls);
        Assert.Empty(server.Uploads);
    }

    [Fact]
    public async Task A_record_whose_answer_was_lost_is_taken_back_and_nothing_is_uploaded()
    {
        var staged = new StagedFiles { WriteRefusal = StoreFailureCodes.StoreUnavailable };
        var server = new StagingServer();

        var made = await CarouselPdfKit.Pdfs(staged, server).StageAsync(Workspace, Run, "Shorter close", Slides, CancellationToken.None);

        Assert.Equal(StoreFailureCodes.StoreUnavailable, made.ErrorCode);
        Assert.StartsWith("The carousel's PDF could not be recorded:", made.Error, StringComparison.Ordinal);
        Assert.Equal(["record-drawn", "discard-drawn"], staged.Calls);
        Assert.Empty(server.Uploads);
    }

    [Fact]
    public async Task Taking_back_a_pdf_its_draft_does_name_keeps_its_record_and_its_file_and_says_so()
    {
        var staged = new StagedFiles();
        var server = new StagingServer();
        var logged = new LoggedLines<CarouselPdfs>();
        var named = staged.Put(StagedFiles.File(Workspace, kind: MediaFileKinds.Pdf, origin: MediaOrigins.Ai, runId: Run, name: "Shorter close.pdf",
            contentType: "application/pdf"));
        server.Hold(named.Id, [1, 2, 3]);

        await CarouselPdfKit.Pdfs(staged, server, logged).AbandonAsync(Workspace, named.Id, CancellationToken.None);

        Assert.Equal(named, staged.Row(named.Id));
        Assert.Empty(server.Deleted);
        Assert.NotNull(server.Bytes(named.Id));
        var line = Assert.Single(logged.Lines);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains(named.Id.ToString(), line.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_taken_back_pdf_the_media_server_will_not_delete_is_said_with_where_to_delete_it()
    {
        var staged = new StagedFiles();
        var server = new StagingServer { DeleteFailure = StoreFailureCodes.MediaUnavailable };
        var logged = new LoggedLines<CarouselPdfs>();
        var made = await CarouselPdfKit.Pdfs(staged, new StagingServer()).StageAsync(Workspace, Run, "Shorter close", Slides, CancellationToken.None);

        await CarouselPdfKit.Pdfs(staged, server, logged).AbandonAsync(Workspace, made.Value, CancellationToken.None);

        Assert.Null(staged.Row(made.Value));
        Assert.Equal([(Workspace, made.Value)], server.Deleted);
        var line = Assert.Single(logged.Lines);
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains("Delete it from the Media Server page.", line.Text, StringComparison.Ordinal);
    }
}
