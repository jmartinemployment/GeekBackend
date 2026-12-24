using System.Text;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Data;

/// <summary>The values the news schema's CHECK constraints allow. The parity test reads the script against these.</summary>
public static class NewsFeedKinds
{
    public const string Rss = "rss";
    public const string Atom = "atom";
    public const string Search = "search";

    public static readonly IReadOnlyList<string> All = [Rss, Atom, Search];
}

public static class NewsRunStatuses
{
    public const string Running = "running";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string SkippedNoQualifyingItems = "skipped_no_qualifying_items";
}

public static class NewsFeedResultStatuses
{
    public const string Read = "read";
    public const string Skipped = "skipped";
}

public static class NewsArticleStatuses
{
    public const string Discovered = "discovered";
    public const string Verified = "verified";
    public const string Skipped = "skipped";
}

public static class NewsDeliveryStatuses
{
    public const string HandedOff = "handed_off";
    public const string Refused = "refused";
}

public sealed class NewsFeedRow
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Topic { get; set; } = "";
    public string Url { get; set; } = "";
    public string Kind { get; set; } = "";
    public bool AllowArticleType { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class NewsCollectionRunRow
{
    public Guid Id { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string Status { get; set; } = "";
    public string? Error { get; set; }
    public int FeedsRead { get; set; }
    public int FeedsSkipped { get; set; }
    public int ItemsSeen { get; set; }
    public int ItemsNew { get; set; }
    public int Verified { get; set; }
    public int Skipped { get; set; }
    public int HandedOff { get; set; }
    public int HandoffRefused { get; set; }
}

public sealed class NewsCollectionRunFeedRow
{
    public Guid RunId { get; set; }
    public Guid FeedId { get; set; }
    public string Status { get; set; } = "";
    public string? SkipReason { get; set; }
    public string? SkipDetail { get; set; }
    public int? HttpStatus { get; set; }
    public int Items { get; set; }
    public int ItemsWithoutLink { get; set; }
}

public sealed class NewsDiscoveredArticleRow
{
    public Guid Id { get; set; }
    public byte[] UrlHash { get; set; } = [];
    public string Topic { get; set; } = "";
    public string FeedItemUrl { get; set; } = "";
    public string? ResolvedUrl { get; set; }
    public byte[]? ResolvedUrlHash { get; set; }
    public Guid FeedId { get; set; }
    public Guid RunId { get; set; }
    public DateTimeOffset DiscoveredAt { get; set; }
    public string Status { get; set; } = "";
    public string? SkipReason { get; set; }
    public string? SkipDetail { get; set; }
    public int? HttpStatus { get; set; }
    public string? SchemaType { get; set; }
    public string? Headline { get; set; }
    public string? PublisherName { get; set; }
    public string? PublisherUrl { get; set; }
    public DateTimeOffset? DatePublished { get; set; }
    public string[]? AuthorNames { get; set; }
    public string? JsonLd { get; set; }
}

public sealed class NewsArticleDeliveryRow
{
    public Guid ArticleId { get; set; }
    public string Consumer { get; set; } = "";
    public string Status { get; set; } = "";
    public string? ExternalRunId { get; set; }
    public DateTimeOffset DeliveredAt { get; set; }
    public string? Error { get; set; }
}

/// <summary>One queued batch of a collection run's articles for a topic. Payload is the batch as received, as jsonb.</summary>
public sealed class NewsBatchRow
{
    public Guid Id { get; set; }
    public Guid CollectionRunId { get; set; }
    public string Topic { get; set; } = "";
    public string Payload { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset? ClaimedAt { get; set; }
    public string? ClaimedBy { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
}

/// <summary>The batch as the claim statement returns it: the row read raw, its payload as text.</summary>
public sealed class NewsBatchClaimRow
{
    public Guid Id { get; set; }
    public Guid CollectionRunId { get; set; }
    public string Topic { get; set; } = "";
    public string Payload { get; set; } = "";
}

public sealed class NewsClusterRow
{
    public string Id { get; set; } = "";
    public string? RunId { get; set; }
    public string Topic { get; set; } = "";
    public string RepresentativeTitle { get; set; } = "";
    public string[] SourceUrls { get; set; } = [];
    public string Items { get; set; } = "[]";
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class NewsClusterScoreRow
{
    public Guid Id { get; set; }
    public string ClusterId { get; set; } = "";
    public string? RunId { get; set; }
    public double Score { get; set; }
    public string Rationale { get; set; } = "";
    public bool IsDuplicate { get; set; }
    public bool IsRehash { get; set; }
    public bool HasMaterialUpdate { get; set; }
    public double BusinessRelevance { get; set; }
    public double Buildability { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class NewsEditionRow
{
    public Guid Id { get; set; }
    public string EditionDate { get; set; } = "";
    public string? RunId { get; set; }
    public string LeadArticle { get; set; } = "{}";
    public string OtherNews { get; set; } = "[]";
    public DateTimeOffset GeneratedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class NewsV2ItemRow
{
    public string Id { get; set; } = "";
    public string SourceName { get; set; } = "";
    public string SourceKind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Url { get; set; } = "";
    public string UrlHash { get; set; } = "";
    public DateTimeOffset? PublishedAt { get; set; }
    public string Summary { get; set; } = "";
    public string Content { get; set; } = "";
    public string Metadata { get; set; } = "{}";
    public string? RunId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class NewsV2RunFeedRow
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public string SourceName { get; set; } = "";
    public string Status { get; set; } = "";
    public int ItemsCount { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// The news schema, owned by GeekRepository. The aggregator's discovery and delivery state, served through
/// repo/news/* to GeekAPI's api/news proxy. The aggregator never reaches Postgres itself.
/// </summary>
/// <remarks>
/// No EF migrations and no MigrationsHistoryTable: the schema is created by Migrations/Sql/0118_news_schema.sql and
/// 0119_news_batch_queue.sql through SqlMigrationRunner, the same way geek_gtm and geek_visitors are. Every column is the
/// snake_case of its property, applied once below, so each script and the model are read against each other by the
/// NewsSchemaParityTests and NewsBatchSchemaParityTests.
/// </remarks>
public sealed class NewsDbContext(DbContextOptions<NewsDbContext> options) : DbContext(options)
{
    public const string Schema = "news";

    public DbSet<NewsFeedRow> Feeds => Set<NewsFeedRow>();
    public DbSet<NewsCollectionRunRow> CollectionRuns => Set<NewsCollectionRunRow>();
    public DbSet<NewsCollectionRunFeedRow> CollectionRunFeeds => Set<NewsCollectionRunFeedRow>();
    public DbSet<NewsDiscoveredArticleRow> DiscoveredArticles => Set<NewsDiscoveredArticleRow>();
    public DbSet<NewsArticleDeliveryRow> ArticleDeliveries => Set<NewsArticleDeliveryRow>();
    public DbSet<NewsBatchRow> Batches => Set<NewsBatchRow>();
    public DbSet<NewsClusterRow> NewsClusters => Set<NewsClusterRow>();
    public DbSet<NewsClusterScoreRow> NewsClusterScores => Set<NewsClusterScoreRow>();
    public DbSet<NewsEditionRow> NewsEditions => Set<NewsEditionRow>();
    public DbSet<NewsV2ItemRow> NewsV2Items => Set<NewsV2ItemRow>();
    public DbSet<NewsV2RunFeedRow> NewsV2RunFeeds => Set<NewsV2RunFeedRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<NewsFeedRow>(e =>
        {
            e.ToTable("feeds", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Url).IsUnique();
        });

        modelBuilder.Entity<NewsCollectionRunRow>(e =>
        {
            e.ToTable("collection_runs", Schema);
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<NewsCollectionRunFeedRow>(e =>
        {
            e.ToTable("collection_run_feeds", Schema);
            e.HasKey(x => new { x.RunId, x.FeedId });
        });

        modelBuilder.Entity<NewsDiscoveredArticleRow>(e =>
        {
            e.ToTable("discovered_articles", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UrlHash).IsUnique();
            e.HasIndex(x => x.ResolvedUrlHash).IsUnique();
            e.HasIndex(x => x.Topic);
            e.HasIndex(x => x.Status);
            e.HasIndex(x => x.RunId);
            e.HasIndex(x => x.DatePublished);
            e.Property(x => x.JsonLd).HasColumnType("jsonb");
        });

        modelBuilder.Entity<NewsArticleDeliveryRow>(e =>
        {
            e.ToTable("article_deliveries", Schema);
            e.HasKey(x => new { x.ArticleId, x.Consumer });
        });

        modelBuilder.Entity<NewsBatchRow>(e =>
        {
            e.ToTable("batches", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.CollectionRunId, x.Topic }).IsUnique();
            e.Property(x => x.Payload).HasColumnType("jsonb");
        });

        modelBuilder.Entity<NewsClusterRow>(e =>
        {
            e.ToTable("news_clusters", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.RunId);
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Items).HasColumnType("jsonb");
        });

        modelBuilder.Entity<NewsClusterScoreRow>(e =>
        {
            e.ToTable("news_cluster_scores", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ClusterId);
            e.HasIndex(x => x.RunId);
        });

        modelBuilder.Entity<NewsEditionRow>(e =>
        {
            e.ToTable("news_editions", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.EditionDate).IsUnique();
            e.HasIndex(x => x.GeneratedAt);
            e.Property(x => x.LeadArticle).HasColumnType("jsonb");
            e.Property(x => x.OtherNews).HasColumnType("jsonb");
        });

        modelBuilder.Entity<NewsV2ItemRow>(e =>
        {
            e.ToTable("news_v2_items", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.UrlHash).IsUnique();
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Metadata).HasColumnType("jsonb");
        });

        modelBuilder.Entity<NewsV2RunFeedRow>(e =>
        {
            e.ToTable("news_v2_run_feeds", Schema);
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.RunId);
        });

        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(ToSnakeCase(property.Name));
        }
    }

    /// <summary>"FeedItemUrl" to "feed_item_url", "JsonLd" to "json_ld".</summary>
    public static string ToSnakeCase(string name)
    {
        var sb = new StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0 && (char.IsLower(name[i - 1]) || char.IsDigit(name[i - 1])))
                    sb.Append('_');
                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }
}
