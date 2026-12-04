using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Workflow.Services.PromptBuilders;
using GeekApplication.Models.ContentCreator;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// A Content Creator project's brief as the multi-agent run reads it: unfinished by Generate's own rule, its fields named by the form's
/// labels; shown to each writer in Content Creator's own words, its framing put to the writer's kind of piece; and shown read-only on
/// Geek-Social-v2's run screens.
/// </summary>
public class ProjectBriefTests
{
    /// <summary>A finished brief, as Content Creator's form saves one, with the operator's framing of the problem.</summary>
    internal const string Finished = """
        {"primaryIntent":"commercial_investigation","buyingStage":"consideration","audienceSegment":"in_market",
         "audienceNotes":"Owners of service firms who keep their own books","angle":"problem_solution","toneOfVoice":"consultant_professional",
         "eeatSignals":["first_hand_experience","expertise"],
         "nicheFraming":{"coreProblem":"The books close 9 days after month end, too late to act on.",
           "painPoints":["Receipts pile up until the last week of the month."],
           "automationToPitch":"Daily bank feeds and receipt capture, so month end is a short check.",
           "evidence":[{"problem":"Receipts pile up until the last week of the month.","solution":"Capture each receipt the day it arrives.","terms":[]}]}}
        """;

    /// <summary>The finished brief with the buying stage and the tone left empty.</summary>
    internal static readonly string Unfinished = Finished
        .Replace("\"buyingStage\":\"consideration\",", "", StringComparison.Ordinal)
        .Replace("\"toneOfVoice\":\"consultant_professional\",", "\"toneOfVoice\":\"\",", StringComparison.Ordinal);

    internal const string CoreProblem = "The books close 9 days after month end, too late to act on.";

    [Fact]
    public void A_finished_brief_has_nothing_to_fill_in_and_refuses_nothing()
    {
        var finish = ProjectBrief.FinishOf(Finished);

        Assert.True(finish.Readable);
        Assert.Empty(finish.Unfinished);
        Assert.Null(finish.Refusal);
    }

    [Fact]
    public void An_unfinished_brief_names_each_field_left_empty_by_its_label_on_the_form()
    {
        var finish = ProjectBrief.FinishOf(Unfinished);

        Assert.Equal(["Buying stage", "Tone of voice"], finish.Unfinished);
        Assert.Equal("Finish this project's brief in Content Creator: Buying stage, Tone of voice.", finish.Refusal);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_brief_never_saved_lacks_every_field(string? never)
    {
        var finish = ProjectBrief.FinishOf(never);

        Assert.Equal(["Primary intent", "Buying stage", "Audience segment", "Audience notes", "Angle for SEO", "Tone of voice", "E-E-A-T"], finish.Unfinished);
    }

    [Fact]
    public void A_brief_that_is_not_json_is_refused_as_unreadable_and_never_read_as_unfinished()
    {
        var finish = ProjectBrief.FinishOf("{not json");

        Assert.False(finish.Readable);
        Assert.Equal(ProjectBrief.UnreadableRefusal, finish.Refusal);
    }

    [Fact]
    public void A_writer_is_shown_the_choices_in_content_creators_words_the_eeat_and_the_framing_put_to_its_piece()
    {
        var article = ProjectBrief.ForWriter(Finished, ProjectBrief.Piece.Article);

        Assert.Contains(BriefChoiceWords.Angle("problem_solution"), article, StringComparison.Ordinal);
        Assert.Contains($"Primary intent: {BriefChoiceWords.Intent("commercial_investigation")}", article, StringComparison.Ordinal);
        Assert.Contains($"Buying stage: {BriefChoiceWords.Stage("consideration")}", article, StringComparison.Ordinal);
        Assert.Contains("Owners of service firms who keep their own books", article, StringComparison.Ordinal);
        Assert.Contains($"Tone of voice: {BriefChoiceWords.Tone("consultant_professional")}", article, StringComparison.Ordinal);
        Assert.Contains("E-E-A-T signals to demonstrate: first-hand experience, expertise.", article, StringComparison.Ordinal);
        Assert.Contains(CoreProblem, article, StringComparison.Ordinal);
        Assert.Contains("1. Receipts pile up until the last week of the month.", article, StringComparison.Ordinal);
        Assert.Contains("Daily bank feeds and receipt capture", article, StringComparison.Ordinal);
        Assert.Contains("Cover these in your own prose", article, StringComparison.Ordinal);

        Assert.Contains("This piece is short", ProjectBrief.ForWriter(Finished, ProjectBrief.Piece.Short), StringComparison.Ordinal);
        Assert.Contains("A slide is a few short lines", ProjectBrief.ForWriter(Finished, ProjectBrief.Piece.Deck), StringComparison.Ordinal);
    }

    [Fact]
    public void The_brief_is_evidence_for_a_figure_the_operator_typed()
    {
        Assert.Contains("9 days after month end", ProjectBrief.Evidence(Finished), StringComparison.Ordinal);
    }

    internal static GccProjectDto Project(Guid id, string? brief, Guid? siteRun = null, string? topic = "Bookkeeping: month end close checklist") => new(
        id, Guid.NewGuid(), "Juniper Ledger", null, null, "active", "https://juniperledger.example", siteRun ?? Guid.Parse("51700000-0000-4000-8000-000000000001"), null,
        ["https://ledgerflow.example"], ["https://quickclose.example"], DateOnly.FromDateTime(DateTime.UtcNow), null, null, null, null, null, DateTime.UtcNow, DateTime.UtcNow,
        BriefJson: brief, Topic: topic);

    [Fact]
    public void The_screens_are_shown_each_field_by_its_label_on_the_form_in_the_briefs_own_words()
    {
        var view = ProjectBrief.ViewOf(Project(Guid.NewGuid(), Finished));

        Assert.True(view.Readable);
        Assert.Equal("Juniper Ledger", view.Name);
        Assert.Equal(["https://ledgerflow.example"], view.PartnerUrls);
        Assert.Equal(["https://quickclose.example"], view.CompetitorUrls);
        var fields = view.Fields.ToDictionary(f => f.Label, f => f.Value);
        Assert.Equal("month end close checklist", fields["Target keyword"]);
        Assert.Equal(BriefChoiceWords.Intent("commercial_investigation"), fields["Primary intent"]);
        Assert.Null(fields["Secondary intent"]);
        Assert.Equal(BriefChoiceWords.Stage("consideration"), fields["Buying stage"]);
        Assert.Equal(BriefChoiceWords.Audience("in_market"), fields["Audience segment"]);
        Assert.Equal("Problem-Solution", fields["Angle for SEO"]);
        Assert.Equal(BriefChoiceWords.Tone("consultant_professional"), fields["Tone of voice"]);
        Assert.Equal("Owners of service firms who keep their own books", fields["Audience notes"]);
        Assert.Equal(CoreProblem, fields["The core problem"]);
        Assert.Equal("Daily bank feeds and receipt capture, so month end is a short check.", fields["The automation to pitch"]);
        Assert.Equal(["first-hand experience", "expertise"], view.Eeat);
        var failure = Assert.Single(view.Failures);
        Assert.Equal(("Receipts pile up until the last week of the month.", "Capture each receipt the day it arrives."), (failure.Problem, failure.Remedy));
        Assert.Empty(view.Unfinished);
        Assert.Null(view.Refusal);
    }

    [Fact]
    public void The_screens_are_told_which_fields_are_unfinished_and_what_a_run_would_be_refused_with()
    {
        var view = ProjectBrief.ViewOf(Project(Guid.NewGuid(), Unfinished));

        Assert.Equal(["Buying stage", "Tone of voice"], view.Unfinished);
        Assert.Equal("Finish this project's brief in Content Creator: Buying stage, Tone of voice.", view.Refusal);
        Assert.Null(view.Fields.Single(f => f.Label == "Buying stage").Value);
    }

    [Fact]
    public void An_unreadable_brief_is_shown_as_unreadable_with_no_fields()
    {
        var view = ProjectBrief.ViewOf(Project(Guid.NewGuid(), "{not json"));

        Assert.False(view.Readable);
        Assert.Empty(view.Fields);
        Assert.Equal(ProjectBrief.UnreadableRefusal, view.Refusal);
    }

    [Theory]
    [InlineData("problem_solution", "Problem-Solution")]
    [InlineData("comparative", "Comparative (\"versus\")")]
    [InlineData("case_study_data", "Case Study / Data-Driven")]
    [InlineData("ultimate_guide", "Comprehensive \"Ultimate Guide\"")]
    public void The_angle_a_writer_is_given_opens_with_the_name_the_screens_show(string code, string name)
    {
        Assert.Equal(name, BriefChoiceWords.AngleName(code));
        Assert.StartsWith($"Angle -- {name}: ", BriefChoiceWords.Angle(code), StringComparison.Ordinal);
    }
}
