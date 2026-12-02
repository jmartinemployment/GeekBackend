using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace GeekAPI.Services.Workflow.Providers;

/// <summary>
/// Anthropic's tool turn (Messages API with <c>tools</c>), beside <see cref="CompleteAsync"/>. A reply cut at <c>max_tokens</c> or
/// refused raises, as a timeout does; nothing partial is returned. A call's input is Anthropic's parsed JSON, passed on as its exact
/// text. Results go back as <c>tool_result</c> blocks, those of one turn together in one user message, as the API requires. Logs
/// carry the status, the stop reason and Anthropic's own error message, never a body, which holds a tenant's text.
/// </summary>
public partial class AnthropicProvider : IToolCallingProvider
{
    private const string Provider = "Anthropic";

    public async Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default)
    {
        ToolTurnChecks.RequireSendable(request, Provider);

        var apiKey = string.IsNullOrWhiteSpace(_options.ApiKey) ? Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY") : _options.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ContentGenerationException("Anthropic API key is not configured. Set ANTHROPIC_API_KEY (or LlmProviders__Anthropic__ApiKey).");

        var model = ProviderModelGuard.Require(request.Model ?? _options.Model, "LlmProviders__Anthropic__Model");
        var payload = new AnthropicToolRequest
        {
            Model = model,
            System = string.IsNullOrWhiteSpace(request.System) ? null : request.System,
            Messages = MessagesOf(request),
            MaxTokens = request.MaxOutputTokens,
            Tools = request.Tools.Count == 0
                ? null
                : request.Tools.Select(tool => new AnthropicToolSpec
                {
                    Name = tool.Name,
                    Description = tool.Description,
                    InputSchema = JsonNode.Parse(tool.InputSchemaJson),
                }).ToList(),
            ToolChoice = request.Tools.Count == 0 ? null : new AnthropicToolChoiceSpec { Type = request.RequireTool ? "any" : "auto" },
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _options.BaseUrl)
        {
            Content = JsonContent.Create(payload, options: JsonOptions),
        };
        httpRequest.Headers.Add("x-api-key", apiKey);
        httpRequest.Headers.Add("anthropic-version", _options.AnthropicVersion);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ContentGenerationException("Could not reach the Anthropic API.", ex);
        }
        catch (OperationCanceledException ex) when (OpenAiCompatibleOutcome.IsTimeout(ex, cancellationToken))
        {
            throw new ContentGenerationException($"Anthropic did not answer within {_options.TimeoutSeconds} seconds.", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var said = ErrorMessageOf(body);
                _logger.LogError("Anthropic tool turn returned {Status}: {Error}", (int)response.StatusCode, said);
                throw new ContentGenerationException($"Anthropic request failed ({(int)response.StatusCode}): {said}");
            }

            AnthropicToolResponse parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<AnthropicToolResponse>(body, JsonOptions)
                    ?? throw new ContentGenerationException("Anthropic returned an empty response.");
            }
            catch (JsonException ex)
            {
                throw new ContentGenerationException("Anthropic returned a response that did not parse.", ex);
            }

            var stop = parsed.StopReason;
            var text = string.Join("\n\n", parsed.Content.Where(b => b.Type == "text" && !string.IsNullOrWhiteSpace(b.Text)).Select(b => b.Text));
            if (string.Equals(stop, "max_tokens", StringComparison.Ordinal))
                throw new ContentGenerationException($"Anthropic stopped at the output limit of {request.MaxOutputTokens} tokens before finishing; the turn is incomplete.")
                {
                    FinishReason = stop,
                    PartialResponse = text,
                };
            if (string.Equals(stop, "refusal", StringComparison.Ordinal))
                throw new ContentGenerationException("Anthropic refused the request (stop_reason refusal).") { FinishReason = stop };

            var calls = parsed.Content
                .Where(b => b.Type == "tool_use")
                .Select(b => new LlmToolCall(
                    b.Id ?? throw new ContentGenerationException("Anthropic returned a tool_use block with no id."),
                    b.Name ?? throw new ContentGenerationException("Anthropic returned a tool_use block with no name."),
                    b.Input is { } input ? input.GetRawText() : "{}"))
                .ToList();

            _logger.LogInformation(
                "Anthropic tool turn: inputTokens={InputTokens} outputTokens={OutputTokens} calls={Calls} stop={Stop}",
                parsed.Usage?.InputTokens, parsed.Usage?.OutputTokens, calls.Count, stop);

            return ToolTurnChecks.RequireAnswer(request, new ToolTurnReply(
                string.IsNullOrWhiteSpace(text) ? null : text, calls, parsed.Model ?? model, parsed.Usage?.InputTokens, parsed.Usage?.OutputTokens, stop), Provider);
        }
    }

    /// <summary>The turns as Anthropic takes them; consecutive tool results become one user message of tool_result blocks.</summary>
    private static List<AnthropicToolMessage> MessagesOf(ToolTurnRequest request)
    {
        var messages = new List<AnthropicToolMessage>();
        foreach (var message in request.Messages)
        {
            switch (message)
            {
                case ToolTurnUserMessage user:
                    messages.Add(new AnthropicToolMessage("user", [new JsonObject { ["type"] = "text", ["text"] = user.Text }]));
                    break;

                case ToolTurnAssistantMessage assistant:
                    var blocks = new List<JsonObject>();
                    if (!string.IsNullOrWhiteSpace(assistant.Text)) blocks.Add(new JsonObject { ["type"] = "text", ["text"] = assistant.Text });
                    foreach (var call in assistant.Calls)
                    {
                        JsonNode? input;
                        try
                        {
                            input = JsonNode.Parse(call.ArgumentsJson);
                        }
                        catch (JsonException ex)
                        {
                            throw new ContentGenerationException($"Anthropic: the arguments of call {call.Id} are not JSON.", ex);
                        }
                        blocks.Add(new JsonObject { ["type"] = "tool_use", ["id"] = call.Id, ["name"] = call.Name, ["input"] = input });
                    }
                    if (blocks.Count == 0) throw new ContentGenerationException("Anthropic: an assistant turn with neither text nor a call cannot be sent.");
                    messages.Add(new AnthropicToolMessage("assistant", blocks));
                    break;

                case ToolTurnResultMessage result:
                    var block = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = result.CallId,
                        ["content"] = result.Content,
                        ["is_error"] = result.IsError,
                    };
                    if (messages.Count > 0 && messages[^1].Role == "user" && messages[^1].Content.All(b => (string?)b["type"] == "tool_result"))
                        messages[^1].Content.Add(block);
                    else
                        messages.Add(new AnthropicToolMessage("user", [block]));
                    break;

                default:
                    throw new ContentGenerationException($"Anthropic: a {message.GetType().Name} cannot be sent.");
            }
        }
        return messages;
    }

    /// <summary>Anthropic's own <c>error.message</c>, or a note that the body had none.</summary>
    internal static string ErrorMessageOf(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("message", out var message)
                && message.ValueKind == JsonValueKind.String)
            {
                var text = message.GetString() ?? "";
                return text.Length <= 500 ? text : text[..500];
            }
        }
        catch (JsonException)
        {
        }
        return "no error message in the reply";
    }

    private sealed class AnthropicToolRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("system")] public string? System { get; set; }
        [JsonPropertyName("messages")] public List<AnthropicToolMessage> Messages { get; set; } = new();
        [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; }
        [JsonPropertyName("tools")] public List<AnthropicToolSpec>? Tools { get; set; }
        [JsonPropertyName("tool_choice")] public AnthropicToolChoiceSpec? ToolChoice { get; set; }
    }

    private sealed record AnthropicToolMessage(
        [property: JsonPropertyName("role")] string Role,
        [property: JsonPropertyName("content")] List<JsonObject> Content);

    private sealed class AnthropicToolSpec
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("input_schema")] public JsonNode? InputSchema { get; set; }
    }

    private sealed class AnthropicToolChoiceSpec
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "auto";
    }

    private sealed class AnthropicToolResponse
    {
        [JsonPropertyName("model")] public string? Model { get; set; }
        [JsonPropertyName("content")] public List<AnthropicToolBlock> Content { get; set; } = new();
        [JsonPropertyName("stop_reason")] public string? StopReason { get; set; }
        [JsonPropertyName("usage")] public AnthropicToolUsage? Usage { get; set; }
    }

    private sealed class AnthropicToolBlock
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("text")] public string? Text { get; set; }
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("input")] public JsonElement? Input { get; set; }
    }

    private sealed class AnthropicToolUsage
    {
        [JsonPropertyName("input_tokens")] public int InputTokens { get; set; }
        [JsonPropertyName("output_tokens")] public int OutputTokens { get; set; }
    }
}
