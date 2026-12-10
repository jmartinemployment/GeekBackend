using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Models.ContentCreator.MultiAgent;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// What a campaign day is written from: the tool and the Use Case it advertises, Jeff's page about the tool (the address each caption's
/// landing line names), the passages found for it, and in words what grounded them, kept on each draft.
/// </summary>
public sealed record CampaignSources(
    string Tool, string UseCase, string ToolPageUrl, IReadOnlyList<DailyPostPassage> Passages, IReadOnlyList<string> Grounding)
{
    /// <summary>The text every figure in a post must come from.</summary>
    public string FigureSource(DateOnly day) => string.Join("\n",
        Passages.Select(p => $"{p.Title}\n{p.Text}").Append(day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)));
}

/// <summary>One place's words on a campaign day: the same on all three of its graphics, whose starburst callouts alone differ.</summary>
public sealed record CampaignPlaceWords(string Place, string Headline, string Line, string Caption)
{
    /// <summary>The words of the graphic with <paramref name="callout"/> on the starburst.</summary>
    public DailyPostWords With(string callout) => new(Place, Headline, callout, Line, Caption);
}

/// <summary>A campaign day as written and checked: each place's words, and the three callouts, A, B and C, in that order.</summary>
public sealed record CampaignDayWords(IReadOnlyList<CampaignPlaceWords> Places, IReadOnlyList<string> Callouts);

/// <summary>
/// A test campaign's day (Jeff, 9 Dec 2026), written by the same writer, rules and checks as a daily post, in one model call for the day:
/// each place's headline, line and caption, and three starburst callouts to compare. Each caption carries the tool page's landing line,
/// and each of the four places is checked and laid out with each of the three callouts before anything is drawn.
/// </summary>
public sealed partial class DailyPostWriter
{
    public const string SubmitCampaignTool = "submit_campaign_day";
    public const int MinCalloutWords = 3;
    public const int MaxCalloutWords = DailyPostGraphics.MaxBurstWords;
    public const int MaxCalloutCharacters = 50;

    /// <summary>
    /// The day's words, checked; <paramref name="address"/> is the link each graphic prints at its foot (the tool's short link), laid out
    /// with every place and callout; null is the site's address.
    /// </summary>
    public async Task<CampaignDayWords> WriteCampaignAsync(CampaignSources sources, string kind, DateOnly day, CancellationToken ct, string? address = null)
    {
        var provider = agents.Provider is { } chosen
            ? providers.GetToolCalling(chosen)
            : throw new DailyPostRefusal(agents.Unconfigured);

        var tool = new LlmTool(SubmitCampaignTool, "Submits the day's four posts and its three starburst callouts.", CampaignSchema);
        var messages = new List<ToolTurnMessage> { new ToolTurnUserMessage(CampaignBrief(sources, kind, day)) };
        var figureSource = sources.FigureSource(day);
        IReadOnlyList<string> problems = [];
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            ToolTurnReply reply;
            try
            {
                reply = await provider.CompleteTurnAsync(new ToolTurnRequest(System, messages, [tool], RequireTool: true, MaxOutputTokens: 6000), ct)
                    .ConfigureAwait(false);
            }
            catch (ContentGenerationException ex)
            {
                throw new DailyPostRefusal($"The writer gave no usable answer: {ex.Message}", ex);
            }

            var call = reply.Calls.FirstOrDefault(c => c.Name == SubmitCampaignTool)
                ?? throw new DailyPostRefusal("The writer did not submit the campaign day.");
            var (words, refusal) = ReadCampaign(call.ArgumentsJson, sources.ToolPageUrl);
            problems = refusal is not null ? [refusal] : CampaignProblems(words!, figureSource, sources.ToolPageUrl, address, kind, sources.Tool);
            logger.LogInformation("Campaign day {Day} ({Tool}), attempt {Attempt} ({Model}): {Problems} broken rule(s).",
                day, sources.Tool, attempt, reply.ModelUsed, problems.Count);
            if (problems.Count == 0) return words!;

            messages.Add(new ToolTurnAssistantMessage(reply.Text, reply.Calls));
            messages.Add(new ToolTurnResultMessage(call.Id, call.Name,
                "These rules are broken. Fix every one and submit the whole day again:\n- " + string.Join("\n- ", problems), IsError: true));
        }

        throw new DailyPostRefusal($"The campaign posts for {day:yyyy-MM-dd} still break these rules after one revision: {string.Join(" ", problems)}");
    }

    /// <summary>
    /// Every rule a campaign day breaks: the three callouts (3 to 7 words each, different from each other, each a question or a first-person
    /// line, each keeping the rules of words drawn on a graphic), then each place with each callout through the copy rules (the landing
    /// line allowed) and the graphic's layout, then each caption's shape (<see cref="CaptionShapeProblems"/>) and, with a
    /// <paramref name="kind"/>, the Prize or Problem day's own rules.
    /// </summary>
    public static IReadOnlyList<string> CampaignProblems(
        CampaignDayWords day, string figureSource, string landingUrl, string? address = null, string? kind = null, string? tool = null)
    {
        var problems = new List<string>();
        foreach (var callout in day.Callouts.Where(c => !OwnerVoice().IsMatch(c)))
            problems.Add($"Callout \"{callout}\" is a statement about the owner; write it as a question or a first-person line, as the owner would think it.");
        if (kind == DailyPostKinds.Prize)
            foreach (var callout in day.Callouts.Where(c => c.TrimEnd().EndsWith('?') || !FirstPerson().IsMatch(c)))
                problems.Add($"Callout \"{callout}\": on a Prize day each callout says how it happened, in the owner's own first-person words, not a question.");
        foreach (var place in day.Places)
        {
            problems.AddRange(CaptionShapeProblems(place.Caption, kind, tool).Select(p => $"{PlaceWords(place.Place)}: {p}"));
            if (kind == DailyPostKinds.Prize && ProblemHeadline().IsMatch(place.Headline))
                problems.Add($"{PlaceWords(place.Place)}: on a Prize day the headline is the owner's good moment, not the problem (\"{place.Headline}\").");
            if (kind == DailyPostKinds.Prize && WishHeadline().Match(place.Headline) is { Success: true } wish)
                problems.Add($"{PlaceWords(place.Place)}: on a Prize day the headline puts the owner in the moment they are living now (\"Home for Dinner\"), not a wish (\"{wish.Value.Trim()}\").");
            if (day.Callouts.FirstOrDefault() is { } anyCallout
                && DailyPostGraphics.HeadlineLines(place.With(anyCallout) with { Address = address }) is { Count: > 1 } lines
                && !lines[^1].Contains(' ', StringComparison.Ordinal))
                problems.Add($"{PlaceWords(place.Place)}: the headline \"{place.Headline}\" leaves \"{lines[^1]}\" alone on its last line; reword or shorten it.");
            foreach (var text in new[] { place.Headline }.Concat(day.Callouts))
                if (AnnouncedEmpathy().Match(text) is { Success: true } said)
                    problems.Add($"{PlaceWords(place.Place)}: \"{said.Value}\" announces empathy instead of showing it.");
        }
        if (day.Callouts.Count != CampaignVariants.All.Count) problems.Add($"Write exactly {CampaignVariants.All.Count} callouts, A, B and C.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < day.Callouts.Count; i++)
        {
            var callout = day.Callouts[i];
            var name = i < CampaignVariants.All.Count ? $"Callout {CampaignVariants.All[i]}" : $"Callout {i + 1}";
            var count = callout.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (count < MinCalloutWords || count > MaxCalloutWords)
                problems.Add($"{name} (\"{callout}\") is {count} words; a callout is {MinCalloutWords} to {MaxCalloutWords} words.");
            if (!seen.Add(DailyPostGraphics.BurstWords(callout))) problems.Add($"{name} (\"{callout}\") is the same as another callout; each is different.");
        }

        foreach (var place in day.Places)
            foreach (var callout in day.Callouts)
            {
                var post = place.With(callout) with { Address = address };
                problems.AddRange(DailyPostCopyRules.Check(new DailyPostText(post.Place, post.Caption, post.Headline, post.Burst, post.Line), figureSource,
                        landingUrl, MaxCalloutWords, MaxCalloutCharacters)
                    .Select(p => $"{PlaceWords(post.Place)}: {p}"));
                if (DailyPostGraphics.Refusal(post) is { } fit) problems.Add($"{PlaceWords(post.Place)} with \"{callout}\": {fit}");
            }

        return problems.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>A line that announces empathy instead of showing it: "your reality", "not ours", "we will not pretend", "we know how you feel".</summary>
    [GeneratedRegex(
        @"\byour reality\b|\bnot ours\b|\bas ours\b|\bis ours\b|\bwe (?:do not|don't|will not|won't) (?:pretend|claim)\b|\bwe (?:know|understand) how you feel\b|\bwe feel your pain\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex AnnouncedEmpathy();

    /// <summary>A callout as the owner would think it: a question, or a line in the first person (I, me, my, we, us, our).</summary>
    [GeneratedRegex(@"\?\s*$|\b(?:I|I'm|I'd|I've|I'll|me|my|we|we'll|we're|us|our)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex OwnerVoice();

    /// <summary>A Prize headline framed as the problem: "Still...", "Tired of...", "Sick of...", "Stop...".</summary>
    [GeneratedRegex(@"^\s*(?:still|tired of|sick of|stop|no more)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ProblemHeadline();

    /// <summary>A Prize headline written as a wish rather than the moment itself: "I want...", "I wish...", "Imagine...", "Someday...".</summary>
    [GeneratedRegex(@"^\s*(?:i want|i wish|i'd love|i would love|i need|imagine|someday|one day|what if)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex WishHeadline();

    /// <summary>A line in the owner's first person: I, me, my, we, us, our.</summary>
    [GeneratedRegex(@"\b(?:I|I'm|I'd|I've|I'll|me|my|we|we'll|we're|we've|us|our)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FirstPerson();

    /// <summary>A product's feature list where a Prize caption opens with the owner's moment: "puts every", "lets you", "automatically".</summary>
    [GeneratedRegex(@"\bputs (?:every|all)\b|\blets you\b|\bautomatically\b|\bautomates?\b|\ball[ -]in[ -]one\b|\bfeatures?\b|\bdashboard\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex FeatureList();

    [GeneratedRegex(@"[.!?][""')\]]*(?=\s|$)", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex SentenceEnds();

    /// <summary>
    /// What is wrong with a campaign caption's shape (Jeff, 10 Dec 2026): four blocks, a blank line between each, and nothing else: the
    /// opening (two sentences: on a Problem day the owner's moment and its feeling, on a Prize day the good moment the owner is living now),
    /// then the fix or the bridge (how the tool and Geek @ Your Spot help or helped; on a Prize day at most two sentences), then the
    /// "Learn more:" line, then the closing lines. No block announces empathy. A Prize opening starts with the owner, not the tool, and lists
    /// no features.
    /// </summary>
    public static IReadOnlyList<string> CaptionShapeProblems(string caption, string? kind = null, string? tool = null)
    {
        var problems = new List<string>();
        var blocks = (caption ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n");
        if (blocks.Length != 4)
        {
            problems.Add($"The caption has {blocks.Length} blocks; it has four: the opening, the fix, the Learn more line and the closing lines.");
            return problems;
        }

        var (opening, fix) = (blocks[0], blocks[1]);
        if (SentenceEnds().Matches(opening).Count != 2) problems.Add("The caption's opening is two sentences.");
        if (!fix.Contains(DailyPostCopyRules.BrandName, StringComparison.Ordinal)) problems.Add($"The caption's second block says how the tool and {DailyPostCopyRules.BrandName} help.");
        if (!blocks[2].StartsWith(DailyPostCopyRules.LearnMore, StringComparison.Ordinal)) problems.Add("The caption's third block is its Learn more line.");
        foreach (var block in blocks.Take(2))
            if (AnnouncedEmpathy().Match(block) is { Success: true } said)
                problems.Add($"\"{said.Value}\" announces empathy instead of showing it; show the moment instead.");
        if (kind == DailyPostKinds.Prize)
        {
            if (FeatureList().Match(opening) is { Success: true } feature)
                problems.Add($"A Prize caption opens in the owner's moment, not with what the product does (\"{feature.Value}\").");
            if (!string.IsNullOrWhiteSpace(tool) && Regex.Split(opening, @"(?<=[.!?])\s+")
                    .Any(sentence => sentence.TrimStart().StartsWith(tool, StringComparison.OrdinalIgnoreCase)))
                problems.Add($"A Prize caption's opening is about the owner; it does not start a sentence with {tool}.");
            if (SentenceEnds().Matches(fix).Count > 2) problems.Add("A Prize caption's bridge is short: one or two sentences.");
        }

        return problems;
    }

    /// <summary>The day the writer submitted, each caption with the landing line and the closing lines added, or why it cannot be read.</summary>
    internal static (CampaignDayWords? Day, string? Refusal) ReadCampaign(string argumentsJson, string landingUrl)
    {
        SubmittedCampaign? submitted;
        try
        {
            submitted = JsonSerializer.Deserialize<SubmittedCampaign>(argumentsJson, Web);
        }
        catch (JsonException)
        {
            return (null, "The submitted day is not the JSON the tool asks for.");
        }

        var posts = submitted?.Posts ?? [];
        if (DailyPostPlaces.All.Any(place => posts.Count(p => p.Place == place) != 1) || posts.Count != DailyPostPlaces.All.Count)
            return (null, $"Submit exactly one post for each of {string.Join(", ", DailyPostPlaces.All)}.");
        var callouts = (submitted!.Callouts ?? []).Select(c => (c ?? "").Trim()).ToList();
        var places = DailyPostPlaces.All.Select(place => posts.Single(p => p.Place == place)).Select(p => new CampaignPlaceWords(
            p.Place!, (p.Headline ?? "").Trim(), (p.Line ?? "").Trim(), DailyPostCopyRules.WithClosing(p.Caption ?? "", landingUrl))).ToList();
        return (new CampaignDayWords(places, callouts), null);
    }

    private sealed record SubmittedCampaign(List<SubmittedCampaignPost>? Posts, List<string?>? Callouts);

    private sealed record SubmittedCampaignPost(string? Place, string? Headline, string? Line, string? Caption);

    internal static readonly string CampaignSchema = $$"""
        {
          "type": "object",
          "properties": {
            "posts": {
              "type": "array",
              "description": "Exactly one post for each place.",
              "items": {
                "type": "object",
                "properties": {
                  "place": { "type": "string", "enum": [{{string.Join(", ", DailyPostPlaces.All.Select(p => $"\"{p}\""))}}] },
                  "headline": { "type": "string", "description": "The headline drawn on the graphic: at most {{DailyPostCopyRules.MaxHeadlineWords}} words, no full stop." },
                  "line": { "type": "string", "description": "One full sentence drawn under the picture, at most {{DailyPostCopyRules.MaxLineCharacters}} characters." },
                  "caption": { "type": "string", "description": "The caption in full sentences, without a Learn more line, the call to action or the site's address, which code adds." }
                },
                "required": ["place", "headline", "line", "caption"],
                "additionalProperties": false
              }
            },
            "callouts": {
              "type": "array",
              "description": "Three different callouts for the orange starburst, A, B and C, in that order: each {{MinCalloutWords}} to {{MaxCalloutWords}} words, at most {{MaxCalloutCharacters}} characters, no full stop.",
              "items": { "type": "string" },
              "minItems": 3,
              "maxItems": 3
            }
          },
          "required": ["posts", "callouts"],
          "additionalProperties": false
        }
        """;

    /// <summary>The campaign day's request: the tool, its Use Case, the kind, the passages, the callouts and what each place takes.</summary>
    internal static string CampaignBrief(CampaignSources sources, string kind, DateOnly day)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Write the four posts for {day.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)}.");
        text.AppendLine(CultureInfo.InvariantCulture,
            $"They advertise {sources.Tool}, a top tool for the Use Case \"{sources.UseCase}\" on Geek @ Your Spot's site.");
        text.AppendLine(kind == DailyPostKinds.Prize
            ? $"Today is a Prize day: show what a small business gains with {sources.Tool} for {sources.UseCase}, and that Geek @ Your Spot helps small businesses set it up."
            : $"Today is a Problem day: show one problem in {sources.UseCase} as a small business feels it, and that Geek @ Your Spot helps small businesses solve it with {sources.Tool}.");
        text.AppendLine();
        // Jeff, 9 and 10 Dec 2026: Problem days lead with empathy for the owner's moment; Prize days put the owner in the good moment they
        // are living now, and the starburst says how it happened.
        if (kind == DailyPostKinds.Prize)
        {
            text.AppendLine("Put the owner in the good moment they are living now, then say how they got there.");
            text.AppendLine("- Each headline is that moment, short and in the present (\"Home for Dinner\", \"A Real Weekend Off\"), never a wish (\"I want...\"),");
            text.AppendLine("  not a problem, and not what the product does. Keep every headline's last line to two words or more.");
            text.AppendLine("- Each caption opens in that moment, in two sentences, the owner's day as it is now or just happened; it never starts with the tool");
            text.AppendLine("  and lists no features. Then one short bridge (one or two sentences) says how the tool and Geek @ Your Spot got them there, from");
            text.AppendLine("  the passages only: no figure, no guarantee.");
        }
        else
        {
            text.AppendLine("Lead with empathy for the owner by showing their moment, never by announcing it.");
            text.AppendLine("- Each headline names one real moment the owner lives through in this Use Case, as the passages describe it, from their side.");
            text.AppendLine("- Each caption opens in that moment and the feeling it brings, in two sentences; then says how the tool and Geek @ Your Spot");
            text.AppendLine("  fix it, from the passages only.");
        }

        text.AppendLine("- Never write a line that announces empathy (\"that is your reality, not ours\", \"we will not pretend\", \"we know how you feel\").");
        text.AppendLine("- Each caption is exactly two paragraphs: the opening, then the fix or the bridge. Code adds the Learn more line and the closing.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Passages about {sources.Tool}, as the RAG library returned them:");
        var number = 1;
        foreach (var passage in sources.Passages)
            text.AppendLine(CultureInfo.InvariantCulture, $"[{number++}] {passage.Title}: {passage.Text}");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture,
            $"Also write three different callouts for the orange starburst, A, B and C, each {MinCalloutWords} to {MaxCalloutWords} words, one kind of empathy each:");
        text.AppendLine(kind == DailyPostKinds.Prize
            ? "each says how it happened, in the owner's own first-person words, not a question (\"It answered every lead while I drove home\"), only"
              + " what the passages say the tool does: A is cognitive (what happened, plainly), B is affective (how it felt that it happened), C is"
              + " compassionate (they helped me get here; I did not do it alone)."
            : "each a question or a first-person line the owner would actually think (\"Still filing payroll taxes by hand?\"): A is cognitive (it"
              + " names the owner's situation), B is affective (it names the feeling from inside), C is compassionate (it offers relief while"
              + " staying about them).");
        text.AppendLine("The same headline, line and caption go with each callout, so the callouts are what is compared; every callout must fit every place's post.");
        text.AppendLine();
        text.AppendLine("Each place takes:");
        text.AppendLine("- facebook (Facebook Page): a caption of 60 to 120 words in two or three short paragraphs, warm and conversational.");
        text.AppendLine("- instagram: a caption of 50 to 100 words in short paragraphs; mention no address.");
        text.AppendLine("- linkedin (LinkedIn Page): a caption of 80 to 150 words, professional, for owners and managers.");
        text.AppendLine("- google_business (Google Business Profile): a caption of 40 to 80 words, local and direct.");
        text.AppendLine("The same idea on all four, each in its own words. Each headline is different from the others.");
        return text.ToString();
    }
}
