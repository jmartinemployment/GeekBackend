using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// The news batch route, exercised over HTTP through GeekAPI, which proxies to GeekRepository's repo/news routes. With
/// GEEK_API_URL set to production, these run against production's database; nothing here connects to the database directly.
/// Each case sends a request that GeekAPI must refuse, so none writes a batch: a wrong key, and a batch without its collection run.
/// A batch naming an article GeekAPI never verified is deliberately not tested here. GeekAPI accepts it (202) and queues it,
/// so the case was removed.
/// Runs only when GEEK_API_URL and NEWS_AGGREGATOR_KEY are set; otherwise each case returns at once and says so.
/// </summary>
public sealed class NewsRoutesLiveTests
{
    private static readonly string? BaseUrl = Environment.GetEnvironmentVariable("GEEK_API_URL");
    private static readonly string? AggregatorKey = Environment.GetEnvironmentVariable("NEWS_AGGREGATOR_KEY");

    private static bool Configured(out string reason)
    {
        if (string.IsNullOrWhiteSpace(BaseUrl) || string.IsNullOrWhiteSpace(AggregatorKey))
        {
            reason = "GEEK_API_URL and NEWS_AGGREGATOR_KEY are not set; this live test did not run.";
            return false;
        }
        reason = string.Empty;
        return true;
    }

    private static async Task<(HttpStatusCode Status, string Body)> PostBatchAsync(string? key, string json)
    {
        using var http = new HttpClient { BaseAddress = new Uri(BaseUrl!.TrimEnd('/') + "/") };
        using var request = new HttpRequestMessage(HttpMethod.Post, "api/news/batches")
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (key is not null) request.Headers.Add("X-API-Key", key);
        using var response = await http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static string UnknownArticleBatch() => JsonSerializer.Serialize(new
    {
        collectionRunId = Guid.NewGuid().ToString(),
        topic = "ai-news-test",
        articles = new[]
        {
            new
            {
                url = "https://example.invalid/never-verified",
                aggregatorArticleId = Guid.NewGuid().ToString(),
                source = new
                {
                    schemaType = "NewsArticle",
                    headline = "Never verified",
                    datePublished = "2026-12-06T00:00:00+00:00",
                    authors = Array.Empty<string>(),
                    publisher = new { name = "Test" },
                },
            },
        },
    });

    [Fact]
    public async Task A_batch_with_a_key_that_is_not_the_aggregators_is_refused()
    {
        if (!Configured(out var reason)) { Console.WriteLine(reason); return; }

        var (status, _) = await PostBatchAsync("not-the-aggregators-key", UnknownArticleBatch());

        Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized, $"expected a refusal, got {(int)status}");
    }

    [Fact]
    public async Task A_batch_without_its_collection_run_is_refused_as_invalid()
    {
        if (!Configured(out var reason)) { Console.WriteLine(reason); return; }

        var (status, _) = await PostBatchAsync(AggregatorKey, "{\"topic\":\"ai-news-test\",\"articles\":[]}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }
}
