using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// What the app sends to start a run. Exactly the source its type names; a page only for an indexed project. <see cref="Counts"/> is
/// each short kind ticked with its count, <see cref="Places"/> where they go, <see cref="LinkPageId"/> the published page the short
/// pieces link to ("Short pieces link to") when the run does not start from a page, and <see cref="CtaId"/> the CTA the ads point to
/// (plans/screens.md, Stage 2 item 1).
/// </summary>
public sealed record StartRepurposeRequest(
    string? SourceType,
    Guid? RagProjectId,
    string? RagAngle,
    Guid? RagPageId,
    Guid? SourceMediaId,
    string? SourceText,
    string? SourceTitle,
    IReadOnlyDictionary<string, int>? Counts = null,
    IReadOnlyList<string>? Places = null,
    Guid? LinkPageId = null,
    Guid? CtaId = null,
    Guid? SiteRunId = null,
    Guid? SitePageId = null);

/// <summary>
/// Starts a run for the signed-in person's workspace, after every check that can be made before a row exists, so a run that cannot
/// succeed is refused here rather than failing later in the worker:
/// <list type="bullet">
/// <item>the media server is set up. Every run ends by putting its carousel's PDF there (<see cref="CarouselPdfs"/>, at planner
/// insertion), so a run started without it would spend every agent's work and then fail at its last step with no drafts;</item>
/// <item>the source type is one whose whole run is built and tested from end to end, by the house practice that a new type gets a
/// whole-run test before its gate opens;</item>
/// <item>a video is one of the workspace's own uploads on the media server, an upload and not a clip cut from one, and its record in
/// the Media Library says it is a video (staging holds images and PDFs too); with no title given, the run is called by the file's
/// name;</item>
/// <item>an indexed project is RAG, which only the RAG owner's workspace (<see cref="RepurposingRagAccess"/>) and the demo account's
/// may use;</item>
/// <item>the project is the person's own (<see cref="IGccOwnProjectRepository"/>; another person's answers not found, as one that
/// does not exist does), and its Content Creator brief is finished (<see cref="ProjectBrief.FinishOf"/>, the unfinished fields named);</item>
/// <item>a page to start from is one of the project's own long-form pages, and the crawl of the person's site holds the one page
/// that is it, so the short pieces have an address to point to (<see cref="IContentPageAddress"/>, v1's, re-used in place);</item>
/// <item>what the run makes and where it goes (<see cref="RunPieces.Check"/>): each count 1 to 10, Short videos 3 to 5 and only from a
/// video, at least one short piece, every ticked kind going to a ticked place and every ticked place taking a ticked kind; graphics only
/// when the image provider is set, and only from a project unless the workspace is the RAG owner's, whose own logo they carry; a page the
/// short pieces link to only on a project run that does not start from a page, and one of the project's published long-form pages; and
/// graphics sent to Meta ads or Google ads with an active CTA of the workspace's for the ads.</item>
/// </list>
/// Then the row is written, the worker is woken and the app is told.
/// </summary>
public sealed class RepurposeWorkflowStarter(
    IAgentRunStore workflows,
    RepurposingRagAccess rag,
    IWorkspaceLogoStore logos,
    RepurposingAgentSettings agents,
    IGccOwnProjectRepository ownProjects,
    HttpGccRepository projects,
    IContentPageAddress addresses,
    IVpsMediaClient media,
    IStagedMediaStore staged,
    ICtaStore ctas,
    RepurposingMediaSettings mediaServer,
    RepurposingImageSettings images,
    RepurposeWorkQueue queue,
    IAgentRunNotifier notifier,
    ILogger<RepurposeWorkflowStarter> logger,
    SitePages? sitePages = null)
{
    /// <summary>The source types whose whole run is built and tested.</summary>
    public static readonly IReadOnlySet<string> OpenSourceTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        AgentRunSourceTypes.RagProject,
        AgentRunSourceTypes.Text,
        AgentRunSourceTypes.Video,
    };

    /// <param name="demo">Whether the workspace is the demo account's (<c>Workspace.Demo</c>), which may start project runs.</param>
    public async Task<Result<AgentRun>> StartAsync(Guid workspaceId, Guid ownerUserId, bool demo, StartRepurposeRequest? request, CancellationToken ct)
    {
        if (agents.Provider is null) return Result<AgentRun>.Failure(agents.Unconfigured, StoreFailureCodes.NotConfigured);
        if (!mediaServer.Configured) return Result<AgentRun>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (request is null) return Invalid("A run is required.");
        if (string.IsNullOrWhiteSpace(request.SourceType) || !AgentRunSourceTypes.All.Contains(request.SourceType))
            return Invalid($"The source type is one of {string.Join(", ", AgentRunSourceTypes.All)}.");
        if (!OpenSourceTypes.Contains(request.SourceType))
            return Invalid($"A {request.SourceType} run is not open yet.");

        var (pieces, refusal) = RunPieces.Check(request.SourceType, request.Counts, request.Places, request.LinkPageId, request.CtaId);
        if (pieces is null) return Invalid(refusal!);
        if (pieces.Makes(AgentRunPieceKinds.Graphic))
        {
            if (images.Provider is null) return Result<AgentRun>.Failure(images.Unconfigured, StoreFailureCodes.NotConfigured);
            // Every Ad carries the workspace's white logo, chosen in Media Library settings (Step 2a, Phase D): refused here, before
            // anything is written or paid for, rather than at the drawing.
            var chosen = await logos.ListLogosAsync(workspaceId, ct).ConfigureAwait(false);
            if (!chosen.IsSuccess) return Result<AgentRun>.Failure($"Your logos could not be read: {chosen.Error}", chosen.ErrorCode);
            if (!chosen.Value!.Any(logo => logo.Colour == WorkspaceLogoColours.White))
                return Invalid("Ads carry your white logo, and none is chosen. Choose it in Media Library settings, then write the pieces again.");
        }
        // A page of the person's site (Step 2c): only on a project, instead of a Content Creator page or a page to link to.
        var fromSitePage = request.SitePageId is not null || request.SiteRunId is not null;
        if (fromSitePage)
        {
            if (request.SourceType != AgentRunSourceTypes.RagProject)
                return Invalid("sitePageId is for a run from a project: it names a page of the project's site from its newest crawl.");
            if (request.SitePageId is not { } sitePage || sitePage == Guid.Empty || request.SiteRunId is not { } siteRun || siteRun == Guid.Empty)
                return Invalid("A page of your site is named by sitePageId and the crawl it is in, siteRunId; both are required.");
            if (request.RagPageId is not null || pieces.LinkPageId is not null)
                return Invalid("A run from a page of your site starts from that page and links to it: give no ragPageId or linkPageId with it.");
        }

        if (pieces.LinkPageId is not null)
        {
            if (request.SourceType != AgentRunSourceTypes.RagProject)
                return Invalid("linkPageId is for a run from a project: it names the project's published page the short pieces link to.");
            if (request.RagPageId is not null)
                return Invalid("linkPageId is not given when the run starts from a page: its short pieces link to that page.");
        }

        var title = request.SourceTitle;
        var sourceText = request.SourceText;
        if (request.SourceType == AgentRunSourceTypes.Video)
        {
            if (request.SourceMediaId is not { } mediaId || mediaId == Guid.Empty) return Invalid("A video is required.");
            var listed = await media.ListAsync(workspaceId, ct).ConfigureAwait(false);
            if (!listed.IsSuccess)
            {
                var error = listed.Error ?? "The media server could not be read.";
                return listed.ErrorCode is { } code ? Result<AgentRun>.Failure(error, code) : Result<AgentRun>.Failure(error);
            }
            var upload = listed.Value!.Media.FirstOrDefault(m => m.MediaId == mediaId && m.Kind == MediaKinds.Source);
            if (upload is null)
                return Result<AgentRun>.Failure("That video is not one of this workspace's uploads.", StoreFailureCodes.NotFound);

            // Staging holds images and PDFs as well as videos: only a file recorded as a video is transcribed and cut.
            var file = await staged.GetAsync(workspaceId, mediaId, ct).ConfigureAwait(false);
            if (!file.IsSuccess && file.ErrorCode != StoreFailureCodes.NotFound)
                return Result<AgentRun>.Failure(file.Error ?? "The file's record could not be read.", file.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
            if (!file.IsSuccess)
                return Invalid("That file is not a video: GeekAPI has no record of it as one, so a video run cannot start from it.");
            if (file.Value!.Kind != MediaFileKinds.Video)
                return Invalid($"That file is not a video: it is recorded as {(file.Value.Kind == MediaFileKinds.Image ? "an image" : "a PDF")}, so a video run cannot start from it.");
            if (string.IsNullOrWhiteSpace(title)) title = upload.Name;
        }

        if (request.SourceType == AgentRunSourceTypes.RagProject)
        {
            if (!rag.Allows(ownerUserId) && !demo)
                return Result<AgentRun>.Failure("The RAG library is not available to this workspace.", StoreFailureCodes.Forbidden);
            if (request.RagProjectId is not { } projectId || projectId == Guid.Empty)
                return Invalid("An indexed project is required.");

            var checkedProject = await CheckProjectAsync(ownerUserId, projectId, request.RagPageId ?? pieces.LinkPageId, request.RagPageId is null ? "linkPageId" : null, ct)
                .ConfigureAwait(false);
            if (checkedProject is not null) return checkedProject;

            if (fromSitePage)
            {
                if (sitePages is null) return Result<AgentRun>.Failure("The pages of your site cannot be read here.", StoreFailureCodes.NotConfigured);
                var page = await sitePages.ReadAsync(rag.ViewerOf(ownerUserId), projectId, request.SiteRunId!.Value, request.SitePageId!.Value, ct).ConfigureAwait(false);
                if (!page.IsSuccess) return Result<AgentRun>.Failure(page.Error!, AddressFailureCode(page.ErrorCode));
                if (PostLinks.Problem(page.Value!.Url) is { } problem) return Invalid($"The page's address, {page.Value.Url}, cannot be a piece's link: {problem}");
                sourceText = page.Value.Text;
                title = page.Value.Title;
                pieces = pieces with { LinkUrl = page.Value.Url };
            }
        }

        if (pieces.CtaId is { } ctaId)
        {
            var cta = await ctas.GetAsync(workspaceId, ctaId, ct).ConfigureAwait(false);
            if (!cta.IsSuccess)
            {
                return cta.ErrorCode == StoreFailureCodes.NotFound
                    ? Result<AgentRun>.Failure("ctaId is not one of this workspace's CTAs.", StoreFailureCodes.NotFound)
                    : Result<AgentRun>.Failure(cta.Error ?? "The CTA library could not be read.", cta.ErrorCode ?? StoreFailureCodes.StoreUnavailable);
            }
            if (!cta.Value!.IsActive) return Invalid($"ctaId names \"{cta.Value.Label}\", which is not active. Choose an active CTA for the ads.");
        }

        var created = await workflows.CreateAsync(workspaceId, new CreateAgentRunCommand(
            AgentRunMethods.Repurpose,
            request.SourceType,
            request.RagProjectId,
            request.RagAngle,
            request.SourceMediaId,
            sourceText,
            title,
            request.RagPageId,
            pieces.ToJson()), ct).ConfigureAwait(false);
        if (!created.IsSuccess) return created;

        var workflow = created.Value!;
        if (!queue.Wake(workflow.Id))
            logger.LogError("Workflow {RunId} was stored but the worker could not be woken (shutting down); the next start claims it.", workflow.Id);
        await notifier.RunProgressAsync(workspaceId, workflow.Id, workflow.Status, workflow.CurrentStep, null, ct).ConfigureAwait(false);
        return created;
    }

    /// <summary>
    /// Null when the project, and the page when one is named, may be used; otherwise the refusal. <paramref name="field"/> names the page
    /// when it is the one the short pieces link to (linkPageId), not the one the run starts from.
    /// </summary>
    private async Task<Result<AgentRun>?> CheckProjectAsync(Guid ownerUserId, Guid projectId, Guid? pageId, string? field, CancellationToken ct)
    {
        var userId = ownerUserId.ToString();
        string pageName;
        try
        {
            if (await ownProjects.GetAsync(projectId, rag.ViewerOf(ownerUserId), ct).ConfigureAwait(false) is not { } project)
                return Result<AgentRun>.Failure("That project is not one of yours.", StoreFailureCodes.NotFound);
            // Every piece is written from the project's Content Creator brief, so a run from an unfinished one is refused by Generate's own rule.
            if (ProjectBrief.FinishOf(project.BriefJson).Refusal is { } unfinished) return Invalid(unfinished);
            if (pageId is null) return null;
            if (pageId == Guid.Empty) return Invalid(field is null ? "A page id cannot be empty." : $"{field} cannot be empty.");

            // The project's list, not the one-artifact read: the list raises when GeekRepository fails, so a fault is never read as "no such page".
            var page = (await projects.ListProjectArtifactsAsync(projectId, ct).ConfigureAwait(false)).FirstOrDefault(a => a.Id == pageId.Value);
            if (page is null || page.ProjectId != projectId || !IsLongFormPage(page))
                return Result<AgentRun>.Failure(field is null
                    ? "That page is not one of this project's long-form pages."
                    : $"{field} is not one of this project's long-form pages.", StoreFailureCodes.NotFound);
            pageName = page.Name;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Content Creator could not be read to check project {ProjectId}.", projectId);
            return Result<AgentRun>.Failure(
                "Your Content Creator projects could not be read just now. Nothing was started.", StoreFailureCodes.StoreUnavailable);
        }

        var address = await addresses.OfAsync(rag.ViewerOf(ownerUserId), projectId, pageId.Value, ct).ConfigureAwait(false);
        if (!address.IsSuccess) return Result<AgentRun>.Failure(AddressFailure(address.Error), AddressFailureCode(address.ErrorCode));
        if (address.Value is null)
            return Invalid(NoAddress(pageName, await addresses.CrawledAtAsync(rag.ViewerOf(ownerUserId), projectId, ct).ConfigureAwait(false)));
        return null;
    }

    /// <summary>
    /// Why a page has no address to link to: the crawl of the person's site holds no one page that is it. A start from the page, or one
    /// whose short pieces link to it, is refused with this; GET rag-projects/{id}/pages answers it beside the page, so New run says it
    /// before a start is refused.
    /// </summary>
    public static string NoAddress(string pageName, DateTimeOffset? crawledAt = null) =>
        $"The newest crawl of your site{(crawledAt is { } at ? $" (made {at.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture)})" : "")} "
        + $"holds no one page that is \"{pageName}\", so the short pieces would have nothing to link to. "
        + "Once the page is published and the site is crawled again, write the pieces again.";

    /// <summary>A failed address lookup's own sentence, or one that says it failed when it gave none.</summary>
    public static string AddressFailure(string? error) => error ?? "Where the page is published could not be found.";

    /// <summary>
    /// A failed address lookup's code (<see cref="IContentPageAddress"/> answers GeekSocial's) in the store's vocabulary: not found and an
    /// invalid request keep their meaning; anything else is the store being unavailable, never a success.
    /// </summary>
    public static string AddressFailureCode(string? code) => code switch
    {
        SocialFailureCodes.NotFound => StoreFailureCodes.NotFound,
        SocialFailureCodes.InvalidRequest => StoreFailureCodes.InvalidRequest,
        _ => StoreFailureCodes.StoreUnavailable,
    };

    /// <summary>A page a run may start from: a top-level page of a type Content Creator's own Repurpose writes from.</summary>
    public static bool IsLongFormPage(GccArtifactDto artifact) =>
        artifact.ParentArtifactId is null && GccRepurpose.IsSourceType(artifact.Type);

    private static Result<AgentRun> Invalid(string message) =>
        Result<AgentRun>.Failure(message, StoreFailureCodes.InvalidRequest);
}
