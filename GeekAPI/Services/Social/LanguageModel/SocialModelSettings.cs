using GeekAPI.Services.Workflow.Domain.Enums;
using GeekApplication.Models.Social;

namespace GeekAPI.Services.Social.LanguageModel;

/// <summary>
/// Which AI provider GeekSocial calls, and that provider's key, model and address, read once from
/// GeekAPI's environment when the service starts.
/// </summary>
/// <remarks>
/// <para>
/// GeekSocial reads its provider from <see cref="ProviderVariable"/> and its model from
/// <see cref="ModelVariableName"/>. Neither falls back to Content Creator or Receptionist settings. An
/// unset provider registers <see cref="UnconfiguredSocialModelClient"/>, so every GeekSocial model call
/// fails not_configured and nothing is sent, while the rest of GeekAPI runs. A value that names no provider
/// throws when the service starts: a typo must not quietly call nothing, or the wrong company.
/// </para>
/// <para>
/// The provider key comes from its <c>LlmProviders__{Section}__ApiKey</c> setting; the model comes only
/// from <see cref="ModelVariableName"/>. A missing key or model fails each call not_configured and names
/// the missing setting. Anthropic's key falls back to <see cref="AnthropicKeyVariable"/>.
/// </para>
/// </remarks>
public sealed class SocialModelSettings
{
    public const string ProviderVariable = "LlmProviders__GeekSocial__Provider";
    public const string ModelVariableName = "LlmProviders__GeekSocial__Model";

    /// <summary>
    /// The provider setting shared with Content Creator. GeekSocial does not read it. The receptionist does, through
    /// <see cref="From(Func{string, string?}, string?, bool)"/> with <c>sharedDefaults</c> set, so changing GeekSocial's provider
    /// or model never changes the receptionist's.
    /// </summary>
    public const string SharedProviderVariable = "LlmProviders__DefaultProvider";
    public const string AnthropicKeyVariable = "ANTHROPIC_API_KEY";
    private const int DefaultTimeoutSeconds = 120;
    private const string DefaultAnthropicVersion = "2023-06-01";

    private SocialModelSettings()
    {
    }

    /// <summary>One of <see cref="SocialModelProviders.All"/>, or null when <see cref="ProviderVariable"/> is not set.</summary>
    public string? Provider { get; private init; }

    public string ApiKey { get; private init; } = string.Empty;
    public string Model { get; private init; } = string.Empty;
    public string BaseUrl { get; private init; } = string.Empty;
    public int TimeoutSeconds { get; private init; } = DefaultTimeoutSeconds;
    public string AnthropicVersion { get; private init; } = DefaultAnthropicVersion;

    /// <summary>Set when a caller has a key of its own instead of the provider-wide one (the receptionist's <c>receptionist</c>).</summary>
    private string? KeyVariableOverride { get; init; }

    /// <summary>The setting that holds the key, named in a not_configured message.</summary>
    public string KeyVariable => KeyVariableOverride
        ?? (Provider is null ? ProviderVariable : $"LlmProviders__{SocialModelProviders.SettingsSection(Provider)}__ApiKey");

    /// <summary>Set when the settings were read from the shared provider and model settings instead of GeekSocial's own.</summary>
    private bool SharedDefaults { get; init; }

    /// <summary>The setting that holds the model, named in a not_configured message.</summary>
    public string ModelVariable => SharedDefaults && Provider is not null
        ? $"LlmProviders__{SocialModelProviders.SettingsSection(Provider)}__Model"
        : SharedDefaults ? SharedProviderVariable : ModelVariableName;

    public static SocialModelSettings FromEnvironment() => From(Environment.GetEnvironmentVariable);

    /// <summary>Reads the settings through <paramref name="read"/>, so a test supplies values without touching the environment.</summary>
    public static SocialModelSettings From(Func<string, string?> read) => From(read, keyVariable: null);

    /// <summary>
    /// As <see cref="From(Func{string, string?})"/>, but the key is read from <paramref name="keyVariable"/> alone when one is given:
    /// that use has a key of its own, so neither the provider-wide key nor <see cref="AnthropicKeyVariable"/> stands in for it.
    /// </summary>
    public static SocialModelSettings From(Func<string, string?> read, string? keyVariable) => From(read, keyVariable, sharedDefaults: false);

    /// <summary>
    /// As above, and when <paramref name="sharedDefaults"/> is true the provider is read from <see cref="SharedProviderVariable"/> and the model from
    /// that provider's own <c>LlmProviders__{Section}__Model</c>, which is what the receptionist uses. GeekSocial passes false and reads only its own settings.
    /// </summary>
    public static SocialModelSettings From(Func<string, string?> read, string? keyVariable, bool sharedDefaults)
    {
        ArgumentNullException.ThrowIfNull(read);

        var providerVariable = sharedDefaults ? SharedProviderVariable : ProviderVariable;
        var raw = read(providerVariable);
        if (string.IsNullOrWhiteSpace(raw))
            return new SocialModelSettings();

        var provider = ParseProvider(raw)
            ?? throw new InvalidOperationException(
                $"{providerVariable} is '{raw.Trim()}', which is not an AI provider GeekSocial can call. Use one of: {string.Join(", ", SocialModelProviders.All)} (any case).");

        var section = SocialModelProviders.SettingsSection(provider);
        string Setting(string name) => read($"LlmProviders__{section}__{name}")?.Trim() ?? string.Empty;

        var key = keyVariable is null ? Setting("ApiKey") : read(keyVariable)?.Trim() ?? string.Empty;
        if (keyVariable is null && key.Length == 0 && provider == SocialModelProviders.Anthropic)
            key = read(AnthropicKeyVariable)?.Trim() ?? string.Empty;

        var timeoutText = Setting("TimeoutSeconds");
        var timeout = DefaultTimeoutSeconds;
        if (timeoutText.Length > 0 && (!int.TryParse(timeoutText, out timeout) || timeout <= 0))
        {
            throw new InvalidOperationException(
                $"LlmProviders__{section}__TimeoutSeconds is '{timeoutText}', which is not a positive whole number of seconds.");
        }

        var baseUrl = Setting("BaseUrl");
        var version = Setting("AnthropicVersion");
        return new SocialModelSettings
        {
            Provider = provider,
            KeyVariableOverride = keyVariable,
            ApiKey = key,
            Model = sharedDefaults ? Setting("Model") : read(ModelVariableName)?.Trim() ?? string.Empty,
            SharedDefaults = sharedDefaults,
            BaseUrl = baseUrl.Length > 0 ? baseUrl : DefaultBaseUrl(provider),
            TimeoutSeconds = timeout,
            AnthropicVersion = version.Length > 0 ? version : DefaultAnthropicVersion,
        };
    }

    /// <summary>
    /// The provider values accepted by GeekSocial. The legacy enum spellings and numeric values remain
    /// accepted for compatibility; Gemini and Perplexity are GeekSocial's additional providers.
    /// </summary>
    private static string? ParseProvider(string raw)
    {
        if (Enum.TryParse<LlmProviderType>(raw.Trim(), ignoreCase: true, out var shared) && Enum.IsDefined(shared))
        {
            return shared switch
            {
                LlmProviderType.OpenAi => SocialModelProviders.OpenAi,
                LlmProviderType.Anthropic => SocialModelProviders.Anthropic,
                LlmProviderType.Groq => SocialModelProviders.Groq,
                _ => throw new InvalidOperationException($"Content Creator's provider '{shared}' has no GeekSocial client."),
            };
        }

        return SocialModelProviders.Parse(raw);
    }

    /// <summary>
    /// Each provider's own address. Gemini's is the models collection: the client adds
    /// <c>/{model}:generateContent</c>. Perplexity's is the Agent API, which replaced its Sonar chat
    /// completions on 2026-09-27.
    /// </summary>
    private static string DefaultBaseUrl(string provider) => provider switch
    {
        SocialModelProviders.Anthropic => "https://api.anthropic.com/v1/messages",
        SocialModelProviders.OpenAi => "https://api.openai.com/v1/chat/completions",
        SocialModelProviders.Groq => "https://api.groq.com/openai/v1/chat/completions",
        SocialModelProviders.Gemini => "https://generativelanguage.googleapis.com/v1beta/models",
        SocialModelProviders.Perplexity => "https://api.perplexity.ai/v1/agent",
        _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, "Not an AI provider GeekSocial knows."),
    };
}
