using System.Text.RegularExpressions;
using GeekRepository.Controllers.News;
using GeekRepository.Data;
using Microsoft.EntityFrameworkCore;

namespace GeekBackend.Tests.News;

/// <summary>
/// 0119_news_batch_queue.sql read against NewsDbContext's batches entity, with no database. The table's columns, key, unique
/// pair and named constraints must be the ones the code writes, and the claim's index must be declared.
/// </summary>
public class NewsBatchSchemaParityTests
{
    private static readonly string[] BatchesTable = ["batches"];
    private static readonly string[] KeyColumn = ["id"];

    /// <summary>The unique pair, as the one "a,b" entry the tests compare.</summary>
    private static readonly string[] UniquePair = ["collection_run_id,topic"];

    private static string Sql => Regex.Replace(
        File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0119_news_batch_queue.sql"))),
        @"--[^\n]*",
        string.Empty);

    private static NewsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<NewsDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options);

    [Fact]
    public void The_script_creates_exactly_the_batches_table_in_the_news_schema()
    {
        var tables = Regex.Matches(Sql, @"CREATE TABLE IF NOT EXISTS news\.(\w+)").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(BatchesTable, tables);
    }

    [Fact]
    public void The_script_does_not_create_a_migration_history_table_and_inserts_no_data()
    {
        // SqlMigrationRunner records each file in its own table. A news.schema_migrations would be a second record.
        Assert.DoesNotContain("schema_migrations", Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT", Sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_model_maps_the_batches_table_in_the_news_schema()
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(typeof(NewsBatchRow));
        Assert.NotNull(entity);
        Assert.Equal("news", entity!.GetSchema());
        Assert.Equal("batches", entity.GetTableName());
    }

    [Fact]
    public void The_batches_table_has_exactly_the_columns_the_script_creates()
    {
        using var db = NewContext();
        var modelColumns = db.Model.FindEntityType(typeof(NewsBatchRow))!.GetProperties()
            .Select(p => p.GetColumnName())
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        Assert.Equal(ScriptColumns(), modelColumns);
    }

    [Fact]
    public void The_primary_key_is_id()
    {
        using var db = NewContext();
        var key = db.Model.FindEntityType(typeof(NewsBatchRow))!.FindPrimaryKey();
        Assert.NotNull(key);
        Assert.Equal(KeyColumn, key!.Properties.Select(p => p.GetColumnName()));
        Assert.Matches(@"(?m)^ {4}id\s+uuid\s+PRIMARY KEY", TableBody());
    }

    [Fact]
    public void The_queue_is_unique_per_collection_run_and_topic_in_the_script_and_the_model()
    {
        using var db = NewContext();
        var modelUnique = db.Model.FindEntityType(typeof(NewsBatchRow))!.GetIndexes()
            .Where(i => i.IsUnique)
            .Select(i => string.Join(",", i.Properties.Select(p => p.GetColumnName())))
            .ToArray();
        Assert.Equal(UniquePair, modelUnique);

        var scriptUnique = Regex.Matches(TableBody(), @"UNIQUE \(([^)]*)\)")
            .Select(m => string.Join(",", m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries)))
            .ToArray();
        Assert.Equal(UniquePair, scriptUnique);
    }

    [Theory]
    [InlineData("batches_unique_per_run_and_topic")]
    [InlineData("batches_claimed_together")]
    [InlineData("batches_finished_only_once_claimed")]
    public void The_named_constraints_the_queue_depends_on_are_declared(string name) =>
        Assert.Contains(name, Sql, StringComparison.Ordinal);

    [Fact]
    public void The_claim_index_is_declared_over_unclaimed_unfinished_batches()
    {
        Assert.Matches(
            @"CREATE INDEX IF NOT EXISTS ix_batches_unclaimed\s+ON news\.batches \(received_at, id\)\s+WHERE claimed_at IS NULL AND finished_at IS NULL;",
            Sql);
    }

    [Fact]
    public void The_claim_takes_the_oldest_unclaimed_unfinished_batch_and_locks_it_so_two_claims_never_share_one()
    {
        var claim = NewsController.ClaimBatchSql;
        Assert.Contains("UPDATE news.batches", claim, StringComparison.Ordinal);
        Assert.Contains("claimed_at IS NULL", claim, StringComparison.Ordinal);
        Assert.Contains("finished_at IS NULL", claim, StringComparison.Ordinal);
        Assert.Contains("ORDER BY received_at, id", claim, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE SKIP LOCKED", claim, StringComparison.Ordinal);
        Assert.Contains("LIMIT 1", claim, StringComparison.Ordinal);
        Assert.Contains("RETURNING", claim, StringComparison.Ordinal);
    }

    private static string TableBody()
    {
        var match = Regex.Match(Sql, @"CREATE TABLE IF NOT EXISTS news\.batches\s*\((.*?)\n\);", RegexOptions.Singleline);
        Assert.True(match.Success, "batches");
        return match.Groups[1].Value;
    }

    /// <summary>Column definitions only: four-space indent, a lower-case name, then a type. Constraint lines are not columns.</summary>
    private static string[] ScriptColumns() =>
        Regex.Matches(TableBody(), @"^ {4}([a-z_]+)\s+\S", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
}
