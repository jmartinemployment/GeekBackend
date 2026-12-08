namespace GeekAPI.Services.Workflow.Providers;

/// <summary>
/// Global cap on concurrent LLM calls across every project pipeline and the editorial reviewer
/// model — separate from the per-project concurrency cap, since review passes stack additional
/// calls on top of generation. See standing policy in the v2 plan: a per-project cap alone
/// undercounts once review passes stack on top.
/// </summary>
public sealed class LlmConcurrencyGate : IDisposable
{
    private readonly SemaphoreSlim _semaphore;

    public LlmConcurrencyGate(int maxConcurrentCalls)
    {
        _semaphore = new SemaphoreSlim(maxConcurrentCalls, maxConcurrentCalls);
    }

    public async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default)
    {
        await _semaphore.WaitAsync(cancellationToken);
        try
        {
            return await action();
        }
        finally
        {
            _semaphore.Release();
        }
    }

    public void Dispose() => _semaphore.Dispose();
}

/// <summary>Wraps any <see cref="IContentGenerationProvider"/> so every call is gated by the global LLM concurrency limit.</summary>
public sealed class ConcurrencyLimitingContentGenerationProvider : IContentGenerationProvider
{
    private readonly IContentGenerationProvider _inner;
    private readonly LlmConcurrencyGate _gate;

    public ConcurrencyLimitingContentGenerationProvider(IContentGenerationProvider inner, LlmConcurrencyGate gate)
    {
        _inner = inner;
        _gate = gate;
    }

    public GeekAPI.Services.Workflow.Domain.Enums.LlmProviderType ProviderType => _inner.ProviderType;

    public string ModelFor(ChatCompletionRequest request) => _inner.ModelFor(request);

    public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default) =>
        _gate.RunAsync(() => _inner.CompleteAsync(request, cancellationToken), cancellationToken);
}

/// <summary>
/// Wraps a provider that also calls tools (OpenAI, Anthropic): its completions and its tool turns are gated by the same global limit,
/// and it is still the <see cref="IToolCallingProvider"/> it wraps, so <see cref="IContentProviderFactory.GetToolCalling"/> finds it.
/// Until 8 Dec 2026 OpenAI and Anthropic were wrapped in <see cref="ConcurrencyLimitingContentGenerationProvider"/>, which hid
/// <see cref="IToolCallingProvider"/>, so every agent's and every daily post's request was refused with "OpenAi does not call tools".
/// </summary>
public sealed class ConcurrencyLimitingToolCallingProvider : IContentGenerationProvider, IToolCallingProvider
{
    private readonly IContentGenerationProvider _inner;
    private readonly IToolCallingProvider _tools;
    private readonly LlmConcurrencyGate _gate;

    public ConcurrencyLimitingToolCallingProvider(IContentGenerationProvider inner, LlmConcurrencyGate gate)
    {
        _inner = inner;
        _tools = inner as IToolCallingProvider
            ?? throw new ArgumentException($"{inner.ProviderType} does not call tools; wrap it in {nameof(ConcurrencyLimitingContentGenerationProvider)}.", nameof(inner));
        _gate = gate;
    }

    public GeekAPI.Services.Workflow.Domain.Enums.LlmProviderType ProviderType => _inner.ProviderType;

    public string ModelFor(ChatCompletionRequest request) => _inner.ModelFor(request);

    public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default) =>
        _gate.RunAsync(() => _inner.CompleteAsync(request, cancellationToken), cancellationToken);

    public Task<ToolTurnReply> CompleteTurnAsync(ToolTurnRequest request, CancellationToken cancellationToken = default) =>
        _gate.RunAsync(() => _tools.CompleteTurnAsync(request, cancellationToken), cancellationToken);
}
