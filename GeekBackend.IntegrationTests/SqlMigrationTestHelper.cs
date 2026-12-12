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
                await exec.ExecuteNonQueryAsync();
            await using (var mark = new NpgsqlCommand(
                "INSERT INTO schema_migrations (script_name) VALUES (@name)", conn, tx))
            {
                mark.Parameters.AddWithValue("name", name);
                await mark.ExecuteNonQueryAsync();
            }

            await tx.CommitAsync();
        }
    }
}
