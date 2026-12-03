using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.SemanticKernel;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Tools;

// The tools the brief agents and the writers use. Each is built for one run and holds only that run's source, brief and CTA library,
// so an agent cannot reach anything else. They read and measure; none writes. A check here is the same method the judge calls.

internal static class ToolJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Of(object value) => JsonSerializer.Serialize(value, Options);
}

/// <summary>
/// The source a brief is written from, when the workspace gave one: the text they pasted, or the published page a project run starts
/// from. The source is in the agent's first message; these find a phrase in it, page through it, and say whether a quote is in it as
/// written, by the judge's own rule.
/// </summary>
public sealed class SourceTools(string sourceText)
{
    public const string PluginName = "source";
    public const int MaxMatches = 10;
    public const int ContextCharacters = 300;
    public const int MaxReadCharacters = 8_000;

    [KernelFunction("find_in_source")]
    [Description("Finds a phrase in the source, ignoring case, and returns each place with the text around it.")]
    public string FindInSource([Description("The phrase to find.")] string phrase)
    {
        if (string.IsNullOrWhiteSpace(phrase)) throw new ToolRefusedException("Say what to find.");
        var matches = new List<object>();
        for (var at = sourceText.IndexOf(phrase, StringComparison.OrdinalIgnoreCase);
             at >= 0 && matches.Count < MaxMatches;
             at = sourceText.IndexOf(phrase, at + phrase.Length, StringComparison.OrdinalIgnoreCase))
        {
            var start = Math.Max(0, at - ContextCharacters);
            var end = Math.Min(sourceText.Length, at + phrase.Length + ContextCharacters);
            matches.Add(new { offset = at, text = sourceText[start..end] });
        }

        return ToolJson.Of(new { phrase, matches, more = matches.Count == MaxMatches });
    }

    [KernelFunction("read_source")]
    [Description("Reads part of the source, from a character offset.")]
    public string ReadSource(
        [Description("Where to start, in characters from the beginning.")] int offset,
        [Description("How many characters to read, at most 8000.")] int length)
    {
        if (offset < 0 || offset >= sourceText.Length) throw new ToolRefusedException($"The source is {sourceText.Length} characters; start inside it.");
        if (length is < 1 or > MaxReadCharacters) throw new ToolRefusedException($"Read between 1 and {MaxReadCharacters} characters.");
        var end = Math.Min(sourceText.Length, offset + length);
        return ToolJson.Of(new { offset, text = sourceText[offset..end], characters = sourceText.Length, more = end < sourceText.Length });
    }

    [KernelFunction("check_quote")]
    [Description("Says whether a quote is in the source word for word. Only a quote found here may be a quotable moment.")]
    public string CheckQuote([Description("The quote.")] string quote) =>
        ToolJson.Of(new { quote, found = RepurposeEvidence.Contains(sourceText, quote ?? "") });
}

/// <summary>
/// A video's transcript, for the Shorts agent: its segments by number, where a phrase is said, and how long a run of segments lasts.
/// The agent chooses Shorts by segment numbers; these are the same numbers and times code cuts by.
/// </summary>
public sealed class TranscriptTools(Transcript transcript)
{
    public const string PluginName = "transcript";
    public const int MaxSegmentsRead = 200;
    public const int MaxMatches = 10;

    [KernelFunction("read_segments")]
    [Description("Reads the transcript's segments from one number on: each with its number, its start and end in milliseconds, and its words.")]
    public string ReadSegments(
        [Description("The first segment's number, from 0.")] int first,
        [Description("How many segments to read, at most 200.")] int count)
    {
        if (first < 0 || first >= transcript.Segments.Count)
            throw new ToolRefusedException($"The transcript has segments 0 to {transcript.Segments.Count - 1}; start inside them.");
        if (count is < 1 or > MaxSegmentsRead) throw new ToolRefusedException($"Read between 1 and {MaxSegmentsRead} segments.");
        var last = Math.Min(transcript.Segments.Count, first + count);
        var segments = Enumerable.Range(first, last - first).Select(i => new
        {
            segment = i,
            startMs = transcript.Segments[i].StartMs,
            endMs = transcript.Segments[i].EndMs,
            text = RepurposeEvidence.Normal(transcript.Segments[i].Text),
        });
        return ToolJson.Of(new { segments, total = transcript.Segments.Count, more = last < transcript.Segments.Count });
    }

    [KernelFunction("find_in_transcript")]
    [Description("Finds a phrase in the transcript, ignoring case, and returns the number of the segment each place starts in, with that segment's words.")]
    public string FindInTranscript([Description("The phrase to find.")] string phrase)
    {
        var wanted = RepurposeEvidence.Normal(phrase ?? "");
        if (wanted.Length == 0) throw new ToolRefusedException("Say what to find.");
        var text = transcript.Text;
        var matches = new List<object>();
        for (var at = text.IndexOf(wanted, StringComparison.OrdinalIgnoreCase);
             at >= 0 && matches.Count < MaxMatches;
             at = text.IndexOf(wanted, at + wanted.Length, StringComparison.OrdinalIgnoreCase))
        {
            var segment = transcript.SegmentAt(at);
            matches.Add(new { segment, startMs = transcript.Segments[segment].StartMs, text = RepurposeEvidence.Normal(transcript.Segments[segment].Text) });
        }

        return ToolJson.Of(new { phrase = wanted, matches, more = matches.Count == MaxMatches });
    }

    [KernelFunction("cut_seconds")]
    [Description("How long a Short of whole segments, from the first to the last, runs, against the 60-second limit.")]
    public string CutSeconds(
        [Description("The number of the Short's first segment.")] int firstSegment,
        [Description("The number of its last segment.")] int lastSegment)
    {
        var span = transcript.SpanOf(firstSegment, lastSegment)
            ?? throw new ToolRefusedException($"Name two segments in order, from 0 to {transcript.Segments.Count - 1}.");
        return ToolJson.Of(new
        {
            seconds = Math.Round(span.Seconds, 1),
            startMs = span.StartMs,
            endMs = span.EndMs,
            limit = RepurposingOutputLimits.MaxShortSeconds,
            over = span.Seconds > RepurposingOutputLimits.MaxShortSeconds,
        });
    }
}

/// <summary>The brief every writer works from: its verified citations, and whether a text's figures are in the run's evidence.</summary>
public sealed class BriefTools(ContentBrief brief, string evidence)
{
    public const string PluginName = "brief";

    [KernelFunction("citation")]
    [Description("Returns one of the brief's verified citations by its id: the page it is from, its address and its exact words.")]
    public string Citation([Description("The citation id, such as c1.")] string id) =>
        brief.Citations.FirstOrDefault(c => c.Id == id) is { } citation
            ? ToolJson.Of(citation)
            : throw new ToolRefusedException($"The brief has no citation {id}. Its citations are: {string.Join(", ", brief.Citations.Select(c => c.Id))}.");

    [KernelFunction("check_figures")]
    [Description("Lists each figure in a text that none of the run's sources hold. A figure listed here fails the piece; remove or change it.")]
    public string CheckFigures([Description("The text to check.")] string text) =>
        ToolJson.Of(new { unsupported = RepurposeEvidence.UnsupportedFigures(text ?? "", evidence) });
}

/// <summary>The workspace's active CTA library, for the article agent alone. Ids, labels and purposes only: code attaches the address.</summary>
public sealed class CtaTools(IReadOnlyList<Cta> activeCtas)
{
    public const string PluginName = "cta";

    [KernelFunction("list_ctas")]
    [Description("Lists the workspace's calls to action and assessments: each one's id, label and what it is for. The article closes on one, chosen by id.")]
    public string ListCtas() =>
        ToolJson.Of(new { ctas = activeCtas.Select(c => new { id = c.Id.ToString(), label = c.Label, purpose = c.Purpose }) });
}

/// <summary>A slide as the carousel agent sends it to be fitted, named for JSON as <see cref="QuoteToVerify"/> is.</summary>
public sealed record SlideToFit(
    [property: JsonPropertyName("heading"), Description("The slide's heading.")] string Heading,
    [property: JsonPropertyName("body"), Description("The slide's text.")] string Body);

/// <summary>The measures each channel is held to, by the judge's own limits and the deck renderer that prints the carousel.</summary>
public sealed class ChannelTools(ICarouselFitter fitter)
{
    public const string PluginName = "channel";

    [KernelFunction("measure_post")]
    [Description("Counts a LinkedIn post's characters against its limit.")]
    public string MeasurePost([Description("The post's text.")] string text) =>
        ToolJson.Of(new { characters = (text ?? "").Length, limit = RepurposingOutputLimits.MaxPostCharacters, over = (text ?? "").Length > RepurposingOutputLimits.MaxPostCharacters });

    [KernelFunction("fit_slides")]
    [Description("Lays the carousel out as it will be printed and lists the slides that do not fit one page at a legible size.")]
    public string FitSlides([Description("The carousel's title.")] string title, [Description("The slides, in order.")] List<SlideToFit> slides)
    {
        if (slides is null || slides.Count == 0) throw new ToolRefusedException("Send the slides.");
        var carousel = new CarouselOutput(title ?? "", slides.Select(s => new CarouselSlide(s.Heading ?? "", s.Body ?? "")).ToList());
        return ToolJson.Of(new
        {
            slides = slides.Count,
            min = RepurposingOutputLimits.MinSlides,
            max = RepurposingOutputLimits.MaxSlides,
            tooFull = fitter.SlidesUnderLegibleSize(carousel),
        });
    }

    [KernelFunction("script_seconds")]
    [Description("How long a script's spoken words take, at 2.5 words a second, against the 60-second limit.")]
    public string ScriptSeconds([Description("Everything spoken: the hook, the beats and the close.")] string spoken)
    {
        var seconds = ChannelQaJudge.SpokenSeconds(spoken ?? "");
        return ToolJson.Of(new { seconds, limit = RepurposingOutputLimits.MaxSpokenSeconds, over = seconds > RepurposingOutputLimits.MaxSpokenSeconds });
    }
}

/// <summary>The QA agent's reading of the run's outputs, for context around a violation it was given.</summary>
public sealed class QaTools(RepurposeOutputs outputs)
{
    public const string PluginName = "qa";

    [KernelFunction("read_output")]
    [Description("Reads one of the run's outputs as JSON: brief, article, post, carousel, script or shorts.")]
    public string ReadOutput([Description("brief, article, post, carousel, script or shorts.")] string kind) =>
        outputs.Read(kind) ?? throw new ToolRefusedException($"This run has no {kind}. Its outputs are: {string.Join(", ", outputs.Kinds)}.");
}
