using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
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
    private static readonly Guid Workspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
    private static readonly Guid Media = Guid.Parse("cccccccc-0000-0000-0000-0000000000c1");

    /// <summary>The workflow store's VPS calls, each recorded and answered as the test says.</summary>
    private sealed class VpsStore : IAgentRunStore
    {
        public string? WaitRefusal { get; init; }
        public string? ResumeRefusal { get; init; }
        public List<WaitForVpsCommand> Waits { get; } = [];
        public List<ResumeAfterVpsCommand> Resumes { get; } = [];
        public List<FailAfterVpsCommand> Failures { get; } = [];

        /// <summary>When the wait began: the released row's last write.</summary>
        public DateTimeOffset WaitedAt { get; } = DateTimeOffset.Parse("2026-12-02T09:30:00Z");

        private AgentRun Row(Guid id, string status, string step) => new(
            id, Workspace, AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, null, Media, null, "Talk", status, step,
            null, null, null, null, [], null, null, null, null, DateTimeOffset.UtcNow, WaitedAt, null);

        public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default)
        {
            Waits.Add(command);
            return Task.FromResult(WaitRefusal is { } code
                ? Result<AgentRun>.Failure("Refused.", code)
                : Result<AgentRun>.Success(Row(runId, AgentRunStatuses.WaitingForVps, command.Step)));
        }

        public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default)
        {
            Resumes.Add(command);
            return Task.FromResult(ResumeRefusal is { } code
                ? Result<AgentRun>.Failure("The workflow is not waiting for the media server.", code)
                : Result<AgentRun>.Success(Row(runId, AgentRunStatuses.Queued, command.ToStep)));
        }

        public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default)
        {
            Failures.Add(command);
            return Task.FromResult(Result<AgentRun>.Success(Row(runId, AgentRunStatuses.Failed, command.Step)));
        }

        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The media server: takes a transcription, or answers the failure given; every one asked for is kept.</summary>
    private sealed class Server(string? failure = null) : IVpsMediaClient
    {
        public Task<Result<bool>> AnnounceReadyAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> UploadAsync(Guid workspaceId, Guid mediaId, string contentType, byte[] bytes, long quotaBytes, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<byte[]>> FetchAsync(Guid workspaceId, Guid mediaId, long maxBytes, CancellationToken ct) => throw new NotSupportedException();
        public List<(Guid Workspace, Guid Workflow, Guid StepLog, Guid Media)> Queued { get; } = [];

        public Task<Result<bool>> QueueTranscriptionAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, CancellationToken ct)
        {
            Queued.Add((workspaceId, runId, stepLogId, mediaId));
            return Task.FromResult(failure is null ? Result<bool>.Success(true) : Result<bool>.Failure("The media server could not be reached just now.", failure));
        }

        public Task<Result<WorkspaceMedia>> ListAsync(Guid workspaceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid workspaceId, Guid mediaId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Result<bool>> QueueSliceAsync(Guid workspaceId, Guid runId, Guid stepLogId, Guid mediaId, IReadOnlyList<ClipCut> cuts, CancellationToken ct) => throw new NotSupportedException();
    }

    private static AgentRun VideoRun() => new(
        Guid.NewGuid(), Workspace, AgentRunMethods.Repurpose, AgentRunSourceTypes.Video, null, null, null, Media, null, "Talk", AgentRunStatuses.InProgress,
        AgentRunSteps.VpsTranscription, null, null, null, null, [], null, null, "lock-1", DateTimeOffset.UtcNow.AddSeconds(90),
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

        await new RepurposeVpsHandoff(store, logs, server, heard, watched, new StagingCalls(), NullLogger<RepurposeVpsHandoff>.Instance).TranscribeAsync(run, "lock-1", CancellationToken.None);

        var started = Assert.Single(logs.Started);
        Assert.Equal(RepurposeVpsHandoff.AgentName, started.AgentName);
        Assert.Equal(AgentRunSteps.VpsTranscription, started.Step);
        Assert.Equal(Media, started.InputPayload.GetProperty("mediaId").GetGuid());
        Assert.Equal(new WaitForVpsCommand("lock-1", AgentRunSteps.VpsTranscription), Assert.Single(store.Waits));
        var queued = Assert.Single(server.Queued);
        Assert.Equal((Workspace, run.Id, Media), (queued.Workspace, queued.Workflow, queued.Media));
        Assert.NotEqual(Guid.Empty, queued.StepLog);
        Assert.Contains((run.Id, AgentRunStatuses.WaitingForVps, AgentRunSteps.VpsTranscription), heard.Progress);
        Assert.Empty(store.Failures);
        var wait = Assert.Single(watched.Waits);
        Assert.Equal((run.Id, Workspace, AgentRunSteps.VpsTranscription), (wait.Id, wait.WorkspaceId, wait.Step));
        Assert.Equal(store.WaitedAt, wait.Since);
    }

    [Fact]
    public async Task A_job_the_media_server_will_not_take_fails_the_run_as_the_server_would()
    {
        var store = new VpsStore();
        var heard = new RepurposingMediaTests.Heard();
        var staging = new StagingCalls();
        var run = VideoRun();

        await new RepurposeVpsHandoff(store, new RecordedStepLogs(), new Server(StoreFailureCodes.MediaUnavailable), heard, new WatchedWaits(), staging, NullLogger<RepurposeVpsHandoff>.Instance)
            .TranscribeAsync(run, "lock-1", CancellationToken.None);

        var failure = Assert.Single(store.Failures);
        Assert.Equal(AgentRunSteps.VpsTranscription, failure.Step);
        Assert.StartsWith("The media server did not take the transcription", failure.Error);
        Assert.Contains((run.Id, AgentRunStatuses.Failed, AgentRunSteps.VpsTranscription), heard.Progress);
        // The failed run puts its source to the staging rule.
        Assert.Equal([(Workspace, Media)], staging.Asked);
    }

    [Fact]
    public async Task A_lost_lock_at_the_handover_sends_no_job()
    {
        var server = new Server();
        var handoff = new RepurposeVpsHandoff(new VpsStore { WaitRefusal = StoreFailureCodes.LockLost }, new RecordedStepLogs(), server,
            new RepurposingMediaTests.Heard(), new WatchedWaits(), new StagingCalls(), NullLogger<RepurposeVpsHandoff>.Instance);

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
        return new VpsMediaClient(new HttpClient(handler) { BaseAddress = settings.BaseUrl }, settings, new MediaUploadTokenSigner(settings, TimeProvider.System), NullLogger<VpsMediaClient>.Instance);
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, null)]
    [InlineData(HttpStatusCode.NotFound, StoreFailureCodes.NotFound)]
    [InlineData(HttpStatusCode.BadRequest, StoreFailureCodes.MediaUnavailable)]
    [InlineData(HttpStatusCode.InternalServerError, StoreFailureCodes.MediaUnavailable)]
    public async Task A_transcription_is_queued_only_on_the_servers_accepted(HttpStatusCode status, string? code)
    {
        var handler = new Answering(status);
        var run = Guid.NewGuid();
        var stepLog = Guid.NewGuid();

        var queued = await Client(handler).QueueTranscriptionAsync(Workspace, run, stepLog, Media, CancellationToken.None);

        Assert.Equal(code is null, queued.IsSuccess);
        Assert.Equal(code, queued.ErrorCode);
        Assert.Equal("https://media.site.test/internal/transcriptions", handler.Uri!.AbsoluteUri);
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        Assert.Equal(Workspace, body.GetProperty("workspaceId").GetGuid());
        Assert.Equal(run, body.GetProperty("runId").GetGuid());
        Assert.Equal(stepLog, body.GetProperty("stepLogId").GetGuid());
        Assert.Equal(Media, body.GetProperty("mediaId").GetGuid());
    }

    // ----- The report -----

    private static MediaServerInternalController Reports(
        VpsStore store, RepurposingMediaTests.Heard heard, RepurposeWorkQueue queue, string caller = RepurposingMediaSettings.Caller, StagingCalls? staging = null)
    {
        var context = new DefaultHttpContext();
        context.Items[ApiCallerKeys.CallerItem] = caller;
        return new MediaServerInternalController(new StagedFiles(), store, heard, queue, new Server(), staging ?? new StagingCalls(), NullLogger<MediaServerInternalController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
    }

    private static JsonElement Segments(string json) => JsonDocument.Parse(json).RootElement;

    private static MediaServerInternalController.MediaEvent Report(string state, Guid workflow, Guid stepLog, JsonElement? segments = null, string? error = null) =>
        new(MediaServerInternalController.TranscriptionEvent, Workspace, RunId: workflow, StepLogId: stepLog, State: state, Segments: segments,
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
        Assert.Equal(AgentRunSteps.VpsTranscription, resume.FromStep);
        Assert.Equal(AgentRunSteps.IngestionAgent, resume.ToStep);
        Assert.Equal(stepLog, resume.StepLogId);
        Assert.Equal(9_000, resume.DurationMs);
        Assert.Equal(2, resume.Output.GetProperty("segments").GetArrayLength());
        Assert.Equal("en", resume.Output.GetProperty("language").GetString());
        Assert.True(queue.Reader.TryRead(out var woken));
        Assert.Equal(workflow, woken);
        Assert.Contains((workflow, AgentRunStatuses.Queued, AgentRunSteps.IngestionAgent), heard.Progress);
    }

    [Fact]
    public async Task A_failed_transcription_fails_the_run_with_the_servers_reason()
    {
        var store = new VpsStore();
        var stepLog = Guid.NewGuid();
        var staging = new StagingCalls();

        var answer = await Reports(store, new RepurposingMediaTests.Heard(), new RepurposeWorkQueue(), staging: staging)
            .MediaEvents(Report("failed", Guid.NewGuid(), stepLog, error: "words could not transcribe the file (422): No audio track."), CancellationToken.None);

        Assert.Equal(202, StatusOf(answer));
        var failure = Assert.Single(store.Failures);
        Assert.Equal(stepLog, failure.StepLogId);
        Assert.Equal("The media server could not transcribe the upload: words could not transcribe the file (422): No audio track.", failure.Error);
        // The failed run puts its upload to the staging rule.
        Assert.Equal([(Workspace, Media)], staging.Asked);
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
        Assert.Equal([(workflow, AgentRunStatuses.WaitingForVps, AgentRunSteps.VpsTranscription)], heard.Progress);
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
        var answer = await Reports(new VpsStore { ResumeRefusal = StoreFailureCodes.Conflict }, new RepurposingMediaTests.Heard(), queue)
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
