extern alias GeekRepo;

using GeekRepo::GeekRepository.Data;
using GeekRepo::GeekRepository.Data.Entities.Catering;
using GeekRepo::GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// P1.1 against a real Postgres: row-level security (0148) keeps a business to its own rows even when the
/// EF Core query filter is bypassed. Runs only with TEST_DATABASE_URL set, and applies only the geek_catering scripts.
/// </summary>
public sealed class CateringTenancyIntegrationTests
{

    private static Task ApplyCateringScriptsAsync() => CateringTestSchema.ApplyAsync();

    /// <summary>One unit of work as CateringTenantMiddleware runs it: a transaction with the role and business set locally.</summary>
    private static async Task<T> InBusinessAsync<T>(Guid? business, Func<CateringDbContext, Task<T>> work, bool commit = true)
    {
        var tenant = new CateringTenant { BusinessId = business };
        var options = new DbContextOptionsBuilder<CateringDbContext>().UseNpgsql(IntegrationTestConfig.DatabaseUrl!).Options;
        await using var db = new CateringDbContext(options, tenant);
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (business is { } id) await db.UseBusinessAsync(id, CancellationToken.None);
        var result = await work(db);
        if (commit) await transaction.CommitAsync();
        return result;
    }

    private static Task InBusinessAsync(Guid? business, Func<CateringDbContext, Task> work) =>
        InBusinessAsync<int>(business, async db => { await work(db); return 0; });

    private static async Task<Guid> NewBusinessAsync(string label)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, @name, @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("name", label);
        cmd.Parameters.AddWithValue("slug", "t-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    [Fact]
    public async Task Postgres_hides_another_businesss_rows_even_when_the_ef_filter_is_bypassed()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await ApplyCateringScriptsAsync();
        var a = await NewBusinessAsync("A");
        var b = await NewBusinessAsync("B");

        var locationOfB = Guid.NewGuid();
        await InBusinessAsync(a, async db => { db.Locations.Add(new CateringLocationRow { Id = Guid.NewGuid(), Name = "A kitchen" }); await db.SaveChangesAsync(); });
        await InBusinessAsync(b, async db => { db.Locations.Add(new CateringLocationRow { Id = locationOfB, Name = "B kitchen" }); await db.SaveChangesAsync(); });

        // The EF filter is off here. Only Postgres stands between A and B's row.
        var seen = await InBusinessAsync(a, db => db.Locations.IgnoreQueryFilters().AsNoTracking().Select(x => x.Id).ToListAsync());
        Assert.DoesNotContain(locationOfB, seen);
        Assert.Single(seen);

        var raw = await InBusinessAsync(a, db =>
            db.Database.SqlQueryRaw<long>("SELECT count(*) AS \"Value\" FROM geek_catering.locations WHERE id = {0}", locationOfB).SingleAsync());
        Assert.Equal(0, raw);
    }

    [Fact]
    public async Task Postgres_refuses_a_write_for_another_business_and_with_no_business_sees_no_rows()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await ApplyCateringScriptsAsync();
        var a = await NewBusinessAsync("A");
        var b = await NewBusinessAsync("B");

        await InBusinessAsync(a, async db => { db.Locations.Add(new CateringLocationRow { Id = Guid.NewGuid(), Name = "A kitchen" }); await db.SaveChangesAsync(); });

        // A raw insert that names B while the transaction is A's is refused by the policy's WITH CHECK.
        await Assert.ThrowsAnyAsync<Exception>(() => InBusinessAsync(a, db => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO geek_catering.locations (id, name, business_id) VALUES ({0}, 'Smuggled', {1})", Guid.NewGuid(), b)));

        // The app role with no business named matches nothing. (The login itself may be a superuser, which bypasses RLS;
        // no request reaches a tenant table that way, because CateringTenantMiddleware refuses a request without a business.)
        Assert.Equal(0, await AsAppRoleWithoutBusinessAsync(db => db.Locations.IgnoreQueryFilters().CountAsync()));
    }

    private static async Task<T> AsAppRoleWithoutBusinessAsync<T>(Func<CateringDbContext, Task<T>> work)
    {
        var options = new DbContextOptionsBuilder<CateringDbContext>().UseNpgsql(IntegrationTestConfig.DatabaseUrl!).Options;
        await using var db = new CateringDbContext(options, new CateringTenant());
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("SET LOCAL ROLE geek_catering_app");
        return await work(db);
    }

    [Fact]
    public async Task The_role_and_business_end_with_the_transaction_and_never_reach_the_next_use_of_the_connection()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await ApplyCateringScriptsAsync();
        var a = await NewBusinessAsync("A");
        await InBusinessAsync(a, async db => { db.Locations.Add(new CateringLocationRow { Id = Guid.NewGuid(), Name = "A kitchen" }); await db.SaveChangesAsync(); });

        // Every later unit of work on the pool is back to the login's own role, with no business left over.
        for (var i = 0; i < 5; i++)
        {
            var (role, business) = await InBusinessAsync(null, async db => (
                await db.Database.SqlQueryRaw<string>("SELECT current_user::text AS \"Value\"").SingleAsync(),
                await db.Database.SqlQueryRaw<string>("SELECT coalesce(current_setting('app.business_id', true), '') AS \"Value\"").SingleAsync()));
            Assert.NotEqual("geek_catering_app", role);
            Assert.Equal("", business);
        }
    }
}
