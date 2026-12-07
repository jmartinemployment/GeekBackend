using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Gcw;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Social;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The Image Generator as a run's graphics reach it: each <c>POST /api/generate</c> it is sent is kept as the JSON it was, and answered
/// with a WebP from the provider asked, or with the failure a test sets for the call numbered (1 is the first).
/// </summary>
internal sealed class ImageGeneratorServer : HttpMessageHandler
{
    private readonly List<JsonElement> _asked = [];

    /// <summary>The call, counted from 1, the Image Generator answers 500 instead of a picture.</summary>
    public int? FailCall { get; set; }

    /// <summary>The picture every answer carries: a 1 by 1 WebP, which the renderer draws as any picture.</summary>
    public byte[] Picture { get; set; } = SocialGraphicRendererTests.WebpPicture;

    public IReadOnlyList<JsonElement> Asked
    {
        get { lock (_asked) return _asked.ToList(); }
    }

    public HttpImageGeneratorClient Client() =>
        new(new HttpClient(this) { BaseAddress = new Uri("https://images.site.test/") }, NullLogger<HttpImageGeneratorClient>.Instance);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/api/generate", request.RequestUri!.AbsolutePath);
        var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement.Clone();
        int call;
        lock (_asked)
        {
            _asked.Add(body);
            call = _asked.Count;
        }

        if (call == FailCall)
            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"error":"The provider is down."}""", Encoding.UTF8, "application/json") };

        var provider = body.GetProperty("provider").GetString();
        var answer = new
        {
            images = new[]
            {
                new { provider, durationMs = 10, formats = new { webp = new { bytesBase64 = Convert.ToBase64String(Picture), contentType = "image/webp" } } },
            },
        };
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(answer), Encoding.UTF8, "application/json") };
    }
}

/// <summary>
/// The workspace's logos as GeekRepository keeps them: which stored file is each colour's. <see cref="WhiteOn"/> puts a white SVG logo on
/// the stand-in media server and chooses it, as a person does in Media Library settings.
/// </summary>
internal sealed class ChosenLogos : IWorkspaceLogoStore
{
    /// <summary>A small white logo, drawn as SVG.</summary>
    public const string WhiteSvg = """<svg xmlns="http://www.w3.org/2000/svg" width="300" height="92" viewBox="0 0 300 92"><rect width="300" height="92" fill="#FFFFFF"/></svg>""";

    private readonly List<WorkspaceLogo> _logos = [];

    public string? ReadFailure { get; set; }

    /// <summary>Puts the logo file on <paramref name="server"/> and chooses it as the workspace's <paramref name="colour"/> logo.</summary>
    public static ChosenLogos WhiteOn(StagingServer server, Guid? workspaceId = null, string contentType = WorkspaceLogoLimits.Svg, byte[]? bytes = null)
    {
        var logos = new ChosenLogos();
        var mediaId = Guid.NewGuid();
        server.Keep(mediaId, bytes ?? Encoding.UTF8.GetBytes(WhiteSvg));
        logos._logos.Add(new WorkspaceLogo(workspaceId ?? Guid.Empty, WorkspaceLogoColours.White, mediaId, "white.svg", contentType, StagedFiles.Noon));
        return logos;
    }

    /// <summary>The white logo's stored file.</summary>
    public Guid WhiteMediaId => _logos.Single(logo => logo.Colour == WorkspaceLogoColours.White).MediaId;

    public Task<Result<IReadOnlyList<WorkspaceLogo>>> ListLogosAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (ReadFailure is { } code) return Task.FromResult(Result<IReadOnlyList<WorkspaceLogo>>.Failure("GeekRepository did not answer.", code));
        IReadOnlyList<WorkspaceLogo> logos = _logos.ToList();
        return Task.FromResult(Result<IReadOnlyList<WorkspaceLogo>>.Success(logos));
    }

    public Task<Result<WorkspaceLogo>> ChooseLogoAsync(Guid workspaceId, string colour, ChooseWorkspaceLogoCommand command, CancellationToken ct = default)
    {
        _logos.RemoveAll(logo => logo.Colour == colour);
        var logo = new WorkspaceLogo(workspaceId, colour, command.MediaId, command.FileName, command.ContentType, StagedFiles.Noon);
        _logos.Add(logo);
        return Task.FromResult(Result<WorkspaceLogo>.Success(logo));
    }
}

/// <summary>Where a project's pages are published, as the crawl of the person's site says: one address for every page, or none.</summary>
internal sealed class PublishedPages(string? address = "https://site.test/close-faster") : IContentPageAddress
{
    public List<(string UserId, Guid ProjectId, Guid PageId)> Asked { get; } = [];

    public Task<Result<string?>> OfAsync(GccViewer viewer, Guid projectId, Guid pageId, CancellationToken ct)
    {
        Asked.Add((viewer.UserId.ToString(), projectId, pageId));
        return Task.FromResult(Result<string?>.Success(address));
    }
}

/// <summary>A run's graphics over the fake Image Generator, the chosen logos and the media server the test gives.</summary>
internal static class GraphicsKit
{
    public static RepurposingImageSettings OpenAi() => RepurposingImageSettings.From(name => name == RepurposingImageSettings.ProviderVariable ? "openai" : null);

    public static RepurposingImageSettings NoProvider() => RepurposingImageSettings.From(_ => null);

    public static RunGraphics Graphics(
        DrawnMedia drawn, ChosenLogos logos, ImageGeneratorServer? images = null, RepurposingImageSettings? settings = null, ILogger<RunGraphics>? logger = null) =>
        new((images ?? new ImageGeneratorServer()).Client(), settings ?? OpenAi(), logos, drawn, logger ?? NullLogger<RunGraphics>.Instance);
}
