using System.Globalization;
using GeekAPI.Controllers.GeekCrawler;
using GeekAPI.HttpClients;
using GeekApplication.Models.GeekCrawler;
using Microsoft.AspNetCore.Mvc;

namespace GeekAPI.Services.GeekCrawler;

/// <summary>
/// Validation and storage shape for a <c>news</c> run created through the ingest route (plan
/// geek-news-aggregator.md, M3). A news run is one verified article: its <c>newsBatchId</c> is the aggregator's
/// collection run, and its <c>newsSource</c> is what the aggregator verified about it. Other crawl types carry
/// neither field.
/// </summary>
public static class GeekCrawlerNewsIngest
{
    public const string SingleSeedMessage = "A news run takes exactly one seed URL.";
    public const string OnlyOnNewsMessage = "newsBatchId and newsSource are only valid when crawlType is news.";

    /// <summary>
    /// Null when the create may proceed; otherwise the reason it is refused (a 400). <paramref name="seedCount"/>
    /// is the number of non-blank seeds the request carried, before normalisation.
    /// </summary>
    public static string? Refusal(
        string crawlType,
        int seedCount,
        string? newsBatchId,
        GeekCrawlerIngestController.IngestNewsSource? newsSource)
    {
        if (crawlType != CrawlTypes.News)
            return newsBatchId is null && newsSource is null ? null : OnlyOnNewsMessage;

        if (seedCount != 1) return SingleSeedMessage;
        if (!Guid.TryParse(newsBatchId, out _))
            return "newsBatchId is required on a news run and must be a GUID.";
        if (newsSource is null)
            return "newsSource is required on a news run.";
        if (!Guid.TryParse(newsSource.AggregatorArticleId, out _))
            return "newsSource.aggregatorArticleId is required and must be a GUID.";
        if (string.IsNullOrWhiteSpace(newsSource.SchemaType))
            return "newsSource.schemaType is required.";
        if (string.IsNullOrWhiteSpace(newsSource.Headline))
            return "newsSource.headline is required.";
        if (!TryParseDate(newsSource.DatePublished, out _))
            return "newsSource.datePublished is required and must be an ISO 8601 date.";
        if (string.IsNullOrWhiteSpace(newsSource.Publisher?.Name))
            return "newsSource.publisher.name is required.";

        return null;
    }

    /// <summary>
    /// The news fields as stored: GUIDs in the "D" form, the date in UTC ISO 8601, blank authors dropped, a blank
    /// publisher url left out. Call only after <see cref="Refusal"/> returned null for a news run.
    /// </summary>
    public static (string NewsBatchId, GeekCrawlerNewsSourceDto NewsSource) Fields(
        string newsBatchId,
        GeekCrawlerIngestController.IngestNewsSource source)
    {
        TryParseDate(source.DatePublished, out var published);
        var authors = (source.Authors ?? [])
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Select(a => a!.Trim())
            .ToList();
        var publisherUrl = string.IsNullOrWhiteSpace(source.Publisher?.Url) ? null : source.Publisher.Url!.Trim();

        return (
            Guid.Parse(newsBatchId).ToString("D"),
            new GeekCrawlerNewsSourceDto(
                Guid.Parse(source.AggregatorArticleId!).ToString("D"),
                source.SchemaType!.Trim(),
                source.Headline!.Trim(),
                published.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                authors,
                new GeekCrawlerNewsPublisherDto(source.Publisher!.Name!.Trim(), publisherUrl)));
    }

    /// <summary>
    /// A date with no offset is read as UTC, as the aggregator reads its own. Anything the invariant parser does
    /// not accept is refused.
    /// </summary>
    public static bool TryParseDate(string? text, out DateTimeOffset date) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out date);

    /// <summary>
    /// The 409 for a news create whose URL already has a run. GeekAPI's own problem+json, carrying the run that
    /// holds the URL so the caller can link to it.
    /// </summary>
    public static ProblemDetails DuplicateProblem(string seed, Guid existingRunId)
    {
        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "A run for this news article already exists",
            Detail = $"News run {existingRunId:D} already crawls {seed}. No run was created; delete that run to crawl the article again.",
        };
        problem.Extensions["runId"] = existingRunId;
        return problem;
    }
}
