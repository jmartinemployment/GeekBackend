using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using static GeekBackend.Tests.Repurposing.RepurposeOrchestratorTests;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// A video's transcript and its Shorts: one text that every quote is checked against, the times of a quote and of a Short read off
/// the segments by code, the tools the Shorts agent chooses with, and the judge's rules for Shorts.
/// </summary>
public sealed class TranscriptAndShortsTests
{
    private static Transcript TheTranscript() => Transcript.FromMediaServer(JsonDocument.Parse($$"""{"segments":{{RepurposingVideoRunTests.Segments}},"language":"en","mediaDurationMs":95000}""").RootElement);

    [Fact]
    public void The_transcript_is_one_text_of_its_segments_and_a_quote_is_timed_by_the_segments_it_spans()
    {
        var transcript = TheTranscript();

        Assert.StartsWith("Our close took 9 days. We cut it to 4 days", transcript.Text, StringComparison.Ordinal);
        Assert.Equal(new VideoSpan(7500, 11000), transcript.SpanOf("Reconcile every day, not every month."));
        Assert.Equal(new VideoSpan(0, 7500), transcript.SpanOf("9 days.   We cut it"));
        Assert.Equal(new VideoSpan(3000, 11000), transcript.SpanOf("matching invoices daily. Reconcile every day"));
        Assert.Null(transcript.SpanOf("Close the books in one hour."));
        Assert.Null(transcript.SpanOf("  "));
    }

    [Fact]
    public void A_short_spans_whole_segments_in_order_and_nothing_else()
    {
        var transcript = TheTranscript();

        Assert.Equal(new VideoSpan(11000, 95000), transcript.SpanOf(3, 4));
        Assert.Equal(84, transcript.SpanOf(3, 4)!.Value.Seconds);
        Assert.Null(transcript.SpanOf(2, 1));
        Assert.Null(transcript.SpanOf(-1, 0));
        Assert.Null(transcript.SpanOf(4, 5));
    }

    [Fact]
    public void The_agent_reads_the_transcript_as_numbered_timed_lines()
    {
        var lines = TheTranscript().Lines.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(5, lines.Length);
        Assert.Equal("[2] 0:07.5 to 0:11.0: Reconcile every day, not every month.", lines[2]);
        Assert.Equal("[4] 0:40.0 to 1:35.0: Pick the account with the most invoices first.", lines[4]);
    }

    [Theory]
    [InlineData("""{"language":"en"}""")]
    [InlineData("""{"segments":[{"startMs":5,"endMs":5,"text":"a"}]}""")]
    [InlineData("""{"segments":[{"startMs":5,"endMs":9,"text":"a"},{"startMs":1,"endMs":3,"text":"b"}]}""")]
    [InlineData("""{"segments":[{"startMs":0,"endMs":9,"text":" "}]}""")]
    [InlineData("""{"segments":[]}""")]
    public void A_transcript_that_is_not_one_is_a_step_failure_never_an_empty_source(string output) =>
        Assert.Throws<RepurposeStepException>(() => Transcript.FromMediaServer(JsonDocument.Parse(output).RootElement));

    [Fact]
    public void A_videos_brief_has_its_quotes_timed_by_code_and_a_quote_not_said_is_left_untimed()
    {
        var brief = new ContentBrief("a", "b", ["c"], [],
            [new QuotableMoment("Reconcile every day, not every month.", 1, 2), new QuotableMoment("Close the books in one hour.", 5, 9)]);

        var timed = RepurposeOrchestrator.Timed(brief, TheTranscript());

        Assert.Equal((7500, 11000), (timed.QuotableMoments[0].StartMs, timed.QuotableMoments[0].EndMs));
        Assert.Equal((null, null), (timed.QuotableMoments[1].StartMs, timed.QuotableMoments[1].EndMs));
    }

    [Fact]
    public void The_shorts_agents_tools_read_find_and_time_by_segment_number()
    {
        var tools = new TranscriptTools(TheTranscript());

        var read = JsonDocument.Parse(tools.ReadSegments(3, 10)).RootElement;
        Assert.Equal(2, read.GetProperty("segments").GetArrayLength());
        Assert.False(read.GetProperty("more").GetBoolean());

        var found = JsonDocument.Parse(tools.FindInTranscript("MOST INVOICES")).RootElement.GetProperty("matches");
        Assert.Equal(4, Assert.Single(found.EnumerateArray()).GetProperty("segment").GetInt32());

        var timed = JsonDocument.Parse(tools.CutSeconds(3, 4)).RootElement;
        Assert.Equal(84, timed.GetProperty("seconds").GetDouble());
        Assert.True(timed.GetProperty("over").GetBoolean());

        Assert.Throws<ToolRefusedException>(() => tools.CutSeconds(4, 3));
        Assert.Throws<ToolRefusedException>(() => tools.ReadSegments(5, 1));
    }

    // ----- the judge -----

    private static JudgeReport Judge(string shortsJson)
    {
        var outputs = Written();
        var shorts = RepurposingSchemas.Parse<ShortsOutput>(JsonDocument.Parse(shortsJson).RootElement, ChannelQaJudge.AgentShorts);
        var transcript = TheTranscript();
        return new ChannelQaJudge(new Fits()).Judge(new JudgeInput(
            AgentRunSourceTypes.Video, false, outputs.Brief!, transcript.Text, "Closing faster", new HashSet<string>(), [CtaId.ToString()],
            outputs.Article, RunPieces.Fixed(AgentRunSourceTypes.Video), outputs.TextPosts, null, outputs.Carousels, null, shorts, transcript));
    }

    private static string Cut(int first, int last, string title = "A Short", string caption = "Watch it.") =>
        $$"""{"firstSegment":{{first}},"lastSegment":{{last}},"title":"{{title}}","caption":"{{caption}}"}""";

    private static string Shorts(params string[] cuts) => $$"""{"cuts":[{{string.Join(",", cuts)}}]}""";

    [Fact]
    public void Three_shorts_of_whole_segments_each_a_minute_or_less_pass() =>
        Assert.True(Judge(RepurposingVideoRunTests.ShortsJson).Passed);

    [Fact]
    public void Each_rule_a_short_breaks_is_said_against_the_shorts_agent()
    {
        var report = Judge(Shorts(Cut(3, 4), Cut(2, 9), Cut(1, 0), Cut(0, 0, title: new string('t', 101)), Cut(0, 1, caption: "Now — today."), Cut(2, 2, caption: new string('c', 501))));

        Assert.All(report.Violations, v => Assert.Equal(ChannelQaJudge.AgentShorts, v.Agent));
        Assert.Equal(
            ["caption_too_long", "cut_out_of_range", "cut_out_of_range", "em_dash", "short_count", "title_too_long", "too_long"],
            report.Violations.Select(v => v.Rule).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void A_figure_in_a_title_that_the_video_never_says_fails()
    {
        var report = Judge(Shorts(Cut(0, 1, title: "Close in 2 days"), Cut(2, 2), Cut(3, 3)));

        Assert.Equal("unsupported_figure", Assert.Single(report.Violations).Rule);
    }

    [Fact]
    public void A_revision_that_moves_a_short_is_cut_again_and_one_that_only_retitles_it_is_not()
    {
        var cut = RepurposingSchemas.Parse<ShortsOutput>(JsonDocument.Parse(RepurposingVideoRunTests.ShortsJson).RootElement, "shorts_agent");

        Assert.False(RepurposeWorkflowProcessor.CutsChanged(cut, cut with { Cuts = cut.Cuts.Select(c => c with { Title = "New" }).ToList() }));
        Assert.True(RepurposeWorkflowProcessor.CutsChanged(cut, cut with { Cuts = [cut.Cuts[0], cut.Cuts[1], cut.Cuts[2] with { LastSegment = 4 }] }));
        Assert.True(RepurposeWorkflowProcessor.CutsChanged(cut, cut with { Cuts = cut.Cuts.Take(2).ToList() }));
    }
}
