using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Voice;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Publishing;

public sealed class SprintBMultiWorkspaceAndReviewTests
{
    private static readonly Guid AgencyOwnerId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid EditorId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid InvitedUserId = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid OutsiderId = Guid.Parse("10000000-0000-0000-0000-000000000099");

    private static ControllerContext SignedIn(Guid userId, string name, string email, Guid? workspaceHeader = null, string? rawWorkspaceHeader = null)
    {
        var identity = new ClaimsIdentity("Bearer");
        identity.AddClaim(new Claim("sub", userId.ToString("D")));
        identity.AddClaim(new Claim("name", name));
        identity.AddClaim(new Claim("email", email));
        var ctx = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        if (workspaceHeader is { } wid)
            ctx.Request.Headers[StoreAnswers.WorkspaceIdHeader] = wid.ToString("D");
        else if (rawWorkspaceHeader is not null)
            ctx.Request.Headers[StoreAnswers.WorkspaceIdHeader] = rawWorkspaceHeader;
        return new ControllerContext { HttpContext = ctx };
    }

    private static int StatusOf(IActionResult result) => result switch
    {
        OkObjectResult => 200,
        FileResult => 200,
        ObjectResult obj => obj.StatusCode ?? 200,
        StatusCodeResult status => status.StatusCode,
        _ => throw new InvalidOperationException($"Unexpected result type: {result.GetType().Name}"),
    };

    private static JsonElement ToWebJson(object? value) =>
        JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    // ----- 1. Multi-Workspace Header Resolution & Tenant Isolation -----

    [Fact]
    public async Task Workspace_header_switches_active_workspace_and_fails_closed_for_non_members()
    {
        var store = new InMemoryMultiWorkspaceStore();
        var wsA = store.AddWorkspace(AgencyOwnerId, "Agency HQ");
        var wsB = store.AddWorkspace(AgencyOwnerId, "Acme Client");
        var wsForeign = store.AddWorkspace(OutsiderId, "Foreign Org");

        var controller = new WorkspaceController(store, store, new StubMediaLibraryStore(), new StubDemoData(), store);

        // Default (no header) resolves primary workspace A.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com");
        var defaultRes = Assert.IsType<OkObjectResult>(await controller.Get(default));
        var defaultJson = ToWebJson(defaultRes.Value);
        Assert.Equal(wsA.Id.ToString("D"), defaultJson.GetProperty("workspace").GetProperty("id").GetString());

        // Explicit header for workspace B switches cleanly.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com", workspaceHeader: wsB.Id);
        var switchedRes = Assert.IsType<OkObjectResult>(await controller.Get(default));
        var switchedJson = ToWebJson(switchedRes.Value);
        Assert.Equal(wsB.Id.ToString("D"), switchedJson.GetProperty("workspace").GetProperty("id").GetString());
        Assert.Equal("Acme Client", switchedJson.GetProperty("workspace").GetProperty("name").GetString());

        // Explicit header for a workspace the user does not belong to fails closed with 403.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com", workspaceHeader: wsForeign.Id);
        Assert.Equal(403, StatusOf(await controller.Get(default)));

        // Malformed header fails closed with 400.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com", rawWorkspaceHeader: "not-a-guid");
        Assert.Equal(400, StatusOf(await controller.Get(default)));

        // GET /api/workspace/all lists both workspaces for AgencyOwnerId.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com");
        var allRes = Assert.IsType<OkObjectResult>(await controller.ListAll(default));
        var allJson = ToWebJson(allRes.Value);
        Assert.Equal(2, allJson.GetArrayLength());
    }

    [Fact]
    public async Task Create_client_workspace_allows_agency_owner_and_refuses_editor_or_demo()
    {
        var store = new InMemoryMultiWorkspaceStore();
        var wsA = store.AddWorkspace(AgencyOwnerId, "Agency HQ");
        store.AddMember(wsA.Id, EditorId, WorkspaceRoles.Editor);

        var controller = new WorkspaceController(store, store, new StubMediaLibraryStore(), new StubDemoData(), store);

        // Owner creates a new client workspace.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com");
        var created = Assert.IsType<OkObjectResult>(await controller.CreateClient(new WorkspaceController.CreateWorkspaceRequest("Beacon Dental"), default));
        var createdJson = ToWebJson(created.Value);
        Assert.Equal("Beacon Dental", createdJson.GetProperty("workspace").GetProperty("name").GetString());
        Assert.Equal(WorkspaceRoles.Owner, createdJson.GetProperty("role").GetString());

        // Editor cannot create additional client workspaces.
        controller.ControllerContext = SignedIn(EditorId, "Ed", "ed@agency.com");
        Assert.Equal(403, StatusOf(await controller.CreateClient(new WorkspaceController.CreateWorkspaceRequest("Unauthorized Client"), default)));

        // Demo account cannot create additional client workspaces.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Demo", DemoSignIn.Email);
        Assert.Equal(403, StatusOf(await controller.CreateClient(new WorkspaceController.CreateWorkspaceRequest("Demo Client"), default)));
    }

    // ----- 2. Email Team Invitations Lifecycle -----

    [Fact]
    public async Task Email_invites_create_send_preview_accept_and_revoke_with_rbac()
    {
        var store = new InMemoryMultiWorkspaceStore();
        var ws = store.AddWorkspace(AgencyOwnerId, "Acme Agency");
        store.AddMember(ws.Id, EditorId, WorkspaceRoles.Editor);

        var mailer = new FakeEmailSender();
        var invites = new InMemoryInviteStore(store);
        var controller = new WorkspaceInvitesController(store, store, invites, NullLogger<WorkspaceInvitesController>.Instance, mailer);

        // Editor cannot create an invite.
        controller.ControllerContext = SignedIn(EditorId, "Ed", "ed@agency.com");
        Assert.Equal(403, StatusOf(await controller.Create(new WorkspaceInvitesController.CreateInviteRequest("new@client.com", WorkspaceRoles.Reviewer), default)));

        // Owner creates an invite; email is sent via IEmailSender and invitePath is returned.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com");
        var createdObj = Assert.IsType<OkObjectResult>(await controller.Create(
            new WorkspaceInvitesController.CreateInviteRequest("Sam@Client.com", WorkspaceRoles.Reviewer, "https://social.example.com"), default));
        var created = Assert.IsType<WorkspaceInvitesController.CreatedInviteResponse>(createdObj.Value);
        Assert.True(created.EmailSent);
        Assert.Equal("sam@client.com", created.Invite.Email);
        Assert.Equal(WorkspaceRoles.Reviewer, created.Invite.Role);
        Assert.StartsWith("/invite/", created.InvitePath);
        Assert.Single(mailer.Sent);
        Assert.Equal("sam@client.com", mailer.Sent[0].To);
        Assert.Contains($"https://social.example.com{created.InvitePath}", mailer.Sent[0].TextBody);

        // Anonymous preview works and reports valid pending status.
        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var previewObj = Assert.IsType<OkObjectResult>(await controller.Preview(created.Token, default));
        var preview = Assert.IsType<WorkspaceInvitesController.InvitePreviewResponse>(previewObj.Value);
        Assert.True(preview.Valid);
        Assert.Equal("pending", preview.Status);
        Assert.Equal("Acme Agency", preview.WorkspaceName);
        Assert.Equal(WorkspaceRoles.Reviewer, preview.Role);

        // Signed-in invitee accepts invitation and is added to workspace_members with displayName + email.
        controller.ControllerContext = SignedIn(InvitedUserId, "Sam Reviewer", "sam@client.com");
        var acceptedObj = Assert.IsType<OkObjectResult>(await controller.Accept(created.Token, default));
        var acceptedJson = ToWebJson(acceptedObj.Value);
        Assert.Equal(ws.Id.ToString("D"), acceptedJson.GetProperty("workspace").GetProperty("id").GetString());
        Assert.Equal(WorkspaceRoles.Reviewer, acceptedJson.GetProperty("role").GetString());
        Assert.Equal("Sam Reviewer", acceptedJson.GetProperty("member").GetProperty("displayName").GetString());
        Assert.Equal("sam@client.com", acceptedJson.GetProperty("member").GetProperty("email").GetString());

        // Second accept attempt fails with 409 Conflict (single-use).
        Assert.Equal(409, StatusOf(await controller.Accept(created.Token, default)));

        // Creating a second invite and revoking it marks preview invalid/revoked.
        controller.ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com");
        var second = Assert.IsType<WorkspaceInvitesController.CreatedInviteResponse>(
            Assert.IsType<OkObjectResult>(await controller.Create(new WorkspaceInvitesController.CreateInviteRequest("revoke@client.com", WorkspaceRoles.Editor), default)).Value);
        Assert.Equal(200, StatusOf(await controller.Revoke(second.Invite.Id, default)));

        controller.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() };
        var revokedPreview = Assert.IsType<WorkspaceInvitesController.InvitePreviewResponse>(
            Assert.IsType<OkObjectResult>(await controller.Preview(second.Token, default)).Value);
        Assert.False(revokedPreview.Valid);
        Assert.Equal("revoked", revokedPreview.Status);
    }

    // ----- 3. Public Client Review Full Media Streaming -----

    [Fact]
    public async Task Public_review_portal_reports_and_streams_video_pdf_carousel_and_slide_images()
    {
        var wsId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var videoMediaId = Guid.NewGuid();
        var pdfMediaId = Guid.NewGuid();
        var slide1Id = Guid.NewGuid();
        var slide2Id = Guid.NewGuid();

        var videoDraft = MakeDraft(wsId, runId, PostTypes.ShortVideo, videoMediaId, null);
        var pdfDraft = MakeDraft(wsId, runId, PostTypes.CarouselPdf, pdfMediaId, null);
        var slidesDraft = MakeDraft(wsId, runId, PostTypes.CarouselImages, slide1Id, [slide1Id, slide2Id]);

        const string rawToken = "review-secret-token-1234567890";
        var link = new ClientReviewLink(
            Guid.NewGuid(),
            wsId,
            [videoDraft.Id, pdfDraft.Id, slidesDraft.Id],
            "Sprint B Review",
            DateTimeOffset.UtcNow.AddDays(7),
            null,
            AgencyOwnerId,
            DateTimeOffset.UtcNow);

        var vps = new FakeVpsMediaClient(new Dictionary<(Guid, Guid), (byte[] Bytes, string ContentType)>
        {
            [(wsId, videoMediaId)] = ([0x00, 0x00, 0x00, 0x18], "video/mp4"),
            [(wsId, pdfMediaId)] = ("%PDF-1.7"u8.ToArray(), "application/pdf"),
            [(wsId, slide1Id)] = ([0xFF, 0xD8, 0xFF, 0xE0], "image/jpeg"),
            [(wsId, slide2Id)] = ([0xFF, 0xD8, 0xFF, 0xE1], "image/jpeg"),
        });

        var controller = new PublicClientReviewController(
            new FakeReviewLinkStore(link, DraftReviewController.HashReviewToken(rawToken), [videoDraft, pdfDraft, slidesDraft]),
            new FakeApprovalStore(),
            new GeekAPI.Services.ContentCreator.Guardrail.DraftCopyValidator(),
            new NoOpAgentRunNotifier(),
            drawnMedia: null,
            vpsMedia: vps)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        var portalObj = Assert.IsType<OkObjectResult>(await controller.GetReview(rawToken, default));
        var portalJson = ToWebJson(portalObj.Value);
        var draftsJson = portalJson.GetProperty("drafts");
        Assert.Equal(3, draftsJson.GetArrayLength());

        Assert.True(draftsJson[0].GetProperty("hasVideo").GetBoolean());
        Assert.False(draftsJson[0].GetProperty("hasCarouselPdf").GetBoolean());
        Assert.Equal(0, draftsJson[0].GetProperty("carouselSlideCount").GetInt32());

        Assert.False(draftsJson[1].GetProperty("hasVideo").GetBoolean());
        Assert.True(draftsJson[1].GetProperty("hasCarouselPdf").GetBoolean());
        Assert.Equal(0, draftsJson[1].GetProperty("carouselSlideCount").GetInt32());

        Assert.False(draftsJson[2].GetProperty("hasVideo").GetBoolean());
        Assert.False(draftsJson[2].GetProperty("hasCarouselPdf").GetBoolean());
        Assert.Equal(2, draftsJson[2].GetProperty("carouselSlideCount").GetInt32());

        var videoFile = Assert.IsType<FileContentResult>(await controller.GetScopedVideo(rawToken, videoDraft.Id, default));
        Assert.Equal("video/mp4", videoFile.ContentType);
        Assert.True(videoFile.EnableRangeProcessing);

        var pdfFile = Assert.IsType<FileContentResult>(await controller.GetScopedCarouselPdf(rawToken, pdfDraft.Id, default));
        Assert.Equal("application/pdf", pdfFile.ContentType);

        var slideFile = Assert.IsType<FileContentResult>(await controller.GetScopedSlide(rawToken, slidesDraft.Id, 1, default));
        Assert.Equal("image/jpeg", slideFile.ContentType);

        // Out-of-range slide index returns 404.
        Assert.Equal(404, StatusOf(await controller.GetScopedSlide(rawToken, slidesDraft.Id, 5, default)));
    }

    [Fact]
    public async Task Create_review_link_sends_optional_email_and_rejects_invalid_email()
    {
        var store = new InMemoryMultiWorkspaceStore();
        var ws = store.AddWorkspace(AgencyOwnerId, "Beacon Marketing");
        var draft = MakeDraft(ws.Id, Guid.NewGuid(), PostTypes.AuthorityPost, null, null);
        var mailer = new FakeEmailSender();
        var reviewLinkStore = new WritableFakeReviewLinkStore();

        var controller = new DraftReviewController(
            store,
            store,
            new StubDraftStore(draft),
            new FakeApprovalStore(),
            reviewLinkStore,
            new GeekAPI.Services.ContentCreator.Guardrail.DraftCopyValidator(),
            new NoOpAgentRunNotifier(),
            approvedDrafts: null,
            emailSender: mailer)
        {
            ControllerContext = SignedIn(AgencyOwnerId, "Jeff", "jeff@agency.com"),
        };

        // Invalid email fails closed with 400.
        Assert.Equal(400, StatusOf(await controller.CreateReviewLink(
            new DraftReviewController.CreateReviewLinkRequest([draft.Id], "Client", 7, "not-an-email"), default)));

        // Valid email sends review link email and sets EmailSent = true.
        var ok = Assert.IsType<OkObjectResult>(await controller.CreateReviewLink(
            new DraftReviewController.CreateReviewLinkRequest([draft.Id], "Acme Client", 7, "client@acme.com", "https://portal.agency.com"), default));
        var view = Assert.IsType<DraftReviewController.CreatedReviewLinkView>(ok.Value);
        Assert.True(view.EmailSent);
        Assert.Single(mailer.Sent);
        Assert.Equal("client@acme.com", mailer.Sent[0].To);
        Assert.Contains($"https://portal.agency.com{view.ReviewPath}", mailer.Sent[0].TextBody);
    }

    private static AgentRunDraft MakeDraft(Guid wsId, Guid runId, string postType, Guid? mediaId, IReadOnlyList<Guid>? slides) =>
        new(
            Guid.NewGuid(),
            wsId,
            runId,
            "manual",
            "instagram",
            postType,
            "Test draft",
            "Caption body",
            mediaId,
            null,
            null,
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow,
            ReviewState: DraftReviewStates.InReview,
            SlideMediaIds: slides);

    // ----- In-Memory Fakes -----

    private sealed class InMemoryMultiWorkspaceStore : IWorkspaceStore, IOperatorWorkspaces, IWorkspaceMemberStore
    {
        private readonly Dictionary<Guid, Workspace> _workspaces = new();
        private readonly List<WorkspaceMember> _members = [];

        public Workspace AddWorkspace(Guid ownerUserId, string name, bool demo = false)
        {
            var ws = new Workspace(Guid.NewGuid(), ownerUserId, name, 50_000_000, DateTimeOffset.UtcNow, demo, null, null, null);
            _workspaces[ws.Id] = ws;
            _members.Add(new WorkspaceMember(Guid.NewGuid(), ws.Id, ownerUserId, WorkspaceRoles.Owner, ownerUserId, DateTimeOffset.UtcNow));
            return ws;
        }

        public void AddMember(Guid workspaceId, Guid userId, string role, string? displayName = null, string? email = null) =>
            _members.Add(new WorkspaceMember(Guid.NewGuid(), workspaceId, userId, role, AgencyOwnerId, DateTimeOffset.UtcNow, displayName, email));

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default)
        {
            var found = _workspaces.Values.FirstOrDefault(w => w.OwnerUserId == ownerUserId);
            return Task.FromResult(found is null ? Result<Workspace>.Failure("Not found", StoreFailureCodes.NotFound) : Result<Workspace>.Success(found));
        }

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_workspaces.TryGetValue(workspaceId, out var ws)
                ? Result<Workspace>.Success(ws)
                : Result<Workspace>.Failure("Not found", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(AddWorkspace(command.OwnerUserId, command.Name, command.Demo)));

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => GetAsync(workspaceId, ct);
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => GetAsync(workspaceId, ct);
        public Task<Result<Workspace>> AcceptAiConsentAsync(Guid workspaceId, CancellationToken ct = default) => GetAsync(workspaceId, ct);
        public Task<Result<Workspace>> SetOperatorAsync(Guid workspaceId, bool isOperator, CancellationToken ct = default) => GetAsync(workspaceId, ct);
        public Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Failure("None", StoreFailureCodes.NotFound));

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            var m = _members.FirstOrDefault(x => x.UserId == userId);
            return Task.FromResult(m is null
                ? Result<WorkspaceMembership>.Failure("No workspace", StoreFailureCodes.NotFound)
                : Result<WorkspaceMembership>.Success(new WorkspaceMembership(_workspaces[m.WorkspaceId], m)));
        }

        public Task<Result<IReadOnlyList<WorkspaceMembership>>> ListMembershipsForUserAsync(Guid userId, CancellationToken ct = default)
        {
            IReadOnlyList<WorkspaceMembership> list = _members
                .Where(m => m.UserId == userId)
                .Select(m => new WorkspaceMembership(_workspaces[m.WorkspaceId], m))
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<WorkspaceMembership>>.Success(list));
        }

        public Task<Result<WorkspaceMembership>> GetMembershipForUserInWorkspaceAsync(Guid userId, Guid workspaceId, CancellationToken ct = default)
        {
            var m = _members.FirstOrDefault(x => x.UserId == userId && x.WorkspaceId == workspaceId);
            return Task.FromResult(m is null
                ? Result<WorkspaceMembership>.Failure("Not a member", StoreFailureCodes.NotFound)
                : Result<WorkspaceMembership>.Success(new WorkspaceMembership(_workspaces[m.WorkspaceId], m)));
        }

        public Task<Result<WorkspaceMembership>> CreateAdditionalWorkspaceAsync(CreateClientWorkspaceCommand command, CancellationToken ct = default)
        {
            var ws = new Workspace(Guid.NewGuid(), command.OwnerUserId, command.Name, 50_000_000, DateTimeOffset.UtcNow, command.Demo, null, null, null);
            _workspaces[ws.Id] = ws;
            var m = new WorkspaceMember(Guid.NewGuid(), ws.Id, command.OwnerUserId, WorkspaceRoles.Owner, command.OwnerUserId, DateTimeOffset.UtcNow, command.OwnerDisplayName, command.OwnerEmail);
            _members.Add(m);
            return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(ws, m)));
        }

        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceMember>>.Success((IReadOnlyList<WorkspaceMember>)_members.Where(m => m.WorkspaceId == workspaceId).ToList()));

        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default)
        {
            var m = new WorkspaceMember(Guid.NewGuid(), workspaceId, command.UserId, command.Role, command.InvitedByUserId, DateTimeOffset.UtcNow, command.DisplayName, command.Email);
            _members.RemoveAll(x => x.WorkspaceId == workspaceId && x.UserId == command.UserId);
            _members.Add(m);
            return Task.FromResult(Result<WorkspaceMember>.Success(m));
        }

        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(_members.RemoveAll(x => x.WorkspaceId == workspaceId && x.UserId == userId) > 0));
    }

    private sealed class InMemoryInviteStore(InMemoryMultiWorkspaceStore workspaces) : IWorkspaceInviteStore
    {
        private readonly List<(WorkspaceInvite Invite, string TokenHash)> _items = [];

        public async Task<Result<WorkspaceInvite>> CreateInviteAsync(Guid workspaceId, CreateWorkspaceInviteCommand command, CancellationToken ct = default)
        {
            var ws = await workspaces.GetAsync(workspaceId, ct);
            if (!ws.IsSuccess) return Result<WorkspaceInvite>.Failure("No workspace", StoreFailureCodes.NotFound);
            var inv = new WorkspaceInvite(Guid.NewGuid(), workspaceId, command.Email, command.Role, command.InvitedByUserId, command.ExpiresAt, null, null, null, DateTimeOffset.UtcNow, ws.Value!.Name);
            _items.Add((inv, command.TokenHash));
            return Result<WorkspaceInvite>.Success(inv);
        }

        public Task<Result<IReadOnlyList<WorkspaceInvite>>> ListInvitesAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceInvite>>.Success((IReadOnlyList<WorkspaceInvite>)_items.Where(x => x.Invite.WorkspaceId == workspaceId).Select(x => x.Invite).ToList()));

        public Task<Result<bool>> RevokeInviteAsync(Guid workspaceId, Guid inviteId, CancellationToken ct = default)
        {
            var idx = _items.FindIndex(x => x.Invite.WorkspaceId == workspaceId && x.Invite.Id == inviteId);
            if (idx < 0) return Task.FromResult(Result<bool>.Failure("Not found", StoreFailureCodes.NotFound));
            var (inv, hash) = _items[idx];
            _items[idx] = (inv with { RevokedAt = DateTimeOffset.UtcNow }, hash);
            return Task.FromResult(Result<bool>.Success(true));
        }

        public Task<Result<WorkspaceInvite>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default)
        {
            var match = _items.FirstOrDefault(x => x.TokenHash == tokenHash);
            return Task.FromResult(match.Invite is null
                ? Result<WorkspaceInvite>.Failure("Not found", StoreFailureCodes.NotFound)
                : Result<WorkspaceInvite>.Success(match.Invite));
        }

        public async Task<Result<WorkspaceMembership>> AcceptInviteAsync(string tokenHash, AcceptWorkspaceInviteCommand command, CancellationToken ct = default)
        {
            var idx = _items.FindIndex(x => x.TokenHash == tokenHash);
            if (idx < 0) return Result<WorkspaceMembership>.Failure("Not found", StoreFailureCodes.NotFound);
            var (inv, hash) = _items[idx];
            if (inv.RevokedAt is not null) return Result<WorkspaceMembership>.Failure("Revoked", StoreFailureCodes.Conflict);
            if (inv.AcceptedAt is not null) return Result<WorkspaceMembership>.Failure("Already accepted", StoreFailureCodes.Conflict);
            if (inv.ExpiresAt <= DateTimeOffset.UtcNow) return Result<WorkspaceMembership>.Failure("Expired", StoreFailureCodes.Conflict);

            var ws = await workspaces.GetAsync(inv.WorkspaceId, ct);
            var member = await workspaces.UpsertMemberAsync(inv.WorkspaceId, new UpsertWorkspaceMemberCommand(command.UserId, inv.Role, inv.InvitedByUserId, command.DisplayName, command.Email ?? inv.Email), ct);
            _items[idx] = (inv with { AcceptedAt = DateTimeOffset.UtcNow, AcceptedByUserId = command.UserId }, hash);
            return Result<WorkspaceMembership>.Success(new WorkspaceMembership(ws.Value!, member.Value!));
        }
    }

    private sealed class FakeEmailSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public Task<Result<string>> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Add(message);
            return Task.FromResult(Result<string>.Success("msg_123"));
        }
        public Task<Result<bool>> CancelAsync(string messageId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(true));
    }

    private sealed class StubMediaLibraryStore : IMediaLibraryStore
    {
        public Task<Result<MediaLibrary>> GetAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<MediaLibrary>.Failure("None", StoreFailureCodes.NotFound));
        public Task<Result<MediaLibrary>> SetAsync(Guid workspaceId, SetMediaLibraryCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<MediaLibrary>> SetLogosFolderAsync(Guid workspaceId, SetLogosFolderCommand command, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class StubDemoData : IDemoData
    {
        public Task<Result<Workspace>> FillAsync(Workspace demoWorkspace, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(demoWorkspace));
    }

    private sealed class FakeReviewLinkStore(ClientReviewLink link, string tokenHash, IReadOnlyList<AgentRunDraft> drafts) : IClientReviewLinkStore
    {
        public Task<Result<ClientReviewLink>> CreateAsync(Guid workspaceId, CreateClientReviewLinkCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<IReadOnlyList<ClientReviewLink>>> ListAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<IReadOnlyList<ClientReviewLink>>.Success((IReadOnlyList<ClientReviewLink>)[link]));
        public Task<Result<ClientReviewLinkLookup>> GetByTokenHashAsync(string hash, CancellationToken ct = default) =>
            Task.FromResult(string.Equals(hash, tokenHash, StringComparison.OrdinalIgnoreCase)
                ? Result<ClientReviewLinkLookup>.Success(new ClientReviewLinkLookup(link, drafts, []))
                : Result<ClientReviewLinkLookup>.Failure("Not found", StoreFailureCodes.NotFound));
        public Task<Result<ClientReviewLink>> RevokeAsync(Guid workspaceId, Guid linkId, CancellationToken ct = default) => Task.FromResult(Result<ClientReviewLink>.Success(link));
    }

    private sealed class FakeApprovalStore : IDraftApprovalStore
    {
        public Task<Result<AgentRunDraft>> TransitionReviewAsync(Guid workspaceId, Guid draftId, TransitionDraftReviewCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<IReadOnlyList<ApprovalEvent>>> ListApprovalEventsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<ApprovalEvent>>.Success((IReadOnlyList<ApprovalEvent>)[]));
        public Task<Result<IReadOnlyList<DraftComment>>> ListCommentsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<DraftComment>>.Success((IReadOnlyList<DraftComment>)[]));
        public Task<Result<DraftComment>> AddCommentAsync(Guid workspaceId, Guid draftId, CreateDraftCommentCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<DraftComment>> ResolveCommentAsync(Guid workspaceId, Guid draftId, Guid commentId, ResolveDraftCommentCommand command, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class NoOpAgentRunNotifier : GeekAPI.Services.ContentCreator.MultiAgent.IAgentRunNotifier
    {
        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepSeq, CancellationToken ct) => Task.CompletedTask;
        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;
        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct) => Task.CompletedTask;
        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => Task.CompletedTask;
        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeVpsMediaClient(Dictionary<(Guid WorkspaceId, Guid MediaId), (byte[] Bytes, string ContentType)> files) : IVpsMediaClient
    {
        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => Task.FromResult(Result<bool>.Success(true));
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotImplementedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) =>
            Task.FromResult(files.TryGetValue((workspaceId, mediaId), out var item)
                ? Result<byte[]>.Success(item.Bytes)
                : Result<byte[]>.Failure("Not found", StoreFailureCodes.NotFound));
    }

    private sealed class WritableFakeReviewLinkStore : IClientReviewLinkStore
    {
        public Task<Result<ClientReviewLink>> CreateAsync(Guid workspaceId, CreateClientReviewLinkCommand command, CancellationToken ct = default) =>
            Task.FromResult(Result<ClientReviewLink>.Success(
                new ClientReviewLink(Guid.NewGuid(), workspaceId, command.DraftIds, command.RecipientLabel, command.ExpiresAt, null, command.CreatedByUserId, DateTimeOffset.UtcNow)));
        public Task<Result<IReadOnlyList<ClientReviewLink>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<ClientReviewLink>>.Success((IReadOnlyList<ClientReviewLink>)[]));
        public Task<Result<ClientReviewLinkLookup>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default) =>
            Task.FromResult(Result<ClientReviewLinkLookup>.Failure("Not found", StoreFailureCodes.NotFound));
        public Task<Result<ClientReviewLink>> RevokeAsync(Guid workspaceId, Guid linkId, CancellationToken ct = default) =>
            Task.FromResult(Result<ClientReviewLink>.Failure("Not found", StoreFailureCodes.NotFound));
    }

    private sealed class StubDraftStore(params AgentRunDraft[] drafts) : IAgentRunDraftStore
    {
        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success((IReadOnlyList<AgentRunDraft>)drafts.Where(d => d.WorkspaceId == workspaceId).Take(limit).ToList()));
        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(drafts.FirstOrDefault(d => d.WorkspaceId == workspaceId && d.Id == draftId) is { } d
                ? Result<AgentRunDraft>.Success(d)
                : Result<AgentRunDraft>.Failure("Not found", StoreFailureCodes.NotFound));
        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<EditedDraft>> UpdateWithAuditAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
