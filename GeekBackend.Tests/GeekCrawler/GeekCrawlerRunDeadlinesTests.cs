using System.Collections.Concurrent;
using GeekAPI.HttpClients;
using GeekAPI.Services;
using GeekAPI.Services.GeekCrawler;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.GeekCrawler;

/// <summary>
/// plans/remove-polling.md, step 5: a running run has one check, due when it would go stale. A progress event moves the check, a check
/// that finds progress arms again, and a run gone quiet is set back to pending and woken. A fake clock and an in-memory store make each
/// case exact.
/// </summary>
public sealed class GeekCrawlerRunDeadlinesTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid RunA = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid RunB = Guid.Parse("33333333-3333-4333-8333-333333333333");

    [Fact]
    public async Task A_run_with_no_pages_is_requeued_after_the_orphan_grace()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeRunStore();
        store.Put(Run(RunA, "running", started: Start), new GeekCrawlerPageActivityDto(0, null));
        var wake = new GeekCrawlerWake(new GeekCrawlerOptions());
        var deadlines = Build(clock, store, wake, new GeekCrawlerOptions());

        deadlines.Arm(RunA, GeekCrawlerRecovery.PendingWakeGrace);
        clock.Advance(GeekCrawlerRecovery.PendingWakeGrace);

        await Eventually(() => store.Requeued.Count == 1);
        Assert.True(wake.Reader.TryRead(out var woken));
        Assert.Equal(RunA, woken);
    }

    [Fact]
    public async Task A_check_that_finds_a_page_arms_again_for_five_minutes_after_that_page()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeRunStore();
        store.Put(Run(RunA, "running", started: Start), new GeekCrawlerPageActivityDto(3, Start));
        var deadlines = Build(clock, store, new GeekCrawlerWake(new GeekCrawlerOptions()), new GeekCrawlerOptions());

        deadlines.Arm(RunA, GeekCrawlerRecovery.StalledRunningGrace);
        clock.Advance(TimeSpan.FromMinutes(4));
        store.SetLastCrawled(RunA, Start.AddMinutes(4));

        // The check at +5 min finds the page from +4 min: not stale, so it is due again at +9 min.
        clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(50);
        Assert.Empty(store.Requeued);

        clock.Advance(TimeSpan.FromMinutes(4));
        await Eventually(() => store.Requeued.Count == 1);
    }

    [Fact]
    public async Task An_event_arms_the_check_again_so_a_run_still_making_progress_is_not_requeued()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeRunStore();
        store.Put(Run(RunA, "running", started: Start), new GeekCrawlerPageActivityDto(3, Start));
        var deadlines = Build(clock, store, new GeekCrawlerWake(new GeekCrawlerOptions()), new GeekCrawlerOptions());

        deadlines.Arm(RunA, GeekCrawlerRecovery.StalledRunningGrace);
        clock.Advance(TimeSpan.FromMinutes(4));
        store.SetLastCrawled(RunA, Start.AddMinutes(4));
        deadlines.Arm(RunA, GeekCrawlerRecovery.StalledRunningGrace);

        clock.Advance(TimeSpan.FromMinutes(1));
        await Task.Delay(50);
        Assert.Empty(store.Requeued);
        Assert.Equal(1, deadlines.ArmedCount);
    }

    [Fact]
    public async Task A_run_that_is_no_longer_running_is_left_alone_and_not_armed()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeRunStore();
        store.Put(Run(RunA, "complete", started: Start), new GeekCrawlerPageActivityDto(0, null));
        var deadlines = Build(clock, store, new GeekCrawlerWake(new GeekCrawlerOptions()), new GeekCrawlerOptions());

        deadlines.Arm(RunA, GeekCrawlerRecovery.PendingWakeGrace);
        clock.Advance(GeekCrawlerRecovery.PendingWakeGrace);

        await Eventually(() => deadlines.ArmedCount == 0);
        Assert.Empty(store.Requeued);
    }

    [Fact]
    public async Task The_startup_pass_arms_every_running_run_and_no_other()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeRunStore();
        store.Put(Run(RunA, "running", started: Start), new GeekCrawlerPageActivityDto(0, null));
        store.Put(Run(RunB, "running", started: Start), new GeekCrawlerPageActivityDto(2, Start));
        store.Put(Run(Guid.NewGuid(), "complete", started: Start), new GeekCrawlerPageActivityDto(0, null));
        var deadlines = Build(clock, store, new GeekCrawlerWake(new GeekCrawlerOptions()), new GeekCrawlerOptions());

        await deadlines.RebuildAsync(CancellationToken.None);

        Assert.Equal(2, deadlines.ArmedCount);
    }

    [Fact]
    public void A_seeds_only_process_arms_nothing()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeRunStore();
        var options = new GeekCrawlerOptions { SeedsOnly = true };
        var deadlines = Build(clock, store, new GeekCrawlerWake(options), options);

        deadlines.Arm(RunA, GeekCrawlerRecovery.PendingWakeGrace);

        Assert.Equal(0, deadlines.ArmedCount);
    }

    private static GeekCrawlerRunDeadlines Build(
        TimeProvider clock,
        FakeRunStore store,
        GeekCrawlerWake wake,
        GeekCrawlerOptions options) =>
        new(store, wake, options, clock, NullLogger<GeekCrawlerRunDeadlines>.Instance);

    private static GeekCrawlerRunDto Run(Guid id, string status, DateTimeOffset started) =>
        new(
            Id: id,
            OwnerUserId: "owner-1",
            CrawlType: "news",
            Status: status,
            SeedUrlsJson: "[]",
            SeedKey: null,
            HostProgressJson: null,
            ErrorSummary: null,
            CreatedAtUtc: started,
            StartedAtUtc: started,
            CompletedAtUtc: null);

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeRunStore : IGeekCrawlerRunStore
    {
        private readonly Dictionary<Guid, GeekCrawlerRunDto> _runs = new();
        private readonly Dictionary<Guid, GeekCrawlerPageActivityDto> _activity = new();

        public ConcurrentQueue<Guid> Requeued { get; } = new();

        public void Put(GeekCrawlerRunDto run, GeekCrawlerPageActivityDto activity)
        {
            _runs[run.Id] = run;
            _activity[run.Id] = activity;
        }

        public void SetLastCrawled(Guid runId, DateTimeOffset at) =>
            _activity[runId] = _activity[runId] with { LastCrawledAtUtc = at };

        public Task<GeekCrawlerRunDto?> GetRunAsync(Guid runId, CancellationToken ct) =>
            Task.FromResult(_runs.TryGetValue(runId, out var run) ? run : null);

        public Task<IReadOnlyList<GeekCrawlerRunDto>> GetRunsByStatusAsync(string status, int limit, CancellationToken ct)
        {
            IReadOnlyList<GeekCrawlerRunDto> page = _runs.Values.Where(run => run.Status == status).Take(limit).ToList();
            return Task.FromResult(page);
        }

        public Task<GeekCrawlerPageActivityDto?> GetPageActivityAsync(Guid runId, CancellationToken ct) =>
            Task.FromResult(_activity.TryGetValue(runId, out var activity) ? activity : null);

        public Task RequeueAsync(Guid runId, CancellationToken ct)
        {
            Requeued.Enqueue(runId);
            _runs[runId] = _runs[runId] with { Status = "pending" };
            return Task.CompletedTask;
        }
    }
}
