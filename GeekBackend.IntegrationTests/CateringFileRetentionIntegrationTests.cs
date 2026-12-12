extern alias GeekRepo;

using System.Data;
using GeekApplication.Models.Catering;
using GeekRepo::GeekRepository.Data;
using GeekRepo::GeekRepository.Infrastructure.Catering;
using GeekRepo::GeekRepository.Repositories.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// P1.5 retention against a real Postgres, acting as geek_catering_app inside the business as a request does: no retention schedules
/// nothing; a period schedules one deletion per proof photo or signature and none for a menu photo; changing it moves those deletions;
/// clearing it removes them. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringFileRetentionIntegrationTests
{
    private static readonly string[] Scripts =
    [
        "0103_geek_catering_schema.sql", "0104_geek_catering_jobs.sql", "0106_geek_catering_proposal_links.sql",
        "0107_geek_catering_documents.sql", "0108_geek_catering_production.sql", "0111_geek_catering_location_settings.sql",
        "0112_geek_catering_delivery_fee.sql", "0120_geek_catering_account_go_links.sql", "0148_geek_catering_tenancy.sql",
        "0149_geek_catering_hosts.sql", "0150_geek_catering_scheduled_jobs.sql", "0151_geek_catering_files.sql",
    ];

    private static async Task ApplyAsync()
    {
        var sqlDir = Path.Combine(AppContext.BaseDirectory, "Migrations", "Sql");
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        foreach (var script in Scripts)
        {
            await using var cmd = new NpgsqlCommand(await File.ReadAllTextAsync(Path.Combine(sqlDir, script)), conn);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task<Guid> BusinessAsync()
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'R', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "r-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    /// <summary>One request's unit of work: the business active, the restricted role, committed at the end.</summary>
    private static async Task InBusinessAsync(Guid business, Func<CateringFileRepository, Task> work)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => CateringTenant.For(business));
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<ICateringScheduler, CateringScheduler>();
        services.AddScoped<CateringFileRepository>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CateringDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
        await db.UseBusinessAsync(business, default);
        await work(scope.ServiceProvider.GetRequiredService<CateringFileRepository>());
        await transaction.CommitAsync();
    }

    private static async Task<Dictionary<string, DateTime>> PendingExpiriesAsync(Guid business)
    {
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT dedupe_key, run_at FROM geek_catering.scheduled_jobs WHERE business_id = @b AND kind = 'file.expire' AND status = 'pending'", conn);
        cmd.Parameters.AddWithValue("b", business);
        var found = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) found[reader.GetString(0)] = reader.GetDateTime(1);
        return found;
    }

    [Fact]
    public async Task Retention_schedules_moves_and_clears_one_deletion_per_proof_and_never_touches_menu_photos()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await ApplyAsync();
        var business = await BusinessAsync();
        var early = $"{business:N}/proof/early.jpg";
        var menu = $"{business:N}/menu/tray.jpg";
        var signature = $"{business:N}/signature/s.png";

        await InBusinessAsync(business, async files =>
        {
            Assert.True((await files.RecordAsync(new(early, "proof"))).IsSuccess);
            Assert.True((await files.RecordAsync(new(menu, "menu"))).IsSuccess);
            Assert.Null((await files.GetRetentionAsync()).Value!.Days);
        });
        Assert.Empty(await PendingExpiriesAsync(business));

        await InBusinessAsync(business, async files =>
        {
            Assert.True((await files.SetRetentionAsync(new(30))).IsSuccess);
            Assert.True((await files.RecordAsync(new(signature, "signature"))).IsSuccess);
        });
        var scheduled = await PendingExpiriesAsync(business);
        Assert.Equal([early, signature], scheduled.Keys.Order(StringComparer.Ordinal));
        Assert.InRange(scheduled[early] - DateTime.UtcNow, TimeSpan.FromDays(29.9), TimeSpan.FromDays(30.1));

        await InBusinessAsync(business, files => files.SetRetentionAsync(new(7)));
        var moved = await PendingExpiriesAsync(business);
        Assert.Equal(2, moved.Count);
        Assert.InRange(moved[early] - DateTime.UtcNow, TimeSpan.FromDays(6.9), TimeSpan.FromDays(7.1));

        await InBusinessAsync(business, files => files.SetRetentionAsync(new(null)));
        Assert.Empty(await PendingExpiriesAsync(business));
    }

    [Fact]
    public async Task A_business_cannot_record_a_key_under_another_businesss_prefix()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await ApplyAsync();
        var mine = await BusinessAsync();
        var theirs = await BusinessAsync();
        await InBusinessAsync(mine, async files =>
            Assert.False((await files.RecordAsync(new($"{theirs:N}/proof/x.jpg", "proof"))).IsSuccess));
    }
}
