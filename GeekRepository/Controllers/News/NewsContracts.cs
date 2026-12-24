using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeekRepository.Controllers.News;

// The wire shapes of repo/news/*, which GeekAPI's api/news proxy forwards unchanged. They are the aggregator's Models.cs
// records, camelCased. String members a store column requires are nullable here, so a JSON null is refused with a reason
// rather than reaching EF as a null the model does not allow.

/// <summary>POST repo/news/feeds. The feed's own record, plus whether it is read and when it was added.</summary>
public sealed class NewsFeedRequest
{
    public Guid Id { get; set; }
    public string? Name { get; set; }
    public string? Topic { get; set; }
    public string? Url { get; set; }
    public string? Kind { get; set; }
    public bool AllowArticleType { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>GET repo/news/feeds/enabled, one element. Exactly the aggregator's Feed record.</summary>
public sealed class NewsFeedResponse
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Url { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool AllowArticleType { get; set; }
}

/// <summary>POST repo/news/runs.</summary>
public sealed class NewsRunStartRequest
{
    public Guid Id { get; set; }
    public DateTimeOffset StartedAt { get; set; }

    [JsonPropertyName("edition_date")]
    public string? EditionDate { get; set; }
}

/// <summary>POST repo/news/runs/{id}/complete.</summary>
public sealed class NewsRunCompleteRequest
{
    public DateTimeOffset FinishedAt { get; set; }
    public NewsCounts? Counts { get; set; }

    [JsonPropertyName("sources_fetched")]
    public int? SourcesFetched { get; set; }

    [JsonPropertyName("raw_items_count")]
    public int? RawItemsCount { get; set; }

    [JsonPropertyName("qualified_count")]
    public int? QualifiedCount { get; set; }

    [JsonPropertyName("edition_published")]
    public bool? EditionPublished { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }
}

/// <summary>POST repo/news/runs/{id}/fail.</summary>
public sealed class NewsRunFailRequest
{
    public DateTimeOffset FinishedAt { get; set; }
    public string? Error { get; set; }
    public NewsCounts? Counts { get; set; }
}

/// <summary>The aggregator's CollectionCounts.</summary>
public sealed class NewsCounts
{
    public int FeedsRead { get; set; }
    public int FeedsSkipped { get; set; }
    public int ItemsSeen { get; set; }
    public int ItemsNew { get; set; }
    public int Verified { get; set; }
    public int Skipped { get; set; }
    public int HandedOff { get; set; }
    public int HandoffRefused { get; set; }
}

/// <summary>POST repo/news/runs/{id}/feeds. The RunId must be the run in the route.</summary>
public sealed class NewsRunFeedRequest
{
    public Guid RunId { get; set; }
    public Guid FeedId { get; set; }
    public string? Status { get; set; }
    public string? SkipReason { get; set; }
    public string? SkipDetail { get; set; }
    public int? HttpStatus { get; set; }
    public int Items { get; set; }
    public int ItemsWithoutLink { get; set; }
}

/// <summary>POST repo/news/articles. UrlHash is the SHA-256 of the normalised URL, as base64 on the wire.</summary>
public sealed class NewsArticleRequest
{
    public Guid Id { get; set; }
    public byte[]? UrlHash { get; set; }
    public string? Topic { get; set; }
    public string? FeedItemUrl { get; set; }
    public Guid FeedId { get; set; }
    public Guid RunId { get; set; }
    public DateTimeOffset DiscoveredAt { get; set; }
}

/// <summary>Answer of POST repo/news/articles. False when the URL was seen before, and nothing was written.</summary>
public sealed class NewsInsertedResponse
{
    public bool Inserted { get; set; }
}

/// <summary>POST repo/news/articles/{id}/resolved-url.</summary>
public sealed class NewsResolvedUrlRequest
{
    public string? ResolvedUrl { get; set; }
    public byte[]? ResolvedUrlHash { get; set; }
}

/// <summary>Answer of POST repo/news/articles/{id}/resolved-url. False when another article already holds the address.</summary>
public sealed class NewsClaimedResponse
{
    public bool Claimed { get; set; }
}

/// <summary>POST repo/news/articles/{id}/skipped.</summary>
public sealed class NewsSkipRequest
{
    public string? Reason { get; set; }
    public string? Detail { get; set; }
    public int? HttpStatus { get; set; }
}

/// <summary>POST repo/news/articles/{id}/verified.</summary>
public sealed class NewsVerifiedRequest
{
    public int HttpStatus { get; set; }
    public NewsMetadataDto? Metadata { get; set; }
}

/// <summary>The aggregator's NewsMetadata. Used in both directions: written by verification, read back in a VerifiedArticle.</summary>
public sealed class NewsMetadataDto
{
    public string? SchemaType { get; set; }
    public string? Headline { get; set; }
    public DateTimeOffset DatePublished { get; set; }
    public string[]? AuthorNames { get; set; }
    public string? PublisherName { get; set; }
    public string? PublisherUrl { get; set; }
    public string? JsonLd { get; set; }
}

/// <summary>One element of GET repo/news/runs/{id}/verified and GET repo/news/verified. RunId is the run that first found it.</summary>
public sealed class NewsVerifiedArticleResponse
{
    public Guid Id { get; set; }
    public string Topic { get; set; } = "";
    public string ResolvedUrl { get; set; } = "";
    public NewsMetadataDto Metadata { get; set; } = new();
    public Guid RunId { get; set; }
}

/// <summary>One element of POST repo/news/deliveries.</summary>
public sealed class NewsDeliveryRequest
{
    public Guid ArticleId { get; set; }
    public string? Consumer { get; set; }
    public string? Status { get; set; }
    public string? ExternalRunId { get; set; }
    public DateTimeOffset DeliveredAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>POST repo/news/batches. One topic's batch of a collection run, as the aggregator sends it.</summary>
public sealed class NewsBatchQueueRequest
{
    public Guid CollectionRunId { get; set; }
    public string? Topic { get; set; }
    public List<NewsBatchArticleRequest>? Articles { get; set; }
}

/// <summary>One article of a batch. Source is the verified schema.org object, kept as the aggregator sent it.</summary>
public sealed class NewsBatchArticleRequest
{
    public string? Url { get; set; }
    public string? AggregatorArticleId { get; set; }
    public JsonElement Source { get; set; }
}

/// <summary>
/// Answer of POST repo/news/batches. BatchId is the queued batch either way. Accepted is false when the collection run
/// and topic were already queued, and nothing was written.
/// </summary>
public sealed class NewsBatchQueuedResponse
{
    public Guid BatchId { get; set; }
    public bool Accepted { get; set; }
}

/// <summary>POST repo/news/batches/claim.</summary>
public sealed class NewsBatchClaimRequest
{
    public string? ClaimedBy { get; set; }
}

/// <summary>200 of POST repo/news/batches/claim: the batch, now claimed by the caller. Articles is its articles array, as queued.</summary>
public sealed class NewsBatchClaimedResponse
{
    public Guid Id { get; set; }
    public Guid CollectionRunId { get; set; }
    public string Topic { get; set; } = "";
    public JsonElement Articles { get; set; }
}

/// <summary>POST repo/news/batches/{id}/finish.</summary>
public sealed class NewsBatchFinishRequest
{
    public string? ClaimedBy { get; set; }
}

/// <summary>GET repo/news/runs/{id}.</summary>
public sealed class NewsRunResponse
{
    [JsonPropertyName("id")]
    public Guid Id { get; set; }

    [JsonPropertyName("started_at")]
    public DateTimeOffset StartedAt { get; set; }

    [JsonPropertyName("finished_at")]
    public DateTimeOffset? FinishedAt { get; set; }

    [JsonPropertyName("status")]
    public string Status { get; set; } = "";

    [JsonPropertyName("error")]
    public string? Error { get; set; }

    [JsonPropertyName("feeds_read")]
    public int FeedsRead { get; set; }

    [JsonPropertyName("feeds_skipped")]
    public int FeedsSkipped { get; set; }

    [JsonPropertyName("items_seen")]
    public int ItemsSeen { get; set; }

    [JsonPropertyName("items_new")]
    public int ItemsNew { get; set; }

    [JsonPropertyName("verified")]
    public int Verified { get; set; }

    [JsonPropertyName("skipped")]
    public int Skipped { get; set; }

    [JsonPropertyName("handed_off")]
    public int HandedOff { get; set; }

    [JsonPropertyName("handoff_refused")]
    public int HandoffRefused { get; set; }
}

public sealed class NewsV2RawItemDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("source_name")]
    public string? SourceName { get; set; }

    [JsonPropertyName("source_kind")]
    public string? SourceKind { get; set; }

    [JsonPropertyName("title")]
    public string? Title { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("published_at")]
    public DateTimeOffset? PublishedAt { get; set; }

    [JsonPropertyName("summary")]
    public string Summary { get; set; } = "";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";

    [JsonPropertyName("metadata")]
    public JsonElement Metadata { get; set; } = EmptyMetadata;

    private static readonly JsonElement EmptyMetadata = JsonDocument.Parse("{}").RootElement.Clone();
}

public sealed class NewsV2FilterUnseenRequest
{
    [JsonPropertyName("items")]
    public List<NewsV2RawItemDto>? Items { get; set; }
}

public sealed class NewsV2FilterUnseenResponse
{
    [JsonPropertyName("unseen_ids")]
    public List<string> UnseenIds { get; set; } = [];
}

public sealed class NewsV2RecentItemsResponse
{
    [JsonPropertyName("items")]
    public List<NewsV2RawItemDto> Items { get; set; } = [];
}

public sealed class NewsV2ClusterDto
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("topic")]
    public string? Topic { get; set; }

    [JsonPropertyName("items")]
    public JsonElement Items { get; set; }

    [JsonPropertyName("representative_title")]
    public string? RepresentativeTitle { get; set; }

    [JsonPropertyName("source_urls")]
    public List<string>? SourceUrls { get; set; }
}

public sealed class NewsV2SaveClustersRequest
{
    [JsonPropertyName("clusters")]
    public List<NewsV2ClusterDto>? Clusters { get; set; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; set; }
}

public sealed class NewsV2ScoreDto
{
    [JsonPropertyName("cluster_id")]
    public string? ClusterId { get; set; }

    [JsonPropertyName("score")]
    public double Score { get; set; }

    [JsonPropertyName("rationale")]
    public string? Rationale { get; set; }

    [JsonPropertyName("is_duplicate")]
    public bool IsDuplicate { get; set; }

    [JsonPropertyName("is_rehash")]
    public bool IsRehash { get; set; }

    [JsonPropertyName("has_material_update")]
    public bool HasMaterialUpdate { get; set; }

    [JsonPropertyName("business_relevance")]
    public double BusinessRelevance { get; set; }

    [JsonPropertyName("buildability")]
    public double Buildability { get; set; }
}

public sealed class NewsV2SaveScoresRequest
{
    [JsonPropertyName("scores")]
    public List<NewsV2ScoreDto>? Scores { get; set; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; set; }
}

public sealed class NewsV2SaveEditionRequest
{
    [JsonPropertyName("edition_date")]
    public string? EditionDate { get; set; }

    [JsonPropertyName("lead_article")]
    public JsonElement LeadArticle { get; set; }

    [JsonPropertyName("other_news")]
    public JsonElement OtherNews { get; set; }

    [JsonPropertyName("generated_at")]
    public DateTimeOffset? GeneratedAt { get; set; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; set; }
}

public sealed class NewsV2EditionResponse
{
    [JsonPropertyName("edition_date")]
    public string EditionDate { get; set; } = "";

    [JsonPropertyName("lead_article")]
    public JsonElement LeadArticle { get; set; }

    [JsonPropertyName("other_news")]
    public JsonElement OtherNews { get; set; }

    [JsonPropertyName("generated_at")]
    public DateTimeOffset GeneratedAt { get; set; }
}

public sealed class NewsV2RecentEditionsResponse
{
    [JsonPropertyName("editions")]
    public List<NewsV2EditionResponse> Editions { get; set; } = [];
}

public sealed class NewsV2RunFeedRequest
{
    [JsonPropertyName("source_name")]
    public string? SourceName { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }

    [JsonPropertyName("items_count")]
    public int ItemsCount { get; set; }

    [JsonPropertyName("error")]
    public string? Error { get; set; }
}

public sealed class NewsV2SaveItemsRequest
{
    [JsonPropertyName("items")]
    public List<NewsV2RawItemDto>? Items { get; set; }

    [JsonPropertyName("run_id")]
    public string? RunId { get; set; }
}

public sealed class NewsV2ClustersResponse
{
    [JsonPropertyName("clusters")]
    public List<NewsV2ClusterDto> Clusters { get; set; } = [];
}

public sealed class NewsV2ScoresResponse
{
    [JsonPropertyName("scores")]
    public List<NewsV2ScoreDto> Scores { get; set; } = [];
}
