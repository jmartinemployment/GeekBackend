using GeekAPI.HttpClients;
using GeekAPI.Services.GeekCrawler;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.GeekCrawler;

/// <summary>
/// plans/remove-polling.md, step 3: a crawl schedule has one timer that fires at its due time, claims its run and arms again at the next.
/// These run on a fake clock with an in-memory store, so each case is exact.
/// </summary>
public sealed class GeekCrawlerScheduleTimersTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);
    private static readonly Guid ScheduleA = Guid.Parse("11111111-1111-4111-8111-111111111111");

    [Fact]
    public async Task A_schedule_starts_at_its_due_time_and_is_armed_for_the_next_one()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        store.Put(Row(ScheduleA, Start.AddHours(1), intervalHours: 1));
        var starter = new FakeStarter();
        var timers = Build(clock, store, starter);

        timers.Watch(ScheduleA, Start.AddHours(1));
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Empty(starter.Started);

        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await starter.Signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(Start.AddHours(2), store.Get(ScheduleA).NextRunUtc);

        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await starter.Signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, starter.Started.Count);
    }

    [Fact]
    public async Task A_schedule_overdue_at_startup_is_started_when_the_timers_are_rebuilt()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        store.Put(Row(ScheduleA, Start.AddHours(-1), intervalHours: 24));
        var starter = new FakeStarter();
        var timers = Build(clock, store, starter);

        await timers.RebuildAsync(CancellationToken.None);

        Assert.True(await starter.Signal.WaitAsync(TimeSpan.FromSeconds(5)));
        // The claim moves the run to now plus the interval: the start time is Start, so the next run is Start + 24h.
        Assert.Equal(Start.AddHours(24), store.Get(ScheduleA).NextRunUtc);
    }

    [Fact]
    public async Task A_disabled_schedule_is_not_started_and_is_no_longer_armed()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        store.Put(Row(ScheduleA, Start.AddHours(1), enabled: false));
        var starter = new FakeStarter();
        var timers = Build(clock, store, starter);

        timers.Watch(ScheduleA, Start.AddHours(1));
        clock.Advance(TimeSpan.FromHours(1));

        await Eventually(() => timers.ArmedCount == 0);
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task A_claim_won_by_another_container_starts_nothing_here()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        store.Put(Row(ScheduleA, Start.AddHours(1), intervalHours: 1));
        // Between this container's read and its claim, another container moves the due time: this claim must fail.
        store.AfterNextGet = () => store.Put(Row(ScheduleA, Start.AddHours(1), intervalHours: 1) with { NextRunUtc = Start.AddHours(1).AddMinutes(30) });
        var starter = new FakeStarter();
        var timers = Build(clock, store, starter);

        timers.Watch(ScheduleA, Start.AddHours(1));
        clock.Advance(TimeSpan.FromHours(1));

        await Eventually(() => timers.ArmedCount == 0);
        Assert.Empty(starter.Started);
    }

    [Fact]
    public async Task A_schedule_moved_later_waits_for_its_new_time()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        store.Put(Row(ScheduleA, Start.AddHours(1), intervalHours: 1));
        var starter = new FakeStarter();
        var timers = Build(clock, store, starter);

        timers.Watch(ScheduleA, Start.AddHours(1));
        store.Put(store.Get(ScheduleA) with { NextRunUtc = Start.AddHours(3) });

        clock.Advance(TimeSpan.FromHours(1));
        await Task.Delay(50);
        Assert.Empty(starter.Started);

        clock.Advance(TimeSpan.FromHours(2));
        Assert.True(await starter.Signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(starter.Started);
    }

    [Fact]
    public async Task A_failed_start_is_not_repeated_before_the_schedules_next_run()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        store.Put(Row(ScheduleA, Start.AddHours(1), intervalHours: 1));
        var starter = new FakeStarter { FailNext = true };
        var timers = Build(clock, store, starter);

        timers.Watch(ScheduleA, Start.AddHours(1));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(await starter.Signal.WaitAsync(TimeSpan.FromSeconds(5)));

        // The claim already moved the run to +2h. The retry a minute later must find that and wait for it.
        clock.Advance(TimeSpan.FromMinutes(5));
        await Task.Delay(50);
        Assert.Single(starter.Started);

        clock.Advance(TimeSpan.FromHours(1).Add(TimeSpan.FromMinutes(-5)));
        Assert.True(await starter.Signal.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, starter.Started.Count);
    }

    [Fact]
    public async Task Forget_stops_a_timer_before_it_fires()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        store.Put(Row(ScheduleA, Start.AddHours(1), intervalHours: 1));
        var starter = new FakeStarter();
        var timers = Build(clock, store, starter);

        timers.Watch(ScheduleA, Start.AddHours(1));
        timers.Forget(ScheduleA);
        clock.Advance(TimeSpan.FromHours(2));

        await Task.Delay(50);
        Assert.Empty(starter.Started);
        Assert.Equal(0, timers.ArmedCount);
    }

    [Fact]
    public async Task The_startup_rebuild_arms_every_enabled_schedule_a_page_at_a_time()
    {
        var clock = new FakeTimeProvider(Start);
        var store = new FakeStore();
        for (var i = 0; i < 450; i++)
            store.Put(Row(Guid.NewGuid(), Start.AddDays(1), intervalHours: 24));
        for (var i = 0; i < 5; i++)
            store.Put(Row(Guid.NewGuid(), Start.AddDays(1), enabled: false));
        var timers = Build(clock, store, new FakeStarter());

        await timers.RebuildAsync(CancellationToken.None);

        Assert.Equal(450, timers.ArmedCount);
    }

    private static GeekCrawlerScheduleTimers Build(TimeProvider clock, FakeStore store, FakeStarter starter) =>
        new(store, starter, clock, NullLogger<GeekCrawlerScheduleTimers>.Instance);

    private static GeekCrawlerScheduleDto Row(Guid id, DateTimeOffset nextRunUtc, int intervalHours = 1, bool enabled = true) =>
        new(
            id,
            "owner-1",
            "news",
            "[\"https://example.com/\"]",
            null,
            intervalHours,
            enabled,
            nextRunUtc,
            null,
            null,
            Start);

    private static async Task Eventually(Func<bool> condition)
    {
        for (var i = 0; i < 500 && !condition(); i++)
            await Task.Delay(10);
        Assert.True(condition());
    }

    private sealed class FakeStore : IGeekCrawlerScheduleStore
    {
        private readonly Dictionary<Guid, GeekCrawlerScheduleDto> _rows = new();

        /// <summary>Runs after each read, so a test can change a row between a read and the claim that follows it.</summary>
        public Action? AfterNextGet { get; set; }

        public void Put(GeekCrawlerScheduleDto row) => _rows[row.Id] = row;

        public GeekCrawlerScheduleDto Get(Guid id) => _rows[id];

        public Task<GeekCrawlerScheduleDto?> GetScheduleAsync(Guid scheduleId, CancellationToken ct)
        {
            var row = _rows.TryGetValue(scheduleId, out var found) ? found : null;
            AfterNextGet?.Invoke();
            AfterNextGet = null;
            return Task.FromResult(row);
        }

        public Task<GeekCrawlerScheduleDto?> ClaimScheduleAsync(Guid scheduleId, ClaimGeekCrawlerScheduleCommand command, CancellationToken ct)
        {
            if (!_rows.TryGetValue(scheduleId, out var row) || !row.Enabled || row.NextRunUtc != command.ExpectedNextRunUtc)
                return Task.FromResult<GeekCrawlerScheduleDto?>(null);

            var claimed = row with { NextRunUtc = command.NewNextRunUtc, LastStartedUtc = command.LastStartedUtc };
            _rows[scheduleId] = claimed;
            return Task.FromResult<GeekCrawlerScheduleDto?>(claimed);
        }

        public Task<IReadOnlyList<GeekCrawlerScheduleDto>> ListEnabledSchedulesAsync(Guid? afterId, int limit, CancellationToken ct)
        {
            IReadOnlyList<GeekCrawlerScheduleDto> page = _rows.Values
                .Where(row => row.Enabled && (afterId is null || row.Id.CompareTo(afterId.Value) > 0))
                .OrderBy(row => row.Id)
                .Take(limit)
                .ToList();
            return Task.FromResult(page);
        }
    }

    private sealed class FakeStarter : IGeekCrawlerScheduleStarter
    {
        /// <summary>Released once per start attempt, so a test can wait for the start it expects.</summary>
        public SemaphoreSlim Signal { get; } = new(0);

        public List<GeekCrawlerScheduleDto> Started { get; } = new();

        public bool FailNext { get; set; }

        public Task<ScheduleStart> StartAsync(GeekCrawlerScheduleDto schedule, CancellationToken ct)
        {
            Started.Add(schedule);
            Signal.Release();
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("the crawl could not be started");
            }

            return Task.FromResult(ScheduleStart.Started);
        }
    }
}
