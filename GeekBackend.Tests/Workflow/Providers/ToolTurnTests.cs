using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.Workflow.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace GeekBackend.Tests.Workflow.Providers;

/// <summary>
/// The tool turn on OpenAI and Anthropic: the conversation, the tools and the tool choice go out in each API's own shape, the calls
/// come back with their ids and arguments, and every reply that is not a whole answer raises instead of returning part of one.
/// </summary>
public class ToolTurnTests
{
    private sealed class Capture(HttpStatusCode status, string reply) : HttpMessageHandler
    {
        public JsonElement Sent { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).RootElement.Clone();
            return new HttpResponseMessage(status) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
        }
    }

    private static readonly LlmTool Measure = new("measure_post", "Counts a post's characters.",
        """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""");

    private static ToolTurnRequest Conversation(bool requireTool = true) => new(
        "You write LinkedIn posts.",
        [
            new ToolTurnUserMessage("Write the post."),
            new ToolTurnAssistantMessage("Measuring first.", [new LlmToolCall("call_1", "measure_post", """{"text":"Draft"}""")]),
            new ToolTurnResultMessage("call_1", "measure_post", "5 characters", IsError: false),
        ],
        [Measure],
        requireTool,
        MaxOutputTokens: 2000);

    private static (OpenAiProvider Provider, Capture Handler) OpenAi(string reply, HttpStatusCode status = HttpStatusCode.OK, string model = "gpt-4.1")
    {
        var handler = new Capture(status, reply);
        var options = Options.Create(new LlmProvidersOptions
        {
            OpenAi = { WritingApiKey = "k", Model = model, BaseUrl = "http://localhost/v1/chat/completions" },
        });
        return (new OpenAiProvider(new HttpClient(handler), options, NullLogger<OpenAiProvider>.Instance), handler);
    }

    private static (AnthropicProvider Provider, Capture Handler) Anthropic(string reply, HttpStatusCode status = HttpStatusCode.OK)
    {
        var handler = new Capture(status, reply);
        var options = Options.Create(new LlmProvidersOptions
        {
            Anthropic = { ApiKey = "k", Model = "claude-sonnet-5-5", BaseUrl = "http://localhost/v1/messages" },
        });
        return (new AnthropicProvider(new HttpClient(handler), options, NullLogger<AnthropicProvider>.Instance), handler);
    }

    // ----- OpenAI -----

    private const string OpenAiCall = """
        {"model":"gpt-4.1","choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":null,
          "tool_calls":[{"id":"call_2","type":"function","function":{"name":"measure_post","arguments":"{\"text\":\"Final\"}"}}]}}],
         "usage":{"prompt_tokens":120,"completion_tokens":30}}
        """;

    [Fact]
    public async Task OpenAi_sends_the_conversation_tools_and_a_required_choice_in_its_own_shape()
    {
        var (provider, handler) = OpenAi(OpenAiCall);

        await provider.CompleteTurnAsync(Conversation());

        var messages = handler.Sent.GetProperty("messages");
        Assert.Equal(["system", "user", "assistant", "tool"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        Assert.Equal("call_1", messages[2].GetProperty("tool_calls")[0].GetProperty("id").GetString());
        Assert.Equal("""{"text":"Draft"}""", messages[2].GetProperty("tool_calls")[0].GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("call_1", messages[3].GetProperty("tool_call_id").GetString());
        Assert.Equal("measure_post", handler.Sent.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
        Assert.Equal("required", handler.Sent.GetProperty("tool_choice").GetString());
        Assert.False(handler.Sent.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task OpenAi_returns_each_call_with_its_id_and_arguments()
    {
        var (provider, _) = OpenAi(OpenAiCall);

        var reply = await provider.CompleteTurnAsync(Conversation());

        var call = Assert.Single(reply.Calls);
        Assert.Equal(("call_2", "measure_post", """{"text":"Final"}"""), (call.Id, call.Name, call.ArgumentsJson));
        Assert.Equal((120, 30), (reply.PromptTokens, reply.CompletionTokens));
    }

    public static TheoryData<string> OpenAiIncompleteReplies => new()
    {
        """{"choices":[{"finish_reason":"length","message":{"role":"assistant","content":"Half a"}}]}""",
        """{"choices":[{"finish_reason":"content_filter","message":{"role":"assistant","content":null}}]}""",
        """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":null,"refusal":"I can't."}}]}""",
        // Required to call a tool, and answered in text.
        """{"choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"Here is the post."}}]}""",
        // A call to a tool it was not given.
        """{"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","tool_calls":[{"id":"c","type":"function","function":{"name":"delete_everything","arguments":"{}"}}]}}]}""",
        """{"choices":[]}""",
        "not json",
    };

    [Theory]
    [MemberData(nameof(OpenAiIncompleteReplies))]
    public async Task OpenAi_raises_on_every_reply_that_is_not_a_whole_answer(string reply)
    {
        var (provider, _) = OpenAi(reply);

        await Assert.ThrowsAsync<ContentGenerationException>(() => provider.CompleteTurnAsync(Conversation()));
    }

    [Fact]
    public async Task OpenAi_never_sends_to_a_model_whose_limit_is_not_listed()
    {
        var (provider, handler) = OpenAi(OpenAiCall, model: "gpt-unlisted-9");

        await Assert.ThrowsAsync<ContentGenerationException>(() => provider.CompleteTurnAsync(Conversation()));
        Assert.Equal(JsonValueKind.Undefined, handler.Sent.ValueKind);
    }

    [Fact]
    public async Task OpenAi_says_its_own_error_message_and_not_the_body()
    {
        var (provider, _) = OpenAi("""{"error":{"message":"Invalid schema for function"}}""", HttpStatusCode.BadRequest);

        var refused = await Assert.ThrowsAsync<ContentGenerationException>(() => provider.CompleteTurnAsync(Conversation()));

        Assert.Contains("Invalid schema for function", refused.Message, StringComparison.Ordinal);
    }

    // ----- Anthropic -----

    private const string AnthropicCall = """
        {"model":"claude-sonnet-5-5","stop_reason":"tool_use","usage":{"input_tokens":200,"output_tokens":40},
         "content":[{"type":"text","text":"Checking length."},{"type":"tool_use","id":"toolu_2","name":"measure_post","input":{"text":"Final"}}]}
        """;

    [Fact]
    public async Task Anthropic_sends_system_on_top_and_tool_results_as_user_blocks()
    {
        var (provider, handler) = Anthropic(AnthropicCall);

        await provider.CompleteTurnAsync(Conversation());

        Assert.Equal("You write LinkedIn posts.", handler.Sent.GetProperty("system").GetString());
        var messages = handler.Sent.GetProperty("messages");
        Assert.Equal(["user", "assistant", "user"], messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()));
        var use = messages[1].GetProperty("content")[1];
        Assert.Equal(("tool_use", "call_1", "Draft"), (use.GetProperty("type").GetString(), use.GetProperty("id").GetString(), use.GetProperty("input").GetProperty("text").GetString()));
        var result = messages[2].GetProperty("content")[0];
        Assert.Equal(("tool_result", "call_1", false), (result.GetProperty("type").GetString(), result.GetProperty("tool_use_id").GetString(), result.GetProperty("is_error").GetBoolean()));
        Assert.Equal("any", handler.Sent.GetProperty("tool_choice").GetProperty("type").GetString());
        Assert.Equal("measure_post", handler.Sent.GetProperty("tools")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Anthropic_puts_the_results_of_one_turn_in_one_user_message()
    {
        var (provider, handler) = Anthropic(AnthropicCall);
        var two = new ToolTurnRequest("s",
            [
                new ToolTurnUserMessage("Go."),
                new ToolTurnAssistantMessage(null, [new LlmToolCall("a", "measure_post", "{}"), new LlmToolCall("b", "measure_post", "{}")]),
                new ToolTurnResultMessage("a", "measure_post", "1", false),
                new ToolTurnResultMessage("b", "measure_post", "refused", true),
            ],
            [Measure], RequireTool: false);

        await provider.CompleteTurnAsync(two);

        var last = handler.Sent.GetProperty("messages")[2].GetProperty("content");
        Assert.Equal(2, last.GetArrayLength());
        Assert.True(last[1].GetProperty("is_error").GetBoolean());
        Assert.Equal("auto", handler.Sent.GetProperty("tool_choice").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Anthropic_returns_the_text_and_each_call_with_its_exact_input()
    {
        var (provider, _) = Anthropic(AnthropicCall);

        var reply = await provider.CompleteTurnAsync(Conversation());

        Assert.Equal("Checking length.", reply.Text);
        var call = Assert.Single(reply.Calls);
        Assert.Equal(("toolu_2", "measure_post"), (call.Id, call.Name));
        Assert.Equal("Final", JsonDocument.Parse(call.ArgumentsJson).RootElement.GetProperty("text").GetString());
    }

    public static TheoryData<string> AnthropicIncompleteReplies => new()
    {
        """{"stop_reason":"max_tokens","content":[{"type":"tool_use","id":"t","name":"measure_post","input":{"text":"Hal"}}]}""",
        """{"stop_reason":"refusal","content":[]}""",
        """{"stop_reason":"end_turn","content":[{"type":"text","text":"Here is the post."}]}""",
        """{"stop_reason":"end_turn","content":[]}""",
        """{"stop_reason":"tool_use","content":[{"type":"tool_use","id":"t","name":"delete_everything","input":{}}]}""",
    };

    [Theory]
    [MemberData(nameof(AnthropicIncompleteReplies))]
    public async Task Anthropic_raises_on_every_reply_that_is_not_a_whole_answer(string reply)
    {
        var (provider, _) = Anthropic(reply);

        await Assert.ThrowsAsync<ContentGenerationException>(() => provider.CompleteTurnAsync(Conversation()));
    }

    // ----- Both -----

    [Fact]
    public async Task A_tool_named_twice_is_refused_before_anything_is_sent()
    {
        var (provider, handler) = OpenAi(OpenAiCall);

        await Assert.ThrowsAsync<ContentGenerationException>(() => provider.CompleteTurnAsync(Conversation() with { Tools = [Measure, Measure] }));
        Assert.Equal(JsonValueKind.Undefined, handler.Sent.ValueKind);
    }
}
