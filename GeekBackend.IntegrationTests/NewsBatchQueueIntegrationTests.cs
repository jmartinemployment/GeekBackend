extern alias GeekRepo;

using System.Text.Json;
using GeekRepo::GeekRepository.Controllers.News;
using GeekRepo::GeekRepository.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// The batch queue against a real Postgres: a batch is queued once, claims take the oldest first, two claims running at
/// once never take the same batch, and a finish is refused to any caller but the one that claimed. Runs only with
/// TEST_DATABASE_URL set. The statement's shape is asserted on every run by NewsBatchSchemaParityTests.
/// </summary>
public sealed class NewsBatchQueueIntegrationTests
{
    private static NewsDbContext Context() =>
        new(new DbContextOptionsBuilder<NewsDbContext>().UseNpgsql(IntegrationTestConfig.DatabaseUrl!).Options);

    private static NewsBatchQueueRequest Batch(Guid run, string topic = "ai") => new()
    {
        CollectionRunId = run,
        Topic = topic,
        Articles =
        [
            new NewsBatchArticleRequest
            {
                Url = "https://example.com/ai/story",
                AggregatorArticleId = Guid.NewGuid().ToString(),
                Source = JsonSerializer.Deserialize<JsonElement>("""{"schemaType":"NewsArticle","headline":"A headline"}"""),
            },
        ],
    };

    private static NewsBatchQueuedResponse Queued(IActionResult result) =>
        Assert.IsType<NewsBatchQueuedResponse>(Assert.IsType<OkObjectResult>(result).Value);

    private static NewsBatchClaimedResponse Claimed(IActionResult result) =>
        Assert.IsType<NewsBatchClaimedResponse>(Assert.IsType<OkObjectResult>(result).Value);

    /// <summary>Claims until nothing is queued, so the checks below see only the batches they queue themselves.</summary>
    private static async Task DrainAsync()
    {
        await using var db = Context();
        var controller = new NewsController(db);
        for (var i = 0; i < 10_000; i++)
        {
            if (await controller.ClaimBatch(new NewsBatchClaimRequest { ClaimedBy = "drain" }, CancellationToken.None) is NoContentResult)
                return;
        }
        Assert.Fail("The queue did not empty.");
    }

    [Fact]
    public async Task A_batch_is_queued_once_and_a_repeat_names_the_batch_already_queued()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();

        await using var db = Context();
        var controller = new NewsController(db);
        var run = Guid.NewGuid();

        var first = Queued(await controller.QueueBatch(Batch(run), CancellationToken.None));
        var repeat = Queued(await controller.QueueBatch(Batch(run), CancellationToken.None));

        Assert.True(first.Accepted);
        Assert.False(repeat.Accepted);
        Assert.Equal(first.BatchId, repeat.BatchId);
    }

    [Fact]
    public async Task Claims_take_the_oldest_queued_batch_first_and_answer_204_when_none_is_left()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        await DrainAsync();

        await using var db = Context();
        var controller = new NewsController(db);
        var older = Queued(await controller.QueueBatch(Batch(Guid.NewGuid()), CancellationToken.None)).BatchId;
        var newer = Queued(await controller.QueueBatch(Batch(Guid.NewGuid()), CancellationToken.None)).BatchId;

        var first = Claimed(await controller.ClaimBatch(new NewsBatchClaimRequest { ClaimedBy = "crawler-a" }, CancellationToken.None));
        var second = Claimed(await controller.ClaimBatch(new NewsBatchClaimRequest { ClaimedBy = "crawler-a" }, CancellationToken.None));

        Assert.Equal(older, first.Id);
        Assert.Equal(JsonValueKind.Array, first.Articles.ValueKind);
        Assert.Equal(newer, second.Id);
        Assert.IsType<NoContentResult>(await controller.ClaimBatch(new NewsBatchClaimRequest { ClaimedBy = "crawler-a" }, CancellationToken.None));
    }

    [Fact]
    public async Task Two_claims_running_at_once_never_take_the_same_batch()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        await DrainAsync();

        await using (var seed = Context())
        {
            var controller = new NewsController(seed);
            await controller.QueueBatch(Batch(Guid.NewGuid()), CancellationToken.None);
            await controller.QueueBatch(Batch(Guid.NewGuid()), CancellationToken.None);
        }

        await using var one = Context();
        await using var two = Context();
        var claims = await Task.WhenAll(
            new NewsController(one).ClaimBatch(new NewsBatchClaimRequest { ClaimedBy = "crawler-a" }, CancellationToken.None),
            new NewsController(two).ClaimBatch(new NewsBatchClaimRequest { ClaimedBy = "crawler-b" }, CancellationToken.None));

        var ids = claims.Select(answer => Claimed(answer).Id).ToList();
        Assert.Equal(2, ids.Distinct().Count());
    }

    [Fact]
    public async Task Only_the_caller_that_claimed_a_batch_can_finish_it()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await SqlMigrationTestHelper.ApplyAsync();
        await DrainAsync();

        await using var db = Context();
        var controller = new NewsController(db);
        var id = Queued(await controller.QueueBatch(Batch(Guid.NewGuid()), CancellationToken.None)).BatchId;
        Assert.Equal(id, Claimed(await controller.ClaimBatch(new NewsBatchClaimRequest { ClaimedBy = "crawler-a" }, CancellationToken.None)).Id);

        Assert.IsType<ConflictObjectResult>(
            await controller.FinishBatch(id, new NewsBatchFinishRequest { ClaimedBy = "crawler-b" }, CancellationToken.None));
        Assert.IsType<NoContentResult>(
            await controller.FinishBatch(id, new NewsBatchFinishRequest { ClaimedBy = "crawler-a" }, CancellationToken.None));
        Assert.IsType<NoContentResult>(
            await controller.FinishBatch(id, new NewsBatchFinishRequest { ClaimedBy = "crawler-a" }, CancellationToken.None));
        Assert.IsType<NotFoundObjectResult>(
            await controller.FinishBatch(Guid.NewGuid(), new NewsBatchFinishRequest { ClaimedBy = "crawler-a" }, CancellationToken.None));
    }
}
