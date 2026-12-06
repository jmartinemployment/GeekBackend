using GeekAPI.HttpClients;
using GeekAPI.Services.Visitors;
using GeekApplication.Models.Visitors;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Visitors;

/// <summary>
/// plans/remove-polling.md, step 4: the daily report has no minute tick. Each look says when the next one is due: 07:00 New York time
/// before the report is built and after it is built, and ten minutes after a claim another instance holds.
/// </summary>
public sealed class VisitorDailyReportLookTests
{
    private static VisitorDailyReportHostedService Make(InMemoryVisitorStore store, FakeTimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IVisitorRepositoryClient>(store);
        services.AddScoped<VisitorDailyReportComposer>();
        var provider = services.BuildServiceProvider();
        return new VisitorDailyReportHostedService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<VisitorDailyReportHostedService>.Instance);
    }

    [Fact]
    public async Task Before_seven_the_next_look_is_seven_in_new_york()
    {
        // 06:59 EDT on 18 Oct 2026 is 10:59 UTC. Seven in New York is 11:00 UTC.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 18, 10, 59, 0, TimeSpan.Zero));

        var look = await Make(new InMemoryVisitorStore(), clock).LookAsync(CancellationToken.None);

        Assert.False(look.Built);
        Assert.Equal(new DateTimeOffset(2026, 10, 18, 11, 0, 0, TimeSpan.Zero), look.NextLookAtUtc);
    }

    [Fact]
    public async Task Once_built_the_next_look_is_seven_in_new_york_the_next_day()
    {
        // 07:01 EDT on 18 Oct 2026. The report for 17 Oct is built now; the next one is due at 07:00 EDT on 19 Oct.
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 18, 11, 1, 0, TimeSpan.Zero));

        var look = await Make(new InMemoryVisitorStore(), clock).LookAsync(CancellationToken.None);

        Assert.True(look.Built);
        Assert.Equal(new DateTimeOffset(2026, 10, 19, 11, 0, 0, TimeSpan.Zero), look.NextLookAtUtc);
    }

    [Fact]
    public async Task A_claim_another_instance_holds_is_looked_at_again_in_ten_minutes()
    {
        var store = new InMemoryVisitorStore();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 18, 11, 1, 0, TimeSpan.Zero));
        await store.ClaimDailyReportAsync(
            "2026-10-17",
            new VisitorDailyReportClaimCommand { ClaimedAt = VisitorTime.Normalize(clock.GetUtcNow().UtcDateTime) },
            CancellationToken.None);

        var look = await Make(store, clock).LookAsync(CancellationToken.None);

        Assert.False(look.Built);
        Assert.Equal(clock.GetUtcNow().AddMinutes(10), look.NextLookAtUtc);
    }
}
