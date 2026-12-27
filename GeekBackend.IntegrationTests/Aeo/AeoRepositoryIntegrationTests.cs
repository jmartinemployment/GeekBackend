extern alias GeekRepo;

using GeekApplication.Models.Aeo;
using GeekApplication.Services.Aeo;
using GeekRepo::GeekRepository.Infrastructure;
using GeekRepo::GeekRepository.Repositories.Aeo;
using Xunit;

namespace GeekBackend.IntegrationTests.Aeo;

/// <summary>
/// Verifies the <c>geek_aeo</c> SQL migration and <see cref="AeoRepository"/> against a real PostgreSQL
/// instance when <c>TEST_DATABASE_URL</c> is configured.
/// </summary>
public sealed class AeoRepositoryIntegrationTests
{
    [Fact]
    public async Task Schema_applies_and_full_aeo_lifecycle_round_trips_through_postgres()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();

        var repo = new AeoRepository(new NpgsqlConnectionFactory(IntegrationTestConfig.DatabaseUrl!));
        var ownerId = $"test-owner-{Guid.NewGuid():N}";

        // 1. Sites (owner-scoped)
        var site = await repo.CreateSiteAsync(new AeoSite
        {
            OwnerUserId = ownerId,
            Domain = $"aeo-test-{Guid.NewGuid():N}.example.com",
            BrandName = "Geek AEO Test",
            BrandVariants = new List<string> { "Geek AEO Test", "GeekAEO" },
            Competitors = new List<AeoCompetitor>
            {
                new() { Name = "RivalCo", Domain = "rival.example.com", BrandVariants = new List<string> { "RivalCo" } }
            }
        });

        var otherOwnerGet = await repo.GetSiteAsync(site.Id, "other-user");
        Assert.Null(otherOwnerGet);

        var fetchedSite = await repo.GetSiteAsync(site.Id, ownerId);
        Assert.NotNull(fetchedSite);
        Assert.Equal("Geek AEO Test", fetchedSite.BrandName);
        Assert.Single(fetchedSite.Competitors);

        // 2. Prompts + Upsert
        var prompt = await repo.CreatePromptAsync(new AeoPrompt
        {
            SiteId = site.Id,
            PromptText = "best aeo platform for agencies",
            Topic = "aeo",
            BuyingStage = "comparison",
            Source = "manual",
            IsActive = true,
        });

        var upserted = await repo.UpsertPromptsAsync(site.Id, new[]
        {
            new AeoPrompt
            {
                SiteId = site.Id,
                PromptText = prompt.PromptText,
                Topic = "aeo-updated",
                BuyingStage = "decision",
                Source = "manual",
                IsActive = true,
            }
        });
        var updatedPrompt = Assert.Single(upserted);
        Assert.Equal(prompt.Id, updatedPrompt.Id);
        Assert.Equal("aeo-updated", updatedPrompt.Topic);

        // 3. Sweep run + sweep results + condition-matched score summary
        var run = await repo.CreateSweepRunAsync(new AeoSweepRun
        {
            SiteId = site.Id,
            TriggerType = "manual",
            Status = "running",
            Engines = new List<string> { "openai", "perplexity" },
            SampleCount = 2,
            TotalSamples = 2,
        });

        var hash = AeoScoringCalculator.ComputeConditionsHash("openai", "gpt-4o", true, prompt.PromptText);
        await repo.InsertSweepResultAsync(new AeoSweepResult
        {
            SweepRunId = run.Id,
            SiteId = site.Id,
            PromptId = prompt.Id,
            Engine = "openai",
            Model = "gpt-4o",
            WebSearchEnabled = true,
            ConditionsHash = hash,
            SampleIndex = 0,
            RawAnswer = "Geek AEO Test is great.",
            CitedUrls = new List<string> { $"https://{site.Domain}/guide" },
            Mentioned = true,
            Cited = true,
            Position = 1,
            CompetitorMentions = new List<string> { "RivalCo" },
            Status = "completed",
        });

        var summaries = await repo.GetScoreSummariesAsync(site.Id, hash);
        var summary = Assert.Single(summaries);
        Assert.Equal(1, summary.TotalSamples);
        Assert.Equal(1, summary.MentionCount);
        Assert.Equal(1, summary.CitationCount);
        Assert.Equal(1.0, summary.MentionRate);
        Assert.Equal(0.5, summary.ShareOfVoice);
        Assert.Equal(1, summary.CompetitorMentionCounts["RivalCo"]);

        // 4. Audit snapshot
        var snapshot = await repo.InsertAuditSnapshotAsync(new AeoAuditSnapshot
        {
            SiteId = site.Id,
            RobotsAllowedBots = new Dictionary<string, bool> { ["GPTBot"] = true },
            PagesChecked = 3,
            DirectAnswerCount = 2,
            FaqSchemaCount = 1,
            Findings = new List<AeoAuditFinding>
            {
                new() { Url = $"https://{site.Domain}/", Check = "robots", Passed = true, Detail = "GPTBot allowed" }
            }
        });
        var latestAudit = await repo.GetLatestAuditSnapshotAsync(site.Id);
        Assert.NotNull(latestAudit);
        Assert.Equal(snapshot.Id, latestAudit.Id);

        // 5. Gap actions
        var gap = await repo.UpsertGapActionAsync(new AeoGapAction
        {
            SiteId = site.Id,
            PromptId = prompt.Id,
            Title = "Add FAQ schema",
            Description = "Add FAQPage JSON-LD",
            Priority = "high",
            Status = "open",
        });
        Assert.True(await repo.UpdateGapActionStatusAsync(gap.Id, site.Id, "done"));
        var doneGaps = await repo.ListGapActionsAsync(site.Id, "done");
        Assert.Single(doneGaps);

        // 6. Change tags
        var tag = await repo.CreateChangeTagAsync(new AeoChangeTag
        {
            SiteId = site.Id,
            TagDate = new DateOnly(2026, 12, 27),
            Category = "schema",
            Title = "Published FAQPage JSON-LD",
        });
        var tags = await repo.ListChangeTagsAsync(site.Id);
        Assert.Single(tags);
        Assert.True(await repo.DeleteChangeTagAsync(tag.Id, site.Id));

        // 7. Cleanup (cascades)
        Assert.True(await repo.DeleteSiteAsync(site.Id, ownerId));
        Assert.Null(await repo.GetSiteAsync(site.Id, ownerId));
    }
}
