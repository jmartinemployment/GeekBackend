using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Social;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Workflow.Services;
using GeekAPI.Services.Workflow.Services.Export;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.ContentCreator.MultiAgent;

/// <summary>
/// Content Creator's multi-agent methods (api/geek-content-creator/agent-runs, drafts and ctas), for any client holding Content Creator's
/// scope or Geek-Social-v2's. The workspace is always the one the signed-in person owns, found from the token's subject and never taken
/// from the request, so one workspace can never name another's rows. A run writes drafts; Publishing copies a draft into a post. A
/// failure is answered with its message and its code.
/// </summary>
[ApiController]
[Route("api/geek-content-creator")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
public sealed class MultiAgentRunsController(
    IWorkspaceStore workspaces,
    IAgentRunStore runs,
    IAgentRunStepStore steps,
    IAgentRunDraftStore drafts,
    ICtaStore ctas,
    RepurposeWorkflowStarter starter,
    IOptions<CompanyProfileOptions> company,
    IAgentRunNotifier notifier,
    IMediaStaging staging) : ControllerBase
{
    // ----- Runs -----

    /// <summary>Starts a repurpose run: queued at its first step, its worker woken.</summary>
    [HttpPost("agent-runs")]
    public async Task<IActionResult> StartRun([FromBody] StartRepurposeRequest? request, CancellationToken ct)
    {
        var (workspace, owner, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await starter.StartAsync(workspace!.Id, owner, request, ct));
    }

    [HttpGet("agent-runs")]
    public async Task<IActionResult> ListRuns([FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await runs.ListAsync(workspace!.Id, limit ?? StoreLimits.DefaultListLimit, ct));
    }

    [HttpGet("agent-runs/{runId:guid}")]
    public async Task<IActionResult> GetRun(Guid runId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await runs.GetAsync(workspace!.Id, runId, ct));
    }

    /// <summary>The run's timeline in order; only the steps after <paramref name="after"/> when a page is catching up.</summary>
    [HttpGet("agent-runs/{runId:guid}/steps")]
    public async Task<IActionResult> Steps(Guid runId, [FromQuery] long? after, [FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await steps.ListAsync(workspace!.Id, runId, after, limit ?? StoreLimits.MaxListLimit, ct));
    }

    /// <summary>A run's article as it reads, rendered by <see cref="SectionHtmlRenderer"/>.</summary>
    /// <param name="Html">The body fragment, the one renderer's output; the app shows it as it is.</param>
    /// <param name="Cta">The CTA it closes on, attached as a link once the run has passed; null before that, or when it chose none.</param>
    public sealed record ArticleView(string Title, string Html, int Words, ChosenCta? Cta);

    /// <summary>
    /// The run's long-form article. 404 for a run that starts from a published page (the page is its long-form piece) and for one whose
    /// article is not written yet. A stored article that cannot be read is a fault and is not answered as missing.
    /// </summary>
    [HttpGet("agent-runs/{runId:guid}/article")]
    public async Task<IActionResult> Article(Guid runId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        var run = await runs.GetAsync(workspace!.Id, runId, ct);
        if (!run.IsSuccess) return Failure(this, run.Error, run.ErrorCode);
        if (run.Value!.RagPageId is not null)
            return Failure(this, "This run starts from a published page, which is its long-form piece; it writes no article.", StoreFailureCodes.NotFound);

        var outputs = RepurposeOutputs.From(run.Value);
        if (outputs.Article is not { } article) return Failure(this, "The article is not written yet.", StoreFailureCodes.NotFound);
        var document = outputs.Cta is { } cta ? ContentDocumentText.AppendClosingLink(article.Document, cta.Label, cta.TargetUrl) : article.Document;
        var title = string.IsNullOrWhiteSpace(article.Lede.Heading) ? run.Value.SourceTitle ?? "" : article.Lede.Heading;
        return Ok(new ArticleView(title, SectionHtmlRenderer.RenderFragment(document), ContentDocumentText.CountWords(document), outputs.Cta));
    }

    // ----- Drafts -----

    /// <summary>The workspace's drafts, newest first. Publishing's posts name the draft they were scheduled from (<c>draftId</c>).</summary>
    [HttpGet("drafts")]
    public async Task<IActionResult> ListDrafts([FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await drafts.ListAsync(workspace!.Id, limit ?? StoreLimits.DefaultListLimit, ct));
    }

    [HttpGet("drafts/{draftId:guid}")]
    public async Task<IActionResult> GetDraft(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await drafts.GetAsync(workspace!.Id, draftId, ct));
    }

    /// <summary>Edits a draft. A post already scheduled from it keeps the copy it was scheduled with.</summary>
    [HttpPatch("drafts/{draftId:guid}")]
    public async Task<IActionResult> UpdateDraft(Guid draftId, [FromBody] UpdateDraftCommand? command, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        if (command is null) return Failure(this, "A draft is required.", StoreFailureCodes.InvalidRequest);
        var updated = await drafts.UpdateAsync(workspace!.Id, draftId, command, ct);
        if (updated.IsSuccess) await notifier.DraftUpdatedAsync(workspace.Id, draftId, ct);
        return Answer(this, updated);
    }

    /// <summary>
    /// Deletes a draft and answers it as it was. 409 while a post from it is scheduled or being sent; its sent and failed posts stay.
    /// Then the staging rule runs for the draft's file; its outcome never changes this answer.
    /// </summary>
    [HttpDelete("drafts/{draftId:guid}")]
    public async Task<IActionResult> DeleteDraft(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        var deleted = await drafts.DeleteAsync(workspace!.Id, draftId, ct);
        if (deleted.IsSuccess)
        {
            await notifier.DraftRemovedAsync(workspace.Id, draftId, ct);
            if (deleted.Value!.MediaId is { } mediaId) await staging.ClearIfDoneAsync(workspace.Id, mediaId, ct);
        }

        return Answer(this, deleted);
    }

    /// <summary>
    /// A carousel draft as the PDF LinkedIn takes, made in memory by the deck renderer that the judge measured it with. 400 for a draft
    /// that is not a carousel. Slides that cannot be read are a fault and are not answered as an empty deck.
    /// </summary>
    [HttpGet("drafts/{draftId:guid}/carousel.pdf")]
    public async Task<IActionResult> CarouselPdf(Guid draftId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        var draft = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!draft.IsSuccess) return Failure(this, draft.Error, draft.ErrorCode);
        if (draft.Value!.PostType != PostTypes.CarouselPdf || draft.Value.CarouselSlides is not { ValueKind: JsonValueKind.Array } stored)
            return Failure(this, "That draft is not a carousel.", StoreFailureCodes.InvalidRequest);

        var slides = stored.Deserialize<List<CarouselSlide>>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new JsonException($"Draft {draftId}'s slides read as nothing.");
        if (slides.Count == 0) return Failure(this, "The carousel has no slides.", StoreFailureCodes.InvalidRequest);
        var title = string.IsNullOrWhiteSpace(draft.Value.Title) ? slides[0].Heading : draft.Value.Title.Trim();
        var pdf = GccLinkedInDocumentPdfRenderer.Render(CarouselDeckFitter.DeckOf(new CarouselOutput(title, slides)), company.Value);
        return File(pdf, "application/pdf", $"carousel-{draftId:N}.pdf");
    }

    // ----- CTA library -----

    [HttpGet("ctas")]
    public async Task<IActionResult> ListCtas([FromQuery] bool activeOnly, [FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await ctas.ListAsync(workspace!.Id, activeOnly, limit ?? StoreLimits.MaxListLimit, ct));
    }

    [HttpGet("ctas/{ctaId:guid}")]
    public async Task<IActionResult> GetCta(Guid ctaId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await ctas.GetAsync(workspace!.Id, ctaId, ct));
    }

    [HttpPost("ctas")]
    public async Task<IActionResult> CreateCta([FromBody] SaveCtaCommand? command, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure(this, "A CTA is required.", StoreFailureCodes.InvalidRequest) : Answer(this, await ctas.CreateAsync(workspace!.Id, command, ct));
    }

    [HttpPut("ctas/{ctaId:guid}")]
    public async Task<IActionResult> UpdateCta(Guid ctaId, [FromBody] SaveCtaCommand? command, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return command is null ? Failure(this, "A CTA is required.", StoreFailureCodes.InvalidRequest) : Answer(this, await ctas.UpdateAsync(workspace!.Id, ctaId, command, ct));
    }

    [HttpDelete("ctas/{ctaId:guid}")]
    public async Task<IActionResult> DeleteCta(Guid ctaId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await ctas.DeleteAsync(workspace!.Id, ctaId, ct));
    }
}

/// <summary>
/// The RAG owner's Content Creator projects, to start a run from (api/geek-content-creator/rag-projects). 403 for every other workspace.
/// The project reads are Content Creator's own and raise on a store fault, which <see cref="StoreFailureIsSaidAttribute"/> answers 503.
/// </summary>
[ApiController]
[Route("api/geek-content-creator/rag-projects")]
[Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
[StoreFailureIsSaid]
public sealed class MultiAgentRagProjectsController(
    IWorkspaceStore workspaces,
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
            return Failure(this, "That project is not one of yours.", StoreFailureCodes.NotFound);

        var pages = (await projects.ListProjectArtifactsAsync(projectId, ct))
            .Where(RepurposeWorkflowStarter.IsLongFormPage)
            .OrderBy(page => page.Name, StringComparer.OrdinalIgnoreCase)
            .Select(page => new { page.Id, page.Type, page.Name, WrittenAt = page.LatestVersionAtUtc ?? page.CreatedAtUtc });
        return Ok(new { pages });
    }

    private async Task<(Guid Owner, IActionResult? Refusal)> RagOwnerAsync(CancellationToken ct)
    {
        if (OwnerId(User) is not { } owner)
            return (Guid.Empty, Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden));
        if (!rag.Allows(owner))
            return (owner, Failure(this, "The RAG library is not available to this workspace.", StoreFailureCodes.Forbidden));

        var (_, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        return (owner, refusal);
    }
}
