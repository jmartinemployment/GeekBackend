using System.Security.Claims;
using GeekAPI.Auth;
using GeekAPI.Controllers.Social;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Workflow.Services;
using GeekAPI.Services.Workflow.Services.Export;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace GeekAPI.Controllers.Repurposing;

/// <summary>
/// Geek-Social-v2's routes (api/repurposing/*). Every one needs geek-social-v2.manage. The tenant is always the one the signed-in
/// person owns, found from the token's subject and never taken from the request, so one tenant can never name another's rows; a
/// tenant is made only by the explicit sign-up, never on the way past a read. A failure is answered with its message and its code.
/// </summary>
[ApiController]
[Route("api/repurposing")]
[Authorize(Policy = RepurposingAuthConstants.ManagePolicy)]
public sealed class RepurposingController(
    IRepurposingTenantStore tenants,
    IRepurposeWorkflowStore workflows,
    IWorkflowStepLogStore stepLogs,
    IRepurposingCtaStore ctas,
    IHeldPostStore heldPosts,
    RepurposeWorkflowStarter starter,
    RepurposingRagAccess rag,
    IOptions<CompanyProfileOptions> company,
    IPublishSchedule publishing,
    IPublishingNotifier posts) : ControllerBase
{
    // ----- Tenant -----

    public sealed record CreateTenantRequest(string? Name);

    /// <summary>The person's workspace and whether it may use the RAG library; 404 not_found before the sign-up.</summary>
    [HttpGet("tenant")]
    public async Task<IActionResult> GetTenant(CancellationToken ct)
    {
        if (OwnerId() is not { } owner) return NoSubject();
        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        return tenant.IsSuccess ? Ok(new { tenant = tenant.Value, ragAccess = rag.Allows(owner) }) : Failure(tenant.Error, tenant.ErrorCode);
    }

    /// <summary>The sign-up: makes the person's one workspace. 409 conflict when they already have one.</summary>
    [HttpPost("tenant")]
    public async Task<IActionResult> CreateTenant([FromBody] CreateTenantRequest? request, CancellationToken ct)
    {
        if (OwnerId() is not { } owner) return NoSubject();
        var created = await tenants.CreateAsync(new CreateRepurposingTenantCommand(owner, request?.Name ?? ""), ct);
        return created.IsSuccess ? Ok(new { tenant = created.Value, ragAccess = rag.Allows(owner) }) : Failure(created.Error, created.ErrorCode);
    }

    // ----- Workflows -----

    [HttpPost("workflows")]
    public async Task<IActionResult> StartWorkflow([FromBody] StartRepurposeRequest? request, CancellationToken ct)
    {
        var (tenantId, owner, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await starter.StartAsync(tenantId, owner, request, ct));
    }

    [HttpGet("workflows")]
    public async Task<IActionResult> ListWorkflows([FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await workflows.ListAsync(tenantId, Limit(limit), ct));
    }

    [HttpGet("workflows/{workflowId:guid}")]
    public async Task<IActionResult> GetWorkflow(Guid workflowId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await workflows.GetAsync(tenantId, workflowId, ct));
    }

    /// <summary>The workflow's timeline in order; only the logs after <paramref name="after"/> when a page is catching up.</summary>
    [HttpGet("workflows/{workflowId:guid}/step-logs")]
    public async Task<IActionResult> StepLogs(Guid workflowId, [FromQuery] long? after, [FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await stepLogs.ListAsync(tenantId, workflowId, after, limit ?? RepurposingLimits.MaxListLimit, ct));
    }

    /// <summary>A run's article as it reads, rendered by <see cref="SectionHtmlRenderer"/>.</summary>
    /// <param name="Html">The body fragment, the one renderer's output; the app shows it as it is.</param>
    /// <param name="Cta">The CTA it closes on, attached as a link once the run has passed; null before that, or when it chose none.</param>
    public sealed record ArticleView(string Title, string Html, int Words, ChosenCta? Cta);

    /// <summary>
    /// The run's long-form article. 404 for a run that starts from a published page (the page is its long-form piece) and for one whose
    /// article is not written yet. A stored article that cannot be read is a fault and is not answered as missing.
    /// </summary>
    [HttpGet("workflows/{workflowId:guid}/article")]
    public async Task<IActionResult> Article(Guid workflowId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        var workflow = await workflows.GetAsync(tenantId, workflowId, ct);
        if (!workflow.IsSuccess) return Failure(workflow.Error, workflow.ErrorCode);
        if (workflow.Value!.RagPageId is not null)
            return Failure("This run starts from a published page, which is its long-form piece; it writes no article.", RepurposingFailureCodes.NotFound);

        var outputs = RepurposeOutputs.From(workflow.Value);
        if (outputs.Article is not { } article) return Failure("The article is not written yet.", RepurposingFailureCodes.NotFound);
        var document = outputs.Cta is { } cta ? ContentDocumentText.AppendClosingLink(article.Document, cta.Label, cta.TargetUrl) : article.Document;
        var title = string.IsNullOrWhiteSpace(article.Lede.Heading) ? workflow.Value.SourceTitle ?? "" : article.Lede.Heading;
        return Ok(new ArticleView(title, SectionHtmlRenderer.RenderFragment(document), ContentDocumentText.CountWords(document), outputs.Cta));
    }

    // ----- CTA library -----

    [HttpGet("ctas")]
    public async Task<IActionResult> ListCtas([FromQuery] bool activeOnly, [FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await ctas.ListAsync(tenantId, activeOnly, limit ?? RepurposingLimits.MaxListLimit, ct));
    }

    [HttpGet("ctas/{ctaId:guid}")]
    public async Task<IActionResult> GetCta(Guid ctaId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await ctas.GetAsync(tenantId, ctaId, ct));
    }

    [HttpPost("ctas")]
    public async Task<IActionResult> CreateCta([FromBody] SaveRepurposingCtaCommand? command, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure("A CTA is required.", RepurposingFailureCodes.InvalidRequest) : Answer(await ctas.CreateAsync(tenantId, command, ct));
    }

    [HttpPut("ctas/{ctaId:guid}")]
    public async Task<IActionResult> UpdateCta(Guid ctaId, [FromBody] SaveRepurposingCtaCommand? command, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure("A CTA is required.", RepurposingFailureCodes.InvalidRequest) : Answer(await ctas.UpdateAsync(tenantId, ctaId, command, ct));
    }

    [HttpDelete("ctas/{ctaId:guid}")]
    public async Task<IActionResult> DeleteCta(Guid ctaId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await ctas.DeleteAsync(tenantId, ctaId, ct));
    }

    // ----- Held posts -----

    [HttpGet("held-posts")]
    public async Task<IActionResult> ListHeldPosts([FromQuery] string? status, [FromQuery] int? limit, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await heldPosts.ListAsync(tenantId, status, Limit(limit), ct));
    }

    [HttpGet("held-posts/{heldPostId:guid}")]
    public async Task<IActionResult> GetHeldPost(Guid heldPostId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        return Answer(await heldPosts.GetAsync(tenantId, heldPostId, ct));
    }

    [HttpPatch("held-posts/{heldPostId:guid}")]
    public async Task<IActionResult> UpdateHeldPost(Guid heldPostId, [FromBody] UpdateHeldPostDraftCommand? command, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        if (command is null) return Failure("A draft is required.", RepurposingFailureCodes.InvalidRequest);
        var updated = await heldPosts.UpdateDraftAsync(tenantId, heldPostId, command, ct);
        if (updated.IsSuccess) await posts.PostUpdatedAsync(tenantId, heldPostId, updated.Value!.Status, ct);
        return Answer(updated);
    }

    /// <summary>
    /// A carousel draft as the PDF LinkedIn takes, made in memory by the deck renderer that the judge measured it with. 400 for a post
    /// that is not a carousel. Slides that cannot be read are a fault and are not answered as an empty deck.
    /// </summary>
    [HttpGet("held-posts/{heldPostId:guid}/carousel.pdf")]
    public async Task<IActionResult> CarouselPdf(Guid heldPostId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        var post = await heldPosts.GetAsync(tenantId, heldPostId, ct);
        if (!post.IsSuccess) return Failure(post.Error, post.ErrorCode);
        if (post.Value!.PostType != HeldPostTypes.CarouselPdf || post.Value.CarouselSlides is not { ValueKind: JsonValueKind.Array } stored)
            return Failure("That post is not a carousel.", RepurposingFailureCodes.InvalidRequest);

        var slides = stored.Deserialize<List<CarouselSlide>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new JsonException($"Held post {heldPostId}'s slides read as nothing.");
        if (slides.Count == 0) return Failure("The carousel has no slides.", RepurposingFailureCodes.InvalidRequest);
        var title = string.IsNullOrWhiteSpace(post.Value.Title) ? slides[0].Heading : post.Value.Title.Trim();
        var pdf = GccLinkedInDocumentPdfRenderer.Render(CarouselDeckFitter.DeckOf(new CarouselOutput(title, slides)), company.Value);
        return File(pdf, "application/pdf", $"carousel-{heldPostId:N}.pdf");
    }

    /// <summary>
    /// A YouTube Short's three answers as the form sends them. Each is nullable so a missing answer is refused with its question, never
    /// read as false or as a privacy.
    /// </summary>
    public sealed record YouTubeSettingsRequest(string? Privacy, bool? MadeForKids, bool? AlteredContent);

    /// <param name="YouTube">Required for a YouTube Short, refused for any other post.</param>
    public sealed record ScheduleHeldPostRequest(Guid? AccountId, DateTimeOffset? ScheduledFor, YouTubeSettingsRequest? YouTube = null);

    /// <summary>
    /// Schedules a draft, moves a scheduled post, or schedules a failed post again, to be sent through one of the tenant's connected
    /// accounts of its network at a time still ahead (a Reel at least half an hour ahead), and arms its timer on this instance. A YouTube
    /// Short needs YouTube's three answers, each refused by its question when missing; any other post is refused with them. Every other
    /// rule is GeekRepository's, checked with the post and the account locked.
    /// </summary>
    [HttpPost("held-posts/{heldPostId:guid}/schedule")]
    public async Task<IActionResult> ScheduleHeldPost(Guid heldPostId, [FromBody] ScheduleHeldPostRequest? request, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        if (request is not { AccountId: { } accountId, ScheduledFor: { } scheduledFor } || accountId == Guid.Empty)
            return Failure("An account and a time are required.", RepurposingFailureCodes.InvalidRequest);

        // Refused now, not at its time: a post nothing can send would otherwise wait for its time only to fail.
        var post = await heldPosts.GetAsync(tenantId, heldPostId, ct);
        if (!post.IsSuccess) return Failure(post.Error, post.ErrorCode);
        if (HeldPostTypes.Publishable.Contains(post.Value!.PostType) && !publishing.Sends(post.Value.Platform, post.Value.PostType))
            return Failure($"GeekAPI cannot publish a {post.Value.PostType} to {post.Value.Platform} yet.", RepurposingFailureCodes.InvalidRequest);

        YouTubeSettings? youTube = null;
        if (HeldPostTypes.IsYouTubeShort(post.Value.PostType, post.Value.Platform))
        {
            var answers = request.YouTube;
            if (YouTubeShortRules.AnswersProblem(answers?.Privacy, answers?.MadeForKids, answers?.AlteredContent) is { } unanswered)
                return Failure(unanswered, RepurposingFailureCodes.InvalidRequest);
            youTube = new YouTubeSettings(answers!.Privacy!, answers.MadeForKids!.Value, answers.AlteredContent!.Value);
        }
        else if (request.YouTube is not null)
        {
            return Failure($"Only a YouTube Short is asked YouTube's questions; this post is a {post.Value.PostType} for {post.Value.Platform}.",
                RepurposingFailureCodes.InvalidRequest);
        }

        var scheduled = await heldPosts.ScheduleAsync(tenantId, heldPostId, new ScheduleHeldPostCommand(accountId, scheduledFor, youTube), ct);
        if (scheduled.IsSuccess)
        {
            publishing.Watch(PublishSchedule.SenderOf(scheduled.Value!));
            await posts.PostUpdatedAsync(tenantId, heldPostId, scheduled.Value!.Status, ct);
        }

        return Answer(scheduled);
    }

    /// <summary>Returns a scheduled post to the drafts. A post already being sent is not stopped: 409.</summary>
    [HttpPost("held-posts/{heldPostId:guid}/unschedule")]
    public async Task<IActionResult> UnscheduleHeldPost(Guid heldPostId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        var draft = await heldPosts.UnscheduleAsync(tenantId, heldPostId, ct);
        if (draft.IsSuccess)
        {
            publishing.Forget(heldPostId);
            await posts.PostUpdatedAsync(tenantId, heldPostId, draft.Value!.Status, ct);
        }

        return Answer(draft);
    }

    [HttpDelete("held-posts/{heldPostId:guid}")]
    public async Task<IActionResult> DeleteHeldPost(Guid heldPostId, CancellationToken ct)
    {
        var (tenantId, _, refusal) = await TenantAsync(ct);
        if (refusal is not null) return refusal;
        var deleted = await heldPosts.DeleteAsync(tenantId, heldPostId, ct);
        if (deleted.IsSuccess) await posts.PostRemovedAsync(tenantId, heldPostId, ct);
        return Answer(deleted);
    }

    // ----- Shared -----

    private Guid? OwnerId() =>
        Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) && id != Guid.Empty ? id : null;

    /// <summary>The tenant the signed-in person owns, or the refusal to answer with. No tenant yet is 403 with the sign-up named.</summary>
    private async Task<(Guid TenantId, Guid Owner, IActionResult? Refusal)> TenantAsync(CancellationToken ct)
    {
        if (OwnerId() is not { } owner) return (Guid.Empty, Guid.Empty, NoSubject());
        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        if (tenant.IsSuccess) return (tenant.Value!.Id, owner, null);
        return tenant.ErrorCode == RepurposingFailureCodes.NotFound
            ? (Guid.Empty, owner, Failure("Create your Geek-Social-v2 workspace first.", RepurposingFailureCodes.Forbidden))
            : (Guid.Empty, owner, Failure(tenant.Error, tenant.ErrorCode));
    }

    private IActionResult NoSubject() => Failure("The token's subject is not a user id.", RepurposingFailureCodes.Forbidden);

    private static int Limit(int? limit) => limit ?? RepurposingLimits.DefaultListLimit;

    private IActionResult Answer<T>(Result<T> result) => result.IsSuccess ? Ok(result.Value) : Failure(result.Error, result.ErrorCode);

    private ObjectResult Failure(string? error, string? code) =>
        StatusCode(StatusFor(code), new { error = string.IsNullOrWhiteSpace(error) ? "The request failed without saying why." : error, code });

    /// <summary>The HTTP status a failure code is answered with. A code nobody named is 503, never a quiet success.</summary>
    internal static int StatusFor(string? code) => code switch
    {
        RepurposingFailureCodes.InvalidRequest => StatusCodes.Status400BadRequest,
        RepurposingFailureCodes.Forbidden => StatusCodes.Status403Forbidden,
        RepurposingFailureCodes.NotFound => StatusCodes.Status404NotFound,
        RepurposingFailureCodes.Conflict or RepurposingFailureCodes.LockLost => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status503ServiceUnavailable,
    };
}

/// <summary>
/// The RAG owner's Content Creator projects, to start a run from (api/repurposing/rag-projects). 403 for every other workspace. The
/// project reads are Content Creator's own and raise on a store fault, which <see cref="StoreFailureIsSaidAttribute"/> answers 503.
/// </summary>
[ApiController]
[Route("api/repurposing/rag-projects")]
[Authorize(Policy = RepurposingAuthConstants.ManagePolicy)]
[StoreFailureIsSaid]
public sealed class RepurposingRagProjectsController(
    IRepurposingTenantStore tenants,
    RepurposingRagAccess rag,
    IGccOwnProjectRepository ownProjects,
    HttpGccRepository projects) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        return Ok(new { projects = await ownProjects.ListAsync(owner.ToString(), ct) });
    }

    /// <summary>The project's long-form pages a run may start from. Each page's address is checked when a run is started from it.</summary>
    [HttpGet("{projectId:guid}/pages")]
    public async Task<IActionResult> Pages(Guid projectId, CancellationToken ct)
    {
        var (owner, refusal) = await RagOwnerAsync(ct);
        if (refusal is not null) return refusal;
        if (await ownProjects.GetAsync(projectId, owner.ToString(), ct) is null)
            return StatusCode(StatusCodes.Status404NotFound, new { error = "That project is not one of yours.", code = RepurposingFailureCodes.NotFound });

        var pages = (await projects.ListProjectArtifactsAsync(projectId, ct))
            .Where(RepurposeWorkflowStarter.IsLongFormPage)
            .OrderBy(page => page.Name, StringComparer.OrdinalIgnoreCase)
            .Select(page => new { page.Id, page.Type, page.Name, WrittenAt = page.LatestVersionAtUtc ?? page.CreatedAtUtc });
        return Ok(new { pages });
    }

    private async Task<(Guid Owner, IActionResult? Refusal)> RagOwnerAsync(CancellationToken ct)
    {
        if (!Guid.TryParse(User.FindFirstValue("sub") ?? User.FindFirstValue(ClaimTypes.NameIdentifier), out var owner) || owner == Guid.Empty)
            return (Guid.Empty, Refuse(StatusCodes.Status403Forbidden, "The token's subject is not a user id.", RepurposingFailureCodes.Forbidden));
        if (!rag.Allows(owner))
            return (owner, Refuse(StatusCodes.Status403Forbidden, "The RAG library is not available to this workspace.", RepurposingFailureCodes.Forbidden));

        var tenant = await tenants.GetByOwnerAsync(owner, ct);
        if (tenant.IsSuccess) return (owner, null);
        return tenant.ErrorCode == RepurposingFailureCodes.NotFound
            ? (owner, Refuse(StatusCodes.Status403Forbidden, "Create your Geek-Social-v2 workspace first.", RepurposingFailureCodes.Forbidden))
            : (owner, Refuse(RepurposingController.StatusFor(tenant.ErrorCode), tenant.Error ?? "Your workspace could not be read.", tenant.ErrorCode));
    }

    private ObjectResult Refuse(int status, string error, string? code) => StatusCode(status, new { error, code });
}
