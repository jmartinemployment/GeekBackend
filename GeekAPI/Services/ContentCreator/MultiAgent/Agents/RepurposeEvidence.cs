using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.Guardrail;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>
/// What a run's writing may draw on, and the one rule each for "is this quote in it" and "is this figure in it". The tools an agent
/// checks its own work with and <see cref="ChannelQaJudge"/> call these same methods, so an agent is never told a quote passes that
/// the judge then fails.
/// </summary>
public static partial class RepurposeEvidence
{
    private const int MatchTimeoutMilliseconds = 2000;

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant, MatchTimeoutMilliseconds)]
    private static partial Regex Space();

    /// <summary>
    /// The evidence: the source the workspace gave (their text, or the published page a run starts from), the workspace's own words for the
    /// run (the angle, the title), and the quotes the RAG library confirmed. Never the brief's own angle or points: those are a model's
    /// words, and a figure the brief agent wrote is not evidence for the pieces written from it.
    /// </summary>
    public static string Of(string sourceText, string? operatorsWords, ContentBrief brief, IReadOnlySet<string> verifiedCitationIds) =>
        string.Join(Environment.NewLine,
            new[] { sourceText, operatorsWords ?? "" }
                .Concat(brief.Citations.Where(c => verifiedCitationIds.Contains(c.Id)).Select(c => c.Quote)));

    /// <summary>Whitespace runs as one space, curly quote marks straightened, trimmed: the only differences a quote may have from its source.</summary>
    public static string Normal(string text) =>
        Space().Replace(text.Replace('’', '\'').Replace('‘', '\'').Replace('“', '"').Replace('”', '"'), " ").Trim();

    /// <summary>Whether <paramref name="quote"/> is in <paramref name="text"/> as written, up to <see cref="Normal"/>.</summary>
    public static bool Contains(string text, string quote)
    {
        var wanted = Normal(quote);
        return wanted.Length > 0 && Normal(text).Contains(wanted, StringComparison.Ordinal);
    }

    /// <summary>Each figure in <paramref name="text"/> that the evidence does not hold, as written, once each.</summary>
    public static IReadOnlyList<string> UnsupportedFigures(string text, string evidence)
    {
        var known = GccFigureGrammar.NumbersIn(evidence);
        return GccFigureGrammar.Find(text).Where(f => !known.Contains(f.Value)).Select(f => f.Written).Distinct(StringComparer.Ordinal).ToList();
    }
}
