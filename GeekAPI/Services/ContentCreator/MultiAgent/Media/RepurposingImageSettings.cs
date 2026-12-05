namespace GeekAPI.Services.ContentCreator.MultiAgent.Media;

/// <summary>
/// Which of the Image Generator's providers makes a run's pictures: <c>REPURPOSING_IMAGE_PROVIDER</c>, one of its ids (openai,
/// google-imagen, ideogram). Every call names it, so the Image Generator never asks a provider it was not told to (Jeff, 4 Dec 2026: "I
/// only have $ on OpenAI the default"). Unset, a run with graphics is refused at its start with <see cref="Unconfigured"/> and every
/// other run is untouched; set to anything else, the service does not start, because a typo would otherwise read as "not configured".
/// </summary>
public sealed class RepurposingImageSettings
{
    public const string ProviderVariable = "REPURPOSING_IMAGE_PROVIDER";

    /// <summary>The Image Generator's provider ids (image-generator <c>src/lib/providers</c>).</summary>
    public static readonly IReadOnlyList<string> Providers = ["openai", "google-imagen", "ideogram"];

    public string? Provider { get; }

    public string Unconfigured => $"Graphics have no image provider; set {ProviderVariable} to openai. Untick Graphic to start the run without one.";

    private RepurposingImageSettings(string? provider) => Provider = provider;

    public static RepurposingImageSettings From(Func<string, string?> readEnvironment)
    {
        var raw = readEnvironment(ProviderVariable)?.Trim();
        if (string.IsNullOrEmpty(raw)) return new RepurposingImageSettings(null);
        if (Providers.Contains(raw, StringComparer.Ordinal)) return new RepurposingImageSettings(raw);
        throw new InvalidOperationException($"{ProviderVariable} is \"{raw}\"; it is one of the Image Generator's providers: {string.Join(", ", Providers)}.");
    }
}
