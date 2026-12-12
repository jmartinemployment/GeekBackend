namespace GeekAPI.HttpClients;

/// <summary>
/// Narrow reader for listing a user's crawl runs without coupling consumers to concrete
/// <see cref="HttpGeekCrawlerRepository"/>.
/// </summary>
public interface IGeekCrawlerRunReader
{
    Task<IReadOnlyList<GeekCrawlerRunDto>> ListRunsForUserAsync(
        string ownerUserId,
        string? crawlType = null,
        int limit = 50,
        CancellationToken ct = default);
}
