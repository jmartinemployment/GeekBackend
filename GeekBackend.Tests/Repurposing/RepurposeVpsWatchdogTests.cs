using GeekAPI.Services.Repurposing;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The watchdog: a run waiting for the media server past the limit is failed, with why, and the screen is told; a run that moved on
/// first is left alone; a store that cannot answer is tried again; a later wait for the same run replaces the earlier; and every wait
/// standing at a start is watched.
/// </summary>
public sealed class RepurposeVpsWatchdogTests
{
    private static readonly Guid Tenant = Guid.Parse("dddddddd-0000-0000-0000-0000000000d1");
    private static readonly DateTimeOffset Noon = DateTimeOffset.Parse("2026-12-02T12:00:00Z");
    private static readonly TimeSpan Limit = RepurposeWorkerSettings.DefaultMaxVpsWait;

    /// <summary>The store's wait calls, answered in turn from <see cref="Answers"/>, then a success.</summary>
    private sealed class Waits : IRepurposeWorkflowStore
    {
        private readonly object _gate = new();
        private readonly List<(Guid Workflow, ExpireVpsWaitCommand Command)> _expired = [];

        public Queue<string> Answers { get; } = new();
        public IReadOnlyList<VpsWait> Standing { get; init; } = [];
        public string? ListRefusal { get; set; }
        public int Lists { get; private set; }

        public IReadOnlyList<(Guid Workflow, ExpireVpsWaitCommand Command)> Expired
        {
            get { lock (_gate) return _expired.ToList(); }
        }

        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default)
        {
            Lists++;
            if (ListRefusal is { } code)
            {
                ListRefusal = null;
                return Task.FromResult(Result<IReadOnlyList<VpsWait>>.Failure("GeekRepository did not answer.", code));
            }

            return Task.FromResult(Result<IReadOnlyList<VpsWait>>.Success(Standing));
        }

        public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default)
        {
            string? code;
            lock (_gate)
            {
                _expired.Add((workflowId, command));
                code = Answers.Count > 0 ? Answers.Dequeue() : null;
            }

            return Task.FromResult(code is null
                ? Result<RepurposeWorkflow>.Success(new RepurposeWorkflow(
                    workflowId, Tenant, RepurposeSourceTypes.Video, null, null, null, Guid.NewGuid(), null, "Talk", RepurposeWorkflowStatuses.Failed,
                    command.Step, null, null, null, null, [], command.Step, command.Error, null, null, Noon, Noon, null))
                : Result<RepurposeWorkflow>.Failure("Not that.", code));
        }

        public Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static (RepurposeVpsWatchdog Watchdog, Waits Store, RepurposingMediaTests.Heard Heard, FakeTimeProvider Clock) Build(Waits? store = null)
    {
        store ??= new Waits();
        var heard = new RepurposingMediaTests.Heard();
        var clock = new FakeTimeProvider(Noon);
        var services = new ServiceCollection()
            .AddSingleton<IRepurposeWorkflowStore>(store)
            .AddSingleton<IRepurposeProgressNotifier>(heard)
            .BuildServiceProvider();
        var settings = new RepurposeWorkerSettings(90, TimeSpan.FromSeconds(30), TimeSpan.Zero, 1);
        return (new RepurposeVpsWatchdog(services.GetRequiredService<IServiceScopeFactory>(), settings, clock, NullLogger<RepurposeVpsWatchdog>.Instance), store, heard, clock);
    }

    private static VpsWait Wait(DateTimeOffset since, string step = RepurposeWorkflowSteps.VpsTranscription) => new(Guid.NewGuid(), Tenant, step, since);

    /// <summary>The fired timer's work runs off the timer's thread; this waits until it has done <paramref name="count"/> expiries.</summary>
    private static async Task UntilExpired(Waits store, int count)
    {
        for (var i = 0; i < 200 && store.Expired.Count < count; i++) await Task.Delay(10);
        Assert.Equal(count, store.Expired.Count);
    }

    [Fact]
    public async Task A_wait_past_the_limit_fails_the_run_saying_why_and_tells_the_screen()
    {
        var (watchdog, store, heard, clock) = Build();
        var wait = Wait(Noon);

        watchdog.Watch(wait);
        clock.Advance(Limit - TimeSpan.FromMinutes(1));
        Assert.Empty(store.Expired);

        clock.Advance(TimeSpan.FromMinutes(1));
        await UntilExpired(store, 1);

        var (workflow, command) = store.Expired.Single();
        Assert.Equal(wait.Id, workflow);
        Assert.Equal((RepurposeWorkflowSteps.VpsTranscription, Noon), (command.Step, command.Since));
        Assert.Equal(
            "The media server did not report on the transcription within 24 hours, so the run was stopped. Start it again; if this happens again, the media server needs looking at.",
            command.Error);
        for (var i = 0; i < 200 && heard.Progress.Count == 0; i++) await Task.Delay(10);
        Assert.Equal((wait.Id, RepurposeWorkflowStatuses.Failed, RepurposeWorkflowSteps.VpsTranscription), Assert.Single(heard.Progress));
        Assert.Equal(0, watchdog.Armed);
    }

    [Fact]
    public async Task A_run_that_moved_on_first_is_left_alone_and_not_looked_at_again()
    {
        var store = new Waits();
        store.Answers.Enqueue(RepurposingFailureCodes.Conflict);
        var (watchdog, _, heard, clock) = Build(store);

        watchdog.Watch(Wait(Noon, RepurposeWorkflowSteps.VpsFfmpegSlicing));
        clock.Advance(Limit);
        await UntilExpired(store, 1);
        await Task.Delay(50);

        Assert.Empty(heard.Progress);
        Assert.Equal(0, watchdog.Armed);
    }

    [Fact]
    public async Task A_store_that_cannot_answer_is_tried_again_later()
    {
        var store = new Waits();
        store.Answers.Enqueue(RepurposingFailureCodes.StoreUnavailable);
        var (watchdog, _, heard, clock) = Build(store);

        watchdog.Watch(Wait(Noon));
        clock.Advance(Limit);
        await UntilExpired(store, 1);
        for (var i = 0; i < 200 && watchdog.Armed == 0; i++) await Task.Delay(10);
        Assert.Equal(1, watchdog.Armed);

        clock.Advance(RepurposeVpsWatchdog.RetryAfter);
        await UntilExpired(store, 2);
        for (var i = 0; i < 200 && heard.Progress.Count == 0; i++) await Task.Delay(10);
        Assert.Single(heard.Progress);
    }

    [Fact]
    public async Task A_later_wait_for_the_same_run_replaces_the_earlier()
    {
        var (watchdog, store, _, clock) = Build();
        var first = Wait(Noon);
        var recut = first with { Step = RepurposeWorkflowSteps.ChannelQaAgent, Since = Noon.AddHours(2) };

        watchdog.Watch(first);
        clock.Advance(TimeSpan.FromHours(2));
        watchdog.Watch(recut);
        clock.Advance(Limit - TimeSpan.FromHours(1));
        await Task.Delay(50);
        Assert.Empty(store.Expired);
        Assert.Equal(1, watchdog.Armed);

        clock.Advance(TimeSpan.FromHours(1));
        await UntilExpired(store, 1);
        Assert.Equal(recut.Step, store.Expired.Single().Command.Step);
        Assert.Equal("The media server did not report on the cutting of the Shorts within 24 hours, so the run was stopped. Start it again; if this happens again, the media server needs looking at.",
            store.Expired.Single().Command.Error);
    }

    [Fact]
    public async Task Every_wait_standing_at_a_start_is_watched_and_one_already_past_the_limit_is_failed_at_once()
    {
        var overdue = Wait(Noon - Limit - TimeSpan.FromHours(3));
        var recent = Wait(Noon - TimeSpan.FromHours(1));
        var store = new Waits { Standing = [overdue, recent], ListRefusal = RepurposingFailureCodes.StoreUnavailable };
        var (watchdog, _, _, clock) = Build(store);

        await watchdog.StartAsync(CancellationToken.None);
        for (var i = 0; i < 200 && store.Lists == 0; i++) await Task.Delay(10);
        Assert.Equal(1, store.Lists);
        Assert.Empty(store.Expired);

        clock.Advance(RepurposeVpsWatchdog.RetryAfter);
        await UntilExpired(store, 1);
        Assert.Equal(overdue.Id, store.Expired.Single().Workflow);
        Assert.Equal(1, watchdog.Armed);

        await watchdog.StopAsync(CancellationToken.None);
        watchdog.Dispose();
    }
}
