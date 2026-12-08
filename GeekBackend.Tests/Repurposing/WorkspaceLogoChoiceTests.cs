using System.Text;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Choosing a stored file as a workspace's logo, by the one rule Media Library settings and the operator's internal route share
/// (<see cref="WorkspaceLogoChoice"/>): nothing is kept unless the request is a logo's, the media server holds the file, and the file is
/// what it is said to be.
/// </summary>
public sealed class WorkspaceLogoChoiceTests
{
    private static readonly Guid Workspace = Guid.NewGuid();

    private const string CleanSvg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 10 10\"><path d=\"M0 0h10v10H0z\" fill=\"#fff\"/></svg>";

    private sealed class Logos : IWorkspaceLogoStore
    {
        public List<(Guid Workspace, string Colour, ChooseWorkspaceLogoCommand Command)> Chosen { get; } = [];

        public Task<Result<IReadOnlyList<WorkspaceLogo>>> ListLogosAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceLogo>>.Success([]));

        public Task<Result<WorkspaceLogo>> ChooseLogoAsync(Guid workspaceId, string colour, ChooseWorkspaceLogoCommand command, CancellationToken ct = default)
        {
            Chosen.Add((workspaceId, colour, command));
            return Task.FromResult(Result<WorkspaceLogo>.Success(
                new WorkspaceLogo(workspaceId, colour, command.MediaId, command.FileName, command.ContentType, DateTimeOffset.UtcNow)));
        }
    }

    private static (Logos Logos, StagingServer Server, DrawnMedia Files) Rig()
    {
        var server = new StagingServer();
        return (new Logos(), server, CarouselPdfKit.Drawn(new StagedFiles(), server));
    }

    [Fact]
    public async Task A_clean_svg_on_the_media_server_is_chosen_as_the_white_logo()
    {
        var (logos, server, files) = Rig();
        var media = Guid.NewGuid();
        server.Keep(media, Encoding.UTF8.GetBytes(CleanSvg));

        var chosen = await WorkspaceLogoChoice.ChooseAsync(Workspace, WorkspaceLogoColours.White,
            new ChooseWorkspaceLogoCommand(media, "GeekAtYourSpotWhite.svg", WorkspaceLogoLimits.Svg), logos, files, CancellationToken.None);

        Assert.True(chosen.IsSuccess, chosen.Error);
        var (workspace, colour, command) = Assert.Single(logos.Chosen);
        Assert.Equal((Workspace, WorkspaceLogoColours.White, media), (workspace, colour, command.MediaId));
    }

    [Fact]
    public async Task Nothing_is_kept_for_a_colour_that_is_not_one_or_a_file_the_server_does_not_hold()
    {
        var (logos, server, files) = Rig();
        var media = Guid.NewGuid();

        var noColour = await WorkspaceLogoChoice.ChooseAsync(Workspace, "orange",
            new ChooseWorkspaceLogoCommand(media, "logo.svg", WorkspaceLogoLimits.Svg), logos, files, CancellationToken.None);
        var noFile = await WorkspaceLogoChoice.ChooseAsync(Workspace, WorkspaceLogoColours.White,
            new ChooseWorkspaceLogoCommand(media, "logo.svg", WorkspaceLogoLimits.Svg), logos, files, CancellationToken.None);

        Assert.Equal(StoreFailureCodes.InvalidRequest, noColour.ErrorCode);
        Assert.False(noFile.IsSuccess);
        Assert.Empty(logos.Chosen);
    }

    [Fact]
    public async Task An_svg_that_runs_script_or_reaches_outside_itself_is_refused()
    {
        var (logos, server, files) = Rig();
        var script = Guid.NewGuid();
        var outside = Guid.NewGuid();
        server.Keep(script, Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>"));
        server.Keep(outside, Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"><image href=\"https://evil.example/x.png\"/></svg>"));

        foreach (var media in new[] { script, outside })
        {
            var refused = await WorkspaceLogoChoice.ChooseAsync(Workspace, WorkspaceLogoColours.White,
                new ChooseWorkspaceLogoCommand(media, "logo.svg", WorkspaceLogoLimits.Svg), logos, files, CancellationToken.None);
            Assert.Equal(StoreFailureCodes.InvalidRequest, refused.ErrorCode);
        }

        Assert.Empty(logos.Chosen);
    }
}
