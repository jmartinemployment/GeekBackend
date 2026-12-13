extern alias GeekRepo;

using GeekRepo::GeekRepository.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace GeekBackend.IntegrationTests;

internal static class SqlMigrationTestHelper
{
    /// <summary>
    /// The advisory lock every script runner in the tests holds while it applies scripts. Test classes run in parallel, and two
    /// runners creating schema_migrations or the same tables at once collide in pg_class.
    /// </summary>
    public const long LockKey = 0x6765656B5F73716C; // "geek_sql"

    /// <summary>Takes <see cref="LockKey"/> on this session and gives it back on dispose, before the pool keeps the connection.</summary>
    public static async Task<IAsyncDisposable> LockAsync(NpgsqlConnection conn)
    {
        await using (var take = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", conn))
        {
            take.Parameters.AddWithValue("k", LockKey);
            await take.ExecuteNonQueryAsync();
        }
        return new Release(conn);
    }

    private sealed class Release(NpgsqlConnection conn) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var give = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", conn);
            give.Parameters.AddWithValue("k", LockKey);
            await give.ExecuteNonQueryAsync();
        }
    }

    public static async Task ApplyAsync()
    {
        var connectionString = IntegrationTestConfig.DatabaseUrl
            ?? throw new InvalidOperationException("TEST_DATABASE_URL is required.");

        var sqlDir = Path.Combine(AppContext.BaseDirectory, "Migrations", "Sql");
        if (!Directory.Exists(sqlDir))
        {
            sqlDir = Path.GetFullPath(Path.Combine(
                AppContext.BaseDirectory,
                "..", "..", "..", "..",
                "GeekRepository", "Migrations", "Sql"));
        }

        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync();

        // One script runner at a time across test classes running in parallel, released before the connection goes back to the pool.
        await using var scriptLock = await SqlMigrationTestHelper.LockAsync(conn);

        // GeekRepository applies its EF migrations before the SQL scripts (Program.cs), and later scripts build on the tables they make
        // (0021 references public.departments). An empty test database gets them the same way, in the same order.
        await ApplyEfMigrationsAsync(connectionString);

        await using (var cmd = new NpgsqlCommand(
            """
            CREATE TABLE IF NOT EXISTS schema_migrations (
                id SERIAL PRIMARY KEY,
                script_name TEXT NOT NULL UNIQUE,
                applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            )
            """, conn))
        {
            await cmd.ExecuteNonQueryAsync();
        }

        var applied = new HashSet<string>(StringComparer.Ordinal);
        await using (var list = new NpgsqlCommand("SELECT script_name FROM schema_migrations", conn))
        await using (var reader = await list.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                applied.Add(reader.GetString(0));
        }

        foreach (var scriptPath in Directory.GetFiles(sqlDir, "*.sql").OrderBy(static f => f, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(scriptPath);
            if (applied.Contains(name))
                continue;

            var sql = await File.ReadAllTextAsync(scriptPath);
            await using var tx = await conn.BeginTransactionAsync();
            await using (var exec = new NpgsqlCommand(sql, conn, tx))
            {
                try
                {
                    await exec.ExecuteNonQueryAsync();
                }
                catch (PostgresException ex)
                {
                    // Name the script: without it every test that builds the database fails with the same bare SQL error.
                    throw new InvalidOperationException($"Migration {name} failed: {ex.MessageText}", ex);
                }
            }
            await using (var mark = new NpgsqlCommand(
                "INSERT INTO schema_migrations (script_name) VALUES (@name)", conn, tx))
            {
                mark.Parameters.AddWithValue("name", name);
                await mark.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }
    }

    private static bool efApplied;

    /// <summary>
    /// The EF contexts GeekRepository migrates at startup, in its order and with its history tables, once per test run. As at startup,
    /// a context that fails is reported and the rest go on, except Content Creator, which GeekRepository refuses to start without.
    /// </summary>
    private static async Task ApplyEfMigrationsAsync(string connectionString)
    {
        if (efApplied) return;
        static DbContextOptions<T> Options<T>(string conn, string? history = null, string? schema = null) where T : DbContext =>
            new DbContextOptionsBuilder<T>()
                .UseNpgsql(conn, npgsql => { if (history is not null) npgsql.MigrationsHistoryTable(history, schema); })
                .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning))
                .Options;

        async Task Migrate(string name, Func<DbContext> create, bool required = false)
        {
            try
            {
                await using var db = create();
                await db.Database.MigrateAsync();
            }
            catch (Exception ex) when (!required)
            {
                Console.WriteLine($"Test schema: {name} EF migrations did not apply ({ex.GetType().Name}: {ex.Message}); GeekRepository would continue too.");
            }
        }

        await Migrate("Platform", () => new AppDbContext(Options<AppDbContext>(connectionString)));
        await Migrate("ContentWriter", () => new ContentWriterDbContext(Options<ContentWriterDbContext>(connectionString)));
        await Migrate("ContentWriterV3", () => new ContentWriterV3DbContext(Options<ContentWriterV3DbContext>(connectionString, "content_writer_v3_ef_migrations_history", "content_writer_v3")));
        await Migrate("ContentWriterV4", () => new ContentWriterV4DbContext(Options<ContentWriterV4DbContext>(connectionString, "content_writer_v4_ef_migrations_history", "content_writer_v4")));
        await Migrate("ContentWriterV2", () => new ContentWriterV2DbContext(Options<ContentWriterV2DbContext>(connectionString, "content_writer_v2_ef_migrations_history", "content_writer_v2")));
        await Migrate("ContentCreator", () => new ContentCreatorDbContext(Options<ContentCreatorDbContext>(connectionString, "content_creator_ef_migrations_history", "content_creator")), required: true);
        await Migrate("ContentCreatorV2", () => new ContentCreatorV2DbContext(Options<ContentCreatorV2DbContext>(connectionString, "content_creator_v2_ef_migrations_history", "content_creator_v2")));
        efApplied = true;
    }
}
