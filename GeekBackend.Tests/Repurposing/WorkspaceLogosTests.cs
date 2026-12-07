using System.Security.Claims;
using System.Text;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The workspace's logos (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase D): a file the person keeps in their Media
/// Library's Logos folder, sent to the media server and chosen as the white or black logo. Only which stored file it is is kept; the
/// file must be what it is said to be, and an SVG must be a plain drawing, since it is drawn on GeekAPI's server.
/// </summary>
public sealed class WorkspaceLogosTests
{
    private static readonly Guid Owner = Guid.Parse("cccccccc-0000-0000-0000-0000000000a1");
    private static readonly Guid Workspace = Guid.Parse("cccccccc-0000-0000-0000-0000000000a2");

    private static byte[] Svg(string body) => Encoding.UTF8.GetBytes($"""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 10 10">{body}</svg>""");

    // ----- What a logo file must be -----

    [Fact]
    public void A_plain_svg_is_a_logo_with_its_own_gradients_and_data_pictures()
    {
        Assert.Null(WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Svg, Svg("""<rect width="10" height="10" fill="#fff"/>""")));
        Assert.Null(WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Svg, Svg("""<defs><linearGradient id="g"/></defs><rect fill="url(#g)"/>""")));
        Assert.Null(WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Svg, Svg("""<image href="data:image/png;base64,iVBORw0KGgo="/>""")));
    }

    [Theory]
    [InlineData("""<script>alert(1)</script>""", "a script or an embedded page")]
    [InlineData("""<foreignObject><div/></foreignObject>""", "a script or an embedded page")]
    [InlineData("""<image href="https://elsewhere.test/a.png"/>""", "reaches for a file outside itself")]
    [InlineData("""<use xlink:href="other.svg#mark"/>""", "reaches for a file outside itself")]
    [InlineData("""<rect fill="url(https://elsewhere.test/p.svg#x)"/>""", "reaches for a file outside itself")]
    public void An_svg_that_runs_script_embeds_a_page_or_reaches_outside_itself_is_refused(string body, string says) =>
        Assert.Contains(says, WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Svg, Svg(body)), StringComparison.Ordinal);

    [Fact]
    public void An_svg_declaring_entities_or_not_utf8_is_refused()
    {
        var entities = Encoding.UTF8.GetBytes("""<!DOCTYPE svg [<!ENTITY x "y">]><svg xmlns="http://www.w3.org/2000/svg"/>""");
        Assert.Contains("declares entities", WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Svg, entities), StringComparison.Ordinal);
        Assert.Equal("That SVG is not UTF-8 text.", WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Svg, [0x3C, 0x73, 0xFF, 0xFE]));
    }

    [Fact]
    public void A_picture_logo_is_the_kind_it_is_said_to_be_and_not_empty_or_too_big()
    {
        Assert.Null(WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Png, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0]));
        Assert.Null(WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Jpeg, [0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Null(WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.WebP, GeekBackend.Tests.Social.SocialGraphicRendererTests.WebpPicture));
        Assert.Equal("That file is not a PNG.", WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Png, [0xFF, 0xD8, 0xFF, 0xE0]));
        Assert.Equal("The logo's file is empty.", WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Png, []));
        Assert.Contains("more than 5 MB", WorkspaceLogoLimits.FileProblem(WorkspaceLogoLimits.Jpeg, new byte[WorkspaceLogoLimits.MaxBytes + 1]), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("blue", "image/svg+xml", "A logo is white or black.")]
    [InlineData("white", "image/gif", "A logo is an SVG, PNG, JPEG, WebP or AVIF file.")]
    public void A_choice_names_white_or_black_and_a_kind_a_logo_can_be(string colour, string contentType, string says) =>
        Assert.Equal(says, WorkspaceLogoLimits.Problem(colour, new ChooseWorkspaceLogoCommand(Guid.NewGuid(), "logo", contentType)));

    // ----- The routes -----

    private sealed class OneWorkspace : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(Workspace, ownerUserId, "Geek", 1, DateTimeOffset.UnixEpoch, false)));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class NoDemo : IDemoData
    {
        public Task<Result<Workspace>> FillAsync(Workspace workspace, CancellationToken ct) => throw new NotSupportedException();
    }

    private static WorkspaceController Routes() =>
        new(new OneWorkspace(), new NoOperatorWorkspaces(), new Libraries(), new NoDemo())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
            },
        };

    [Fact]
    public async Task A_stored_svg_is_chosen_as_the_white_logo_listed_and_shown_from_its_file()
    {
        var server = new StagingServer();
        var file = Guid.NewGuid();
        server.Keep(file, Svg("""<rect fill="#fff"/>"""));
        var logos = new ChosenLogos();
        var drawn = CarouselPdfKit.Drawn(new StagedFiles(), server);

        var chosen = await Routes().ChooseLogo("white", new ChooseWorkspaceLogoCommand(file, "white.svg", WorkspaceLogoLimits.Svg), logos, drawn, default);
        Assert.IsType<OkObjectResult>(chosen);

        var listed = Assert.IsType<OkObjectResult>(await Routes().Logos(logos, default));
        var logo = Assert.Single((IReadOnlyList<WorkspaceLogo>)listed.Value!);
        Assert.Equal((WorkspaceLogoColours.White, file, "white.svg"), (logo.Colour, logo.MediaId, logo.FileName));

        var shown = Assert.IsType<FileContentResult>(await Routes().LogoFile("white", logos, drawn, default));
        Assert.Equal(WorkspaceLogoLimits.Svg, shown.ContentType);
    }

    [Fact]
    public async Task A_file_that_is_not_what_it_is_said_to_be_or_is_not_on_the_media_server_is_not_chosen()
    {
        var server = new StagingServer();
        var script = Guid.NewGuid();
        server.Keep(script, Svg("<script>alert(1)</script>"));
        var logos = new ChosenLogos();
        var drawn = CarouselPdfKit.Drawn(new StagedFiles(), server);

        var refused = Assert.IsType<ObjectResult>(await Routes().ChooseLogo("white", new ChooseWorkspaceLogoCommand(script, "bad.svg", WorkspaceLogoLimits.Svg), logos, drawn, default));
        Assert.Equal(StatusCodes.Status400BadRequest, refused.StatusCode);

        var missing = Assert.IsType<ObjectResult>(await Routes().ChooseLogo("black", new ChooseWorkspaceLogoCommand(Guid.NewGuid(), "gone.png", WorkspaceLogoLimits.Png), logos, drawn, default));
        Assert.Equal(StatusCodes.Status404NotFound, missing.StatusCode);
        Assert.Empty((await logos.ListLogosAsync(Workspace)).Value!);
    }
}
