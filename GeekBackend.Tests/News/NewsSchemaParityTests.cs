using System.Text.RegularExpressions;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GeekBackend.Tests.News;

/// <summary>
/// 0118_news_schema.sql read against NewsDbContext's model, with no database. Each table's columns, keys, unique
/// columns and the values its status and kind CHECK constraints allow must be the ones the code writes.
/// </summary>
public class NewsSchemaParityTests
{
    private static readonly string[] AggregatorTables =
        ["article_deliveries", "collection_run_feeds", "collection_runs", "discovered_articles", "feeds"];

    /// <summary>The batch queue (0119) and v2 tables (0202) live in the same schema.</summary>
    private static readonly string[] ModelTables =
        [.. AggregatorTables, "batches", "news_cluster_scores", "news_clusters", "news_editions", "news_v2_items", "news_v2_run_feeds"];

    private static string Sql => Regex.Replace(
        File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0118_news_schema.sql"))),
        @"--[^\n]*",
        string.Empty);

    private static NewsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<NewsDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options);

    [Fact]
    public void The_script_creates_the_news_schema_and_exactly_the_five_aggregator_tables()
    {
        Assert.Contains("CREATE SCHEMA IF NOT EXISTS news;", Sql, StringComparison.Ordinal);
        var tables = Regex.Matches(Sql, @"CREATE TABLE IF NOT EXISTS news\.(\w+)").Select(m => m.Groups[1].Value).OrderBy(t => t, StringComparer.Ordinal);
        Assert.Equal(AggregatorTables, tables);
    }

    [Fact]
    public void The_script_does_not_create_a_migration_history_table_and_inserts_no_data()
    {
        // SqlMigrationRunner records each file in its own table. A news.schema_migrations would be a second record.
        Assert.DoesNotContain("schema_migrations", Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT", Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_model_maps_exactly_the_five_aggregator_tables_and_the_batch_queue()
    {
        using var db = NewContext();
        var entities = db.Model.GetEntityTypes().ToList();
        Assert.Equal(ModelTables.Length, entities.Count);
        Assert.All(entities, e => Assert.Equal("news", e.GetSchema()));
        Assert.Equal(
            ModelTables.OrderBy(t => t, StringComparer.Ordinal),
            entities.Select(e => e.GetTableName()!).OrderBy(t => t, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(typeof(NewsFeedRow), "feeds")]
    [InlineData(typeof(NewsCollectionRunRow), "collection_runs")]
    [InlineData(typeof(NewsCollectionRunFeedRow), "collection_run_feeds")]
    [InlineData(typeof(NewsDiscoveredArticleRow), "discovered_articles")]
    [InlineData(typeof(NewsArticleDeliveryRow), "article_deliveries")]
    public void Every_table_has_exactly_the_columns_the_script_creates(Type entityType, string table)
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(entityType);
        Assert.NotNull(entity);
        Assert.Equal(table, entity!.GetTableName());

        var modelColumns = entity.GetProperties()
            .Select(p => p.GetColumnName())
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(ScriptColumns(table), modelColumns);
    }

    [Theory]
    [InlineData(typeof(NewsFeedRow), "feeds")]
    [InlineData(typeof(NewsCollectionRunRow), "collection_runs")]
    [InlineData(typeof(NewsCollectionRunFeedRow), "collection_run_feeds")]
    [InlineData(typeof(NewsDiscoveredArticleRow), "discovered_articles")]
    [InlineData(typeof(NewsArticleDeliveryRow), "article_deliveries")]
    public void Every_table_has_the_primary_key_the_script_declares(Type entityType, string table)
    {
        using var db = NewContext();
        var key = db.Model.FindEntityType(entityType)!.FindPrimaryKey();
        Assert.NotNull(key);
        var modelKey = key!.Properties.Select(p => p.GetColumnName()).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(ScriptPrimaryKey(table), modelKey);
    }

    [Theory]
    [InlineData(typeof(NewsFeedRow), "feeds", new[] { "url" })]
    [InlineData(typeof(NewsDiscoveredArticleRow), "discovered_articles", new[] { "resolved_url_hash", "url_hash" })]
    public void The_unique_columns_match_the_script(Type entityType, string table, string[] expected)
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(entityType)!;
        var modelUnique = entity.GetIndexes()
            .Where(i => i.IsUnique)
            .Select(i => i.Properties.Single().GetColumnName())
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, modelUnique);

        var scriptUnique = Regex.Matches(TableBody(table), @"^ {4}(\w+)\s+.*\bUNIQUE\b", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(expected, scriptUnique);
    }

    [Fact]
    public void The_feed_kinds_the_script_allows_are_the_kinds_the_code_knows()
    {
        Assert.Equal(NewsFeedKinds.All.OrderBy(v => v, StringComparer.Ordinal), CheckedValues("feeds", "kind"));
    }

    [Fact]
    public void The_run_statuses_the_script_allows_are_the_statuses_the_code_writes()
    {
        Assert.Equal(
            new[] { NewsRunStatuses.Completed, NewsRunStatuses.Failed, NewsRunStatuses.Running }.OrderBy(v => v, StringComparer.Ordinal),
            CheckedValues("collection_runs", "status"));
    }

    [Fact]
    public void The_feed_result_statuses_the_script_allows_are_the_statuses_the_code_writes()
    {
        Assert.Equal(
            new[] { NewsFeedResultStatuses.Read, NewsFeedResultStatuses.Skipped }.OrderBy(v => v, StringComparer.Ordinal),
            CheckedValues("collection_run_feeds", "status"));
    }

    [Fact]
    public void The_article_statuses_the_script_allows_are_the_statuses_the_code_writes()
    {
        Assert.Equal(
            new[] { NewsArticleStatuses.Discovered, NewsArticleStatuses.Skipped, NewsArticleStatuses.Verified }.OrderBy(v => v, StringComparer.Ordinal),
            CheckedValues("discovered_articles", "status"));
    }

    [Fact]
    public void The_delivery_statuses_the_script_allows_are_the_statuses_the_code_writes()
    {
        Assert.Equal(
            new[] { NewsDeliveryStatuses.HandedOff, NewsDeliveryStatuses.Refused }.OrderBy(v => v, StringComparer.Ordinal),
            CheckedValues("article_deliveries", "status"));
    }

    [Theory]
    [InlineData("feeds_search_never_allows_article_type")]
    [InlineData("collection_runs_error_only_when_failed")]
    [InlineData("collection_runs_finished_unless_running")]
    [InlineData("collection_run_feeds_reason_when_skipped")]
    [InlineData("discovered_articles_reason_when_skipped")]
    [InlineData("discovered_articles_verified_is_complete")]
    [InlineData("article_deliveries_error_when_refused")]
    public void The_named_constraints_the_aggregator_depends_on_are_declared(string name) =>
        Assert.Contains(name, Sql, StringComparison.Ordinal);

    [Theory]
    [InlineData("ix_discovered_articles_topic")]
    [InlineData("ix_discovered_articles_status")]
    [InlineData("ix_discovered_articles_run_id")]
    [InlineData("ix_discovered_articles_date_published")]
    public void The_discovered_articles_indexes_are_declared(string name) =>
        Assert.Contains($"CREATE INDEX IF NOT EXISTS {name}", Sql, StringComparison.Ordinal);

    private static string TableBody(string table)
    {
        var match = Regex.Match(Sql, $@"CREATE TABLE IF NOT EXISTS news\.{table}\s*\((.*?)\n\);", RegexOptions.Singleline);
        Assert.True(match.Success, table);
        return match.Groups[1].Value;
    }

    /// <summary>Column definitions only: four-space indent, a lower-case name, then a type. Constraint lines are not columns.</summary>
    private static string[] ScriptColumns(string table) =>
        Regex.Matches(TableBody(table), @"^ {4}([a-z_]+)\s+\S", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

    private static string[] ScriptPrimaryKey(string table)
    {
        var body = TableBody(table);
        var composite = Regex.Match(body, @"PRIMARY KEY \(([^)]*)\)");
        if (composite.Success)
            return composite.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries).OrderBy(n => n, StringComparer.Ordinal).ToArray();

        return Regex.Matches(body, @"^ {4}(\w+)\s+.*\bPRIMARY KEY\b", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] CheckedValues(string table, string column)
    {
        var match = Regex.Match(TableBody(table), $@"\b{column} IN \(([^)]*)\)");
        Assert.True(match.Success, $"{table}.{column} has no IN list");
        return Regex.Matches(match.Groups[1].Value, "'([^']+)'")
            .Select(m => m.Groups[1].Value)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();
    }
}
