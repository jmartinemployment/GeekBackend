using GeekAPI.Services.Social.Scheduling;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Social;

/// <summary>
/// The timers that fire held posts, driven by a fake clock: a post fires once at its time and not before, a cancelled or
/// replaced timer never fires, a wait longer than the timer limit is chained, a restart arms the queued posts once, a store
/// that is not answering yet is retried and then reported loudly without blocking startup, and a claim a dead container left
/// is failed rather than re-sent. Nothing here sleeps until a post's time: the clock is advanced.
/// </summary>
public class HeldPostSchedulerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class RecordingRunner : IHeldPostRunner
    {
        private readonly List<(Guid Id, DateTime PublishAt)> _runs = new();

        public int Count { get { lock (_runs) return _runs.Count; } }

        public List<(Guid Id, DateTime PublishAt)> Runs { get { lock (_runs) return _runs.ToList(); } }

        public Task RunAsync(Guid heldPostId, DateTime publishAtUtc, CancellationToken ct)
        {
            lock (_runs) _runs.Add((heldPostId, publishAtUtc));
            return Task.CompletedTask;
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required HeldPostScheduler Scheduler { get; init; }
        public required FakeSocialStore Store { get; init; }
        public required RecordingRunner Runner { get; init; }
        public required FakeTimeProvider Clock { get; init; }
        public required RecordingLog<HeldPostScheduler> Log { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Scheduler.StopAsync(CancellationToken.None);
            Scheduler.Dispose();
        }
    }

    private static HeldPost Queued(Guid id, DateTime publishAt) =>
        new() { Id = id, TenantId = TestTenant.Id, ActorUserId = "user-1", Text = "A post.", PublishAt = publishAt, Status = SocialHeldPostStatuses.Queued };

    private static Rig Build(Action<FakeSocialStore>? script = null)
    {
        var store = new FakeSocialStore
        {
            OnFailStaleHeldPosts = _ => Result<SocialStaleHeldPosts>.Success(new SocialStaleHeldPosts()),
            OnListQueuedHeldPosts = () => Result<IReadOnlyList<HeldPost>>.Success(Array.Empty<HeldPost>()),
        };
        script?.Invoke(store);
        var runner = new RecordingRunner();
        var services = new ServiceCollection()
            .AddSingleton<GeekApplication.Interfaces.Social.ISocialStore>(store)
            .AddSingleton<IHeldPostRunner>(runner)
            .BuildServiceProvider();
        var clock = new FakeTimeProvider(T0);
        var log = new RecordingLog<HeldPostScheduler>();
        return new Rig
        {
            Scheduler = new HeldPostScheduler(services.GetRequiredService<IServiceScopeFactory>(), clock, log),
            Store = store,
            Runner = runner,
            Clock = clock,
            Log = log,
        };
    }

    /// <summary>Waits for a condition a background timer will make true. Bounded, so a timer that never fires fails the test.</summary>
    private static async Task Eventually(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"Timed out waiting for: {because}");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task A_post_fires_once_at_its_time_and_not_a_moment_before()
    {
        await using var rig = Build();
        var id = Guid.NewGuid();
        var at = T0.UtcDateTime.AddHours(1);

        await rig.Scheduler.RegisterAsync(id, at, CancellationToken.None);
        rig.Clock.Advance(TimeSpan.FromMinutes(59));
        await Task.Delay(50);
        Assert.Equal(0, rig.Runner.Count);
        Assert.Equal(1, rig.Scheduler.Waiting);

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await Eventually(() => rig.Runner.Count == 1, "the post to fire at its time");
        Assert.Equal((id, at), Assert.Single(rig.Runner.Runs));
        await Eventually(() => rig.Scheduler.Waiting == 0, "the fired timer to be dropped");

        rig.Clock.Advance(TimeSpan.FromHours(5));
        await Task.Delay(50);
        Assert.Equal(1, rig.Runner.Count);
    }

    [Fact]
    public async Task A_timer_stopped_before_its_time_never_fires()
    {
        await using var rig = Build();
        var id = Guid.NewGuid();
        await rig.Scheduler.RegisterAsync(id, T0.UtcDateTime.AddHours(1), CancellationToken.None);

        Assert.True(rig.Scheduler.Disarm(id));
        Assert.False(rig.Scheduler.Disarm(id));   // nothing left to stop
        rig.Clock.Advance(TimeSpan.FromHours(2));
        await Task.Delay(100);

        Assert.Equal(0, rig.Runner.Count);
        Assert.Equal(0, rig.Scheduler.Waiting);
    }

    [Fact]
    public async Task A_post_registered_twice_has_one_timer_and_fires_once()
    {
        await using var rig = Build();
        var id = Guid.NewGuid();
        var at = T0.UtcDateTime.AddMinutes(30);

        await rig.Scheduler.RegisterAsync(id, at, CancellationToken.None);
        await rig.Scheduler.RegisterAsync(id, at, CancellationToken.None);
        Assert.Equal(1, rig.Scheduler.Waiting);

        rig.Clock.Advance(TimeSpan.FromMinutes(31));
        await Eventually(() => rig.Runner.Count >= 1, "the post to fire");
        await Task.Delay(100);
        Assert.Equal(1, rig.Runner.Count);
    }

    [Fact]
    public async Task A_wait_longer_than_the_timer_limit_is_chained_and_still_fires_on_time()
    {
        await using var rig = Build();
        var id = Guid.NewGuid();
        var at = T0.UtcDateTime.AddDays(60);
        await rig.Scheduler.RegisterAsync(id, at, CancellationToken.None);

        rig.Clock.Advance(HeldPostScheduler.MaxChunk);
        await Task.Delay(100);
        Assert.Equal(0, rig.Runner.Count);
        Assert.Equal(1, rig.Scheduler.Waiting);

        rig.Clock.Advance(HeldPostScheduler.MaxChunk);
        await Task.Delay(100);
        Assert.Equal(0, rig.Runner.Count);

        rig.Clock.Advance(TimeSpan.FromDays(60) - 2 * HeldPostScheduler.MaxChunk);
        await Eventually(() => rig.Runner.Count == 1, "the 60-day post to fire after its chained waits");
        Assert.Equal(id, rig.Runner.Runs.Single().Id);
    }

    [Fact]
    public async Task A_restart_arms_every_queued_post_once_and_a_post_already_due_fires_at_once()
    {
        var later = Guid.NewGuid();
        var passed = Guid.NewGuid();
        FailStaleHeldPostsCommand? asked = null;
        await using var rig = Build(store =>
        {
            store.OnFailStaleHeldPosts = command =>
            {
                asked = command;
                return Result<SocialStaleHeldPosts>.Success(new SocialStaleHeldPosts());
            };
            store.OnListQueuedHeldPosts = () => Result<IReadOnlyList<HeldPost>>.Success(new[]
            {
                Queued(later, T0.UtcDateTime.AddHours(2)),
                Queued(passed, T0.UtcDateTime.AddMinutes(-1)),
            });
        });

        await rig.Scheduler.StartAsync(CancellationToken.None);
        await Eventually(() => rig.Scheduler.Hydrated, "the queued posts to be loaded");

        await Eventually(() => rig.Runner.Count == 1, "the post whose chosen time has passed to fire at once");
        Assert.Equal(passed, rig.Runner.Runs.Single().Id);
        Assert.Equal(1, rig.Scheduler.Waiting);   // the later one is still waiting

        // Only a claim old enough to be dead is failed: a younger one belongs to a live container.
        Assert.NotNull(asked);
        Assert.Equal(T0.UtcDateTime - HeldPostScheduler.StaleClaim, asked!.ClaimedBefore);

        rig.Clock.Advance(TimeSpan.FromHours(2));
        await Eventually(() => rig.Runner.Count == 2, "the later post to fire at its time");
    }

    [Fact]
    public async Task A_store_that_is_not_answering_yet_is_retried_and_never_blocks_startup()
    {
        var calls = 0;
        var queued = Guid.NewGuid();
        await using var rig = Build(store => store.OnListQueuedHeldPosts = () =>
        {
            var call = Interlocked.Increment(ref calls);
            return call < 3
                ? Result<IReadOnlyList<HeldPost>>.Failure("down", SocialFailureCodes.StoreUnavailable)
                : Result<IReadOnlyList<HeldPost>>.Success(new[] { Queued(queued, T0.UtcDateTime.AddHours(1)) });
        });

        await rig.Scheduler.StartAsync(CancellationToken.None);   // returns although the store is not answering
        Assert.False(rig.Scheduler.Hydrated);

        await Eventually(() => Volatile.Read(ref calls) == 1, "the first load attempt");
        rig.Clock.Advance(HeldPostScheduler.HydrationGap);
        await Eventually(() => Volatile.Read(ref calls) == 2, "the second load attempt");
        rig.Clock.Advance(HeldPostScheduler.HydrationGap);
        await Eventually(() => rig.Scheduler.Hydrated, "the third attempt to load the posts");

        Assert.Equal(1, rig.Scheduler.Waiting);
        Assert.DoesNotContain(rig.Log.Entries, e => e.Level == LogLevel.Critical);
        Assert.Empty(rig.Store.StepFailures);
    }

    [Fact]
    public async Task A_store_that_never_answers_is_reported_loudly_kept_as_a_failure_and_tried_again_at_the_next_scheduling_event()
    {
        var calls = 0;
        var answering = false;
        await using var rig = Build(store => store.OnListQueuedHeldPosts = () =>
        {
            Interlocked.Increment(ref calls);
            return Volatile.Read(ref answering)
                ? Result<IReadOnlyList<HeldPost>>.Success(Array.Empty<HeldPost>())
                : Result<IReadOnlyList<HeldPost>>.Failure("down", SocialFailureCodes.StoreUnavailable);
        });

        await rig.Scheduler.StartAsync(CancellationToken.None);
        for (var gap = 1; gap < HeldPostScheduler.HydrationAttempts; gap++)
        {
            var expected = gap;
            await Eventually(() => Volatile.Read(ref calls) == expected, $"load attempt {expected}");
            rig.Clock.Advance(HeldPostScheduler.HydrationGap);
        }
        await Eventually(() => rig.Log.Entries.Any(e => e.Level == LogLevel.Critical), "the loud report after the last attempt");

        Assert.False(rig.Scheduler.Hydrated);
        Assert.Equal(HeldPostScheduler.HydrationAttempts, Volatile.Read(ref calls));
        var kept = Assert.Single(rig.Store.StepFailures);
        Assert.Equal("load held posts at startup", kept.Step);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, kept.Code);
        Assert.Null(kept.TenantId);

        // The posts are safe in the database. The next post that is scheduled loads them again.
        Volatile.Write(ref answering, true);
        var id = Guid.NewGuid();
        await rig.Scheduler.RegisterAsync(id, T0.UtcDateTime.AddHours(1), CancellationToken.None);
        Assert.True(rig.Scheduler.Hydrated);
        Assert.Equal(1, rig.Scheduler.Waiting);
    }

    [Fact]
    public async Task A_claim_a_dead_container_left_behind_is_reported_and_the_post_is_not_armed_again()
    {
        var stale = Guid.NewGuid();
        await using var rig = Build(store => store.OnFailStaleHeldPosts = _ =>
            Result<SocialStaleHeldPosts>.Success(new SocialStaleHeldPosts { HeldPostIds = new List<Guid> { stale } }));

        await rig.Scheduler.StartAsync(CancellationToken.None);
        await Eventually(() => rig.Scheduler.Hydrated, "the queued posts to be loaded");

        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(stale.ToString(), StringComparison.Ordinal));
        Assert.Equal(0, rig.Scheduler.Waiting);
        Assert.Equal(0, rig.Runner.Count);
    }

    [Fact]
    public async Task Stopping_the_service_stops_every_timer_and_sends_nothing()
    {
        await using var rig = Build(store => store.OnListQueuedHeldPosts = () =>
            Result<IReadOnlyList<HeldPost>>.Success(new[] { Queued(Guid.NewGuid(), T0.UtcDateTime.AddHours(1)) }));
        await rig.Scheduler.StartAsync(CancellationToken.None);
        await Eventually(() => rig.Scheduler.Hydrated, "the queued posts to be loaded");

        await rig.Scheduler.StopAsync(CancellationToken.None);
        rig.Clock.Advance(TimeSpan.FromHours(2));
        await Task.Delay(100);

        Assert.Equal(0, rig.Runner.Count);   // a shutdown leaves the post queued; the next start arms it again
    }
}
