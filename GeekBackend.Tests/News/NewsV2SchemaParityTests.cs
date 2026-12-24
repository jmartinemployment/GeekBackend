using System.Text.RegularExpressions;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.News;

/// <summary>
/// 0202_geek_news_v2_clusters_editions.sql read against NewsDbContext's v2 entities, with no database.
/// </summary>
public class NewsV2SchemaParityTests
{
    private static readonly string[] V2Tables =
        ["news_cluster_scores", "news_clusters", "news_editions", "news_v2_items", "news_v2_run_feeds"];

    private static string Sql => Regex.Replace(
        File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0202_geek_news_v2_clusters_editions.sql"))),
        @"--[^\n]*",
        string.Empty);

    private static NewsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<NewsDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options);

    [Fact]
    public void The_script_creates_exactly_the_three_v2_tables_in_the_news_schema()
    {
        var tables = Regex.Matches(Sql, @"CREATE TABLE IF NOT EXISTS news\.(\w+)")
            .Select(m => m.Groups[1].Value)
            .OrderBy(t => t, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(V2Tables, tables);
    }

    [Fact]
    public void The_script_does_not_create_a_migration_history_table_and_inserts_no_data()
    {
        Assert.DoesNotContain("schema_migrations", Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT", Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(typeof(NewsClusterRow), "news_clusters")]
    [InlineData(typeof(NewsClusterScoreRow), "news_cluster_scores")]
    [InlineData(typeof(NewsEditionRow), "news_editions")]
    [InlineData(typeof(NewsV2ItemRow), "news_v2_items")]
    [InlineData(typeof(NewsV2RunFeedRow), "news_v2_run_feeds")]
    public void Every_v2_table_is_mapped_in_the_news_schema_with_exact_columns(Type entityType, string table)
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(entityType);
        Assert.NotNull(entity);
        Assert.Equal("news", entity!.GetSchema());
        Assert.Equal(table, entity.GetTableName());

        var modelColumns = entity.GetProperties()
            .Select(p => p.GetColumnName())
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(ScriptColumns(table), modelColumns);
    }

    [Theory]
    [InlineData(typeof(NewsClusterRow), "news_clusters")]
    [InlineData(typeof(NewsClusterScoreRow), "news_cluster_scores")]
    [InlineData(typeof(NewsEditionRow), "news_editions")]
    [InlineData(typeof(NewsV2ItemRow), "news_v2_items")]
    [InlineData(typeof(NewsV2RunFeedRow), "news_v2_run_feeds")]
    public void Every_v2_table_has_the_primary_key_the_script_declares(Type entityType, string table)
    {
        using var db = NewContext();
        var key = db.Model.FindEntityType(entityType)!.FindPrimaryKey();
        Assert.NotNull(key);
        var modelKey = key!.Properties.Select(p => p.GetColumnName()).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(ScriptPrimaryKey(table), modelKey);
    }

    [Fact]
    public void The_editions_table_is_unique_on_edition_date_in_both_script_and_model()
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(typeof(NewsEditionRow))!;
        var modelUnique = entity.GetIndexes()
            .Where(i => i.IsUnique)
            .Select(i => i.Properties.Single().GetColumnName())
            .ToArray();
        Assert.Equal(["edition_date"], modelUnique);

        var scriptUnique = Regex.Matches(TableBody("news_editions"), @"^ {4}(\w+)\s+.*\bUNIQUE\b", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToArray();
        Assert.Equal(["edition_date"], scriptUnique);
    }

    [Theory]
    [InlineData("ix_news_clusters_run_id")]
    [InlineData("ix_news_clusters_created_at")]
    [InlineData("ix_news_cluster_scores_cluster_id")]
    [InlineData("ix_news_cluster_scores_run_id")]
    [InlineData("ix_news_editions_generated_at")]
    [InlineData("ix_news_v2_items_url_hash")]
    [InlineData("ix_news_v2_items_created_at")]
    [InlineData("ix_news_v2_run_feeds_run_id")]
    public void The_v2_indexes_are_declared(string name) =>
        Assert.Matches($@"CREATE (?:UNIQUE )?INDEX IF NOT EXISTS {Regex.Escape(name)}\b", Sql);

    [Fact]
    public void The_run_statuses_altered_in_0202_include_skipped_no_qualifying_items()
    {
        var match = Regex.Match(Sql, @"collection_runs_status_check\s+CHECK\s*\(status IN \(([^)]*)\)\)");
        Assert.True(match.Success, "collection_runs_status_check constraint not found in 0202");
        var scriptStatuses = Regex.Matches(match.Groups[1].Value, "'([^']+)'")
            .Select(m => m.Groups[1].Value)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();
        var codeStatuses = new[]
        {
            NewsRunStatuses.Completed,
            NewsRunStatuses.Failed,
            NewsRunStatuses.Running,
            NewsRunStatuses.SkippedNoQualifyingItems,
        }.OrderBy(v => v, StringComparer.Ordinal).ToArray();
        Assert.Equal(codeStatuses, scriptStatuses);
    }

    private static string TableBody(string table)
    {
        var match = Regex.Match(Sql, $@"CREATE TABLE IF NOT EXISTS news\.{table}\s*\((.*?)\n\);", RegexOptions.Singleline);
        Assert.True(match.Success, table);
        return match.Groups[1].Value;
    }

    private static string[] ScriptColumns(string table) =>
        Regex.Matches(TableBody(table), @"^ {4}([a-z_]+)\s+\S", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

    private static string[] ScriptPrimaryKey(string table)
    {
        var body = TableBody(table);
        return Regex.Matches(body, @"^ {4}(\w+)\s+.*\bPRIMARY KEY\b", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
    }
}
