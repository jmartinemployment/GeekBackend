using System.Collections.Concurrent;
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

namespace GeekBackend.Tests.Repurposing;

/// <summary>A model scripted per agent, the agent known by the tools it is offered. Each agent's turns are taken in order.</summary>
internal sealed class RoutedModel : IContentGenerationProvider, IToolCallingProvider
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<Func<ToolTurnRequest, CancellationToken, Task<ToolTurnReply>>>> _turns = new();
    public ConcurrentQueue<(string Agent, ToolTurnRequest Request)> Requests { get; } = new();
    public LlmProviderType ProviderType => LlmProviderType.OpenAi;
    public string ModelFor(ChatCompletionRequest request) => "gpt-4.1";
    public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public RoutedModel On(string agent, params Func<ToolTurnRequest, Task<ToolTurnReply>>[] turns) =>
        OnCancellable(agent, turns.Select(turn => (Func<ToolTurnRequest, CancellationToken, Task<ToolTurnReply>>)((request, _) => turn(request))).ToArray());

    public RoutedModel OnCancellable(string agent, params Func<ToolTurnRequest, CancellationToken, Task<ToolTurnReply>>[] turns)
    {
        var queue = _turns.GetOrAdd(agent, _ => new ConcurrentQueue<Func<ToolTurnRequest, CancellationToken, Task<ToolTurnReply>>>());
        foreach (var turn in turns) queue.Enqueue(turn);
        return this;
    }

    public Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default)
    {
        var agent = AgentOf(request);
        Requests.Enqueue((agent, request));
        return _turns.TryGetValue(agent, out var queue) && queue.TryDequeue(out var turn)
            ? turn(request, cancellationToken)
            : throw new InvalidOperationException($"No turn is scripted for {agent}.");
    }

    private static string AgentOf(ToolTurnRequest request)
    {
        var tools = request.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (tools.Any(t => t.StartsWith("delegate-", StringComparison.Ordinal) || t.StartsWith("revise-", StringComparison.Ordinal))) return RepurposeSpecialists.Orchestrator;
        if (tools.Contains("rag-search_passages")) return RepurposeSpecialists.RagBrief;
        if (tools.Contains("transcript-cut_seconds")) return RepurposeSpecialists.Shorts;
        if (tools.Contains("source-check_quote")) return RepurposeSpecialists.SourceBrief;
        if (tools.Contains("cta-list_ctas")) return RepurposeSpecialists.Article;
        if (tools.Contains("channel-measure_post")) return RepurposeSpecialists.TextPost;
        if (tools.Contains("channel-fit_graphic")) return RepurposeSpecialists.Graphic;
        if (tools.Contains("channel-fit_slides")) return RepurposeSpecialists.Carousel;
        if (tools.Contains("channel-script_seconds")) return RepurposeSpecialists.Script;
        if (tools.Contains("qa-read_output")) return RepurposeSpecialists.ChannelQa;
        throw new InvalidOperationException($"No agent is offered {string.Join(", ", tools)}.");
    }

    public static Func<ToolTurnRequest, Task<ToolTurnReply>> Turn(params (string Name, string Args)[] calls) =>
        _ => Task.FromResult(new ToolTurnReply(null, calls.Select(c => new LlmToolCall(Guid.NewGuid().ToString("N"), c.Name, c.Args)).ToList(), "gpt-4.1", 10, 5, "tool_calls"));

    public static Func<ToolTurnRequest, Task<ToolTurnReply>> Submit(string output) => Turn(("result-submit", $$"""{"output":{{output}}}"""));
}

internal sealed class RoutedFactory(RoutedModel model) : IContentProviderFactory
{
    public IContentGenerationProvider Get(LlmProviderType providerType) => model;
    public IContentGenerationProvider GetDefault() => model;
}

/// <summary>Step logs kept in order, safe for agents that run side by side.</summary>
internal sealed class RecordedStepLogs : IAgentRunStepStore
{
    private readonly object _gate = new();
    private readonly List<(StartAgentRunStepCommand Start, Guid Id)> _started = [];
    private readonly Dictionary<Guid, FinishAgentRunStepCommand> _finished = new();
    private long _seq;

    public IReadOnlyList<StartAgentRunStepCommand> Started { get { lock (_gate) return _started.Select(s => s.Start).ToList(); } }

    public Task<Result<AgentRunStep>> StartAsync(Guid runId, StartAgentRunStepCommand command, CancellationToken ct = default)
    {
        var id = Guid.NewGuid();
        lock (_gate) _started.Add((command, id));
        return Task.FromResult(Result<AgentRunStep>.Success(new AgentRunStep(
            id, Interlocked.Increment(ref _seq), runId, Guid.Empty, command.Step, command.AgentName, command.AttemptNumber,
            AgentRunStepStatuses.Started, command.InputPayload, null, command.QaCritique, JsonDocument.Parse("[]").RootElement,
            null, null, null, null, null, DateTimeOffset.UtcNow, null)));
    }

    public Task<Result<AgentRunStep>> FinishAsync(Guid runId, Guid stepLogId, FinishAgentRunStepCommand command, CancellationToken ct = default)
    {
        lock (_gate) _finished[stepLogId] = command;
        return Task.FromResult(Result<AgentRunStep>.Success(null!));
    }

    public Task<Result<IReadOnlyList<AgentRunStep>>> ListAsync(Guid workspaceId, Guid runId, long? afterSeq, int limit, CancellationToken ct = default) =>
        throw new NotSupportedException();

    /// <summary>The judge's verdicts, in the order given.</summary>
    public IReadOnlyList<JsonElement> Verdicts
    {
        get
        {
            lock (_gate)
            {
                return _started.Where(s => s.Start.AgentName == RepurposeSpecialists.Judge && _finished.ContainsKey(s.Id))
                    .Select(s => _finished[s.Id].OutputPayload!.Value).ToList();
            }
        }
    }
}
