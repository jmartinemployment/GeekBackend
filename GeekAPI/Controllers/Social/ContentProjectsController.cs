using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.ContentTypes;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Social;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace GeekAPI.Controllers.Social;

/// <summary>
/// The signed-in person's own Content Creator projects, on GeekSocial's Content screen: the pages to write from,
/// the Brief and the crawls behind them, and a video script written from one page.
/// </summary>
/// <remarks>
/// GeekSocial's sign-in carries geeksocial.manage and not content-creator.manage, so nothing here reads a project
/// that is not this person's own (<see cref="IGccOwnProjectRepository"/>): another person's is answered 404, the
/// same as one that does not exist. A script is written by Content Creator's own Repurpose, so it passes the same
/// gates, holds the project's one running place, and opens in Content Creator too.
/// </remarks>
[ApiController]
[Route("api/social/content/projects")]
[Authorize(Policy = GeekSocialAuthConstants.ManagePolicy)]
[StoreFailureIsSaid]
public sealed class ContentProjectsController(
    IGccOwnProjectRepository own,
    HttpGccRepository projects,
    GccDeclaredUrlValidator index,
    GccPublishedAddresses published,
    GccJobStore jobs,
    GccProjectsController contentCreator,
    ContentRunWatch watch,
    ISocialStore social) : ControllerBase
{
    /// <summary>Whether a run is going on this process; GeekRepository's row is finished just after it.</summary>
    private const string Running = "running";

    // ----- what there is -----

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (_, userId, refusal) = await PersonAsync(ct);
        if (refusal is not null) return refusal;
        return Ok(new { projects = await own.ListAsync(userId, ct) });
    }

    /// <summary>One project: its Brief as saved, and the pages something can be written from.</summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var (_, project, refusal) = await OwnProjectAsync(id, ct);
        if (refusal is not null) return refusal;

        var pages = (await projects.ListProjectArtifactsAsync(id, ct)).Where(IsPage).ToList();
        // Whose product each tool page is about, so the screen shows the one crawl that page is written from.
        var products = GccRequiredToolMentions.AnchorLookup(project!.BriefJson, project.PartnerUrls);
        return Ok(new
        {
            project.Id,
            project.Name,
            project.Topic,
            project.Status,
            project.StartDate,
            project.SiteUrl,
            project.Version,
            Brief = Parsed(project.BriefJson),
            Pages = pages
                .OrderBy(page => Order(page.Type))
                .ThenBy(page => page.Name, StringComparer.OrdinalIgnoreCase)
                .Select(page => new
                {
                    page.Id,
                    page.Type,
                    page.Name,
                    WrittenAt = page.LatestVersionAtUtc ?? page.CreatedAtUtc,
                    ProductHost = GccGenerationCoordinator.WritesToolPages(page.Type)
                        ? products.Where(p => string.Equals(p.Value, page.Name, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).FirstOrDefault()
                        : null,
                }),
        });
    }

    /// <summary>The project's crawls, and whether each can be written from now. Asks the index; nothing is crawled.</summary>
    [HttpGet("{id:guid}/research")]
    public async Task<IActionResult> Research(Guid id, CancellationToken ct)
    {
        var (_, project, refusal) = await OwnProjectAsync(id, ct);
        if (refusal is not null) return refusal;

        IReadOnlyList<string> site = string.IsNullOrWhiteSpace(project!.SiteUrl) ? [] : [project.SiteUrl];
        var lists = await Task.WhenAll(
            index.AnswerAsync(site, CrawlTypes.ProjectSite, ct),
            index.AnswerAsync(project.PartnerUrls, CrawlTypes.Partner, ct),
            index.AnswerAsync(project.CompetitorUrls, CrawlTypes.Competitors, ct));

        if (lists.Select(list => list.Unreachable).FirstOrDefault(why => why is not null) is { } unreachable)
            return Failure(StatusCodes.Status503ServiceUnavailable, unreachable, SocialFailureCodes.StoreUnavailable);

        return Ok(new
        {
            crawls = new[] { "site", "partner", "competitor" }.SelectMany((kind, i) => lists[i].Answers
                .Select(answer => new
                {
                    kind,
                    answer.Url,
                    Host = GccRequiredToolMentions.HostKeyOf(answer.Url),
                    answer.Pages,
                    answer.Chunks,
                    Usable = answer.Reason is null,
                    answer.Reason,
                })
                .Concat(lists[i].Unanswered.Select(url => new
                {
                    kind,
                    Url = url,
                    Host = GccRequiredToolMentions.HostKeyOf(url),
                    Pages = (int?)null,
                    Chunks = (int?)null,
                    Usable = false,
                    Reason = (string?)"the index returned no answer for it",
                }))),
        });
    }

    /// <summary>One page: the script and the posts written from it, and the newest run from it.</summary>
    [HttpGet("{id:guid}/pages/{pageId:guid}")]
    public async Task<IActionResult> Page(Guid id, Guid pageId, CancellationToken ct)
    {
        var (_, _, refusal) = await OwnProjectAsync(id, ct);
        if (refusal is not null) return refusal;

        var artifacts = await projects.ListProjectArtifactsAsync(id, ct);
        if (artifacts.FirstOrDefault(a => a.Id == pageId && IsPage(a)) is not { } page) return NoSuchPage();

        var script = ScriptUnder(page.Id, artifacts);
        var version = script is null ? null : (await projects.ListVersionsAsync(script.Id, ct)).FirstOrDefault();
        var run = await projects.GetLatestRepurposeJobAsync(id, pageId, ct);
        return Ok(new
        {
            page.Id,
            page.Type,
            page.Name,
            Script = version is null
                ? null
                : new { VersionId = version.Id, WrittenAt = version.CreatedAtUtc, Body = Parsed(version.BodyDocumentJson) },
            Run = run is null || !run.RequestedTypes.Any(GccVideoScript.IsType) ? null : RunView(run),
            Posts = await PostsUnderAsync(page.Id, artifacts, ct),
            PostsRun = run is null || !run.RequestedTypes.Any(IsPost) ? null : RunView(run),
        });
    }

    /// <summary>Where the page is published, from the crawl of the person's own site; null when that crawl holds no one page that is it.</summary>
    [HttpGet("{id:guid}/pages/{pageId:guid}/target")]
    public async Task<IActionResult> Target(Guid id, Guid pageId, CancellationToken ct)
    {
        var (_, project, refusal) = await OwnProjectAsync(id, ct);
        if (refusal is not null) return refusal;
        if (project!.ProjectSiteRunId is not Guid siteRun) return Ok(new { url = (string?)null });

        var (source, unreadable) = await SourceAsync(id, pageId, ct);
        if (unreadable is not null) return unreadable;
        return Ok(new { url = await published.OfAsync(siteRun, source!, ct) });
    }

    // ----- what is written -----

    public sealed record WriteVideoScriptRequest(
        string? Provider, string? Length, string? Shape, string? OnCamera, IReadOnlyList<string>? Research, bool ImagePrompts = false);

    /// <summary>
    /// Writes a video script from one page, as Content Creator's Repurpose does, and replaces the one saved under
    /// the page. 202 with the run; the screen is told when it ends.
    /// </summary>
    [HttpPost("{id:guid}/pages/{pageId:guid}/video-script")]
    public async Task<IActionResult> WriteVideoScript(
        Guid id, Guid pageId, [FromBody] WriteVideoScriptRequest? request, CancellationToken ct)
    {
        return await RepurposeAsync(id, pageId, new GccProjectsController.RepurposeRequest(
            [GccChannelTypes.VideoScript], request?.Provider, request?.ImagePrompts ?? false,
            new GccVideoScriptRequest(request?.Length, request?.Shape, request?.OnCamera, request?.Research)), ct);
    }

    /// <param name="Networks">The networks to write a post for, each one of <see cref="PostNetworks"/>.</param>
    public sealed record WritePostsRequest(string? Provider, IReadOnlyList<string>? Networks);

    /// <summary>
    /// Writes one post for each network asked for from one page, as Content Creator's Repurpose does, and replaces the
    /// ones saved under the page for those networks. 202 with the run; the screen is told when it ends. Nothing is posted.
    /// </summary>
    [HttpPost("{id:guid}/pages/{pageId:guid}/posts")]
    public async Task<IActionResult> WritePosts(Guid id, Guid pageId, [FromBody] WritePostsRequest? request, CancellationToken ct)
    {
        var asked = (request?.Networks ?? []).Distinct(StringComparer.Ordinal).ToList();
        if (asked.Count == 0) return Invalid("Choose at least one network to write for.");
        if (asked.FirstOrDefault(network => !PostNetworks.Contains(network)) is { } unknown)
            return Invalid($"Content Creator writes no post for \"{unknown}\". It writes for {string.Join(", ", PostNetworks)}.");

        return await RepurposeAsync(id, pageId, new GccProjectsController.RepurposeRequest(asked, request!.Provider), ct);
    }

    /// <summary>
    /// Saves a person's own changes to the Brief, through Content Creator's own save: it is one more revision of the one
    /// Brief, and a save over a newer one is refused. The keyword is not changed from here.
    /// </summary>
    [HttpPut("{id:guid}/brief")]
    public async Task<IActionResult> SaveBrief(Guid id, [FromBody] ProjectBriefEdit? edit, CancellationToken ct)
    {
        var (_, project, refusal) = await OwnProjectAsync(id, ct);
        if (refusal is not null) return refusal;
        if (edit is null) return Invalid("Send the Brief to save.");

        var (brief, unusable) = ProjectBriefEdits.Apply(project!.BriefJson, edit.Changes);
        if (brief is null) return Invalid(unusable!);

        contentCreator.ControllerContext = ControllerContext;
        var answer = await contentCreator.SaveBrief(id, new GccProjectsController.SaveBriefRequest(brief, null, edit.Version), ct);
        return answer.Result is OkObjectResult { Value: GccProjectsController.SaveBriefResponse saved }
            ? Ok(new { saved.Version, Brief = Parsed(brief) })
            : Said(answer.Result ?? throw new InvalidOperationException("Content Creator answered a Brief save with nothing."));
    }

    /// <summary>Saves a person's own changes to the script under a page, as a new version of it.</summary>
    [HttpPut("{id:guid}/pages/{pageId:guid}/video-script")]
    public async Task<IActionResult> SaveVideoScript(
        Guid id, Guid pageId, [FromBody] VideoScriptEdit? edit, CancellationToken ct)
    {
        var (_, _, refusal) = await OwnProjectAsync(id, ct);
        if (refusal is not null) return refusal;
        if (edit is null) return Invalid("Send the script to save.");

        var artifacts = await projects.ListProjectArtifactsAsync(id, ct);
        if (!artifacts.Any(a => a.Id == pageId && IsPage(a))) return NoSuchPage();
        var script = ScriptUnder(pageId, artifacts);
        var newest = script is null ? null : (await projects.ListVersionsAsync(script.Id, ct)).FirstOrDefault();
        if (script is null || newest is null)
            return Failure(StatusCodes.Status404NotFound, "There is no script under this page to save over.", SocialFailureCodes.NotFound);
        if (newest.Id != edit.VersionId)
            return Failure(StatusCodes.Status409Conflict, "The script was written or saved again after this screen read it. Nothing was saved. Reload to see the newest.", SocialFailureCodes.Conflict);

        var (body, unusable) = VideoScriptEdits.Apply(newest.BodyDocumentJson, edit);
        if (body is null) return Invalid(unusable!);

        var saved = await projects.CreateVersionAsync(new CreateGccArtifactVersionCommand(script.Id, body, newest.MetadataJson), ct);
        return Ok(new { VersionId = saved.Id, WrittenAt = saved.CreatedAtUtc, Body = Parsed(saved.BodyDocumentJson) });
    }

    // ----- shared -----

    /// <summary>
    /// The networks a post is written for, as Content Creator's writer stores them. Its one LinkedIn post serves a
    /// company Page and a person's profile.
    /// </summary>
    internal static readonly IReadOnlyList<string> PostNetworks = [SocialPlatforms.Facebook, SocialPlatforms.Instagram, "linkedin"];

    private static bool IsPost(string type) => PostNetworks.Contains(type, StringComparer.OrdinalIgnoreCase);

    /// <summary>Starts Content Creator's own Repurpose of one page, and the watch that tells the screen when it ends.</summary>
    private async Task<IActionResult> RepurposeAsync(Guid id, Guid pageId, GccProjectsController.RepurposeRequest request, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await OwnProjectAsync(id, ct);
        if (refusal is not null) return refusal;

        var tenant = await social.GetTenantAsync(tenantId, ct);
        if (!tenant.IsSuccess)
            return Failure(StatusCodes.Status503ServiceUnavailable, tenant.Error ?? "Your account could not be loaded.", tenant.ErrorCode);
        if (tenant.Value!.AiConsentAcceptedAt is null)
            return Failure(StatusCodes.Status403Forbidden, "Accept the AI terms before GeekSocial sends a page to the AI provider.", SocialFailureCodes.Forbidden);

        contentCreator.ControllerContext = ControllerContext;
        var answer = await contentCreator.Repurpose(id, pageId, request, ct);

        if (answer is not AcceptedResult accepted) return Said(answer);
        var jobId = JsonSerializer.SerializeToElement(accepted.Value).GetProperty("jobId").GetGuid();
        _ = watch.WatchAsync(tenantId, id, pageId, jobId);
        return Accepted(new { jobId, projectId = id, pageId, status = Running });
    }

    /// <summary>The newest post under the page for each network that has one.</summary>
    private async Task<IReadOnlyList<object>> PostsUnderAsync(Guid pageId, IReadOnlyList<GccArtifactDto> artifacts, CancellationToken ct)
    {
        var newest = PostNetworks
            .Select(network => (Network: network, Post: artifacts
                .Where(a => a.ParentArtifactId == pageId && string.Equals(a.Type, network, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.LatestVersionAtUtc ?? a.CreatedAtUtc)
                .FirstOrDefault()))
            .Where(found => found.Post is not null);

        var posts = new List<object>();
        foreach (var (network, post) in newest)
        {
            if ((await projects.ListVersionsAsync(post!.Id, ct)).FirstOrDefault() is not { } version) continue;
            posts.Add(new { Network = network, VersionId = version.Id, WrittenAt = version.CreatedAtUtc, Body = Parsed(version.BodyDocumentJson) });
        }

        return posts;
    }

    private static bool IsPage(GccArtifactDto artifact) =>
        artifact.ParentArtifactId is null && GccRepurpose.IsSourceType(artifact.Type);

    private static GccArtifactDto? ScriptUnder(Guid pageId, IReadOnlyList<GccArtifactDto> artifacts) =>
        artifacts
            .Where(a => a.ParentArtifactId == pageId && GccVideoScript.IsType(a.Type))
            .OrderByDescending(a => a.LatestVersionAtUtc ?? a.CreatedAtUtc)
            .FirstOrDefault();

    private static int Order(string type) => GccGenerationCoordinator.LettersOf(type) switch { "pillar" => 0, "blog" => 1, _ => 2 };

    /// <summary>The run, as this process has it while it goes and as its row has it afterwards.</summary>
    private object RunView(GccGenerateJobDto run)
    {
        var live = jobs.Get(run.Id);
        var result = live?.ResultJson ?? run.ResultJson;
        return new
        {
            JobId = run.Id,
            Status = live?.Status ?? run.Status,
            run.StartedAtUtc,
            FinishedAtUtc = live?.CompletedAtUtc ?? run.FinishedAtUtc,
            Error = live?.Error ?? run.Error,
            Result = Parsed(result),
        };
    }

    private async Task<(GccRepurposeSource? Source, IActionResult? Refusal)> SourceAsync(Guid projectId, Guid pageId, CancellationToken ct)
    {
        var page = await projects.GetArtifactAsync(pageId, ct);
        if (page is null || page.ProjectId != projectId) return (null, NoSuchPage());
        var written = (await projects.ListVersionsAsync(pageId, ct)).FirstOrDefault();
        var (source, refusal) = GccRepurpose.SourceOf(page, written?.BodyDocumentJson);
        return source is null ? (null, Invalid(refusal!)) : (source, null);
    }

    private async Task<(Guid TenantId, string UserId, IActionResult? Refusal)> PersonAsync(CancellationToken ct)
    {
        var (tenantId, refusal) = await ContentSourcesController.TenantAsync(this, social, ct);
        if (refusal is not null) return (Guid.Empty, string.Empty, refusal);
        var subject = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        return Guid.TryParse(subject, out var userId)
            ? (tenantId, userId.ToString("D"), null)
            : (Guid.Empty, string.Empty, Forbid());
    }

    private async Task<(Guid TenantId, GccProjectDto? Project, IActionResult? Refusal)> OwnProjectAsync(Guid id, CancellationToken ct)
    {
        var (tenantId, userId, refusal) = await PersonAsync(ct);
        if (refusal is not null) return (Guid.Empty, null, refusal);
        var project = await own.GetAsync(id, userId, ct);
        return project is null
            ? (Guid.Empty, null, Failure(StatusCodes.Status404NotFound, "That project is not one of yours.", SocialFailureCodes.NotFound))
            : (tenantId, project, null);
    }

    /// <summary>Content Creator's refusal in GeekSocial's shape: its own sentence, with the status it was given.</summary>
    private IActionResult Said(IActionResult answer) => answer switch
    {
        ObjectResult { Value: string said } refused => Failure(refused.StatusCode ?? StatusCodes.Status400BadRequest, said, CodeOf(refused.StatusCode)),
        NotFoundResult => NoSuchPage(),
        _ => answer,
    };

    private static string CodeOf(int? status) => status switch
    {
        StatusCodes.Status404NotFound => SocialFailureCodes.NotFound,
        StatusCodes.Status409Conflict => SocialFailureCodes.Conflict,
        _ => SocialFailureCodes.InvalidRequest,
    };

    private IActionResult NoSuchPage() =>
        Failure(StatusCodes.Status404NotFound, "That page is not one of this project's pages.", SocialFailureCodes.NotFound);

    private IActionResult Invalid(string why) => Failure(StatusCodes.Status400BadRequest, why, SocialFailureCodes.InvalidRequest);

    private ObjectResult Failure(int status, string error, string? code) =>
        StatusCode(status, new { error, code = code ?? SocialFailureCodes.StoreUnavailable });

    /// <summary>Stored JSON as JSON, so the browser is never sent a document inside a string.</summary>
    private static JsonElement? Parsed(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}

/// <summary>
/// A store that could not be read or answered something unreadable is said to the screen as that, and logged.
/// Without this the screen is given a 500 with nothing in it.
/// </summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class StoreFailureIsSaidAttribute : ExceptionFilterAttribute
{
    public override void OnException(ExceptionContext context)
    {
        if (context.HttpContext.RequestAborted.IsCancellationRequested) return;
        if (context.Exception is not (HttpRequestException or JsonException or TaskCanceledException)) return;

        context.HttpContext.RequestServices.GetRequiredService<ILogger<StoreFailureIsSaidAttribute>>()
            .LogError(context.Exception, "{Path} could not read the store.", context.HttpContext.Request.Path);
        context.Result = new ObjectResult(new
        {
            error = "Your Content Creator projects could not be read just now. Nothing was changed.",
            code = SocialFailureCodes.StoreUnavailable,
        }) { StatusCode = StatusCodes.Status503ServiceUnavailable };
        context.ExceptionHandled = true;
    }
}
