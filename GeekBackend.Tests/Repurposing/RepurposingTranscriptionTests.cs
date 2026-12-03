using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Repurposing;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Repurposing.Media;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// A video run's transcription: the worker starts the step's log, hands the workflow to the media server before sending the job,
/// and fails it as the server would when the server will not take it; the server's report resumes the run at the brief with the
/// transcript in the log, or fails it with the server's reason, and is refused when it is not a transcript.
/// </summary>
public sealed class RepurposingTranscriptionTests
{
    private static readonly Guid Tenant = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
    private static readonly Guid Media = Guid.Parse("cccccccc-0000-0000-0000-0000000000c1");

    /// <summary>The workflow store's VPS calls, each recorded and answered as the test says.</summary>
    private sealed class VpsStore : IRepurposeWorkflowStore
    {
        public string? WaitRefusal { get; init; }
        public string? ResumeRefusal { get; init; }
        public List<WaitForVpsCommand> Waits { get; } = [];
        public List<ResumeAfterVpsCommand> Resumes { get; } = [];
        public List<FailAfterVpsCommand> Failures { get; } = [];

        /// <summary>When the wait began: the released row's last write.</summary>
        public DateTimeOffset WaitedAt { get; } = DateTimeOffset.Parse("2026-12-02T09:30:00Z");

        private RepurposeWorkflow Row(Guid id, string status, string step) => new(
            id, Tenant, RepurposeSourceTypes.Video, null, null, null, Media, null, "Talk", status, step,
            null, null, null, null, [], null, null, null, null, DateTimeOffset.UtcNow, WaitedAt, null);

        public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default)
        {
            Waits.Add(command);
            return Task.FromResult(WaitRefusal is { } code
                ? Result<RepurposeWorkflow>.Failure("Refused.", code)
                : Result<RepurposeWorkflow>.Success(Row(workflowId, RepurposeWorkflowStatuses.WaitingForVps, command.Step)));
        }

        public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default)
        {
            Resumes.Add(command);
            return Task.FromResult(ResumeRefusal is { } code
                ? Result<RepurposeWorkflow>.Failure("The workflow is not waiting for the media server.", code)
                : Result<RepurposeWorkflow>.Success(Row(workflowId, RepurposeWorkflowStatuses.Queued, command.ToStep)));
        }

        public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default)
        {
            Failures.Add(command);
            return Task.FromResult(Result<RepurposeWorkflow>.Success(Row(workflowId, RepurposeWorkflowStatuses.Failed, command.Step)));
        }

        public Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The media server: takes a transcription, or answers the failure given; every one asked for is kept.</summary>
    private sealed class Server(string? failure = null) : IVpsMediaClient
    {
        public List<(Guid Tenant, Guid Workflow, Guid StepLog, Guid Media)> Queued { get; } = [];

        public Task<Result<bool>> QueueTranscriptionAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, CancellationToken ct)
        {
            Queued.Add((tenantId, workflowId, stepLogId, mediaId));
            return Task.FromResult(failure is null ? Result<bool>.Success(true) : Result<bool>.Failure("The media server could not be reached just now.", failure));
        }

        public Task<Result<TenantMedia>> ListAsync(Guid tenantId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid tenantId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid tenantId, Guid workflowId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
    }

    private static RepurposeWorkflow VideoRun() => new(
        Guid.NewGuid(), Tenant, RepurposeSourceTypes.Video, null, null, null, Media, null, "Talk", RepurposeWorkflowStatuses.InProgress,
        RepurposeWorkflowSteps.VpsTranscription, null, null, null, null, [], null, null, "lock-1", DateTimeOffset.UtcNow.AddSeconds(90),
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    // ----- The handoff -----

    [Fact]
    public async Task The_worker_logs_the_step_hands_the_run_over_and_only_then_sends_the_job()
    {
        var store = new VpsStore();
        var logs = new RecordedStepLogs();
        var server = new Server();
        var heard = new RepurposingMediaTests.Heard();
        var watched = new WatchedWaits();
        var run = VideoRun();

        await new RepurposeVpsHandoff(store, logs, server, heard, watched, NullLogger<RepurposeVpsHandoff>.Instance).TranscribeAsync(run, "lock-1", CancellationToken.None);

        var started = Assert.Single(logs.Started);
        Assert.Equal(RepurposeVpsHandoff.AgentName, started.AgentName);
        Assert.Equal(RepurposeWorkflowSteps.VpsTranscription, started.Step);
        Assert.Equal(Media, started.InputPayload.GetProperty("mediaId").GetGuid());
        Assert.Equal(new WaitForVpsCommand("lock-1", RepurposeWorkflowSteps.VpsTranscription), Assert.Single(store.Waits));
        var queued = Assert.Single(server.Queued);
        Assert.Equal((Tenant, run.Id, Media), (queued.Tenant, queued.Workflow, queued.Media));
        Assert.NotEqual(Guid.Empty, queued.StepLog);
        Assert.Contains((run.Id, RepurposeWorkflowStatuses.WaitingForVps, RepurposeWorkflowSteps.VpsTranscription), heard.Progress);
        Assert.Empty(store.Failures);
        var wait = Assert.Single(watched.Waits);
        Assert.Equal((run.Id, Tenant, RepurposeWorkflowSteps.VpsTranscription), (wait.Id, wait.TenantId, wait.Step));
        Assert.Equal(store.WaitedAt, wait.Since);
    }

    [Fact]
    public async Task A_job_the_media_server_will_not_take_fails_the_run_as_the_server_would()
    {
        var store = new VpsStore();
        var heard = new RepurposingMediaTests.Heard();
        var run = VideoRun();

        await new RepurposeVpsHandoff(store, new RecordedStepLogs(), new Server(RepurposingFailureCodes.MediaUnavailable), heard, new WatchedWaits(), NullLogger<RepurposeVpsHandoff>.Instance)
            .TranscribeAsync(run, "lock-1", CancellationToken.None);

        var failure = Assert.Single(store.Failures);
        Assert.Equal(RepurposeWorkflowSteps.VpsTranscription, failure.Step);
        Assert.StartsWith("The media server did not take the transcription", failure.Error);
        Assert.Contains((run.Id, RepurposeWorkflowStatuses.Failed, RepurposeWorkflowSteps.VpsTranscription), heard.Progress);
    }

    [Fact]
    public async Task A_lost_lock_at_the_handover_sends_no_job()
    {
        var server = new Server();
        var handoff = new RepurposeVpsHandoff(new VpsStore { WaitRefusal = RepurposingFailureCodes.LockLost }, new RecordedStepLogs(), server,
            new RepurposingMediaTests.Heard(), new WatchedWaits(), NullLogger<RepurposeVpsHandoff>.Instance);

        var ex = await Assert.ThrowsAsync<RepurposeStepException>(() => handoff.TranscribeAsync(VideoRun(), "lock-1", CancellationToken.None));

        Assert.True(ex.LockLost);
        Assert.Empty(server.Queued);
    }

    // ----- The client -----

    private sealed class Answering(HttpStatusCode status) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public Uri? Uri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Uri = request.RequestUri;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(status);
        }
    }

    private static readonly System.Security.Cryptography.ECDsa Key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);

    private static VpsMediaClient Client(Answering handler)
    {
        var settings = RepurposingMediaSettings.From(
            name => name switch
            {
                RepurposingMediaSettings.UrlVariable => "https://media.site.test",
                RepurposingMediaSettings.ApiKeyVariable => "k",
                RepurposingMediaSettings.SigningKeyVariable => Convert.ToBase64String(Key.ExportPkcs8PrivateKey()),
                _ => null,
            },
            () => [RepurposingMediaSettings.Caller]);
        return new VpsMediaClient(new HttpClient(handler) { BaseAddress = settings.BaseUrl }, settings, NullLogger<VpsMediaClient>.Instance);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, null)]
    [InlineData(HttpStatusCode.NotFound, RepurposingFailureCodes.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, RepurposingFailureCodes.MediaUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError, RepurposingFailureCodes.MediaUnavailable)]
    public async Task A_transcription_is_queued_only_on_the_servers_accepted(HttpStatusCode status, string? code)
    {
        var handler = new Answering(status);
        var workflow = Guid.NewGuid();
        var stepLog = Guid.NewGuid();

        var queued = await Client(handler).QueueTranscriptionAsync(Tenant, workflow, stepLog, Media, CancellationToken.None);

        Assert.Equal(code is null, queued.IsSuccess);
        Assert.Equal(code, queued.ErrorCode);
        Assert.Equal("https://media.site.test/internal/transcriptions", handler.Uri!.AbsoluteUri);
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal(Tenant, body.GetProperty("tenantId").GetGuid());
        Assert.Equal(workflow, body.GetProperty("workflowId").GetGuid());
        Assert.Equal(stepLog, body.GetProperty("stepLogId").GetGuid());
        Assert.Equal(Media, body.GetProperty("mediaId").GetGuid());
    }

    // ----- The report -----

    private static RepurposingMediaInternalController Reports(VpsStore store, RepurposingMediaTests.Heard heard, RepurposeWorkQueue queue, string caller = RepurposingMediaSettings.Caller)
    {
        var context = new DefaultHttpContext();
        context.Items[ApiCallerKeys.CallerItem] = caller;
        return new RepurposingMediaInternalController(new NoTenants(), store, heard, queue, NullLogger<RepurposingMediaInternalController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }

    private sealed class NoTenants : IRepurposingTenantStore
    {
        public Task<Result<RepurposingTenant>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposingTenant>> GetAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposingTenant>> CreateAsync(CreateRepurposingTenantCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static JsonElement Segments(string json) => JsonDocument.Parse(json).RootElement;

    private static RepurposingMediaInternalController.MediaEvent Report(string state, Guid workflow, Guid stepLog, JsonElement? segments = null, string? error = null) =>
        new(RepurposingMediaInternalController.TranscriptionEvent, Tenant, WorkflowId: workflow, StepLogId: stepLog, State: state, Segments: segments,
            Language: "en", MediaDurationMs: 61_000, DurationMs: 9_000, Error: error);

    private static int StatusOf(IActionResult result) => result is AcceptedResult ? 202 : Assert.IsAssignableFrom<ObjectResult>(result).StatusCode ?? 200;

    [Fact]
    public async Task A_completed_transcript_resumes_the_run_at_its_brief_with_the_transcript_in_the_steps_log()
    {
        var store = new VpsStore();
        var heard = new RepurposingMediaTests.Heard();
        var queue = new RepurposeWorkQueue();
        var workflow = Guid.NewGuid();
        var stepLog = Guid.NewGuid();

        var answer = await Reports(store, heard, queue).MediaEvents(
            Report("completed", workflow, stepLog, Segments("""[{"startMs":0,"endMs":1500,"text":"Close faster."},{"startMs":1500,"endMs":4000,"text":"Here is how."}]""")),
            CancellationToken.None);

        Assert.Equal(202, StatusOf(answer));
        var resume = Assert.Single(store.Resumes);
        Assert.Equal(RepurposeWorkflowSteps.VpsTranscription, resume.FromStep);
        Assert.Equal(RepurposeWorkflowSteps.IngestionAgent, resume.ToStep);
        Assert.Equal(stepLog, resume.StepLogId);
        Assert.Equal(9_000, resume.DurationMs);
        Assert.Equal(2, resume.Output.GetProperty("segments").GetArrayLength());
        Assert.Equal("en", resume.Output.GetProperty("language").GetString());
        Assert.True(queue.Reader.TryRead(out var woken));
        Assert.Equal(workflow, woken);
        Assert.Contains((workflow, RepurposeWorkflowStatuses.Queued, RepurposeWorkflowSteps.IngestionAgent), heard.Progress);
    }

    [Fact]
    public async Task A_failed_transcription_fails_the_run_with_the_servers_reason()
    {
        var store = new VpsStore();
        var stepLog = Guid.NewGuid();

        var answer = await Reports(store, new RepurposingMediaTests.Heard(), new RepurposeWorkQueue())
            .MediaEvents(Report("failed", Guid.NewGuid(), stepLog, error: "words could not transcribe the file (422): No audio track."), CancellationToken.None);

        Assert.Equal(202, StatusOf(answer));
        var failure = Assert.Single(store.Failures);
        Assert.Equal(stepLog, failure.StepLogId);
        Assert.Equal("The media server could not transcribe the upload: words could not transcribe the file (422): No audio track.", failure.Error);
    }

    [Theory]
    [InlineData("waiting_for_vps")]
    [InlineData("started")]
    public async Task A_run_waiting_or_started_on_the_server_is_told_to_the_screen_and_nothing_is_written(string state)
    {
        var store = new VpsStore();
        var heard = new RepurposingMediaTests.Heard();
        var workflow = Guid.NewGuid();

        var answer = await Reports(store, heard, new RepurposeWorkQueue()).MediaEvents(Report(state, workflow, Guid.NewGuid()), CancellationToken.None);

        Assert.Equal(202, StatusOf(answer));
        Assert.Empty(store.Resumes);
        Assert.Empty(store.Failures);
        Assert.Equal([(workflow, RepurposeWorkflowStatuses.WaitingForVps, RepurposeWorkflowSteps.VpsTranscription)], heard.Progress);
    }

    [Theory]
    [InlineData("""{"not":"an array"}""")]
    [InlineData("""[{"startMs":0,"endMs":0,"text":"a"}]""")]
    [InlineData("""[{"startMs":5,"endMs":9,"text":"a"},{"startMs":1,"endMs":3,"text":"b"}]""")]
    [InlineData("""[{"startMs":0,"endMs":9,"text":"   "}]""")]
    [InlineData("""[{"startMs":0,"endMs":9}]""")]
    public async Task A_completed_report_that_is_not_a_transcript_is_refused_and_writes_nothing(string segments)
    {
        var store = new VpsStore();

        var answer = await Reports(store, new RepurposingMediaTests.Heard(), new RepurposeWorkQueue())
            .MediaEvents(Report("completed", Guid.NewGuid(), Guid.NewGuid(), Segments(segments)), CancellationToken.None);

        Assert.Equal(400, StatusOf(answer));
        Assert.Empty(store.Resumes);
    }

    [Fact]
    public async Task A_report_for_a_run_no_longer_waiting_is_a_conflict_the_server_sets_aside()
    {
        var queue = new RepurposeWorkQueue();
        var answer = await Reports(new VpsStore { ResumeRefusal = RepurposingFailureCodes.Conflict }, new RepurposingMediaTests.Heard(), queue)
            .MediaEvents(Report("completed", Guid.NewGuid(), Guid.NewGuid(), Segments("""[{"startMs":0,"endMs":9,"text":"a"}]""")), CancellationToken.None);

        Assert.Equal(409, StatusOf(answer));
        Assert.False(queue.Reader.TryRead(out _));
    }

    [Fact]
    public async Task A_transcription_report_from_any_other_caller_is_refused()
    {
        var store = new VpsStore();

        var answer = await Reports(store, new RepurposingMediaTests.Heard(), new RepurposeWorkQueue(), caller: "geek-crawler-rag")
            .MediaEvents(Report("completed", Guid.NewGuid(), Guid.NewGuid(), Segments("""[{"startMs":0,"endMs":9,"text":"a"}]""")), CancellationToken.None);

        Assert.Equal(403, StatusOf(answer));
        Assert.Empty(store.Resumes);
    }
}
