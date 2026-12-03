using System.ComponentModel;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.SemanticKernel;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// One agent run: the model's calls are invoked by the runner, a refusal goes back as an error the model sees, the round cap holds,
/// the output must be a JSON object handed in through result-submit, and the step log is started first and finished either way.
/// </summary>
public class RepurposeAgentRunnerTests
{
    private const string Lock = "lock-1";
    private static readonly Guid Workflow = Guid.Parse("dddddddd-0000-0000-0000-00000000000d");
    private const string PostSchema = """{"type":"object","properties":{"post":{"type":"string"}},"required":["post"]}""";

    /// <summary>A model that answers each turn from a script, and keeps every request it was sent.</summary>
    private sealed class ScriptedModel(params ToolTurnReply[] turns) : IContentGenerationProvider, IToolCallingProvider
    {
        private readonly Queue<ToolTurnReply> _turns = new(turns);
        public List<ToolTurnRequest> Requests { get; } = new();
        public LlmProviderType ProviderType => LlmProviderType.OpenAi;
        public string ModelFor(ChatCompletionRequest request) => "gpt-4.1";
        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("Agents use the tool turn.");

        public Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(_turns.Dequeue());
        }
    }

    private sealed class Factory(ScriptedModel model) : IContentProviderFactory
    {
        public IContentGenerationProvider Get(LlmProviderType providerType) => model;
        public IContentGenerationProvider GetDefault() => model;
    }

    private sealed class RecordingLogs : IAgentRunStepStore
    {
        public List<StartAgentRunStepCommand> Started { get; } = new();
        public List<FinishAgentRunStepCommand> Finished { get; } = new();
        public string? StartRefusal { get; init; }

        public Task<Result<AgentRunStep>> StartAsync(Guid runId, StartAgentRunStepCommand command, CancellationToken ct = default)
        {
            if (StartRefusal is { } code) return Task.FromResult(Result<AgentRunStep>.Failure("The lock is gone.", code));
            Started.Add(command);
            return Task.FromResult(Result<AgentRunStep>.Success(new AgentRunStep(
                Guid.NewGuid(), 7, runId, Guid.NewGuid(), command.Step, command.AgentName, command.AttemptNumber, AgentRunStepStatuses.Started,
                command.InputPayload, null, command.QaCritique, JsonDocument.Parse("[]").RootElement, null, null, null, null, null,
                DateTimeOffset.UtcNow, null)));
        }

        public Task<Result<AgentRunStep>> FinishAsync(Guid runId, Guid stepLogId, FinishAgentRunStepCommand command, CancellationToken ct = default)
        {
            Finished.Add(command);
            return Task.FromResult(Result<AgentRunStep>.Success(null!));
        }

        public Task<Result<IReadOnlyList<AgentRunStep>>> ListAsync(Guid workspaceId, Guid runId, long? afterSeq, int limit, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    public sealed class ChannelTools
    {
        [KernelFunction("measure_post"), Description("Counts a post's characters.")]
        public int MeasurePost(string text) => text.Length;

        [KernelFunction("read_other_workspace"), Description("Reads something this workflow may not.")]
        public string ReadOtherWorkspace(string id) => throw new ToolRefusedException("That is not this workflow's.");

        [KernelFunction("broken"), Description("Fails.")]
        public string Broken(string id) => throw new InvalidOperationException("The library is down.");
    }

    private static ToolTurnReply Calls(params (string Id, string Name, string Args)[] calls) =>
        new(null, calls.Select(c => new LlmToolCall(c.Id, c.Name, c.Args)).ToList(), "gpt-4.1", 100, 20, "tool_calls");

    private static ToolTurnReply Submit(string outputJson) =>
        Calls(("s", "result-submit", $$"""{"output":{{outputJson}}}"""));

    private static AgentSpec Spec(int rounds = 2) => new(
        "linkedin_post_agent", "You write LinkedIn posts.", [KernelPluginFactory.CreateFromObject(new ChannelTools(), "channel")],
        "The post.", PostSchema, rounds);

    private static AgentRunInput Input() => new(Workflow, Lock, AgentRunSteps.ParallelGeneration, 1,
        JsonDocument.Parse("""{"brief":"x"}""").RootElement, "Write the post from the article.", null);

    private static RepurposeAgentRunner Runner(ScriptedModel model, RecordingLogs logs, LlmProviderType? provider = LlmProviderType.OpenAi) =>
        new(new Factory(model), RepurposingAgentSettings.From(_ => provider?.ToString()), logs, TimeProvider.System);

    [Fact]
    public async Task A_tool_round_then_a_submit_returns_the_output_and_logs_every_call()
    {
        var model = new ScriptedModel(Calls(("c1", "channel-measure_post", """{"text":"Draft"}""")), Submit("""{"post":"Final"}"""));
        var logs = new RecordingLogs();

        var result = await Runner(model, logs).RunAsync(Spec(), Input(), default);

        Assert.Equal("Final", result.Output.GetProperty("post").GetString());
        Assert.Equal((200, 40, 7L), (result.PromptTokens, result.CompletionTokens, result.StepLogSeq));
        Assert.Equal([("channel-measure_post", "ok"), ("result-submit", "ok")], result.ToolCalls.Select(c => (c.Name, c.Outcome)));

        // The second turn carried the call, then its result, once each.
        var second = model.Requests[1].Messages;
        Assert.Equal(3, second.Count);
        Assert.IsType<ToolTurnUserMessage>(second[0]);
        Assert.Equal("c1", Assert.IsType<ToolTurnAssistantMessage>(second[1]).Calls.Single().Id);
        var sentResult = Assert.IsType<ToolTurnResultMessage>(second[2]);
        Assert.Equal(("c1", "5", false), (sentResult.CallId, sentResult.Content, sentResult.IsError));

        var start = Assert.Single(logs.Started);
        Assert.Equal((Lock, "linkedin_post_agent", (short)1), (start.LockId, start.AgentName, start.AttemptNumber));
        var finish = Assert.Single(logs.Finished);
        Assert.Equal(AgentRunStepStatuses.Succeeded, finish.Status);
        Assert.Equal(2, finish.ToolCalls.GetArrayLength());
    }

    [Fact]
    public async Task The_tools_offered_are_the_agents_own_and_the_submit_and_the_model_must_call_one()
    {
        var model = new ScriptedModel(Submit("""{"post":"Final"}"""));

        await Runner(model, new RecordingLogs()).RunAsync(Spec(), Input(), default);

        var request = Assert.Single(model.Requests);
        Assert.True(request.RequireTool);
        Assert.Equal(["channel-broken", "channel-measure_post", "channel-read_other_workspace", "result-submit"], request.Tools.Select(t => t.Name).Order());
        var submit = JsonDocument.Parse(request.Tools.Single(t => t.Name == "result-submit").InputSchemaJson).RootElement;
        Assert.Equal("string", submit.GetProperty("properties").GetProperty("output").GetProperty("properties").GetProperty("post").GetProperty("type").GetString());
    }

    [Fact]
    public async Task A_refused_call_goes_back_as_an_error_and_the_run_goes_on()
    {
        var model = new ScriptedModel(Calls(("c1", "channel-read_other_workspace", """{"id":"x"}""")), Submit("""{"post":"Final"}"""));

        var result = await Runner(model, new RecordingLogs()).RunAsync(Spec(), Input(), default);

        Assert.Equal("refused", result.ToolCalls[0].Outcome);
        Assert.Contains(model.Requests[1].Messages, m => m is ToolTurnResultMessage { IsError: true, Content: "That is not this workflow's." });
    }

    [Fact]
    public async Task A_fault_among_one_turns_calls_fails_the_run_after_every_call_is_finished_and_logged()
    {
        var model = new ScriptedModel(Calls(("c1", "channel-measure_post", """{"text":"Draft"}"""), ("c2", "channel-broken", """{"id":"x"}""")));
        var logs = new RecordingLogs();

        var failed = await Assert.ThrowsAsync<RepurposeStepException>(() => Runner(model, logs).RunAsync(Spec(), Input(), default));

        Assert.Contains("The library is down.", failed.Message, StringComparison.Ordinal);
        var finish = Assert.Single(logs.Finished);
        Assert.Equal(AgentRunStepStatuses.Failed, finish.Status);
        Assert.Equal([("channel-measure_post", "ok"), ("channel-broken", "failed")],
            finish.ToolCalls.EnumerateArray().Select(c => (c.GetProperty("name").GetString(), c.GetProperty("outcome").GetString())));
    }

    [Fact]
    public async Task More_rounds_than_the_cap_fails_the_run_and_finishes_its_log_as_failed()
    {
        var model = new ScriptedModel(
            Calls(("c1", "channel-measure_post", """{"text":"a"}""")),
            Calls(("c2", "channel-measure_post", """{"text":"b"}""")),
            Calls(("c3", "channel-measure_post", """{"text":"c"}""")));
        var logs = new RecordingLogs();

        var failed = await Assert.ThrowsAsync<RepurposeStepException>(() => Runner(model, logs).RunAsync(Spec(rounds: 2), Input(), default));

        Assert.Contains("2 tool rounds", failed.Message, StringComparison.Ordinal);
        var finish = Assert.Single(logs.Finished);
        Assert.Equal(AgentRunStepStatuses.Failed, finish.Status);
        Assert.Equal(failed.Message, finish.ErrorDetails);
    }

    [Theory]
    [InlineData("\"just text\"")]
    [InlineData("[1,2]")]
    public async Task An_output_that_is_not_a_json_object_fails_the_run(string output)
    {
        var model = new ScriptedModel(Submit(output));
        var logs = new RecordingLogs();

        await Assert.ThrowsAsync<RepurposeStepException>(() => Runner(model, logs).RunAsync(Spec(), Input(), default));
        Assert.Equal(AgentRunStepStatuses.Failed, Assert.Single(logs.Finished).Status);
    }

    [Fact]
    public async Task A_model_fault_fails_the_run_with_its_reason()
    {
        var model = new ScriptedModel(new ToolTurnReply("Here it is.", [], "gpt-4.1", 1, 1, "stop"));
        var logs = new RecordingLogs();

        await Assert.ThrowsAsync<RepurposeStepException>(() => Runner(model, logs).RunAsync(Spec(), Input(), default));
        Assert.Equal(AgentRunStepStatuses.Failed, Assert.Single(logs.Finished).Status);
    }

    [Fact]
    public async Task With_no_agent_provider_nothing_is_started_or_sent()
    {
        var model = new ScriptedModel(Submit("""{"post":"Final"}"""));
        var logs = new RecordingLogs();

        await Assert.ThrowsAsync<RepurposeStepException>(() => Runner(model, logs, provider: null).RunAsync(Spec(), Input(), default));

        Assert.Empty(logs.Started);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task A_lost_lock_at_the_start_stops_the_run_as_lock_lost()
    {
        var model = new ScriptedModel(Submit("""{"post":"Final"}"""));

        var stopped = await Assert.ThrowsAsync<RepurposeStepException>(() =>
            Runner(model, new RecordingLogs { StartRefusal = StoreFailureCodes.LockLost }).RunAsync(Spec(), Input(), default));

        Assert.True(stopped.LockLost);
        Assert.Empty(model.Requests);
    }

    [Theory]
    [InlineData("Groq")]
    [InlineData("gpt")]
    public void An_agent_provider_that_does_not_call_tools_stops_the_start(string value) =>
        Assert.Throws<InvalidOperationException>(() => RepurposingAgentSettings.From(_ => value));
}
