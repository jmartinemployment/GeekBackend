using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Tools;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Social.Content;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.GeekCrawler;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// One day of a test campaign as it is asked for: the kind (Problem or Prize, whose orange line names the tool), the Use Case and its
/// top tool, Jeff's page about the tool (the landing line of every caption), optionally the tool's own site (else found among the
/// operator's projects by the tool's name), the operator's project whose site crawls hold Jeff's page (looked through newest first,
/// then <see cref="SiteRunId"/> when it is named), and the robot. With <see cref="Check"/>, only the grounding is found and said:
/// nothing is written, drawn or saved.
/// </summary>
public sealed record CampaignDayRequest(
    string? Kind, string? UseCase, string? Tool, string? ToolPageUrl, string? ToolSiteUrl = null, Guid? SiteProjectId = null,
    Guid? MascotMediaId = null, bool Check = false, Guid? SiteRunId = null);

/// <summary>
/// A campaign day's graphics drawn again: for one place or all, and for that place a new headline when one is given. With
/// <see cref="Callouts"/> (the whole day only), the day's three starburst callouts, A, B and C, are replaced; with <see cref="Places"/>,
/// each place named gets its new headline and its new caption words (the caption without its "Learn more:" line and its closing lines,
/// which code keeps). The orange lines, the tool page, the slots and the states are kept. With <see cref="Check"/>, every check runs and
/// nothing is drawn or saved: the answer is the drafts as they would be.
/// </summary>
public sealed record CampaignRedrawRequest(
    string? Place = null, string? Headline = null, IReadOnlyList<string>? Callouts = null, IReadOnlyDictionary<string, CampaignPlaceCopy>? Places = null,
    bool Check = false);

/// <summary>One place's new words on a campaign day: its headline, and its caption's words without the lines code adds.</summary>
public sealed record CampaignPlaceCopy(string? Headline = null, string? Caption = null);

/// <summary>One draft of a campaign day as it is to be drawn again: its words on the graphic and in the caption, and its callout.</summary>
public sealed record CampaignRedrawn(AgentRunDraft Draft, DailyPostWords Words, string Callout, string OrangeLine);

/// <summary>How a campaign day ended: its drafts, or only its grounding when it was a check.</summary>
public sealed record CampaignDayOutcome(
    string Campaign, DateOnly Day, string Kind, string Tool, string UseCase, IReadOnlyList<string> Grounding, int Passages,
    IReadOnlyList<string> Callouts, IReadOnlyList<AgentRunDraft> Drafts);

/// <summary>
/// Writes one day of a test campaign (Jeff, 9 Dec 2026) through the daily posts' machinery: grounded through GeekAPI's RAG path on Jeff's
/// page about the tool (the newest crawl of his site) and on the tool's own site when a project of the operator lists it with an indexed
/// crawl (the passages per search and quality floor of the daily posts); written in one model call; checked by the copy rules with the
/// tool page as the landing line; drawn in the approved daily layout once for each place and callout; and saved as twelve campaign
/// drafts waiting for approval, one for each place at 9:00 AM (A), 12:30 PM (B) and 6:00 PM (C) in New York time. A day with nothing
/// to ground it is refused, naming why; nothing is invented.
/// </summary>
public sealed partial class CampaignDays(
    SitePages sitePages,
    IGccOwnProjectRepository projects,
    IGeekCrawlerRagClient rag,
    DailyPostWriter writer,
    DailyPostGraphics graphics,
    IDailyDraftStore drafts,
    IDailyPostPlanStore plans,
    IAgentRunNotifier notifier,
    IAgentRunDraftStore draftStore,
    ToolPageLinks pageLinks,
    ILogger<CampaignDays> logger)
{
    public const string TimeZone = "America/New_York";
    private const int MaxPagePassages = 8;
    /// <summary>How many of the site's crawls, newest first, are looked through for Jeff's page about the tool.</summary>
    private const int MaxSiteCrawls = 12;
    private const int MinPassageCharacters = 40;
    private const int MinJoinedCharacters = 280;
    private const int MaxPassageCharacters = 900;
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex CampaignName();

    /// <summary>Why the request cannot be written, or null when it can.</summary>
    public static string? Problem(string campaign, CampaignDayRequest? request)
    {
        if (!CampaignName().IsMatch(campaign ?? "")) return "A campaign is named in lower-case letters, digits and hyphens, such as test-week-1.";
        if (request is null) return "A campaign day is required.";
        if (request.Kind is not (DailyPostKinds.Problem or DailyPostKinds.Prize))
            return "A campaign day is a Problem or a Prize day: its orange line names the tool.";
        if (string.IsNullOrWhiteSpace(request.UseCase) || request.UseCase.Trim().Length > CampaignLimits.MaxUseCaseCharacters) return "A campaign day names its Use Case.";
        var tool = new NewDailyPostPartner(request.Tool ?? "", request.ToolSiteUrl ?? "https://example.com", request.ToolPageUrl);
        if (DailyPostRotationLimits.Problem(new SaveDailyPostRotationCommand(new DateOnly(2026, 1, 1), [tool])) is { } toolProblem) return toolProblem;
        if (request.ToolPageUrl is null || !Uri.TryCreate(request.ToolPageUrl, UriKind.Absolute, out var page)
            || DailyPostWriter.HostOf(request.ToolPageUrl) != DailyPostCopyRules.SiteAddress || !page.AbsolutePath.StartsWith("/tools/", StringComparison.Ordinal))
            return $"A campaign day names the tool's page on {DailyPostCopyRules.SiteAddress}, under /tools/.";
        if (ToolPageProblem(request.Tool!, request.ToolPageUrl) is { } wrongPage) return wrongPage;
        if (request.SiteProjectId is null || request.SiteProjectId == Guid.Empty) return "A campaign day names the operator's project whose site crawl holds the tool's page.";
        return null;
    }

    public async Task<CampaignDayOutcome> WriteAsync(Workspace workspace, string campaign, DateOnly day, CampaignDayRequest request, CancellationToken ct)
    {
        var kind = request.Kind!;
        var tool = request.Tool!.Trim();
        var useCase = request.UseCase!.Trim();
        var sources = await GroundAsync(workspace, request, kind, ct).ConfigureAwait(false);
        if (request.Check) return new CampaignDayOutcome(campaign, day, kind, tool, useCase, sources.Grounding, sources.Passages.Count, [], []);

        var mascot = request.MascotMediaId;
        if (mascot is null)
        {
            var listed = await plans.ListAsync(workspace.Id, ct).ConfigureAwait(false);
            mascot = listed.IsSuccess ? listed.Value!.Select(p => p.MascotMediaId).FirstOrDefault(m => m is not null) : null;
        }

        var art = await graphics.ArtAsync(workspace.Id, mascot, ct).ConfigureAwait(false);
        // The tool page, printed at each graphic's foot when it answers 200 there; the site's address otherwise.
        var address = await pageLinks.VerifiedAsync(sources.ToolPageUrl, ct).ConfigureAwait(false);
        var words = await writer.WriteCampaignAsync(sources, kind, day, ct, address).ConfigureAwait(false);
        var orangeLine = DailyPostGraphics.OrangeLine(kind, tool);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);

        var staged = new List<Guid>();
        try
        {
            var drafted = new List<NewCampaignDraft>();
            foreach (var place in words.Places)
            {
                for (var i = 0; i < CampaignVariants.All.Count; i++)
                {
                    var variant = CampaignVariants.All[i];
                    var callout = words.Callouts[i];
                    var post = place.With(callout) with { Address = address };
                    var (mediaId, heroShare) = await graphics.StageAsync(workspace.Id, post, art, day, ct, variant).ConfigureAwait(false);
                    staged.Add(mediaId);
                    var size = DailyPostGraphics.SizeOf(post.Place);
                    var graphic = JsonSerializer.SerializeToElement(new
                    {
                        headline = post.Headline,
                        orangeLine,
                        tagline = DailyPostGraphics.Tagline,
                        burst = callout,
                        line = post.Line,
                        address = DailyPostGraphics.AddressOf(post),
                        width = size.Width,
                        height = size.Height,
                        heroShare = Math.Round(heroShare, 3),
                        logo = art.LogoName,
                        mascot = art.MascotName,
                        partner = tool,
                        campaign,
                        variant,
                        callouts = words.Callouts,
                        sources = new { grounding = sources.Grounding, passages = sources.Passages.Count, toolPage = sources.ToolPageUrl },
                    }, Web);
                    drafted.Add(new NewCampaignDraft(post.Place, variant, callout, CampaignVariants.PlannedAt(day, variant, zone), post.Headline, post.Caption, mediaId, graphic));
                }
            }

            var saved = await drafts.SaveCampaignAsync(workspace.Id, new SaveCampaignDraftsCommand(campaign, day, kind, tool, useCase, drafted), ct)
                .ConfigureAwait(false);
            if (!saved.IsSuccess) throw new DailyPostRefusal($"The campaign day's drafts could not be saved: {saved.Error}");
            staged.Clear();
            foreach (var draft in saved.Value!) await notifier.DraftUpdatedAsync(workspace.Id, draft.Id, CancellationToken.None).ConfigureAwait(false);
            LogWritten(campaign, day, tool, saved.Value!.Count);
            return new CampaignDayOutcome(campaign, day, kind, tool, useCase, sources.Grounding, sources.Passages.Count, words.Callouts, saved.Value!);
        }
        finally
        {
            foreach (var mediaId in staged) await graphics.AbandonAsync(workspace.Id, mediaId).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Draws a campaign day's graphics again (Jeff, 9 Dec 2026), for every place or for <see cref="CampaignRedrawRequest.Place"/>, in the
    /// approved layout with the plan's art as it is now, each keeping its callout, its line, its caption and its orange line exactly; with
    /// <see cref="CampaignRedrawRequest.Headline"/>, that place's headline is replaced first, held to the copy rules and checked to fit
    /// with each callout. The drafts are saved with their new graphics in one write and wait for approval as before. Only drafts waiting
    /// for approval are drawn again: an approved one may already be scheduled. The writer is not asked anything; the old graphics stay on
    /// the media server.
    /// </summary>
    public async Task<IReadOnlyList<(AgentRunDraft Before, AgentRunDraft After)>> RedrawAsync(
        Workspace workspace, string campaign, DateOnly day, CampaignRedrawRequest request, CancellationToken ct)
    {
        if (RedrawProblem(request) is { } asked) throw new DailyPostRefusal(asked);
        var listed = await draftStore.ListAsync(workspace.Id, GeekApplication.Models.Workspaces.StoreLimits.MaxListLimit, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) throw new DailyPostRefusal($"The drafts could not be read: {listed.Error}");
        // The drafts written for the day, wherever they were moved (migration 0135): each is drawn again where it stands, its time kept.
        var chosen = listed.Value!.Where(d => d.Method == AgentRunDraftMethods.CampaignPost && d.Campaign == campaign && d.WrittenFor == day
                && (request.Place is null || d.Platform == request.Place))
            .OrderBy(d => d.Platform, StringComparer.Ordinal).ThenBy(d => d.Variant, StringComparer.Ordinal).ToList();
        if (chosen.Count == 0)
            throw new DailyPostRefusal($"Campaign {campaign} has no draft for {day:yyyy-MM-dd}{(request.Place is null ? "" : $" on {request.Place}")}.");
        if (chosen.FirstOrDefault(d => d.ReviewState != DraftReviewStates.Waiting) is { } moved)
            throw new DailyPostRefusal($"The {moved.Platform} {moved.Variant} draft is {moved.ReviewState}, not waiting for approval, so the day was not drawn again.");

        var kinds = chosen.Select(d => (d.PostKind, d.Tool, d.UseCase)).Distinct().ToList();
        if (kinds.Count != 1 || kinds[0].PostKind is null || kinds[0].Tool is null || kinds[0].UseCase is null)
            throw new DailyPostRefusal("The day's drafts do not share one kind, tool and Use Case, so they were not drawn again.");
        var (kind, tool, useCase) = (kinds[0].PostKind!, kinds[0].Tool!, kinds[0].UseCase!);

        // The tool page every caption of the day names (its "Learn more:" line): one page, the tool's own. It is printed at each graphic's
        // foot, in full, when it answers 200 there; otherwise the graphic keeps the site's address.
        var pages = chosen.Select(d => LandingOf(d.BodyText)).Distinct(StringComparer.Ordinal).ToList();
        if (pages.Count != 1 || pages[0] is null)
            throw new DailyPostRefusal($"The day's captions do not name one tool page ({string.Join(", ", pages.Select(p => p ?? "none"))}), so they were not drawn again.");
        var toolPage = pages[0]!;
        if (ToolPageProblem(tool, toolPage) is { } wrongPage) throw new DailyPostRefusal(wrongPage);
        var address = await pageLinks.VerifiedAsync(toolPage, ct).ConfigureAwait(false);

        var (planned, problems) = PlanRedraw(chosen, request, kind, tool, toolPage, address);
        if (problems.Count > 0) throw new DailyPostRefusal(string.Join(" ", problems));
        if (request.Check)
            return planned.Select(p => (p.Draft, p.Draft with { Title = p.Words.Headline, BodyText = p.Words.Caption, Callout = p.Callout })).ToList();

        var mascot = (await plans.ListAsync(workspace.Id, ct).ConfigureAwait(false)) is { IsSuccess: true } read
            ? read.Value!.Select(p => p.MascotMediaId).FirstOrDefault(m => m is not null)
            : null;
        var art = await graphics.ArtAsync(workspace.Id, mascot, ct).ConfigureAwait(false);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZone);
        var staged = new List<Guid>();
        try
        {
            var redrawn = new List<NewCampaignDraft>(planned.Count);
            var callouts = planned.Where(p => p.Draft.Platform == planned[0].Draft.Platform).OrderBy(p => p.Draft.Variant, StringComparer.Ordinal)
                .Select(p => p.Callout).ToList();
            foreach (var (draft, post, callout, orangeLine) in planned)
            {
                var (mediaId, heroShare) = await graphics.StageAsync(workspace.Id, post, art, day, ct, draft.Variant).ConfigureAwait(false);
                staged.Add(mediaId);
                var graphic = draft.Graphic is { } kept && JsonNode.Parse(kept.GetRawText()) is JsonObject held ? held : new JsonObject();
                graphic["headline"] = post.Headline;
                graphic["burst"] = callout;
                if (request.Callouts is not null) graphic["callouts"] = new JsonArray(callouts.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
                graphic["orangeLine"] = orangeLine;
                graphic["heroShare"] = Math.Round(heroShare, 3);
                graphic["logo"] = art.LogoName;
                graphic["mascot"] = art.MascotName;
                graphic["address"] = DailyPostGraphics.AddressOf(post);
                // Saved onto the draft written for this day, place and variant, which keeps the time it stands at; the variant's slot is
                // only where a draft not found would go.
                redrawn.Add(new NewCampaignDraft(draft.Platform, draft.Variant!, callout, CampaignVariants.PlannedAt(day, draft.Variant!, zone), post.Headline,
                    post.Caption, mediaId, JsonSerializer.SerializeToElement(graphic, Web)));
            }

            var saved = await drafts.SaveCampaignAsync(workspace.Id, new SaveCampaignDraftsCommand(campaign, day, kind, tool, useCase, redrawn), ct)
                .ConfigureAwait(false);
            if (!saved.IsSuccess) throw new DailyPostRefusal($"The redrawn drafts could not be saved: {saved.Error}");
            staged.Clear();
            foreach (var draft in saved.Value!) await notifier.DraftUpdatedAsync(workspace.Id, draft.Id, CancellationToken.None).ConfigureAwait(false);
            LogRedrawn(campaign, day, saved.Value!.Count, request.Headline ?? (request.Places is null ? null : "per place"));
            return chosen.Select(before => (before, saved.Value!.Single(after => after.Platform == before.Platform && after.Variant == before.Variant))).ToList();
        }
        finally
        {
            foreach (var mediaId in staged) await graphics.AbandonAsync(workspace.Id, mediaId).ConfigureAwait(false);
        }
    }

    /// <summary>Why a redraw request cannot be followed as it is asked, or null when it can.</summary>
    public static string? RedrawProblem(CampaignRedrawRequest request)
    {
        if (request.Headline is not null && request.Place is null) return "A new headline names the place it is for.";
        if (request.Places is not null && (request.Place is not null || request.Headline is not null))
            return "New words for several places are asked for the whole day, without a place or a headline of its own.";
        if (request.Callouts is not null && request.Place is not null)
            return "The callouts are the day's, the same on every place: draw the whole day to change them.";
        if (request.Callouts is not null && request.Callouts.Count != CampaignVariants.All.Count)
            return $"A day has {CampaignVariants.All.Count} callouts, A, B and C.";
        if (request.Places?.Keys.FirstOrDefault(place => !DailyPostPlaces.All.Contains(place)) is { } unknown)
            return $"{unknown} is not a place; a place is one of {string.Join(", ", DailyPostPlaces.All)}.";
        return null;
    }

    /// <summary>
    /// The day's drafts as they are to be drawn again, or every rule the new words break: each place's headline and caption (one for its
    /// three slots, so the callout alone differs between A, B and C), the day's callouts, and the link at the foot, held to the campaign's
    /// checks (the copy rules with the tool page as the landing line, three different callouts of 3 to 6 words, and the layout at every
    /// place with every callout). New words add no figure: the day's own words are what any figure is checked against. With no new words
    /// at all, only the layout is checked, with the link at the foot.
    /// </summary>
    public static (IReadOnlyList<CampaignRedrawn> Planned, IReadOnlyList<string> Problems) PlanRedraw(
        IReadOnlyList<AgentRunDraft> chosen, CampaignRedrawRequest request, string kind, string tool, string toolPage, string? address)
    {
        var problems = new List<string>();
        var planned = new List<CampaignRedrawn>();
        var figureSource = string.Join("\n", chosen.Select(d => $"{d.BodyText}\n{d.Title}\n{LineOf(d)}").Distinct(StringComparer.Ordinal));
        string CalloutOf(AgentRunDraft d) => request.Callouts is { } callouts
            ? callouts[CampaignVariants.All.ToList().IndexOf(d.Variant ?? "")].Trim()
            : d.Callout ?? "";
        foreach (var draft in chosen)
        {
            if (draft.Variant is null || !CampaignVariants.All.Contains(draft.Variant)) { problems.Add($"The {draft.Platform} draft has no variant."); continue; }
            var copy = request.Places is { } places && places.TryGetValue(draft.Platform, out var given) ? given : null;
            var headline = (copy?.Headline ?? (request.Place == draft.Platform ? request.Headline : null) ?? draft.Title ?? "").Trim();
            var caption = copy?.Caption is { } words ? DailyPostCopyRules.WithClosing(words, toolPage) : draft.BodyText;
            var orangeLine = OrangeLineOf(draft) ?? DailyPostGraphics.OrangeLine(kind, tool);
            var post = new DailyPostWords(draft.Platform, headline, CalloutOf(draft), LineOf(draft) ?? "", caption, address);
            if (LineOf(draft) is null) problems.Add($"The {draft.Platform} {draft.Variant} draft keeps no record of its line.");
            planned.Add(new CampaignRedrawn(draft, post, post.Burst, orangeLine));
        }

        var changed = request.Callouts is not null || request.Places is not null || request.Headline is not null;
        if (changed && planned.Count > 0)
        {
            // Checked as the writer's words are: one headline and one caption for each place, and the day's callouts in order.
            var byPlace = planned.GroupBy(p => p.Draft.Platform).ToList();
            foreach (var place in byPlace.Where(g => g.Select(p => (p.Words.Headline, p.Words.Caption)).Distinct().Count() > 1))
                problems.Add($"{DailyPostWriter.PlaceWords(place.Key)}: its three slots do not share one headline and one caption.");
            var callouts = byPlace[0].OrderBy(p => p.Draft.Variant, StringComparer.Ordinal).Select(p => p.Callout).ToList();
            var dayWords = new CampaignDayWords(byPlace.Select(g => g.First()).Select(p => new CampaignPlaceWords(p.Draft.Platform, p.Words.Headline, p.Words.Line, p.Words.Caption)).ToList(), callouts);
            problems.AddRange(DailyPostWriter.CampaignProblems(dayWords, figureSource, toolPage, address, kind, tool));
        }
        else
        {
            foreach (var p in planned)
                if (DailyPostGraphics.Refusal(p.Words) is { } fits) problems.Add($"{DailyPostWriter.PlaceWords(p.Draft.Platform)} {p.Draft.Variant}: {fits}");
        }

        return (planned, problems.Distinct(StringComparer.Ordinal).ToList());
    }

    private static string? LineOf(AgentRunDraft draft) =>
        draft.Graphic is { ValueKind: JsonValueKind.Object } g && g.TryGetProperty("line", out var line) ? line.GetString() : null;

    private static string? OrangeLineOf(AgentRunDraft draft) =>
        draft.Graphic is { ValueKind: JsonValueKind.Object } g && g.TryGetProperty("orangeLine", out var orange) ? orange.GetString() : null;

    /// <summary>
    /// Why <paramref name="toolPageUrl"/> cannot be the page of <paramref name="tool"/>, or null when it can: a page under /tools/ on Jeff's
    /// site whose last part names the tool (gohighlevel for GoHighLevel, google-performance-max for Performance Max). A page of another
    /// tool, or a Use Case page, is refused before anything is written or drawn.
    /// </summary>
    public static string? ToolPageProblem(string tool, string? toolPageUrl)
    {
        if (toolPageUrl is null || !Uri.TryCreate(toolPageUrl, UriKind.Absolute, out var page)
            || DailyPostWriter.HostOf(toolPageUrl) != DailyPostCopyRules.SiteAddress || !page.AbsolutePath.StartsWith("/tools/", StringComparison.Ordinal))
            return $"A campaign day names {tool}'s own page on {DailyPostCopyRules.SiteAddress}, under /tools/.";
        static string Plain(string text) => Regex.Replace(text.ToLowerInvariant(), "[^a-z0-9]", "");
        var name = Plain(tool);
        var last = Plain(page.AbsolutePath.TrimEnd('/').Split('/').Last());
        return name.Length > 0 && last.Length > 2 && (last.Contains(name, StringComparison.Ordinal) || name.Contains(last, StringComparison.Ordinal))
            ? null
            : $"{toolPageUrl} is not {tool}'s own page: its last part names another tool.";
    }

    /// <summary>
    /// The landing page a caption's "Learn more:" line names, returned as an <c>https://</c> address for verification and rule checks
    /// whether the caption carries plain URL text (<c>geekatyourspot.com/tools/...</c>) or a legacy <c>https://</c> line.
    /// </summary>
    internal static string? LandingOf(string caption)
    {
        var at = caption.LastIndexOf(DailyPostCopyRules.LearnMore, StringComparison.Ordinal);
        if (at < 0) return null;
        var rest = caption[(at + DailyPostCopyRules.LearnMore.Length)..];
        var end = rest.IndexOf('\n', StringComparison.Ordinal);
        var raw = (end < 0 ? rest : rest[..end]).Trim();
        if (raw.Length == 0) return null;
        if (raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return raw;
        return $"https://{raw}";
    }

    /// <summary>
    /// The day's sources: Jeff's page about the tool from the newest crawl of his site, read whole from the RAG library, and the tool's
    /// own site searched through its partner crawl when a project of the operator lists it with one. Each is said in
    /// <see cref="CampaignSources.Grounding"/>, found or why not; with neither, the day is refused.
    /// </summary>
    public async Task<CampaignSources> GroundAsync(Workspace workspace, CampaignDayRequest request, string kind, CancellationToken ct)
    {
        var viewer = RepurposingRagAccess.ViewerOf(workspace.OwnerUserId, workspace.OperatorSince is not null);
        var tool = request.Tool!.Trim();
        var toolPage = request.ToolPageUrl!.Trim();
        var grounding = new List<string>();
        var passages = new List<DailyPostPassage>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Jeff's page about the tool, from the newest crawl of his site that holds it.
        var read = await sitePages.ReadAddressAsync(viewer, request.SiteProjectId!.Value, toolPage, MaxSiteCrawls, ct, request.SiteRunId).ConfigureAwait(false);
        if (!read.IsSuccess) grounding.Add($"Jeff's tool page: {read.Error}");
        else
        {
            var found = 0;
            foreach (var paragraph in Paragraphs(read.Value.Page.Text).Take(MaxPagePassages))
                if (seen.Add(paragraph))
                {
                    passages.Add(new DailyPostPassage(read.Value.Page.Url, read.Value.Page.Title, paragraph));
                    found++;
                }

            grounding.Add($"Jeff's tool page {toolPage}: {found} passages from crawl {read.Value.RunId} of his site.");
        }

        // The tool's own site: the address asked for, and each address a project of the operator lists for it as a partner, each
        // index-checked alone (as ProjectCorpora checks every declared address) and searched as its partner crawl.
        var host = string.IsNullOrWhiteSpace(request.ToolSiteUrl) ? null : DailyPostWriter.HostOf(request.ToolSiteUrl);
        var slug = Regex.Replace(tool.ToLowerInvariant(), "[^a-z0-9]", "");
        var addresses = new List<string>();
        if (!string.IsNullOrWhiteSpace(request.ToolSiteUrl)) addresses.Add(request.ToolSiteUrl.Trim());
        foreach (var project in await projects.ListAsync(viewer, ct).ConfigureAwait(false))
        {
            var full = await projects.GetAsync(project.Id, viewer, ct).ConfigureAwait(false);
            if (full is null) continue;
            foreach (var url in full.PartnerUrls)
            {
                var partnerHost = DailyPostWriter.HostOf(url);
                var label = Regex.Replace(partnerHost.Split('.')[0], "[^a-z0-9]", "");
                if (host is not null ? partnerHost == host : label.Length > 2 && (label.Contains(slug, StringComparison.Ordinal) || slug.Contains(label, StringComparison.Ordinal)))
                    addresses.Add(url);
            }
        }

        if (addresses.Count == 0)
            grounding.Add($"{tool}'s own site: no project of the operator lists a site named like {tool} as a partner, so no crawl of it was searched.");
        foreach (var url in addresses.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var (indexed, refusal) = await GccIndexedRuns.CheckAsync(rag, tool, [url], CrawlTypes.Partner, ct).ConfigureAwait(false);
            if (refusal is not null || indexed.Count == 0 || !Guid.TryParse(indexed[0].RunId, out var runId))
            {
                grounding.Add($"{tool}'s own site {url}: {refusal ?? "no indexed crawl"}");
                continue;
            }

            var found = 0;
            var failed = false;
            foreach (var need in DailyPostWriter.NeedsFor(kind, tool))
            {
                var answer = await rag.QueryAsync(new GeekCrawlerRagQuery(need, runId, CrawlTypes.Partner, TopK: RagLibraryTools.PassagesPerSearch), ct).ConfigureAwait(false);
                if (answer is null || answer.Failed)
                {
                    grounding.Add($"{tool}'s own site {url}: the search of crawl {runId} failed ({answer?.Error ?? "the RAG library is not configured"}).");
                    failed = true;
                    break;
                }

                foreach (var result in answer.Pages)
                    foreach (var paragraph in result.Paragraphs.Where(p => !string.IsNullOrWhiteSpace(p)))
                        if (seen.Add(paragraph.Trim()))
                        {
                            passages.Add(new DailyPostPassage(result.Url, result.Title, paragraph.Trim()));
                            found++;
                        }
            }

            if (failed) continue;
            grounding.Add($"{tool}'s own site {url}: {found} passages above the quality floor from partner crawl {runId}.");
            break;
        }

        if (passages.Count == 0)
            throw new DailyPostRefusal($"Nothing grounds {tool}, so the day was not written: {string.Join(" ", grounding)}");
        LogGrounded(tool, passages.Count, string.Join(" | ", grounding));
        return new CampaignSources(tool, request.UseCase!.Trim(), toolPage, passages, grounding);
    }

    /// <summary>Two https addresses of one page: the same host (www. set aside) and path, a trailing slash set aside.</summary>
    internal static bool SameAddress(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
        && DailyPostWriter.HostOf(a) == DailyPostWriter.HostOf(b)
        && string.Equals(x.AbsolutePath.TrimEnd('/'), y.AbsolutePath.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A page's text as passages, in order and without repeats: its lines of some length (a menu's or a button's few words are left
    /// out), joined until a passage is a few sentences long.
    /// </summary>
    internal static IEnumerable<string> Paragraphs(string text)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var passage = new System.Text.StringBuilder();
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = Regex.Replace(raw, @"\s+", " ").Trim();
            if (line.Length < MinPassageCharacters || !seen.Add(line)) continue;
            if (passage.Length > 0 && passage.Length + line.Length > MaxPassageCharacters)
            {
                yield return passage.ToString();
                passage.Clear();
            }

            if (passage.Length > 0) passage.Append(' ');
            passage.Append(line.Length > MaxPassageCharacters ? line[..MaxPassageCharacters].TrimEnd() : line);
            if (passage.Length >= MinJoinedCharacters)
            {
                yield return passage.ToString();
                passage.Clear();
            }
        }

        if (passage.Length > 0) yield return passage.ToString();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign grounding for {Tool}: {Passages} passages. {Grounding}")]
    private partial void LogGrounded(string tool, int passages, string grounding);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {Campaign}: {Day} drawn again, {Count} drafts; new headline: {Headline}.")]
    private partial void LogRedrawn(string campaign, DateOnly day, int count, string? headline);

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {Campaign}: {Day} ({Tool}) written, {Count} drafts waiting for approval.")]
    private partial void LogWritten(string campaign, DateOnly day, string tool, int count);
}
