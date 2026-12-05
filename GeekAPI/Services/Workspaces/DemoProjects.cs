using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Workspaces;

/// <summary>
/// The first part of the demo's data (Geek-Social-v2 plans/screens.md, "The demo's data", item 1): each of the RAG owner's live Content
/// Creator projects, copied into the demo's account under clients the demo owns. A person sees the projects under the clients they own
/// (<see cref="GccViewer"/>), so the demo's copy is the demo's because its client is, and the RAG owner's projects stay out of the demo's
/// sight. Nothing of the RAG owner's is ever written: their clients and projects are only read, and every write names one of the demo's.
/// <list type="bullet">
/// <item><b>The client</b>: for each of the RAG owner's clients a project is copied from, one client owned by the demo, made by the
/// demo with everything the source client carries except its publish target, so nothing the demo does can publish to the RAG owner's
/// site. Found again by its <b>natural key, the demo as owner and the client's name</b> (trimmed, ignoring case, as Content Creator
/// compares names), which is unique among one person's clients. Two of the RAG owner's clients of one name (one ownerless and one
/// their own) share the one demo client.</item>
/// <item><b>The project</b>: everything its row carries that a project is made with (name, code, description, site and the site's crawl
/// run, department, partners, competitors, start and due dates, hours, budget), under the demo's client, then its status (with its
/// finish date), then its brief and keyword as one brief save by the demo. Found again by its <b>natural key, the project's name and
/// site address</b> (as stored, compared exactly), among the demo's live projects under that client. Two of the RAG owner's with one key
/// under clients of one name, or two of the demo's matching one, cannot be told apart and fail the copy. It is made with an idempotency
/// key derived from the demo and the source project (<see cref="CopyKey"/>), so a second making of the same copy returns the first
/// instead of a double.</item>
/// <item><b>Its create</b>: the copy of the source project's backing create (the one its pages are stored under, and where research and
/// the site section are kept), made under the copy once, when the copy has none.</item>
/// <item><b>Its long-form pages</b> (<see cref="RepurposeWorkflowStarter.IsLongFormPage"/>) with their written text: the latest version's
/// body and metadata, saved to the copy in one write (the store's own all-or-nothing save of pages, which neither deletes a page nor calls
/// a model). A page is found again by its <b>natural key, its type and name</b>, compared as the store compares them (trimmed, ignoring
/// case), among the copy's pages that hold text. The text is the same, so <c>ContentPageAddress</c> finds each copied page's address in the
/// same crawl. A page with no written text has nothing to copy and is not one of them.</item>
/// </list>
/// Anything Content Creator cannot answer stops the copy with its reason; nothing is guessed.
/// </summary>
public sealed class DemoProjects(
    IGccOwnProjectRepository own, RepurposingRagAccess rag, HttpGccRepository projects, ILogger<DemoProjects> logger)
{
    /// <summary>The number of projects made by this call, or why the copy stopped.</summary>
    public async Task<Result<int>> CopyAsync(Guid ragOwner, Guid demoOwner, CancellationToken ct)
    {
        try
        {
            return await CopyAllAsync(ragOwner, demoOwner, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException
                                   || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Content Creator could not be read or written while the demo's projects were copied.");
            return Result<int>.Failure(
                $"Content Creator could not be read or written just now ({ex.GetType().Name}: {ex.Message}).", StoreFailureCodes.StoreUnavailable);
        }
    }

    /// <summary>
    /// The idempotency key the copy of <paramref name="sourceProject"/> is made with: the same for the same demo and source every time, so
    /// GeekRepository answers a repeat with the copy it already made.
    /// </summary>
    public static Guid CopyKey(Guid demoOwner, Guid sourceProject) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"geek-demo-copy:{demoOwner:D}:{sourceProject:D}")).AsSpan(0, 16));

    /// <summary>A project's natural key: its name and its site's address, as stored.</summary>
    public static (string Name, string Site) KeyOf(GccProjectDto project) => (project.Name.Trim(), project.SiteUrl?.Trim() ?? "");

    /// <summary>A client's natural key among one person's clients: its name, trimmed, ignoring case as Content Creator compares names.</summary>
    public static string ClientKeyOf(GccClientDto client) => client.Name.Trim().ToLowerInvariant();

    /// <summary>A page's natural key: its type and its name, trimmed, compared ignoring case as the store compares them.</summary>
    public static string PageKeyOf(GccArtifactDto page) => $"{page.Type.Trim()}\u001f{page.Name.Trim()}";

    private async Task<Result<int>> CopyAllAsync(Guid ragOwner, Guid demoOwner, CancellationToken ct)
    {
        var theirViewer = rag.ViewerOf(ragOwner);
        var ourViewer = rag.ViewerOf(demoOwner);
        var theirs = await own.ListAsync(theirViewer, ct).ConfigureAwait(false);
        var ours = await own.ListAsync(ourViewer, ct).ConfigureAwait(false);

        var sources = new List<GccProjectDto>();
        foreach (var listed in theirs)
        {
            if (await own.GetAsync(listed.Id, theirViewer, ct).ConfigureAwait(false) is not { } project)
                return Changed<int>($"The RAG owner's project \"{listed.Name}\" was listed and then could not be read.");
            sources.Add(project);
        }

        var copies = new List<GccProjectDto>();
        foreach (var listed in ours)
        {
            if (await own.GetAsync(listed.Id, ourViewer, ct).ConfigureAwait(false) is not { } project)
                return Changed<int>($"The demo's project \"{listed.Name}\" was listed and then could not be read.");
            copies.Add(project);
        }

        var sourceClients = new Dictionary<Guid, GccClientDto>();
        foreach (var source in sources.Where(s => !sourceClients.ContainsKey(s.ClientId)))
        {
            if (await projects.GetClientByIdAsync(source.ClientId, ct).ConfigureAwait(false) is not { } client)
                return Changed<int>($"The client of the RAG owner's project \"{source.Name}\" could not be read.");
            sourceClients[source.ClientId] = client;
        }

        if (sources.GroupBy(s => (Client: ClientKeyOf(sourceClients[s.ClientId]), Project: KeyOf(s))).FirstOrDefault(g => g.Count() > 1) is { } twice)
            return Result<int>.Failure(
                $"{twice.Count()} of the RAG owner's projects are named \"{twice.Key.Project.Name}\" on {SiteOf(twice.Key.Project.Site)} under clients "
                + $"named \"{sourceClients[twice.First().ClientId].Name.Trim()}\". The demo's copy finds a project by its client's name, its name and its "
                + "site, so it cannot tell them apart. Rename one of them.", StoreFailureCodes.Conflict);

        var demoClients = new Dictionary<string, GccClientDto>(StringComparer.Ordinal);
        var made = 0;
        foreach (var source in sources)
        {
            var sourceClient = sourceClients[source.ClientId];
            var clientKey = ClientKeyOf(sourceClient);
            if (!demoClients.TryGetValue(clientKey, out var demoClient))
            {
                var found = await DemoClientAsync(sourceClient, ourViewer, ct).ConfigureAwait(false);
                if (!found.IsSuccess) return Result<int>.Failure(found.Error!, found.ErrorCode!);
                demoClient = demoClients[clientKey] = found.Value!;
            }

            var key = KeyOf(source);
            var matching = copies.Where(c => c.ClientId == demoClient.Id && KeyOf(c) == key).ToList();
            if (matching.Count > 1)
                return Result<int>.Failure(
                    $"The demo has {matching.Count} projects named \"{key.Name}\" on {SiteOf(key.Site)} under its client \"{demoClient.Name}\", so it "
                    + "cannot tell which is the copy of the RAG owner's. Delete all but one of them.", StoreFailureCodes.Conflict);

            var copy = matching.SingleOrDefault();
            if (copy is null)
            {
                var created = await projects.CreateProjectAsync(CopyOf(source, demoClient.Id, demoOwner), ct).ConfigureAwait(false);
                if (created.Conflict || created.Project is null)
                    return Result<int>.Failure(
                        $"Content Creator refused the copy of \"{source.Name}\": the demo's client \"{demoClient.Name}\" already has a project with its "
                        + $"code ({source.Code ?? "none"}), or its key belongs to another client's project.", StoreFailureCodes.Conflict);
                copy = created.Project;
                made++;
            }

            var finished = await FinishAsync(source, copy, demoOwner, ct).ConfigureAwait(false);
            if (!finished.IsSuccess) return finished;
        }

        return Result<int>.Success(made);
    }

    /// <summary>
    /// The demo's client copying <paramref name="source"/>: the one the demo already owns by that name, or one made now. Two of that name
    /// cannot be told apart and fail the copy.
    /// </summary>
    private async Task<Result<GccClientDto>> DemoClientAsync(GccClientDto source, GccViewer demo, CancellationToken ct)
    {
        var named = await projects.NamedClientsAsync(source.Name.Trim(), demo, ct).ConfigureAwait(false);
        if (named.Count > 1)
            return Result<GccClientDto>.Failure(
                $"The demo has {named.Count} clients named \"{source.Name.Trim()}\", so it cannot tell which is the copy of the RAG owner's. Delete all "
                + "but one of them.", StoreFailureCodes.Conflict);
        if (named.Count == 1) return Result<GccClientDto>.Success(named[0]);

        var written = await projects.CreateClientAsync(ClientCopyOf(source), demo, ct).ConfigureAwait(false);
        if (written.Client is { } client)
        {
            logger.LogInformation("The demo's client {ClientId} was made as the copy of client {SourceId}.", client.Id, source.Id);
            return Result<GccClientDto>.Success(client);
        }
        return written.Refusal is { } refusal
            ? Changed<GccClientDto>($"Content Creator refused the demo's copy of the client \"{source.Name.Trim()}\": {refusal}")
            : Result<GccClientDto>.Failure(
                $"Content Creator answered the making of the demo's copy of the client \"{source.Name.Trim()}\" with not found.",
                StoreFailureCodes.StoreUnavailable);
    }

    /// <summary>The client as the demo makes it: everything the source carries except its publish target, which stays the RAG owner's alone.</summary>
    private static CreateGccClientCommand ClientCopyOf(GccClientDto source) =>
        new(
            source.Name.Trim(),
            source.ContactName,
            source.ContactEmail,
            source.BillingEmail,
            source.PaymentTermsDays,
            source.Currency,
            source.Notes,
            source.ContactPhone,
            source.BillingContactName,
            source.ContactAddress,
            source.BillingAddress,
            source.Rate,
            source.TaxId,
            source.PoReference,
            PublishTarget: null);

    /// <summary>The project as the demo makes it: the source's row, code included, under the demo's client.</summary>
    private static CreateGccProjectCommand CopyOf(GccProjectDto source, Guid demoClient, Guid demoOwner) =>
        new(
            demoClient,
            CopyKey(demoOwner, source.Id),
            source.Name,
            demoOwner.ToString(),
            source.StartDate,
            source.Code,
            source.Description,
            source.SiteUrl,
            source.ProjectSiteRunId,
            source.Department,
            source.PartnerUrls,
            source.CompetitorUrls,
            source.DueDate,
            source.EstimatedHours,
            source.Budget,
            source.BudgetCurrency);

    /// <summary>The copy's status, brief and pages, each written only where the copy does not already hold the source's.</summary>
    private async Task<Result<int>> FinishAsync(GccProjectDto source, GccProjectDto copy, Guid demoOwner, CancellationToken ct)
    {
        var actor = demoOwner.ToString();
        if (copy.Status != source.Status)
        {
            var moved = await projects.ChangeProjectStatusAsync(new ChangeGccProjectStatusCommand(
                copy.Id, actor, source.Status, source.Status == GccProjectStatuses.Finished ? source.FinishedDate : null), ct).ConfigureAwait(false);
            if (moved.NotFound || moved.Stale || moved.Project is null)
                return Changed<int>($"The copy of \"{source.Name}\" changed while its status was copied.");
            copy = moved.Project;
        }

        if ((source.BriefJson is not null || source.Topic is not null) && (copy.BriefJson != source.BriefJson || copy.Topic != source.Topic))
        {
            var saved = await projects.SaveProjectBriefAsync(
                new SaveGccProjectBriefCommand(copy.Id, actor, source.BriefJson, source.Topic, copy.Version), ct).ConfigureAwait(false);
            if (saved.NotFound || saved.Stale || saved.Project is null)
                return Changed<int>($"The copy of \"{source.Name}\" changed while its brief was copied.");
            copy = saved.Project;
        }

        return await PagesAsync(source, copy, demoOwner, ct).ConfigureAwait(false);
    }

    /// <summary>The copy's create and the source's long-form pages the copy does not hold with text yet, saved in one write.</summary>
    private async Task<Result<int>> PagesAsync(GccProjectDto source, GccProjectDto copy, Guid demoOwner, CancellationToken ct)
    {
        var backing = await projects.GetProjectBackingCreateAsync(source.Id, ct).ConfigureAwait(false);
        var pages = (await projects.ListProjectArtifactsAsync(source.Id, ct).ConfigureAwait(false))
            .Where(page => page.ProjectId == source.Id && RepurposeWorkflowStarter.IsLongFormPage(page) && page.LatestVersionNumber is not null)
            .ToList();
        if (backing is null)
        {
            return pages.Count == 0
                ? Result<int>.Success(0)
                : Result<int>.Failure(
                    $"\"{source.Name}\" has long-form pages but no create they are stored under, so they have nowhere to be copied to.",
                    StoreFailureCodes.Conflict);
        }

        var copyBacking = await projects.GetProjectBackingCreateAsync(copy.Id, ct).ConfigureAwait(false)
            ?? await projects.CreateCreateAsync(new CreateGccCreateCommand(
                copy.ClientId,
                demoOwner,
                backing.StartingContentType,
                backing.Topic,
                backing.Notes,
                backing.ProjectSiteRunId,
                backing.SiteSectionJson,
                backing.BriefJson,
                backing.ResearchJson,
                backing.Department,
                copy.Id), ct).ConfigureAwait(false);

        var held = (await projects.ListProjectArtifactsAsync(copy.Id, ct).ConfigureAwait(false))
            .Where(page => page.ParentArtifactId is null && page.LatestVersionNumber is not null)
            .Select(PageKeyOf)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var pieces = new List<GccGeneratedPiece>();
        foreach (var page in pages.Where(p => !held.Contains(PageKeyOf(p))))
        {
            var written = (await projects.ListVersionsAsync(page.Id, ct).ConfigureAwait(false)).FirstOrDefault();
            if (written is null)
                return Changed<int>($"The {page.Type.Trim()} \"{page.Name.Trim()}\" of \"{source.Name}\" lost its text while it was copied.");
            pieces.Add(new GccGeneratedPiece(page.Type.Trim(), page.Name.Trim(), written.BodyDocumentJson, written.MetadataJson));
        }
        if (pieces.Count == 0) return Result<int>.Success(0);

        var saved = await projects.SaveGeneratedPiecesAsync(copy.Id, new SaveGccGeneratedPiecesCommand(copyBacking.Id, pieces), ct)
            .ConfigureAwait(false);
        if (saved is null) return Changed<int>($"The copy of \"{source.Name}\" was gone when its pages were saved.");
        if (saved.Refusal is { } refusal)
            return Result<int>.Failure($"Content Creator refused the pages of \"{source.Name}\": {refusal}", StoreFailureCodes.Conflict);
        logger.LogInformation("Project {ProjectId} received {Count} long-form page(s) copied from project {SourceId}.", copy.Id, pieces.Count, source.Id);
        return Result<int>.Success(pieces.Count);
    }

    private static string SiteOf(string site) => site.Length == 0 ? "no site" : site;

    /// <summary>Something changed while the copy read or wrote it: a conflict, which the next read of the workspace takes up again.</summary>
    private static Result<T> Changed<T>(string what) =>
        Result<T>.Failure($"{what} Nothing more was copied.", StoreFailureCodes.Conflict);
}
