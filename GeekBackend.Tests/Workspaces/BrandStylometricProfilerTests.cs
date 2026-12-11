using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Workspaces;

public sealed class BrandStylometricProfilerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 18, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ComputeFromPages_calculates_deterministic_stylometrics_over_typed_blocks_and_skips_code()
    {
        var runId = Guid.NewGuid();
        var pages = new List<IReadOnlyList<TypedCrawlBlock>>
        {
            new List<TypedCrawlBlock>
            {
                new("heading", "Managed IT Services for Local Businesses", Level: 1),
                new("paragraph", "We keep small business networks secure and reliable. Don't wait until downtime hits!"),
                new("paragraph", "How fast can our support team respond? We answer every managed support call promptly."),
                new("listItem", "Managed support monitoring around the clock."),
                new("row", null, Cells: ["Small business plan", "Managed support included"]),
                new("code", "const secret = 'this_code_block_must_not_pollute_bigrams'; // !!! ???"),
            },
            new List<TypedCrawlBlock>
            {
                new("quote", "Our managed support team fixed our office network fast! 🚀"),
                new("term", "Managed Support"),
                new("definition", "Proactive small business IT monitoring and rapid helpdesk response."),
            },
        };

        var report = BrandStylometricProfiler.ComputeFromPages(pages, runId, Now);

        Assert.Equal(2, report.PageCount);
        Assert.True(report.WordCount > 40);
        Assert.True(report.SentenceCount >= 6);
        Assert.True(report.AvgSentenceWords > 0);
        Assert.True(report.StdDevSentenceWords >= 0);
        Assert.True(report.AvgParagraphWords > 0);
        Assert.True(report.FleschKincaidGrade > 0);
        Assert.True(report.ContractionRatePer100Words > 0);
        Assert.True(report.ExclamationRatePer100Sentences > 0);
        Assert.True(report.QuestionRatePer100Sentences > 0);
        Assert.Equal(1, report.EmojiCount);
        Assert.True(report.FirstPersonRatio > 0);
        Assert.Equal(runId, report.ComputedFromRunId);
        Assert.Equal(Now, report.ComputedAtUtc);

        // Domain bigrams exclude stopwords & code blocks, and include repeated domain terms.
        Assert.True(report.TopBigrams.Count <= 15);
        Assert.Contains(report.TopBigrams, b => b.Phrase == "managed support" && b.Count >= 3);
        Assert.DoesNotContain(report.TopBigrams, b => b.Phrase.Contains("secret", StringComparison.OrdinalIgnoreCase));

        // Deterministic: running twice produces identical output.
        var report2 = BrandStylometricProfiler.ComputeFromPages(pages, runId, Now);
        Assert.Equal(report.WordCount, report2.WordCount);
        Assert.Equal(report.FleschKincaidGrade, report2.FleschKincaidGrade);
        Assert.Equal(report.TopBigrams, report2.TopBigrams);
    }

    [Fact]
    public async Task RefreshWorkspaceStylometricsAsync_persists_stylometrics_and_preserves_existing_profile_and_tokens()
    {
        var workspaceId = Guid.NewGuid();
        var runId = Guid.NewGuid();
        var pagesPayload = JsonSerializer.Serialize(new[]
        {
            new
            {
                id = Guid.NewGuid(),
                runId,
                origin = "https://geekatyourspot.com",
                url = "https://geekatyourspot.com/",
                finalUrl = "https://geekatyourspot.com/",
                statusCode = 200,
                robotsAllowed = true,
                crawledAtUtc = Now,
                blocks = new object[]
                {
                    new { kind = "heading", level = 1, text = "Geek @ Your Spot IT Services" },
                    new { kind = "paragraph", text = "We help local businesses stay online every day. Need reliable support? We're here!" },
                },
            },
        });

        var handler = new SingleResponseHandler(pagesPayload);
        var crawlerRepo = new HttpGeekCrawlerRepository(
            new HttpClient(handler) { BaseAddress = new Uri("http://repo.local/") },
            NullLogger<HttpGeekCrawlerRepository>.Instance);

        var designTokens = JsonDocument.Parse("{\"primaryHex\":\"#0B162A\"}").RootElement.Clone();
        var brandStore = new RecordingBrandStore(workspaceId, designTokens);
        var workspaceStore = new StubWorkspaceStore(workspaceId);

        var profiler = new BrandStylometricProfiler(
            crawlerRepo,
            brandStore,
            workspaceStore,
            new FakeTimeProvider(Now),
            NullLogger<BrandStylometricProfiler>.Instance);

        var refreshed = await profiler.RefreshWorkspaceStylometricsAsync(workspaceId, runId);
        Assert.True(refreshed.IsSuccess);
        Assert.NotNull(brandStore.LastUpsert);
        Assert.Equal("Geek @ Your Spot", brandStore.LastUpsert!.CanonicalBrandName);
        Assert.Equal(runId, brandStore.LastUpsert.BrandSiteCrawlRunId);
        Assert.NotNull(brandStore.LastUpsert.BrandDesignTokensJson);
        Assert.Equal("#0B162A", brandStore.LastUpsert.BrandDesignTokensJson!.Value.GetProperty("primaryHex").GetString());
        Assert.True(brandStore.LastUpsert.StylometricsJson!.Value.GetProperty("wordCount").GetInt32() > 10);
        Assert.Equal(runId.ToString("D"), brandStore.LastUpsert.StylometricsJson!.Value.GetProperty("computedFromRunId").GetString());
    }

    private sealed class SingleResponseHandler(string json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class RecordingBrandStore(Guid workspaceId, JsonElement existingTokens) : IBrandBrainStore
    {
        public UpsertBrandProfileCommand? LastUpsert { get; private set; }
        private readonly BrandProfile _existing = new(
            Guid.NewGuid(), workspaceId, null, BrandProfileKinds.BrandBase, "Geek @ Your Spot", "Geek @ Your Spot",
            "geekatyourspot.com", "Book a consult", "https://geekatyourspot.com/services",
            JsonDocument.Parse("{}").RootElement.Clone(), JsonDocument.Parse("{}").RootElement.Clone(),
            null, null, 1, Now, Now, existingTokens);

        public Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid wsId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandProfile>> GetBaseProfileAsync(Guid wsId, CancellationToken ct = default) => Task.FromResult(Result<BrandProfile>.Success(_existing));
        public Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid wsId, UpsertBrandProfileCommand command, CancellationToken ct = default)
        {
            LastUpsert = command;
            var updated = _existing with
            {
                StylometricsJson = command.StylometricsJson ?? _existing.StylometricsJson,
                BrandSiteCrawlRunId = command.BrandSiteCrawlRunId,
                BrandSiteCrawledAt = command.BrandSiteCrawledAt,
                BrandDesignTokensJson = command.BrandDesignTokensJson,
                Version = _existing.Version + 1,
            };
            return Task.FromResult(Result<BrandProfile>.Success(updated));
        }
        public Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(Guid wsId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(Guid wsId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeletePolicyRuleAsync(Guid wsId, Guid ruleId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(Guid wsId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> CreateFactAsync(Guid wsId, CreateBrandFactCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<BrandFact>> UpdateFactStatusAsync(Guid wsId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class StubWorkspaceStore(Guid workspaceId) : IWorkspaceStore
    {
        private readonly Workspace _ws = new(workspaceId, Guid.NewGuid(), "Geek @ Your Spot", StoreLimits.DefaultStorageQuotaBytes, Now, false);
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> GetAsync(Guid wsId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid wsId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid wsId, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
