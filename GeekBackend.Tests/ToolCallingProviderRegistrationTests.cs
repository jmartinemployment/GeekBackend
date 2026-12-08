using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Hosting;
using GeekAPI.Services.Workflow.Providers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GeekBackend.Tests;

/// <summary>
/// The providers the agents and the daily posts call tools through, as GeekAPI registers them: OpenAI and Anthropic are found by
/// <see cref="IContentProviderFactory.GetToolCalling"/> through the concurrency limit, and Groq, which calls no tools, is refused.
/// Until 8 Dec 2026 the limit's wrapper hid tool calling, so every agent's request was refused with "OpenAi does not call tools".
/// </summary>
public sealed class ToolCallingProviderRegistrationTests
{
    private static IContentProviderFactory Factory()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["LlmProviders:DefaultProvider"] = "OpenAi",
        }).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddWorkflow(configuration);
        var provider = services.BuildServiceProvider();
        return new ContentProviderFactory(provider, provider.GetRequiredService<IOptions<LlmProvidersOptions>>());
    }

    [Theory]
    [InlineData(LlmProviderType.OpenAi)]
    [InlineData(LlmProviderType.Anthropic)]
    public void OpenAi_and_Anthropic_are_found_as_tool_callers_behind_the_concurrency_limit(LlmProviderType type)
    {
        var factory = Factory();
        var tools = factory.GetToolCalling(type);
        Assert.Equal(type, tools.ProviderType);
        Assert.IsType<ConcurrencyLimitingToolCallingProvider>(tools);
        Assert.IsType<ConcurrencyLimitingToolCallingProvider>(factory.Get(type));
    }

    [Fact]
    public void Groq_calls_no_tools_and_is_refused_as_one()
    {
        var ex = Assert.Throws<ContentGenerationException>(() => Factory().GetToolCalling(LlmProviderType.Groq));
        Assert.Contains("does not call tools", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_tool_turn_goes_through_the_gate_to_the_provider()
    {
        var inner = new Turns();
        var wrapped = new ConcurrencyLimitingToolCallingProvider(inner, new LlmConcurrencyGate(1));
        var reply = await wrapped.CompleteTurnAsync(new ToolTurnRequest("system", [new ToolTurnUserMessage("hi")], [], RequireTool: false));
        Assert.Equal("done", reply.Text);
        Assert.Equal(1, inner.Calls);
    }

    private sealed class Turns : IContentGenerationProvider, IToolCallingProvider
    {
        public int Calls { get; private set; }

        public LlmProviderType ProviderType => LlmProviderType.Anthropic;

        public string ModelFor(ChatCompletionRequest request) => "test";

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new ToolTurnReply("done", [], "test", null, null, "stop"));
        }
    }
}
