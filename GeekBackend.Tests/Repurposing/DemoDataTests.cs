using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.Content;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Services;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.ContentCreator;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The demo's data (Geek-Social-v2 plans/screens.md, "The demo's data"): the first read of the demo's workspace makes its own copy of the
/// RAG owner's live Content Creator projects (each with its brief and its long-form pages' written text, under a client the demo owns), of
/// the RAG owner's CTA library,
/// and one demo connection per account connected in the RAG owner's workspace; <c>demo_filled_at</c> then records it, and it is never made
/// again. Each part skips what it already copied by a natural key, so a copy that fails partway is answered with its reason and code,
/// records nothing, and finishes on the next read without doubles. Nothing of the RAG owner's is ever written, and no other workspace is
/// ever filled. GeekRepository's Content Creator routes are played by <see cref="Creator"/>, over one store, with every request recorded.
/// </summary>
public sealed class DemoDataTests
{
    private static readonly Guid RagOwner = Guid.Parse("11111111-0000-0000-0000-0000000000e1");
    private static readonly Guid DemoOwner = Guid.Parse("22222222-0000-0000-0000-0000000000e2");
    private static readonly Guid RagWorkspace = Guid.Parse("33333333-0000-0000-0000-0000000000e3");
    private static readonly Guid DemoWorkspace = Guid.Parse("44444444-0000-0000-0000-0000000000e4");
    private static readonly Guid Client = Guid.Parse("55555555-0000-0000-0000-0000000000e5");
    private static readonly Guid SiteRun = Guid.Parse("66666666-0000-0000-0000-0000000000e6");
    private static readonly Guid Consulting = Guid.Parse("77777777-0000-0000-0000-0000000000e7");
    private static readonly Guid MonthEnd = Guid.Parse("77777777-0000-0000-0000-0000000000e8");
    private static readonly Guid ConsultingCreate = Guid.Parse("88888888-0000-0000-0000-0000000000e9");
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private const string Site = "https://geekatyourspot.com";
    private const string Brief = """{"audienceSegment":"in_market","angle":"problem_solution"}""";
    private const string Topic = "ai consulting: ai for small business";
    private const string PillarTitle = "AI for small business, step by step";
    private const string PillarAddress = "https://geekatyourspot.com/use-cases/ai-consulting/ai-for-small-business";

    /// <summary>Where the RAG owner's client publishes: their own site, which nothing the demo does may reach.</summary>
    private static readonly GccClientPublishTarget TheirSite = new(
        "https://geekatyourspot.com/api", "https://geekatyourspot.com/oauth/token", "GAYS_CLIENT_ID", "GAYS_CLIENT_SECRET", 1, "by-section");

    // ----- GeekRepository's Content Creator -----

    /// <summary>
    /// GeekRepository's Content Creator routes the copy uses, over one store in memory: clients with their owners, projects with who wrote
    /// them (made them or saved their brief), creates, pages and their one version each. A person sees a client they own, and the operator
    /// a client with no owner, as GeekRepository's one query has it (GccOwnProjectRepositoryTests); a project is seen when its client is.
    /// A client's name is unique among those one person sees, and a project's code within its client. Every request is recorded; one the
    /// test scripts as a fault is answered by it and the store is not touched; any route it does not know is recorded as unrouted and
    /// answered 501.
    /// </summary>
    private sealed class Creator : HttpMessageHandler
    {
        private long _tick;

        public sealed class Project(GccProjectDto row, Guid key)
        {
            public GccProjectDto Row { get; set; } = row;
            public Guid Key { get; } = key;

            /// <summary>Who made it or saved its brief. Not whose it is: that is its client's owner.</summary>
            public HashSet<string> Writers { get; } = [];
        }

        public sealed record Client(GccClientDto Row, Guid? Owner);

        public Dictionary<Guid, Client> Clients { get; } = [];
        public Dictionary<Guid, Project> Projects { get; } = [];
        public List<GccCreateDto> Creates { get; } = [];
        public List<GccArtifactDto> Pages { get; } = [];
        public Dictionary<Guid, GccArtifactVersionDto> Versions { get; } = [];
        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];
        public List<string> Unrouted { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage?> Fault { get; set; } = _ => null;

        public DateTime Stamp() => new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc).AddSeconds(++_tick);

        public GccClientDto AddClient(string name, Guid? owner, GccClientPublishTarget? publishTarget = null, Guid? id = null)
        {
            var at = Stamp();
            var row = new GccClientDto(
                id ?? Guid.NewGuid(), name, "Their notes.", "Jeff", "jeff@geekatyourspot.com", "555-0100", "Accounts", "billing@geekatyourspot.com",
                new GccClientAddress("1 Main St", City: "Austin", Country: "US"), new GccClientAddress(Country: "US"), 30, 150m, "USD", "TAX-1",
                "PO-7", publishTarget, at, at);
            Clients[row.Id] = new Client(row, owner);
            return row;
        }

        /// <summary>Whether <paramref name="user"/> sees the client, with <paramref name="op"/> as the operator.</summary>
        public bool Sees(Guid user, Guid? op, Guid clientId) =>
            user != Guid.Empty && Clients.TryGetValue(clientId, out var client)
            && (client.Owner == user || (client.Owner is null && op == user));

        /// <summary>The live projects under the clients <paramref name="user"/> owns.</summary>
        public IReadOnlyList<GccProjectDto> OwnedBy(Guid user) =>
            Projects.Values.Where(p => Sees(user, null, p.Row.ClientId)).Select(p => p.Row).ToList();

        public IReadOnlyList<GccArtifactDto> PagesOf(Guid projectId) =>
            Pages.Where(p => p.ProjectId == projectId)
                .Select(p => Versions.TryGetValue(p.Id, out var v) ? p with { LatestVersionNumber = v.VersionNumber, LatestVersionAtUtc = v.CreatedAtUtc } : p)
                .ToList();

        public IEnumerable<(HttpMethod Method, string Path, string? Body)> Writes => Requests.Where(r => r.Method != HttpMethod.Get);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var path = request.RequestUri!.AbsolutePath;
            var method = request.Method;
            Requests.Add((method, request.RequestUri.PathAndQuery, body));
            if (Fault(request) is { } fault) return fault;

            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            Guid? op = Guid.TryParse(query["operator"], out var named) ? named : null;
            Match m;
            if (method == HttpMethod.Get && (m = Regex.Match(path, "^/repo/content-creator/own-projects/([^/]+)$")).Success)
                return Ok(Projects.Values.Where(p => Sees(Guid.Parse(m.Groups[1].Value), op, p.Row.ClientId))
                    .OrderByDescending(p => p.Row.StartDate)
                    .Select(p => new GccOwnProjectDto(p.Row.Id, p.Row.Name, p.Row.Topic, p.Row.Status, p.Row.StartDate, p.Row.CreatedAtUtc))
                    .ToList());
            if (method == HttpMethod.Get && (m = Regex.Match(path, "^/repo/content-creator/own-projects/([^/]+)/([^/]+)$")).Success)
                return Projects.TryGetValue(Guid.Parse(m.Groups[2].Value), out var own) && Sees(Guid.Parse(m.Groups[1].Value), op, own.Row.ClientId)
                    ? Ok(own.Row)
                    : Missing();
            if (method == HttpMethod.Get && (m = Regex.Match(path, "^/repo/content-creator/clients/([^/]+)$")).Success)
                return Clients.TryGetValue(Guid.Parse(m.Groups[1].Value), out var one) ? Ok(one.Row) : Missing();
            if (path == "/repo/content-creator/clients")
            {
                var viewer = Guid.Parse(query["viewer"]!);
                if (method == HttpMethod.Get)
                    return Ok(Named(query["name"]!, viewer, op).Select(c => c.Row).ToList());
                if (method == HttpMethod.Post)
                {
                    var command = Read<CreateGccClientCommand>(body);
                    if (Named(command.Name, viewer, op).Count > 0)
                        return new HttpResponseMessage(HttpStatusCode.Conflict)
                        {
                            Content = new StringContent($"You already have a client named \"{command.Name.Trim()}\".", Encoding.UTF8, "text/plain"),
                        };
                    var at = Stamp();
                    var row = new GccClientDto(
                        Guid.NewGuid(), command.Name.Trim(), command.Notes, command.ContactName, command.ContactEmail, command.ContactPhone,
                        command.BillingContactName, command.BillingEmail, command.ContactAddress ?? new GccClientAddress(),
                        command.BillingAddress ?? new GccClientAddress(), command.PaymentTermsDays, command.Rate, command.Currency, command.TaxId,
                        command.PoReference, command.PublishTarget, at, at);
                    Clients[row.Id] = new Client(row, viewer);
                    return new HttpResponseMessage(HttpStatusCode.Created) { Content = Json(row) };
                }
            }
            if (method == HttpMethod.Post && path == "/repo/content-creator/projects")
            {
                var command = Read<CreateGccProjectCommand>(body);
                if (Projects.Values.FirstOrDefault(p => p.Key == command.IdempotencyKey) is { } repeat)
                    return repeat.Row.ClientId == command.ClientId ? Ok(repeat.Row) : new HttpResponseMessage(HttpStatusCode.Conflict);
                if (command.Code is { } code && Projects.Values.Any(p => p.Row.ClientId == command.ClientId && p.Row.Code == code))
                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                var at = Stamp();
                var made = new Project(new GccProjectDto(
                    Guid.NewGuid(), command.ClientId, command.Name.Trim(), command.Code, command.Description, GccProjectStatuses.Planned, command.SiteUrl,
                    command.ProjectSiteRunId, command.Department, command.PartnerUrls ?? [], command.CompetitorUrls ?? [], command.StartDate,
                    command.DueDate, null, command.EstimatedHours, command.Budget, command.BudgetCurrency, at, at), command.IdempotencyKey);
                made.Writers.Add(command.ActorUserId);
                Projects[made.Row.Id] = made;
                return Ok(made.Row);
            }
            if (method == HttpMethod.Post && path == "/repo/content-creator/creates")
            {
                var command = Read<CreateGccCreateCommand>(body);
                var at = Stamp();
                var create = new GccCreateDto(
                    Guid.NewGuid(), command.ClientId, command.OwnerUserId, command.StartingContentType, command.Topic, command.Notes, command.ProjectSiteRunId,
                    command.SiteSectionJson, command.BriefJson, command.ResearchJson, "draft", at, at, command.Department, command.ProjectId);
                Creates.Add(create);
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = Json(create) };
            }
            if (method == HttpMethod.Get && (m = Regex.Match(path, "^/repo/content-creator/artifacts/([^/]+)$")).Success)
                return Pages.FirstOrDefault(p => p.Id == Guid.Parse(m.Groups[1].Value)) is { } one ? Ok(one) : Missing();
            if (method == HttpMethod.Get && path == "/repo/content-creator/versions")
            {
                var artifact = Guid.Parse(request.RequestUri.Query["?artifactId=".Length..]);
                return Ok(Versions.Values.Where(v => v.ArtifactId == artifact).ToList());
            }
            if ((m = Regex.Match(path, "^/repo/content-creator/projects/([^/]+)/(status|brief|artifacts|backing-create|generated)$")).Success)
            {
                var id = Guid.Parse(m.Groups[1].Value);
                var live = Projects.GetValueOrDefault(id);
                switch (m.Groups[2].Value)
                {
                    case "status" when method == HttpMethod.Put:
                        var status = Read<ChangeGccProjectStatusCommand>(body);
                        if (live is null) return Missing();
                        live.Row = live.Row with { Status = status.Status, FinishedDate = status.FinishedDate, UpdatedAtUtc = Stamp() };
                        return Ok(live.Row);
                    case "brief" when method == HttpMethod.Patch:
                        var brief = Read<SaveGccProjectBriefCommand>(body);
                        if (live is null) return Missing();
                        if (live.Row.Version != brief.ExpectedVersion) return new HttpResponseMessage(HttpStatusCode.Conflict);
                        var savedAt = Stamp();
                        live.Row = live.Row with
                        {
                            BriefJson = brief.BriefJson, Topic = brief.Topic ?? live.Row.Topic, Version = brief.ExpectedVersion + 1, BriefSavedAtUtc = savedAt,
                        };
                        live.Writers.Add(brief.ActorUserId);
                        return Ok(GccProjectBriefSaveResult.Saved(live.Row, new GccProjectRevisionDto(
                            Guid.NewGuid(), id, GccProjectRevisionKinds.Manual, brief.BriefJson, live.Row.Topic, brief.ActorUserId, savedAt)));
                    case "artifacts" when method == HttpMethod.Get:
                        return Ok(PagesOf(id));
                    case "backing-create" when method == HttpMethod.Get:
                        return Creates.Where(c => c.ProjectId == id).OrderByDescending(c => c.CreatedAtUtc).FirstOrDefault() is { } newest
                            ? Ok(newest)
                            : Missing();
                    case "generated" when method == HttpMethod.Post:
                        var save = Read<SaveGccGeneratedPiecesCommand>(body);
                        if (live is null) return Missing();
                        if (!Creates.Any(c => c.Id == save.CreateId && c.ProjectId == id))
                            return Ok(GccGeneratedPiecesSaveResult.Refused($"create {save.CreateId} is not one of this project's"));
                        var saved = new List<GccSavedPieceDto>();
                        foreach (var piece in save.Pieces)
                        {
                            var written = Stamp();
                            var page = Pages.FirstOrDefault(p => p.ProjectId == id && p.ParentArtifactId == piece.ParentPageId
                                && string.Equals(p.Type.Trim(), piece.Type.Trim(), StringComparison.OrdinalIgnoreCase)
                                && string.Equals(p.Name.Trim(), piece.Name.Trim(), StringComparison.OrdinalIgnoreCase));
                            var isNew = page is null;
                            if (page is null)
                            {
                                page = new GccArtifactDto(Guid.NewGuid(), save.CreateId, id, piece.ParentPageId, piece.Type.Trim(), piece.Name.Trim(), "draft", written, written);
                                Pages.Add(page);
                            }
                            var version = new GccArtifactVersionDto(Guid.NewGuid(), page.Id, 1, piece.BodyDocumentJson, piece.MetadataJson, 1, written);
                            Versions[page.Id] = version;
                            saved.Add(new GccSavedPieceDto(page with { LatestVersionNumber = 1, LatestVersionAtUtc = written }, version, isNew));
                        }
                        return Ok(GccGeneratedPiecesSaveResult.Written(saved));
                }
            }

            Unrouted.Add($"{method} {request.RequestUri.PathAndQuery}");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        }

        /// <summary>The clients <paramref name="viewer"/> sees named <paramref name="name"/>, trimmed and ignoring case.</summary>
        private List<Client> Named(string name, Guid viewer, Guid? op) =>
            Clients.Values.Where(c => Sees(viewer, op, c.Row.Id)
                && string.Equals(c.Row.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();

        private static T Read<T>(string? body) => JsonSerializer.Deserialize<T>(body!, Web)!;

        private static StringContent Json(object value) => new(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json");

        private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = Json(value) };

        private static HttpResponseMessage Missing() => new(HttpStatusCode.NotFound);
    }

    // ----- The workspaces, the CTA library -----

    /// <summary>The RAG owner's workspace and the demo's, with every record of a finished copy kept; a test can answer that record itself.</summary>
    private sealed class Workspaces : IWorkspaceStore, IOperatorWorkspaces
    {
        public Dictionary<Guid, Workspace> Rows { get; } = new()
        {
            [RagWorkspace] = new Workspace(RagWorkspace, RagOwner, "Geek At Your Spot", 1, Now, Demo: false, OperatorSince: Now),
            [DemoWorkspace] = new Workspace(DemoWorkspace, DemoOwner, "Geek At Your Spot (demo)", 1, Now, Demo: true),
        };

        public List<Guid> Filled { get; } = [];
        public Result<Workspace>? FillAnswer { get; set; }

        /// <summary>The workspace GeekRepository answers as the operator's; none when null.</summary>
        public Guid? OperatorWorkspace { get; set; } = RagWorkspace;

        public Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default)
        {
            Rows[workspaceId] = Rows[workspaceId] with { OperatorSince = isOperator ? Rows[workspaceId].OperatorSince ?? Now : null };
            return Task.FromResult(Result<Workspace>.Success(Rows[workspaceId]));
        }

        public Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default) =>
            Task.FromResult(OperatorWorkspace is { } id
                ? Result<Workspace>.Success(Rows[id])
                : Result<Workspace>.Failure("Nobody holding the operator role has signed in.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Rows.Values.FirstOrDefault(w => w.OwnerUserId == ownerUserId) is { } row
                ? Result<Workspace>.Success(row)
                : Result<Workspace>.Failure("That person has no workspace yet.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Rows.TryGetValue(workspaceId, out var row)
                ? Result<Workspace>.Success(row)
                : Result<Workspace>.Failure("No workspace has that id.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default)
        {
            Rows[workspaceId] = Rows[workspaceId] with { Demo = true };
            return Task.FromResult(Result<Workspace>.Success(Rows[workspaceId]));
        }

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default)
        {
            Filled.Add(workspaceId);
            if (FillAnswer is { } answer) return Task.FromResult(answer);
            if (!Rows[workspaceId].Demo)
                return Task.FromResult(Result<Workspace>.Failure("Only the demo account's workspace holds a copy.", StoreFailureCodes.Conflict));
            Rows[workspaceId] = Rows[workspaceId] with { DemoFilledAt = Rows[workspaceId].DemoFilledAt ?? Now };
            return Task.FromResult(Result<Workspace>.Success(Rows[workspaceId]));
        }
    }

    /// <summary>content_creator.ctas in memory, with every create tried recorded; a test can make one create fail, once.</summary>
    private sealed class Ctas : ICtaStore
    {
        public List<Cta> Rows { get; } = [];
        public List<(Guid Workspace, SaveCtaCommand Command)> Tried { get; } = [];

        /// <summary>The create, counted from one, that GeekRepository does not answer; then cleared.</summary>
        public int? FailCreate { get; set; }

        public Task<Result<IReadOnlyList<Cta>>> ListAsync(Guid workspaceId, bool activeOnly, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<Cta>>.Success(
                Rows.Where(c => c.WorkspaceId == workspaceId && (!activeOnly || c.IsActive)).OrderBy(c => c.Label, StringComparer.Ordinal).Take(limit).ToList()));

        public Task<Result<Cta>> GetAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Cta>> CreateAsync(Guid workspaceId, SaveCtaCommand command, CancellationToken ct = default)
        {
            Tried.Add((workspaceId, command));
            if (FailCreate == Tried.Count)
            {
                FailCreate = null;
                return Task.FromResult(Result<Cta>.Failure("GeekRepository could not be reached.", StoreFailureCodes.StoreUnavailable));
            }
            var cta = new Cta(Guid.NewGuid(), workspaceId, command.Label, command.Purpose, command.TargetUrl, command.IsActive, Now, Now);
            Rows.Add(cta);
            return Task.FromResult(Result<Cta>.Success(cta));
        }

        public Task<Result<Cta>> UpdateAsync(Guid workspaceId, Guid ctaId, SaveCtaCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid ctaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // ----- The rig: the RAG owner's data, and the demo -----

    private static string Body(string title, string text) => JsonSerializer.Serialize(new
    {
        title,
        metaDescription = "Meta.",
        summary = "Summary.",
        body = new ContentDocument(new Section("h2", "Opening", [new TextParagraph([new Run(text)])], null, []), []),
    }, GccDocumentJson.Options);

    private sealed class Rig
    {
        public Creator Repository { get; } = new();
        public Workspaces Workspaces { get; } = new();
        public Ctas Ctas { get; } = new();
        public AccountStore Accounts { get; } = new(new Clock(Now));
        public DemoFillGate Gate { get; } = new();

        public Guid Pillar { get; private set; }
        public Guid Blog { get; private set; }

        public Rig()
        {
            Accounts.DemoWorkspaces.Add(DemoWorkspace);

            // The RAG owner's client, made before clients had owners, so it is the operator's (the RAG owner's), with where it publishes.
            Repository.AddClient("Geek At Your Spot", owner: null, TheirSite, Client);

            // The RAG owner's two live projects: one with its brief, its create and its pages; one finished, with neither.
            var consulting = new Creator.Project(new GccProjectDto(
                Consulting, Client, "Geek At Your Spot", "GAYS-1", "Repurposing for geekatyourspot.com", GccProjectStatuses.Active, Site, SiteRun,
                "marketing", ["https://partner.example"], ["https://competitor.example"], new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 31), null,
                12.5m, 1500m, "USD", Now.UtcDateTime, Now.UtcDateTime, Brief, Topic, Version: 4), Guid.NewGuid());
            consulting.Writers.Add(RagOwner.ToString());
            Repository.Projects[Consulting] = consulting;
            var monthEnd = new Creator.Project(new GccProjectDto(
                MonthEnd, Client, "Month-end close", null, null, GccProjectStatuses.Finished, Site, SiteRun, null, [], [], new DateOnly(2026, 10, 1), null,
                new DateOnly(2026, 11, 30), null, null, null, Now.UtcDateTime, Now.UtcDateTime), Guid.NewGuid());
            monthEnd.Writers.Add(RagOwner.ToString());
            Repository.Projects[MonthEnd] = monthEnd;

            Repository.Creates.Add(new GccCreateDto(
                ConsultingCreate, Client, RagOwner, "pillar", Topic, "Their notes.", SiteRun, """{"relatedPages":["https://geekatyourspot.com/use-cases"]}""",
                null, """{"quoteables":[]}""", "draft", Now.UtcDateTime, Now.UtcDateTime, "marketing", Consulting));

            Pillar = Page("pillar", "AI for small business", null, Body(PillarTitle, "Start with one task you do every day."));
            Blog = Page("blog", "Five tasks to hand to AI", null, Body("Five tasks to hand to AI", "Invoices first."));
            Page("linkedin", "A post from the pillar", Pillar, Body("A post", "Short."));
            Page("email", "The newsletter", null, Body("Newsletter", "Hello."));
            Page("tool", "Cometly", null, null);

            Ctas.Rows.Add(new Cta(Guid.NewGuid(), RagWorkspace, "Book a call", "Talk to Jeff.", "https://geekatyourspot.com/contact", true, Now, Now));
            Ctas.Rows.Add(new Cta(Guid.NewGuid(), RagWorkspace, "Free audit", "An AI audit of one process.", "https://geekatyourspot.com/audit", false, Now, Now));

            Account(SocialAccountPlatforms.LinkedInOrganization, "Geek At Your Spot", SocialAccountStatuses.Connected);
            Account(SocialAccountPlatforms.YouTube, "Geek At Your Spot", SocialAccountStatuses.Connected);
            Account(SocialAccountPlatforms.Facebook, "Geek At Your Spot", SocialAccountStatuses.NeedsReconnect);
        }

        private Guid Page(string type, string name, Guid? parent, string? body)
        {
            var at = Repository.Stamp();
            var page = new GccArtifactDto(Guid.NewGuid(), ConsultingCreate, Consulting, parent, type, name, "ready", at, at);
            Repository.Pages.Add(page);
            if (body is not null) Repository.Versions[page.Id] = new GccArtifactVersionDto(Guid.NewGuid(), page.Id, 1, body, """{"by":"model"}""", 1, at);
            return page.Id;
        }

        private void Account(string platform, string name, string status) =>
            Accounts.Rows.Add(new SocialAccountTokens(
                Guid.NewGuid(), RagWorkspace, platform, $"{platform}-1", name, false, "PRIVATE-ACCESS", "PRIVATE-REFRESH", Now.AddDays(30), Now.AddDays(365),
                status, null, Now, Now));

        public HttpGccRepository Http() =>
            new(new HttpClient(Repository, disposeHandler: false) { BaseAddress = new Uri("http://geek-repository.test/") }, NullLogger<HttpGccRepository>.Instance);

        public HttpGccOwnProjectRepository Own() =>
            new(new HttpClient(Repository, disposeHandler: false) { BaseAddress = new Uri("http://geek-repository.test/") });

        public DemoData Data()
        {
            var settings = Configured();
            var clock = new Clock(Now);
            var connect = new AccountConnectService(
                settings, new PlatformConnectors([], [], []), new ConnectStateSigner(settings, clock), new ConnectChoiceSealer(settings, clock),
                new PublishingTokenProtector(settings), Accounts, new ChoiceStore(clock), NullLogger<AccountConnectService>.Instance);
            return new DemoData(
                Workspaces, Workspaces, new DemoProjects(Own(), Http(), NullLogger<DemoProjects>.Instance), Ctas, Accounts, connect, Gate,
                NullLogger<DemoData>.Instance);
        }

        /// <summary>GET api/workspace, signed in as <paramref name="owner"/> with <paramref name="email"/>.</summary>
        public Task<IActionResult> Read(Guid owner, string email) =>
            new WorkspaceController(Workspaces, Workspaces, new Libraries(), Data())
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", owner.ToString()), new Claim("email", email)], "test")),
                    },
                },
            }.Get(default);

        public Task<IActionResult> ReadAsDemo() => Read(DemoOwner, DemoSignIn.Email);

        /// <summary>The demo's own projects, as Content Creator lists them.</summary>
        public IReadOnlyList<GccProjectDto> DemoProjects => Repository.OwnedBy(DemoOwner);

        /// <summary>The clients the demo owns.</summary>
        public IReadOnlyList<Creator.Client> DemoClients => Repository.Clients.Values.Where(c => c.Owner == DemoOwner).ToList();

        public GccProjectDto CopyOf(string name) => Assert.Single(DemoProjects, p => p.Name == name);

        public IReadOnlyList<Cta> DemoCtas => Ctas.Rows.Where(c => c.WorkspaceId == DemoWorkspace).ToList();

        public IReadOnlyList<SocialAccountTokens> DemoAccounts => Accounts.Rows.Where(a => a.WorkspaceId == DemoWorkspace).ToList();

        /// <summary>Everything of the RAG owner's, as it stands: their client, their projects with who wrote them, creates, pages, text, CTAs, accounts, workspace.</summary>
        public string Theirs()
        {
            var projects = new[] { Consulting, MonthEnd };
            var pages = Repository.Pages.Where(p => p.ProjectId is { } id && projects.Contains(id)).ToList();
            return JsonSerializer.Serialize(new
            {
                client = Repository.Clients[Client],
                projects = projects.Select(id => new { Repository.Projects[id].Row, writers = Repository.Projects[id].Writers.Order().ToList() }),
                creates = Repository.Creates.Where(c => c.ProjectId is { } id && projects.Contains(id)),
                pages,
                versions = pages.Where(p => Repository.Versions.ContainsKey(p.Id)).Select(p => Repository.Versions[p.Id]),
                ctas = Ctas.Rows.Where(c => c.WorkspaceId == RagWorkspace),
                accounts = Accounts.Rows.Where(a => a.WorkspaceId == RagWorkspace),
                workspace = Workspaces.Rows[RagWorkspace],
            }, Web);
        }
    }

    private static JsonElement Answer(IActionResult result) =>
        JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, Web);

    private static (int Status, string Error, string? Code) Refusal(IActionResult result)
    {
        var refused = Assert.IsType<ObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(refused.Value, Web);
        return (refused.StatusCode!.Value, body.GetProperty("error").GetString()!, body.GetProperty("code").GetString());
    }

    // ----- The copy -----

    [Fact]
    public async Task The_demos_first_read_copies_every_live_project_with_its_row_status_brief_and_create_and_records_the_copy_done()
    {
        var rig = new Rig();

        var answer = Answer(await rig.ReadAsDemo());

        Assert.Empty(rig.Repository.Unrouted);
        Assert.Equal(Now, answer.GetProperty("workspace").GetProperty("demoFilledAt").GetDateTimeOffset());
        Assert.True(answer.GetProperty("ragAccess").GetBoolean());
        Assert.Equal([DemoWorkspace], rig.Workspaces.Filled);
        Assert.Equal(["Geek At Your Spot", "Month-end close"], rig.DemoProjects.Select(p => p.Name).Order(StringComparer.Ordinal));

        var source = rig.Repository.Projects[Consulting].Row;
        var copy = rig.CopyOf("Geek At Your Spot");
        Assert.NotEqual(Consulting, copy.Id);
        Assert.Equal(
            (source.Code, source.Description, source.Status, source.SiteUrl, source.ProjectSiteRunId, source.Department, source.StartDate, source.DueDate,
                source.EstimatedHours, source.Budget, source.BudgetCurrency, source.BriefJson, source.Topic),
            (copy.Code, copy.Description, copy.Status, copy.SiteUrl, copy.ProjectSiteRunId, copy.Department, copy.StartDate, copy.DueDate,
                copy.EstimatedHours, copy.Budget, copy.BudgetCurrency, copy.BriefJson, copy.Topic));
        Assert.Equal(source.PartnerUrls, copy.PartnerUrls);
        Assert.Equal(source.CompetitorUrls, copy.CompetitorUrls);
        // The copy is the demo's: it is under the demo's own client, and the demo made it and saved its brief.
        var demoClient = Assert.Single(rig.DemoClients);
        Assert.Equal(demoClient.Row.Id, copy.ClientId);
        Assert.Equal(demoClient.Row.Id, rig.CopyOf("Month-end close").ClientId);
        Assert.Equal([DemoOwner.ToString()], rig.Repository.Projects[copy.Id].Writers);

        var finished = rig.CopyOf("Month-end close");

        Assert.Equal((GccProjectStatuses.Finished, new DateOnly(2026, 11, 30)), (finished.Status, finished.FinishedDate));
        Assert.Null(finished.Code);
        Assert.Null(finished.BriefJson);

        var theirCreate = Assert.Single(rig.Repository.Creates, c => c.ProjectId == Consulting);
        var create = Assert.Single(rig.Repository.Creates, c => c.ProjectId == copy.Id);
        Assert.Equal(DemoOwner, create.OwnerUserId);
        Assert.Equal(copy.ClientId, create.ClientId);
        Assert.Equal(
            (theirCreate.StartingContentType, theirCreate.Topic, theirCreate.Notes, theirCreate.ProjectSiteRunId, theirCreate.SiteSectionJson,
                theirCreate.ResearchJson, theirCreate.BriefJson, theirCreate.Department),
            (create.StartingContentType, create.Topic, create.Notes, create.ProjectSiteRunId, create.SiteSectionJson,
                create.ResearchJson, create.BriefJson, create.Department));
        Assert.DoesNotContain(rig.Repository.Creates, c => c.ProjectId == finished.Id);
    }

    [Fact]
    public async Task The_demos_client_copies_the_rag_owners_whole_except_where_it_publishes_and_the_two_never_see_each_others_projects()
    {
        var rig = new Rig();

        Answer(await rig.ReadAsDemo());

        var theirs = rig.Repository.Clients[Client].Row;
        var ours = Assert.Single(rig.DemoClients).Row;
        Assert.NotEqual(theirs.Id, ours.Id);
        Assert.Equal(TheirSite, theirs.PublishTarget);
        Assert.Null(ours.PublishTarget);
        Assert.Equal(theirs with { Id = ours.Id, PublishTarget = null, CreatedAtUtc = ours.CreatedAtUtc, UpdatedAtUtc = ours.UpdatedAtUtc }, ours);
        Assert.Null(rig.Repository.Clients[Client].Owner);

        // Each person sees their own: the RAG owner (the operator) the ownerless client's projects, the demo its copies, and neither the other's.
        var theirList = (await rig.Own().ListAsync(RepurposingRagAccess.ViewerOf(RagOwner, isOperator: true))).Select(p => p.Id).ToHashSet();
        var ourList = (await rig.Own().ListAsync(RepurposingRagAccess.ViewerOf(DemoOwner, isOperator: false))).Select(p => p.Id).ToHashSet();
        Assert.Equal(new HashSet<Guid> { Consulting, MonthEnd }, theirList);
        Assert.Equal(rig.DemoProjects.Select(p => p.Id).ToHashSet(), ourList);
        Assert.Empty(theirList.Intersect(ourList));
    }

    [Fact]
    public async Task A_code_the_demos_client_already_holds_fails_the_copy_with_its_reason_rather_than_dropping_the_code()
    {
        var rig = new Rig();
        var demoClient = rig.Repository.AddClient("Geek At Your Spot", DemoOwner);
        var mine = new Creator.Project(new GccProjectDto(
            Guid.NewGuid(), demoClient.Id, "Something else", "GAYS-1", null, GccProjectStatuses.Planned, null, null, null, [], [],
            new DateOnly(2026, 11, 1), null, null, null, null, null, Now.UtcDateTime, Now.UtcDateTime), Guid.NewGuid());
        rig.Repository.Projects[mine.Row.Id] = mine;

        var (status, error, code) = Refusal(await rig.ReadAsDemo());

        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), (status, code));
        Assert.Contains("already has a project with its code (GAYS-1)", error, StringComparison.Ordinal);
        Assert.Empty(rig.Workspaces.Filled);
        Assert.Single(rig.DemoClients);
    }

    [Fact]
    public async Task Only_the_long_form_pages_with_written_text_are_copied_each_with_its_latest_versions_body_in_one_write()
    {
        var rig = new Rig();

        Answer(await rig.ReadAsDemo());

        var copy = rig.CopyOf("Geek At Your Spot");
        var pages = rig.Repository.PagesOf(copy.Id);
        Assert.Equal([("blog", "Five tasks to hand to AI"), ("pillar", "AI for small business")], pages.Select(p => (p.Type, p.Name)).Order());
        foreach (var page in pages)
        {
            var theirs = Assert.Single(rig.Repository.Pages, p => p.ProjectId == Consulting && p.Type == page.Type && p.Name == page.Name);
            Assert.Null(page.ParentArtifactId);
            Assert.Equal(Assert.Single(rig.Repository.Creates, c => c.ProjectId == copy.Id).Id, page.CreateId);
            Assert.Equal(
                (rig.Repository.Versions[theirs.Id].BodyDocumentJson, rig.Repository.Versions[theirs.Id].MetadataJson),
                (rig.Repository.Versions[page.Id].BodyDocumentJson, rig.Repository.Versions[page.Id].MetadataJson));
        }
        Assert.Single(rig.Repository.Writes, w => w.Path == $"/repo/content-creator/projects/{copy.Id}/generated");
        Assert.Empty(rig.Repository.PagesOf(rig.CopyOf("Month-end close").Id));
    }

    [Fact]
    public async Task Each_copied_page_is_found_at_the_address_its_original_has_in_the_same_crawl()
    {
        var rig = new Rig();
        Answer(await rig.ReadAsDemo());
        var crawled = new GeekCrawlerPageDto(
            Guid.NewGuid(), SiteRun, Site, PillarAddress, PillarAddress, 200, true, null, null, Now,
            Blocks: JsonDocument.Parse($$"""[{"kind":"heading","level":1,"text":"{{PillarTitle}}"}]""").RootElement.Clone());
        var addresses = new ContentPageAddress(
            rig.Own(), rig.Http(),
            new GccPublishedAddresses(new GccCompetitorAnalysisResolverTests.FakePages([crawled]), Options.Create(new CompanyProfileOptions())),
            new MemoryCache(new MemoryCacheOptions()), ProjectCrawlOnly.Instance);
        var copy = rig.CopyOf("Geek At Your Spot");
        var copiedPillar = Assert.Single(rig.Repository.PagesOf(copy.Id), p => p.Type == "pillar");

        var theirs = await addresses.OfAsync(RepurposingRagAccess.ViewerOf(RagOwner, isOperator: true), Consulting, rig.Pillar, default);
        var ours = await addresses.OfAsync(RepurposingRagAccess.ViewerOf(DemoOwner, isOperator: false), copy.Id, copiedPillar.Id, default);

        Assert.True(theirs.IsSuccess, theirs.Error);
        Assert.True(ours.IsSuccess, ours.Error);
        Assert.Equal(PillarAddress, theirs.Value);
        Assert.Equal(PillarAddress, ours.Value);
        // The demo's page is its own: the RAG owner's project is not the demo's to read.
        Assert.Equal(SocialFailureCodesNotFound, (await addresses.OfAsync(RepurposingRagAccess.ViewerOf(DemoOwner, isOperator: false), Consulting, rig.Pillar, default)).ErrorCode);
    }

    private const string SocialFailureCodesNotFound = GeekApplication.Models.Social.SocialFailureCodes.NotFound;

    [Fact]
    public async Task The_cta_library_is_copied_whole_and_each_connected_account_becomes_a_demo_connection_with_no_tokens()
    {
        var rig = new Rig();

        Answer(await rig.ReadAsDemo());

        Assert.Equal(
            [("Book a call", "Talk to Jeff.", "https://geekatyourspot.com/contact", true), ("Free audit", "An AI audit of one process.", "https://geekatyourspot.com/audit", false)],
            rig.DemoCtas.Select(c => (c.Label, c.Purpose, c.TargetUrl, c.IsActive)).Order());
        Assert.Equal(
            [
                (SocialAccountPlatforms.Facebook, "Geek At Your Spot"), (SocialAccountPlatforms.LinkedInOrganization, "Geek At Your Spot"),
                (SocialAccountPlatforms.YouTube, "Geek At Your Spot"),
            ],
            rig.DemoAccounts.Select(a => (a.Platform, a.DisplayName)).Order());
        Assert.All(rig.DemoAccounts, account =>
        {
            Assert.True(account.Demo);
            Assert.Null(account.AccessToken);
            Assert.Null(account.RefreshToken);
            Assert.StartsWith("demo-", account.PlatformAccountId, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Nothing_of_the_rag_owners_is_written_their_projects_workspace_ctas_and_accounts_stand_as_they_were()
    {
        var rig = new Rig();
        var before = rig.Theirs();

        Answer(await rig.ReadAsDemo());

        Assert.Equal(before, rig.Theirs());
        var theirIds = new[] { Client, Consulting, MonthEnd, ConsultingCreate, RagOwner, RagWorkspace, rig.Pillar, rig.Blog }
            .Select(id => id.ToString()).ToList();
        Assert.NotEmpty(rig.Repository.Writes);
        // What a write names, and what it carries. The RAG owner is named in a write's question only as the operator, so GeekRepository
        // can say which clients the demo already sees; the demo is never the operator, so it sees none of theirs.
        Assert.All(rig.Repository.Writes, write =>
            Assert.DoesNotContain(theirIds, id => write.Path.Split('?')[0].Contains(id, StringComparison.OrdinalIgnoreCase)
                || (write.Body ?? "").Contains(id, StringComparison.OrdinalIgnoreCase)
                || write.Path.Split('?').ElementAtOrDefault(1)?.Replace($"operator={RagOwner:D}", "").Contains(id, StringComparison.OrdinalIgnoreCase) == true));
        Assert.All(rig.Ctas.Tried, tried => Assert.Equal(DemoWorkspace, tried.Workspace));
        Assert.Equal(3, rig.Accounts.Rows.Count(a => a.WorkspaceId == RagWorkspace));
        Assert.Equal([DemoWorkspace], rig.Workspaces.Filled);
    }

    // ----- Once, and no doubles -----

    [Fact]
    public async Task A_demo_already_filled_is_answered_as_it_is_and_nothing_is_read_or_copied()
    {
        var rig = new Rig();
        Answer(await rig.ReadAsDemo());
        var requests = rig.Repository.Requests.Count;
        var tried = rig.Ctas.Tried.Count;
        var calls = rig.Accounts.Calls.Count;

        var again = Answer(await rig.ReadAsDemo());

        Assert.Equal(Now, again.GetProperty("workspace").GetProperty("demoFilledAt").GetDateTimeOffset());
        Assert.Equal(requests, rig.Repository.Requests.Count);
        Assert.Equal(tried, rig.Ctas.Tried.Count);
        Assert.Equal(calls, rig.Accounts.Calls.Count);
        Assert.Equal([DemoWorkspace], rig.Workspaces.Filled);
        Assert.Equal(2, rig.DemoProjects.Count);
    }

    [Fact]
    public async Task What_is_already_copied_is_found_again_and_only_what_is_missing_is_written()
    {
        var rig = new Rig();
        // A copy made before: the demo's client (its name as the store keeps it, in other case), the project (planned, no brief, made with
        // its source's copy key) with its create and its pillar, one CTA and one demo connection.
        var demoClient = rig.Repository.AddClient(" geek at your spot", DemoOwner);
        var copy = new Creator.Project(new GccProjectDto(
            Guid.NewGuid(), demoClient.Id, "Geek At Your Spot", null, null, GccProjectStatuses.Planned, Site, SiteRun, "marketing", [], [],
            new DateOnly(2026, 11, 1), null, null, null, null, null, Now.UtcDateTime, Now.UtcDateTime), DemoProjects.CopyKey(DemoOwner, Consulting));
        copy.Writers.Add(DemoOwner.ToString());
        rig.Repository.Projects[copy.Row.Id] = copy;
        var create = new GccCreateDto(Guid.NewGuid(), demoClient.Id, DemoOwner, "pillar", Topic, null, SiteRun, null, null, null, "draft", Now.UtcDateTime, Now.UtcDateTime,
            "marketing", copy.Row.Id);
        rig.Repository.Creates.Add(create);
        var pillar = new GccArtifactDto(Guid.NewGuid(), create.Id, copy.Row.Id, null, "pillar", "ai for small business ", "draft", Now.UtcDateTime, Now.UtcDateTime);
        rig.Repository.Pages.Add(pillar);
        rig.Repository.Versions[pillar.Id] = new GccArtifactVersionDto(Guid.NewGuid(), pillar.Id, 1, Body(PillarTitle, "Copied before."), null, 1, Now.UtcDateTime);
        rig.Ctas.Rows.Add(new Cta(Guid.NewGuid(), DemoWorkspace, "Book a call", "Talk to Jeff.", "https://geekatyourspot.com/contact", true, Now, Now));
        rig.Accounts.Rows.Add(new SocialAccountTokens(
            Guid.NewGuid(), DemoWorkspace, SocialAccountPlatforms.YouTube, "demo-1", "Geek At Your Spot", true, null, null, null, null,
            SocialAccountStatuses.Connected, null, Now, Now));

        Answer(await rig.ReadAsDemo());

        Assert.Equal(2, rig.DemoProjects.Count);
        Assert.Equal(demoClient.Id, Assert.Single(rig.DemoClients).Row.Id);
        Assert.All(rig.DemoProjects, p => Assert.Equal(demoClient.Id, p.ClientId));
        Assert.DoesNotContain(rig.Repository.Writes, w => w.Path.StartsWith("/repo/content-creator/clients", StringComparison.Ordinal));
        var found = rig.CopyOf("Geek At Your Spot");
        Assert.Equal(copy.Row.Id, found.Id);
        Assert.Equal((GccProjectStatuses.Active, Brief, Topic), (found.Status, found.BriefJson, found.Topic));
        Assert.Single(rig.Repository.Creates, c => c.ProjectId == copy.Row.Id);
        Assert.Equal([("blog", "Five tasks to hand to AI"), ("pillar", "ai for small business ")], rig.Repository.PagesOf(copy.Row.Id).Select(p => (p.Type, p.Name)).Order());
        var saved = JsonSerializer.Deserialize<SaveGccGeneratedPiecesCommand>(
            Assert.Single(rig.Repository.Writes, w => w.Path.EndsWith($"/{copy.Row.Id}/generated", StringComparison.Ordinal)).Body!, Web)!;
        Assert.Equal(["Five tasks to hand to AI"], saved.Pieces.Select(p => p.Name));
        Assert.Equal(2, rig.DemoCtas.Count);
        Assert.Equal(["Free audit"], rig.Ctas.Tried.Select(t => t.Command.Label));
        Assert.Equal(3, rig.DemoAccounts.Count);
        Assert.Single(rig.DemoAccounts, a => a.Platform == SocialAccountPlatforms.YouTube);
    }

    [Fact]
    public async Task A_key_held_twice_is_copied_twice_and_matched_twice_so_the_demo_holds_as_many_as_the_rag_owner()
    {
        var rig = new Rig();
        rig.Ctas.Rows.Add(new Cta(Guid.NewGuid(), RagWorkspace, "Book a call", "Talk to Jeff again.", "https://geekatyourspot.com/contact", true, Now, Now));
        rig.Accounts.Rows.Add(new SocialAccountTokens(
            Guid.NewGuid(), RagWorkspace, SocialAccountPlatforms.LinkedInOrganization, "li-2", "Geek At Your Spot", false, "PRIVATE-ACCESS", null, null, null,
            SocialAccountStatuses.Connected, null, Now, Now));

        Answer(await rig.ReadAsDemo());
        rig.Workspaces.Rows[DemoWorkspace] = rig.Workspaces.Rows[DemoWorkspace] with { DemoFilledAt = null };
        Answer(await rig.ReadAsDemo());

        Assert.Equal(2, rig.DemoCtas.Count(c => c.Label == "Book a call"));
        Assert.Equal(2, rig.DemoAccounts.Count(a => a.Platform == SocialAccountPlatforms.LinkedInOrganization));
        Assert.Equal(2, rig.DemoProjects.Count);
        Assert.Single(rig.DemoClients);
    }

    // ----- A copy that fails -----

    [Fact]
    public async Task A_copy_that_fails_partway_is_answered_with_its_reason_and_code_records_nothing_and_the_next_read_finishes_it_without_doubles()
    {
        var rig = new Rig();
        rig.Ctas.FailCreate = 2;

        var (status, error, code) = Refusal(await rig.ReadAsDemo());

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
        Assert.Equal(StoreFailureCodes.StoreUnavailable, code);
        Assert.Contains("CTA library", error, StringComparison.Ordinal);
        Assert.Contains("\"Free audit\"", error, StringComparison.Ordinal);
        Assert.Contains("next read", error, StringComparison.Ordinal);
        Assert.Empty(rig.Workspaces.Filled);
        Assert.Null(rig.Workspaces.Rows[DemoWorkspace].DemoFilledAt);
        Assert.Single(rig.DemoCtas);
        Assert.Empty(rig.DemoAccounts);

        var answer = Answer(await rig.ReadAsDemo());

        Assert.Equal(Now, answer.GetProperty("workspace").GetProperty("demoFilledAt").GetDateTimeOffset());
        Assert.Equal(2, rig.DemoProjects.Count);
        Assert.Equal(2, rig.Repository.PagesOf(rig.CopyOf("Geek At Your Spot").Id).Count);
        Assert.Single(rig.Repository.Creates, c => c.ProjectId == rig.CopyOf("Geek At Your Spot").Id);
        Assert.Equal(2, rig.DemoCtas.Count);
        Assert.Equal(3, rig.DemoAccounts.Count);
        Assert.Equal([DemoWorkspace], rig.Workspaces.Filled);
    }

    [Fact]
    public async Task Content_creator_failing_mid_copy_is_answered_503_and_the_next_read_copies_the_pages_onto_the_project_already_made()
    {
        var rig = new Rig();
        var failed = false;
        rig.Repository.Fault = request =>
        {
            if (failed || !request.RequestUri!.AbsolutePath.EndsWith("/generated", StringComparison.Ordinal)) return null;
            failed = true;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        };

        var (status, error, code) = Refusal(await rig.ReadAsDemo());

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.StoreUnavailable), (status, code));
        Assert.Contains("Its projects", error, StringComparison.Ordinal);
        Assert.Empty(rig.Workspaces.Filled);
        var copy = rig.CopyOf("Geek At Your Spot");
        Assert.Empty(rig.Repository.PagesOf(copy.Id));
        Assert.Empty(rig.DemoCtas);

        Answer(await rig.ReadAsDemo());

        Assert.Equal(copy.Id, rig.CopyOf("Geek At Your Spot").Id);
        Assert.Equal(2, rig.DemoProjects.Count);
        Assert.Single(rig.Repository.Creates, c => c.ProjectId == copy.Id);
        Assert.Equal(2, rig.Repository.PagesOf(copy.Id).Count);
        Assert.Equal([DemoWorkspace], rig.Workspaces.Filled);
    }

    [Fact]
    public async Task An_account_the_store_refuses_fails_the_read_with_the_stores_own_code_and_nothing_is_recorded()
    {
        var rig = new Rig();
        rig.Accounts.DemoWorkspaces.Clear();

        var (status, error, code) = Refusal(await rig.ReadAsDemo());

        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), (status, code));
        Assert.Contains("Its accounts", error, StringComparison.Ordinal);
        Assert.Empty(rig.Workspaces.Filled);
        Assert.Empty(rig.DemoAccounts);
    }

    [Fact]
    public async Task A_row_the_copy_needed_and_did_not_find_is_a_conflict_never_not_found_which_would_send_the_demo_to_the_sign_up()
    {
        var rig = new Rig();
        rig.Workspaces.FillAnswer = Result<Workspace>.Failure("No workspace has that id.", StoreFailureCodes.NotFound);

        var (status, error, code) = Refusal(await rig.ReadAsDemo());

        Assert.Equal((StatusCodes.Status409Conflict, StoreFailureCodes.Conflict), (status, code));
        Assert.Contains("could not be recorded as done", error, StringComparison.Ordinal);
        Assert.Null(rig.Workspaces.Rows[DemoWorkspace].DemoFilledAt);
        Assert.Equal(StoreFailureCodes.Conflict, DemoData.AnsweredCode(StoreFailureCodes.NotFound));
        Assert.Equal(StoreFailureCodes.StoreUnavailable, DemoData.AnsweredCode(null));
        Assert.Equal(StoreFailureCodes.InvalidRequest, DemoData.AnsweredCode(StoreFailureCodes.InvalidRequest));
    }

    [Fact]
    public async Task Two_of_the_rag_owners_projects_with_one_name_and_site_each_get_their_own_copy_found_again_by_source_not_name()
    {
        var rig = new Rig();
        var sources = rig.Repository.Projects.Values.Count(p => p.Writers.Contains(RagOwner.ToString()));
        var twin = new Creator.Project(rig.Repository.Projects[MonthEnd].Row with { Id = Guid.NewGuid(), Code = null }, Guid.NewGuid());
        twin.Writers.Add(RagOwner.ToString());
        rig.Repository.Projects[twin.Row.Id] = twin;

        Answer(await rig.ReadAsDemo());
        Assert.Equal(sources + 1, rig.DemoProjects.Count);
        Assert.Equal(2, rig.DemoProjects.Count(p => p.Name == rig.Repository.Projects[MonthEnd].Row.Name));

        rig.Workspaces.Rows[DemoWorkspace] = rig.Workspaces.Rows[DemoWorkspace] with { DemoFilledAt = null };
        Answer(await rig.ReadAsDemo());
        Assert.Equal(sources + 1, rig.DemoProjects.Count);
    }

    [Theory]
    [InlineData(false, "Nobody holding GeekOAuth's operator role")]
    [InlineData(true, "holds the operator role itself")]
    public async Task Without_an_operator_to_copy_from_the_demos_read_fails_not_configured_and_nothing_is_written(bool demoIsOperator, string says)
    {
        var rig = new Rig();
        rig.Workspaces.OperatorWorkspace = demoIsOperator ? DemoWorkspace : null;

        var (status, error, code) = Refusal(await rig.ReadAsDemo());

        Assert.Equal((StatusCodes.Status503ServiceUnavailable, StoreFailureCodes.NotConfigured), (status, code));
        Assert.Contains(says, error, StringComparison.Ordinal);
        Assert.Empty(rig.Repository.Writes);
        Assert.Empty(rig.Ctas.Tried);
        Assert.Empty(rig.Workspaces.Filled);
    }

    // ----- Only the demo's workspace -----

    [Fact]
    public async Task A_workspace_that_is_not_the_demos_is_never_filled_and_nothing_is_read_or_copied()
    {
        var rig = new Rig();

        var answer = Answer(await rig.Read(RagOwner, "jeff@geekatyourspot.com"));
        var refused = await rig.Data().FillAsync(rig.Workspaces.Rows[RagWorkspace], default);

        Assert.False(answer.GetProperty("workspace").GetProperty("demo").GetBoolean());
        Assert.Equal(JsonValueKind.Null, answer.GetProperty("workspace").GetProperty("demoFilledAt").ValueKind);
        Assert.Equal(StoreFailureCodes.Forbidden, refused.ErrorCode);
        Assert.Empty(rig.Repository.Requests);
        Assert.Empty(rig.Ctas.Tried);
        Assert.DoesNotContain(rig.Accounts.Calls, call => call.StartsWith("connect", StringComparison.Ordinal));
        Assert.Empty(rig.Workspaces.Filled);
    }

    [Fact]
    public void A_copys_idempotency_key_is_the_same_for_the_same_demo_and_project_and_differs_for_any_other()
    {
        Assert.Equal(DemoProjects.CopyKey(DemoOwner, Consulting), DemoProjects.CopyKey(DemoOwner, Consulting));
        Assert.NotEqual(DemoProjects.CopyKey(DemoOwner, Consulting), DemoProjects.CopyKey(DemoOwner, MonthEnd));
        Assert.NotEqual(DemoProjects.CopyKey(DemoOwner, Consulting), DemoProjects.CopyKey(RagOwner, Consulting));
        Assert.NotEqual(Guid.Empty, DemoProjects.CopyKey(DemoOwner, Consulting));
    }
}
