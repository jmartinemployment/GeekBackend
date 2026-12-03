using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GeekAPI.Services.ContentCreator.MultiAgent.Agents;

/// <summary>One stretch of a video's speech, as the media server's speech-to-text heard it, with where it starts and ends.</summary>
public sealed record TranscriptSegment(int StartMs, int EndMs, string Text);

/// <summary>Where a stretch of the video starts and ends, read off its transcript by code.</summary>
public readonly record struct VideoSpan(int StartMs, int EndMs)
{
    public double Seconds => (EndMs - StartMs) / 1000.0;
}

/// <summary>
/// A video's words, as the media server transcribed them: the source of a video run. Every agent reads, and every quote is checked
/// against, one text: the segments joined by single spaces (<see cref="Text"/>), which is <see cref="RepurposeEvidence.Normal"/> of
/// itself, so a quote found by <see cref="RepurposeEvidence.Contains"/> is found here at the same place. The times of a quote, and of a
/// Short, are read off the segments by code; no model writes a time.
/// </summary>
public sealed record Transcript(IReadOnlyList<TranscriptSegment> Segments, string? Language, long? MediaDurationMs)
{
    private string? _text;
    private int[]? _starts;

    /// <summary>The segments' words, each normalised, joined by single spaces.</summary>
    [JsonIgnore]
    public string Text
    {
        get
        {
            Index();
            return _text!;
        }
    }

    /// <summary>The transcript as an agent reads it to choose Shorts: one segment a line, with its number and its times.</summary>
    [JsonIgnore]
    public string Lines
    {
        get
        {
            var lines = new StringBuilder();
            for (var i = 0; i < Segments.Count; i++)
            {
                var segment = Segments[i];
                lines.Append('[').Append(i).Append("] ").Append(Clock(segment.StartMs)).Append(" to ").Append(Clock(segment.EndMs))
                    .Append(": ").Append(RepurposeEvidence.Normal(segment.Text)).Append('\n');
            }
            return lines.ToString();
        }
    }

    /// <summary>Where a quote is spoken: from the start of the segment its first word is in to the end of the one its last word is in. Null when it is not in the transcript as written.</summary>
    public VideoSpan? SpanOf(string quote)
    {
        var wanted = RepurposeEvidence.Normal(quote ?? "");
        if (wanted.Length == 0) return null;
        var at = Text.IndexOf(wanted, StringComparison.Ordinal);
        if (at < 0) return null;
        return new VideoSpan(Segments[SegmentAt(at)].StartMs, Segments[SegmentAt(at + wanted.Length - 1)].EndMs);
    }

    /// <summary>The span of whole segments <paramref name="first"/> to <paramref name="last"/>, or null when they are not segments of this transcript in order.</summary>
    public VideoSpan? SpanOf(int first, int last) =>
        first >= 0 && last >= first && last < Segments.Count ? new VideoSpan(Segments[first].StartMs, Segments[last].EndMs) : null;

    /// <summary>The segment whose words hold character <paramref name="offset"/> of <see cref="Text"/> (a joining space counts with the segment before it).</summary>
    public int SegmentAt(int offset)
    {
        Index();
        var found = Array.BinarySearch(_starts!, offset);
        return found >= 0 ? found : ~found - 1;
    }

    private void Index()
    {
        if (_text is not null) return;
        var text = new StringBuilder();
        var starts = new int[Segments.Count];
        for (var i = 0; i < Segments.Count; i++)
        {
            if (i > 0) text.Append(' ');
            starts[i] = text.Length;
            text.Append(RepurposeEvidence.Normal(Segments[i].Text));
        }

        _starts = starts;
        _text = text.ToString();
    }

    private static string Clock(int ms) =>
        string.Create(CultureInfo.InvariantCulture, $"{ms / 60_000}:{ms / 1000 % 60:00}.{ms % 1000 / 100}");

    /// <summary>
    /// The transcript the media server reported, as its step's log keeps it: <c>{segments: [{startMs, endMs, text}], language,
    /// mediaDurationMs}</c>. Anything else is a <see cref="RepurposeStepException"/>, never an empty transcript.
    /// </summary>
    public static Transcript FromMediaServer(JsonElement output)
    {
        if (output.ValueKind != JsonValueKind.Object || !output.TryGetProperty("segments", out var segments) || segments.ValueKind != JsonValueKind.Array)
            throw new RepurposeStepException("The media server's transcript has no segments.");

        var read = new List<TranscriptSegment>(segments.GetArrayLength());
        var previousStart = 0;
        foreach (var segment in segments.EnumerateArray())
        {
            if (segment.ValueKind != JsonValueKind.Object
                || !segment.TryGetProperty("startMs", out var start) || !start.TryGetInt32(out var startMs) || startMs < previousStart
                || !segment.TryGetProperty("endMs", out var end) || !end.TryGetInt32(out var endMs) || endMs <= startMs
                || !segment.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(text.GetString()))
            {
                throw new RepurposeStepException($"Segment {read.Count} of the media server's transcript is not one: its times in order and some words.");
            }

            read.Add(new TranscriptSegment(startMs, endMs, text.GetString()!));
            previousStart = startMs;
        }

        if (read.Count == 0) throw new RepurposeStepException("The video's transcript is empty: the media server heard no speech in it.");
        var language = output.TryGetProperty("language", out var lang) && lang.ValueKind == JsonValueKind.String ? lang.GetString() : null;
        long? duration = output.TryGetProperty("mediaDurationMs", out var ms) && ms.TryGetInt64(out var value) ? value : null;
        return new Transcript(read, language, duration);
    }
}
