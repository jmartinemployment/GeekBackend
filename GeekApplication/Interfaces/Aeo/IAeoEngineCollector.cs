using GeekApplication.Models.Aeo;

namespace GeekApplication.Interfaces.Aeo;

/// <summary>
/// Collects a single web-search-grounded answer from a specific AI engine (e.g. openai, gemini, claude).
/// Implementations must fail loudly with explicit error details rather than falling back to non-search models.
/// </summary>
public interface IAeoEngineCollector
{
    string Engine { get; }

    Task<AeoCollectResponse> CollectAsync(AeoCollectRequest request, CancellationToken ct = default);
}
