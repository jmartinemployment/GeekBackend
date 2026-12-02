using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using GeekAPI.Services.Workflow.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.Workflow.Providers;

/// <summary>Talks to the OpenAI Chat Completions API (https://api.openai.com/v1/chat/completions).</summary>
public partial class OpenAiProvider : IContentGenerationProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly HttpClient _httpClient;
    private readonly OpenAiOptions _options;
    private readonly ILogger<OpenAiProvider> _logger;

    public LlmProviderType ProviderType => LlmProviderType.OpenAi;

    public OpenAiProvider(HttpClient httpClient, IOptions<LlmProvidersOptions> options, ILogger<OpenAiProvider> logger)
    {
        _httpClient = httpClient;
        _options = options.Value.OpenAi;
        _httpClient.Timeout = TimeSpan.FromSeconds(_options.TimeoutSeconds);
        _logger = logger;
    }

    public string ModelFor(ChatCompletionRequest request) => _options.ModelFor(request);

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default)
    {
        var apiKey = _options.ResolveApiKey(request.TaskClass);

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new ContentGenerationException(
                $"OpenAI API key for {request.TaskClass} is not configured. Set {OpenAiOptions.KeyVariableFor(request.TaskClass)}. "
                + "Each use has its own key and there is no shared key to fall back to.");
        }

        var model = ProviderModelGuard.Require(
            ModelFor(request),
            $"LlmProviders__OpenAi__Model (or the {request.TaskClass} override)");

        // A model whose limit is not known is not sent to. Checked here, where every request to OpenAI
        // passes, so it is enforced and not only asked of the callers that count their requests.
        if (OpenAiModelLimits.RequestTokensFor(model) is null)
        {
            throw new ContentGenerationException(OpenAiModelLimits.Refusal(model));
        }

        // What was actually sent, when asked for. There has been no way to see the assembled prompt,
        // so every question about grounding -- did the site content arrive, did the partner evidence,
        // is the publisher block there at all -- could only be answered by reading code and inferring.
        // That is how the site grounding returned null on every create for weeks without anyone
        // being able to tell. Off by default: these run to tens of thousands of characters.
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var message in request.Messages)
            {
                _logger.LogDebug(
                    "LLM {Model} [{TaskClass}] {Role}:{NewLine}{Content}",
                    model, request.TaskClass, message.RoleString, Environment.NewLine, message.Content);
            }
        }
        var reasoning = IsReasoningModel(model);
        var payload = new OpenAiCompatibleRequest
        {
            Model = model,
            Messages = request.Messages.Select(m => new OpenAiCompatibleMessage(m.RoleString, m.Content)).ToList(),
            Temperature = reasoning ? null : request.Temperature,
            MaxTokens = reasoning ? null : request.MaxOutputTokens,
            MaxCompletionTokens = reasoning ? request.MaxOutputTokens : null,
            ResponseFormat = request.JsonSchema is null
                ? null
                : new OpenAiResponseFormat
                {
                    JsonSchema = new OpenAiJsonSchemaSpec
                    {
                        Name = request.JsonSchemaName ?? "response",
                        Strict = true,
                        Schema = System.Text.Json.Nodes.JsonNode.Parse(request.JsonSchema),
                    },
                },
        };

        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _options.BaseUrl)
        {
            Content = JsonContent.Create(payload, options: JsonOptions)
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
            throw new ContentGenerationException(
                $"OpenAI did not answer within {_options.TimeoutSeconds} seconds.", ex);
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("OpenAI returned {Status}: {Body}", response.StatusCode, body);
            throw new ContentGenerationException($"OpenAI request failed ({(int)response.StatusCode}): {body}");
        }

        var parsed = JsonSerializer.Deserialize<OpenAiCompatibleResponse>(body, JsonOptions)
            ?? throw new ContentGenerationException("OpenAI returned an empty/unparseable response.");

        var choice = parsed.Choices.FirstOrDefault()
            ?? throw new ContentGenerationException("OpenAI response contained no choices.");

        var cachedTokens = parsed.Usage?.PromptTokensDetails?.CachedTokens;
        _logger.LogInformation(
            "OpenAI usage: promptTokens={PromptTokens} cachedTokens={CachedTokens} completionTokens={CompletionTokens}",
            parsed.Usage?.PromptTokens, cachedTokens, parsed.Usage?.CompletionTokens);

        var content = OpenAiCompatibleOutcome.RequireUsableContent(choice, "OpenAI", request.MaxOutputTokens);

        return new ChatCompletionResult(
            Content: content,
            ModelUsed: parsed.Model ?? model,
            PromptTokens: parsed.Usage?.PromptTokens,
            CompletionTokens: parsed.Usage?.CompletionTokens,
            CachedTokens: cachedTokens,
            FinishReason: choice.FinishReason,
            RateLimit: RateLimitOf(response));
    }

    /// <summary>
    /// The account's allowance as OpenAI stated it on this reply, or null when the reply carried none
    /// of the three headers.
    /// </summary>
    internal static LlmRateLimit? RateLimitOf(HttpResponseMessage response)
    {
        var limit = Header(response, "x-ratelimit-limit-tokens");
        var remaining = Header(response, "x-ratelimit-remaining-tokens");
        var reset = Header(response, "x-ratelimit-reset-tokens");
        if (limit is null && remaining is null && reset is null) return null;

        return new LlmRateLimit(
            long.TryParse(limit, out var limitTokens) ? limitTokens : null,
            long.TryParse(remaining, out var remainingTokens) ? remainingTokens : null,
            reset);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    /// <summary>o1/o3/o4-family models reject custom temperature and want max_completion_tokens.</summary>
    internal static bool IsReasoningModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return false;
        var m = model.Trim().ToLowerInvariant();
        return m.StartsWith("o1", StringComparison.Ordinal)
               || m.StartsWith("o3", StringComparison.Ordinal)
               || m.StartsWith("o4", StringComparison.Ordinal);
    }
}
