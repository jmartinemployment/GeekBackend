#pragma warning disable SKEXP0001 // FunctionChoiceBehavior's configuration is how a connector reads which functions it may offer.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using GeekAPI.Services.Workflow.Providers;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>Settings a repurposing agent's call carries: the most it may write in one turn.</summary>
public sealed class RepurposingExecutionSettings : PromptExecutionSettings
{
    public int MaxOutputTokens { get; init; } = 4096;
}

/// <summary>A tool's refusal or failure, sent back to the model as an error result rather than as a value.</summary>
public sealed record ToolRefusal(string Message);

/// <summary>
/// Semantic Kernel's chat service over GeekAPI's one provider path (<see cref="IToolCallingProvider"/>, reached through
/// <see cref="IContentProviderFactory"/> and so behind its kill switch). It offers the model the kernel functions the call's
/// <see cref="FunctionChoiceBehavior"/> allows, and answers with the model's text and its calls as
/// <see cref="FunctionCallContent"/>. It invokes nothing: the behaviour must be built with <c>autoInvoke: false</c>, and the agent
/// runner invokes each call, so the runner alone counts rounds, refuses what a workflow may not do, and logs every call.
/// </summary>
public sealed class ProviderChatCompletionService(IToolCallingProvider provider) : IChatCompletionService
{
    public const string PromptTokensKey = "PromptTokens";
    public const string CompletionTokensKey = "CompletionTokens";
    public const string FinishReasonKey = "FinishReason";

    public IReadOnlyDictionary<string, object?> Attributes { get; } = new Dictionary<string, object?>();

    public async Task<IReadOnlyList<ChatMessageContent>> GetChatMessageContentsAsync(
        ChatHistory chatHistory, PromptExecutionSettings? executionSettings = null, Kernel? kernel = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chatHistory);
        var (tools, requireTool) = ToolsOf(chatHistory, executionSettings, kernel);
        var maxOutput = (executionSettings as RepurposingExecutionSettings)?.MaxOutputTokens ?? 4096;

        var system = string.Join("\n\n", chatHistory.Where(m => m.Role == AuthorRole.System).Select(m => m.Content).Where(c => !string.IsNullOrWhiteSpace(c)));
        var reply = await provider.CompleteTurnAsync(new ToolTurnRequest(
            system, MessagesOf(chatHistory), tools, requireTool, maxOutput, Model: executionSettings?.ModelId), cancellationToken).ConfigureAwait(false);

        var items = new ChatMessageContentItemCollection();
        if (!string.IsNullOrWhiteSpace(reply.Text)) items.Add(new TextContent(reply.Text));
        foreach (var call in reply.Calls)
        {
            var (plugin, function) = Split(call.Name);
            items.Add(new FunctionCallContent(function, plugin, call.Id, ArgumentsOf(call)));
        }

        return
        [
            new ChatMessageContent(AuthorRole.Assistant, items, reply.ModelUsed, metadata: new Dictionary<string, object?>
            {
                [PromptTokensKey] = reply.PromptTokens,
                [CompletionTokensKey] = reply.CompletionTokens,
                [FinishReasonKey] = reply.FinishReason,
            }),
        ];
    }

    /// <summary>The whole reply as one update: these agents do not stream, and a caller that asks to is given the same answer.</summary>
    public async IAsyncEnumerable<StreamingChatMessageContent> GetStreamingChatMessageContentsAsync(
        ChatHistory chatHistory, PromptExecutionSettings? executionSettings = null, Kernel? kernel = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var reply = (await GetChatMessageContentsAsync(chatHistory, executionSettings, kernel, cancellationToken).ConfigureAwait(false)).Single();
        var update = new StreamingChatMessageContent(AuthorRole.Assistant, reply.Content, modelId: reply.ModelId, metadata: reply.Metadata);
        var index = 0;
        foreach (var call in reply.Items.OfType<FunctionCallContent>())
        {
            update.Items.Add(new StreamingFunctionCallUpdateContent(
                call.Id, QualifiedName(call.FunctionName, call.PluginName),
                JsonSerializer.Serialize(call.Arguments?.ToDictionary(a => a.Key, a => a.Value) ?? []), index++));
        }
        yield return update;
    }

    /// <summary>The tools the call offers, as the provider sends them, and whether the model must call one.</summary>
    internal static (IReadOnlyList<LlmTool> Tools, bool RequireTool) ToolsOf(ChatHistory history, PromptExecutionSettings? settings, Kernel? kernel)
    {
        if (settings?.FunctionChoiceBehavior is not { } behavior) return ([], false);
        if (kernel is null) throw new ContentGenerationException("A call that offers functions needs the kernel that holds them.");

        var configuration = behavior.GetConfiguration(new FunctionChoiceBehaviorConfigurationContext(history) { Kernel = kernel });
        if (configuration.AutoInvoke)
            throw new ContentGenerationException("Repurposing agents invoke their own calls; build the function choice with autoInvoke: false.");
        if (configuration.Choice == FunctionChoice.None) return ([], false);

        var tools = (configuration.Functions ?? []).Select(ToolOf).ToList();
        return (tools, configuration.Choice == FunctionChoice.Required);
    }

    /// <summary>A kernel function as a tool: its parameters' own schemas as one JSON object. A parameter with no schema is refused.</summary>
    internal static LlmTool ToolOf(KernelFunction function)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        var definitions = new JsonObject();
        foreach (var parameter in function.Metadata.Parameters)
        {
            var schema = parameter.Schema
                ?? throw new ContentGenerationException($"{function.Name}'s parameter {parameter.Name} has no schema to offer the model.");
            var node = JsonNode.Parse(schema.RootElement.GetRawText())!;
            // A "#/$defs/x" reference resolves against the tool's own top, so a parameter's definitions are lifted there.
            if (node is JsonObject withDefs && withDefs["$defs"] is JsonObject defs)
            {
                withDefs.Remove("$defs");
                foreach (var (definitionName, definition) in defs.ToList())
                {
                    if (definitions.ContainsKey(definitionName))
                        throw new ContentGenerationException($"{function.Name} defines \"{definitionName}\" twice across its parameters.");
                    defs.Remove(definitionName);
                    definitions[definitionName] = definition;
                }
            }
            if (!string.IsNullOrWhiteSpace(parameter.Description) && node is JsonObject described && !described.ContainsKey("description"))
                described["description"] = parameter.Description;
            properties[parameter.Name] = node;
            if (parameter.IsRequired) required.Add(parameter.Name);
        }

        var input = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = required, ["additionalProperties"] = false };
        if (definitions.Count > 0) input["$defs"] = definitions;
        var name = QualifiedName(function.Name, function.PluginName);
        return new LlmTool(name, function.Description ?? "", input.ToJsonString());
    }

    /// <summary>The conversation after the system prompt, in the provider's terms.</summary>
    internal static IReadOnlyList<ToolTurnMessage> MessagesOf(ChatHistory history)
    {
        var messages = new List<ToolTurnMessage>();
        foreach (var message in history.Where(m => m.Role != AuthorRole.System))
        {
            if (message.Role == AuthorRole.User)
            {
                messages.Add(new ToolTurnUserMessage(message.Content ?? throw new ContentGenerationException("A user message with no text cannot be sent.")));
            }
            else if (message.Role == AuthorRole.Assistant)
            {
                var calls = message.Items.OfType<FunctionCallContent>()
                    .Select(c => new LlmToolCall(
                        c.Id ?? throw new ContentGenerationException("A function call with no id cannot be sent back."),
                        QualifiedName(c.FunctionName, c.PluginName),
                        JsonSerializer.Serialize(c.Arguments?.ToDictionary(a => a.Key, a => a.Value) ?? [])))
                    .ToList();
                var text = string.Join("\n", message.Items.OfType<TextContent>().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
                messages.Add(new ToolTurnAssistantMessage(text.Length == 0 ? null : text, calls));
            }
            else if (message.Role == AuthorRole.Tool)
            {
                foreach (var result in message.Items.OfType<FunctionResultContent>())
                {
                    var name = QualifiedName(result.FunctionName ?? "", result.PluginName);
                    var callId = result.CallId ?? throw new ContentGenerationException("A function result with no call id cannot be sent back.");
                    messages.Add(result.Result switch
                    {
                        ToolRefusal refusal => new ToolTurnResultMessage(callId, name, refusal.Message, IsError: true),
                        string text => new ToolTurnResultMessage(callId, name, text, IsError: false),
                        null => throw new ContentGenerationException($"The result of call {callId} is empty; a tool answers or refuses."),
                        var value => new ToolTurnResultMessage(callId, name, JsonSerializer.Serialize(value), IsError: false),
                    });
                }
            }
            else
            {
                throw new ContentGenerationException($"A {message.Role} message cannot be sent.");
            }
        }
        return messages;
    }

    /// <summary>Semantic Kernel's own form of a tool name, plugin and function joined by a hyphen, which every provider accepts.</summary>
    internal const string Separator = "-";

    internal static string QualifiedName(string function, string? plugin) =>
        string.IsNullOrEmpty(plugin) ? function : plugin + Separator + function;

    private static (string? Plugin, string Function) Split(string name)
    {
        var at = name.IndexOf(Separator, StringComparison.Ordinal);
        return at <= 0 ? (null, name) : (name[..at], name[(at + Separator.Length)..]);
    }

    /// <summary>The call's arguments as the function receives them. Arguments that are not a JSON object are refused.</summary>
    private static KernelArguments ArgumentsOf(LlmToolCall call)
    {
        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(call.ArgumentsJson);
            root = document.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            throw new ContentGenerationException($"The model's arguments to {call.Name} are not JSON.", ex);
        }
        if (root.ValueKind != JsonValueKind.Object)
            throw new ContentGenerationException($"The model's arguments to {call.Name} are not a JSON object.");

        var arguments = new KernelArguments();
        foreach (var property in root.EnumerateObject())
            arguments[property.Name] = property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() : property.Value;
        return arguments;
    }
}
