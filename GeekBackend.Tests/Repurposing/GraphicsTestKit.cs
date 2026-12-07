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

/// <summary>Each project's mark, kept in memory as GeekRepository keeps it: the first one saved is the project's.</summary>
internal sealed class KeptMarks : IProjectMarkStore
{
    private readonly Dictionary<Guid, ProjectMark> _marks = [];

    public int Saves { get; private set; }

    public string? ReadFailure { get; set; }

    public void Keep(Guid workspaceId, Guid projectId, byte[] image) =>
        _marks[projectId] = new ProjectMark(projectId, workspaceId, image, "image/webp", "A wordmark.", StagedFiles.Noon);

    public ProjectMark? Of(Guid projectId) => _marks.GetValueOrDefault(projectId);

    public Task<Result<ProjectMark>> GetAsync(Guid workspaceId, Guid projectId, CancellationToken ct = default)
    {
        if (ReadFailure is { } code) return Task.FromResult(Result<ProjectMark>.Failure("GeekRepository did not answer.", code));
        return Task.FromResult(_marks.TryGetValue(projectId, out var mark) && mark.WorkspaceId == workspaceId
            ? Result<ProjectMark>.Success(mark)
            : Result<ProjectMark>.Failure("This project has no mark yet.", StoreFailureCodes.NotFound));
    }

    public Task<Result<ProjectMark>> SaveAsync(Guid workspaceId, Guid projectId, SaveProjectMarkCommand command, CancellationToken ct = default)
    {
        Saves++;
        if (!_marks.ContainsKey(projectId))
            _marks[projectId] = new ProjectMark(projectId, workspaceId, command.Image, command.ContentType, command.Prompt, StagedFiles.Noon);
        return GetAsync(workspaceId, projectId, ct);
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

/// <summary>A run's graphics over the fake Image Generator, the in-memory marks and the media server the test gives.</summary>
internal static class GraphicsKit
{
    public static RepurposingImageSettings OpenAi() => RepurposingImageSettings.From(name => name == RepurposingImageSettings.ProviderVariable ? "openai" : null);

    public static RepurposingImageSettings NoProvider() => RepurposingImageSettings.From(_ => null);

    public static RunGraphics Graphics(
        DrawnMedia drawn, ImageGeneratorServer? images = null, KeptMarks? marks = null, RepurposingImageSettings? settings = null, ILogger<RunGraphics>? logger = null) =>
        new((images ?? new ImageGeneratorServer()).Client(), settings ?? OpenAi(), marks ?? new KeptMarks(), drawn, logger ?? NullLogger<RunGraphics>.Instance);
}
