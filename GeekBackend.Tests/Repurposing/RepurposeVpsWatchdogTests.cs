using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekBackend.Tests.Scheduling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The watchdog: a run waiting for the media server past the limit is failed, with why, and the screen is told; a run that moved on
/// first is left alone; a store that answers with an error, at a deadline or at the start, stops GeekAPI, with no timer to ask again,
/// as the worker's sweep does; a later wait for the same run replaces the earlier; every wait standing at a start is watched. Nothing is polled: each test waits only for the watchdog's own work.
/// </summary>
public sealed class RepurposeVpsWatchdogTests
{
    private static readonly Guid Workspace = Guid.Parse("dddddddd-0000-0000-0000-0000000000d1");
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
    private static readonly TimeSpan Limit = RepurposeWorkerSettings.DefaultMaxVpsWait;

    /// <summary>The store's wait calls, answered in turn from <see cref="Answers"/>, then a success.</summary>
    private sealed class Waits : IAgentRunStore
    {
        private readonly object _gate = new();
        private readonly List<(Guid Workflow, ExpireVpsWaitCommand Command)> _expired = [];

        public Queue<string> Answers { get; } = new();
        public IReadOnlyList<VpsWait> Standing { get; init; } = [];
        public string? ListRefusal { get; set; }
        public string? RecoverableRefusal { get; set; }
        public int Lists { get; private set; }

        public IReadOnlyList<(Guid Workflow, ExpireVpsWaitCommand Command)> Expired
        {
            get { lock (_gate) return _expired.ToList(); }
        }

        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default)
        {
            Lists++;
            if (ListRefusal is { } code) return Task.FromResult(Result<IReadOnlyList<VpsWait>>.Failure("GeekRepository did not answer.", code));

            return Task.FromResult(Result<IReadOnlyList<VpsWait>>.Success(Standing));
        }

        public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default)
        {
            string? code;
            lock (_gate)
            {
                _expired.Add((runId, command));
                code = Answers.Count > 0 ? Answers.Dequeue() : null;
            }

            return Task.FromResult(code is null
                ? Result<AgentRun>.Success(new AgentRun(
                    runId, Workspace, AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, null, Guid.NewGuid(), null, "Talk", AgentRunStatuses.Failed,
                    command.Step, null, null, null, null, [], command.Step, command.Error, null, null, Noon, Noon, null))
                : Result<AgentRun>.Failure("Not that.", code));
        }

        public Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) =>
            Task.FromResult(RecoverableRefusal is { } code
                ? Result<IReadOnlyList<RecoverableAgentRun>>.Failure("GeekRepository did not answer.", code)
                : Result<IReadOnlyList<RecoverableAgentRun>>.Success([]));
        public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static (RepurposeVpsWatchdog Watchdog, Waits Store, RepurposingMediaTests.Heard Heard, FakeTimeProvider Clock, Stops Stops) Build(
        Waits? store = null, StagingCalls? staging = null)
    {
        store ??= new Waits();
        var heard = new RepurposingMediaTests.Heard();
        var clock = new FakeTimeProvider(Noon);
        var stops = new Stops();
        var services = new ServiceCollection()
            .AddSingleton<IAgentRunStore>(store)
            .AddSingleton<IAgentRunNotifier>(heard)
            .AddSingleton<GeekAPI.Services.ContentCreator.MultiAgent.Media.IMediaStaging>(staging ?? new StagingCalls())
            .BuildServiceProvider();
        var settings = new RepurposeWorkerSettings(RepurposeWorkerSettings.DefaultPhaseLimit, TimeSpan.Zero, 1);
        var watchdog = new RepurposeVpsWatchdog(services.GetRequiredService<IServiceScopeFactory>(), settings, clock, stops, NullLogger<RepurposeVpsWatchdog>.Instance);
        return (watchdog, store, heard, clock, stops);
    }

    private static VpsWait Wait(DateTimeOffset since, string step = AgentRunSteps.VpsTranscription) => new(Guid.NewGuid(), Workspace, step, since);

    [Fact]
    public async Task A_wait_past_the_limit_fails_the_run_saying_why_and_tells_the_screen()
    {
        var staging = new StagingCalls();
        var (watchdog, store, heard, clock, _) = Build(staging: staging);
        var wait = Wait(Noon);

        watchdog.Watch(wait);
        clock.Advance(Limit - TimeSpan.FromMinutes(1));
        await watchdog.IdleAsync();
        Assert.Empty(store.Expired);

        clock.Advance(TimeSpan.FromMinutes(1));
        await watchdog.IdleAsync();

        var (workflow, command) = Assert.Single(store.Expired);
        Assert.Equal(wait.Id, workflow);
        Assert.Equal((AgentRunSteps.VpsTranscription, Noon), (command.Step, command.Since));
        Assert.Equal(
            "The media server did not report on the transcription within 24 hours, so the run was stopped. Start it again; if this happens again, the media server needs looking at.",
            command.Error);
        Assert.Equal((wait.Id, AgentRunStatuses.Failed, AgentRunSteps.VpsTranscription), Assert.Single(heard.Progress));
        Assert.Equal(0, watchdog.Armed);
        // The failed run puts its upload to the staging rule.
        Assert.Equal(Workspace, Assert.Single(staging.Asked).Workspace);
    }

    [Fact]
    public async Task A_run_that_moved_on_first_is_left_alone_and_not_looked_at_again()
    {
        var store = new Waits();
        store.Answers.Enqueue(StoreFailureCodes.Conflict);
        var (watchdog, _, heard, clock, _) = Build(store);

        watchdog.Watch(Wait(Noon, AgentRunSteps.VpsFfmpegSlicing));
        clock.Advance(Limit);
        await watchdog.IdleAsync();

        Assert.Single(store.Expired);
        Assert.Empty(heard.Progress);
        Assert.Equal(0, watchdog.Armed);
    }

    [Fact]
    public async Task A_store_that_cannot_answer_at_a_deadline_stops_geekapi_and_is_not_asked_again()
    {
        var store = new Waits();
        store.Answers.Enqueue(StoreFailureCodes.StoreUnavailable);
        var (watchdog, _, heard, clock, stops) = Build(store);
        var wait = Wait(Noon);

        watchdog.Watch(wait);
        clock.Advance(Limit);
        await watchdog.IdleAsync();
        clock.Advance(TimeSpan.FromDays(1));
        await watchdog.IdleAsync();

        Assert.Single(store.Expired);
        Assert.Empty(heard.Progress);
        Assert.Equal(0, watchdog.Armed);
        Assert.Equal(
            ($"Workflow {wait.Id}'s wait for the media server ran out but it could not be failed; GeekAPI's next start fails it", "Not that."),
            Assert.Single(stops.Stopped));
    }

    [Fact]
    public async Task A_later_wait_for_the_same_run_replaces_the_earlier()
    {
        var (watchdog, store, _, clock, _) = Build();
        var first = Wait(Noon);
        var recut = first with { Step = AgentRunSteps.ChannelQaAgent, Since = Noon.AddHours(2) };

        watchdog.Watch(first);
        clock.Advance(TimeSpan.FromHours(2));
        watchdog.Watch(recut);
        clock.Advance(Limit - TimeSpan.FromHours(1));
        await watchdog.IdleAsync();
        Assert.Empty(store.Expired);
        Assert.Equal(1, watchdog.Armed);

        clock.Advance(TimeSpan.FromHours(1));
        await watchdog.IdleAsync();
        Assert.Equal(recut.Step, Assert.Single(store.Expired).Command.Step);
        Assert.Equal("The media server did not report on the cutting of the Shorts within 24 hours, so the run was stopped. Start it again; if this happens again, the media server needs looking at.",
            store.Expired.Single().Command.Error);
    }

    [Fact]
    public async Task Every_wait_standing_at_a_start_is_watched_and_one_already_past_the_limit_is_failed_at_once()
    {
        var overdue = Wait(Noon - Limit - TimeSpan.FromHours(3));
        var recent = Wait(Noon - TimeSpan.FromHours(1));
        var store = new Waits { Standing = [overdue, recent] };
        var (watchdog, _, _, clock, stops) = Build(store);

        await watchdog.StartAsync(CancellationToken.None);
        await watchdog.Loaded;
        clock.Advance(TimeSpan.Zero);
        await watchdog.IdleAsync();

        Assert.Equal(overdue.Id, Assert.Single(store.Expired).Workflow);
        Assert.Equal(1, watchdog.Armed);
        Assert.Empty(stops.Stopped);

        await watchdog.StopAsync(CancellationToken.None);
        watchdog.Dispose();
    }

    [Fact]
    public async Task A_start_that_cannot_read_the_waits_stops_geekapi_and_does_not_ask_again()
    {
        var store = new Waits { Standing = [Wait(Noon)], ListRefusal = StoreFailureCodes.StoreUnavailable };
        var (watchdog, _, _, clock, stops) = Build(store);

        await watchdog.StartAsync(CancellationToken.None);
        await watchdog.Loaded;
        clock.Advance(TimeSpan.FromDays(2));

        Assert.Equal(("The runs waiting for the media server could not be read at GeekAPI's start", "GeekRepository did not answer."), Assert.Single(stops.Stopped));
        Assert.Equal((1, 0), (store.Lists, watchdog.Armed));
        await watchdog.StopAsync(CancellationToken.None);
        watchdog.Dispose();
    }

    [Fact]
    public async Task A_worker_sweep_that_cannot_read_the_workflows_stops_geekapi()
    {
        var store = new Waits { RecoverableRefusal = StoreFailureCodes.StoreUnavailable };
        var services = new ServiceCollection().AddSingleton<IAgentRunStore>(store).BuildServiceProvider();
        var clock = new FakeTimeProvider(Noon);
        var queue = new RepurposeWorkQueue();
        using var timers = new RepurposeLeaseTimers(queue, clock);
        var stops = new Stops();
        var worker = new RepurposeOrchestratorWorker(
            services.GetRequiredService<IServiceScopeFactory>(), queue, timers, new RepurposeWorkerSettings(RepurposeWorkerSettings.DefaultPhaseLimit, TimeSpan.Zero, 1),
            clock, stops, NullLogger<RepurposeOrchestratorWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        var stopped = await stops.First.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(("The workflows left by an earlier start could not be read at GeekAPI's start", "GeekRepository did not answer."), stopped);
        queue.Complete();
        await worker.StopAsync(CancellationToken.None);
        worker.Dispose();
    }

    [Fact]
    public async Task A_run_that_fails_where_nothing_can_record_why_stops_geekapi_and_sets_no_timer()
    {
        // No processor is registered, so the run fails before anything could write its failure.
        var services = new ServiceCollection().AddSingleton<IAgentRunStore>(new Waits()).BuildServiceProvider();
        var clock = new FakeTimeProvider(Noon);
        var queue = new RepurposeWorkQueue();
        using var timers = new RepurposeLeaseTimers(queue, clock);
        var stops = new Stops();
        var worker = new RepurposeOrchestratorWorker(
            services.GetRequiredService<IServiceScopeFactory>(), queue, timers, new RepurposeWorkerSettings(RepurposeWorkerSettings.DefaultPhaseLimit, TimeSpan.FromDays(1), 1),
            clock, stops, NullLogger<RepurposeOrchestratorWorker>.Instance);
        var runId = Guid.NewGuid();

        await worker.StartAsync(CancellationToken.None);
        Assert.True(queue.Wake(runId));
        var (what, _) = await stops.First.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal($"Workflow {runId} could not be processed, and nothing recorded why; GeekAPI's next start takes it back", what);
        Assert.Equal(0, timers.Armed);
        queue.Complete();
        await worker.StopAsync(CancellationToken.None);
        worker.Dispose();
    }
}
