using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace GeekAPI.Services.Workflow.Providers;

/// <summary>
/// OpenAI's tool turn (Chat Completions with <c>tools</c>), beside <see cref="CompleteAsync"/>. The same key, model and limit rules
/// as every other OpenAI request: a model whose limit is not listed is never sent to. A refusal, a reply cut at the output limit, a
/// filtered reply, or one with neither text nor a call raises; nothing partial is returned. Logs carry the status and OpenAI's own
/// error message, never a request or reply body, which hold a tenant's text.
/// </summary>
public partial class OpenAiProvider : IToolCallingProvider
{
    private const string Provider = "OpenAI";

    public async Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default)
    {
        ToolTurnChecks.RequireSendable(request, Provider);

        var apiKey = _options.ResolveApiKey(request.TaskClass);
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ContentGenerationException(
                $"OpenAI API key for {request.TaskClass} is not configured. Set {OpenAiOptions.KeyVariableFor(request.TaskClass)}.");
        }

        var model = ProviderModelGuard.Require(
            ModelFor(new ChatCompletionRequest([], Model: request.Model, TaskClass: request.TaskClass)),
            $"LlmProviders__OpenAi__Model (or the {request.TaskClass} override)");
        if (OpenAiModelLimits.RequestTokensFor(model) is null)
            throw new ContentGenerationException(OpenAiModelLimits.Refusal(model));

        var reasoning = IsReasoningModel(model);
        var payload = new OpenAiToolRequest
        {
            Model = model,
            Messages = MessagesOf(request),
            Tools = request.Tools.Select(tool => new OpenAiToolSpec
            {
                Function = new OpenAiFunctionSpec
                {
                    Name = tool.Name,
                    Description = tool.Description,
                    Parameters = JsonNode.Parse(tool.InputSchemaJson),
                },
            }).ToList(),
            ToolChoice = request.Tools.Count == 0 ? null : request.RequireTool ? "required" : "auto",
            MaxTokens = reasoning ? null : request.MaxOutputTokens,
            MaxCompletionTokens = reasoning ? request.MaxOutputTokens : null,
        };
        if (payload.Tools.Count == 0) payload.Tools = null;

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _options.BaseUrl)
        {
            Content = JsonContent.Create(payload, options: JsonOptions),
        };
        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(httpRequest, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new ContentGenerationException("Could not reach the OpenAI API.", ex);
        }
        catch (OperationCanceledException ex) when (OpenAiCompatibleOutcome.IsTimeout(ex, cancellationToken))
        {
            throw new ContentGenerationException($"OpenAI did not answer within {_options.TimeoutSeconds} seconds.", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var said = ErrorMessageOf(body);
                _logger.LogError("OpenAI tool turn returned {Status}: {Error}", (int)response.StatusCode, said);
                throw new ContentGenerationException($"OpenAI request failed ({(int)response.StatusCode}): {said}");
            }

            OpenAiToolResponse parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<OpenAiToolResponse>(body, JsonOptions)
                    ?? throw new ContentGenerationException("OpenAI returned an empty response.");
            }
            catch (JsonException ex)
            {
                throw new ContentGenerationException("OpenAI returned a response that did not parse.", ex);
            }

            var choice = parsed.Choices.FirstOrDefault() ?? throw new ContentGenerationException("OpenAI response contained no choices.");
            var finish = choice.FinishReason;
            if (!string.IsNullOrWhiteSpace(choice.Message.Refusal))
                throw new ContentGenerationException($"OpenAI refused the request: {choice.Message.Refusal}") { FinishReason = finish };
            if (string.Equals(finish, "length", StringComparison.OrdinalIgnoreCase))
                throw new ContentGenerationException($"OpenAI stopped at the output limit of {request.MaxOutputTokens} tokens before finishing; the turn is incomplete.")
                {
                    FinishReason = finish,
                    PartialResponse = choice.Message.Content,
                };
            if (string.Equals(finish, "content_filter", StringComparison.OrdinalIgnoreCase))
                throw new ContentGenerationException("OpenAI filtered the response (finish_reason content_filter).") { FinishReason = finish };

            var calls = (choice.Message.ToolCalls ?? [])
                .Select(call => new LlmToolCall(call.Id, call.Function.Name, string.IsNullOrWhiteSpace(call.Function.Arguments) ? "{}" : call.Function.Arguments))
                .ToList();

            _logger.LogInformation(
                "OpenAI tool turn: promptTokens={PromptTokens} completionTokens={CompletionTokens} calls={Calls} finish={Finish}",
                parsed.Usage?.PromptTokens, parsed.Usage?.CompletionTokens, calls.Count, finish);

            return ToolTurnChecks.RequireAnswer(request, new ToolTurnReply(
                choice.Message.Content, calls, parsed.Model ?? model, parsed.Usage?.PromptTokens, parsed.Usage?.CompletionTokens, finish), Provider);
        }
    }

    private static List<OpenAiToolMessage> MessagesOf(ToolTurnRequest request)
    {
        var messages = new List<OpenAiToolMessage>();
        if (!string.IsNullOrWhiteSpace(request.System)) messages.Add(new OpenAiToolMessage { Role = "system", Content = request.System });
        foreach (var message in request.Messages)
        {
            messages.Add(message switch
            {
                ToolTurnUserMessage user => new OpenAiToolMessage { Role = "user", Content = user.Text },
                ToolTurnAssistantMessage assistant => new OpenAiToolMessage
                {
                    Role = "assistant",
                    Content = assistant.Text,
                    ToolCalls = assistant.Calls.Count == 0
                        ? null
                        : assistant.Calls.Select(call => new OpenAiToolCallSpec
                        {
                            Id = call.Id,
                            Function = new OpenAiFunctionCallSpec { Name = call.Name, Arguments = call.ArgumentsJson },
                        }).ToList(),
                },
                ToolTurnResultMessage result => new OpenAiToolMessage
                {
                    Role = "tool",
                    ToolCallId = result.CallId,
                    Content = result.IsError ? "ERROR: " + result.Content : result.Content,
                },
                _ => throw new ContentGenerationException($"OpenAI: a {message.GetType().Name} cannot be sent."),
            });
        }
        return messages;
    }

    /// <summary>OpenAI's own <c>error.message</c>, or the status alone when the body is not its error shape.</summary>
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

    private sealed class OpenAiToolRequest
    {
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("messages")] public List<OpenAiToolMessage> Messages { get; set; } = new();
        [JsonPropertyName("tools")] public List<OpenAiToolSpec>? Tools { get; set; }
        [JsonPropertyName("tool_choice")] public string? ToolChoice { get; set; }
        [JsonPropertyName("max_tokens")] public int? MaxTokens { get; set; }
        [JsonPropertyName("max_completion_tokens")] public int? MaxCompletionTokens { get; set; }
    }

    private sealed class OpenAiToolMessage
    {
        [JsonPropertyName("role")] public string Role { get; set; } = "";
        [JsonPropertyName("content")] public string? Content { get; set; }
        [JsonPropertyName("refusal")] public string? Refusal { get; set; }
        [JsonPropertyName("tool_calls")] public List<OpenAiToolCallSpec>? ToolCalls { get; set; }
        [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; set; }
    }

    private sealed class OpenAiToolSpec
    {
        [JsonPropertyName("type")] public string Type { get; set; } = "function";
        [JsonPropertyName("function")] public OpenAiFunctionSpec Function { get; set; } = new();
    }

    private sealed class OpenAiFunctionSpec
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("description")] public string? Description { get; set; }
        [JsonPropertyName("parameters")] public JsonNode? Parameters { get; set; }
    }

    private sealed class OpenAiToolCallSpec
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "function";
        [JsonPropertyName("function")] public OpenAiFunctionCallSpec Function { get; set; } = new();
    }

    private sealed class OpenAiFunctionCallSpec
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("arguments")] public string? Arguments { get; set; }
    }

    private sealed class OpenAiToolResponse
    {
        [JsonPropertyName("model")] public string? Model { get; set; }
        [JsonPropertyName("choices")] public List<OpenAiToolChoice> Choices { get; set; } = new();
        [JsonPropertyName("usage")] public OpenAiUsage? Usage { get; set; }
    }

    private sealed class OpenAiToolChoice
    {
        [JsonPropertyName("message")] public OpenAiToolMessage Message { get; set; } = new();
        [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
    }
}
