#pragma warning disable SKEXP0001 // Function choice behaviour with autoInvoke: false.

using System.Diagnostics;
using System.Text.Json;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.Agents;
using Microsoft.SemanticKernel.ChatCompletion;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// One specialist, or the orchestrator: its instructions, its own tools, and the shape of what it returns. It ends by calling
/// <c>result-submit</c> with that shape; it gets at most <see cref="MaxToolRounds"/> turns of other tool calls first.
/// </summary>
public sealed record AgentSpec(
    string AgentName,
    string Instructions,
    IReadOnlyList<KernelPlugin> Plugins,
    string OutputDescription,
    string OutputSchemaJson,
    int MaxToolRounds,
    int MaxOutputTokens = 8192);

/// <summary>What one run is for: the workflow and the lock it runs under, its step, its attempt, and what it is given.</summary>
public sealed record AgentRunInput(
    Guid RunId,
    string LockId,
    string Step,
    short AttemptNumber,
    JsonElement InputPayload,
    string Message,
    string? QaCritique);

/// <summary>One tool call as the step log keeps it: its name, ok / refused / failed / not_run, and how long it took.</summary>
public sealed record ToolCallRecord(string Name, string Outcome, long Ms);

public sealed record AgentRunResult(JsonElement Output, IReadOnlyList<ToolCallRecord> ToolCalls, string? Model, int PromptTokens, int CompletionTokens, long StepLogSeq);

/// <summary>A tool's refusal: the model asked for something this workflow may not do, or asked wrongly. It goes back as an error result.</summary>
public sealed class ToolRefusedException(string message) : Exception(message);

/// <summary>A step that cannot go on: the worker fails the workflow with <see cref="Exception.Message"/>, or stops when the lock is lost.</summary>
public sealed class RepurposeStepException(string message, bool lockLost = false, Exception? inner = null) : Exception(message, inner)
{
    public bool LockLost { get; } = lockLost;
}

/// <summary>
/// Runs one agent as a Semantic Kernel <see cref="ChatCompletionAgent"/> whose function calls are never invoked by the kernel: this
/// runner invokes each one, so it alone counts the rounds, turns a <see cref="ToolRefusedException"/> into an error result the model
/// sees, and records every call. The run is written as a step log while the worker holds the workflow: started before the first
/// turn, finished with the output or the error. A turn past the round cap, a reply with no call, an output that is not a JSON
/// object, or a model fault fails the run; nothing partial is kept.
/// </summary>
public sealed class RepurposeAgentRunner(IContentProviderFactory providers, RepurposingAgentSettings settings, IAgentRunStepStore stepLogs, TimeProvider clock)
{
    public const string SubmitPlugin = "result";
    public const string SubmitFunction = "submit";
    public const string OutputParameter = "output";

    public async Task<AgentRunResult> RunAsync(AgentSpec spec, AgentRunInput input, CancellationToken ct)
    {
        var provider = settings.Provider is { } chosen
            ? providers.GetToolCalling(chosen)
            : throw new RepurposeStepException(settings.Unconfigured);

        var started = await stepLogs.StartAsync(input.RunId, new StartAgentRunStepCommand(
            input.LockId, input.Step, spec.AgentName, input.AttemptNumber, input.InputPayload, input.QaCritique, null), ct).ConfigureAwait(false);
        if (!started.IsSuccess)
            throw new RepurposeStepException($"{spec.AgentName}'s step log could not be started: {started.Error}", started.ErrorCode == StoreFailureCodes.LockLost);

        var log = started.Value!;
        var calls = new List<ToolCallRecord>();
        string? model = null;
        int promptTokens = 0, completionTokens = 0;
        var timer = Stopwatch.StartNew();
        try
        {
            var kernel = KernelFor(spec, provider);
            var agent = new ChatCompletionAgent
            {
                Name = spec.AgentName,
                Instructions = spec.Instructions + "\n\nWhen you are finished, call result-submit once with your whole answer. "
                    + $"You may use your other tools for at most {spec.MaxToolRounds} turns before that.",
                Kernel = kernel,
                Arguments = new KernelArguments(new RepurposingExecutionSettings
                {
                    FunctionChoiceBehavior = FunctionChoiceBehavior.Required(autoInvoke: false),
                    MaxOutputTokens = spec.MaxOutputTokens,
                }),
            };
            var thread = new ChatHistoryAgentThread();
            ICollection<ChatMessageContent> next = [new ChatMessageContent(AuthorRole.User, input.Message)];

            for (var round = 0; ; round++)
            {
                var replies = new List<ChatMessageContent>();
                await foreach (var item in agent.InvokeAsync(next, thread, cancellationToken: ct).ConfigureAwait(false))
                    replies.Add(item.Message);

                foreach (var reply in replies)
                {
                    // The agent does not keep a reply that is only function calls in its thread; a result sent without its call is
                    // refused by both APIs, so the call goes in before its result.
                    if (!thread.ChatHistory.Contains(reply)) thread.ChatHistory.Add(reply);
                    model ??= reply.ModelId;
                    promptTokens += Count(reply, ProviderChatCompletionService.PromptTokensKey);
                    completionTokens += Count(reply, ProviderChatCompletionService.CompletionTokensKey);
                }

                var requested = replies.SelectMany(r => r.Items.OfType<FunctionCallContent>()).ToList();
                if (requested.Count == 0)
                    throw new RepurposeStepException($"{spec.AgentName} answered without calling a tool.");

                if (requested.FirstOrDefault(IsSubmit) is { } submit)
                {
                    foreach (var other in requested.Where(c => !ReferenceEquals(c, submit)))
                        calls.Add(new ToolCallRecord(NameOf(other), "not_run", 0));
                    calls.Add(new ToolCallRecord(NameOf(submit), "ok", 0));
                    var output = OutputOf(spec, submit);

                    await FinishAsync(input, log, AgentRunStepStatuses.Succeeded, output, calls, model, promptTokens, completionTokens, timer, null, ct).ConfigureAwait(false);
                    return new AgentRunResult(output, calls, model, promptTokens, completionTokens, log.Seq);
                }

                if (round >= spec.MaxToolRounds)
                    throw new RepurposeStepException($"{spec.AgentName} used more than its {spec.MaxToolRounds} tool rounds without submitting.");

                // One turn's calls run side by side (two delegations from the orchestrator, two reads from a specialist); every one is
                // finished and logged before a fault among them fails the run.
                var invoked = await Task.WhenAll(requested.Select(call => InvokeAsync(call, kernel, ct))).ConfigureAwait(false);
                calls.AddRange(invoked.Select(i => i.Record));
                if (invoked.FirstOrDefault(i => i.Fault is not null) is { Fault: { } fault })
                    throw fault;
                var results = new ChatMessageContentItemCollection();
                foreach (var (result, _, _) in invoked) results.Add(result!);
                next = [new ChatMessageContent(AuthorRole.Tool, results)];
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var reason = ex.Message;
            await FinishAsync(input, log, AgentRunStepStatuses.Failed, null, calls, model, promptTokens, completionTokens, timer, reason, ct).ConfigureAwait(false);
            throw ex as RepurposeStepException ?? new RepurposeStepException($"{spec.AgentName} failed: {reason}", inner: ex);
        }
    }

    /// <summary>The kernel this agent sees: its own plugins, the submit function, and the chat service over the provider.</summary>
    internal static Kernel KernelFor(AgentSpec spec, IToolCallingProvider provider)
    {
        var builder = Kernel.CreateBuilder();
        builder.Services.AddSingleton<IChatCompletionService>(new ProviderChatCompletionService(provider));
        var kernel = builder.Build();
        foreach (var plugin in spec.Plugins)
        {
            if (plugin.Name == SubmitPlugin) throw new RepurposeStepException($"{spec.AgentName} names a plugin \"{SubmitPlugin}\", which is the runner's own.");
            kernel.Plugins.Add(plugin);
        }

        KernelJsonSchema schema;
        try
        {
            schema = KernelJsonSchema.Parse(spec.OutputSchemaJson);
        }
        catch (JsonException ex)
        {
            throw new RepurposeStepException($"{spec.AgentName}'s output schema is not JSON.", inner: ex);
        }

        var submit = KernelFunctionFactory.CreateFromMethod(
            () => "Submitted.",
            SubmitFunction,
            "Hands in your finished answer. Call it once, last.",
            [new KernelParameterMetadata(OutputParameter) { Description = spec.OutputDescription, IsRequired = true, Schema = schema }]);
        kernel.Plugins.Add(KernelPluginFactory.CreateFromFunctions(SubmitPlugin, [submit]));
        return kernel;
    }

    /// <summary>One call: its result (a refusal is a result the model sees), its record, or the fault that fails the run.</summary>
    private async Task<(FunctionResultContent? Result, ToolCallRecord Record, Exception? Fault)> InvokeAsync(
        FunctionCallContent call, Kernel kernel, CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        long Ms() => (long)clock.GetElapsedTime(started).TotalMilliseconds;
        try
        {
            var result = await call.InvokeAsync(kernel, ct).ConfigureAwait(false);
            return (result, new ToolCallRecord(NameOf(call), "ok", Ms()), null);
        }
        catch (Exception ex) when (Refusal(ex) is { } refusal)
        {
            return (new FunctionResultContent(call, new ToolRefusal(refusal)), new ToolCallRecord(NameOf(call), "refused", Ms()), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, new ToolCallRecord(NameOf(call), "failed", Ms()), Unwrapped(ex));
        }
    }

    /// <summary>A step failure raised inside a tool (a delegation's specialist failing, a lost lock) is kept as itself, not as the kernel's wrapper.</summary>
    private static Exception Unwrapped(Exception ex) => ex switch
    {
        RepurposeStepException => ex,
        _ when ex.InnerException is RepurposeStepException inner => inner,
        _ => ex,
    };

    /// <summary>A refusal, also when the kernel wraps it. Anything else is a fault and fails the run.</summary>
    private static string? Refusal(Exception ex) => ex switch
    {
        ToolRefusedException refused => refused.Message,
        _ when ex.InnerException is ToolRefusedException inner => inner.Message,
        _ => null,
    };

    private static JsonElement OutputOf(AgentSpec spec, FunctionCallContent submit)
    {
        if (submit.Arguments is null || !submit.Arguments.TryGetValue(OutputParameter, out var value) || value is null)
            throw new RepurposeStepException($"{spec.AgentName} submitted nothing.");

        var output = value switch
        {
            JsonElement element => element,
            string text => ParseText(spec, text),
            _ => throw new RepurposeStepException($"{spec.AgentName} submitted a {value.GetType().Name}, not a JSON object."),
        };
        return output.ValueKind == JsonValueKind.Object
            ? output.Clone()
            : throw new RepurposeStepException($"{spec.AgentName} submitted {output.ValueKind}, not a JSON object.");
    }

    /// <summary>Some models send an object argument as its JSON text; that text is read, and anything else is refused.</summary>
    private static JsonElement ParseText(AgentSpec spec, string text)
    {
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new RepurposeStepException($"{spec.AgentName} submitted text that is not JSON.", inner: ex);
        }
    }

    private async Task FinishAsync(
        AgentRunInput input, AgentRunStep log, string status, JsonElement? output, List<ToolCallRecord> calls, string? model,
        int promptTokens, int completionTokens, Stopwatch timer, string? error, CancellationToken ct)
    {
        var finished = await stepLogs.FinishAsync(input.RunId, log.Id, new FinishAgentRunStepCommand(
            input.LockId, status, output, JsonSerializer.SerializeToElement(calls, JsonOpts), model,
            promptTokens, completionTokens, (int)timer.ElapsedMilliseconds, error), ct).ConfigureAwait(false);
        if (!finished.IsSuccess)
            throw new RepurposeStepException($"{log.AgentName}'s step log could not be finished: {finished.Error}", finished.ErrorCode == StoreFailureCodes.LockLost);
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private static bool IsSubmit(FunctionCallContent call) => call.PluginName == SubmitPlugin && call.FunctionName == SubmitFunction;

    private static string NameOf(FunctionCallContent call) => ProviderChatCompletionService.QualifiedName(call.FunctionName, call.PluginName);

    private static int Count(ChatMessageContent reply, string key) =>
        reply.Metadata is { } metadata && metadata.TryGetValue(key, out var value) && value is int count ? count : 0;
}
