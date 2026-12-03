using GeekAPI.Services.Scheduling;
using GeekApplication.Results;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Scheduling;

/// <summary>
/// GeekAPI's scheduler, on a fake clock and with nothing waited for but its own runs: an item runs once at its time, however far ahead,
/// and not before; a late one is finished with its work's words without running; watching again moves it, and forgetting or disposing
/// frees its timer; a claim or a load the store answers with an error stops GeekAPI, with no timer to try again; two schedulers over
/// one store run an item once; a start loads every kind.
/// </summary>
public sealed class SchedulerTests
{
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-03T12:00:00Z");

    /// <summary>A client's store: each item waiting or running, claimed by compare-and-set on its state and its time.</summary>
    private sealed class Store
    {
        private readonly object _gate = new();
        private readonly Dictionary<Guid, (DateTimeOffset At, string State)> _items = [];
        private readonly List<(Guid Id, ScheduledOutcome Outcome)> _finished = [];

        public int Claims { get; private set; }
        public int Runs { get; private set; }
        public string? ClaimError { get; set; }
        public string? LoadError { get; set; }

        public IReadOnlyList<(Guid Id, ScheduledOutcome Outcome)> Finished
        {
            get { lock (_gate) return _finished.ToList(); }
        }

        public void Add(Guid id, DateTimeOffset at)
        {
            lock (_gate) _items[id] = (at, "waiting");
        }

        public IReadOnlyList<(Guid Id, DateTimeOffset At)> Waiting()
        {
            lock (_gate) return _items.Where(i => i.Value.State == "waiting").Select(i => (i.Key, i.Value.At)).ToList();
        }

        public string? Claim(Guid id, DateTimeOffset at)
        {
            lock (_gate)
            {
                Claims++;
                if (ClaimError is { } error) return error;
                if (!_items.TryGetValue(id, out var item) || item.State != "waiting" || item.At != at) return "left";
                _items[id] = (at, "running");
                return null;
            }
        }

        public void Ran()
        {
            lock (_gate) Runs++;
        }

        public void Finish(Guid id, ScheduledOutcome outcome)
        {
            lock (_gate)
            {
                _finished.Add((id, outcome));
                _items[id] = (_items[id].At, "finished");
            }
        }
    }

    /// <summary>A kind of work over the store: runs answer <see cref="Run"/>, and an item more than 15 minutes late is too late.</summary>
    private sealed class Work(string kind, Store store) : IScheduledWork
    {
        public Func<Task<ScheduledOutcome>> Run { get; set; } = () => Task.FromResult(ScheduledOutcome.Succeeded("made"));

        public string Kind => kind;

        public string? TooLate(TimeSpan late) => late > TimeSpan.FromMinutes(15) ? $"Reached {late.TotalMinutes:0} minutes late." : null;

        public Task<Result<IReadOnlyList<ScheduledItem>>> LoadAsync(CancellationToken ct)
        {
            if (store.LoadError is { } error) return Task.FromResult(Result<IReadOnlyList<ScheduledItem>>.Failure(error, "store_unavailable"));
            IReadOnlyList<ScheduledItem> items = store.Waiting().Select(i => new ScheduledItem(kind, i.Id, i.At)).ToList();
            return Task.FromResult(Result<IReadOnlyList<ScheduledItem>>.Success(items));
        }

        public Task<ScheduledClaim> ClaimAsync(ScheduledItem item, CancellationToken ct) =>
            Task.FromResult(store.Claim(item.Id, item.At) switch
            {
                null => ScheduledClaim.Taken(new Claimed(this, store, item.Id)),
                "left" => ScheduledClaim.LeftAlone("It moved."),
                var error => ScheduledClaim.Failed(error),
            });

        private sealed class Claimed(Work work, Store store, Guid id) : IClaimedItem
        {
            public Task<ScheduledOutcome> RunAsync(CancellationToken ct)
            {
                store.Ran();
                return work.Run();
            }

            public Task FinishAsync(ScheduledOutcome outcome, CancellationToken ct)
            {
                store.Finish(id, outcome);
                return Task.CompletedTask;
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// With no start delay: from .NET 10 a hosted service's ExecuteAsync begins on a pool thread, so a test could not know when a delay
    /// was set. The delay itself is the worker's sweep delay (<c>RepurposeWorkerTests</c>).
    /// </summary>
    private static Scheduler Build(FakeTimeProvider clock, Stops stops, params IScheduledWork[] works) =>
        new(works, new SchedulerSettings(TimeSpan.Zero), clock, stops, NullLogger<Scheduler>.Instance);

    private static (Scheduler Scheduler, Store Store, Work Work, FakeTimeProvider Clock) Build()
    {
        var clock = new FakeTimeProvider(Noon);
        var store = new Store();
        var work = new Work("thing", store);
        return (Build(clock, new Stops(), work), store, work, clock);
    }

    [Fact]
    public async Task An_item_runs_once_at_its_time_and_not_before()
    {
        var (scheduler, store, _, clock) = Build();
        var id = Guid.NewGuid();
        store.Add(id, Noon.AddHours(2));

        scheduler.Watch(new ScheduledItem("thing", id, Noon.AddHours(2)));
        clock.Advance(TimeSpan.FromHours(2) - TimeSpan.FromSeconds(1));
        await scheduler.IdleAsync();
        Assert.Equal((0, 1), (store.Claims, scheduler.Armed));

        clock.Advance(TimeSpan.FromSeconds(1));
        await scheduler.IdleAsync();
        Assert.Equal((id, ScheduledOutcome.Succeeded("made")), Assert.Single(store.Finished));
        Assert.Equal((1, 1, 0), (store.Claims, store.Runs, scheduler.Armed));
    }

    [Fact]
    public async Task An_item_months_ahead_is_armed_on_the_real_clock_and_reached_in_steps()
    {
        var store = new Store();
        using (var real = new Scheduler([new Work("thing", store)], new SchedulerSettings(TimeSpan.Zero), TimeProvider.System, new Stops(), NullLogger<Scheduler>.Instance))
        {
            real.Watch(new ScheduledItem("thing", Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(90)));
            Assert.Equal(1, real.Armed);
        }

        var (scheduler, stepped, _, clock) = Build();
        var id = Guid.NewGuid();
        store = stepped;
        store.Add(id, Noon.AddDays(60));
        scheduler.Watch(new ScheduledItem("thing", id, Noon.AddDays(60)));
        for (var week = 0; week < 8; week++) clock.Advance(Scheduler.LongestTimer);
        await scheduler.IdleAsync();
        Assert.Equal((0, 1), (store.Claims, scheduler.Armed));

        clock.Advance(TimeSpan.FromDays(4));
        await scheduler.IdleAsync();
        Assert.Single(store.Finished);
    }

    [Fact]
    public async Task A_late_item_is_claimed_and_finished_with_its_works_words_without_running()
    {
        var (scheduler, store, _, clock) = Build();
        var late = Guid.NewGuid();
        var onTime = Guid.NewGuid();
        store.Add(late, Noon.AddMinutes(-16));
        store.Add(onTime, Noon.AddMinutes(-15));

        scheduler.Watch(new ScheduledItem("thing", late, Noon.AddMinutes(-16)));
        scheduler.Watch(new ScheduledItem("thing", onTime, Noon.AddMinutes(-15)));
        clock.Advance(TimeSpan.Zero);
        await scheduler.IdleAsync();

        Assert.Equal(ScheduledOutcome.Failed("Reached 16 minutes late."), store.Finished.Single(f => f.Id == late).Outcome);
        Assert.Equal(ScheduledOutcome.Succeeded("made"), store.Finished.Single(f => f.Id == onTime).Outcome);
        Assert.Equal(1, store.Runs);
    }

    [Fact]
    public async Task Watching_again_moves_an_item_and_forgetting_it_or_disposing_frees_its_timer()
    {
        var (scheduler, store, _, clock) = Build();
        var moved = Guid.NewGuid();
        var forgotten = Guid.NewGuid();
        store.Add(moved, Noon.AddHours(3));
        store.Add(forgotten, Noon.AddHours(1));

        scheduler.Watch(new ScheduledItem("thing", moved, Noon.AddHours(1)));
        scheduler.Watch(new ScheduledItem("thing", moved, Noon.AddHours(3)));
        scheduler.Watch(new ScheduledItem("thing", forgotten, Noon.AddHours(1)));
        Assert.Equal(2, scheduler.Armed);
        scheduler.Forget("thing", forgotten);
        Assert.Equal(1, scheduler.Armed);

        clock.Advance(TimeSpan.FromHours(2));
        await scheduler.IdleAsync();
        Assert.Equal(0, store.Claims);

        clock.Advance(TimeSpan.FromHours(1));
        await scheduler.IdleAsync();
        Assert.Equal(moved, Assert.Single(store.Finished).Id);

        scheduler.Watch(new ScheduledItem("thing", Guid.NewGuid(), Noon.AddDays(1)));
        scheduler.Dispose();
        Assert.Equal(0, scheduler.Armed);
    }

    [Fact]
    public async Task A_claim_the_store_answers_with_an_error_does_not_run_and_stops_geekapi_with_no_timer_to_try_again()
    {
        var clock = new FakeTimeProvider(Noon);
        var store = new Store { ClaimError = "GeekRepository answered 503." };
        var stops = new Stops();
        var scheduler = Build(clock, stops, new Work("thing", store));
        var id = Guid.NewGuid();
        store.Add(id, Noon);

        scheduler.Watch(new ScheduledItem("thing", id, Noon));
        clock.Advance(TimeSpan.Zero);
        await scheduler.IdleAsync();
        clock.Advance(TimeSpan.FromDays(1));
        await scheduler.IdleAsync();

        Assert.Equal(
            ($"thing {id} could not be claimed at its time, so it did not run; GeekAPI's next start loads it again", "GeekRepository answered 503."),
            Assert.Single(stops.Stopped));
        Assert.Equal((1, 0, 0), (store.Claims, store.Runs, scheduler.Armed));
        Assert.Empty(store.Finished);
    }

    [Fact]
    public async Task A_run_that_throws_is_not_finished_and_the_scheduler_goes_on()
    {
        var (scheduler, store, work, clock) = Build();
        work.Run = () => throw new InvalidOperationException("The network reset the connection.");
        var id = Guid.NewGuid();
        store.Add(id, Noon);

        scheduler.Watch(new ScheduledItem("thing", id, Noon));
        clock.Advance(TimeSpan.Zero);
        await scheduler.IdleAsync();

        Assert.Equal((1, 1), (store.Claims, store.Runs));
        Assert.Empty(store.Finished);
    }

    [Fact]
    public async Task Two_schedulers_over_one_store_run_an_item_once()
    {
        var clock = new FakeTimeProvider(Noon);
        var store = new Store();
        var first = Build(clock, new Stops(), new Work("thing", store));
        var second = Build(clock, new Stops(), new Work("thing", store));
        var id = Guid.NewGuid();
        store.Add(id, Noon.AddMinutes(5));

        first.Watch(new ScheduledItem("thing", id, Noon.AddMinutes(5)));
        second.Watch(new ScheduledItem("thing", id, Noon.AddMinutes(5)));
        clock.Advance(TimeSpan.FromMinutes(5));
        await Task.WhenAll(first.IdleAsync(), second.IdleAsync());

        Assert.Equal((2, 1), (store.Claims, store.Runs));
        Assert.Single(store.Finished);
    }

    [Fact]
    public async Task A_start_arms_every_kinds_items()
    {
        var clock = new FakeTimeProvider(Noon);
        var posts = new Store();
        var reels = new Store();
        posts.Add(Guid.NewGuid(), Noon.AddHours(1));
        posts.Add(Guid.NewGuid(), Noon.AddDays(30));
        reels.Add(Guid.NewGuid(), Noon.AddHours(2));
        var stops = new Stops();
        var scheduler = Build(clock, stops, new Work("post", posts), new Work("reel", reels));

        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.Loaded;

        Assert.Equal(3, scheduler.Armed);
        Assert.Empty(stops.Stopped);
        await scheduler.StopAsync(CancellationToken.None);
        scheduler.Dispose();
    }

    [Fact]
    public async Task A_load_that_fails_stops_geekapi_with_its_error_and_is_not_tried_again()
    {
        var clock = new FakeTimeProvider(Noon);
        var store = new Store { LoadError = "GeekRepository answered 503." };
        store.Add(Guid.NewGuid(), Noon.AddHours(1));
        var stops = new Stops();
        var scheduler = Build(clock, stops, new Work("post", store));

        await scheduler.StartAsync(CancellationToken.None);
        await scheduler.Loaded;
        clock.Advance(TimeSpan.FromDays(1));

        Assert.Equal(("The scheduler's post items could not be loaded at GeekAPI's start", "GeekRepository answered 503."), Assert.Single(stops.Stopped));
        Assert.Equal(0, scheduler.Armed);
        await scheduler.StopAsync(CancellationToken.None);
        scheduler.Dispose();
    }

    [Fact]
    public void Two_kinds_with_one_name_and_an_item_of_no_kind_are_refused()
    {
        var store = new Store();
        Assert.Throws<InvalidOperationException>(() => Build(new FakeTimeProvider(Noon), new Stops(), new Work("post", store), new Work("post", store)));

        var (scheduler, _, _, _) = Build();
        Assert.Throws<InvalidOperationException>(() => scheduler.Watch(new ScheduledItem("nothing", Guid.NewGuid(), Noon)));
    }
}
