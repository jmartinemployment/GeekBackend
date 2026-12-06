using System.Text.Json;

namespace GeekAPI.HttpClients;

public record GeekCrawlerRunDto(
    Guid Id,
    string OwnerUserId,
    string CrawlType,
    string Status,
    string SeedUrlsJson,
    string? SeedKey,
    string? HostProgressJson,
    string? ErrorSummary,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? StartedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    DateTimeOffset? ContentReadyAt = null,
    string? CrawlReportJson = null,
    string? RagState = null,
    int? RagChunksUpserted = null,
    int? RagPagesEnglish = null,
    DateTimeOffset? RagIndexedAtUtc = null,
    // Appended, not inserted beside RagPagesEnglish where it belongs by meaning: this record has
    // positional callers, and inserting shifted every argument after it -- binding a
    // DateTimeOffset? to an int? one position along. Production never constructs this record, it
    // deserializes it by name, so position carries no meaning on the wire.
    int? RagPagesSkippedUnusable = null,
    // Appended for the same reason as RagPagesSkippedUnusable above. Set only on a news run.
    string? NewsBatchId = null,
    GeekCrawlerNewsSourceDto? NewsSource = null);

public record CreateGeekCrawlerRunCommand(
    string OwnerUserId,
    string CrawlType,
    string? SeedUrlsJson,
    string? SeedKey = null,
    string? NewsBatchId = null,
    GeekCrawlerNewsSourceDto? NewsSource = null);

/// <summary>What the aggregator verified about a news run's article. Mirrors GeekRepository's GeekCrawlerNewsSource.</summary>
public record GeekCrawlerNewsSourceDto(
    string AggregatorArticleId,
    string SchemaType,
    string Headline,
    string DatePublished,
    List<string> Authors,
    GeekCrawlerNewsPublisherDto Publisher);

public record GeekCrawlerNewsPublisherDto(string Name, string? Url);

public record PatchGeekCrawlerRunCommand(
    string? Status = null,
    string? HostProgressJson = null,
    string? ErrorSummary = null,
    DateTimeOffset? StartedAtUtc = null,
    DateTimeOffset? CompletedAtUtc = null,
    DateTimeOffset? ContentReadyAt = null,
    bool ClearContentReadyAt = false,
    string? CrawlReportJson = null);

public record PatchRagIndexStatusCommand(
    string? RagState,
    int? RagChunksUpserted,
    int? RagPagesEnglish,
    int? RagPagesSkippedUnusable,
    DateTimeOffset? RagIndexedAtUtc);

public record GeekCrawlerPageDto(
    Guid Id,
    Guid RunId,
    string Origin,
    string Url,
    string FinalUrl,
    int StatusCode,
    bool RobotsAllowed,
    string? Html,
    string? FailureReason,
    DateTimeOffset CrawledAtUtc,
    string? Title = null,
    string? Excerpt = null,
    string? ContentHtml = null,
    JsonElement? Blocks = null);

public record CreateGeekCrawlerPageBatchCommand(
    Guid RunId,
    IReadOnlyList<CreateGeekCrawlerPageItemCommand> Pages);

public record CreateGeekCrawlerPageItemCommand(
    string Origin,
    string Url,
    string? FinalUrl,
    int StatusCode,
    bool RobotsAllowed,
    string? Html,
    string? FailureReason = null,
    string? Title = null,
    string? Excerpt = null,
    string? ContentHtml = null,
    // Passthrough. GeekAPI is transport for blocks, not a consumer — the schema is defined by the
    // crawler and consumed by the RAG Library, so a typed mirror here would be a third definition
    // to keep in sync. Optional so the internal SameOriginBfsCrawler path, which runs no
    // extractor, keeps compiling and behaving unchanged.
    JsonElement? Blocks = null);

public record GeekCrawlerPageBatchResult(
    int Count,
    IReadOnlyList<GeekCrawlerCreatedPageDto> Pages);

public record GeekCrawlerStorageHeadroomDto(
    long TotalBytes,
    long FreeBytes,
    long? AvgPageBytes,
    long? AvgLinkBytes);

public record GeekCrawlerPageActivityDto(
    int PageCount,
    DateTimeOffset? LastCrawledAtUtc);

public record GeekCrawlerPageResumeRowDto(
    string Origin,
    string Url,
    bool HasHtml);

public record GeekCrawlerLinkActivityDto(int LinkCount);

public record GeekCrawlerLinkResumeRowDto(
    string LinkUrl,
    DateTimeOffset DiscoveredAtUtc,
    Guid Id);

public record GeekCrawlerCreatedPageDto(string Url, Guid PageId);

public record CreateGeekCrawlerLinkBatchCommand(
    Guid RunId,
    IReadOnlyList<CreateGeekCrawlerLinkItemCommand> Links);

public record CreateGeekCrawlerLinkItemCommand(
    Guid PageId,
    string FromUrl,
    string LinkUrl,
    bool IsSameOrigin);

public record GeekCrawlerLinkDto(
    Guid Id,
    Guid RunId,
    Guid PageId,
    string FromUrl,
    string LinkUrl,
    bool IsSameOrigin,
    DateTimeOffset DiscoveredAtUtc);

public record GeekCrawlerScheduleDto(
    Guid Id,
    string OwnerUserId,
    string CrawlType,
    string SeedUrlsJson,
    string? SeedKey,
    int IntervalHours,
    bool Enabled,
    DateTimeOffset NextRunUtc,
    DateTimeOffset? LastStartedUtc,
    Guid? LastRunId,
    DateTimeOffset CreatedAtUtc);

public record CreateGeekCrawlerScheduleCommand(
    string OwnerUserId,
    string CrawlType,
    string SeedUrlsJson,
    string? SeedKey = null,
    int? IntervalHours = null,
    bool? Enabled = null,
    DateTimeOffset? NextRunUtc = null);

public record PatchGeekCrawlerScheduleCommand(
    bool? Enabled = null,
    int? IntervalHours = null,
    DateTimeOffset? NextRunUtc = null,
    DateTimeOffset? LastStartedUtc = null,
    Guid? LastRunId = null);

public record ClaimGeekCrawlerScheduleCommand(
    DateTimeOffset ExpectedNextRunUtc,
    DateTimeOffset NewNextRunUtc,
    DateTimeOffset? LastStartedUtc = null);
