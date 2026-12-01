using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.ContentTypes;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Models.ContentCreator;

namespace GeekAPI.Services.ContentCreator;

/// <summary>How long a video script runs: a short one, or a long one.</summary>
public enum GccVideoLength
{
    /// <summary>Up to 60 seconds.</summary>
    Short,

    /// <summary>3 to 10 minutes.</summary>
    Long,
}

/// <summary>The shape of the picture: tall, 9 by 16, or wide, 16 by 9.</summary>
public enum GccVideoShape
{
    Tall,
    Wide,
}

/// <summary>Who is seen: the owner reading to the camera, or a voice over pictures.</summary>
public enum GccVideoOnCamera
{
    Me,
    VoiceOnly,
}

/// <summary>What a person chose for a script before it was written.</summary>
/// <param name="Research">The sites the script may read, by host: only their pages, whichever crawl they are
/// from. Null is all the research behind the page. Empty is none: the page and the Brief alone.</param>
public sealed record GccVideoScriptOptions(
    GccVideoLength Length, GccVideoShape Shape, GccVideoOnCamera OnCamera, IReadOnlyList<string>? Research = null)
{
    /// <summary>What Content Creator writes, whose form offers no choice: short, tall, read to camera.</summary>
    public static readonly GccVideoScriptOptions ContentCreator =
        new(GccVideoLength.Short, GccVideoShape.Tall, GccVideoOnCamera.Me);
}

/// <summary>
/// "Video script": a script a person reads aloud, scene by scene, written from one page of the project
/// and from the research behind that page, and saved under the page like any short piece
/// (<see cref="GccRepurpose"/>). This class holds what a script is before and after it is written: what
/// the writer is told, the shape of its reply, what each scene may be from, and what the reply is refused
/// or warned for.
/// </summary>
/// <remarks>
/// <para>
/// <b>It reads the research as well as the page</b>, which no other short piece does (Jeff, 2026-11-30:
/// "EVEN TO REPURPOSE I THINK IT WOULD MAKE A BETTER ARTICLE IF WE CAN QUERY THE ORIGINAL URL ICONTENT
/// INDEX(ES)"). The searches are the ones a page is written from, run again against the same crawls.
/// Nothing is crawled.
/// </para>
/// <para>
/// <b>Every scene names what it is from</b>, one name from the list the writer is given: the page, the
/// publisher's own site, the Brief, or one partner's site. A competitor is never on that list: it is read
/// to be different from and never cited.
/// </para>
/// <para>
/// <b>The last scene and the target are code's.</b> The writer is never shown an address. Code puts the
/// site's name on the closing scene and lists the page's own address as the target (Jeff, 2026-11-30:
/// "THE TARGET SHOULD BE LISTED IF NOT LINKED TO"), as <see cref="GccPublishedAddresses"/> finds it in the
/// site's crawl. A page the crawl does not hold has no target, and the script says so.
/// </para>
/// </remarks>
public static partial class GccVideoScript
{
    /// <summary>The type's letters, lower case, as every type is compared.</summary>
    internal const string Type = "videoscript";

    /// <summary>The type as the form labels it, and what a refusal calls it.</summary>
    public const string Label = "video script";

    /// <summary>The name the reply format is sent under.</summary>
    public const string SchemaName = "video_script";

    /// <summary>A scene written from the page the script is written from.</summary>
    public const string FromThePage = "The page";

    /// <summary>A scene written from what the publisher states on their own site.</summary>
    public const string FromYourSite = "Your site";

    /// <summary>A scene written from what the operator entered in the Brief.</summary>
    public const string FromTheBrief = "The Brief";

    /// <summary>The closing scene, which sends the viewer to the page.</summary>
    public const string FromTarget = "Target";

    /// <summary>
    /// Words read aloud in a second. 144 a minute: a person reading to a camera at an ordinary pace.
    /// </summary>
    private const double WordsPerSecond = 2.4;

    /// <summary>The longest a short script reads, in seconds.</summary>
    internal const int ShortMostSeconds = 60;

    /// <summary>The least and the most a long script reads, in seconds: 3 to 10 minutes.</summary>
    internal const int LongLeastSeconds = 180;

    internal const int LongMostSeconds = 600;

    /// <summary>Whether a content type is a video script's, however it is spelled. The one place that is asked.</summary>
    public static bool IsType(string? contentType) =>
        GccGenerationCoordinator.LettersOf(contentType ?? string.Empty) == Type;

    /// <summary>How many tokens the reply is given room for.</summary>
    internal static int ReplyTokens(GccVideoLength length) => length == GccVideoLength.Short ? 2048 : 8192;

    // ---- the request -------------------------------------------------------------------------------

    /// <summary>What the writer is told a script is.</summary>
    public static string System(string publisher, GccVideoScriptOptions options)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"You write video scripts for {publisher}, an IT consulting firm that specializes in AI implementation.");
        sb.AppendLine("One person reads the script aloud. The viewer hears every word of \"say\", and reads only \"onScreen\".");
        sb.AppendLine(options.Length == GccVideoLength.Short
            ? "Length: up to 60 seconds read aloud. Between 60 and 130 spoken words in all, in 5 to 8 scenes."
            : "Length: 3 to 10 minutes read aloud. Between 450 and 1,300 spoken words in all, in 12 to 30 scenes.");
        sb.AppendLine(options.Shape == GccVideoShape.Tall
            ? "Shape: tall, 9 by 16, watched on a phone. One thing in the picture at a time."
            : "Shape: wide, 16 by 9, watched on a computer or a television.");
        sb.AppendLine(options.OnCamera == GccVideoOnCamera.Me
            ? "On camera: the owner, reading to the camera. Say \"I\" for the owner and \"you\" for the viewer. Cut away from the owner where a picture says more."
            : "On camera: nobody. A voice over pictures. Say \"we\" for the publisher and \"you\" for the viewer. No scene shows a person speaking to the camera.");
        sb.AppendLine();
        sb.AppendLine("Every scene has four parts:");
        sb.AppendLine("- say: what is spoken. Short sentences, the way a person talks. No stage direction, address, emoji or hashtag.");
        sb.AppendLine("- onScreen: the words on the screen while it is spoken. At most six words. Not a reprint of the sentence spoken.");
        sb.AppendLine("- show: what the viewer sees, in one short phrase, that one person with a phone can film or make. No other company's logo.");
        sb.AppendLine("- from: what this scene's claim comes from, exactly as one of the names under WHAT A SCENE MAY BE FROM.");
        sb.AppendLine("The first scene is the hook: the viewer's own problem, in one sentence of at most 12 words. No greeting and no introduction.");
        sb.AppendLine("Make one case, in order: the problem, why it happens, what is done about it. Do not summarise the whole page.");
        sb.AppendLine("closing is the last scene: one or two short sentences that send the viewer to read the page. It names no address; the app puts the site's name on the screen and lists the page's address.");
        sb.AppendLine("title: at most 70 characters, and true of the script.");
        sb.AppendLine("caption: one to three short sentences posted with the video, ending in words that lead to a link. The app adds the link. No address and no hashtag.");
        sb.AppendLine(GccEmDash.Instruction);
        sb.AppendLine("Respond with ONLY a single valid JSON object, no code fences:");
        sb.Append("{\"title\": string, \"scenes\": [{\"say\": string, \"onScreen\": string, \"show\": string, \"from\": string}], \"closing\": {\"say\": string, \"show\": string}, \"caption\": string}");
        return sb.ToString();
    }

    /// <summary>The page, as the writer of a script is shown it, with what it may add from the research.</summary>
    public static string SourceBlock(GccRepurposeSource source)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== THE PAGE THIS VIDEO SCRIPT IS WRITTEN FROM ===");
        sb.AppendLine($"A {source.Type} page of this publisher's: \"{source.Title}\".");
        sb.AppendLine();
        sb.AppendLine(source.Text);
        sb.AppendLine("=== END OF THE PAGE ===");
        sb.AppendLine("The script makes this page's case: take the one idea of it that serves this viewer best. Use the research");
        sb.AppendLine("under it for a fact that makes the case plainer or more exact than the page does. Say nothing that neither");
        sb.AppendLine("the page, the Brief nor the research states: a figure, a product name or a claim appears only where one of");
        sb.Append("them states it, and a figure is written exactly as it is written there. Do not reprint the page's sentences.");
        return sb.ToString();
    }

    /// <summary>The names a scene may be from, as the writer is given them.</summary>
    public static string SourcesBlock(IReadOnlyList<string> names)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== WHAT A SCENE MAY BE FROM ===");
        foreach (var name in names) sb.AppendLine($"- {name}{MeaningOf(name)}");
        sb.AppendLine("Name the one the scene's claim comes from. A scene that makes no claim is from the page.");
        // The research block is the one a page is written from, and its fifth rule has a page name every
        // tool it carries evidence of. A script that did would be a list.
        sb.Append("Rule 5 of the research above is for a page. A script names only the tools its one case needs, and need not name any.");
        return sb.ToString();
    }

    private static string MeaningOf(string name) => name switch
    {
        FromThePage => ": the page above",
        FromYourSite => ": what this publisher states on their own site, under THE PUBLISHER'S OWN POSITIONS",
        FromTheBrief => ": what the operator states of the problem and the pitch",
        _ => ": the research passages from that site",
    };

    /// <summary>
    /// The reply format, strict: every field present, no other field, and a scene's source one of the
    /// names given and nothing else.
    /// </summary>
    public static string Schema(IReadOnlyList<string> names)
    {
        static JsonObject Text() => new() { ["type"] = "string" };
        static JsonObject Object(JsonObject properties) => new()
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray([.. properties.Select(p => (JsonNode)p.Key)]),
            ["additionalProperties"] = false,
        };

        var from = Text();
        from["enum"] = new JsonArray([.. names.Select(name => (JsonNode)name)]);
        return Object(new JsonObject
        {
            ["title"] = Text(),
            ["scenes"] = new JsonObject
            {
                ["type"] = "array",
                ["items"] = Object(new JsonObject
                {
                    ["say"] = Text(),
                    ["onScreen"] = Text(),
                    ["show"] = Text(),
                    ["from"] = from,
                }),
            },
            ["closing"] = Object(new JsonObject { ["say"] = Text(), ["show"] = Text() }),
            ["caption"] = Text(),
        }).ToJsonString();
    }

    // ---- the research ------------------------------------------------------------------------------

    /// <summary>The research a script is written from, and what its scenes may name.</summary>
    /// <param name="Create">The create with its research narrowed to this page's.</param>
    /// <param name="Evidence">The text of each source, by the name a scene gives it.</param>
    /// <param name="Warnings">What the operator is told of it.</param>
    public sealed record Research(
        GccCreateDto Create, IReadOnlyDictionary<string, string> Evidence, IReadOnlyList<string> Warnings)
    {
        /// <summary>The names a scene may be from, the page first.</summary>
        public IReadOnlyList<string> Names => [.. Evidence.Keys];
    }

    /// <summary>
    /// The research behind one page. A pillar and a blog are about every partner, so all of it. A tool
    /// page is about one product, so that partner's passages and no other's: a passage about another
    /// product is not evidence about this one.
    /// </summary>
    /// <param name="create">The create with what the searches returned merged into its research.</param>
    /// <param name="partnerUrls">The project's declared partners.</param>
    /// <param name="operatorsWords">The Brief, the topic and the notes as text.</param>
    /// <param name="onlyHosts">The sites the script may read, or null for all of them.</param>
    public static Research ResearchFor(
        GccCreateDto create, GccRepurposeSource source, IReadOnlyList<string> partnerUrls, string operatorsWords,
        IReadOnlyList<string>? onlyHosts = null)
    {
        var warnings = new List<string>();
        var research = GccResearchFetchService.Deserialize(create.ResearchJson);
        if (research is not null && GccGenerationCoordinator.WritesToolPages(source.Type))
        {
            var slice = GccPartnerToolSlices.ForProduct(create, partnerUrls, [], source.Name);
            if (slice is null)
            {
                warnings.Add(
                    $"{source.Name} is not one of this project's partners, so the script was written from its page "
                    + "and the Brief with no research about the product.");
            }

            research = research with { Quoteables = slice is null ? [] : [.. slice.Pages] };
            create = create with { ResearchJson = GccResearchFetchService.Serialize(research) };
        }

        if (research is not null && onlyHosts is not null)
        {
            research = OnlyFrom(research, onlyHosts);
            create = create with { ResearchJson = GccResearchFetchService.Serialize(research) };
        }

        // In the order they are listed to the writer. A dictionary keeps the order it was filled in.
        var evidence = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [FromThePage] = string.Join(Environment.NewLine, source.Title, source.Text),
        };
        if (research?.PublisherPositions is { Count: > 0 } positions)
        {
            evidence[FromYourSite] = string.Join(
                Environment.NewLine, positions.SelectMany(position => position.Paragraphs.Prepend(position.Heading)));
        }

        evidence[FromTheBrief] = operatorsWords;
        foreach (var site in GccPageResearch.PagesOf(research).GroupBy(page => GccRequiredToolMentions.HostKeyOf(page.Url)))
        {
            if (site.Key.Length == 0) continue;
            evidence[site.Key] = string.Join(
                Environment.NewLine,
                site.SelectMany(page => (page.Paragraphs ?? []).Prepend(page.Title ?? string.Empty)));
        }

        return new Research(create, evidence, warnings);
    }

    /// <summary>The research with every page that is not on one of these sites left out, whichever list it is in.</summary>
    private static GccResearchDocument OnlyFrom(GccResearchDocument research, IReadOnlyList<string> onlyHosts)
    {
        var wanted = onlyHosts
            .Select(GccRequiredToolMentions.HostKeyOf)
            .Where(host => host.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Wanted(string url) => wanted.Contains(GccRequiredToolMentions.HostKeyOf(url));
        return research with
        {
            Quoteables = [.. (research.Quoteables ?? []).Where(page => Wanted(page.Url))],
            CompetitorQuoteables = [.. (research.CompetitorQuoteables ?? []).Where(page => Wanted(page.Url))],
            SiteQuoteables = [.. (research.SiteQuoteables ?? []).Where(page => Wanted(page.Url))],
            PublisherPositions = [.. (research.PublisherPositions ?? []).Where(position => Wanted(position.Url))],
        };
    }

    // ---- the reply ---------------------------------------------------------------------------------

    /// <summary>The writer's reply.</summary>
    public sealed record Reply(string? Title, IReadOnlyList<ReplyScene>? Scenes, ReplyClosing? Closing, string? Caption);

    /// <summary>One scene of the reply.</summary>
    public sealed record ReplyScene(string? Say, string? OnScreen, string? Show, string? From);

    /// <summary>The last scene of the reply, whose words on screen are code's.</summary>
    public sealed record ReplyClosing(string? Say, string? Show);

    /// <summary>
    /// The reply, read. One that cannot be read, that leaves a part blank, or that names a source it was
    /// not given, is refused with the reason. Nothing is sent again.
    /// </summary>
    public static Reply Read(string? reply, IReadOnlyList<string> names) =>
        LlmResponseJsonParser.Parse<Reply>(
            reply ?? string.Empty,
            "the video script",
            Label,
            read =>
            {
                if (string.IsNullOrWhiteSpace(read.Title)) return "the reply carried no title";
                if (read.Scenes is not { Count: > 0 }) return "the reply carried no scenes";
                for (var i = 0; i < read.Scenes.Count; i++)
                {
                    var scene = read.Scenes[i];
                    if (string.IsNullOrWhiteSpace(scene?.Say)) return $"scene {i + 1} carried nothing to say";
                    if (string.IsNullOrWhiteSpace(scene.OnScreen)) return $"scene {i + 1} carried no words for the screen";
                    if (string.IsNullOrWhiteSpace(scene.Show)) return $"scene {i + 1} carried nothing to show";
                    if (!names.Contains(scene.From ?? string.Empty, StringComparer.Ordinal))
                        return $"scene {i + 1} is from \"{scene.From}\", which is not one of the sources it was given";
                }

                if (string.IsNullOrWhiteSpace(read.Closing?.Say)) return "the reply carried no closing words";
                if (string.IsNullOrWhiteSpace(read.Closing.Show)) return "the closing carried nothing to show";
                return string.IsNullOrWhiteSpace(read.Caption) ? "the reply carried no caption" : null;
            });

    // ---- the script as it is saved -----------------------------------------------------------------

    /// <summary>One scene as it is saved: when it starts, what is said, shown and read, and what it is from.</summary>
    public sealed record Scene(int StartSeconds, string Say, string OnScreen, string Show, string From);

    /// <summary>The page a script sends its viewer to. The address is null when the site's crawl does not hold the page.</summary>
    public sealed record Target(string Name, string? Url);

    /// <summary>A script as it is saved.</summary>
    /// <param name="Hook">The first scene's words, which are the first few seconds.</param>
    /// <param name="Words">How many words are spoken.</param>
    /// <param name="Seconds">About how long it reads.</param>
    public sealed record Saved(
        string Title,
        string Hook,
        string Length,
        string Shape,
        string OnCamera,
        IReadOnlyList<Scene> Scenes,
        string Caption,
        Target Target,
        int Words,
        int Seconds,
        IReadOnlyList<string> Warnings);

    /// <summary>
    /// The reply as a script: the closing scene added with the site's name on it, every scene timed from
    /// the words before it, and no em dash in any part.
    /// </summary>
    public static Saved Build(
        Reply reply, GccVideoScriptOptions options, Target target, string siteAddress, IReadOnlyList<string> warnings)
    {
        static string Clean(string? text) => GccEmDash.Clean(text?.Trim()).Text;

        var parts = reply.Scenes!
            .Select(scene => (Say: Clean(scene.Say), OnScreen: Clean(scene.OnScreen), Show: Clean(scene.Show), From: scene.From!))
            .Append((Say: Clean(reply.Closing!.Say), OnScreen: siteAddress, Show: Clean(reply.Closing.Show), From: FromTarget));

        var scenes = new List<Scene>();
        var words = 0;
        foreach (var part in parts)
        {
            scenes.Add(new Scene(SecondsFor(words), part.Say, part.OnScreen, part.Show, part.From));
            words += GccDraftGuard.WordCount(part.Say);
        }

        return new Saved(
            Clean(reply.Title),
            scenes[0].Say,
            options.Length == GccVideoLength.Short ? "short" : "long",
            options.Shape == GccVideoShape.Tall ? "tall" : "wide",
            options.OnCamera == GccVideoOnCamera.Me ? "me" : "voice",
            scenes,
            Clean(reply.Caption),
            target,
            words,
            SecondsFor(words),
            warnings);
    }

    /// <summary>How many em dashes a reply carried, for the run's record.</summary>
    public static int EmDashesIn(Reply reply) =>
        new[] { reply.Title, reply.Caption, reply.Closing?.Say, reply.Closing?.Show }
            .Concat((reply.Scenes ?? []).SelectMany(scene => new[] { scene.Say, scene.OnScreen, scene.Show }))
            .Sum(text => text?.Count(c => c == GccEmDash.Dash) ?? 0);

    /// <summary>About how many seconds a number of words takes to read aloud.</summary>
    internal static int SecondsFor(int words) =>
        (int)Math.Round(words / WordsPerSecond, MidpointRounding.AwayFromZero);

    // ---- the checks --------------------------------------------------------------------------------

    /// <summary>
    /// What a script is refused for, or null: an address of the writer's own, or a figure that nothing it
    /// was written from states.
    /// </summary>
    public static string? Refusal(Saved script, IReadOnlyDictionary<string, string> evidence)
    {
        foreach (var part in HeardOrRead(script))
        {
            if (Address().Match(part.Text) is { Success: true } address)
                return $"Refused: the {Label} carries an address of the writer's own ({address.Value}). Nothing was saved for it.";
        }

        var known = GccFigureGrammar.NumbersIn(string.Join(Environment.NewLine, evidence.Values));
        var unsupported = HeardOrRead(script)
            .SelectMany(part => GccFigureGrammar.Find(part.Text))
            .Where(figure => !known.Contains(figure.Value))
            .Select(figure => figure.Written)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return unsupported.Count == 0
            ? null
            : $"Refused: the {Label} states " + (unsupported.Count == 1 ? "a figure" : "figures")
                + $" found in neither the page it was written from, the Brief nor the research: {string.Join(", ", unsupported)}. "
                + "Nothing was saved for it.";
    }

    /// <summary>What a script is saved with that the operator should see before it goes anywhere.</summary>
    /// <param name="competitorNames">The project's competitors, none of which a script names.</param>
    public static IReadOnlyList<string> Warnings(
        Saved script, IReadOnlyDictionary<string, string> evidence, IReadOnlyList<string> competitorNames)
    {
        var lines = new List<string>();
        if (script.Length == "short" && script.Seconds > ShortMostSeconds)
            lines.Add($"This script reads in about {script.Seconds} seconds, and a short one is up to {ShortMostSeconds}.");
        if (script.Length == "long" && (script.Seconds < LongLeastSeconds || script.Seconds > LongMostSeconds))
            lines.Add($"This script reads in about {Minutes(script.Seconds)}, and a long one is 3 to 10 minutes.");
        if (script.Target.Url is null)
            lines.Add($"{script.Target.Name} was not found in your site's crawl, so this script has no target address. Publish and crawl the page, or type the address.");

        var brief = GccFigureGrammar.NumbersIn(evidence.GetValueOrDefault(FromTheBrief));
        for (var i = 0; i < script.Scenes.Count; i++)
        {
            var scene = script.Scenes[i];
            if (!evidence.TryGetValue(scene.From, out var from)) continue;
            var stated = GccFigureGrammar.NumbersIn(from);
            foreach (var figure in new[] { scene.Say, scene.OnScreen }.SelectMany(text => GccFigureGrammar.Find(text)))
            {
                if (stated.Contains(figure.Value) || brief.Contains(figure.Value)) continue;
                var line = $"Scene {i + 1} says it is from {scene.From}, which does not state {figure.Written}. Check where it comes from.";
                if (!lines.Contains(line)) lines.Add(line);
            }
        }

        foreach (var money in HeardOrRead(script).SelectMany(part => GccCurrencyGrammar.Find(part.Text)).Where(money => money.IsForeign))
            lines.Add($"{money.Written} is not in US dollars.");

        if (HeardOrRead(script).Any(part => GccCompetitorNames.Mentions(part.Text, competitorNames)))
            lines.Add("This script names one of the project's competitors.");
        return lines;
    }

    private static string Minutes(int seconds) => $"{seconds / 60}:{seconds % 60:00} minutes";

    /// <summary>Every part a viewer hears or reads. What a scene shows is for the person filming it.</summary>
    private static IEnumerable<(string Where, string Text)> HeardOrRead(Saved script)
    {
        yield return ("title", script.Title);
        yield return ("caption", script.Caption);
        for (var i = 0; i < script.Scenes.Count; i++)
        {
            yield return ($"scene {i + 1}", script.Scenes[i].Say);
            // The closing scene's words on screen are the site's name, put there by code.
            if (script.Scenes[i].From != FromTarget) yield return ($"scene {i + 1}", script.Scenes[i].OnScreen);
        }
    }

    [GeneratedRegex(@"https?://\S+|\bwww\.\S+", RegexOptions.IgnoreCase)]
    private static partial Regex Address();
}
