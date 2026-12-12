extern alias GeekRepo;

using GeekRepo::GeekRepository.Data;
using GeekRepo::GeekRepository.Infrastructure;
using GeekRepo::GeekRepository.Infrastructure.Catering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace GeekBackend.IntegrationTests;

/// <summary>
/// P1.4 against a real Postgres: a step stored before the scheduler restarts still runs on time after it, inside its own business, and
/// an earlier step wakes a sleeping scheduler through pg_notify. Runs only with TEST_DATABASE_URL set.
/// </summary>
public sealed class CateringSchedulerIntegrationTests
{
    private static readonly string[] Scripts =
    [
        "0103_geek_catering_schema.sql", "0104_geek_catering_jobs.sql", "0106_geek_catering_proposal_links.sql",
        "0107_geek_catering_documents.sql", "0108_geek_catering_production.sql", "0111_geek_catering_location_settings.sql",
        "0112_geek_catering_delivery_fee.sql", "0120_geek_catering_account_go_links.sql", "0148_geek_catering_tenancy.sql",
        "0149_geek_catering_hosts.sql", "0150_geek_catering_scheduled_jobs.sql",
    ];

    private sealed class Recorder : ICateringScheduledJobHandler
    {
        public static readonly List<(Guid Job, Guid Business, string? SeenBusiness)> Ran = [];
        private readonly CateringDbContext _db;
        public Recorder(CateringDbContext db) => _db = db;
        public string Kind => "test.record";

        public async Task HandleAsync(CateringScheduledJob job, CancellationToken ct)
        {
            var seen = await _db.Database.SqlQueryRaw<string>("SELECT current_setting('app.business_id', true) AS \"Value\"").SingleAsync(ct);
            lock (Ran) Ran.Add((job.Id, job.BusinessId, seen));
        }
    }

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
        await using var cmd = new NpgsqlCommand("INSERT INTO geek_catering.businesses (id, name, slug) VALUES (@id, 'S', @slug)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("slug", "s-" + id.ToString("N")[..12]);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static async Task<Guid> StoreStepAsync(Guid business, DateTime runAt)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(IntegrationTestConfig.DatabaseUrl!);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO geek_catering.scheduled_jobs (id, business_id, kind, run_at) VALUES (@id, @b, 'test.record', @at)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("b", business);
        cmd.Parameters.AddWithValue("at", runAt);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    private static ServiceProvider Services()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<IDbConnectionFactory>(new NpgsqlConnectionFactory(IntegrationTestConfig.DatabaseUrl!));
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<CateringTenant>();
        services.AddScoped<ICateringTenant>(sp => sp.GetRequiredService<CateringTenant>());
        services.AddDbContext<CateringDbContext>(o => o.UseNpgsql(IntegrationTestConfig.DatabaseUrl!));
        services.AddScoped<ICateringScheduledJobHandler, Recorder>();
        services.AddSingleton<CateringSchedulerWorker>();
        return services.BuildServiceProvider();
    }

    private static async Task<bool> RanWithinAsync(Guid job, TimeSpan limit)
    {
        var until = DateTime.UtcNow + limit;
        while (DateTime.UtcNow < until)
        {
            lock (Recorder.Ran) if (Recorder.Ran.Any(r => r.Job == job)) return true;
            await Task.Delay(100);
        }
        return false;
    }

    [Fact]
    public async Task A_step_stored_before_a_restart_runs_on_time_after_it_inside_its_business()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await ApplyAsync();
        var business = await BusinessAsync();

        using (var first = Services())
        {
            var worker = first.GetRequiredService<CateringSchedulerWorker>();
            await worker.StartAsync(CancellationToken.None);
            await Task.Delay(500);
            await worker.StopAsync(CancellationToken.None);
        }

        var job = await StoreStepAsync(business, DateTime.UtcNow.AddSeconds(3));

        using var second = Services();
        var restarted = second.GetRequiredService<CateringSchedulerWorker>();
        await restarted.StartAsync(CancellationToken.None);
        try
        {
            Assert.True(await RanWithinAsync(job, TimeSpan.FromSeconds(15)));
            lock (Recorder.Ran) Assert.Equal(business.ToString(), Recorder.Ran.Single(r => r.Job == job).SeenBusiness);
        }
        finally
        {
            await restarted.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task An_earlier_step_wakes_a_scheduler_that_is_sleeping_until_a_later_one()
    {
        if (!IntegrationTestConfig.IsDatabaseConfigured) return;
        await ApplyAsync();
        var business = await BusinessAsync();
        await StoreStepAsync(business, DateTime.UtcNow.AddHours(1));

        using var services = Services();
        var worker = services.GetRequiredService<CateringSchedulerWorker>();
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(500);
            var soon = await StoreStepAsync(business, DateTime.UtcNow.AddSeconds(1));
            Assert.True(await RanWithinAsync(soon, TimeSpan.FromSeconds(10)));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }
}
