namespace GeekRepository.Data.Entities.GeekCrawler;

/// <summary>
/// What a news aggregator verified about a news run's article, as the aggregator sent it. Stored on the run
/// (<see cref="GeekCrawlerRun.NewsSource"/>) so a later read can cite the article without re-reading the page.
/// Text throughout: the id is a GUID string and <see cref="DatePublished"/> is ISO 8601 in UTC, so no BSON
/// date serializer has to agree with this class.
/// </summary>
public class GeekCrawlerNewsSource
{
    public string AggregatorArticleId { get; set; } = string.Empty;
    public string SchemaType { get; set; } = string.Empty;
    public string Headline { get; set; } = string.Empty;
    public string DatePublished { get; set; } = string.Empty;
    public List<string> Authors { get; set; } = [];
    public GeekCrawlerNewsPublisher Publisher { get; set; } = new();
}

public class GeekCrawlerNewsPublisher
{
    public string Name { get; set; } = string.Empty;
    public string? Url { get; set; }
}
