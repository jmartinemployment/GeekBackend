using System.Text.Json;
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
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// One day of a test campaign as it is asked for: the kind (Problem or Prize, whose orange line names the tool), the Use Case and its
/// top tool, Jeff's page about the tool (the landing line of every caption), optionally the tool's own site (else found among the
/// operator's projects by the tool's name), the operator's project whose site crawl holds Jeff's page, and the robot. With
/// <see cref="Check"/>, only the grounding is found and said: nothing is written, drawn or saved.
/// </summary>
public sealed record CampaignDayRequest(
    string? Kind, string? UseCase, string? Tool, string? ToolPageUrl, string? ToolSiteUrl = null, Guid? SiteProjectId = null,
    Guid? MascotMediaId = null, bool Check = false);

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
    ILogger<CampaignDays> logger)
{
    public const string TimeZone = "America/New_York";
    private const int MaxPagePassages = 8;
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
        var words = await writer.WriteCampaignAsync(sources, kind, day, ct).ConfigureAwait(false);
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
                    var post = place.With(callout);
                    var (mediaId, heroShare) = await graphics.StageAsync(workspace.Id, post, orangeLine, art, day, ct, variant).ConfigureAwait(false);
                    staged.Add(mediaId);
                    var size = DailyPostGraphics.SizeOf(post.Place);
                    var graphic = JsonSerializer.SerializeToElement(new
                    {
                        headline = post.Headline,
                        orangeLine,
                        tagline = DailyPostGraphics.Tagline,
                        burst = callout,
                        line = post.Line,
                        address = DailyPostGraphics.Address,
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

        // Jeff's page about the tool, from the newest crawl of his site.
        var listed = await sitePages.ListAsync(viewer, request.SiteProjectId!.Value, ct).ConfigureAwait(false);
        if (!listed.IsSuccess) grounding.Add($"Jeff's tool page: the site's pages could not be listed ({listed.Error}).");
        else if (listed.Value!.Pages.FirstOrDefault(p => SameAddress(p.Url, toolPage)) is not { } page)
            grounding.Add($"Jeff's tool page: {toolPage} is not in crawl {listed.Value.RunId} of the site.");
        else
        {
            var read = await sitePages.ReadAsync(viewer, request.SiteProjectId.Value, listed.Value.RunId, page.PageId, ct).ConfigureAwait(false);
            if (!read.IsSuccess) grounding.Add($"Jeff's tool page: {toolPage} could not be read from crawl {listed.Value.RunId} ({read.Error}).");
            else
            {
                var found = 0;
                foreach (var paragraph in Paragraphs(read.Value!.Text).Take(MaxPagePassages))
                {
                    if (seen.Add(paragraph)) passages.Add(new DailyPostPassage(read.Value.Url, read.Value.Title, paragraph));
                    found++;
                }

                grounding.Add($"Jeff's tool page {toolPage}: {found} passages from crawl {listed.Value.RunId} of the site.");
            }
        }

        // The tool's own site, through a project of the operator that lists it with an indexed partner crawl.
        var host = string.IsNullOrWhiteSpace(request.ToolSiteUrl) ? null : DailyPostWriter.HostOf(request.ToolSiteUrl);
        var slug = Regex.Replace(tool.ToLowerInvariant(), "[^a-z0-9]", "");
        var listing = new List<(Guid Id, string Name, string Url)>();
        foreach (var project in await projects.ListAsync(viewer, ct).ConfigureAwait(false))
        {
            var full = await projects.GetAsync(project.Id, viewer, ct).ConfigureAwait(false);
            if (full is null) continue;
            foreach (var url in full.PartnerUrls)
            {
                var partnerHost = DailyPostWriter.HostOf(url);
                var label = Regex.Replace(partnerHost.Split('.')[0], "[^a-z0-9]", "");
                if (host is not null ? partnerHost == host : label.Length > 2 && (label.Contains(slug, StringComparison.Ordinal) || slug.Contains(label, StringComparison.Ordinal)))
                    listing.Add((project.Id, project.Name, url));
            }
        }

        if (listing.Count == 0)
            grounding.Add($"{tool}'s own site: no project of the operator lists {(host ?? $"a site named like {tool}")} as a partner, so its crawl was not searched.");
        foreach (var (projectId, projectName, url) in listing.DistinctBy(l => l.Id))
        {
            ProjectCorpora corpora;
            try
            {
                corpora = await ProjectCorpora.LoadAsync(projects, rag, viewer, projectId, ct).ConfigureAwait(false);
            }
            catch (RepurposeStepException ex)
            {
                grounding.Add($"{tool}'s own site {url}: project '{projectName}' could not load its crawls ({ex.Message}).");
                continue;
            }

            var partnerHost = DailyPostWriter.HostOf(url);
            var run = corpora.Of(ProjectCorpora.Partner)
                .FirstOrDefault(r => r.Name.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Any(u => DailyPostWriter.HostOf(u) == partnerHost));
            if (run is null)
            {
                grounding.Add($"{tool}'s own site {url}: project '{projectName}' has no indexed crawl of it.");
                continue;
            }

            var found = 0;
            foreach (var need in DailyPostWriter.NeedsFor(kind, tool))
            {
                var answer = await rag.QueryAsync(new GeekCrawlerRagQuery(need, run.RunId, run.CrawlType, TopK: RagLibraryTools.PassagesPerSearch), ct).ConfigureAwait(false);
                if (answer is null || answer.Failed)
                {
                    grounding.Add($"{tool}'s own site {url}: the search of crawl {run.RunId} failed ({answer?.Error ?? "the RAG library is not configured"}).");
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

            grounding.Add($"{tool}'s own site {url}: {found} passages above the quality floor from partner crawl {run.RunId} (project '{projectName}').");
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

    [LoggerMessage(Level = LogLevel.Information, Message = "Campaign {Campaign}: {Day} ({Tool}) written, {Count} drafts waiting for approval.")]
    private partial void LogWritten(string campaign, DateOnly day, string tool, int count);
}
