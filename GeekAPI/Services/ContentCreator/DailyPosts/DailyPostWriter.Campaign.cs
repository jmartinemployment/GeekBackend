using System.Globalization;
using System.Text;
using System.Text.Json;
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
    public const int MaxCalloutCharacters = 40;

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
        var orangeLine = DailyPostGraphics.OrangeLine(kind, sources.Tool);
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
            problems = refusal is not null ? [refusal] : CampaignProblems(words!, figureSource, orangeLine, sources.ToolPageUrl, address);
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
    /// Every rule a campaign day breaks: the three callouts (3 to 6 words each, different from each other, each keeping the rules of words
    /// drawn on a graphic), then each place with each callout through the copy rules (the landing line allowed) and the graphic's layout.
    /// </summary>
    public static IReadOnlyList<string> CampaignProblems(CampaignDayWords day, string figureSource, string orangeLine, string landingUrl, string? address = null)
    {
        var problems = new List<string>();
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
                if (DailyPostGraphics.Refusal(post, orangeLine) is { } fit) problems.Add($"{PlaceWords(post.Place)} with \"{callout}\": {fit}");
            }

        return problems.Distinct(StringComparer.Ordinal).ToList();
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
        // Jeff, 9 Dec 2026: the ads must lead with empathy for the owner, cognitive, affective and compassionate.
        text.AppendLine("Lead with empathy for the owner, whose experience is their own, not ours.");
        text.AppendLine("- Each headline names one real moment the owner lives through in this Use Case, as the passages describe it, in the owner's voice or");
        text.AppendLine("  in the second person (a missed call while on a job, payroll on a Sunday night). Not the tool or its features.");
        text.AppendLine("- Each caption opens with that experience and the feeling it brings, in two sentences; then says plainly, in its own words, that this");
        text.AppendLine("  is their reality and not ours; then says how the tool and Geek @ Your Spot help, from the passages only. The same caption goes with");
        text.AppendLine("  all three callouts, so it carries understanding, feeling and help, in that order.");
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Passages about {sources.Tool}, as the RAG library returned them:");
        var number = 1;
        foreach (var passage in sources.Passages)
            text.AppendLine(CultureInfo.InvariantCulture, $"[{number++}] {passage.Title}: {passage.Text}");
        text.AppendLine();
        text.AppendLine("Also write three different callouts for the orange starburst, A, B and C, each 3 to 6 words, one kind of empathy each:");
        text.AppendLine("A is cognitive (it shows you understand the owner's situation and why it happens), B is affective (it names the feeling:");
        text.AppendLine("frustration, worry, exhaustion), C is compassionate (it moves to help: they should not have to do this alone). The same");
        text.AppendLine("headline, line and caption go with each callout, so the callouts are what is compared; every callout must fit every place's post.");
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
