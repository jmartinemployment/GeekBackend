using System.Net;
using System.Text;
using GeekAPI.Services.Aeo;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GeekBackend.Tests.Aeo;

public sealed class AeoSiteAuditorTests
{
    [Fact]
    public void ParseRobotsTxt_allows_all_ai_bots_when_empty()
    {
        var result = AeoSiteAuditorService.ParseRobotsTxt(string.Empty);

        Assert.True(result["GPTBot"]);
        Assert.True(result["ClaudeBot"]);
        Assert.True(result["PerplexityBot"]);
        Assert.True(result["Google-Extended"]);
        Assert.True(result["CCBot"]);
    }

    [Fact]
    public void ParseRobotsTxt_blocks_specific_ai_bots_and_allows_others()
    {
        const string robots = """
            User-agent: GPTBot
            Disallow: /

            User-agent: ClaudeBot
            Disallow: /

            User-agent: PerplexityBot
            Allow: /
            """;

        var result = AeoSiteAuditorService.ParseRobotsTxt(robots);

        Assert.False(result["GPTBot"]);
        Assert.False(result["ClaudeBot"]);
        Assert.True(result["PerplexityBot"]);
        Assert.True(result["Google-Extended"]);
        Assert.True(result["CCBot"]);
    }

    [Fact]
    public void ParseRobotsTxt_specific_agent_allow_overrides_wildcard_disallow()
    {
        const string robots = """
            User-agent: *
            Disallow: /

            User-agent: PerplexityBot
            Allow: /
            """;

        var result = AeoSiteAuditorService.ParseRobotsTxt(robots);

        Assert.True(result["PerplexityBot"]);
        Assert.False(result["GPTBot"]);
        Assert.False(result["ClaudeBot"]);
        Assert.False(result["Google-Extended"]);
        Assert.False(result["CCBot"]);
    }

    [Fact]
    public void ParseRobotsTxt_allows_root_when_only_subpath_is_disallowed()
    {
        const string robots = """
            User-agent: GPTBot
            Disallow: /admin/
            """;

        var result = AeoSiteAuditorService.ParseRobotsTxt(robots);

        Assert.True(result["GPTBot"]);
    }

    [Fact]
    public void AnalyzeHtmlPage_detects_direct_answer_faq_and_json_ld_schemas()
    {
        const string html = """
            <!doctype html>
            <html>
            <head>
              <script type="application/ld+json">
              {
                "@context": "https://schema.org",
                "@graph": [
                  { "@type": "FAQPage", "mainEntity": [] },
                  { "@type": "Article", "headline": "AEO Guide" },
                  { "@type": "HowTo", "name": "How to optimize" }
                ]
              }
              </script>
            </head>
            <body>
              <main>
                <p>Acme Cloud is a managed Kubernetes platform that cuts deployment time by 70%. Teams launch production clusters in under five minutes.</p>
                <h2>Frequently Asked Questions</h2>
                <details><summary>How does pricing work?</summary><p>Usage-based.</p></details>
              </main>
            </body>
            </html>
            """;

        var analysis = AeoSiteAuditorService.AnalyzeHtmlPage(html);

        Assert.True(analysis.HasDirectAnswer);
        Assert.True(analysis.HasFaqSection);
        Assert.True(analysis.HasFaqSchema);
        Assert.True(analysis.HasArticleSchema);
        Assert.True(analysis.HasHowToSchema);
    }

    [Fact]
    public void AnalyzeHtmlPage_returns_false_for_thin_page_without_schema_or_faq()
    {
        const string html = "<html><body><div>Click here</div></body></html>";

        var analysis = AeoSiteAuditorService.AnalyzeHtmlPage(html);

        Assert.False(analysis.HasDirectAnswer);
        Assert.False(analysis.HasFaqSection);
        Assert.False(analysis.HasFaqSchema);
        Assert.False(analysis.HasArticleSchema);
        Assert.False(analysis.HasHowToSchema);
    }

    [Fact]
    public async Task AuditSiteAsync_persists_snapshot_with_profile_checklist_and_creates_gaps()
    {
        var siteId = Guid.NewGuid();
        var site = new AeoSite
        {
            Id = siteId,
            OwnerUserId = "user-1",
            Domain = "example.com",
            BrandName = "Example"
        };

        var repo = new InMemoryAuditRepo
        {
            Prompts =
            [
                new AeoPrompt
                {
                    Id = Guid.NewGuid(),
                    SiteId = siteId,
                    PromptText = "Best cloud platform?",
                    TargetUrl = "https://example.com/guide",
                    IsActive = true
                }
            ]
        };

        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/robots.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("User-agent: GPTBot\nDisallow: /\n", Encoding.UTF8, "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body><div>Short text</div></body></html>", Encoding.UTF8, "text/html")
            };
        });

        var factory = new StubHttpClientFactory(new HttpClient(handler));
        var auditor = new AeoSiteAuditorService(repo, factory, NullLogger<AeoSiteAuditorService>.Instance);

        var snapshot = await auditor.AuditSiteAsync(site);

        Assert.NotNull(repo.InsertedSnapshot);
        Assert.False(snapshot.RobotsAllowedBots["GPTBot"]);
        Assert.True(snapshot.RobotsAllowedBots["ClaudeBot"]);
        Assert.Equal(1, snapshot.PagesChecked);
        Assert.Equal(0, snapshot.FaqSchemaCount);

        var profileFindings = snapshot.Findings.Where(f => f.Check == "third_party_profile").ToList();
        Assert.Equal(6, profileFindings.Count);
        Assert.Contains(profileFindings, f => f.Url == "profile:Site");
        Assert.Contains(profileFindings, f => f.Url == "profile:LinkedIn");
        Assert.Contains(profileFindings, f => f.Url == "profile:Crunchbase");
        Assert.Contains(profileFindings, f => f.Url == "profile:Wikidata");
        Assert.Contains(profileFindings, f => f.Url == "profile:GBP");
        Assert.Contains(profileFindings, f => f.Url == "profile:Review Sites");

        Assert.NotEmpty(repo.UpsertedGaps);
        Assert.Contains(repo.UpsertedGaps, g => g.Title.Contains("GPTBot", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AuditSiteAsync_resolves_relative_target_urls_against_site_domain()
    {
        var siteId = Guid.NewGuid();
        var site = new AeoSite
        {
            Id = siteId,
            OwnerUserId = "user-1",
            Domain = "example.com",
            BrandName = "Example"
        };

        var repo = new InMemoryAuditRepo
        {
            Prompts =
            [
                new AeoPrompt
                {
                    Id = Guid.NewGuid(),
                    SiteId = siteId,
                    PromptText = "Pricing?",
                    TargetUrl = "/pricing",
                    IsActive = true
                }
            ]
        };

        var requestedUrls = new List<string>();
        var handler = new StubHttpHandler(req =>
        {
            requestedUrls.Add(req.RequestUri!.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body><div>Ok</div></body></html>", Encoding.UTF8, "text/html")
            };
        });

        var auditor = new AeoSiteAuditorService(
            repo,
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<AeoSiteAuditorService>.Instance);

        var snapshot = await auditor.AuditSiteAsync(site);

        Assert.Contains("https://example.com/pricing", requestedUrls);
        Assert.Equal(1, snapshot.PagesChecked);
    }

    [Fact]
    public async Task AuditSiteAsync_reuses_open_gap_ids_and_skips_done_or_dismissed_gaps()
    {
        var siteId = Guid.NewGuid();
        var site = new AeoSite
        {
            Id = siteId,
            OwnerUserId = "user-1",
            Domain = "example.com",
            BrandName = "Example"
        };

        var openGapId = Guid.NewGuid();
        var doneGapId = Guid.NewGuid();
        var repo = new InMemoryAuditRepo
        {
            Prompts =
            [
                new AeoPrompt
                {
                    Id = Guid.NewGuid(),
                    SiteId = siteId,
                    PromptText = "Best cloud platform?",
                    TargetUrl = "https://example.com/guide",
                    IsActive = true
                }
            ]
        };
        repo.UpsertedGaps.Add(new AeoGapAction
        {
            Id = openGapId,
            SiteId = siteId,
            Title = "Allow GPTBot in robots.txt",
            TargetUrl = "https://example.com/robots.txt",
            Status = "open"
        });
        repo.UpsertedGaps.Add(new AeoGapAction
        {
            Id = doneGapId,
            SiteId = siteId,
            Title = "Add FAQPage JSON-LD schema",
            TargetUrl = "https://example.com/guide",
            Status = "done"
        });

        var handler = new StubHttpHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.EndsWith("/robots.txt", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("User-agent: GPTBot\nDisallow: /\n", Encoding.UTF8, "text/plain")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body><div>Short text</div></body></html>", Encoding.UTF8, "text/html")
            };
        });

        var auditor = new AeoSiteAuditorService(
            repo,
            new StubHttpClientFactory(new HttpClient(handler)),
            NullLogger<AeoSiteAuditorService>.Instance);

        await auditor.AuditSiteAsync(site);

        Assert.Single(repo.UpsertedGaps, g => g.Id == openGapId);
        Assert.Single(repo.UpsertedGaps, g => g.Id == doneGapId);
        Assert.DoesNotContain(repo.UpsertedGaps, g =>
            g.Title == "Add FAQPage JSON-LD schema" && g.Id != doneGapId);
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class InMemoryAuditRepo : IAeoRepository
    {
        public List<AeoPrompt> Prompts { get; init; } = [];
        public AeoAuditSnapshot? InsertedSnapshot { get; private set; }
        public List<AeoGapAction> UpsertedGaps { get; } = [];

        public Task<IReadOnlyList<AeoPrompt>> ListPromptsAsync(Guid siteId, bool activeOnly = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoPrompt>>(Prompts);

        public Task<AeoAuditSnapshot> InsertAuditSnapshotAsync(AeoAuditSnapshot snapshot, CancellationToken ct = default)
        {
            if (snapshot.Id == Guid.Empty) snapshot.Id = Guid.NewGuid();
            InsertedSnapshot = snapshot;
            return Task.FromResult(snapshot);
        }

        public Task<IReadOnlyList<AeoGapAction>> ListGapActionsAsync(Guid siteId, string? status = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<AeoGapAction>>(
                UpsertedGaps.Where(g => g.SiteId == siteId && (status is null || string.Equals(g.Status, status, StringComparison.OrdinalIgnoreCase))).ToList());

        public Task<AeoGapAction> UpsertGapActionAsync(AeoGapAction action, CancellationToken ct = default)
        {
            if (action.Id == Guid.Empty)
            {
                action.Id = Guid.NewGuid();
                UpsertedGaps.Add(action);
            }
            else
            {
                var idx = UpsertedGaps.FindIndex(g => g.Id == action.Id);
                if (idx >= 0) UpsertedGaps[idx] = action;
                else UpsertedGaps.Add(action);
            }
            return Task.FromResult(action);
        }

        public Task<IReadOnlyList<AeoSite>> ListSitesAsync(string ownerUserId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoSite>> ListWeeklyScheduledSitesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSite?> GetSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSite> CreateSiteAsync(AeoSite site, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSite?> UpdateSiteAsync(AeoSite site, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoPrompt?> GetPromptAsync(Guid promptId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoPrompt> CreatePromptAsync(AeoPrompt prompt, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoPrompt>> UpsertPromptsAsync(Guid siteId, IReadOnlyList<AeoPrompt> prompts, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoPrompt?> UpdatePromptAsync(AeoPrompt prompt, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeletePromptAsync(Guid promptId, Guid siteId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSweepRun> CreateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSweepRun?> GetSweepRunAsync(Guid runId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoSweepRun>> ListSweepRunsAsync(Guid siteId, int limit = 20, CancellationToken ct = default) => throw new NotImplementedException();
        public Task UpdateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<int> FailStaleRunningSweepsAsync(string errorMessage, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoSweepResult> InsertSweepResultAsync(AeoSweepResult result, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsByRunAsync(Guid runId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsBySiteAsync(Guid siteId, string? conditionsHash = null, int limit = 500, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoScoreSummary>> GetScoreSummariesAsync(Guid siteId, string? conditionsHash = null, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoAuditSnapshot?> GetLatestAuditSnapshotAsync(Guid siteId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoAuditSnapshot>> ListAuditSnapshotsAsync(Guid siteId, int limit = 20, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> UpdateGapActionStatusAsync(Guid actionId, Guid siteId, string status, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<AeoChangeTag>> ListChangeTagsAsync(Guid siteId, int limit = 50, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<AeoChangeTag> CreateChangeTagAsync(AeoChangeTag tag, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<bool> DeleteChangeTagAsync(Guid tagId, Guid siteId, CancellationToken ct = default) => throw new NotImplementedException();
    }
}
