using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Listening;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Publishing;

public sealed class TrendListeningIdeasTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 18, 0, 0, TimeSpan.Zero);
    private static readonly Guid WorkspaceA = Guid.Parse("aaaaaaaa-1111-4000-8000-000000000001");
    private static readonly Guid WorkspaceB = Guid.Parse("bbbbbbbb-1111-4000-8000-000000000002");
    private static readonly Guid OwnerA = Guid.Parse("11111111-1111-4000-8000-000000000001");
    private static readonly Guid EditorA = Guid.Parse("22222222-1111-4000-8000-000000000002");
    private static readonly Guid ReviewerA = Guid.Parse("33333333-1111-4000-8000-000000000003");
    private static readonly Guid GuestA = Guid.Parse("44444444-1111-4000-8000-000000000004");

    private static string FindBackendRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekAPI", "GeekAPI.csproj")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("GeekBackend root not found.");
    }

    // ----- 1. Migration 0145 & Repo Invariants -----

    [Fact]
    public void Migration_0145_and_repository_satisfy_schema_and_naming_invariants()
    {
        var sql = File.ReadAllText(Path.Combine(
            FindBackendRoot(), "GeekRepository", "Migrations", "Sql", "0145_listening_digests_and_ideas.sql"));

        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_publishing.listening_digests", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_publishing.content_ideas", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (trigger_kind IN ('crawl_diff', 'scheduled', 'manual'))", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (urgency IN ('breaking', 'weekly', 'evergreen'))", sql, StringComparison.Ordinal);
        Assert.Contains("CHECK (status IN ('new', 'queued_for_run', 'dismissed', 'archived'))", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("tenant", sql, StringComparison.OrdinalIgnoreCase);

        var repo = File.ReadAllText(Path.Combine(
            FindBackendRoot(), "GeekRepository", "Repositories", "Publishing", "ListeningIdeasRepository.cs"));
        Assert.DoesNotContain("tenant", repo, StringComparison.OrdinalIgnoreCase);
    }

    // ----- 2. Deterministic IdeaGuardrail (Evidence Provenance, 30-Day Cosine Dedup, UnifiedCopyGuardrail) -----

    [Fact]
    public void IdeaGuardrail_rejects_hallucinated_urls_copy_violations_and_deduplicates_30_day_topics()
    {
        var compUrl = "https://competitor.example.com/pricing";
        var factUrl = "https://geekatyourspot.com/services";
        var evidence = new ListeningEvidenceIndex(
            AllowedUrls: new HashSet<string>(StringComparer.Ordinal) { compUrl, factUrl },
            PrimaryCompetitorDiffUrls: new HashSet<string>(StringComparer.Ordinal) { compUrl });

        var corpus = new RecentWorkspaceCopyCorpus(
            RecentPostBodies:
            [
                "Managed IT pricing transparency for local small businesses: why flat-rate monthly support beats surprise hourly billing every time.",
            ],
            RecentIdeas:
            [
                new RecentIdeaFingerprint(
                    Guid.NewGuid(),
                    "Zero Trust Network Security Checklist",
                    "Explain simple endpoint hardening steps for small offices.",
                    IdeaGuardrail.ComputeTopicFingerprint("Zero Trust Network Security Checklist")),
            ]);

        var brandPolicy = new WorkspaceBrandPolicy(
            CanonicalBrandName: null,
            Rules:
            [
                new BrandPolicyRule(
                    Guid.NewGuid(), WorkspaceA, Guid.NewGuid(), BrandPolicyRuleTypes.BannedPhrase,
                    null, "synergy", "Use plain partnership language.", BrandPolicySeverities.Blocker, true, Now, Now),
            ]);

        var candidates = new List<RawIdeaCandidate>
        {
            // 1) Hallucinated evidence URL -> REJECTED
            new("Competitor Raises Managed IT Rates", "Compare transparent local IT support plans.", 3, 0.91m, "breaking",
                [compUrl, "https://hallucinated.example.org/fake-article"], ["authority_post"]),

            // 2) Only 1 non-competitor URL (requires >= 2 verified URLs or >= 1 primary competitor diff URL) -> REJECTED
            new("Local Support Hours Spotlight", "Share our small business response coverage.", 2, 0.75m, "evergreen",
                [factUrl], ["authority_post"]),

            // 3) Copy hygiene violation (banned phrase + em dash) -> REJECTED
            new("IT Support Synergy \u2014 New Guide", "Unlock synergy across your office network.", 2, 0.80m, "weekly",
                [compUrl], ["authority_post"]),

            // 4) Exact fingerprint duplicate of existing 30-day idea -> DEDUPLICATED
            new("Zero Trust Network Security Checklist!", "Fresh angle on endpoint hardening.", 2, 0.85m, "weekly",
                [compUrl], ["carousel_pdf"]),

            // 5) High cosine similarity (>= 0.72) against recent 30-day published post -> DEDUPLICATED
            new("Managed IT pricing transparency for local small businesses",
                "Why flat-rate monthly support beats surprise hourly billing every time for local offices.", 3, 0.88m, "weekly",
                [compUrl], ["authority_post"]),

            // 6) Clean, verified competitor evidence, distinct topic -> ACCEPTED
            new("Competitor Dropped Phone Support on Entry Tier",
                "Highlight how local businesses still get direct phone response without enterprise upsells.",
                4, 0.93m, "breaking", [compUrl], ["authority_post", "carousel_pdf"]),
        };

        var result = IdeaGuardrail.EvaluateCandidates(candidates, evidence, corpus, brandPolicy, Now);

        Assert.Equal(3, result.RejectedCount);
        Assert.Equal(2, result.DeduplicatedCount);
        var kept = Assert.Single(result.Accepted);
        Assert.Equal("Competitor Dropped Phone Support on Entry Tier", kept.Topic);
        Assert.Equal("breaking", kept.Urgency);
        Assert.Equal([compUrl], kept.EvidenceUrls);
        Assert.Equal(["authority_post", "carousel_pdf"], kept.SuggestedFormats);
    }

    // ----- 3. Zero-Signals Short-Circuit & Missing AI Consent Fail-Closed Gate -----

    [Fact]
    public async Task TrendAnalystAgent_short_circuits_on_no_signals_and_blocks_without_ai_consent_with_zero_llm_calls()
    {
        var model = new ScriptedSocialModelClient();
        var store = new InMemoryListeningStore();
        var notifier = new RecordingPublishingNotifier();

        // Case A: Zero signals -> status='no_signals', 0 LLM calls
        var wsWithConsent = new Workspace(WorkspaceA, OwnerA, "Geek @ Your Spot", StoreLimits.DefaultStorageQuotaBytes, Now, false, null, null, AiConsentAcceptedAt: Now.AddDays(-1));
        var noSignalAgent = BuildAgent(wsWithConsent, monitors: [], diffs: [], store, model, notifier);

        var noSignalRes = await noSignalAgent.GenerateDigestAsync(WorkspaceA, ListeningTriggerKinds.Manual);
        Assert.True(noSignalRes.IsSuccess);
        Assert.Equal(ListeningDigestStatuses.NoSignals, noSignalRes.Value!.Digest.Status);
        Assert.Empty(noSignalRes.Value.Ideas);
        Assert.Empty(model.Calls);

        // Case B: Fresh competitor diff exists, but AI consent is missing -> status='blocked_policy', 0 LLM calls
        var wsNoConsent = wsWithConsent with { AiConsentAcceptedAt = null };
        var monitor = new BrandMonitor(Guid.NewGuid(), WorkspaceA, BrandMonitorKinds.Competitor, "Comp", "https://comp.example.com", BrandMonitorCadences.Weekly, true, null, null, Now.AddDays(7), Now, Now);
        var diff = new CrawlRunDiff(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OwnerA.ToString("D"), CrawlTypes.Competitors, "k1",
            "https://comp.example.com", ["https://comp.example.com/new-pricing"], [], [], 5, true, Now.AddHours(-2));
        var blockedAgent = BuildAgent(wsNoConsent, monitors: [monitor], diffs: [diff], store, model, notifier);

        var blockedRes = await blockedAgent.GenerateDigestAsync(WorkspaceA, ListeningTriggerKinds.CrawlDiff);
        Assert.True(blockedRes.IsSuccess);
        Assert.Equal(ListeningDigestStatuses.BlockedPolicy, blockedRes.Value!.Digest.Status);
        Assert.Contains("consent", blockedRes.Value.Digest.StatusReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, blockedRes.Value.Digest.InputSignalCount);
        Assert.Empty(model.Calls);
    }

    // ----- 4. End-to-End Single-Call Generation, Atomic Promote & RBAC / Cross-Workspace Isolation -----

    [Fact]
    public async Task End_to_end_generate_promote_and_rbac_isolation_work_atomically()
    {
        var compUrl = "https://comp.example.com/new-managed-tier";
        var wsA = new Workspace(WorkspaceA, OwnerA, "Geek @ Your Spot", StoreLimits.DefaultStorageQuotaBytes, Now, false, null, null, AiConsentAcceptedAt: Now.AddDays(-2));
        var wsB = new Workspace(WorkspaceB, Guid.NewGuid(), "Other Workspace", StoreLimits.DefaultStorageQuotaBytes, Now, false, null, null, AiConsentAcceptedAt: Now.AddDays(-2));
        var monitor = new BrandMonitor(Guid.NewGuid(), WorkspaceA, BrandMonitorKinds.Competitor, "Comp", "https://comp.example.com", BrandMonitorCadences.Weekly, true, null, null, Now.AddDays(7), Now, Now);
        var diff = new CrawlRunDiff(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), OwnerA.ToString("D"), CrawlTypes.Competitors, "k1",
            "https://comp.example.com", [compUrl], [], [], 3, true, Now.AddHours(-1));

        var modelJson = JsonSerializer.Serialize(new
        {
            ideas = new object[]
            {
                new
                {
                    topic = "Why Transparent Managed IT Pricing Wins Local Trust",
                    recommended_angle = "Break down hidden onboarding fees versus clear monthly support plans for small businesses.",
                    signal_count = 3,
                    relevance_score = 0.92,
                    urgency = "breaking",
                    evidence_urls = new[] { compUrl },
                    suggested_formats = new[] { "authority_post", "carousel_pdf" },
                },
                new
                {
                    topic = "Hallucinated Unverified Idea",
                    recommended_angle = "Should be rejected by provenance gate.",
                    signal_count = 1,
                    relevance_score = 0.5,
                    urgency = "weekly",
                    evidence_urls = new[] { "https://invented.example.net/nope" },
                    suggested_formats = new[] { "authority_post" },
                },
            },
        });

        var model = new ScriptedSocialModelClient(modelJson);
        var store = new InMemoryListeningStore();
        var notifier = new RecordingPublishingNotifier();
        var agent = BuildAgent(wsA, [monitor], [diff], store, model, notifier);

        var promoter = new RecordingPromoter();
        var memberships = new Dictionary<Guid, WorkspaceMembership>
        {
            [OwnerA] = new(wsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, OwnerA, WorkspaceRoles.Owner, null, Now)),
            [EditorA] = new(wsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, EditorA, WorkspaceRoles.Editor, OwnerA, Now)),
            [ReviewerA] = new(wsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, ReviewerA, WorkspaceRoles.Reviewer, OwnerA, Now)),
            [GuestA] = new(wsA, new WorkspaceMember(Guid.NewGuid(), WorkspaceA, GuestA, WorkspaceRoles.ClientGuest, OwnerA, Now)),
        };

        var wsStore = new StubWorkspaceStore(wsA);
        var memberStore = new StubWorkspaceMemberStore(memberships);

        // Reviewer cannot generate or promote (403 Forbidden)
        var reviewerController = new PublishingIdeasController(wsStore, store, agent, promoter, notifier, memberStore)
        {
            ControllerContext = ContextFor(ReviewerA),
        };
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await reviewerController.GenerateNow(default)).StatusCode);

        // Editor generates digest (1 bounded LLM call, 1 accepted, 1 rejected)
        var editorController = new PublishingIdeasController(wsStore, store, agent, promoter, notifier, memberStore)
        {
            ControllerContext = ContextFor(EditorA),
        };
        var genRes = Assert.IsType<OkObjectResult>(await editorController.GenerateNow(default));
        var saved = Assert.IsType<SaveListeningDigestResult>(genRes.Value);
        Assert.Single(model.Calls);
        Assert.Equal(ListeningDigestStatuses.Completed, saved.Digest.Status);
        Assert.Equal(1, saved.Digest.RejectedCount);
        var idea = Assert.Single(saved.Ideas);

        // ClientGuest cannot dismiss/update status (403 Forbidden)
        var guestController = new PublishingIdeasController(wsStore, store, agent, promoter, notifier, memberStore)
        {
            ControllerContext = ContextFor(GuestA),
        };
        Assert.Equal(
            StatusCodes.Status403Forbidden,
            Assert.IsType<ObjectResult>(await guestController.UpdateStatus(idea.Id, new PublishingIdeasController.UpdateIdeaStatusRequest("dismissed"), default)).StatusCode);

        // Editor promotes idea -> atomically starts run & marks queued_for_run
        var promoteOk = Assert.IsType<OkObjectResult>(await editorController.PromoteIdea(idea.Id, default));
        var promoted = Assert.IsType<PublishingIdeasController.PromoteIdeaAnswer>(promoteOk.Value);
        Assert.Equal(ContentIdeaStatuses.QueuedForRun, promoted.Idea.Status);
        Assert.Equal(promoted.RunId, promoted.Idea.PromotedRunId);
        Assert.Single(promoter.StartedRuns);

        // Second promote of same idea fails closed with 409 Conflict (no duplicate run)
        var secondPromote = await editorController.PromoteIdea(idea.Id, default);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(secondPromote).StatusCode);
        Assert.Single(promoter.StartedRuns);

        // Cross-workspace isolation: WorkspaceB cannot see WorkspaceA's idea
        var otherUserId = wsB.OwnerUserId;
        var wsBMembers = new StubWorkspaceMemberStore(new Dictionary<Guid, WorkspaceMembership>
        {
            [otherUserId] = new(wsB, new WorkspaceMember(Guid.NewGuid(), WorkspaceB, otherUserId, WorkspaceRoles.Owner, null, Now)),
        });
        var otherController = new PublishingIdeasController(new StubWorkspaceStore(wsB), store, agent, promoter, notifier, wsBMembers)
        {
            ControllerContext = ContextFor(otherUserId),
        };
        var crossPromote = await otherController.PromoteIdea(idea.Id, default);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(crossPromote).StatusCode);
    }

    // ----- Helpers & Fakes -----

    private static ControllerContext ContextFor(Guid userId) => new()
    {
        HttpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId.ToString("D"))], "test")),
        },
    };

    private static TrendAnalystAgent BuildAgent(
        Workspace ws,
        IReadOnlyList<BrandMonitor> monitors,
        IReadOnlyList<CrawlRunDiff> diffs,
        InMemoryListeningStore store,
        ISocialModelClient model,
        RecordingPublishingNotifier notifier) =>
        new(
            new StubWorkspaceStore(ws),
            new StubBrandBrainStore(),
            new StubMonitorStore(monitors),
            store,
            new StubCrawlDiffReader(diffs),
            Options.Create(new LlmProvidersOptions { Enabled = true }),
            model,
            notifier,
            new FakeTimeProvider(Now),
            NullLogger<TrendAnalystAgent>.Instance);

    private sealed class ScriptedSocialModelClient(params string[] answers) : ISocialModelClient
    {
        private readonly Queue<string> _queue = new(answers);
        public List<SocialModelRequest> Calls { get; } = [];
        public string? Provider => SocialModelProviders.Anthropic;
        public string? Model => "claude-test";

        public Task<Result<SocialModelAnswer>> AnswerAsync(SocialModelRequest request, CancellationToken ct = default)
        {
            Calls.Add(request);
            if (_queue.Count == 0)
                return Task.FromResult(Result<SocialModelAnswer>.Failure("No scripted answer.", SocialFailureCodes.PlatformUnavailable));
            return Task.FromResult(Result<SocialModelAnswer>.Success(new SocialModelAnswer
            {
                Provider = Provider!,
                Model = Model!,
                Answer = JsonDocument.Parse(_queue.Dequeue()).RootElement.Clone(),
            }));
        }
    }

    private sealed class RecordingPromoter : IIdeaRunPromoter
    {
        public List<(Guid WorkspaceId, Guid IdeaId, Guid RunId)> StartedRuns { get; } = [];

        public Task<Result<AgentRun>> StartFromIdeaAsync(Workspace workspace, ContentIdea idea, CancellationToken ct)
        {
            var runId = Guid.NewGuid();
            StartedRuns.Add((workspace.Id, idea.Id, runId));
            var run = new AgentRun(
                Id: runId,
                WorkspaceId: workspace.Id,
                Method: AgentRunMethods.Repurpose,
                SourceType: AgentRunSourceTypes.Text,
                RagProjectId: null,
                RagAngle: null,
                RagPageId: null,
                SourceMediaId: null,
                SourceText: idea.RecommendedAngle,
                SourceTitle: idea.Topic,
                Status: AgentRunStatuses.Queued,
                CurrentStep: "queued",
                ContentBrief: null,
                EditorialOutputs: null,
                VideoOutputs: null,
                QaReport: null,
                DerivedMediaIds: [],
                FailureStep: null,
                ErrorMessage: null,
                WorkerLockId: null,
                LockedUntil: null,
                CreatedAt: Now,
                UpdatedAt: Now,
                CompletedAt: null);
            return Task.FromResult(Result<AgentRun>.Success(run));
        }
    }

    private sealed class InMemoryListeningStore : IListeningIdeasStore
    {
        private readonly List<ListeningDigest> _digests = [];
        private readonly List<ContentIdea> _ideas = [];

        public Task<Result<SaveListeningDigestResult>> SaveDigestWithIdeasAsync(Guid workspaceId, SaveListeningDigestCommand command, CancellationToken ct = default)
        {
            var digest = new ListeningDigest(
                Guid.NewGuid(), workspaceId, command.TriggerKind, command.PeriodStart, command.PeriodEnd,
                command.InputSignalCount, command.RawClusterCount, command.DeduplicatedCount, command.RejectedCount,
                command.ModelUsed, command.Status, command.StatusReason, Now);
            _digests.Add(digest);

            var added = new List<ContentIdea>();
            foreach (var item in command.Ideas)
            {
                var idea = new ContentIdea(
                    Guid.NewGuid(), workspaceId, digest.Id, item.Topic, item.RecommendedAngle,
                    item.SignalCount, item.RelevanceScore, item.Urgency, item.EvidenceUrls, item.SuggestedFormats,
                    item.TopicFingerprint, ContentIdeaStatuses.New, null, Now, Now);
                _ideas.Add(idea);
                added.Add(idea);
            }

            return Task.FromResult(Result<SaveListeningDigestResult>.Success(new SaveListeningDigestResult(digest, added)));
        }

        public Task<Result<IReadOnlyList<ContentIdea>>> ListIdeasAsync(Guid workspaceId, string? status = null, int limit = 100, CancellationToken ct = default)
        {
            IReadOnlyList<ContentIdea> list = _ideas
                .Where(i => i.WorkspaceId == workspaceId && (status is null || i.Status == status))
                .Take(limit)
                .ToList();
            return Task.FromResult(Result<IReadOnlyList<ContentIdea>>.Success(list));
        }

        public Task<Result<ContentIdea>> GetIdeaAsync(Guid workspaceId, Guid ideaId, CancellationToken ct = default)
        {
            var found = _ideas.FirstOrDefault(i => i.WorkspaceId == workspaceId && i.Id == ideaId);
            return Task.FromResult(found is null
                ? Result<ContentIdea>.Failure("Not found.", StoreFailureCodes.NotFound)
                : Result<ContentIdea>.Success(found));
        }

        public Task<Result<IReadOnlyList<ListeningDigest>>> ListDigestsAsync(Guid workspaceId, int limit = 10, CancellationToken ct = default)
        {
            IReadOnlyList<ListeningDigest> list = _digests.Where(d => d.WorkspaceId == workspaceId).Take(limit).ToList();
            return Task.FromResult(Result<IReadOnlyList<ListeningDigest>>.Success(list));
        }

        public Task<Result<ContentIdea>> UpdateIdeaStatusAsync(Guid workspaceId, Guid ideaId, UpdateContentIdeaStatusCommand command, CancellationToken ct = default)
        {
            var idx = _ideas.FindIndex(i => i.WorkspaceId == workspaceId && i.Id == ideaId);
            if (idx < 0) return Task.FromResult(Result<ContentIdea>.Failure("Not found.", StoreFailureCodes.NotFound));
            if (_ideas[idx].Status == ContentIdeaStatuses.QueuedForRun)
                return Task.FromResult(Result<ContentIdea>.Failure("Already promoted.", StoreFailureCodes.Conflict));
            _ideas[idx] = _ideas[idx] with { Status = command.Status, UpdatedAt = Now };
            return Task.FromResult(Result<ContentIdea>.Success(_ideas[idx]));
        }

        public Task<Result<ContentIdea>> MarkIdeaPromotedAsync(Guid workspaceId, Guid ideaId, PromoteContentIdeaCommand command, CancellationToken ct = default)
        {
            var idx = _ideas.FindIndex(i => i.WorkspaceId == workspaceId && i.Id == ideaId);
            if (idx < 0) return Task.FromResult(Result<ContentIdea>.Failure("Not found.", StoreFailureCodes.NotFound));
            if (_ideas[idx].Status != ContentIdeaStatuses.New)
                return Task.FromResult(Result<ContentIdea>.Failure("Already promoted.", StoreFailureCodes.Conflict));
            _ideas[idx] = _ideas[idx] with { Status = ContentIdeaStatuses.QueuedForRun, PromotedRunId = command.PromotedRunId, UpdatedAt = Now };
            return Task.FromResult(Result<ContentIdea>.Success(_ideas[idx]));
        }

        public Task<Result<IReadOnlyList<InboxIntentAggregate>>> GetRecentInboxIntentAggregatesAsync(Guid workspaceId, int days = 7, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<InboxIntentAggregate>>.Success([]));

        public Task<Result<RecentWorkspaceCopyCorpus>> GetRecentDeduplicationCorpusAsync(Guid workspaceId, int days = 30, CancellationToken ct = default) =>
            Task.FromResult(Result<RecentWorkspaceCopyCorpus>.Success(new RecentWorkspaceCopyCorpus([], [])));

        public Task<Result<IReadOnlyList<ScheduledListeningWorkspace>>> ListWorkspacesForScheduledDigestAsync(CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<ScheduledListeningWorkspace>>.Success([]));
    }

    private sealed class StubCrawlDiffReader(IReadOnlyList<CrawlRunDiff> diffs) : ICrawlDiffReader
    {
        public Task<IReadOnlyList<CrawlRunDiff>> ListDiffsForUserAsync(string ownerUserId, string? crawlType = null, int limit = 50, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CrawlRunDiff>>(diffs.Where(d => d.OwnerUserId == ownerUserId).Take(limit).ToList());
    }

    private sealed class StubMonitorStore(IReadOnlyList<BrandMonitor> monitors) : IBrandMonitorStore
    {
        public Task<Result<IReadOnlyList<BrandMonitor>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandMonitor>>.Success(monitors.Where(m => m.WorkspaceId == workspaceId).ToList()));
        public Task<Result<BrandMonitor>> GetAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandMonitor>> CreateAsync(Guid workspaceId, CreateBrandMonitorCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid monitorId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandMonitor>> MarkCrawledAsync(Guid workspaceId, Guid monitorId, MarkBrandMonitorCrawledCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandMonitor>>> FindActiveBySeedUrlAsync(string seedUrl, string kind, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubBrandBrainStore : IBrandBrainStore
    {
        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<BrandProfile>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandPolicyRule>>.Success([]));
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<BrandFact>>.Success([]));
        public Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubWorkspaceStore(Workspace ws) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(ws));
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(ws));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubWorkspaceMemberStore(Dictionary<Guid, WorkspaceMembership> memberships) : IWorkspaceMemberStore
    {
        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(memberships.TryGetValue(userId, out var m)
                ? Result<WorkspaceMembership>.Success(m)
                : Result<WorkspaceMembership>.Failure("Not found.", StoreFailureCodes.NotFound));
        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class RecordingPublishingNotifier : IPublishingNotifier
    {
        public List<(Guid WorkspaceId, Guid? DigestId, int Count)> IdeasUpdates { get; } = [];
        public Task PostUpdatedAsync(Guid workspaceId, Guid postId, string status, CancellationToken ct) => Task.CompletedTask;
        public Task PostRemovedAsync(Guid workspaceId, Guid postId, CancellationToken ct) => Task.CompletedTask;
        public Task IdeasUpdatedAsync(Guid workspaceId, Guid? digestId, int ideasCount, CancellationToken ct)
        {
            IdeasUpdates.Add((workspaceId, digestId, ideasCount));
            return Task.CompletedTask;
        }
    }
}
