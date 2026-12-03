using GeekAPI.Services.Workflow.Domain.Enums;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// Which provider Geek-Social-v2's agents call: <c>REPURPOSING_AGENT_PROVIDER</c>, OpenAi or Anthropic (the two that call tools). The
/// model is that provider's own Writing model from the existing <c>LlmProviders__*</c> settings. Unset, every run is refused at its
/// start with <see cref="Unconfigured"/>, and GeekAPI's other work is untouched; set to anything else, the service does not start,
/// because a typo would otherwise read as "not configured".
/// </summary>
public sealed class RepurposingAgentSettings
{
    public const string ProviderVariable = "REPURPOSING_AGENT_PROVIDER";

    public LlmProviderType? Provider { get; }

    public string Unconfigured => $"Geek-Social-v2's agents have no provider; set {ProviderVariable} to OpenAi or Anthropic.";

    private RepurposingAgentSettings(LlmProviderType? provider) => Provider = provider;

    public static RepurposingAgentSettings From(Func<string, string?> readEnvironment)
    {
        var raw = readEnvironment(ProviderVariable)?.Trim();
        if (string.IsNullOrEmpty(raw)) return new RepurposingAgentSettings(null);
        if (Enum.TryParse<LlmProviderType>(raw, ignoreCase: true, out var provider) && provider is LlmProviderType.OpenAi or LlmProviderType.Anthropic)
            return new RepurposingAgentSettings(provider);
        throw new InvalidOperationException($"{ProviderVariable} is \"{raw}\"; it is OpenAi or Anthropic, the providers that call tools.");
    }
}
