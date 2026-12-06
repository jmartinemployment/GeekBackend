using System.Text.Json;
using GeekRepository.Controllers.News;
using GeekRepository.Data;

namespace GeekBackend.Tests.News;

/// <summary>
/// What the store refuses before a write, and the since parameter's reading. The schema refuses the rest, and the route maps
/// that to a 400 or 409, so these are the refusals that need a reason of their own.
/// </summary>
public class NewsRequestValidationTests
{
    private static NewsFeedRequest Feed(string? kind = NewsFeedKinds.Rss, bool allowArticleType = false) => new()
    {
        Id = Guid.Parse("3f2c0a6e-1b7d-4c1e-9a55-0c3d2e8f1a10"),
        Name = "Example",
        Topic = "ai",
        Url = "https://example.com/feed.xml",
        Kind = kind,
        AllowArticleType = allowArticleType,
        Enabled = true,
        CreatedAt = DateTimeOffset.Parse("2026-12-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
    };

    [Fact]
    public void A_complete_feed_is_accepted()
    {
        Assert.Null(NewsController.ValidateFeed(Feed()));
    }

    [Fact]
    public void A_search_feed_is_accepted_without_article_types()
    {
        Assert.Null(NewsController.ValidateFeed(Feed(NewsFeedKinds.Search)));
    }

    [Fact]
    public void A_search_feed_never_allows_article_types()
    {
        Assert.Equal(
            "A search feed never allows Article types.",
            NewsController.ValidateFeed(Feed(NewsFeedKinds.Search, allowArticleType: true)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("podcast")]
    public void A_feed_kind_must_be_one_the_schema_allows(string? kind) =>
        Assert.Equal("A feed's kind is rss, atom or search.", NewsController.ValidateFeed(Feed(kind)));

    [Fact]
    public void A_feed_needs_its_name_topic_and_url()
    {
        var noName = Feed();
        noName.Name = " ";
        Assert.Equal("A feed needs a name.", NewsController.ValidateFeed(noName));

        var noTopic = Feed();
        noTopic.Topic = null;
        Assert.Equal("A feed needs a topic.", NewsController.ValidateFeed(noTopic));

        var noUrl = Feed();
        noUrl.Url = "";
        Assert.Equal("A feed needs a url.", NewsController.ValidateFeed(noUrl));
    }

    private static NewsBatchQueueRequest Batch(params NewsBatchArticleRequest[] articles) => new()
    {
        CollectionRunId = Guid.Parse("9a4b1c2d-3e4f-4a5b-8c6d-7e8f9a0b1c2d"),
        Topic = "ai",
        Articles = articles.ToList(),
    };

    private static NewsBatchArticleRequest Article(string aggregatorArticleId = "6f1c0d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f") => new()
    {
        Url = "https://example.com/ai/story",
        AggregatorArticleId = aggregatorArticleId,
        Source = JsonSerializer.Deserialize<JsonElement>("""{"schemaType":"NewsArticle","headline":"A headline"}"""),
    };

    [Fact]
    public void A_complete_batch_is_accepted()
    {
        Assert.Null(NewsController.ValidateBatch(Batch(Article())));
    }

    [Fact]
    public void A_batch_needs_its_collection_run_topic_and_at_least_one_article()
    {
        var noRun = Batch(Article());
        noRun.CollectionRunId = Guid.Empty;
        Assert.Equal("A batch needs its collectionRunId.", NewsController.ValidateBatch(noRun));

        var noTopic = Batch(Article());
        noTopic.Topic = " ";
        Assert.Equal("A batch needs its topic.", NewsController.ValidateBatch(noTopic));

        Assert.Equal("A batch needs at least one article.", NewsController.ValidateBatch(Batch()));

        var noList = Batch(Article());
        noList.Articles = null;
        Assert.Equal("A batch needs at least one article.", NewsController.ValidateBatch(noList));
    }

    [Fact]
    public void Every_article_needs_its_url_its_aggregator_id_and_a_source_object()
    {
        var noUrl = Article();
        noUrl.Url = "";
        Assert.Equal("Every article needs its url.", NewsController.ValidateBatch(Batch(noUrl)));

        var noId = Article();
        noId.AggregatorArticleId = null;
        Assert.Equal("Every article needs its aggregatorArticleId.", NewsController.ValidateBatch(Batch(noId)));

        var notObject = Article();
        notObject.Source = JsonSerializer.Deserialize<JsonElement>("\"NewsArticle\"");
        Assert.Equal("Every article needs its source, as an object.", NewsController.ValidateBatch(Batch(notObject)));

        var absent = Article();
        absent.Source = default;
        Assert.Equal("Every article needs its source, as an object.", NewsController.ValidateBatch(Batch(absent)));
    }

    [Fact]
    public void A_batch_names_each_article_once()
    {
        var first = Article("6f1c0d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f");
        var again = Article("6f1c0d2e-3a4b-4c5d-8e6f-7a8b9c0d1e2f");
        Assert.Equal("The batch names one article more than once.", NewsController.ValidateBatch(Batch(first, again)));
    }

    [Fact]
    public void Verified_metadata_is_required_whole()
    {
        Assert.Equal("A verified article needs its metadata.", NewsController.ValidateMetadata(null));

        var complete = new NewsMetadataDto
        {
            SchemaType = "NewsArticle",
            Headline = "A headline",
            DatePublished = DateTimeOffset.Parse("2026-12-04T14:00:00Z", System.Globalization.CultureInfo.InvariantCulture),
            AuthorNames = [],
            PublisherName = "Example News",
            PublisherUrl = "https://example.com",
            JsonLd = "{}",
        };
        Assert.Null(NewsController.ValidateMetadata(complete));

        complete.AuthorNames = null;
        Assert.Equal(
            "metadata.authorNames is required; an empty array when the page names no one.",
            NewsController.ValidateMetadata(complete));
    }

    [Theory]
    [InlineData("2026-12-01", "2026-12-01T00:00:00+00:00")]
    [InlineData("2026-12-01T10:00:00Z", "2026-12-01T10:00:00+00:00")]
    [InlineData("2026-12-01T10:00:00+05:00", "2026-12-01T05:00:00+00:00")]
    public void The_since_parameter_is_read_as_an_instant_and_a_date_without_an_offset_as_utc(string text, string expected)
    {
        Assert.True(NewsController.TryParseSince(text, out var since));
        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), since);
        Assert.Equal(TimeSpan.Zero, since.Offset);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("yesterday")]
    public void A_missing_or_unreadable_since_is_refused(string? text) =>
        Assert.False(NewsController.TryParseSince(text, out _));
}
