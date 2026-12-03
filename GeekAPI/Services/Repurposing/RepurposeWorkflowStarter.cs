using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Repurposing.Media;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Repurposing;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Repurposing;

/// <summary>What the app sends to start a run. Exactly the source its type names; a page only for an indexed project.</summary>
public sealed record StartRepurposeRequest(
    string? SourceType,
    Guid? RagProjectId,
    string? RagAngle,
    Guid? RagPageId,
    Guid? SourceMediaId,
    string? SourceText,
    string? SourceTitle);

/// <summary>
/// Starts a run for the signed-in person's tenant, after every check that can be made before a row exists, so a run that cannot
/// succeed is refused here rather than failing later in the worker:
/// <list type="bullet">
/// <item>the source type is one whose whole run is built and tested from end to end, by the house practice that a new type gets a
/// whole-run test before its gate opens;</item>
/// <item>a video is one of the tenant's own uploads on the media server, an upload and not a clip cut from one; with no title given,
/// the run is called by the file's name;</item>
/// <item>an indexed project is RAG, which only the RAG owner's tenant may use (<see cref="RepurposingRagAccess"/>);</item>
/// <item>the project is the person's own (<see cref="IGccOwnProjectRepository"/>; another person's answers not found, as one that
/// does not exist does);</item>
/// <item>a page to start from is one of the project's own long-form pages, and the crawl of the person's site holds the one page
/// that is it, so the short pieces have an address to point to (<see cref="IContentPageAddress"/>, v1's, re-used in place).</item>
/// </list>
/// Then the row is written, the worker is woken and the app is told.
/// </summary>
public sealed class RepurposeWorkflowStarter(
    IRepurposeWorkflowStore workflows,
    RepurposingRagAccess rag,
    RepurposingAgentSettings agents,
    IGccOwnProjectRepository ownProjects,
    HttpGccRepository projects,
    IContentPageAddress addresses,
    IVpsMediaClient media,
    RepurposeWorkQueue queue,
    IRepurposeProgressNotifier notifier,
    ILogger<RepurposeWorkflowStarter> logger)
{
    /// <summary>The source types whose whole run is built and tested.</summary>
    public static readonly IReadOnlySet<string> OpenSourceTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        RepurposeSourceTypes.RagProject,
        RepurposeSourceTypes.Text,
        RepurposeSourceTypes.Video,
    };

    public async Task<Result<RepurposeWorkflow>> StartAsync(Guid tenantId, Guid ownerUserId, StartRepurposeRequest? request, CancellationToken ct)
    {
        if (agents.Provider is null) return Result<RepurposeWorkflow>.Failure(agents.Unconfigured, RepurposingFailureCodes.NotConfigured);
        if (request is null) return Invalid("A run is required.");
        if (string.IsNullOrWhiteSpace(request.SourceType) || !RepurposeSourceTypes.All.Contains(request.SourceType))
            return Invalid($"The source type is one of {string.Join(", ", RepurposeSourceTypes.All)}.");
        if (!OpenSourceTypes.Contains(request.SourceType))
            return Invalid($"A {request.SourceType} run is not open yet.");

        var title = request.SourceTitle;
        if (request.SourceType == RepurposeSourceTypes.Video)
        {
            if (request.SourceMediaId is not { } mediaId || mediaId == Guid.Empty) return Invalid("A video is required.");
            var listed = await media.ListAsync(tenantId, ct).ConfigureAwait(false);
            if (!listed.IsSuccess)
            {
                var error = listed.Error ?? "The media server could not be read.";
                return listed.ErrorCode is { } code ? Result<RepurposeWorkflow>.Failure(error, code) : Result<RepurposeWorkflow>.Failure(error);
            }
            var upload = listed.Value!.Media.FirstOrDefault(m => m.MediaId == mediaId && m.Kind == MediaKinds.Source);
            if (upload is null)
                return Result<RepurposeWorkflow>.Failure("That video is not one of this workspace's uploads.", RepurposingFailureCodes.NotFound);
            if (string.IsNullOrWhiteSpace(title)) title = upload.Name;
        }

        if (request.SourceType == RepurposeSourceTypes.RagProject)
        {
            if (!rag.Allows(ownerUserId))
                return Result<RepurposeWorkflow>.Failure("The RAG library is not available to this workspace.", RepurposingFailureCodes.Forbidden);
            if (request.RagProjectId is not { } projectId || projectId == Guid.Empty)
                return Invalid("An indexed project is required.");

            var checkedProject = await CheckProjectAsync(ownerUserId, projectId, request.RagPageId, ct).ConfigureAwait(false);
            if (checkedProject is not null) return checkedProject;
        }

        var created = await workflows.CreateAsync(tenantId, new CreateRepurposeWorkflowCommand(
            request.SourceType,
            request.RagProjectId,
            request.RagAngle,
            request.SourceMediaId,
            request.SourceText,
            title,
            request.RagPageId), ct).ConfigureAwait(false);
        if (!created.IsSuccess) return created;

        var workflow = created.Value!;
        if (!queue.Wake(workflow.Id))
            logger.LogError("Workflow {WorkflowId} was stored but the worker could not be woken (shutting down); the next start claims it.", workflow.Id);
        await notifier.WorkflowProgressAsync(tenantId, workflow.Id, workflow.Status, workflow.CurrentStep, null, ct).ConfigureAwait(false);
        return created;
    }

    /// <summary>Null when the project, and the page when one is named, may be used; otherwise the refusal.</summary>
    private async Task<Result<RepurposeWorkflow>?> CheckProjectAsync(Guid ownerUserId, Guid projectId, Guid? pageId, CancellationToken ct)
    {
        var userId = ownerUserId.ToString();
        string pageName;
        try
        {
            if (await ownProjects.GetAsync(projectId, userId, ct).ConfigureAwait(false) is null)
                return Result<RepurposeWorkflow>.Failure("That project is not one of yours.", RepurposingFailureCodes.NotFound);
            if (pageId is null) return null;
            if (pageId == Guid.Empty) return Invalid("A page id cannot be empty.");

            // The project's list, not the one-artifact read: the list raises when GeekRepository fails, so a fault is never read as "no such page".
            var page = (await projects.ListProjectArtifactsAsync(projectId, ct).ConfigureAwait(false)).FirstOrDefault(a => a.Id == pageId.Value);
            if (page is null || page.ProjectId != projectId || !IsLongFormPage(page))
                return Result<RepurposeWorkflow>.Failure("That page is not one of this project's long-form pages.", RepurposingFailureCodes.NotFound);
            pageName = page.Name;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Content Creator could not be read to check project {ProjectId}.", projectId);
            return Result<RepurposeWorkflow>.Failure(
                "Your Content Creator projects could not be read just now. Nothing was started.", RepurposingFailureCodes.StoreUnavailable);
        }

        var address = await addresses.OfAsync(userId, projectId, pageId.Value, ct).ConfigureAwait(false);
        if (!address.IsSuccess)
        {
            return Result<RepurposeWorkflow>.Failure(address.Error ?? "Where the page is published could not be found.", address.ErrorCode switch
            {
                SocialFailureCodes.NotFound => RepurposingFailureCodes.NotFound,
                SocialFailureCodes.InvalidRequest => RepurposingFailureCodes.InvalidRequest,
                _ => RepurposingFailureCodes.StoreUnavailable,
            });
        }
        if (address.Value is null)
        {
            return Invalid($"The crawl of your site holds no one page that is \"{pageName}\", so the short pieces would have nothing to link to. "
                + "Crawl the site again once the page is published, then start the run.");
        }
        return null;
    }

    /// <summary>A page a run may start from: a top-level page of a type Content Creator's own Repurpose writes from.</summary>
    public static bool IsLongFormPage(GccArtifactDto artifact) =>
        artifact.ParentArtifactId is null && GccRepurpose.IsSourceType(artifact.Type);

    private static Result<RepurposeWorkflow> Invalid(string message) =>
        Result<RepurposeWorkflow>.Failure(message, RepurposingFailureCodes.InvalidRequest);
}
