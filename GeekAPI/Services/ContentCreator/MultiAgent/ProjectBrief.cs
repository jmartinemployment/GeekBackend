using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Workflow.Services.PromptBuilders;
using GeekApplication.Models.ContentCreator;

namespace GeekAPI.Services.ContentCreator.MultiAgent;

/// <summary>
/// A Content Creator project's brief as the multi-agent run uses it and Geek-Social-v2 shows it. Every part is read by Content Creator's
/// own readers: the unfinished fields by <see cref="GccGenerateService.MissingBriefFields"/>, the choices by
/// <see cref="GccGenerateService.ExtractBriefFields"/> in <see cref="BriefChoiceWords"/>' words, and the operator's framing by
/// <see cref="GccNicheFramingReader"/>. Nothing here reads the brief a second way.
/// </summary>
/// <remarks>
/// Jeff, 2026-12-04: "You've missed a very important constraint, incorporating Geek-Content-Creator...brief for one". Until then a run
/// wrote its own brief and never read the project's (Geek-Social-v2 <c>plans/screens.md</c>, Stage 1 item 4).
/// </remarks>
public static class ProjectBrief
{
    /// <summary>What a writer is writing, which decides how the operator's framing is put to it, as Content Creator puts it to the same kind of piece.</summary>
    public enum Piece
    {
        /// <summary>The run's own brief, which every later piece is written from: shown the framing whole.</summary>
        Brief,

        /// <summary>A long-form article: told to cover every failure, as a page is.</summary>
        Article,

        /// <summary>A post or a script: told to build on the one failure that serves its idea, as an email and a social post are.</summary>
        Short,

        /// <summary>A carousel: told to build on the failures that cost the reader most, as Content Creator's deck is.</summary>
        Deck,
    }

    /// <summary>The message a brief that is not JSON is refused with, wherever it is read.</summary>
    public const string UnreadableRefusal = "This project's brief cannot be read. Open it in Content Creator and save it again.";

    /// <summary>Each required field's key on the brief, and its label on Content Creator's form.</summary>
    private static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["primaryIntent"] = "Primary intent",
        ["buyingStage"] = "Buying stage",
        ["audienceSegment"] = "Audience segment",
        ["audienceNotes"] = "Audience notes",
        ["angle"] = "Angle for SEO",
        ["toneOfVoice"] = "Tone of voice",
        ["eeatSignals"] = "E-E-A-T",
    };

    /// <summary>Whether the brief can be read, and the fields still to fill in by their labels on the form.</summary>
    public sealed record Finish(bool Readable, IReadOnlyList<string> Unfinished)
    {
        /// <summary>What a run is refused with, or null when the brief is finished.</summary>
        public string? Refusal => !Readable
            ? UnreadableRefusal
            : Unfinished.Count == 0 ? null : $"Finish this project's brief in Content Creator: {string.Join(", ", Unfinished)}.";
    }

    /// <summary>The brief's state, by the one rule Generate refuses an unfinished brief by.</summary>
    public static Finish FinishOf(string? briefJson)
    {
        try
        {
            return new Finish(true, GccGenerateService.MissingBriefFields(briefJson).Select(key => Labels[key]).ToList());
        }
        catch (JsonException)
        {
            return new Finish(false, []);
        }
    }

    /// <summary>
    /// The brief as a writer is shown it: its choices in words, exactly as Content Creator's email and social post are shown them; the
    /// E-E-A-T signals, worded as Content Creator's pages are told them; and the operator's framing of the problem (the core problem,
    /// where it goes wrong, each evidence row's failure among it, and the automation to pitch), put to this kind of piece by Content
    /// Creator's own printer. A row's remedy is shown on the screens, not to a writer, as Content Creator shows its own short pieces none.
    /// </summary>
    public static string ForWriter(string briefJson, Piece piece)
    {
        var text = new StringBuilder(GccGenerateService.BriefChoicesText(briefJson));
        if (GccGenerateService.ExtractBriefFields(briefJson).EeatSignals is { Count: > 0 } eeat)
            text.AppendLine($"E-E-A-T signals to demonstrate: {BriefChoiceWords.Eeat(eeat)}.");

        var framing = GccNicheFramingReader.ForCategory(briefJson);
        var guidance = piece switch
        {
            Piece.Short => framing?.ShortFormGuidance(),
            Piece.Deck => framing?.DeckGuidance(),
            _ => framing?.ToGuidance(),
        };
        if (guidance is not null) text.AppendLine().Append(guidance);
        return text.ToString().Trim();
    }

    /// <summary>The brief as evidence for a figure: the operator typed it, as Content Creator's own figure check counts the brief.</summary>
    public static string Evidence(string briefJson) => GccJsonEvidence.TextOf(briefJson);

    /// <summary>The project and its brief as Geek-Social-v2's run screens show them: read-only, in the form's labels and the brief's words.</summary>
    public static ProjectBriefView ViewOf(GccProjectDto project)
    {
        var finish = FinishOf(project.BriefJson);
        if (!finish.Readable)
        {
            return new ProjectBriefView(project.Id, project.Name, project.SiteUrl, project.PartnerUrls, project.CompetitorUrls,
                false, [], [], [], [], UnreadableRefusal);
        }

        var brief = GccGenerateService.ExtractBriefFields(project.BriefJson);
        var framing = GccNicheFramingReader.ForCategory(project.BriefJson);
        var keyword = GccTopic.KeywordOf(project.Topic);
        string? Chosen(string? code, Func<string?, string> words) => string.IsNullOrWhiteSpace(code) ? null : words(code);

        IReadOnlyList<BriefFieldView> fields =
        [
            new("Target keyword", string.IsNullOrWhiteSpace(keyword) ? null : keyword),
            new("Primary intent", Chosen(brief.PrimaryIntent, BriefChoiceWords.Intent)),
            new("Secondary intent", Chosen(brief.SecondaryIntent, BriefChoiceWords.SecondaryIntent)),
            new("Buying stage", Chosen(brief.BuyingStage, BriefChoiceWords.Stage)),
            new("Audience segment", Chosen(brief.Segment, BriefChoiceWords.Audience) is { } segment
                ? segment + (brief.Details is { Count: > 0 } details ? $"; {string.Join(", ", details)}" : "")
                : null),
            new("Angle for SEO", Chosen(brief.Angle, BriefChoiceWords.AngleName)),
            new("Tone of voice", Chosen(brief.ToneOfVoice, BriefChoiceWords.Tone)),
            new("Audience notes", brief.Notes),
            new("The core problem", string.IsNullOrWhiteSpace(framing?.CoreProblem) ? null : framing.CoreProblem.Trim()),
            new("The automation to pitch", string.IsNullOrWhiteSpace(framing?.AutomationToPitch) ? null : framing.AutomationToPitch.Trim()),
        ];

        return new ProjectBriefView(project.Id, project.Name, project.SiteUrl, project.PartnerUrls, project.CompetitorUrls,
            true, fields, brief.EeatSignals?.Select(signal => BriefChoiceWords.Eeat(signal)).ToList() ?? [], framing?.Failures() ?? [],
            finish.Unfinished, finish.Refusal);
    }
}

/// <summary>
/// A project and its brief, for Geek-Social-v2's Brief column. <paramref name="Unfinished"/> names the fields still to fill in, by their
/// labels on Content Creator's form; <paramref name="Refusal"/> is what a run from it would be refused with, or null when a run may start.
/// </summary>
public sealed record ProjectBriefView(
    Guid Id,
    string Name,
    string? SiteUrl,
    IReadOnlyList<string> PartnerUrls,
    IReadOnlyList<string> CompetitorUrls,
    bool Readable,
    IReadOnlyList<BriefFieldView> Fields,
    IReadOnlyList<string> Eeat,
    IReadOnlyList<GccFailure> Failures,
    IReadOnlyList<string> Unfinished,
    string? Refusal);

/// <summary>One field of the brief by its label on Content Creator's form; <paramref name="Value"/> is null when the operator left it empty.</summary>
public sealed record BriefFieldView(string Label, string? Value);
