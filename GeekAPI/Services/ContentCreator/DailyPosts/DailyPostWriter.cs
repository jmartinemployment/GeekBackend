using System.Globalization;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>A day that cannot be written, in words the Planner and the log show as they are. Nothing of the day is saved.</summary>
public sealed class DailyPostRefusal(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>One passage a search of the partner's crawl returned, with the page it is from.</summary>
public sealed record DailyPostPassage(string Url, string Title, string Text);

/// <summary>A verified AI news article as GeekAPI knows it: its headline, publisher and date. Its text is not stored.</summary>
public sealed record DailyPostHeadline(string Headline, string? Publisher, DateTimeOffset? Published);

/// <summary>What a day is written from: the partner, the passages its crawl returned, and on a News day the headlines.</summary>
public sealed record DailyPostSources(string PartnerName, string PartnerUrl, Guid PartnerRunId, IReadOnlyList<DailyPostPassage> Passages, IReadOnlyList<DailyPostHeadline> Headlines)
{
    /// <summary>The text every figure in a post must come from.</summary>
    public string FigureSource(DateOnly day) => string.Join("\n",
        Passages.Select(p => $"{p.Title}\n{p.Text}").Concat(Headlines.Select(h => h.Headline))
            .Append(day.ToString("d MMMM yyyy", CultureInfo.InvariantCulture)));
}

/// <summary>
/// One place's post as written and checked: the words on its graphic and its caption with the closing lines. <see cref="Address"/> is the
/// link printed at the graphic's foot, as plain text; null prints the site's address (<see cref="DailyPostGraphics.Address"/>).
/// </summary>
public sealed record DailyPostWords(string Place, string Headline, string Burst, string Line, string Caption, string? Address = null);

/// <summary>
/// Writes one day's daily posts, one for each of <see cref="DailyPostPlaces.All"/>, from the partner's indexed crawl through the RAG
/// library's ordinary path: the project's corpora as <see cref="ProjectCorpora.LoadAsync"/> finds them, searched at
/// <see cref="RagLibraryTools.PassagesPerSearch"/> passages a search with the library's 0.55 quality floor (which
/// <see cref="HttpGeekCrawlerRagClient"/> sends on every query). A search that fails, or searches that return no passage at all, refuse
/// the day with the reason: nothing is written from nothing. On a News day the writer is also given the newest verified AI news
/// headlines; their articles' text is not stored, so a News post says only what a headline says.
/// <para>
/// One model call, through the provider Geek-Social-v2's agents use (<c>REPURPOSING_AGENT_PROVIDER</c>), returns the four posts through
/// a submit tool. Code adds the closing lines, then checks every post (<see cref="DailyPostCopyRules"/>) and lays out every graphic
/// (<see cref="DailyPostGraphics.Refusal"/>); what breaks a rule is sent back once to be fixed, and a day that still breaks one is refused
/// naming each rule.
/// </para>
/// </summary>
public sealed partial class DailyPostWriter(
    IGccOwnProjectRepository projects,
    IGeekCrawlerRagClient rag,
    IContentProviderFactory providers,
    RepurposingAgentSettings agents,
    DailyPostNews news,
    ILogger<DailyPostWriter> logger)
{
    public const string SubmitTool = "submit_posts";

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>The searches a day of each kind makes of the partner's crawl, each in plain words about the partner.</summary>
    public static IReadOnlyList<string> NeedsFor(string kind, string partner) => kind switch
    {
        DailyPostKinds.Problem =>
        [
            $"the problem {partner} solves and what goes wrong for a business without it",
            $"the frustrations and costs customers describe before they used {partner}",
        ],
        DailyPostKinds.Prize =>
        [
            $"the results and gains businesses get from using {partner}",
            $"what improves for a business after it starts using {partner}",
        ],
        DailyPostKinds.News => [$"what {partner} does and which businesses it helps"],
        _ => throw new ArgumentException($"\"{kind}\" is not a kind of daily post.", nameof(kind)),
    };

    /// <summary>The partner's name as a post says it: its address's first part, capitalised (cometly.com is Cometly).</summary>
    public static string PartnerNameOf(string partnerUrl)
    {
        var host = HostOf(partnerUrl);
        var first = host.Split('.')[0];
        return first.Length == 0 ? host : char.ToUpperInvariant(first[0]) + first[1..];
    }

    /// <summary>An address's host, lower case and without www., or the text itself when it is not an address.</summary>
    public static string HostOf(string url)
    {
        var text = url.Trim();
        var host = Uri.TryCreate(text, UriKind.Absolute, out var address) ? address.Host : text;
        host = host.ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }

    /// <summary>
    /// The indexed crawl <paramref name="day"/>'s partner is grounded on: the partner's own site among the partner crawls of the project
    /// that lists it, found through the RAG library's ordinary path, or a refusal naming why there is none. Nothing is searched or crawled.
    /// </summary>
    public async Task<(CorpusRun Run, string ProjectName)> PartnerCrawlAsync(Workspace workspace, DailyPostDayPartner day, CancellationToken ct)
    {
        var viewer = RepurposingRagAccess.ViewerOf(workspace.OwnerUserId, workspace.OperatorSince is not null);
        ProjectCorpora corpora;
        try
        {
            corpora = await ProjectCorpora.LoadAsync(projects, rag, viewer, day.ProjectId, ct).ConfigureAwait(false);
        }
        catch (RepurposeStepException ex)
        {
            throw new DailyPostRefusal($"The crawls of {day.Name}'s project could not be loaded: {ex.Message}", ex);
        }

        var host = HostOf(day.PartnerUrl);
        var run = corpora.Of(ProjectCorpora.Partner)
            .FirstOrDefault(r => r.Name.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(u => HostOf(u) == host))
            ?? throw new DailyPostRefusal($"Project '{corpora.ProjectName}' does not list {day.PartnerUrl} as a partner with an indexed crawl, so there is nothing to write {day.Name}'s posts from.");
        return (run, corpora.ProjectName);
    }

    /// <summary>The sources of <paramref name="day"/>: its partner's passages, and on a News day the headlines.</summary>
    public async Task<DailyPostSources> GroundAsync(Workspace workspace, DailyPostDayPartner dayPartner, string kind, DateOnly day, CancellationToken ct)
    {
        var (run, _) = await PartnerCrawlAsync(workspace, dayPartner, ct).ConfigureAwait(false);
        var partner = dayPartner.Name;
        var passages = new List<DailyPostPassage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var need in NeedsFor(kind, partner))
        {
            var answer = await rag.QueryAsync(new GeekCrawlerRagQuery(need, run.RunId, run.CrawlType, TopK: RagLibraryTools.PassagesPerSearch), ct).ConfigureAwait(false)
                ?? throw new DailyPostRefusal("The RAG library is not configured (GEEK_CRAWLER_RAG_URL), so the partner's crawl cannot be searched.");
            if (answer.Failed)
                throw new DailyPostRefusal($"The RAG library could not search {partner}'s crawl ({run.RunId}): {answer.Error ?? "no reason given"}.");
            foreach (var page in answer.Pages)
            {
                foreach (var paragraph in page.Paragraphs.Where(p => !string.IsNullOrWhiteSpace(p)))
                {
                    if (seen.Add(paragraph.Trim())) passages.Add(new DailyPostPassage(page.Url, page.Title, paragraph.Trim()));
                }
            }
        }

        if (passages.Count == 0)
            throw new DailyPostRefusal(
                $"{partner}'s crawl ({run.RunId}) returned no passage above the quality floor for any of the {kind} searches, so nothing was written.");

        var headlines = kind == DailyPostKinds.News ? await news.RecentAsync(day, ct).ConfigureAwait(false) : [];
        if (kind == DailyPostKinds.News && headlines.Count == 0)
            throw new DailyPostRefusal($"No verified AI news headline from the week before {day:yyyy-MM-dd} is stored, so the News posts cannot be written.");

        logger.LogInformation(
            "Daily posts for {Day} ({Kind}) are written from {Passages} passages of {Partner}'s crawl {RunId} and {Headlines} headlines.",
            day, kind, passages.Count, partner, run.RunId, headlines.Count);
        return new DailyPostSources(partner, dayPartner.PartnerUrl, run.RunId, passages, headlines);
    }

    /// <summary>
    /// The day's four posts, each checked and each graphic laid out, or a refusal naming every rule still broken. With
    /// <paramref name="landingUrl"/> (the plan's landing page), each caption carries "Learn more: " and that address on its own line just
    /// before the closing lines, added here once and never by the writer.
    /// </summary>
    public async Task<IReadOnlyList<DailyPostWords>> WriteAsync(DailyPostSources sources, string kind, DateOnly day, string? landingUrl, CancellationToken ct)
    {
        var provider = agents.Provider is { } chosen
            ? providers.GetToolCalling(chosen)
            : throw new DailyPostRefusal(agents.Unconfigured);

        var tool = new LlmTool(SubmitTool, "Submits the day's four posts, one for each place.", SubmitSchema);
        var messages = new List<ToolTurnMessage> { new ToolTurnUserMessage(Brief(sources, kind, day)) };
        var figureSource = sources.FigureSource(day);
        var orangeLine = DailyPostGraphics.OrangeLine(kind, sources.PartnerName);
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

            var call = reply.Calls.FirstOrDefault(c => c.Name == SubmitTool)
                ?? throw new DailyPostRefusal("The writer did not submit the posts.");
            var (posts, refusal) = Read(call.ArgumentsJson, landingUrl);
            problems = refusal is not null ? [refusal] : posts!.SelectMany(p => ProblemsOf(p, figureSource, orangeLine, landingUrl)).ToList();
            logger.LogInformation("Daily posts for {Day}, attempt {Attempt} ({Model}): {Problems} broken rule(s).", day, attempt, reply.ModelUsed, problems.Count);
            if (problems.Count == 0) return posts!;

            messages.Add(new ToolTurnAssistantMessage(reply.Text, reply.Calls));
            messages.Add(new ToolTurnResultMessage(call.Id, call.Name,
                "These rules are broken. Fix every one and submit all four posts again:\n- " + string.Join("\n- ", problems), IsError: true));
        }

        throw new DailyPostRefusal($"The posts for {day:yyyy-MM-dd} still break these rules after one revision: {string.Join(" ", problems)}");
    }

    /// <summary>Every rule one post breaks: the copy rules (with the plan's landing page, if any), and whether its graphic's words fit its size.</summary>
    public static IReadOnlyList<string> ProblemsOf(DailyPostWords post, string figureSource, string orangeLine, string? landingUrl = null)
    {
        var problems = DailyPostCopyRules.Check(new DailyPostText(post.Place, post.Caption, post.Headline, post.Burst, post.Line), figureSource, landingUrl)
            .Select(p => $"{PlaceWords(post.Place)}: {p}").ToList();
        if (DailyPostGraphics.Refusal(post, orangeLine) is { } fit) problems.Add($"{PlaceWords(post.Place)}: {fit}");
        return problems;
    }

    /// <summary>
    /// The four posts the writer submitted, each caption with the landing line (when <paramref name="landingUrl"/> is given) and the closing
    /// lines added, or why they cannot be read.
    /// </summary>
    internal static (IReadOnlyList<DailyPostWords>? Posts, string? Refusal) Read(string argumentsJson, string? landingUrl = null)
    {
        Submitted? submitted;
        try
        {
            submitted = JsonSerializer.Deserialize<Submitted>(argumentsJson, Web);
        }
        catch (JsonException)
        {
            return (null, "The submitted posts are not the JSON the tool asks for.");
        }

        var posts = submitted?.Posts ?? [];
        var missing = DailyPostPlaces.All.Where(place => posts.Count(p => p.Place == place) != 1).ToList();
        if (missing.Count > 0 || posts.Count != DailyPostPlaces.All.Count)
            return (null, $"Submit exactly one post for each of {string.Join(", ", DailyPostPlaces.All)}.");

        return (DailyPostPlaces.All.Select(place => posts.Single(p => p.Place == place)).Select(p => new DailyPostWords(
            p.Place!, (p.Headline ?? "").Trim(), (p.Burst ?? "").Trim(), (p.Line ?? "").Trim(), DailyPostCopyRules.WithClosing(p.Caption ?? "", landingUrl))).ToList(), null);
    }

    public static string PlaceWords(string place) => place switch
    {
        PostPlatforms.Facebook => "Facebook Page",
        PostPlatforms.Instagram => "Instagram",
        PostPlatforms.LinkedIn => "LinkedIn Page",
        PostPlatforms.GoogleBusiness => "Google Business Profile",
        _ => place,
    };

    private sealed record Submitted(List<SubmittedPost>? Posts);

    private sealed record SubmittedPost(string? Place, string? Headline, string? Burst, string? Line, string? Caption);

    internal static readonly string SubmitSchema = $$"""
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
                  "burst": { "type": "string", "description": "The words on the orange starburst: two to {{DailyPostCopyRules.MaxBurstWords}} words." },
                  "line": { "type": "string", "description": "One full sentence drawn under the picture, at most {{DailyPostCopyRules.MaxLineCharacters}} characters." },
                  "caption": { "type": "string", "description": "The caption in full sentences, without a Learn more line, the call to action or the site's address, which code adds." }
                },
                "required": ["place", "headline", "burst", "line", "caption"],
                "additionalProperties": false
              }
            }
          },
          "required": ["posts"],
          "additionalProperties": false
        }
        """;

    private const string System = """
        You write the daily social posts of Geek @ Your Spot, Jeff Martin's one-person AI integration consultancy for small businesses in
        Miami-Dade, Broward and Palm Beach. Each post is an organic post that looks like an ad: a graphic with a short headline, a few words
        on an orange starburst and one sentence, beside the Geek @ Your Spot robot, and a caption. You write the words only; code draws the
        graphic, adds the logo, and adds the call to action and the site's address to the graphic and to the end of each caption.

        Rules for every word you write, on the graphic and in the caption:
        - Full sentences in the caption and in the line. Each caption line ends with a full stop, a question mark or an exclamation mark.
          No lists, no bullets, no headings, no labels.
        - Never use an em dash, an en dash or any other dash, and never a hyphen as a dash. Use a comma, a colon or a full stop.
        - Say "small businesses". Never write "SMB" or "SMBs".
        - Write the company's name exactly as Geek @ Your Spot, and name it in every caption.
        - Plain text only: no markup, no asterisks, no hashtags, no emoji, no link. Never write http, https or www. If an address is
          needed at all, write it as plain text such as cometly.com.
        - Never write the call to action "Get Your Free AI Assessment" or geekatyourspot.com, and never a "Learn more:" line: code adds
          them.
        - Every figure (a number, a percentage, an amount, a length of time) must be word for word in the passages or headlines you are
          given. If you are not sure, use no figure.
        - Say only what the passages or headlines support. Never invent a customer, a result or a feature.
        - A made-up person is marked as an example inside the sentence that names them ("Take a bakery owner in Hialeah, for example,").
          Never write "Hypothetical" and never add a small-print line.
        - Speak to small business owners in South Florida, in Jeff's plain, helpful voice.
        """;

    /// <summary>The day's request: its kind, the partner, the passages and headlines, and what each place takes.</summary>
    internal static string Brief(DailyPostSources sources, string kind, DateOnly day)
    {
        var text = new StringBuilder();
        text.AppendLine(CultureInfo.InvariantCulture, $"Write the four posts for {day.ToString("dddd d MMMM yyyy", CultureInfo.InvariantCulture)}.");
        text.AppendLine(kind switch
        {
            DailyPostKinds.Problem => $"Today is a Problem day: show one problem {sources.PartnerName} solves, as a small business feels it, and that Geek @ Your Spot helps small businesses solve it with {sources.PartnerName}.",
            DailyPostKinds.Prize => $"Today is a Prize day: show what a small business gains by solving its problem with {sources.PartnerName}, and that Geek @ Your Spot helps small businesses set it up.",
            _ => $"Today is a News day: share one AI news headline below that matters to small businesses, say only what the headline says and name its publisher, then tie it to what a small business can do, with {sources.PartnerName} where it fits, and Geek @ Your Spot's help. Only the headlines are known, not the articles.",
        });
        text.AppendLine();
        text.AppendLine(CultureInfo.InvariantCulture, $"Passages from {sources.PartnerName}'s own site ({DailyPostWriter.HostOf(sources.PartnerUrl)}), as its crawl returned them:");
        var number = 1;
        foreach (var passage in sources.Passages)
            text.AppendLine(CultureInfo.InvariantCulture, $"[{number++}] {passage.Title}: {passage.Text}");
        if (sources.Headlines.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("Verified AI news headlines from the past week (headline only):");
            foreach (var headline in sources.Headlines)
                text.AppendLine(CultureInfo.InvariantCulture,
                    $"- \"{headline.Headline}\"{(headline.Publisher is { Length: > 0 } p ? $", {p}" : "")}{(headline.Published is { } at ? $", {at:yyyy-MM-dd}" : "")}");
        }

        text.AppendLine();
        text.AppendLine("Each place takes:");
        text.AppendLine("- facebook (Facebook Page): a caption of 60 to 120 words in two or three short paragraphs, warm and conversational.");
        text.AppendLine("- instagram: a caption of 50 to 100 words in short paragraphs; its link lives in the bio, so mention no address.");
        text.AppendLine("- linkedin (LinkedIn Page): a caption of 80 to 150 words, professional, for owners and managers.");
        text.AppendLine("- google_business (Google Business Profile): a caption of 40 to 80 words, local and direct.");
        text.AppendLine("The same idea on all four, each in its own words. Each headline is different from the others.");
        return text.ToString();
    }
}
