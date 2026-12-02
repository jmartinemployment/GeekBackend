using GeekAPI.Services.Workflow.Domain.Enums;

namespace GeekAPI.Services.Workflow.Providers;

/// <summary>
/// One turn of a conversation in which the model may call tools: the provider sends the conversation and the tools, and answers
/// with the model's text and the calls it made. It runs no tool and loops on nothing; the caller runs each call, adds the results
/// and asks for the next turn, so the caller alone counts the rounds and logs every call. Added beside
/// <see cref="IContentGenerationProvider.CompleteAsync"/>, which is unchanged.
/// </summary>
public interface IToolCallingProvider
{
    LlmProviderType ProviderType { get; }

    /// <summary>
    /// The model's reply. Raises <see cref="ContentGenerationException"/> for every reply that is not a whole answer: cut off at the
    /// output limit, refused, filtered, or with neither text nor a call; and when <see cref="ToolTurnRequest.RequireTool"/> is set,
    /// one with no call.
    /// </summary>
    Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A tool the model may call. <paramref name="InputSchemaJson"/> is a JSON Schema object for its arguments.</summary>
public sealed record LlmTool(string Name, string Description, string InputSchemaJson);

/// <summary>A call the model made: the provider's id for it, the tool's name, and its arguments as JSON text.</summary>
public sealed record LlmToolCall(string Id, string Name, string ArgumentsJson);

/// <summary>A message in a tool conversation. The system prompt is not one: it is <see cref="ToolTurnRequest.System"/>.</summary>
public abstract record ToolTurnMessage;

public sealed record ToolTurnUserMessage(string Text) : ToolTurnMessage;

/// <summary>What the model said on an earlier turn: its text, if any, and the calls it made.</summary>
public sealed record ToolTurnAssistantMessage(string? Text, IReadOnlyList<LlmToolCall> Calls) : ToolTurnMessage;

/// <summary>The result of one call, sent back under the call's id. <paramref name="IsError"/> says the tool refused or failed.</summary>
public sealed record ToolTurnResultMessage(string CallId, string Name, string Content, bool IsError) : ToolTurnMessage;

/// <param name="RequireTool">The model must call a tool this turn (OpenAI <c>required</c>, Anthropic <c>any</c>).</param>
public sealed record ToolTurnRequest(
    string System,
    IReadOnlyList<ToolTurnMessage> Messages,
    IReadOnlyList<LlmTool> Tools,
    bool RequireTool,
    int MaxOutputTokens = 4096,
    LlmTaskClass TaskClass = LlmTaskClass.Writing,
    string? Model = null);

public sealed record ToolTurnReply(
    string? Text,
    IReadOnlyList<LlmToolCall> Calls,
    string ModelUsed,
    int? PromptTokens,
    int? CompletionTokens,
    string? FinishReason);

/// <summary>Checks that hold for every provider's tool turn, in one place.</summary>
internal static class ToolTurnChecks
{
    /// <summary>A request that cannot be sent: no conversation, a tool named twice, or a tool whose schema is not a JSON object.</summary>
    public static void RequireSendable(ToolTurnRequest request, string provider)
    {
        if (request.Messages.Count == 0)
            throw new ContentGenerationException($"{provider}: a tool turn needs at least one message.");
        if (request.RequireTool && request.Tools.Count == 0)
            throw new ContentGenerationException($"{provider}: a turn that must call a tool was given no tools.");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tool in request.Tools)
        {
            if (string.IsNullOrWhiteSpace(tool.Name) || !names.Add(tool.Name))
                throw new ContentGenerationException($"{provider}: tool \"{tool.Name}\" is unnamed or named twice.");
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(tool.InputSchemaJson) is not System.Text.Json.Nodes.JsonObject)
                    throw new ContentGenerationException($"{provider}: tool \"{tool.Name}\"'s schema is not a JSON object.");
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new ContentGenerationException($"{provider}: tool \"{tool.Name}\"'s schema is not JSON.", ex);
            }
        }
    }

    /// <summary>A reply that must have called a tool and did not, or that said nothing at all.</summary>
    public static ToolTurnReply RequireAnswer(ToolTurnRequest request, ToolTurnReply reply, string provider)
    {
        if (reply.Calls.Count == 0 && request.RequireTool)
            throw new ContentGenerationException($"{provider} was required to call a tool and did not (finish: {reply.FinishReason ?? "not given"}).")
            {
                FinishReason = reply.FinishReason,
                PartialResponse = reply.Text,
            };
        if (reply.Calls.Count == 0 && string.IsNullOrWhiteSpace(reply.Text))
            throw new ContentGenerationException($"{provider} answered with neither text nor a tool call (finish: {reply.FinishReason ?? "not given"}).")
            {
                FinishReason = reply.FinishReason,
            };

        var known = request.Tools.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);
        if (reply.Calls.FirstOrDefault(c => !known.Contains(c.Name)) is { } stray)
            throw new ContentGenerationException($"{provider} called \"{stray.Name}\", which is not one of its tools.");
        return reply;
    }
}
