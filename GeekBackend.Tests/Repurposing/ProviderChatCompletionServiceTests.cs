using System.ComponentModel;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Providers;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Semantic Kernel over the one provider path: the kernel's functions go out as tools with their own schemas, the model's calls
/// come back as function calls that nothing invokes, and a conversation with calls and results (refusals as errors) goes back intact.
/// </summary>
public class ProviderChatCompletionServiceTests
{
    private sealed class FakeProvider(ToolTurnReply reply) : IToolCallingProvider
    {
        public ToolTurnRequest? Last { get; private set; }
        public LlmProviderType ProviderType => LlmProviderType.OpenAi;

        public Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default)
        {
            Last = request;
            return Task.FromResult(reply);
        }
    }

    public sealed class ChannelPlugin
    {
        public int Measured { get; private set; }

        [KernelFunction("measure_post"), Description("Counts a post's characters.")]
        public int MeasurePost([Description("The post's text.")] string text)
        {
            Measured++;
            return text.Length;
        }
    }

    private static readonly ToolTurnReply OneCall = new(null, [new LlmToolCall("call_1", "channel-measure_post", """{"text":"Draft"}""")], "gpt-4.1", 10, 5, "tool_calls");

    private static (Kernel Kernel, ChannelPlugin Plugin) KernelWithChannel()
    {
        var plugin = new ChannelPlugin();
        var kernel = new Kernel();
        kernel.Plugins.AddFromObject(plugin, "channel");
        return (kernel, plugin);
    }

    private static ChatHistory History()
    {
        var history = new ChatHistory("You write LinkedIn posts.");
        history.AddUserMessage("Write the post.");
        return history;
    }

    [Fact]
    public async Task The_kernels_functions_go_out_as_tools_with_their_own_schemas()
    {
        var (kernel, _) = KernelWithChannel();
        var provider = new FakeProvider(OneCall);
        var service = new ProviderChatCompletionService(provider);

        await service.GetChatMessageContentsAsync(History(),
            new RepurposingExecutionSettings { FunctionChoiceBehavior = FunctionChoiceBehavior.Required(autoInvoke: false), MaxOutputTokens = 1500 }, kernel);

        var request = provider.Last!;
        Assert.Equal("You write LinkedIn posts.", request.System);
        Assert.True(request.RequireTool);
        Assert.Equal(1500, request.MaxOutputTokens);
        var tool = Assert.Single(request.Tools);
        Assert.Equal("channel-measure_post", tool.Name);
        var schema = JsonDocument.Parse(tool.InputSchemaJson).RootElement;
        Assert.Equal("string", schema.GetProperty("properties").GetProperty("text").GetProperty("type").GetString());
        Assert.Equal("text", schema.GetProperty("required")[0].GetString());
    }

    [Fact]
    public async Task A_call_comes_back_as_a_function_call_and_nothing_invokes_it()
    {
        var (kernel, plugin) = KernelWithChannel();
        var service = new ProviderChatCompletionService(new FakeProvider(OneCall));

        var reply = Assert.Single(await service.GetChatMessageContentsAsync(History(),
            new RepurposingExecutionSettings { FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(autoInvoke: false) }, kernel));

        var call = Assert.Single(reply.Items.OfType<FunctionCallContent>());
        Assert.Equal(("channel", "measure_post", "call_1", "Draft"), (call.PluginName, call.FunctionName, call.Id, call.Arguments!["text"]));
        Assert.Equal(0, plugin.Measured);
        Assert.Equal(10, reply.Metadata![ProviderChatCompletionService.PromptTokensKey]);

        // The runner invokes it; the function receives the model's arguments.
        var result = await call.InvokeAsync(kernel);
        Assert.Equal(5, result.Result);
    }

    [Fact]
    public async Task Auto_invoke_is_refused_because_the_runner_invokes()
    {
        var (kernel, _) = KernelWithChannel();
        var service = new ProviderChatCompletionService(new FakeProvider(OneCall));

        await Assert.ThrowsAsync<ContentGenerationException>(() => service.GetChatMessageContentsAsync(History(),
            new RepurposingExecutionSettings { FunctionChoiceBehavior = FunctionChoiceBehavior.Auto() }, kernel));
    }

    [Fact]
    public async Task No_behaviour_offers_no_tools()
    {
        var provider = new FakeProvider(new ToolTurnReply("Done.", [], "gpt-4.1", 1, 1, "stop"));
        var service = new ProviderChatCompletionService(provider);

        var reply = Assert.Single(await service.GetChatMessageContentsAsync(History(), new RepurposingExecutionSettings()));

        Assert.Empty(provider.Last!.Tools);
        Assert.False(provider.Last.RequireTool);
        Assert.Equal("Done.", reply.Content);
    }

    [Fact]
    public async Task Calls_and_results_go_back_intact_with_a_refusal_as_an_error()
    {
        var (kernel, _) = KernelWithChannel();
        var provider = new FakeProvider(OneCall);
        var service = new ProviderChatCompletionService(provider);
        var history = History();
        var first = new FunctionCallContent("measure_post", "channel", "call_1", new KernelArguments { ["text"] = "Draft" });
        var second = new FunctionCallContent("measure_post", "channel", "call_2", new KernelArguments { ["text"] = "Other" });
        history.Add(new ChatMessageContent(AuthorRole.Assistant, [new TextContent("Measuring."), first, second]));
        history.Add(new FunctionResultContent(first, 5).ToChatMessage());
        history.Add(new FunctionResultContent(second, new ToolRefusal("Not this workflow's text.")).ToChatMessage());

        await service.GetChatMessageContentsAsync(history,
            new RepurposingExecutionSettings { FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(autoInvoke: false) }, kernel);

        var sent = provider.Last!.Messages;
        var assistant = Assert.IsType<ToolTurnAssistantMessage>(sent[1]);
        Assert.Equal("Measuring.", assistant.Text);
        Assert.Equal(["call_1", "call_2"], assistant.Calls.Select(c => c.Id));
        Assert.Equal("channel-measure_post", assistant.Calls[0].Name);
        Assert.Equal("Draft", JsonDocument.Parse(assistant.Calls[0].ArgumentsJson).RootElement.GetProperty("text").GetString());
        var ok = Assert.IsType<ToolTurnResultMessage>(sent[2]);
        var refused = Assert.IsType<ToolTurnResultMessage>(sent[3]);
        Assert.Equal(("call_1", "5", false), (ok.CallId, ok.Content, ok.IsError));
        Assert.Equal(("call_2", "Not this workflow's text.", true), (refused.CallId, refused.Content, refused.IsError));
    }

    [Fact]
    public async Task Arguments_that_are_not_a_json_object_are_refused()
    {
        var (kernel, _) = KernelWithChannel();
        var service = new ProviderChatCompletionService(new FakeProvider(
            new ToolTurnReply(null, [new LlmToolCall("c", "channel-measure_post", "[1,2]")], "gpt-4.1", 1, 1, "tool_calls")));

        await Assert.ThrowsAsync<ContentGenerationException>(() => service.GetChatMessageContentsAsync(History(),
            new RepurposingExecutionSettings { FunctionChoiceBehavior = FunctionChoiceBehavior.Auto(autoInvoke: false) }, kernel));
    }
}
