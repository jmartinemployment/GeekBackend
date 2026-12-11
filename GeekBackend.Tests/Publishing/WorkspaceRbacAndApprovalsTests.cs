using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Middleware;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Publishing;

public sealed class WorkspaceRbacAndApprovalsTests
{
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly Guid OwnerUser = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid AdminUser = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid EditorUser = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid ReviewerUser = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid GuestUser = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid OtherWorkspaceOwner = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private static string Source(params string[] path) => File.ReadAllText(Path.GetFullPath(Path.Combine(
        [AppContext.BaseDirectory, "..", "..", "..", "..", .. path])));

    private static ControllerContext SignedIn(Guid userId, string name = "Test Member")
    {
        var identity = new ClaimsIdentity("Bearer");
        identity.AddClaim(new Claim("sub", userId.ToString("D")));
        identity.AddClaim(new Claim("name", name));
        return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
    }

    private static int StatusOf(IActionResult result) => result switch
    {
        OkObjectResult => 200,
        ObjectResult obj => obj.StatusCode ?? 200,
        StatusCodeResult status => status.StatusCode,
        _ => throw new InvalidOperationException($"Unexpected result type: {result.GetType().Name}"),
    };

    // ----- 1. RBAC Permission Matrix -----

    [Theory]
    [InlineData(WorkspaceRoles.Owner, WorkspacePermission.ManageWorkspace, true)]
    [InlineData(WorkspaceRoles.Owner, WorkspacePermission.ManageMembers, true)]
    [InlineData(WorkspaceRoles.Owner, WorkspacePermission.ManageAccounts, true)]
    [InlineData(WorkspaceRoles.Owner, WorkspacePermission.ManageBrandBrain, true)]
    [InlineData(WorkspaceRoles.Owner, WorkspacePermission.ApproveOrRequestChanges, true)]
    [InlineData(WorkspaceRoles.Owner, WorkspacePermission.ReleasePosts, true)]
    [InlineData(WorkspaceRoles.Admin, WorkspacePermission.ManageWorkspace, false)]
    [InlineData(WorkspaceRoles.Admin, WorkspacePermission.ManageMembers, true)]
    [InlineData(WorkspaceRoles.Admin, WorkspacePermission.ManageAccounts, true)]
    [InlineData(WorkspaceRoles.Admin, WorkspacePermission.ManageBrandBrain, true)]
    [InlineData(WorkspaceRoles.Admin, WorkspacePermission.ApproveOrRequestChanges, true)]
    [InlineData(WorkspaceRoles.Admin, WorkspacePermission.ReleasePosts, true)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ProposeBrandFacts, true)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ApproveBrandFacts, false)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ManageBrandBrain, false)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.StartRuns, true)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.EditDrafts, true)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.SubmitForReview, true)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ApproveOrRequestChanges, false)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ScheduleApprovedDrafts, true)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ReleasePosts, false)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ManageMembers, false)]
    [InlineData(WorkspaceRoles.Editor, WorkspacePermission.ManageAccounts, false)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.ApproveBrandFacts, true)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.ProposeBrandFacts, false)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.ManageBrandBrain, false)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.StartRuns, false)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.EditDrafts, false)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.CommentOnDrafts, true)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.ApproveOrRequestChanges, true)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.ScheduleApprovedDrafts, true)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.ReleasePosts, true)]
    [InlineData(WorkspaceRoles.Reviewer, WorkspacePermission.ManageMembers, false)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.CommentOnDrafts, true)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.ApproveOrRequestChanges, true)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.ViewWorkspace, false)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.ViewBrandBrain, false)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.ScheduleApprovedDrafts, false)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.ReleasePosts, false)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.ManageAccounts, false)]
    [InlineData(WorkspaceRoles.ClientGuest, WorkspacePermission.ManageMembers, false)]
    public void Role_permission_matrix_matches_specification(string role, WorkspacePermission permission, bool expected)
    {
        Assert.Equal(expected, WorkspaceRbac.Allows(role, permission));
    }

    // ----- 2. Brand Brain & Team RBAC Enforcement -----

    [Fact]
    public async Task Brand_brain_and_team_controllers_enforce_role_permissions_and_workspace_isolation()
    {
        var store = new InMemoryRbacStore();
        var brandController = new WorkspaceBrandController(store, store, store);
        var teamController = new WorkspaceTeamController(store, store);

        // Editor can propose facts, cannot edit profile, cannot approve facts, cannot manage team.
        brandController.ControllerContext = SignedIn(EditorUser, "Editor One");
        teamController.ControllerContext = SignedIn(EditorUser, "Editor One");
        Assert.Equal(200, StatusOf(await brandController.CreateFact(new CreateBrandFactCommand(store.BaseProfileIdA, BrandFactCategories.ProductSpec, "We serve small businesses.", "https://example.com"), default)));
        Assert.Equal(403, StatusOf(await brandController.UpsertBaseProfile(new UpsertBrandProfileCommand("Acme", "Acme", "acme.com"), default)));
        Assert.Equal(403, StatusOf(await brandController.UpdateFactStatus(store.Facts[0].Id, new WorkspaceBrandController.FactStatusRequest(BrandFactStatuses.Approved), default)));
        Assert.Equal(403, StatusOf(await teamController.Upsert(new WorkspaceTeamController.UpsertMemberRequest(Guid.NewGuid(), WorkspaceRoles.Editor), default)));

        // Reviewer can approve facts, cannot propose facts, cannot edit profile.
        brandController.ControllerContext = SignedIn(ReviewerUser, "Reviewer One");
        Assert.Equal(200, StatusOf(await brandController.UpdateFactStatus(store.Facts[0].Id, new WorkspaceBrandController.FactStatusRequest(BrandFactStatuses.Approved), default)));
        Assert.Equal(403, StatusOf(await brandController.CreateFact(new CreateBrandFactCommand(store.BaseProfileIdA, BrandFactCategories.ProductSpec, "Another claim."), default)));
        Assert.Equal(403, StatusOf(await brandController.UpsertBaseProfile(new UpsertBrandProfileCommand("Acme", "Acme", "acme.com"), default)));

        // Client guest cannot view Brand Brain or Team roster.
        brandController.ControllerContext = SignedIn(GuestUser, "Client Guest");
        teamController.ControllerContext = SignedIn(GuestUser, "Client Guest");
        Assert.Equal(403, StatusOf(await brandController.GetSummary(default)));
        Assert.Equal(403, StatusOf(await teamController.List(default)));

        // Admin can manage members (non-owner roles) and Brand Brain, cannot assign owner role.
        teamController.ControllerContext = SignedIn(AdminUser, "Admin One");
        brandController.ControllerContext = SignedIn(AdminUser, "Admin One");
        var newMemberId = Guid.NewGuid();
        Assert.Equal(200, StatusOf(await teamController.Upsert(new WorkspaceTeamController.UpsertMemberRequest(newMemberId, WorkspaceRoles.Reviewer), default)));
        Assert.Equal(403, StatusOf(await teamController.Upsert(new WorkspaceTeamController.UpsertMemberRequest(newMemberId, WorkspaceRoles.Owner), default)));
        Assert.Equal(200, StatusOf(await brandController.UpsertBaseProfile(new UpsertBrandProfileCommand("Acme", "Acme", "acme.com"), default)));

        // Cross-workspace isolation: Workspace B owner never sees Workspace A facts.
        brandController.ControllerContext = SignedIn(OtherWorkspaceOwner, "Other Owner");
        var otherFacts = Assert.IsType<OkObjectResult>(await brandController.ListFacts(null, default));
        var factList = Assert.IsAssignableFrom<IReadOnlyList<BrandFact>>(otherFacts.Value);
        Assert.Empty(factList);
    }

    // ----- 3. Approval Workflow & Guardrail Gate -----

    [Fact]
    public async Task Approval_state_machine_enforces_guardrail_comments_roles_and_hash_audit()
    {
        var store = new InMemoryRbacStore();
        var badDraft = store.AddDraft(WorkspaceA, "We help SMBs \u2014 fast!", DraftReviewStates.Waiting);
        var cleanDraft = store.AddDraft(WorkspaceA, "We help small businesses grow cleanly.", DraftReviewStates.Waiting);
        var notifier = new RecordingNotifier();
        var validator = new DraftCopyValidator(store);
        var controller = new DraftReviewController(store, store, store, store, store, validator, notifier);

        // Editor submits bad draft -> fails closed 400 with structured validation report.
        controller.ControllerContext = SignedIn(EditorUser, "Editor One");
        var badSubmit = await controller.SubmitForReview(badDraft.Id, default);
        Assert.Equal(400, StatusOf(badSubmit));
        Assert.Equal(DraftReviewStates.Waiting, store.Drafts[badDraft.Id].ReviewState);

        // Editor submits clean draft -> transitions waiting -> in_review, stores validation report & hash, emits DraftUpdated.
        var goodSubmit = Assert.IsType<OkObjectResult>(await controller.SubmitForReview(cleanDraft.Id, default));
        var inReview = Assert.IsType<AgentRunDraft>(goodSubmit.Value);
        Assert.Equal(DraftReviewStates.InReview, inReview.ReviewState);
        Assert.NotNull(inReview.ValidationContentHash);
        Assert.NotNull(inReview.ValidationReport);
        Assert.Contains(cleanDraft.Id, notifier.UpdatedDrafts);

        // Editor cannot approve or request changes (403).
        Assert.Equal(403, StatusOf(await controller.ReviewApprove(cleanDraft.Id, default)));
        Assert.Equal(403, StatusOf(await controller.RequestChanges(cleanDraft.Id, new DraftReviewController.RequestChangesRequest("Needs work"), default)));

        // Reviewer requesting changes without comment is refused 400.
        controller.ControllerContext = SignedIn(ReviewerUser, "Reviewer One");
        Assert.Equal(400, StatusOf(await controller.RequestChanges(cleanDraft.Id, new DraftReviewController.RequestChangesRequest("   "), default)));

        // Reviewer requests changes with comment -> changes_requested + comment created + approval_events logged.
        var changesRes = Assert.IsType<OkObjectResult>(await controller.RequestChanges(cleanDraft.Id, new DraftReviewController.RequestChangesRequest("Tighten the opening line."), default));
        Assert.Equal(DraftReviewStates.ChangesRequested, Assert.IsType<AgentRunDraft>(changesRes.Value).ReviewState);
        Assert.Single(store.Comments.Where(c => c.DraftId == cleanDraft.Id));

        // Editor resubmits changes_requested -> in_review.
        controller.ControllerContext = SignedIn(EditorUser, "Editor One");
        Assert.Equal(200, StatusOf(await controller.SubmitForReview(cleanDraft.Id, default)));

        // Reviewer approves -> approved + approval_events has validation_content_hash.
        controller.ControllerContext = SignedIn(ReviewerUser, "Reviewer One");
        var approvedRes = Assert.IsType<OkObjectResult>(await controller.ReviewApprove(cleanDraft.Id, default));
        var approved = Assert.IsType<AgentRunDraft>(approvedRes.Value);
        Assert.Equal(DraftReviewStates.Approved, approved.ReviewState);
        var lastEvent = store.Events.Last(e => e.DraftId == cleanDraft.Id);
        Assert.Equal((DraftReviewStates.InReview, DraftReviewStates.Approved), (lastEvent.FromState, lastEvent.ToState));
        Assert.Equal(approved.ValidationContentHash, lastEvent.ValidationContentHash);

        // Cross-workspace isolation: Workspace B owner gets 404 for Workspace A's draft.
        controller.ControllerContext = SignedIn(OtherWorkspaceOwner, "Other Owner");
        Assert.Equal(404, StatusOf(await controller.ListComments(cleanDraft.Id, default)));
    }

    // ----- 4. Client Magic Link Scoping, Hashing, Expiry, Revocation & Middleware Bypass -----

    [Fact]
    public async Task Client_review_magic_link_hashes_token_scopes_drafts_and_fails_closed_on_revoke_or_expiry()
    {
        var store = new InMemoryRbacStore();
        var scopedDraft = store.AddDraft(WorkspaceA, "Scoped post ready for client signoff.", DraftReviewStates.InReview);
        var secretDraft = store.AddDraft(WorkspaceA, "Unscoped internal post.", DraftReviewStates.InReview);
        var notifier = new RecordingNotifier();
        var validator = new DraftCopyValidator(store);

        var authController = new DraftReviewController(store, store, store, store, store, validator, notifier)
        {
            ControllerContext = SignedIn(ReviewerUser, "Reviewer One"),
        };

        var createdResult = Assert.IsType<OkObjectResult>(await authController.CreateReviewLink(
            new DraftReviewController.CreateReviewLinkRequest([scopedDraft.Id], "Acme Client", 7), default));
        var created = Assert.IsType<DraftReviewController.CreatedReviewLinkView>(createdResult.Value);
        Assert.True(created.Token.Length >= 40);
        Assert.Equal($"/review/{created.Token}", created.ReviewPath);
        // Only SHA-256 hash stored, never the raw token.
        var storedLink = Assert.Single(store.ReviewLinks);
        Assert.Equal(DraftReviewController.HashReviewToken(created.Token), storedLink.TokenHash);
        Assert.NotEqual(created.Token, storedLink.TokenHash);

        var publicController = new PublicClientReviewController(store, store, validator, notifier);

        // Unknown token fails closed 404.
        Assert.Equal(404, StatusOf(await publicController.GetReview("not-a-real-token-at-all-1234567890", default)));

        // Valid token returns ONLY scopedDraft, never secretDraft.
        var viewRes = Assert.IsType<OkObjectResult>(await publicController.GetReview(created.Token, default));
        var view = Assert.IsType<PublicClientReviewController.PublicReviewView>(viewRes.Value);
        var shown = Assert.Single(view.Drafts);
        Assert.Equal(scopedDraft.Id, shown.Id);

        // Attempting to comment on unscoped draft fails closed 404.
        Assert.Equal(404, StatusOf(await publicController.Act(created.Token,
            new PublicClientReviewController.PublicReviewActionRequest("comment", secretDraft.Id, "Should fail"), default)));

        // Client approves scoped draft -> transitions to approved with actor_type = client_magic_link.
        var approveRes = Assert.IsType<OkObjectResult>(await publicController.Act(created.Token,
            new PublicClientReviewController.PublicReviewActionRequest("approve", scopedDraft.Id, "Looks great!", "Jane Client"), default));
        var approved = Assert.IsType<AgentRunDraft>(approveRes.Value);
        Assert.Equal(DraftReviewStates.Approved, approved.ReviewState);
        Assert.Equal(ApprovalActorTypes.ClientMagicLink, store.Events.Last().ActorType);
        Assert.Equal("Jane Client", store.Events.Last().ActorLabel);

        // Revoking link causes immediate 404 fail-closed on subsequent GET and POST.
        Assert.Equal(200, StatusOf(await authController.RevokeReviewLink(created.Link.Id, default)));
        Assert.Equal(404, StatusOf(await publicController.GetReview(created.Token, default)));
        Assert.Equal(404, StatusOf(await publicController.Act(created.Token,
            new PublicClientReviewController.PublicReviewActionRequest("comment", scopedDraft.Id, "After revoke"), default)));
    }

    [Fact]
    public async Task ApiKeyMiddleware_bypasses_public_client_review_routes_but_still_protects_review_links_management()
    {
        var reachedNext = false;
        var middleware = new ApiKeyMiddleware(
            _ => { reachedNext = true; return Task.CompletedTask; },
            new FakeEnv(),
            NullLogger<ApiKeyMiddleware>.Instance);

        var publicContext = new DefaultHttpContext();
        publicContext.Request.Method = HttpMethods.Get;
        publicContext.Request.Path = "/api/publishing/review/some-opaque-token";
        await middleware.InvokeAsync(publicContext);
        Assert.True(reachedNext);

        reachedNext = false;
        var protectedContext = new DefaultHttpContext();
        protectedContext.Request.Method = HttpMethods.Post;
        protectedContext.Request.Path = "/api/publishing/review-links";
        await middleware.InvokeAsync(protectedContext);
        Assert.False(reachedNext);
        Assert.Equal(StatusCodes.Status401Unauthorized, protectedContext.Response.StatusCode);
    }

    // ----- 5. Migration 0138 & Invariant Source Checks -----

    [Fact]
    public void Migration_0138_is_additive_widens_review_state_and_backfills_workspace_owners()
    {
        var sql = Source("GeekRepository", "Migrations", "Sql", "0138_workspace_rbac_and_approvals.sql");
        Assert.DoesNotContain("tenant", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_workspaces.workspace_members", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_publishing.approval_events", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_publishing.draft_comments", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_publishing.client_review_links", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE content_creator.agent_run_drafts ALTER COLUMN review_state TYPE varchar(32);", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS validation_report jsonb NULL;", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE content_creator.agent_run_drafts ADD COLUMN IF NOT EXISTS validation_content_hash text NULL;", sql, StringComparison.Ordinal);
        Assert.Contains("'changes_requested'", sql, StringComparison.Ordinal);
        Assert.Contains("'in_review'", sql, StringComparison.Ordinal);
        Assert.Contains("INSERT INTO geek_workspaces.workspace_members (workspace_id, user_id, role, invited_by_user_id)", sql, StringComparison.Ordinal);
        // No em dashes anywhere in migration SQL.
        Assert.DoesNotContain("\u2014", sql, StringComparison.Ordinal);
    }

    // ----- In-memory test doubles -----

    private sealed class FakeEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "GeekAPI";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class RecordingNotifier : IAgentRunNotifier
    {
        public List<Guid> UpdatedDrafts { get; } = [];
        public Task RunProgressAsync(Guid workspaceId, Guid runId, string status, string currentStep, long? stepSeq, CancellationToken ct) => Task.CompletedTask;
        public Task MediaStoredAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => Task.CompletedTask;
        public Task MediaMadeAsync(Guid workspaceId, Guid mediaId, string kind, string origin, CancellationToken ct) => Task.CompletedTask;
        public Task DraftUpdatedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) { UpdatedDrafts.Add(draftId); return Task.CompletedTask; }
        public Task DraftRemovedAsync(Guid workspaceId, Guid draftId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class InMemoryRbacStore : IWorkspaceStore, IWorkspaceMemberStore, IBrandBrainStore, IAgentRunDraftStore, IDraftApprovalStore, IClientReviewLinkStore
    {
        public readonly Guid BaseProfileIdA = Guid.Parse("77777777-7777-7777-7777-777777777777");
        private static readonly JsonElement EmptyJson = JsonDocument.Parse("{}").RootElement.Clone();

        private readonly Dictionary<Guid, Workspace> _workspaces = new()
        {
            [WorkspaceA] = new Workspace(WorkspaceA, OwnerUser, "Workspace A", 1_000_000, DateTimeOffset.UtcNow, false),
            [WorkspaceB] = new Workspace(WorkspaceB, OtherWorkspaceOwner, "Workspace B", 1_000_000, DateTimeOffset.UtcNow, false),
        };

        private readonly List<WorkspaceMember> _members =
        [
            new(Guid.NewGuid(), WorkspaceA, OwnerUser, WorkspaceRoles.Owner, OwnerUser, DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), WorkspaceA, AdminUser, WorkspaceRoles.Admin, OwnerUser, DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), WorkspaceA, EditorUser, WorkspaceRoles.Editor, OwnerUser, DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), WorkspaceA, ReviewerUser, WorkspaceRoles.Reviewer, OwnerUser, DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), WorkspaceA, GuestUser, WorkspaceRoles.ClientGuest, OwnerUser, DateTimeOffset.UtcNow),
            new(Guid.NewGuid(), WorkspaceB, OtherWorkspaceOwner, WorkspaceRoles.Owner, OtherWorkspaceOwner, DateTimeOffset.UtcNow),
        ];

        public readonly Dictionary<Guid, BrandProfile> Profiles = [];
        public readonly List<BrandPolicyRule> Rules =
        [
            new BrandPolicyRule(Guid.NewGuid(), WorkspaceA, Guid.Empty, BrandPolicyRuleTypes.BannedRegex, null, @"\bSMBs?\b", "Say small businesses.", BrandPolicySeverities.Blocker, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow),
        ];
        public readonly List<BrandFact> Facts = [];
        public readonly Dictionary<Guid, AgentRunDraft> Drafts = [];
        public readonly List<ApprovalEvent> Events = [];
        public readonly List<DraftComment> Comments = [];
        public readonly List<(ClientReviewLink Link, string TokenHash)> ReviewLinks = [];

        public AgentRunDraft AddDraft(Guid workspaceId, string bodyText, string reviewState)
        {
            var draft = new AgentRunDraft(
                Guid.NewGuid(), workspaceId, null, AgentRunDraftMethods.Repurpose, PostPlatforms.LinkedIn, PostTypes.AuthorityPost,
                "Draft Headline", bodyText, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, ReviewState: reviewState);
            Drafts[draft.Id] = draft;
            return draft;
        }

        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(_workspaces.Values.FirstOrDefault(w => w.OwnerUserId == ownerUserId) is { } w
                ? Result<Workspace>.Success(w)
                : Result<Workspace>.Failure("Not found", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_workspaces.TryGetValue(workspaceId, out var w)
                ? Result<Workspace>.Success(w)
                : Result<Workspace>.Failure("Not found", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default)
        {
            var m = _members.FirstOrDefault(x => x.UserId == userId);
            if (m is null) return Task.FromResult(Result<WorkspaceMembership>.Failure("Not found", StoreFailureCodes.NotFound));
            return Task.FromResult(Result<WorkspaceMembership>.Success(new WorkspaceMembership(_workspaces[m.WorkspaceId], m)));
        }

        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceMember>>.Success(_members.Where(m => m.WorkspaceId == workspaceId).ToList()));

        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default)
        {
            _members.RemoveAll(m => m.WorkspaceId == workspaceId && m.UserId == command.UserId);
            var added = new WorkspaceMember(Guid.NewGuid(), workspaceId, command.UserId, command.Role, command.InvitedByUserId, DateTimeOffset.UtcNow);
            _members.Add(added);
            return Task.FromResult(Result<WorkspaceMember>.Success(added));
        }

        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default)
        {
            var removed = _members.RemoveAll(m => m.WorkspaceId == workspaceId && m.UserId == userId) > 0;
            return Task.FromResult(removed ? Result<bool>.Success(true) : Result<bool>.Failure("Not found", StoreFailureCodes.NotFound));
        }

        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandProfile>>.Success(Profiles.Values.Where(p => p.WorkspaceId == workspaceId).ToList()));

        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Profiles.TryGetValue(workspaceId, out var p)
                ? Result<BrandProfile>.Success(p)
                : Result<BrandProfile>.Failure("Not found", StoreFailureCodes.NotFound));

        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default)
        {
            var id = workspaceId == WorkspaceA ? BaseProfileIdA : Guid.NewGuid();
            var profile = new BrandProfile(
                id, workspaceId, null, BrandProfileKinds.BrandBase, command.DisplayName, command.CanonicalBrandName,
                command.CanonicalDomain, command.PrimaryCtaText, command.PrimaryCtaUrl,
                command.StylometricsJson ?? EmptyJson, command.VoiceJson ?? EmptyJson,
                command.BrandSiteCrawlRunId, command.BrandSiteCrawledAt, 1, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            Profiles[workspaceId] = profile;
            return Task.FromResult(Result<BrandProfile>.Success(profile));
        }

        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success(Rules.Where(r => r.WorkspaceId == workspaceId && (!activeOnly || r.IsActive)).ToList()));

        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default)
        {
            var r = new BrandPolicyRule(Guid.NewGuid(), workspaceId, command.BrandProfileId, command.RuleType, command.PlatformScope, command.Pattern, command.ReplacementOrHint, command.Severity, true, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            Rules.Add(r);
            return Task.FromResult(Result<BrandPolicyRule>.Success(r));
        }

        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(Rules.RemoveAll(r => r.WorkspaceId == workspaceId && r.Id == ruleId) > 0));

        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandFact>>.Success(Facts.Where(f => f.WorkspaceId == workspaceId && (status is null || f.Status == status)).ToList()));

        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default)
        {
            var f = new BrandFact(Guid.NewGuid(), workspaceId, command.BrandProfileId, command.Category, command.ClaimText, command.SourceUrl, command.SourceCrawlRunId, command.SourcePageId, command.SourceDigest, BrandFactStatuses.Draft, null, null, command.ExpiresAt, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
            Facts.Add(f);
            return Task.FromResult(Result<BrandFact>.Success(f));
        }

        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default)
        {
            var idx = Facts.FindIndex(f => f.WorkspaceId == workspaceId && f.Id == factId);
            if (idx < 0) return Task.FromResult(Result<BrandFact>.Failure("Not found", StoreFailureCodes.NotFound));
            Facts[idx] = Facts[idx] with { Status = command.Status, ApprovedByUserId = command.ActorUserId, ApprovedAt = DateTimeOffset.UtcNow };
            return Task.FromResult(Result<BrandFact>.Success(Facts[idx]));
        }

        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgentRunDraft>>.Success(Drafts.Values.Where(d => d.WorkspaceId == workspaceId).Take(limit).ToList()));

        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Drafts.TryGetValue(draftId, out var d) && d.WorkspaceId == workspaceId
                ? Result<AgentRunDraft>.Success(d)
                : Result<AgentRunDraft>.Failure("Not found", StoreFailureCodes.NotFound));

        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<EditedDraft>> UpdateWithAuditAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<AgentRunDraft>> TransitionReviewAsync(Guid workspaceId, Guid draftId, TransitionDraftReviewCommand command, CancellationToken ct = default)
        {
            if (!Drafts.TryGetValue(draftId, out var current) || current.WorkspaceId != workspaceId)
                return Task.FromResult(Result<AgentRunDraft>.Failure("Not found", StoreFailureCodes.NotFound));
            if (DraftApprovalLimits.StateTransitionProblem(current.ReviewState, command.ToState) is { } prob)
                return Task.FromResult(Result<AgentRunDraft>.Failure(prob, StoreFailureCodes.Conflict));

            var updated = current with
            {
                ReviewState = command.ToState,
                ReviewedAt = command.ToState == DraftReviewStates.Approved ? DateTimeOffset.UtcNow : null,
                ValidationReport = command.ValidationReport ?? current.ValidationReport,
                ValidationContentHash = command.ValidationContentHash ?? current.ValidationContentHash,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            Drafts[draftId] = updated;
            Events.Add(new ApprovalEvent(Guid.NewGuid(), workspaceId, draftId, current.ReviewState, command.ToState,
                command.ActorType, command.ActorUserId, command.ActorLabel, updated.ValidationContentHash, command.Comment, DateTimeOffset.UtcNow));
            if (command.AlsoAddComment && !string.IsNullOrWhiteSpace(command.Comment))
                Comments.Add(new DraftComment(Guid.NewGuid(), workspaceId, draftId, command.ActorUserId, command.ActorLabel, command.Comment.Trim(), null, DateTimeOffset.UtcNow));
            return Task.FromResult(Result<AgentRunDraft>.Success(updated));
        }

        public Task<Result<IReadOnlyList<ApprovalEvent>>> ListApprovalEventsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Drafts.TryGetValue(draftId, out var d) && d.WorkspaceId == workspaceId
                ? Result<IReadOnlyList<ApprovalEvent>>.Success(Events.Where(e => e.DraftId == draftId).ToList())
                : Result<IReadOnlyList<ApprovalEvent>>.Failure("Not found", StoreFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<DraftComment>>> ListCommentsAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Drafts.TryGetValue(draftId, out var d) && d.WorkspaceId == workspaceId
                ? Result<IReadOnlyList<DraftComment>>.Success(Comments.Where(c => c.DraftId == draftId).ToList())
                : Result<IReadOnlyList<DraftComment>>.Failure("Not found", StoreFailureCodes.NotFound));

        public Task<Result<DraftComment>> AddCommentAsync(Guid workspaceId, Guid draftId, CreateDraftCommentCommand command, CancellationToken ct = default)
        {
            if (!Drafts.TryGetValue(draftId, out var d) || d.WorkspaceId != workspaceId)
                return Task.FromResult(Result<DraftComment>.Failure("Not found", StoreFailureCodes.NotFound));
            var c = new DraftComment(Guid.NewGuid(), workspaceId, draftId, command.AuthorUserId, command.AuthorDisplayName, command.Body.Trim(), null, DateTimeOffset.UtcNow);
            Comments.Add(c);
            return Task.FromResult(Result<DraftComment>.Success(c));
        }

        public Task<Result<DraftComment>> ResolveCommentAsync(Guid workspaceId, Guid draftId, Guid commentId, ResolveDraftCommentCommand command, CancellationToken ct = default)
        {
            var idx = Comments.FindIndex(c => c.WorkspaceId == workspaceId && c.DraftId == draftId && c.Id == commentId);
            if (idx < 0) return Task.FromResult(Result<DraftComment>.Failure("Not found", StoreFailureCodes.NotFound));
            Comments[idx] = Comments[idx] with { ResolvedAt = command.Resolved ? DateTimeOffset.UtcNow : null };
            return Task.FromResult(Result<DraftComment>.Success(Comments[idx]));
        }

        public Task<Result<ClientReviewLink>> CreateAsync(Guid workspaceId, CreateClientReviewLinkCommand command, CancellationToken ct = default)
        {
            if (command.DraftIds.Any(id => !Drafts.TryGetValue(id, out var d) || d.WorkspaceId != workspaceId))
                return Task.FromResult(Result<ClientReviewLink>.Failure("Not found", StoreFailureCodes.NotFound));
            var link = new ClientReviewLink(Guid.NewGuid(), workspaceId, command.DraftIds.Distinct().ToList(), command.RecipientLabel, command.ExpiresAt, null, command.CreatedByUserId, DateTimeOffset.UtcNow);
            ReviewLinks.Add((link, command.TokenHash));
            return Task.FromResult(Result<ClientReviewLink>.Success(link));
        }

        public Task<Result<IReadOnlyList<ClientReviewLink>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<ClientReviewLink>>.Success(ReviewLinks.Where(x => x.Link.WorkspaceId == workspaceId).Select(x => x.Link).ToList()));

        public Task<Result<ClientReviewLink>> RevokeAsync(Guid workspaceId, Guid linkId, CancellationToken ct = default)
        {
            var idx = ReviewLinks.FindIndex(x => x.Link.WorkspaceId == workspaceId && x.Link.Id == linkId);
            if (idx < 0) return Task.FromResult(Result<ClientReviewLink>.Failure("Not found", StoreFailureCodes.NotFound));
            var revoked = ReviewLinks[idx].Link with { RevokedAt = DateTimeOffset.UtcNow };
            ReviewLinks[idx] = (revoked, ReviewLinks[idx].TokenHash);
            return Task.FromResult(Result<ClientReviewLink>.Success(revoked));
        }

        public Task<Result<ClientReviewLinkLookup>> GetByTokenHashAsync(string tokenHash, CancellationToken ct = default)
        {
            var found = ReviewLinks.FirstOrDefault(x => string.Equals(x.TokenHash, tokenHash, StringComparison.OrdinalIgnoreCase));
            if (found.Link is null || found.Link.RevokedAt is not null || found.Link.ExpiresAt <= DateTimeOffset.UtcNow)
                return Task.FromResult(Result<ClientReviewLinkLookup>.Failure("Invalid, expired, or revoked.", StoreFailureCodes.NotFound));
            var drafts = Drafts.Values.Where(d => d.WorkspaceId == found.Link.WorkspaceId && found.Link.DraftIds.Contains(d.Id)).ToList();
            var comments = Comments.Where(c => c.WorkspaceId == found.Link.WorkspaceId && found.Link.DraftIds.Contains(c.DraftId)).ToList();
            return Task.FromResult(Result<ClientReviewLinkLookup>.Success(new ClientReviewLinkLookup(found.Link, drafts, comments)));
        }
    }
}
