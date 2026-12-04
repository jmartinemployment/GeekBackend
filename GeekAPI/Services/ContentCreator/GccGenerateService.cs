using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using GeekAPI.Services.Workflow.DTOs;
using GeekAPI.Services.Workflow.Providers;
using GeekAPI.Services.Workflow.Services;
using GeekAPI.Services.Workflow.Services.PromptBuilders;
using GeekAPI.Services.Workflow.Services.SchemaBuilders;
using GeekAPI.Services.Workflow.Domain.Entities;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Gcw;
using GeekApplication.Interfaces.ContentWriterV3;
using GeekApplication.Models.ContentCreator;
using Microsoft.Extensions.Options;

using GeekAPI.Services.ContentCreator;

using GeekAPI.HttpClients;
namespace GeekAPI.Services.ContentCreator;


public sealed record SiteAnalysisDto(Guid Id, string Domain, string Status);

/// <summary>
/// Content Creator generation helpers. Source of truth = Content Writer v2 only
/// (prompt builders + LLM providers). Do not call Content Writer v3 generators.
/// </summary>
// Partial: GeneratePillarBodyAsync lives in Writers/GccGenerateService.Pillar.cs
// (plans/single-source-of-responsibility.md, section 6 step 2, 2026-10-09 -- a pure,
// behaviour-preserving physical move, zero change to any caller).
public partial class GccGenerateService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    /// <summary>The document wire format (Paragraph discriminator uses "type"): one definition, <see cref="GccDocumentJson"/>.</summary>
    private static readonly JsonSerializerOptions CwDocumentJson = GccDocumentJson.Options;

    private readonly IContentPromptBuilder _prompts;
    private readonly GeekAPI.Services.ContentCreator.ContentTypes.IContentTypePromptRegistry _types;
    private readonly IContentProviderFactory _cwProviders;
    private readonly ISoftwareApplicationSchemaBuilder _softwareApplicationSchemaBuilder;
    private readonly IBlogPostingSchemaBuilder _blogSchema;
    private readonly IArticleSchemaBuilder _articleSchema;
    private readonly CompanyProfileOptions _company;
    private readonly ILogger<GccGenerateService> _logger;
    private readonly IGccPartnerExtractionBank _extractionBank;
    private readonly GccCompetitorAnalysisResolver _competitorAnalysis;
    private readonly GeekAPI.Services.ContentCreator.Partner.GccPartnerExtractionService _partnerExtraction;
    private readonly IGccProjectReader _projects;
    private readonly GccPublisherProfileResolver _publisherProfile;
    private readonly GccKnownToolsResolver _knownTools;

    /// <summary>
    /// The partner URLs the operator entered on this create's project -- the authority on which
    /// products a page must name. Empty when the create belongs to no project, which is a create
    /// with no partners rather than an error.
    /// </summary>
    private async Task<IReadOnlyList<string>> PartnerUrlsForAsync(GccCreateDto create, CancellationToken ct)
    {
        if (create.ProjectId is not { } projectId) return [];
        var project = await _projects.GetProjectAsync(projectId, ct);
        return project?.PartnerUrls ?? [];
    }

    /// <summary>
    /// The names of the tool pages a run writes when it is asked for these partners' pages instead of
    /// every partner's: each one's product, as <see cref="GenerateToolPagesPerPartnerAsync"/> will name
    /// the page it writes. Read before the run deletes anything, so it deletes those pages and no others.
    /// </summary>
    /// <remarks>
    /// The same partner URLs, the same slices and the same choice among them as the writer's
    /// (<see cref="GccPartnerToolSlices.Chosen"/>), so the two cannot name a page differently. A partner
    /// the project does not declare has no slice and so no name: the writer refuses it, and nothing is
    /// deleted for it.
    /// </remarks>
    public async Task<IReadOnlyList<string>> ToolPageNamesAsync(
        GccCreateDto create, IReadOnlyList<string> onlyPartners, CancellationToken ct)
    {
        var partnerUrls = await PartnerUrlsForAsync(create, ct);
        var slices = GccPartnerToolSlices.Build(create, partnerUrls, []);
        return [.. GccPartnerToolSlices.Chosen(slices, onlyPartners).Select(slice => slice.ProductName)];
    }

    public GccGenerateService(
        IContentPromptBuilder prompts,
        GeekAPI.Services.ContentCreator.ContentTypes.IContentTypePromptRegistry types,
        IContentProviderFactory cwProviders,
        ISoftwareApplicationSchemaBuilder softwareApplicationSchemaBuilder,
        IBlogPostingSchemaBuilder blogSchema,
        IArticleSchemaBuilder articleSchema,
        IOptions<CompanyProfileOptions> company,
        ILogger<GccGenerateService> logger,
        GccCompetitorAnalysisResolver competitorAnalysis,
        GeekAPI.Services.ContentCreator.Partner.GccPartnerExtractionService partnerExtraction,
        IGccProjectReader projects,
        GccPublisherProfileResolver publisherProfile,
        GccKnownToolsResolver knownTools,
        IGccPartnerExtractionBank extractionBank)
    {
        _extractionBank = extractionBank;
        _prompts = prompts;
        _types = types;
        _cwProviders = cwProviders;
        _softwareApplicationSchemaBuilder = softwareApplicationSchemaBuilder;
        _blogSchema = blogSchema;
        _articleSchema = articleSchema;
        _company = company.Value;
        _logger = logger;
        _competitorAnalysis = competitorAnalysis;
        _partnerExtraction = partnerExtraction;
        _projects = projects;
        _publisherProfile = publisherProfile;
        _knownTools = knownTools;
    }

    public static SiteSectionContextDto? ParseSiteSection(string? json) =>
        GccSiteSection.ParseSiteSection(json);

    /// <summary>
    /// Required gate: every Generate must have a crawl id (site_analysis_profiles.Id).
    /// Domain-only grounding (crawl id with no section) is allowed — Generate uses
    /// page-section trees for "must mention" injection. Handoff-created sections must have
    /// non-empty relatedPages. Applies to all types including imagePrompt/aiTool (no exemption);
    /// per-H2 image prompts must include siteSection+tree with at least one top-level section.
    /// </summary>
    public static void ValidateSiteSectionGate(Guid? projectSiteRunId, SiteSectionContextDto? section) =>
        GccSiteSection.ValidateSiteSectionGate(projectSiteRunId, section);

    /// <summary>
    /// Generate reads persisted BriefJson from the create only — not client request bodies.
    /// </summary>
    /// <remarks>
    /// <c>lengthBand</c> is not required. The brief carries no length band: length is each output type's
    /// own (decision J6). It was required here, and for a day it was waived only at the project route --
    /// while the tool page path calls this again, so every tool page of the first project run was refused
    /// "brief required: missing lengthBand" (2026-10-05). One rule, in the one place it is checked.
    /// </remarks>
    public static void ValidateBriefRequired(GccCreateDto create)
    {
        if (string.IsNullOrWhiteSpace(create.BriefJson))
            throw new InvalidOperationException("brief required");

        var missing = MissingBriefFields(create.BriefJson);
        if (missing.Count > 0)
            throw new InvalidOperationException($"brief required: missing {string.Join(", ", missing)}");

        // A taxonomy path that names no department would file every page of the run under another
        // one. Refused here, with the rest of the brief, before a job exists or a page is deleted.
        if (GccContentPath.DepartmentRefusal(create.BriefJson) is { } notADepartment)
            throw new InvalidOperationException(notADepartment);
    }

    /// <summary>The brief fields every writer needs and the operator has not filled in, by their keys on the brief, in the form's order.</summary>
    /// <remarks>
    /// The one rule for an unfinished brief, read by Generate (<see cref="ValidateBriefRequired"/>) and by the multi-agent run's start.
    /// A brief never saved lacks all of them. A brief that is not JSON raises <see cref="JsonException"/>: it is not "unfinished", it is unreadable.
    /// </remarks>
    public static IReadOnlyList<string> MissingBriefFields(string? briefJson)
    {
        if (string.IsNullOrWhiteSpace(briefJson))
            return ["primaryIntent", "buyingStage", "audienceSegment", "audienceNotes", "angle", "toneOfVoice", "eeatSignals"];

        using var doc = JsonDocument.Parse(briefJson);
        var root = doc.RootElement;
        static string? S(JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        // Compat-first: accept the new Google-aligned field names OR the legacy
        // names during the migration window. Prefer the first non-empty value.
        static string? Any(JsonElement el, params string[] names)
        {
            foreach (var n in names)
            {
                var v = S(el, n);
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }
            return null;
        }
        static bool HasArrayItem(JsonElement el, string name) =>
            el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Array && p.GetArrayLength() > 0;

        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Any(root, "primaryIntent", "intent"))) missing.Add("primaryIntent");
        if (string.IsNullOrWhiteSpace(S(root, "buyingStage"))) missing.Add("buyingStage");
        if (string.IsNullOrWhiteSpace(Any(root, "audienceSegment", "audiencePrimary"))) missing.Add("audienceSegment");
        if (string.IsNullOrWhiteSpace(Any(root, "audienceNotes", "audienceDetail"))) missing.Add("audienceNotes");
        if (string.IsNullOrWhiteSpace(S(root, "angle"))) missing.Add("angle");
        // toneOfVoice/eeatSignals are new; only enforce when the brief has already
        // been migrated (legacy briefs carry a numeric toneOfVoice object, no eeatSignals).
        var isNewBrief = S(root, "toneOfVoice") is not null
            || root.TryGetProperty("eeatSignals", out _)
            || root.TryGetProperty("primaryIntent", out _);
        if (isNewBrief)
        {
            if (string.IsNullOrWhiteSpace(S(root, "toneOfVoice"))) missing.Add("toneOfVoice");
            if (!HasArrayItem(root, "eeatSignals")) missing.Add("eeatSignals");
        }
        return missing;
    }

    /// <summary>
    /// Content types disabled 2026-09-22 (Jeff) pending a written, approved resolve plan -- see
    /// plans/content-type-dispatch-and-richness.md (content-creator-v2). Revised same day: Pillar
    /// and Blog re-enabled -- they have real, independent dedicated generators and only break in one
    /// specific combination (multi-select alongside a sibling long-form type, tracked as its own bug
    /// fix, not a reason to disable a type that mostly works). Tool remains the one long-form type
    /// excluded outright -- it meets the bar these others don't (always independently generated via
    /// GenerateStartingContentAsync, never repurposed, never mis-routed).
    /// Everything still in this set has no real, correctly-routed implementation at all:
    /// TechArticle/Comparison/Alternatives/CaseStudy/Guide/Listicle/Service/Local/Whitepaper are
    /// always the generic fallback inside GenerateStartingContentAsync;
    /// EmailNewsletter/EmailStoryNurture/EmailTransactional all
    /// currently produce cold-outreach-shaped content regardless of which is selected -- not a thin
    /// version of the right thing, the wrong thing. Standalone Image prompt is not in this set: it
    /// was never flagged as broken. Email-cold-outreach, Social and Ads are not in it either, and are
    /// not disabled: each is written from a page (<see cref="GccRepurpose"/>), by a Generate from the
    /// project's Pillar and by a Repurpose from one page. "PDF / LinkedIn document" left
    /// the set on 2026-10-13, when it was given a writer, checks and a PDF of its own
    /// (<c>Writers/GccGenerateService.LinkedInDocument.cs</c>, <c>plans/enable-pdf.md</c>).
    /// Normalized by stripping hyphens/spaces/slashes and lowercasing, so "tech-article" and
    /// "techArticle" match one entry.
    /// </summary>
    private static readonly HashSet<string> DisabledContentTypes = new(StringComparer.Ordinal)
    {
        "techarticle", "comparison", "alternatives", "casestudy", "guide", "listicle",
        "service", "local", "whitepaper",
        "emailnewsletter", "emailstorynurture", "emailtransactional",
    };

    public static bool IsContentTypeDisabledPendingImplementation(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return false;
        var normalized = new string(contentType.Where(char.IsLetter).ToArray()).ToLowerInvariant();
        return DisabledContentTypes.Contains(normalized);
    }

    /// <summary>
    /// The Brief's audience as the lines every request that carries it prints: the segment with its
    /// details, then the notes. The one definition, read by <see cref="BuildBriefFieldsBlock"/> and by
    /// the image-prompt calls, so a picture is told who the page is for in the words the writer was.
    /// </summary>
    internal static IEnumerable<string> BriefAudienceLines(BriefFields brief)
    {
        if (!string.IsNullOrWhiteSpace(brief.Segment))
        {
            var line = $"Audience segment: {BriefChoiceWords.Audience(brief.Segment)}";
            if (brief.Details is { Count: > 0 })
                line += $" ({string.Join(", ", brief.Details)})";
            yield return line;
        }
        if (!string.IsNullOrWhiteSpace(brief.Notes))
            yield return $"Audience notes: {brief.Notes} — if this conflicts with the segment above, follow the notes.";
    }

    /// <summary>
    /// The audience lines an image-prompt request carries, or null when there is no create or the Brief
    /// gives none. Null, not a generic line: a picture is not told an audience it was not given.
    /// </summary>
    internal static string? ImageAudienceLines(GccCreateDto? create)
    {
        if (create is null) return null;
        var lines = BriefAudienceLines(ExtractBriefFields(create.BriefJson)).ToList();
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    /// <summary>
    /// The Brief as labeled prose, one line per populated field — never a raw JSON dump. Stage 3:
    /// dumping <c>create.BriefJson</c> verbatim meant every field arrived with equal, unweighted
    /// emphasis and no guidance on how to resolve a conflict between them; a model reads "follow
    /// this one when they disagree" only if that instruction exists in the same prose it's reading,
    /// not buried as a sibling JSON key.
    /// </summary>
    internal static string BuildBriefFieldsBlock(BriefFields brief)
    {
        var sb = new StringBuilder();
        sb.AppendLine("=== BRIEF ===");
        foreach (var line in BriefAudienceLines(brief))
            sb.AppendLine(line);
        if (!string.IsNullOrWhiteSpace(brief.Angle))
            sb.AppendLine(BriefChoiceWords.Angle(brief.Angle));
        if (!string.IsNullOrWhiteSpace(brief.PrimaryIntent))
        {
            var line = $"Primary intent: {BriefChoiceWords.Intent(brief.PrimaryIntent)}";
            if (!string.IsNullOrWhiteSpace(brief.SecondaryIntent))
                line += $" + {BriefChoiceWords.SecondaryIntent(brief.SecondaryIntent)}";
            sb.AppendLine(line);
        }
        if (!string.IsNullOrWhiteSpace(brief.BuyingStage))
            sb.AppendLine($"Buying stage: {BriefChoiceWords.Stage(brief.BuyingStage)} — align the examples to it.");
        if (!string.IsNullOrWhiteSpace(brief.ToneOfVoice))
            sb.AppendLine($"Tone of voice: {BriefChoiceWords.Tone(brief.ToneOfVoice)} — hold this voice throughout.");
        if (brief.EeatSignals is { Count: > 0 })
            sb.AppendLine($"E-E-A-T signals to demonstrate: {BriefChoiceWords.Eeat(brief.EeatSignals)}.");
        if (!string.IsNullOrWhiteSpace(brief.LengthBand))
            sb.AppendLine($"Length band: {brief.LengthBand} — respect target length.");
        return sb.ToString();
    }

    /// <summary>
    /// A tool page's title: the product, then the project's keyword ("Ramp: Automated Approval Workflows").
    /// The keyword is the topic without its department, <see cref="GccTopic.KeywordOf"/>, so another project's
    /// keyword gives another title.
    /// </summary>
    internal static string ToolPageTitle(string productName, string? topic)
    {
        var keyword = GccTopic.KeywordOf(topic).Trim();
        return keyword.Length == 0 ? productName : $"{productName}: {keyword}";
    }

    /// <summary>
    /// What a request is told when the research it carries was chosen for its sections and is not all
    /// of it.
    /// </summary>
    internal const string ResearchIsAPartNote =
        "THIS REQUEST CARRIES PART OF THE RESEARCH: the passages chosen for the sections it writes, and "
        + "as much for one partner as for another. The page's other requests carry other passages. The "
        + "rules above apply to the passages here. That no passage here states something is not "
        + "evidence that a product lacks it: say only what these passages state.";

    public static string BuildBriefAndResearchBlock(GccCreateDto create)
    {
        var sb = new StringBuilder();
        sb.AppendLine(BuildBriefFieldsBlock(ExtractBriefFields(create.BriefJson)));
        var researchBlock = BuildResearchBlock(create);
        if (researchBlock.Length > 0)
            sb.AppendLine(researchBlock);
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Everything <see cref="BuildBriefAndResearchBlock"/> renders beyond the Brief itself:
    /// quoteable research (retrieved from the crawl index), uploaded Keyword SERP files, and the
    /// SERP index. Split out so the pillar/blog live path -- which builds its own Brief-controls
    /// block separately via <c>BuildPillarContext</c>/<c>BuildBriefBodyGuidance</c> -- can pull in
    /// research without duplicating the Brief a second time. Stage 2: this was the retrieved
    /// evidence <c>GccGroundingResolver</c> resolves and merges into <c>ResearchJson</c> that
    /// pillar/blog never read back out.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Nothing is cut by a count</b> (Jeff, 2026-10-12: "STOP NOT USING DATA, EVEN IF THAT MEANS IT
    /// COSTS MORE"). Until then a page printed its first six passages and its first eight headings,
    /// whatever the searches had brought back; on the 15:29 UTC run of 2026-10-12 one page held nineteen.
    /// Every passage and every heading of every page is printed, and the one thing that can make a
    /// request carry less is what its model accepts (<see cref="RequestThatFitsAsync"/>).
    /// </para>
    /// <para>
    /// <b>The pages are the page's research</b> (<see cref="GccPageResearch.PagesOf"/>): what the
    /// brief's searches found, each passage once.
    /// </para>
    /// <para>
    /// <b>Each passage says what it was found for.</b> Which search found which passage was recorded
    /// from 2026-10-11 and shown to no writer. The searches are listed once, numbered, in the
    /// operator's own words, and each passage ends with the numbers of the ones that found it
    /// (<see cref="FoundForLabel"/>).
    /// </para>
    /// </remarks>
    /// <param name="carried">
    /// The passages this request carries, by page and place on it, when its research was chosen for it
    /// (<see cref="GccResearchPerRequest"/>); null for all of the research, which is what every request
    /// prints unless all of it is more than the request's model accepts
    /// (<see cref="RequestThatFitsAsync"/>). A page with no passage carried is not printed, and the
    /// block says it is a part.
    /// </param>
    internal static string BuildResearchBlock(
        GccCreateDto create, IReadOnlySet<(string Url, int Position)>? carried = null)
    {
        var sb = new StringBuilder();
        var research = GccResearchFetchService.Deserialize(create.ResearchJson);
        var pages = GccPageResearch.PagesOf(research);
        if (pages.Count > 0)
        {
            // The searches the page's passages were found by, each once, numbered in the order they are
            // first met in all of the research. A request sent a part of the research carries the same
            // list under the same numbers: a search is one number on every request of a page, and the
            // list is the operator's own statements, which every request is told whatever it carries.
            // Research no search is known to have found has no list, and is told of no such line.
            var searches = GccPageResearch.SearchesOf(pages);

            sb.AppendLine("=== QUOTEABLE RESEARCH (partner/tool evidence) ===");
            // Attribution is the requirement, not a nicety: drafts previously named partners and
            // tools with capabilities nobody could source. Every claim about a partner or tool must
            // trace to one of the passages below, and carry that passage's URL.
            //
            // The passages are no longer flat prose. A retrieved chunk arrives already carrying
            // where it sat on its page and what it linked to (HttpGeekCrawlerRagClient.RenderChunk),
            // and the model cannot use structure nobody described to it. A passage extracted from a
            // fetched partner page rather than retrieved from the index carries fewer of these
            // lines, which is why each is described as optional rather than promised.
            sb.AppendLine("How to read a passage. A passage may carry labelled lines above or around");
            sb.AppendLine("its text. Not every passage carries every label. The labels are:");
            sb.AppendLine("  <title> (<url>)            the page the passages beneath it come from. The URL is");
            sb.AppendLine("                              never written by you.");
            sb.AppendLine("  Section: <title>            the heading that passage sits under on its page.");
            sb.AppendLine("  Target Entity Match: <name> the partner tool that passage's own links point at.");
            sb.AppendLine("  Context: / Specific detail: the surrounding block, then the matched sentence.");
            sb.AppendLine("  Linked from this section:   the link text under that heading.");
            if (searches.Count > 0)
            {
                sb.AppendLine($"  {FoundForLabel} <numbers>         which of the searches listed under \"{SearchesHeading}\"");
                sb.AppendLine("                              found that passage.");
            }

            sb.AppendLine();
            sb.AppendLine("What they mean for what you write:");
            sb.AppendLine("- Section: is the feature or business category the passage belongs to. A claim");
            sb.AppendLine("  drawn from a passage belongs in the part of the piece that covers that");
            sb.AppendLine("  category. Do not carry a pricing passage into an integrations discussion");
            sb.AppendLine("  because the sentence happens to fit there.");
            sb.AppendLine("- Target Entity Match: <name> means that passage is evidence about that named");
            sb.AppendLine("  tool, established from the links in the passage itself. Treat the named tool");
            sb.AppendLine("  as the authoritative subject of that passage: its claims are that tool's");
            sb.AppendLine("  claims, and they are not evidence about any other product.");
            sb.AppendLine("- Context: is background for the sentence under Specific detail:. Quote the");
            sb.AppendLine("  detail; use the context to get it right, not as a second claim.");
            if (searches.Count > 0)
            {
                sb.AppendLine($"- {FoundForLabel} says why the passage is here: it is what that site answered when it");
                sb.AppendLine("  was searched with the operator's own statement of a problem, a failure or a");
                sb.AppendLine("  remedy. Use a passage where the piece deals with what it was found for. The");
                sb.AppendLine("  statement is the operator's note and never a claim about the product: say of a");
                sb.AppendLine("  product only what the passage itself states.");
            }

            sb.AppendLine();
            sb.AppendLine("Rules for this block, and they are not optional:");
            sb.AppendLine("1. Any claim about a partner, tool or product must come from a passage below,");
            sb.AppendLine("   and from one whose Target Entity Match or Section places it with that");
            sb.AppendLine("   product. A passage labelled for one tool does not support a claim about");
            sb.AppendLine("   another, however similar the products are.");
            // The writer links nothing (Jeff, 2026-10-10). Every shape that let it -- a URL in the text,
            // an href on a run, an anchor list, a target id -- failed on a real run. Attribution is in
            // words; a partner tool's page is linked by GccToolLinker after the reply is read.
            sb.AppendLine("2. Attribute it in words: in the paragraph that carries the claim, say which product");
            sb.AppendLine("   or page it comes from. You write no URL anywhere: not in \"text\", not as an href,");
            sb.AppendLine("   not as [title](url). Never attribute a claim to a page whose passages do not state");
            sb.AppendLine("   it.");
            sb.AppendLine("3. Quote verbatim or paraphrase closely. Do not extrapolate a capability,");
            sb.AppendLine("   price, integration or limitation that no passage states.");
            sb.AppendLine("4. If the evidence does not cover something, omit it. Do not fill the gap.");
            sb.AppendLine("5. A tool named by a Target Entity Match line has evidence here by definition,");
            sb.AppendLine("   so it is named in the piece and its claims are cited from those passages.");
            sb.AppendLine("   There is no case where a labelled tool is left out for want of evidence:");
            sb.AppendLine("   the label is the evidence, and the passage under it is what to cite. This");
            sb.AppendLine("   does not license the reverse -- a tool with no labelled passage is still");
            sb.AppendLine("   governed by rules 1 and 4, and is named plainly with no claims attached");
            sb.AppendLine("   rather than given capabilities nothing here states.");
            sb.AppendLine();
            if (carried is not null)
            {
                // The five rules above were written for a request that holds all of the research. They
                // hold for a part of it as they stand, with one thing a writer could get wrong: reading
                // what is not here as something the product does not do.
                sb.AppendLine(ResearchIsAPartNote);
                sb.AppendLine();
            }

            if (searches.Count > 0)
            {
                sb.AppendLine($"{SearchesHeading} Each partner's own site was searched with the operator's own words,");
                sb.AppendLine($"and each passage below ends with \"{FoundForLabel}\" and the numbers of the searches that found it:");
                for (var number = 0; number < searches.Count; number++)
                    sb.AppendLine($"  {number + 1}. {DescribeSearch(searches[number])}");
                sb.AppendLine();
            }

            // Every page, every heading and every passage: nothing here is cut by a count.
            for (var i = 0; i < pages.Count; i++)
            {
                var q = pages[i];
                if (carried is not null)
                {
                    // A request's own choice: the page's lines as they are printed whole, with only the
                    // passages chosen for it, which is what GccResearchSelector.CharsOf counts. A page
                    // read back with no passages has none to choose and is keyed as the selector keys it.
                    if (q?.Paragraphs is null) continue;
                    var chosen = Enumerable.Range(0, q.Paragraphs.Count)
                        .Where(position => carried.Contains((q.Url ?? string.Empty, position)))
                        .ToList();
                    if (chosen.Count == 0) continue;
                    sb.AppendLine($"{q.Title} ({q.Url})");
                    foreach (var h in q.Headings ?? [])
                        sb.AppendLine($"- H{h.Level}: {h.Text}");
                    foreach (var position in chosen)
                        AppendPassage(sb, q, position, searches);
                    sb.AppendLine();
                    continue;
                }

                // No origin condition. There used to be one, testing RetrievalMode == "rag_chunk"
                // and labelling everything else "operator-supplied" -- but the only producer of an
                // operator-supplied quoteable was the Wiki/.edu/.gov upload path, removed
                // 2026-09-29 with the UI control that fed it. What the condition actually caught
                // was a null RetrievalMode, which is what GccPartnerUrlResearchService leaves on a
                // partner page it fetched and extracted. So real partner evidence was announced to
                // the model as an operator upload -- which the lines above define as plain prose
                // carrying none of the structure labels. Evidence was being discredited by a test
                // for a case that no longer exists.
                // Read back from stored JSON, a page or its passages can be missing: it is printed as it is.
                if (q is null) continue;
                sb.AppendLine($"{q.Title} ({q.Url})");
                foreach (var h in q.Headings ?? [])
                    sb.AppendLine($"- H{h.Level}: {h.Text}");
                for (var position = 0; position < (q.Paragraphs?.Count ?? 0); position++)
                    AppendPassage(sb, q, position, searches);
                sb.AppendLine();
            }
        }

        if (research?.SerpPages is { Count: > 0 } serpPages)
        {
            // One labeled block per uploaded Keyword SERP file: title→URL + related searches only.
            // No PAA (always discarded from these uploads) and no Shape.Guidance (advisory —
            // surfaced in the UI only).
            foreach (var page in serpPages)
            {
                sb.AppendLine($"=== KEYWORD SERP: {page.FileName} ===");
                foreach (var o in page.Organics)
                    sb.AppendLine($"- {o.Title} ({o.Url})");
                if (page.RelatedSearches.Count > 0)
                {
                    sb.AppendLine("Related searches:");
                    foreach (var r in page.RelatedSearches) sb.AppendLine($"- {r}");
                }
                sb.AppendLine();
            }
        }

        if (research?.SerpIndex is { } serp)
        {
            if (serp.OrganicTitles.Count > 0)
            {
                sb.AppendLine("SERP organic titles (index):");
                foreach (var t in serp.OrganicTitles.Take(12)) sb.AppendLine($"- {t}");
            }
            if (serp.PeopleAlsoAsk.Count > 0)
            {
                sb.AppendLine("People Also Ask (index):");
                foreach (var t in serp.PeopleAlsoAsk.Take(15)) sb.AppendLine($"- {t}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>The words a passage's last line begins with: the numbers after them are the searches that found it.</summary>
    internal const string FoundForLabel = "Found for:";

    /// <summary>The heading of the numbered list of searches in the research block.</summary>
    internal const string SearchesHeading = "WHAT THE PASSAGES WERE FOUND FOR.";

    /// <summary>
    /// One passage as the research block prints it: its text, then the searches that found it by their
    /// numbers in the block's list. A passage no search is known to have found has no such line.
    /// </summary>
    private static void AppendPassage(
        StringBuilder sb, GccQuoteablePage page, int position, IReadOnlyList<GccPassageSearch> searches)
    {
        sb.AppendLine($"- {page.Paragraphs[position]}");
        var numbers = FoundForNumbers(page, position, searches);
        if (numbers.Length > 0) sb.AppendLine($"  {FoundForLabel} {numbers}");
    }

    /// <summary>The numbers, in the block's list, of the searches that found a passage; empty when none is known.</summary>
    internal static string FoundForNumbers(
        GccQuoteablePage page, int position, IReadOnlyList<GccPassageSearch> searches)
    {
        var numbers = new List<int>();
        foreach (var search in page.SearchesThatFound(position))
        {
            for (var number = 0; number < searches.Count; number++)
            {
                if (!searches[number].Equals(search)) continue;
                if (!numbers.Contains(number + 1)) numbers.Add(number + 1);
                break;
            }
        }

        numbers.Sort();
        return string.Join(", ", numbers);
    }

    /// <summary>
    /// A search as the block's list states it, in the operator's own words: the problem, the failure a
    /// row names (with the remedy the site was searched with, when the row has one), a remedy alone,
    /// the project's keyword, or one of the operator's questions.
    /// </summary>
    internal static string DescribeSearch(GccPassageSearch search)
    {
        var asked = (search.Asked ?? string.Empty).Trim();
        var failure = (search.Failure ?? string.Empty).Trim();
        return search.Kind switch
        {
            GccPassageSearch.KindProblem => $"The problem: {asked}",
            GccPassageSearch.KindRow when failure.Length > 0
                && !string.Equals(failure, asked, StringComparison.OrdinalIgnoreCase)
                => $"Where it goes wrong: {failure} -- searched with the remedy noted: {asked}",
            GccPassageSearch.KindRow when failure.Length > 0 => $"Where it goes wrong: {failure}",
            GccPassageSearch.KindRow => $"A remedy noted: {asked}",
            _ => $"The keyword: {asked}",
        };
    }

    /// <summary>
    /// The line the page ends on, from the operator's brief and the company's wording. The questions are
    /// read here, at the page, and never reach the writer.
    /// </summary>
    private IReadOnlyList<Paragraph> ClosingFor(GccCreateDto? create) =>
        GccClosing.Paragraphs(
            _company, create is null ? [] : GccNicheFramingReader.DiagnosisQuestions(create.BriefJson));

    /// <summary>
    /// Part 4 — Consultant / four-phase methodology system-appendix, injected at the
    /// GeekAPI call site (NOT by editing the external content-writer-v2 prompt builder).
    /// Applied when toneOfVoice == consultant_professional, or the angle is the
    /// comprehensive ultimate-guide. Returns "" when it should not apply.
    /// </summary>
    /// <remarks>
    /// It carries no voice line, no instruction about how the page closes, and no sampling advice
    /// (Jeff, 2026-10-07). The voice is the one the system message sets, and a second one named here
    /// was the writer's other voice; the FAQ is appended by code, so "Close with an FAQ" told the
    /// writer to write what the page already gets; and the temperature is the call's, not the prose's.
    /// </remarks>
    public static string BuildConsultantAppendix(GccCreateDto create)
    {
        if (string.IsNullOrWhiteSpace(create.BriefJson)) return string.Empty;
        string? tone = null, angle = null;
        try
        {
            using var doc = JsonDocument.Parse(create.BriefJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("toneOfVoice", out var t) && t.ValueKind == JsonValueKind.String)
                tone = t.GetString();
            if (root.TryGetProperty("angle", out var a) && a.ValueKind == JsonValueKind.String)
                angle = a.GetString();
        }
        catch (JsonException)
        {
            return string.Empty;
        }

        var isConsultant = string.Equals(tone, "consultant_professional", StringComparison.OrdinalIgnoreCase);
        var isUltimateGuide = string.Equals(angle, "ultimate_guide", StringComparison.OrdinalIgnoreCase);
        if (!isConsultant && !isUltimateGuide) return string.Empty;

        return string.Join('\n', new[]
        {
            "=== ROLE & METHOD (consultant appendix) ===",
            "Write as a Senior IT Consultant advising local SMBs on AI implementation and business-process",
            "automation. Assume peer-level technical knowledge; high scannability.",
            "Weave these four phases into the narrative (do not label them mechanically):",
            "1. Business Objectives Alignment — the measurable goal / pain point (ROI, bottlenecks, cost of inaction).",
            "2. Data Quality Assessment — integrity, schema, storage (pooling, JSONB, validation).",
            "3. Tech Selection & Architecture — specific tools over generics (decoupled services, routing, benchmarks).",
            "4. Pilot Implementation Strategy — execution, smoke tests, validation (local integration, TDD, sandboxed rollout).",
            "Constraints: ban AI filler / clichés. Emit no markup of any kind — structure is carried",
            "by the section contract, not by characters in the text.",
        });
    }

    public sealed record HierarchyMatchDto(
        string[] Path,
        string[] ChildHeadings,
        string SourcePageUrl,
        string MatchedHeading,
        string Kind,
        IReadOnlyList<ToolsByHeading> ToolsByHeading);

    public sealed record CrawlTool(string Name, string? Href);

    public sealed record ToolsByHeading(string Heading, IReadOnlyList<CrawlTool> Tools);

    public sealed record ToolExtractDiag(
        string? MatchedHeading,
        string? PageUrl,
        int LinkCount,
        int HeadingCount,
        int DirectChildCount,
        int DeeperHeadingCount,
        IReadOnlyList<string> Headings);

    /// <summary>One partner's tool page, or the reason it could not be written.</summary>
    /// <param name="Ledger">What this page was made from -- its calls, discarded drafts, candidates,
    /// passages and pre-flight verdict -- for the version's evidence. Null for a page refused before
    /// drafting.</param>
    public sealed record ToolPageOutcome(
        string ProductName, string? BodyJson, string? Refusal)
    {
        public bool Written => BodyJson is not null;
    }

    /// <summary>
    /// Whether one partner can ground a tool page — decided <i>before</i> a word is drafted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Why this is extraction and not a page count.</b> The gate is
    /// <see cref="HasSufficientPartnerData"/>, which measures what extraction <i>found</i>: a capability
    /// signal (features or citable claims) plus breadth across at least 3 of the payload categories. Page
    /// and paragraph volume do not predict it — a partner with 231 pages and 3,516 prose paragraphs
    /// fails if extraction pulled one feature and two integrations. So a cheap pre-flight over retrieval
    /// counts would have passed all five partners and then produced three pages, which is a green light
    /// that means nothing. The only thing that predicts this gate is running the gate.
    /// </para>
    /// <para>
    /// <b>It is not extra cost.</b> Extraction already ran per partner inside drafting; this hoists it
    /// ahead of drafting and carries the result forward in <see cref="Extraction"/>, so a partner that
    /// passes is extracted once, not twice.
    /// </para>
    /// <para>
    /// <b>A verdict for a thin partner, not a throw.</b> The same gate inside <see cref="GenerateToolPageAsync"/> refuses
    /// by throwing, which means its reason is only reachable from a catch. A pre-flight has to be able to
    /// report on five partners without any of them aborting the others, so this returns the finding; an
    /// exception from the assessment itself is turned into one by <see cref="AssessOrReportFaultAsync"/>.
    /// </para>
    /// </remarks>
    /// <param name="Coverage">
    /// The operator-facing reason, from <see cref="DescribePartnerDataCoverage"/> — which separates an
    /// extraction <i>fault</i> ("the provider call threw") from a genuine data shortage. Both leave the
    /// categories empty, so without that split a broken pipeline reads as a thin partner.
    /// </param>
    /// <param name="Extraction">
    /// The extraction to draft from, present only when <paramref name="Ready"/>. Never serialized: it is
    /// the full extraction payload and this record goes to the operator over the hub.
    /// </param>
    public sealed record GccPartnerToolReadiness(
        string ProductName,
        string Host,
        bool Ready,
        string Coverage,
        int PagesAttempted,
        int PagesFailed,
        int PopulatedCategories,
        bool HasCapabilitySignal,
        [property: JsonIgnore] GccPartnerExtractionDocument? Extraction = null,
        /// <summary>True when the extraction was read from the bank rather than paid for on this
        /// run. Said, never silent: a cache nobody can see is how a stale result becomes invisible.</summary>
        bool Reused = false,
        DateTime? BankedAtUtc = null)
    {
        /// <summary>
        /// How many categories <see cref="PopulatedCategories"/> is out of. Sent with the count so the
        /// page prints the number the gate uses: the workspace had "of 22" written into it, and went
        /// on saying 22 after freshness and disclosures left the schema and the count became twenty.
        /// </summary>
        public int TotalCategories { get; init; } = PartnerDataCategoryCount;
    }

    /// <summary>
    /// <see cref="AssessPartnerToolReadinessAsync"/> for one partner of several, where an exception from
    /// assessing it is that partner's finding and not the run's. The pre-flight promises to report on every
    /// partner "without any of them aborting the others"; extraction or the bank throwing for one of
    /// five used to abort all five. The finding says it could not be assessed and why, and the exception's
    /// type, stack and inner exceptions go to the log and to the run's record.
    /// </summary>
    private async Task<GccPartnerToolReadiness> AssessOrReportFaultAsync(
        GccPartnerToolSlice slice, ContentGeneratorProvider provider, CancellationToken ct, Guid createId)
    {
        try
        {
            return await AssessPartnerToolReadinessAsync(slice, provider, ct, createId);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex, "Tool page pre-flight for {Product} ({Host}) failed with a fault", slice.ProductName, slice.Host);
            await GccRunLog.RecordIfAnyAsync(
                "fault", new { step = "tool pre-flight", partner = slice.ProductName, fault = GccRunFault.Describe(ex) });
            return new GccPartnerToolReadiness(
                slice.ProductName, slice.Host, Ready: false, Coverage: $"could not be assessed: {ex.Message}",
                PagesAttempted: 0, PagesFailed: 0, PopulatedCategories: 0, HasCapabilitySignal: false);
        }
    }

    /// <summary>
    /// Runs extraction and the sufficiency gate for one partner and reports the finding, drafting
    /// nothing. The pre-flight unit — <see cref="GenerateToolPagesPerPartnerAsync"/> calls it for every
    /// slice before it writes anything, and it is callable on its own to answer "which partners are
    /// ready" without starting a generate.
    /// </summary>
    public async Task<GccPartnerToolReadiness> AssessPartnerToolReadinessAsync(
        GccPartnerToolSlice slice,
        ContentGeneratorProvider provider,
        CancellationToken ct,
        Guid? createId = null)
    {
        // No retrieved pages is a real finding, not a reason to skip the partner: it reports as
        // "no extractable partner pages" rather than disappearing from the readiness list.
        GccPartnerExtractionDocument? extraction = null;
        var reused = false;
        DateTime? bankedAt = null;
        if (slice.Pages.Count > 0)
        {
            // Read before paying. The extraction is ~21 concurrent model calls per partner and it
            // was recomputed on every generate -- on 2026-10-03 four or five times, twice by runs
            // that finished extracting and then died on a provider error with nothing kept. The
            // bank is keyed by a digest of the exact pages, so it is reused only while they are
            // what they were, and is shared by every create on the same partner.
            var digest = PartnerPagesDigest(slice.ProductName, slice.Pages);
            var banked = await _extractionBank.FindBankedAsync(slice.Host, digest, ct);
            if (banked is not null)
            {
                extraction = JsonSerializer.Deserialize<GccPartnerExtractionDocument>(banked.ExtractionJson, PartnerExtractionJsonOpts)
                    ?? throw new InvalidOperationException(
                        $"The banked extraction for {slice.Host} ({digest}) is unreadable. It is not re-extracted "
                        + "silently: a bank row that cannot be read is a defect to see, not a cache miss.");
                reused = true;
                bankedAt = banked.ExtractedAtUtc;
            }
            else
            {
                extraction = await _partnerExtraction.ExtractFromPagesAsync(slice.Pages, [slice.ProductName], ToLlm(provider), ct);

                // Successes only. A failed page is a fault -- a draining balance, a deprecated
                // parameter -- and banking it would make a billing incident a permanent property
                // of the partner. Banked per partner, not at the end, so a run that dies on the
                // fourth partner keeps the first three.
                if (extraction.PagesFailed == 0)
                {
                    await _extractionBank.BankAsync(
                        new BankGccPartnerExtractionCommand(
                            slice.Host,
                            digest,
                            createId,
                            slice.ProductName,
                            JsonSerializer.Serialize(extraction, PartnerExtractionJsonOpts),
                            extraction.PagesAttempted),
                        ct);
                }
            }
        }

        // A failed page is a fault, not a shortage, and partial extraction is failure (AGENTS.md).
        // This read HasSufficientPartnerData alone, so a partner with 5 of 7 pages failed on a
        // provider error and three categories filled from the other two was marked ready, drafted
        // from the surviving subset, and -- because the row read ready -- shown without the
        // coverage line that names the fault.
        var ready = extraction is not null && extraction.PagesFailed == 0 && HasSufficientPartnerData(extraction);

        var coverage = reused
            ? $"reused banked extraction from {bankedAt:yyyy-MM-dd HH:mm} UTC; {DescribePartnerDataCoverage(extraction)}"
            : DescribePartnerDataCoverage(extraction);

        return new GccPartnerToolReadiness(
            slice.ProductName,
            slice.Host,
            ready,
            coverage,
            extraction?.PagesAttempted ?? 0,
            extraction?.PagesFailed ?? 0,
            extraction is null ? 0 : CountPopulatedPartnerDataCategories(extraction),
            extraction is not null
                && (extraction.FeatureInventory.Count > 0 || extraction.Citables.Count > 0),
            ready ? extraction : null,
            Reused: reused,
            BankedAtUtc: bankedAt);
    }

    /// <summary>
    /// The bank key for a partner's pages: SHA-256 over the pages sorted by URL, each contributing
    /// its URL and paragraph text, with the product name and extractor version in front.
    /// </summary>
    /// <remarks>
    /// Not the crawl run id: a re-crawl refills the same run id in place (AGENTS.md), so a run-id
    /// stamp would match forever. Not the URL set: a re-crawl yields the same URLs with new text.
    /// The product name is in because extraction is asked for one product by name and a renamed
    /// partner is a different question; the extractor version is in so a schema change re-extracts.
    /// </remarks>
    internal static string PartnerPagesDigest(string productName, IReadOnlyList<GccQuoteablePage> pages)
    {
        var sb = new StringBuilder();
        sb.Append("extractor:").Append(GccPartnerExtractionDocument.CurrentExtractorVersion).Append('\n');
        sb.Append("product:").Append(productName.Trim()).Append('\n');
        foreach (var page in pages.OrderBy(p => p.Url, StringComparer.Ordinal))
        {
            sb.Append(page.Url).Append('\n');
            foreach (var paragraph in page.Paragraphs) sb.Append(paragraph).Append('\n');
            sb.Append('\0');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// A tool page per declared partner — the set-of-five path, and the priority (Jeff, 2026-10-02).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Each page is <i>that product × this keyword</i>, grounded only in that partner's own evidence.
    /// Before this, one page was written with <c>create.Topic</c> as the product name over the pooled
    /// research, so extraction searched every partner's pages for a product named after the keyword and
    /// returned 1 of 22 payload categories twice, against partners carrying 84–226 quotable spans each.
    /// </para>
    /// <para>
    /// <b>Each page stands alone</b> (Jeff, 2026-10-02). A partner with too little evidence refuses its
    /// own page and that refusal is returned, not thrown — the others still ship, as do the other types of
    /// the run when one is refused (<see cref="GccRunSettlement"/>). The caller decides what to do when
    /// <i>every</i> partner refuses.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<ToolPageOutcome>> GenerateToolPagesPerPartnerAsync(
        GccCreateDto create,
        SiteSectionContextDto? section,
        ContentGeneratorProvider provider,
        CancellationToken ct,
        string? mustMentionBlock = null,
        IReadOnlyList<GccGroundedPassage>? passages = null,
        // One product instead of all of them. Same slicing, same grounding, same gate -- Jeff,
        // 2026-10-02: five at once is the priority and single pages are also needed, so this is one
        // method with two call shapes rather than a second path that can drift from this one.
        string? onlyProduct = null,
        // Invoked once, with every partner's verdict, after the pre-flight and BEFORE any drafting.
        // The operator asked to be told before creation (Jeff, 2026-10-02), which is only possible
        // between the two phases -- afterwards is a report, not a pre-flight.
        Func<IReadOnlyList<GccPartnerToolReadiness>, Task>? onReadiness = null,
        // Some of the partners instead of all of them, named by their declared URLs. Jeff,
        // 2026-10-09: "Seeing as a single tool can fail, need a way to select just one tool." Null or
        // empty means every partner, as before.
        IReadOnlyList<string>? onlyPartners = null,
        // The operator ticked "Also write image prompts": each tool page writes its own.
        bool imagePrompts = false)
    {
        var partnerUrls = await PartnerUrlsForAsync(create, ct);

        IReadOnlyList<GccPartnerToolSlice> slices;
        if (!string.IsNullOrWhiteSpace(onlyProduct))
        {
            var wanted = GccPartnerToolSlices.ForProduct(create, partnerUrls, passages ?? [], onlyProduct);
            if (wanted is null)
            {
                // Named a product this project declares no partner for. Refusing by name beats writing
                // an ungrounded page about it.
                return [new ToolPageOutcome(
                    onlyProduct.Trim(),
                    null,
                    $"Refused: '{onlyProduct.Trim()}' is not one of this project's declared partners, so "
                    + "there is no crawl to ground a tool page on.")];
            }

            slices = [wanted];
        }
        else
        {
            slices = GccPartnerToolSlices.Build(create, partnerUrls, passages ?? []);
            if (onlyPartners is { Count: > 0 })
            {
                // Matched by host, the way the slices themselves are keyed. A URL that is not one of
                // this project's partners is refused by name rather than written about ungrounded.
                var unknown = onlyPartners
                    .Where(p => !slices.Any(s => string.Equals(
                        s.Host, GccRequiredToolMentions.HostKeyOf(p), StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                if (unknown.Count > 0)
                {
                    return [.. unknown.Select(p => new ToolPageOutcome(
                        p.Trim(),
                        null,
                        $"Refused: '{p.Trim()}' is not one of this project's declared partners, so there "
                        + "is no crawl to ground a tool page on."))];
                }

                slices = GccPartnerToolSlices.Chosen(slices, onlyPartners);
            }
        }

        if (slices.Count == 0)
        {
            // No declared partners is not a thin page, it is a project that cannot have tool pages at
            // all. Said once, here, rather than five identical refusals.
            return [new ToolPageOutcome(
                create.Topic,
                null,
                "Refused: this project declares no partner URLs, so there is no product for a tool page "
                + "to be about. A tool page is about one partner's product.")];
        }

        // Phase 1 -- pre-flight. Every partner is assessed before any partner is drafted, so the
        // operator learns "three of five can be grounded" before the expensive half starts rather
        // than by counting the artifacts afterwards.
        var readiness = new List<GccPartnerToolReadiness>(slices.Count);
        foreach (var slice in slices)
        {
            readiness.Add(await AssessOrReportFaultAsync(slice, provider, ct, create.Id));
        }

        if (onReadiness is not null) await onReadiness(readiness);

        foreach (var verdict in readiness.Where(r => !r.Ready))
        {
            _logger.LogInformation(
                "Tool page pre-flight: {Product} ({Host}) cannot be grounded -- {Coverage}",
                verdict.ProductName, verdict.Host, verdict.Coverage);
        }

        // Phase 2 -- draft only what passed, reusing phase 1's extraction so a ready partner is
        // extracted once. A partner that failed the pre-flight is refused here by name, with the
        // coverage finding verbatim: the reason is already known, so drafting it to discover the
        // same refusal would be work with a known answer.
        var outcomes = new List<ToolPageOutcome>(slices.Count);
        foreach (var slice in slices)
        {
            var verdict = readiness.First(r => string.Equals(r.Host, slice.Host, StringComparison.OrdinalIgnoreCase));
            if (!verdict.Ready)
            {
                outcomes.Add(new ToolPageOutcome(
                    slice.ProductName,
                    null,
                    $"Refused: a tool page about {slice.ProductName} cannot be grounded in "
                    + $"{slice.Host}'s crawl -- {verdict.Coverage}."));
                continue;
            }

            using var piece = GccRunLog.ForPiece($"tool: {slice.ProductName}");
            try
            {
                var body = await GenerateStartingContentAsync(
                    slice.Narrow(create) with { StartingContentType = "tool" },
                    section,
                    provider,
                    ct,
                    mustMentionBlock,
                    slice.Passages,
                    toolName: slice.ProductName,
                    partnerExtraction: verdict.Extraction,
                    imagePrompts: imagePrompts);
                outcomes.Add(new ToolPageOutcome(slice.ProductName, body, null));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Still caught: passing the pre-flight means the page can be grounded, not that every
                // later guard (quote verification, required mentions, provenance) will pass.
                if (GccRunFault.IsRefusal(ex))
                {
                    _logger.LogInformation(
                        "Tool page for {Product} ({Host}) was not written: {Reason}",
                        slice.ProductName, slice.Host, ex.Message);
                }
                else
                {
                    // Not a guard's refusal: the code failed while writing this page. Its stack goes to
                    // the log and to the run's record, so the cause can be read rather than guessed.
                    _logger.LogError(
                        ex, "Tool page for {Product} ({Host}) failed with a fault", slice.ProductName, slice.Host);
                    await GccRunLog.RecordIfAnyAsync(
                        "fault", new { step = "tool page", partner = slice.ProductName, fault = GccRunFault.Describe(ex) });
                }

                outcomes.Add(new ToolPageOutcome(slice.ProductName, null, ex.Message));
            }
        }

        return outcomes;
    }

    public async Task<string> GenerateStartingContentAsync(
        GccCreateDto create,
        SiteSectionContextDto? section,
        ContentGeneratorProvider provider,
        CancellationToken ct,
        string? mustMentionBlock = null,
        IReadOnlyList<GccGroundedPassage>? passages = null,
        // The product this page is about, when the caller knows it. Topic is the problem (GccTopic), so
        // it cannot also be the subject -- that collapse is what sent extraction looking for a product
        // named after the keyword. Null keeps the old behaviour for callers with no partner to name.
        string? toolName = null,
        // Extraction already run and already gated by the tool pre-flight. Passed down so a partner
        // that passed readiness is not extracted a second time to draft it. Null means extract here,
        // which is every non-tool type and every caller that did no pre-flight.
        GccPartnerExtractionDocument? partnerExtraction = null,
        // The operator ticked "Also write image prompts". Read by the tool page; the standalone
        // image-prompt type below is an explicit tick of its own and ignores it.
        bool imagePrompts = false)
    {
        ValidateSiteSectionGate(create.ProjectSiteRunId, section);
        ValidateBriefRequired(create);
        var briefBlock = BuildBriefAndResearchBlock(create);
        if (!string.IsNullOrWhiteSpace(mustMentionBlock))
            briefBlock = $"{briefBlock}\n\n{mustMentionBlock}";

        // Accepts both spellings: the frontend's content-types.ts sends kebab-case ("image-prompt");
        // "imagePrompt" is kept too since it's what this check used to require exclusively, and
        // nothing here can prove no other caller still sends it.
        if (string.Equals(create.StartingContentType, "imagePrompt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(create.StartingContentType, "image-prompt", StringComparison.OrdinalIgnoreCase))
        {
            // Topic only. This also required Notes, which the frontend never sends (createGccCreate
            // posts notes: null and collects none), so "Image prompt" -- an enabled picker option --
            // failed every generate it was part of, and under one-fails-all took the pillar and
            // blog beside it down too. The brief is already required by ValidateBriefRequired above and
            // every field of it is sent (BriefFieldReachTests); the research block, which this used to
            // send as well for one picture, is not. Notes are read when present.
            if (string.IsNullOrWhiteSpace(create.Topic))
                throw new InvalidOperationException("Standalone image prompt requires a topic.");
            var imageNotes = BuildBriefFieldsBlock(ExtractBriefFields(create.BriefJson));
            if (!string.IsNullOrWhiteSpace(mustMentionBlock))
                imageNotes = $"{imageNotes}\n\n{mustMentionBlock}";
            return await GenerateImagePromptJsonAsync(
                create.Topic,
                string.IsNullOrWhiteSpace(create.Notes) ? imageNotes : $"{imageNotes}\n\n{create.Notes}",
                null,
                provider,
                ct);
        }

        // Accepts both spellings: content-types.ts's live picker sends "tool" ("Tool page"), never
        // "aiTool" -- confirmed directly, 2026-09-22, while scoping partner-grounding work.
        // GccGroundingResolver.RequiredCrawlTypes already hedged both spellings as separate keys;
        // this routing check hadn't. Without this fix, selecting "Tool page" skipped this branch
        // entirely and fell through to the generic long-form path below, bypassing partner
        // grounding altogether -- so "aiTool" is kept only because something might still send it,
        // not because it's the live value.
        if (string.Equals(create.StartingContentType, "aiTool", StringComparison.OrdinalIgnoreCase)
            || string.Equals(create.StartingContentType, "tool", StringComparison.OrdinalIgnoreCase))
        {
            // Neither the research nor the brief. GenerateToolPageAsync hands the research to the tool
            // prompts once, as their evidence block, and those prompts print the brief once themselves
            // (BuildOpeningGuidance on the opening, BuildBriefBodyGuidance on every other call). Until
            // 2026-10-10 the brief was here as well, twice more, in two other wordings.
            var toolSource = BuildAudience(create, section, withBrief: false);
            if (!string.IsNullOrWhiteSpace(mustMentionBlock))
                toolSource = $"{mustMentionBlock}\n\n{toolSource}";
            var tool = await GenerateToolPageAsync(
                toolName: string.IsNullOrWhiteSpace(toolName) ? create.Topic : toolName.Trim(),
                brief: create.Notes,
                sourceContext: toolSource,
                department: string.IsNullOrWhiteSpace(create.Department) ? "marketing" : create.Department,
                relatedArticleUrl: null,
                provider: provider,
                ct: ct,
                create: create,
                passages: passages,
                extraction: partnerExtraction,
                imagePrompts: imagePrompts);
            return JsonSerializer.Serialize(new
            {
                // "Ramp: Automated Approval Workflows": a tool is written within the keyword and the
                // problem it solves, so its title says both (Jeff, 2026-10-07). The product stays in its
                // own field, which the export's slug reads, so the URL stays /tools/.../ramp.
                title = ToolPageTitle(tool.Name, create.Topic),
                productName = tool.Name,
                metaDescription = tool.Metadata.MetaDescription,
                summary = tool.Metadata.Summary,
                warnings = tool.Warnings ?? [],
                body = tool.Document,
                jsonLdSchema = tool.JsonLdSchema,
            }, CwDocumentJson);
        }

        // Content Creator long-form: CWV2 standalone blog body + persisted brief/research.
        var llm = GetLlm(provider);
        var consultantAppendix = BuildConsultantAppendix(create);
        // The research and what the operator asked to be named, without the brief: the blog's prompt
        // builders print it once themselves. Until 2026-10-10 it was here twice more.
        var longFormSource = BuildResearchBlock(create);
        if (!string.IsNullOrWhiteSpace(mustMentionBlock))
            longFormSource = longFormSource.Length == 0 ? mustMentionBlock : $"{longFormSource}\n\n{mustMentionBlock}";
        var sourceContext = longFormSource.Length == 0
            ? BuildAudience(create, section, withBrief: false)
            : $"{longFormSource}\n\n{BuildAudience(create, section, withBrief: false)}";
        if (consultantAppendix.Length > 0)
            sourceContext = $"{sourceContext}\n\n{consultantAppendix}";
        var brief = ExtractBriefFields(create.BriefJson);
        var context = BuildMinimalContext(
            create.Topic,
            sourceContext,
            ToLlm(provider),
            create.Department,
            brief.Segment,
            brief.Details,
            brief.Notes,
            brief.Angle,
            brief.PrimaryIntent,
            brief.SecondaryIntent,
            brief.BuyingStage,
            brief.ToneOfVoice,
            brief.EeatSignals,
            brief.LengthBand);
        // The outline is planned for this post, not taken from a constant. The three headings that
        // used to sit here -- "Overview", "Key considerations", "Next steps" -- shipped on every
        // blog this path produced, and a section called "Key considerations" has nothing in
        // particular to say, which is the whole of why these came back short (Jeff, 2026-09-23:
        // "The headings reflect why content word count is so drastically low").
        var metaResult = await llm.CompleteAsync(_prompts.BuildStandaloneBlogMetadataPrompt(context), ct);
        var planned = await WithoutEmDashesAsync(
            RequireCompleteMetadata(
                LlmResponseJsonParser.Parse<BlogMetadataDraft>(metaResult.Content, "standalone blog metadata"),
                "standalone blog metadata"),
            "standalone blog metadata");
        var metadata = planned with
        {
            MetaDescription = Truncate(planned.MetaDescription, 160),
        };

        // The hook first, so the body continues it rather than restarting in reference voice at the
        // first H2. This path used to promote the model's first body section into the lede slot,
        // which is both no hook at all and one section short.
        var blogLedeResult = await llm.CompleteAsync(
            _prompts.BuildStandaloneBlogLedePrompt(context, metadata), ct);
        var (standaloneLede, _) = LlmResponseJsonParser.ParseLede(blogLedeResult.Content, "standalone blog lede");

        var bodyResult = await llm.CompleteAsync(
            _prompts.BuildStandaloneBlogBodyPrompt(context, metadata, revisionNotes: null, lede: standaloneLede),
            ct);
        var sections = LlmResponseJsonParser.ParseSections(bodyResult.Content, "standalone blog body");
        if (sections.Count == 0)
            throw new InvalidOperationException("CWV2 blog body returned no sections.");
        var blogDocument = new ContentDocument(standaloneLede with { Tag = "h2" }, sections);
        blogDocument = ContentGuardrail.Apply(blogDocument).Document;
        blogDocument = Guardrail.GccEmDash.Clean(blogDocument).Document;
        return JsonSerializer.Serialize(blogDocument, CwDocumentJson);
    }

    public async Task<string> GenerateImagePromptJsonAsync(
        string topic,
        string? notes,
        string? artifactContext,
        ContentGeneratorProvider provider,
        CancellationToken ct)
    {
        var llm = GetLlm(provider);
        var result = await llm.CompleteAsync(
            _prompts.BuildStandaloneImagePrompt(topic, notes, artifactContext),
            ct);

        // The model's own fields, read and written back by this code. A reply that is not an image prompt
        // is refused. It used to be wrapped whole as the `prompt` with a canned style, which put whatever the
        // model had said -- an apology, an explanation, a half-written object -- into the field an image is
        // generated from, and called it a success.
        var reply = LlmResponseJsonParser.Parse<StandaloneImagePromptReply>(
            result.Content ?? string.Empty,
            "the page's image prompt",
            "image prompt",
            static r => string.IsNullOrWhiteSpace(r.Prompt) ? "the reply carried no prompt" : null);
        // The model wrote the scene; the palette and lighting are appended here, and a scene outside the
        // band is refused rather than saved.
        return JsonSerializer.Serialize(
            reply with { Prompt = GccImageStyle.Complete(reply.Prompt, "the picture") }, JsonOpts);
    }

    private sealed record StandaloneImagePromptReply(
        string? Prompt,
        string? Style,
        string? NegativePrompt,
        string? AspectRatio,
        string? ImageModel,
        string? StylePreset,
        string? Notes);

    /// <summary>
    /// CWV2 tool page: body + ToolMetadataDraft + SoftwareApplication JSON-LD
    /// (same contract as ToolPageGenerator.GenerateOneToolAsync).
    /// </summary>
    public sealed record ToolPageResult(
        string Name,
        string Slug,
        ContentDocument Document,
        ToolMetadataDraft Metadata,
        string JsonLdSchema,
        string? RelatedArticleUrl,
        int WordCount,
        /// <summary>What the page ships with that the operator should see. Empty is the normal case.</summary>
        IReadOnlyList<string>? Warnings = null);

    public async Task<ToolPageResult> GenerateToolPageAsync(
        string toolName,
        string? brief,
        string? sourceContext,
        string department,
        string? relatedArticleUrl,
        ContentGeneratorProvider provider,
        CancellationToken ct,
        string? preferredSlug = null,
        GccCreateDto? create = null,
        IReadOnlyList<GccGroundedPassage>? passages = null,
        // A pre-flight's extraction for this same product and these same pages. Supplied, it replaces
        // the call below; the gate still runs on it, so a supplied document is verified here exactly
        // as a freshly extracted one is and this stays fail-closed at the drafting site.
        GccPartnerExtractionDocument? extraction = null,
        // The operator ticked "Also write image prompts". Off, no image-prompt call is made.
        bool imagePrompts = false)
    {
        var llmType = ToLlm(provider);
        var llm = GetLlm(provider);

        var name = toolName.Trim();
        var slug = string.IsNullOrWhiteSpace(preferredSlug) ? Slugify(name) : preferredSlug.Trim();
        var description = string.Join(
            "\n",
            new[] { brief, sourceContext }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var app = new SoftwareApplicationDescriptor(name, string.IsNullOrWhiteSpace(description) ? null : description);

        // Partner grounding, 2026-09-22: this page was never grounded in the real partner extraction
        // spec (plans/partner-extraction-complete.md, restored after being swept as collateral) even
        // though the create form's own commit message once claimed it was. The quoteables here are
        // whatever GccGroundingResolver already resolved for this create's partner URLs and merged
        // into ResearchJson -- the same data pillar/blog now read via Stage 2, just run through the
        // richer extraction service instead of rendered as prose.
        var toolResearch = create is null ? null : GccResearchFetchService.Deserialize(create.ResearchJson);
        var partnerPages = toolResearch?.Quoteables ?? [];
        // The product's own domain, for the SoftwareApplication's url. The partner crawl seeds are
        // the vendor's own pages, so it is known here -- and only here; the orchestrator's tool
        // path has no such source and leaves it unset rather than guessing.
        //
        // Fail closed on ambiguity: several partners' pages can land in one create's research until
        // per-partner pages ship (plans/tool-page-per-partner.md), and picking one of several
        // origins would attach the wrong company's domain to this product.
        var partnerOrigins = partnerPages
            .Select(pg => Uri.TryCreate(pg.Url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : null)
            .Where(o => !string.IsNullOrWhiteSpace(o))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        // A page on the partner's help or documentation address is in this partner's pages since
        // 2026-10-12 (GccPartnerToolSlices). It is the partner's evidence and not the product's domain:
        // an address under another one here is left out, so "help.partner.com" beside "partner.com"
        // is still one domain and not an ambiguity.
        var partnerDomains = partnerOrigins
            .Where(origin => !partnerOrigins.Any(other =>
                GccRequiredToolMentions.HostKeyOf(origin).EndsWith(
                    "." + GccRequiredToolMentions.HostKeyOf(other), StringComparison.Ordinal)))
            .ToList();
        if (partnerDomains.Count == 1)
        {
            app = app with { Url = partnerDomains[0] };
        }

        var partnerExtraction = extraction ?? (partnerPages.Count == 0
            ? null
            : await _partnerExtraction.ExtractFromPagesAsync(partnerPages, [name], llmType, ct));
        // Same gate as the pre-flight: a failed page is a fault, and a page drafted from the
        // pages that happened to survive is the middle state AGENTS.md forbids.
        var groundedExtraction = partnerExtraction is not null
            && partnerExtraction.PagesFailed == 0
            && HasSufficientPartnerData(partnerExtraction)
            ? partnerExtraction
            : null;

        // Fail closed, not a silent degrade to generic content: GccGroundingResolver already
        // refuses this content type at the controller before generation starts when the project
        // has no partner URLs or none are indexed (RequiredFor("aitool") = [Partner]). This is the
        // second half of that same policy -- grounding can pass that gate (partner URLs exist,
        // something is indexed) and still hand back pages extraction finds nothing usable in. A
        // Tool/Partner page written from generic brief text in that state is exactly the "aiTool
        // output type... resolves grounded tool/partner data server-side" claim that was never
        // actually true -- it must refuse here, not quietly repeat that gap.
        //
        // Strengthened 2026-09-22 (Jeff): "does any one of 22 payload categories have anything in
        // it" was a reported failure that did not terminate -- a create with a single ICP entry and
        // nothing else passed this gate, then wrote 3,500-5,000 words across six sections with zero
        // code-level check on any of it. Tool is the revenue-critical content type and must meet at
        // least the rigor Pillar/Blog get from GccHeadingProvenanceGuard's per-heading evidence
        // check, not less -- see HasSufficientPartnerData below for the real bar.
        if (create is not null && groundedExtraction is null)
        {
            var coverage = DescribePartnerDataCoverage(partnerExtraction);
            // "Refused:" is not decoration -- GenerateAsync's first catch filters on that prefix to
            // answer 400 (an operator-facing decision), and everything else falls through to a 503
            // "Generate validation/config failed". This refusal is deliberate and correct, so it
            // was being reported to the operator as "Service Unavailable", as though GeekAPI were
            // down (Jeff, 2026-09-22). Same prefix convention GccGroundingResolver's refusals get.
            // Extraction is asked for one product by name, and on the Create path that name is
            // create.Topic -- so a create whose topic is a keyword rather than a product sends the
            // extractor looking for a product that does not exist, across partner sites that are full
            // of material about real ones. Five partners with 84-226 quotable spans each and 130+
            // features between them yielded 1 of 22 categories, twice, with different partner sets
            // (Jeff's own per-partner counts, 2026-10-01). So the refusal names what it searched for:
            // without that, abundant evidence reads as missing evidence and the operator re-crawls
            // partners that were never the problem.
            var searchedFor = string.IsNullOrWhiteSpace(name) ? "(no name)" : name.Trim();
            throw new InvalidOperationException(
                // '{name}' is the tool page being written, not the source of the evidence -- the
                // evidence comes from the project's partner sites. The old phrasing read as though
                // partner grounding were expected to be found inside that term (Jeff, 2026-09-22).
                $"Refused: Partner grounding required. The tool page '{name}' must be grounded in "
                + $"the project's partner evidence; indexed partner crawl data exists, but "
                + $"extracting it yielded too little to write a full page ({coverage}). "
                + $"Extraction searched {partnerPages.Count} retrieved partner page(s) for a product "
                + $"named \"{searchedFor}\" -- if that is a keyword rather than one partner's product, "
                + "that is why the categories are empty, and no amount of partner crawling will fill "
                + "them. Not generating a thinly-grounded page.");
        }

        var extractedToolResearchJson = groundedExtraction is null
            ? null
            : JsonSerializer.Serialize(groundedExtraction, PartnerExtractionJsonOpts);
        var toolType = RequireType("tool");

        var paragraphs = new List<string>();
        if (!string.IsNullOrWhiteSpace(sourceContext))
            paragraphs.Add(sourceContext.Trim());
        if (!string.IsNullOrWhiteSpace(brief))
            paragraphs.Add(brief.Trim());

        // Built by the shared BuildMinimalContext, not by hand. This was a duplicate of that
        // method's construction, identical field for field except that it passed none of the brief
        // -- no ContentAngle, no AudienceSegment, no PrimaryIntent, no ToneOfVoice -- so
        // BuildOpeningGuidance's `hasBrief` check was false on the tool path and the lede type was
        // chosen with nothing to go on. Jeff, 2026-09-23: "The right lede, based off of the 'Angle
        // for SEO' already supplied but apparently not used?" -- supplied, and never delivered.
        //
        // Pillar reaches the same method through BuildPillarContext and passes all seventeen
        // fields; Tool passing none is exactly the second-class treatment that keeps recurring.
        var dept = string.IsNullOrWhiteSpace(department) ? "marketing" : department.Trim();
        var toolBrief = ExtractBriefFields(create?.BriefJson);
        // The create's topic, not the product's name. This passed `name`, so BuildMinimalContext
        // derived TargetKeyword from "Stampli" -- and every SEO instruction the writer gets
        // interpolates TargetKeyword: the opening slot became "the problem this reader has with
        // Stampli today", SeoBodyInstruction asked for "Stampli" in a heading, and the page was
        // scored (GccController.Seo, GcwSeoAnalyzer) against the create's keyword, which it had
        // never been told. 0.00% density on a page about exactly that keyword, 2026-10-03. The
        // product is the page's subject and reaches the prompt as `app`; the keyword is the topic's.
        // The legacy no-create path has only the name, and keeps it.
        var toolTopic = create?.Topic is { Length: > 0 } createTopic ? createTopic : name;
        var context = BuildMinimalContext(
            toolTopic,
            string.Join("\n\n", paragraphs),
            llmType,
            dept,
            toolBrief.Segment,
            toolBrief.Details,
            toolBrief.Notes,
            toolBrief.Angle,
            toolBrief.PrimaryIntent,
            toolBrief.SecondaryIntent,
            toolBrief.BuyingStage,
            toolBrief.ToneOfVoice,
            toolBrief.EeatSignals,
            toolBrief.LengthBand);

        // Equal to Pillar's outline in count and per-section depth (Jeff, 2026-09-22: Tool must be
        // equal in word count to Pillar if not longer). It is read from ToolPrompts rather than
        // written out again here: this literal was the third copy of that list, sitting under a
        // comment saying it had to be kept in sync with a fourth copy inside BuildToolBodyPrompt.
        // EvidenceBlock carries the QUOTEABLE RESEARCH block: the passages GccGroundingResolver
        // merged into ResearchJson. The lede reads it from this context, and WriteToolDraftAsync below
        // keeps it and appends the competitor and own-site blocks after it, so the body sees all
        // three. ExtractedResearchJson is the other half -- the partner extraction, which reaches
        // the body as PARTNER DATA.
        //
        // Empty research renders an empty string and the append is skipped.
        // The operator's framing for this product: the category's and what was entered in the tool's
        // own section, both. Resolved here because this is the only point that has both the create's
        // brief and the product's name -- which is what keys the tool's section to a host. The tool's
        // prompts print it: the problem into the hook, and all of it into every body request.
        var toolPartnerUrls = create is null ? null : await PartnerUrlsForAsync(create, ct);
        var toolFraming = create is null
            ? null
            : GccNicheFramingReader.ForProduct(create.BriefJson, toolPartnerUrls, name);
        // The operator's FAQ for this tool alone -- its own perTool entry, never the category's: each
        // question with the answer entered for it, written in ToolFaqAsync (2026-10-08: FAQ fields for
        // the tool pages; 2026-10-13: the answer is the operator's).
        IReadOnlyList<GccFaqEntry> toolFaq = create is null
            ? []
            : GccNicheFramingReader.ToolFaq(create.BriefJson, toolPartnerUrls, name);

        var toolOutlineCtx = new ContentTypes.ContentTypePromptContext(
            context, App: app, ToolSlug: slug, ExtractedResearchJson: extractedToolResearchJson,
            EvidenceBlock: create is null ? null : BuildResearchBlock(create),
            ToolFraming: toolFraming);
        var pillarMeta = new ArticleMetadataDraft(
            Title: name,
            MetaDescription: Truncate((brief ?? name).Trim(), 160),
            Keywords: [.. new[] { name, context.TargetKeyword }
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Distinct(StringComparer.OrdinalIgnoreCase)],
            SectionOutline: [.. toolType.OutlineFor(toolOutlineCtx).Select(sl => sl.Label)]);

        // The hook is written before the body, so the body can continue it. It used to run after --
        // the page was drafted in reference voice and an opening was fitted to the front of it
        // afterwards, which is exactly how a page reads well for three paragraphs and then turns
        // into a chore (Jeff, 2026-09-23: "While it starts off nice with a story, it becomes dull
        // and a chore to read afterward").
        //
        // BuildArticleLedePrompt is the shared 12-type lede path, not a Tool-specific copy: the
        // taxonomy is chosen against this brief's audience, angle, intent and tone. Tool had no
        // lede call at all until 2026-09-23 -- its first body section was promoted into the lede
        // slot, so every tool page opened with a section headed "Overview" and the outline quietly
        // lost a section.
        //
        // The hook is additive, the way the FAQ section is: all six outline sections survive. Tool
        // must equal or exceed Pillar in length, so a lede that consumed a section would push it
        // the wrong way.
        //
        // Reached through toolType.Lede, not by calling the builder here. This called
        // _prompts.BuildArticleLedePrompt directly until 2026-09-29, which left ToolPrompts.Lede
        // with zero callers -- a type's own prompt decision made somewhere else, which is the exact
        // defect IContentTypePrompts exists to remove (see its docstring: "the choice of which to
        // call made in a switch elsewhere"). Routing it through the type is also what gets the
        // opening its evidence, since that is what carries EvidenceBlock.
        //
        // Every amount in this partner's evidence that is not in US dollars, named for the opening
        // and for each part of the body. Read from everything the page is written from -- the research
        // block and the extraction here, the competitor and own-site blocks further down.
        // The site's tools that are not this project's partners stay out of what this page reads too,
        // as they do for the pillar and the blog. None on the orchestrator's create-less path.
        IReadOnlyList<string> toolUnlisted = create is null ? [] : (await PartnerToolsAsync(create, ct)).Unlisted;

        // What the body reads beside its partner's research: the publisher's positions, the competitor
        // pages the searches returned with the heading outline of each, and the site's own coverage.
        // The body's evidence is the research block AND these, never one in place of the other.
        //
        // The heading outlines are new here (2026-10-12). One of this page's sections is "how a buyer
        // should judge this product -- fit, pricing, and the adjacent approaches they are also
        // weighing", and it was written with the competitors' text and no sight of how their pages
        // are laid out. A tool page tags no heading, so the block is worded without the tag rule.
        //
        // With every competitor page, or with the first few when a request is more than its model
        // accepts with all of them (RequestThatFitsAsync).
        IReadOnlyList<GccCompetitorPageAnalysis> toolCompetitorAnalyses =
            create is null ? [] : await ResolveCompetitorAnalysesAsync(create, ct);
        if (create is not null)
        {
            await RecordCompetitorPagesWithoutOutlineAsync($"the tool page '{name}'", create, toolCompetitorAnalyses);
        }

        string ToolCompetitorBlock(bool everyCompetitorPage) => create is null
            ? string.Empty
            : string.Join(
                Environment.NewLine,
                new[]
                    {
                        BuildPublisherPositionsBlock(create, toolUnlisted),
                        BuildCompetitorHeadingBlock(
                            toolCompetitorAnalyses, toolResearch?.CompetitorQuoteables, everyCompetitorPage, tagged: false),
                        BuildCompetitorResearchBlock(create, everyCompetitorPage),
                        BuildOwnSiteCoverageBlock(create, toolUnlisted),
                    }
                    .Where(b => b.Length > 0));
        var toolCompetitorBlock = ToolCompetitorBlock(everyCompetitorPage: true);

        var toolForeignAmounts = Guardrail.GccCurrencyGrammar.ForeignAmountsInstruction(string.Join(
            Environment.NewLine,
            toolOutlineCtx.EvidenceBlock ?? string.Empty,
            Guardrail.GccJsonEvidence.TextOf(extractedToolResearchJson),
            toolCompetitorBlock));
        // What each request of this page carries of its partner's research: all of it while the request
        // is within what its model accepts, and otherwise what is chosen for the room it has, the
        // opening first (RequestThatFitsAsync), as for the pillar and the blog. A tool page's sections
        // name no label, so its passages are taken in the search's own order. Null on the
        // orchestrator's create-less path, which has no research to count.
        var toolPageResearch = create is null
            ? null
            : new GccResearchPerRequest(GccPageResearch.PagesOf(toolResearch), toolPartnerUrls);
        if (toolPageResearch is not null)
        {
            await GccRunLog.RecordIfAnyAsync("evidence-labels", toolPageResearch.LabelsRecord());
        }

        var toolOutline = toolType.OutlineFor(toolOutlineCtx);
        // The hook is handed the publisher's positions after its research, as the pillar's and the
        // blog's openings are (2026-10-12). Until then a tool page's opening was the one opening
        // written without what the publisher states on its own site.
        var toolLedeCtx = toolOutlineCtx with
        {
            Metadata = pillarMeta,
            EvidenceBlock = WithForeignAmountsNamed(
                create is null
                    ? toolOutlineCtx.EvidenceBlock
                    : WithPublisherPositions(toolOutlineCtx.EvidenceBlock ?? string.Empty, create, toolUnlisted),
                toolForeignAmounts),
        };
        var ledeResult = await llm.CompleteAsync(
            toolPageResearch is null || create is null
                ? toolType.Lede(toolLedeCtx)
                : await RequestThatFitsAsync(
                    llm,
                    toolPageResearch,
                    labels: [],
                    $"Tool page '{name}' opening",
                    call: 0,
                    of: (toolOutline.Count + SectionsPerBatch - 1) / SectionsPerBatch,
                    // The opening shows no competitor page, so only its partner's research can give way.
                    carries => toolType.Lede(carries.Passages is null
                        ? toolLedeCtx
                        : toolLedeCtx with
                        {
                            EvidenceBlock = WithForeignAmountsNamed(
                                WithPublisherPositions(BuildResearchBlock(create, carries.Passages), create, toolUnlisted),
                                toolForeignAmounts),
                        })),
            ct);
        var (toolLede, _) = LlmResponseJsonParser.ParseLede(ledeResult.Content, $"tool page '{name}' lede");

        // `brief` used to be passed positionally here, landing in the revisionNotes slot -- every
        // first-time generation had its own brief framed to the model as "REVISION REQUIRED --
        // address the reviewer's feedback," phantom feedback on a draft that never existed. It
        // already reaches the model correctly via app.Description ("Tool summary: ..." below), so
        // dropping it here removes a misleading duplicate, not the only copy.
        // In batches, same reason as the pillar: this page's own outline asks for 3,200-4,400 words
        // and a single response holds about 3,000 in this JSON.
        // Cut before the body is written, not after: the writer quotes from this list and the guard
        // checks the draft against it, so both must be looking at the same one.
        //
        // From the typed passages, not the retrieved pages. A passage carries the crawl page's
        // blocks mapped kind for kind, so a candidate is the page's own prose -- where
        // GccQuoteablePage.Paragraphs is RenderChunk output with "Section:" / "Context:" /
        // "Specific detail:" labels interleaved, which had to be stripped back off by guesswork. A
        // block the crawler typed as a quotation is also taken whole rather than sentence-split.
        //
        // ReadTypedPassagesAsync already paid for these on every generate and nothing read them
        // (GccGroundingOutcome.PartnerPassages had no consumer in the solution).
        var quoteCandidates = GccQuoteCandidates.From(passages ?? []);

        // FAQ, additional to the body's own word-count target, not part of it (Jeff, 2026-09-22).
        // Sourced only from the partner FAQ pairs the extraction read off the partner's pages --
        // never invented and never re-derived the way Pillar's PAA-driven FAQ section has to answer
        // from scratch. The pairs are model-extracted and nothing checks them against the page text
        // before this call; GccPartnerFaqAsset.VerifiedAnswer is a field name, not a verification.
        //
        // Written once, after the body draft, and the draft the guard sees carries it. Two sources,
        // one section: the partner's own FAQ (paraphrased, never re-derived) and the operator's
        // questions for this tool, each written from the answer the operator entered for it. A
        // question with no answer entered is left out and reported as a gap -- never answered from
        // general knowledge (2026-10-08: FAQ fields for the tool pages).
        //
        // From 2026-10-10 to 2026-10-13 each question was searched for in the partner's crawl and
        // answered only where a passage answered. The answer is the operator's now (Jeff, 2026-10-13:
        // "no longer query for answer passages"), and nothing is searched for.
        Section? toolFaqSection = null;
        var toolFaqWritten = false;
        async Task<Section?> ToolFaqAsync(List<string> shortfalls)
        {
            if (toolFaqWritten) return toolFaqSection;
            toolFaqWritten = true;
            Section? head = null;
            var children = new List<Section>();
            // A request of this section that fails loses what it was to write and nothing else: it is
            // named among the page's gaps, the requests after it are still sent, and the page is kept.
            // Until 2026-10-13 the failure was thrown out of here and refused the whole tool page, which
            // is how that day's run lost ADP's to one reply that ended in 2,481 spaces. Nothing is sent
            // a second time.
            if (groundedExtraction is { FaqBank.Count: > 0 })
            {
                try
                {
                    var faqResult = await llm.CompleteAsync(
                        _prompts.BuildToolFaqSectionPrompt(context, pillarMeta, app, groundedExtraction.FaqBank),
                        ct);
                    head = LlmResponseJsonParser.ParseSection(faqResult.Content, "h2", $"tool page '{name}' FAQ section");
                    children.AddRange(head.Children);
                }
                catch (ContentGenerationException ex)
                {
                    shortfalls.Add(
                        $"FAQ: the request that writes the {groundedExtraction.FaqBank.Count} question(s) taken from "
                        + $"{name}'s own pages failed, and they were left out. {ex.Message.Trim()}");
                    await GccRunLog.RecordIfAnyAsync("faq", new
                    {
                        tool = name,
                        partnerQuestions = groundedExtraction.FaqBank.Count,
                        outcome = "request failed",
                        reason = ex.Message,
                    });
                }
            }

            if (toolFaq.Count > 0)
            {
                // The pillar's and the blog's writer, question for question: one way a page's FAQ is
                // written from the operator's answers, and one set of things reported about it.
                var answered = await WriteFaqInBatchesAsync(
                    llm,
                    answers => _prompts.BuildToolFaqFromAnswersPrompt(context, pillarMeta, app, answers),
                    toolFaq,
                    "FAQ",
                    GccFaqAnswers.ToolBox,
                    shortfalls,
                    ct,
                    recordAs: $"tool page '{name}' FAQ");
                if (answered is not null)
                {
                    head ??= answered;
                    children.AddRange(answered.Children);
                }
            }

            if (head is null || children.Count == 0) return null;
            toolFaqSection = head with { Children = children };
            return toolFaqSection;
        }

        // A tool page carries at most one block quotation of the partner, in their own published
        // words (Jeff, 2026-09-26: "I want a blockquote in each tool"). The prompt asks for it when
        // a listed span earns it; the guard is what keeps it honest -- without a check the model
        // could return one it wrote itself carrying a real company's URL on its cite, and
        // ContentGuardrail passes quotes through untouched by design. A page with no quotation is
        // not refused (Jeff, 2026-10-08): the guard reports `blockquote-missing` as a gap and the
        // page ships, because on a thin crawl no listed span may answer the problem and an invented
        // one is worse than none.
        //
        // Scoped to `create is not null` (no candidates, no quotation check), the same boundary the
        // partner-grounding refusal above draws. The legacy no-create path has no partner evidence at
        // all, so requiring a partner quote there would be requiring an invented one.
        var toolGuardInputs = GuardInputsFor(
            create,
            context,
            ContentTypes.GccLongFormTypes.Tool,
            provenance: null,
            requiredTools: [name],
            evidenceText: string.Join(
                Environment.NewLine,
                toolOutlineCtx.EvidenceBlock ?? string.Empty,
                toolCompetitorBlock,
                brief ?? string.Empty),
            quoteCandidates: create is null ? null : quoteCandidates,
            extractionJson: extractedToolResearchJson);

        async Task<GccDraft> WriteToolDraftAsync()
        {
            var shortfalls = new List<string>();
            var callsUnderFloor = new List<string>();
            var written = await GenerateSectionsInBatchesAsync(
                llm,
                toolType,
                toolOutlineCtx with
                {
                    Metadata = pillarMeta,
                    Lede = toolLede,
                    EvidenceBlock = string.Join(
                        Environment.NewLine,
                        new[] { toolOutlineCtx.EvidenceBlock, toolCompetitorBlock, toolForeignAmounts }
                            .Where(b => !string.IsNullOrWhiteSpace(b))),
                    QuoteCandidates = quoteCandidates,
                },
                toolOutline,
                $"Tool page '{name}'",
                ct,
                callsUnderFloor,
                // Each request is counted before it is sent. Only when all of it is more than its model
                // accepts does something give way: the competitor pages beyond the first few, then the
                // partner passages not chosen for it. The publisher's positions and the site's own
                // coverage are whole in every request.
                toolPageResearch,
                create is null
                    ? null
                    : carries => string.Join(
                        Environment.NewLine,
                        new[]
                            {
                                BuildResearchBlock(create, carries.Passages),
                                ToolCompetitorBlock(carries.EveryCompetitorPage),
                                toolForeignAmounts,
                            }
                            .Where(b => !string.IsNullOrWhiteSpace(b))),
                create is null ? null : CompetitorPagesThatGiveWay(create));

            // Every block quotation resolved first, before anything else reads the page: the partner's
            // by its number, a point of law's by its words on a page the writer was shown, the cite
            // written by code. What matches nothing is deleted and named, and the page is kept
            // (GccQuotations; Jeff, 2026-10-22). A quotation chosen by number carries empty runs until
            // it is resolved.
            var (toolHook, resolved) = await ResolveQuotationsAsync(
                $"the tool page '{name}'", "tool page", toolLede with { Tag = "h2" }, written,
                new Guardrail.GccQuotations.Evidence(create is null ? null : quoteCandidates, QuotablePages(toolResearch), name),
                shortfalls);
            // The keyword's shortenings put back on the opening and the body as written, before anything
            // code builds joins them.
            var (toolOpening, toolBody) = await RemapKeywordAsync(
                $"the tool page '{name}'", toolHook, resolved, toolOutlineCtx.Context.TargetKeyword);
            List<Section> sections = toolBody;
            // A tool page links no other tool page (GuardInputsFor hands it none), so nothing is linked here.
            sections = await LinkToolsAsync($"the tool page '{name}'", sections, []);
            // Every figure in the opening and the body cited to the page it is on, before the closing
            // and the FAQ, which carry the operator's own words and no research.
            (toolOpening, sections) = await CiteFiguresAsync(
                $"the tool page '{name}'", "tool page", toolOpening, sections,
                SourcesFor(create, toolOutlineCtx.Context, toolPartnerUrls, toolResearch), shortfalls);
            sections = GccClosing.AppendTo(sections, ClosingFor(create));
            if (await ToolFaqAsync(shortfalls) is { } faq) sections.Add(faq);
            return new GccDraft(new ContentDocument(toolOpening, sections), shortfalls, callsUnderFloor);
        }

        var (document, toolWarnings) = await GuardedDraftAsync(
            $"the tool page '{name}'",
            WriteToolDraftAsync,
            doc => Guardrail.GccDraftGuard.Tool(
                doc, toolGuardInputs with { AppendedSections = toolFaqSection is null ? 0 : 1 }),
            toolOutlineCtx.Context.TargetKeyword,
            page: $"Tool page '{name}'",
            type: "tool page",
            numberEvidence: toolGuardInputs.NumberEvidence);

        // Per-H2 image prompts, when asked for. `section` is accepted but unused inside
        // GenerateSectionImagePromptsAsync, so null is correct here.
        document = await WithSectionImagePromptsAsync(
            imagePrompts, "tool", name, document, null, create, provider, toolWarnings, ct,
            page: $"Tool page '{name}'");

        var wordCount = ContentDocumentText.CountWords(document);

        var metaResult = await llm.CompleteAsync(
            _prompts.BuildToolMetadataPrompt(context, pillarMeta, app, document),
            ct);
        var metadata = await WithoutEmDashesAsync(
            RequireCompleteMetadata(
                LlmResponseJsonParser.Parse<ToolMetadataDraft>(metaResult.Content, "tool metadata"), "tool metadata"),
            $"the tool page '{name}' metadata");

        var metaDescription = metadata.MetaDescription.Length > 160
            ? metadata.MetaDescription[..160]
            : metadata.MetaDescription;
        metadata = metadata with { MetaDescription = metaDescription };
        // The title the page is saved under: the product and the keyword on a create, the product alone
        // on the orchestrator's create-less path.
        await AddKeywordPlacementAsync(
            $"the tool page '{name}'", "tool page", toolOutlineCtx.Context.TargetKeyword,
            create is null ? name : ToolPageTitle(name, create.Topic), metaDescription, toolWarnings,
            page: $"Tool page '{name}'");

        // {base}/{department}/{descriptor}/{slug} -- Jeff, 2026-10-02: /tools/accounting/accounts-payable.
        // The descriptor directory is what stops one partner's pages colliding: the slug is the product
        // name, so Dext for accounts payable and Dext for expense management were the same URL.
        var toolUrl = GccContentPath.For(_company.ToolBaseUrl, create, slug);
        // Our page about the product. Distinct from app.Url, which is the product's own home.
        app = app with { PageUrl = toolUrl };
        var now = DateTime.UtcNow;
        // AreaServed/PublisherType come through like everywhere else: they describe the publisher
        // node, and this page's publisher is the operator, same as the pillar's.
        // Faq is independent of site data: it reads the tool page's own generated document.
        var schemaMeta = ContentMetadataFactory.For(
            context, name, metaDescription, toolUrl, pillarMeta.Keywords, document, now);

        var pillarUrl = string.IsNullOrWhiteSpace(relatedArticleUrl)
            ? GccContentPath.DirectoryFor(_company.ArticleBaseUrl, create)
            : relatedArticleUrl;

        // Partner grounding: when extraction actually yielded data, emit the real partner-extraction
        // §9 JSON-LD (fail-closed on price/review assertions with no library evidence) instead of the
        // generic single-description builder, which has no concept of pricing, offers, or reviews at
        // all. Falls back to the generic builder when ungrounded, so non-partner tool pages are
        // unaffected.
        string jsonLd;
        if (groundedExtraction is not null)
        {
            var partnerNode = GeekAPI.Services.ContentCreator.Partner.GccPartnerSoftwareApplicationJsonLd
                .TryBuild(groundedExtraction, partnerPages);
            if (partnerNode is not null)
            {
                GeekAPI.Services.ContentCreator.Partner.GccPartnerSoftwareApplicationJsonLd
                    .EnsureShipReadyOrThrow(partnerNode, groundedExtraction);
                jsonLd = JsonSerializer.Serialize(partnerNode, PartnerExtractionJsonOpts);
            }
            else
            {
                jsonLd = _softwareApplicationSchemaBuilder.BuildToolPage(schemaMeta, pillarUrl, app);
            }
        }
        else
        {
            jsonLd = _softwareApplicationSchemaBuilder.BuildToolPage(schemaMeta, pillarUrl, app);
        }

        if (string.IsNullOrWhiteSpace(jsonLd))
            throw new InvalidOperationException($"CWV2 tool JSON-LD schema builder returned empty for '{name}'.");

        return new ToolPageResult(
            name, slug, document, metadata, jsonLd, pillarUrl, wordCount, toolWarnings);
    }

    private static readonly JsonSerializerOptions PartnerExtractionJsonOpts = new(JsonSerializerDefaults.Web);

    /// <summary>True when extraction actually found something -- an all-empty document (no
    /// indexed partner pages, or pages with nothing this schema covers) must not be treated as
    /// "grounded" just because the call succeeded.</summary>
    /// <summary>True when extraction found enough to substantively ground a Tool page across all
    /// six required sections -- not just "some single field has one item," which let a create with
    /// a lone ICP entry and nothing else pass, then write 3,500-5,000 words with zero code-level
    /// check on any of it. Tool is the revenue-critical content type and must meet at least the
    /// rigor Pillar/Blog get from GccHeadingProvenanceGuard, not less (Jeff, 2026-09-22).
    /// Requires a real signal of what the product actually does -- FeatureInventory ("the
    /// definitive list of what the product does" per the extraction system prompt) or at least one
    /// isolated factual claim via Citables -- AND breadth across at least 3 of the
    /// <see cref="PartnerDataCategoryCount"/> payload categories, so sections beyond Key Capabilities have something real to draw from too.</summary>
    private static bool HasSufficientPartnerData(GccPartnerExtractionDocument extraction) =>
        (extraction.FeatureInventory.Count > 0 || extraction.Citables.Count > 0)
        && CountPopulatedPartnerDataCategories(extraction) >= 3;

    /// <summary>How many categories <see cref="CountPopulatedPartnerDataCategories"/> counts across.
    /// Twenty since 2026-10-04, when freshness and disclosures left the schema; the refusal prints it
    /// rather than a literal, so the message cannot keep naming a count the document no longer has.</summary>
    internal const int PartnerDataCategoryCount = 20;

    private static int CountPopulatedPartnerDataCategories(GccPartnerExtractionDocument extraction) =>
        (extraction.Citables.Count > 0 ? 1 : 0)
        + (extraction.Advertisements.Count > 0 ? 1 : 0)
        + (extraction.Comparisons.Count > 0 ? 1 : 0)
        + (extraction.Alternatives.Count > 0 ? 1 : 0)
        + (extraction.PricingCatalog.Count > 0 ? 1 : 0)
        + (extraction.Icp.Count > 0 ? 1 : 0)
        + (extraction.Integrations.Count > 0 ? 1 : 0)
        + (extraction.FaqBank.Count > 0 ? 1 : 0)
        + (extraction.CaseStudies.Count > 0 ? 1 : 0)
        + (extraction.Testimonials.Count > 0 ? 1 : 0)
        + (extraction.Awards.Count > 0 ? 1 : 0)
        + (extraction.FeatureInventory.Count > 0 ? 1 : 0)
        + (extraction.TechnicalConstraints.Count > 0 ? 1 : 0)
        + (extraction.OfferCtas.Count > 0 ? 1 : 0)
        + (extraction.Disqualifiers.Count > 0 ? 1 : 0)
        + (extraction.UseCasePlaybooks.Count > 0 ? 1 : 0)
        + (extraction.Categories.Count > 0 ? 1 : 0)
        + (extraction.BattlecardSlices.Count > 0 ? 1 : 0)
        + (extraction.DemoBeats.Count > 0 ? 1 : 0)
        + (extraction.ComplianceSnippets.Count > 0 ? 1 : 0);

    /// <summary>Diagnostic for the refusal message -- names what was and wasn't found, so "reported
    /// failure" means an operator can see why, not just that grounding failed.</summary>
    private static string DescribePartnerDataCoverage(GccPartnerExtractionDocument? extraction)
    {
        if (extraction is null) return "no extractable partner pages";
        var populated = CountPopulatedPartnerDataCategories(extraction);
        var hasCapabilitySignal = extraction.FeatureInventory.Count > 0 || extraction.Citables.Count > 0;

        // An extraction outage and a genuine data shortage both leave every category empty, so the
        // message has to separate them or the operator cannot tell a broken pipeline from a partner
        // site that simply has no pricing/feature content on the retrieved pages.
        var attempt = extraction.PagesFailed > 0
            ? $"{extraction.PagesFailed} of {extraction.PagesAttempted} page(s) FAILED extraction "
              + "(provider call threw -- this is a fault, not a data shortage) "
              + $"[first error: {extraction.FirstFailure ?? "unreported"}]; "
            : $"{extraction.PagesAttempted} page(s) extracted cleanly; ";

        return attempt
            + $"{populated} of {PartnerDataCategoryCount} payload categories populated (need at least 3), "
            + $"core capability signal (features or citable claims) {(hasCapabilitySignal ? "present" : "missing")}";
    }

    /// <summary>
    /// Attaches an <c>imagePrompt</c> field to a flat, short-form body JSON object (email/social —
    /// no <see cref="Section"/> to merge into the way pillar/blog's per-H2 prompts do). Pure and
    /// separately testable on purpose: the controller-level caller wraps this in the try/catch
    /// that makes image-prompt failure non-fatal to the primary content, which needs a live
    /// HTTP/DI pipeline to exercise; the merge itself does not.
    /// </summary>
    public static string MergeImagePromptField(string contentJson, string imagePromptJson)
    {
        var contentNode = System.Text.Json.Nodes.JsonNode.Parse(contentJson)?.AsObject()
            ?? throw new InvalidOperationException("Content body was not a JSON object.");
        var imagePromptNode = System.Text.Json.Nodes.JsonNode.Parse(imagePromptJson)
            ?? throw new InvalidOperationException("Image prompt generation returned non-JSON content.");
        contentNode["imagePrompt"] = imagePromptNode;
        return contentNode.ToJsonString();
    }

    /// <summary>
    /// Adds one line to the <c>warnings</c> of a flat short-form body, creating the array when the body
    /// has none. What a short piece is saved with that the operator should see, as a long-form page's
    /// envelope carries (<see cref="GccGenerationCoordinator.WarningsOf"/> reads both the same way).
    /// </summary>
    public static string AppendWarning(string contentJson, string warning)
    {
        var contentNode = System.Text.Json.Nodes.JsonNode.Parse(contentJson)?.AsObject()
            ?? throw new InvalidOperationException("Content body was not a JSON object.");
        var warnings = contentNode["warnings"] as System.Text.Json.Nodes.JsonArray ?? new System.Text.Json.Nodes.JsonArray();
        warnings.Add(warning);
        contentNode["warnings"] = warnings;
        return contentNode.ToJsonString();
    }

    /// <summary>
    /// The prompt set for a content type. Absent means nothing implements it -- which is the same
    /// fact DisabledContentTypes asserts separately today, and the reason those two collapse once
    /// every type resolves through here.
    /// </summary>
    private ContentTypes.IContentTypePrompts RequireType(string contentType) =>
        _types.Find(contentType)
        ?? throw new InvalidOperationException($"No prompt set is registered for content type '{contentType}'.");

    /// <summary>
    /// The operator's provider -- recording every call into the run's log when a run is being logged
    /// (<see cref="GccRunLog"/>), so the prompt, the answer, the model and the tokens of every call are on
    /// record whether the piece is saved or refused.
    /// </summary>
    private IContentGenerationProvider GetLlm(ContentGeneratorProvider provider)
    {
        var real = _cwProviders.Get(ToLlm(provider));
        return GccRunLog.Current is null ? real : new GccRecordingProvider(real);
    }

    /// <summary>
    /// The refusal for a run whose provider would send to a model GeekAPI holds no limit for, naming
    /// the model, or null when every model the run would use is known.
    /// </summary>
    /// <remarks>
    /// Asked before a run deletes or writes anything (<c>GccGenerationCoordinator.RunGenerateAsync</c>),
    /// for each kind of work, since each may be given its own model. A request cannot be counted
    /// against a limit nobody wrote down (<see cref="OpenAiModelLimits"/>), and finding that out at the
    /// first request would be after the run's old pages had gone.
    /// </remarks>
    public string? ModelRefusal(ContentGeneratorProvider provider)
    {
        var llm = _cwProviders.Get(ToLlm(provider));
        foreach (var taskClass in Enum.GetValues<LlmTaskClass>())
        {
            var model = llm.ModelFor(new ChatCompletionRequest([], TaskClass: taskClass));
            if (OpenAiModelLimits.RequestTokensFor(model) is null) return OpenAiModelLimits.Refusal(model);
        }

        return null;
    }

    /// <summary>
    /// The workflow provider for the one the operator chose. Every value is named: this was
    /// <c>== Anthropic ? Anthropic : OpenAi</c>, so any value it did not know -- a provider added to the
    /// enum and not here -- was silently written by OpenAI and recorded as the provider asked for.
    /// </summary>
    internal static LlmProviderType ToLlm(ContentGeneratorProvider provider) => provider switch
    {
        ContentGeneratorProvider.Anthropic => LlmProviderType.Anthropic,
        ContentGeneratorProvider.OpenAi => LlmProviderType.OpenAi,
        _ => throw new InvalidOperationException(
            $"Refused: provider '{provider}' has no workflow provider mapped, so nothing was generated."),
    };

    private ProjectGenerationContext BuildMinimalContext(
        string topic,
        string notes,
        LlmProviderType llmType,
        string? department = null,
        string? audienceSegment = null,
        IReadOnlyList<string>? audienceDetails = null,
        string? audienceNotes = null,
        string? contentAngle = null,
        string? primaryIntent = null,
        string? secondaryIntent = null,
        string? buyingStage = null,
        string? toneOfVoice = null,
        IReadOnlyList<string>? eeatSignals = null,
        string? lengthBand = null,
        GccPublisherProfileResolver.PublisherProfile? publisherProfile = null,
        IReadOnlyList<KnownCrawlTool>? knownTools = null)
    {
        // The operator's own home page, when the project site has been crawled. CrawledHeadings was
        // [] and CrawledParagraphs held only the create's Notes, so the writer had never seen the
        // site it was writing for and invented a methodology, a set of buying criteria and a closing
        // suggestion in place of the ones already published.
        var profile = publisherProfile ?? GccPublisherProfileResolver.PublisherProfile.Empty;
        var paragraphs = string.IsNullOrWhiteSpace(notes)
            ? new List<string>()
            : new List<string> { notes };
        paragraphs.AddRange(profile.Paragraphs);
        var dept = string.IsNullOrWhiteSpace(department) ? "marketing" : department.Trim();
        return new ProjectGenerationContext(
            ProjectName: topic,
            ProjectUrl: _company.ArticleBaseUrl,
            // The keyword half, not the whole topic -- and this is the one that produced a 0.00%
            // density score. Every SEO instruction the writer gets interpolates TargetKeyword:
            // SeoLedeInstruction asks for it in the lede, SeoOutlineInstruction and
            // SeoBodyInstruction ask for it in exactly one H2. Handed the whole topic, the writer was
            // being told to put "Accounts Payable: Automated Data Entry & Processing" verbatim into a
            // heading and an opening sentence, which no readable prose does -- so it appeared nowhere
            // and all three keyword checks failed on a draft that discussed the keyword throughout.
            //
            // GcwSeoAnalyzer has been scored against GccTargetKeyword.FromTopic since 2026-09-28. The
            // prompt side was never moved with it, so the writer and the scorer disagreed about what
            // the keyword even was. ProjectName and DetectedFocus deliberately keep the whole topic:
            // the context half exists so the model knows the subject area, which is the entire reason
            // the topic is written that way.
            TargetKeyword: GccTargetKeyword.FromTopic(topic),
            Department: dept,
            SiteName: _company.PublisherName,
            DetectedTone: "Professional, consultative",
            DetectedFocus: topic,
            CrawledHeadings: [.. profile.Headings],
            CrawledParagraphs: paragraphs,
            JsonLdStructuredSummary: null,
            KeywordSources: [],
            PeopleAlsoAskQuestions: [],
            PublisherName: _company.PublisherName,
            PublisherLogoUrl: _company.PublisherLogoUrl,
            AuthorName: _company.AuthorName,
            ArticleBaseUrl: _company.ArticleBaseUrl,
            BlogBaseUrl: _company.BlogBaseUrl,
            ToolBaseUrl: _company.ToolBaseUrl,
            ImplementerPositioning: _company.ImplementerPositioning,
            ConsultationAnchorHref: _company.ConsultationAnchorHref,
            ConsultationCtaLabel: _company.ConsultationCtaLabel,
            Provider: llmType,
            UseExactKeywordAsTitle: false,
            DesiredHeadings: null,
            MatchedUseCase: null,
            AudienceSegment: audienceSegment,
            AudienceDetails: audienceDetails,
            AudienceNotes: audienceNotes,
            ContentAngle: contentAngle,
            PrimaryIntent: primaryIntent,
            SecondaryIntent: secondaryIntent,
            BuyingStage: buyingStage,
            ToneOfVoice: toneOfVoice,
            EeatSignals: eeatSignals,
            LengthBand: lengthBand,
            // Empty on every Create-path generate until 2026-09-27, which is why
            // AppendKnownToolsBrief never rendered and no draft ever linked a tool.
            KnownCrawlTools: knownTools,
            // Every Content Creator page ends on the line GccClosing builds, so the writer is not asked
            // for a closing and is not given the operator's questions.
            PageBuildsClosing: true);
    }

    /// <summary>
    /// A tool page's slug from its product name. The one definition: the page is generated with it,
    /// and <see cref="GccPartnerToolPages"/> builds the link to that page with it.
    /// </summary>
    internal static string ToolSlug(string productName) => Slugify(productName);

    private static string Slugify(string value)
    {
        var s = value.Trim().ToLowerInvariant();
        s = Regex.Replace(s, @"[^a-z0-9\s-]", "", RegexOptions.None, TimeSpan.FromSeconds(2));
        s = Regex.Replace(s, @"[\s-]+", "-", RegexOptions.None, TimeSpan.FromSeconds(2)).Trim('-');
        return string.IsNullOrEmpty(s) ? "tool" : s;
    }

    private static string Truncate(string value, int max)
        => value.Length <= max ? value : value[..max];

    private static readonly IReadOnlyDictionary<string, string> LegacyAudienceSegmentMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["affinity"] = "affinity",
            ["interest_affinity"] = "affinity",
            ["cold_prospect"] = "affinity",
            ["in_market"] = "in_market",
            ["life_events"] = "life_events",
            ["detailed_demographics"] = "detailed_demographics",
            ["your_data"] = "your_data",
            ["engaged_visitor"] = "your_data",
            ["lead"] = "your_data",
            ["customer"] = "your_data",
            ["lapsed"] = "your_data",
            ["lookalike"] = "your_data",
            ["custom"] = "custom",
            ["account_based"] = "custom",
            ["local_geo"] = "custom",
        };

    private static readonly IReadOnlyDictionary<string, string> LegacyAngleMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["comparative"] = "comparative",
            ["comparison"] = "comparative",
            ["problem_solution"] = "problem_solution",
            ["case_study_data"] = "case_study_data",
            ["case_study"] = "case_study_data",
            ["ultimate_guide"] = "ultimate_guide",
            ["howto_workflow"] = "ultimate_guide",
            ["explainer"] = "ultimate_guide",
            ["listicle"] = "ultimate_guide",
            ["objection_faq"] = "ultimate_guide",
        };

    private static readonly HashSet<string> ValidAudienceDetails = new(StringComparer.OrdinalIgnoreCase)
        { "demographic_attributes", "behavioral_triggers", "boolean_combination" };

    private static readonly IReadOnlyDictionary<string, string> LegacyAudienceDetailMap =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["demographic_attributes"] = "demographic_attributes",
            ["demographic"] = "demographic_attributes",
            ["firmographic"] = "demographic_attributes",
            ["behavioral_triggers"] = "behavioral_triggers",
            ["list_match"] = "behavioral_triggers",
            ["boolean_combination"] = "boolean_combination",
            ["life_event"] = "boolean_combination",
            ["buying_committee"] = "boolean_combination",
        };

    /// <summary>Single Brief incorporate — mirrors <c>GeekContentCreator/src/lib/content-creator/brief-catalog.ts:migrateBrief</c> as the one source of truth. Keep LEGACY_* maps in sync with that file.</summary>
    internal static (string? Segment, IReadOnlyList<string>? Details, string? Notes, string? Angle) ExtractBriefAudienceAngle(string? briefJson)
    {
        var fields = ExtractBriefFields(briefJson);
        return (fields.Segment, fields.Details, fields.Notes, fields.Angle);
    }

    /// <summary>The operator's FAQ under <paramref name="name"/> on the brief -- <c>paaQuestions</c>
    /// (the pillar's People Also Ask) or <c>blogFaqQuestions</c> (the blog's FAQ) -- each question
    /// with the answer entered for it. Null when the brief holds none.</summary>
    private static IReadOnlyList<GccFaqEntry>? ParseFaq(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop)) return null;
        var entries = GccFaqAnswers.Read(prop);
        return entries.Count == 0 ? null : entries;
    }

    internal static BriefFields ExtractBriefFields(string? briefJson)
    {
        if (string.IsNullOrWhiteSpace(briefJson)) return new BriefFields();
        try
        {
            using var doc = JsonDocument.Parse(briefJson);
            var root = doc.RootElement;
            string? S(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            string? Any(params string[] names)
            {
                foreach (var n in names)
                {
                    var v = S(n);
                    if (!string.IsNullOrWhiteSpace(v)) return v;
                }
                return null;
            }

            var rawSegment = Any("audienceSegment", "audiencePrimary");
            string? segment = null;
            if (!string.IsNullOrWhiteSpace(rawSegment) && LegacyAudienceSegmentMap.TryGetValue(rawSegment.Trim(), out var mappedSeg))
                segment = mappedSeg;

            IReadOnlyList<string>? details = null;
            List<string>? detailList = null;
            if (root.TryGetProperty("audienceDetails", out var detProp) && detProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in detProp.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String && el.GetString() is string s && !string.IsNullOrWhiteSpace(s))
                    {
                        if (LegacyAudienceDetailMap.TryGetValue(s.Trim(), out var mappedDet))
                        {
                            detailList ??= new List<string>();
                            if (!detailList.Contains(mappedDet, StringComparer.OrdinalIgnoreCase))
                                detailList.Add(mappedDet);
                        }
                    }
            }
            else if (root.TryGetProperty("audienceModifiers", out var modProp) && modProp.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in modProp.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String && el.GetString() is string s && !string.IsNullOrWhiteSpace(s))
                    {
                        if (LegacyAudienceDetailMap.TryGetValue(s.Trim(), out var mappedDet))
                        {
                            detailList ??= new List<string>();
                            if (!detailList.Contains(mappedDet, StringComparer.OrdinalIgnoreCase))
                                detailList.Add(mappedDet);
                        }
                    }
            }
            if (detailList is not null) details = detailList;

            var notes = Any("audienceNotes", "audienceDetail");
            var exclude = S("audienceExclude");
            if (!string.IsNullOrWhiteSpace(exclude))
                notes = string.IsNullOrWhiteSpace(notes) ? $"Exclude: {exclude.Trim()}" : $"{notes.Trim()}\nExclude: {exclude.Trim()}";

            var rawAngle = S("angle");
            string? angle = null;
            if (!string.IsNullOrWhiteSpace(rawAngle) && LegacyAngleMap.TryGetValue(rawAngle.Trim(), out var mappedAngle))
                angle = mappedAngle;

            var primaryIntent = Any("primaryIntent", "intent");
            if (primaryIntent is not null && !new[] { "informational", "navigational", "commercial_investigation", "transactional" }.Contains(primaryIntent))
                primaryIntent = null;
            var secondaryIntent = S("secondaryIntent");
            if (secondaryIntent is not null && !new[] { "local", "freebies", "comparison" }.Contains(secondaryIntent))
                secondaryIntent = null;
            var buyingStage = S("buyingStage");
            if (buyingStage is not null && !new[] { "awareness", "consideration", "action" }.Contains(buyingStage))
            {
                // legacy map
                var legacyBuying = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                { ["tof_interest"] = "awareness", ["mof_consideration"] = "consideration", ["decision"] = "action", ["bof_actions"] = "action" };
                if (!legacyBuying.TryGetValue(buyingStage, out var mapped)) buyingStage = null;
                else buyingStage = mapped;
            }
            var toneOfVoice = S("toneOfVoice");
            if (toneOfVoice is not null && toneOfVoice is not "consultant_professional" and not "informational_instructional" and not "commercial_balanced")
            {
                // legacy was numeric Record
                if (toneOfVoice is not null && toneOfVoice.StartsWith("{")) toneOfVoice = "commercial_balanced";
                else toneOfVoice = null;
            }
            IReadOnlyList<string>? eeatSignals = null;
            if (root.TryGetProperty("eeatSignals", out var eeatProp) && eeatProp.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>();
                foreach (var el in eeatProp.EnumerateArray())
                    if (el.ValueKind == JsonValueKind.String && el.GetString() is string s && new[] { "first_hand_experience", "expertise", "authoritativeness", "trustworthiness" }.Contains(s))
                        if (!list.Contains(s)) list.Add(s);
                if (list.Count > 0) eeatSignals = list;
            }
            var lengthBand = S("lengthBand");
            var peopleAlsoAsk = ParseFaq(root, "paaQuestions");
            var blogFaq = ParseFaq(root, "blogFaqQuestions");
            var segNotes = notes;
            return new BriefFields
            {
                Segment = segment,
                Details = details,
                Notes = string.IsNullOrWhiteSpace(segNotes) ? null : segNotes.Trim(),
                Angle = angle,
                PrimaryIntent = string.IsNullOrWhiteSpace(primaryIntent) ? null : primaryIntent,
                SecondaryIntent = string.IsNullOrWhiteSpace(secondaryIntent) ? null : secondaryIntent,
                BuyingStage = string.IsNullOrWhiteSpace(buyingStage) ? null : buyingStage,
                ToneOfVoice = string.IsNullOrWhiteSpace(toneOfVoice) ? null : toneOfVoice,
                EeatSignals = eeatSignals,
                LengthBand = string.IsNullOrWhiteSpace(lengthBand) ? null : lengthBand.Trim(),
                PeopleAlsoAsk = peopleAlsoAsk,
                BlogFaq = blogFaq,
            };
        }
        catch (JsonException)
        {
            return new BriefFields();
        }
    }

    internal sealed record BriefFields
    {
        public string? Segment { get; init; }
        public IReadOnlyList<string>? Details { get; init; }
        public string? Notes { get; init; }
        public string? Angle { get; init; }
        public string? PrimaryIntent { get; init; }
        public string? SecondaryIntent { get; init; }
        public string? BuyingStage { get; init; }
        public string? ToneOfVoice { get; init; }
        public IReadOnlyList<string>? EeatSignals { get; init; }
        public string? LengthBand { get; init; }
        /// <summary>The pillar's People Also Ask: each question with the answer the operator entered
        /// for it, written at the end of the pillar in the brief's voice. Null when none is entered.</summary>
        public IReadOnlyList<GccFaqEntry>? PeopleAlsoAsk { get; init; }
        /// <summary>The blog's FAQ, the same way (2026-10-08: the pillar had its People Also Ask and the
        /// blog had nothing).</summary>
        public IReadOnlyList<GccFaqEntry>? BlogFaq { get; init; }
        /// <summary>The People Also Ask questions alone, with or without an answer: what a heading may
        /// be tagged as taken from, and what the Workflow product's writer reads.</summary>
        public IReadOnlyList<string>? PaaQuestions =>
            PeopleAlsoAsk is null ? null : GccFaqAnswers.QuestionsOf(PeopleAlsoAsk);
    }

    public static string SerializeAnalysisPayload(SiteAnalysisStoredPayload payload) =>
        JsonSerializer.Serialize(payload, JsonOpts);

    public static SiteAnalysisStoredPayload ParseAnalysisPayload(string? gapsJson)
    {
        if (string.IsNullOrWhiteSpace(gapsJson))
            throw new InvalidOperationException("Site analysis payload is missing.");

        try
        {
            using var doc = JsonDocument.Parse(gapsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var legacyGaps = JsonSerializer.Deserialize<List<ContentGapDto>>(gapsJson, JsonOpts)
                    ?? throw new InvalidOperationException("Site analysis gaps JSON is invalid.");
                // Legacy analyses stored gaps only — no site pages. Callers must fail closed for section context.
                return new SiteAnalysisStoredPayload(legacyGaps, [], []);
            }

            return JsonSerializer.Deserialize<SiteAnalysisStoredPayload>(gapsJson, JsonOpts)
                ?? throw new InvalidOperationException("Site analysis payload JSON is invalid.");
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Site analysis payload JSON could not be parsed.", ex);
        }
    }

    public static IReadOnlyList<ContentGapDto> DeserializeGaps(string? gapsJson) =>
        ParseAnalysisPayload(gapsJson).Gaps;

    public static IReadOnlyList<RelatedPageDto> DeserializeSitePages(string? gapsJson) =>
        ParseAnalysisPayload(gapsJson).SitePages;

    /// <summary>
    /// Builds section context from stored Geek-SEO site pages for the chosen gap.
    /// Returns null when related pages cannot be resolved (caller must fail closed).
    /// </summary>
    public static SiteSectionContextDto? TryBuildSectionContext(
        Guid analysisId,
        SiteAnalysisStoredPayload payload,
        string gapTopic) =>
        GccSiteSection.TryBuildSectionContext(analysisId, payload, gapTopic);

    public static GcwSeoAnalyzer.SeoReport AnalyzeSeo(string bodyJson, string keyword, string? contentType) =>
        GcwSeoAnalyzer.Analyze(bodyJson, keyword, contentType);

    public static GcwPolishAnalyzer.PolishReport AnalyzePolish(string bodyJson) =>
        GcwPolishAnalyzer.Analyze(bodyJson, Array.Empty<string>());

    /// <param name="withBrief">
    /// False for a pillar, a blog and a tool page. Their prompt builders print the brief themselves,
    /// once (<c>BuildOpeningGuidance</c> on an opening, <c>BuildBriefBodyGuidance</c> everywhere
    /// else), and until 2026-10-10 this printed it again beside them in other words: twice in a pillar
    /// prompt, three times in a blog's and a tool page's. True for an email and a social post, which
    /// have no other channel to it.
    /// </param>
    private static string BuildAudience(GccCreateDto create, SiteSectionContextDto? section, bool withBrief = true)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Starting content type: {create.StartingContentType}");
        sb.AppendLine($"Topic / keyword: {create.Topic}");
        if (withBrief) AppendBriefChoices(sb, create);
        if (!string.IsNullOrWhiteSpace(create.Notes))
            sb.AppendLine($"Operator notes: {create.Notes}");
        AppendSiteSection(sb, section);
        return sb.ToString();
    }

    /// <summary>
    /// The brief's choices, for a piece no prompt builder prints them for. This is the only channel an
    /// email and a social post have to the brief (Jeff, 2026-09-23, on the angle governing structure:
    /// "But this pertains to all Content types, including short form").
    /// </summary>
    private static void AppendBriefChoices(StringBuilder sb, GccCreateDto create) => sb.Append(BriefChoicesText(create.BriefJson));

    /// <summary>
    /// The brief's choices in words, one line each, exactly as an email and a social post are shown them. The multi-agent run's brief
    /// agent and writers are shown a project's brief through this too, so a short piece reads the brief the same way from either.
    /// </summary>
    internal static string BriefChoicesText(string? briefJson)
    {
        var sb = new StringBuilder();
        var brief = ExtractBriefFields(briefJson);
        if (!string.IsNullOrWhiteSpace(brief.Angle))
            sb.AppendLine($"{BriefChoiceWords.Angle(brief.Angle)} This frames the piece; open and structure it accordingly.");
        if (!string.IsNullOrWhiteSpace(brief.PrimaryIntent))
            sb.AppendLine($"Primary intent: {BriefChoiceWords.Intent(brief.PrimaryIntent)}"
                + (string.IsNullOrWhiteSpace(brief.SecondaryIntent) ? "" : $"; secondary: {BriefChoiceWords.SecondaryIntent(brief.SecondaryIntent)}"));
        if (!string.IsNullOrWhiteSpace(brief.BuyingStage))
            sb.AppendLine($"Buying stage: {BriefChoiceWords.Stage(brief.BuyingStage)}");
        if (!string.IsNullOrWhiteSpace(brief.Segment))
            sb.AppendLine($"Audience: {BriefChoiceWords.Audience(brief.Segment)}"
                + (brief.Details is { Count: > 0 } d ? $" — {string.Join(", ", d)}" : "")
                + (string.IsNullOrWhiteSpace(brief.Notes) ? "" : $" — {brief.Notes}"));
        else if (!string.IsNullOrWhiteSpace(brief.Notes))
            sb.AppendLine($"Audience notes: {brief.Notes}");
        if (!string.IsNullOrWhiteSpace(brief.ToneOfVoice))
            sb.AppendLine($"Tone of voice: {BriefChoiceWords.Tone(brief.ToneOfVoice)} — hold this voice throughout.");
        return sb.ToString();
    }

    private static void AppendSiteSection(StringBuilder sb, SiteSectionContextDto? section)
    {
        if (section is not null)
        {
            sb.AppendLine("SITE SECTION CONTEXT (required — do not generate keyword-only):");
            if (!string.IsNullOrWhiteSpace(section.GapSectionPath))
                sb.AppendLine($"Section path: {section.GapSectionPath}");
            sb.AppendLine($"Gap topic: {section.GapTopic}");
            if (section.TopicalNeighbors.Count > 0)
                sb.AppendLine($"Topical neighbors: {string.Join(", ", section.TopicalNeighbors)}");
            sb.AppendLine("Related existing pages (align voice, avoid duplication, cross-link sensibly):");
            foreach (var p in section.RelatedPages)
            {
                sb.AppendLine($"- {p.Title} ({p.Url})");
                if (p.Headings.Length > 0)
                    sb.AppendLine($"  Headings: {string.Join(" | ", p.Headings.Select(h => $"H{h.Level}: {h.Text}"))}");
                if (!string.IsNullOrWhiteSpace(p.Excerpt))
                    sb.AppendLine($"  Excerpt: {p.Excerpt}");
            }
        }
    }

    private static List<string> BuildEvidence(SiteSectionContextDto? section)
    {
        var list = new List<string>();
        if (section is null) return list;
        foreach (var p in section.RelatedPages)
        {
            list.Add($"{p.Title}: {p.Excerpt}");
        }
        return list;
    }

    /// <summary>
    /// The operator's framing of the problem for the email and the social post, or null when the brief
    /// carries none. The pillar, the blog and the tool page argue it; these two were given none of it
    /// until 2026-10-10.
    /// </summary>
    private static string? ShortFormFraming(GccCreateDto create) =>
        GccNicheFramingReader.ForCategory(create.BriefJson)?.ShortFormGuidance();

    /// <summary>
    /// A cold-outreach email written from one page of the project (<see cref="GccRepurpose"/>).
    /// </summary>
    /// <remarks>
    /// Until 2026-10-12 this was a Generate type, written from the Brief with no page in front of the
    /// writer. It is handed the page whole, and from the Brief what it was handed before: the reader,
    /// the voice and the operator's statement of the problem. No research and no site outline: the page
    /// already used them. A figure neither the page nor the Brief states refuses the email; nothing is written again.
    /// </remarks>
    public async Task<string> RepurposeEmailAsync(
        GccCreateDto create,
        GccRepurposeSource source,
        SiteSectionContextDto? section,
        ContentGeneratorProvider provider,
        CancellationToken ct)
    {
        var llm = GetLlm(provider);
        var briefBlock = $"Topic: {create.Topic}\nNotes: {create.Notes}";
        var groundingBlock = BuildAudience(create, section);

        var system = new StringBuilder()
            .AppendLine("You write cold outreach / sales emails for an IT consulting firm that specializes in AI implementation.")
            .AppendLine("Body must be 150-200 words.")
            .AppendLine("Pitch ONE clear idea. No HTML. No inline link syntax. Do not invent URLs.")
            .AppendLine(Guardrail.GccEmDash.Instruction)
            .AppendLine("ctaLabel is short button/link text (e.g. \"Read the full guide\"). The destination URL is injected by the app.")
            .AppendLine("Respond with ONLY a single valid JSON object — no code fences:")
            .AppendLine("{\"subject\": string, \"body\": string, \"ctaLabel\": string}")
            .ToString();

        var user = new StringBuilder()
            .AppendLine(briefBlock)
            .AppendLine()
            .AppendLine(groundingBlock);
        if (ShortFormFraming(create) is { } framing)
            user.AppendLine().AppendLine(framing);
        user.AppendLine().AppendLine(GccRepurpose.SourceBlock(source, "email"));

        var request = new ChatCompletionRequest(
            Messages: [new ChatMessage(ChatRole.System, system), new ChatMessage(ChatRole.User, user.ToString())],
            Temperature: 0.65,
            MaxOutputTokens: 1024);

        var result = await llm.CompleteAsync(request, ct);

        // The page stores what this code wrote from the model's fields, not the model's text: a reply that
        // cannot be read is refused here instead of being saved as the page's body. It used to be returned
        // trimmed and unparsed, so a malformed reply became a stored email.
        var email = LlmResponseJsonParser.Parse<ColdEmailReply>(
            result.Content ?? string.Empty,
            "the email page",
            "cold-outreach email",
            static r =>
                string.IsNullOrWhiteSpace(r.Subject) ? "the reply carried no subject"
                : string.IsNullOrWhiteSpace(r.Body) ? "the reply carried no body"
                : string.IsNullOrWhiteSpace(r.CtaLabel) ? "the reply carried no ctaLabel"
                : null);

        email = await WithoutEmDashesAsync(email, "the email");
        if (GccRepurpose.FigureRefusal("email", [email.Subject, email.Body, email.CtaLabel], source, OperatorsOwnWords(create)) is { } figures)
            throw new InvalidOperationException(figures);

        return JsonSerializer.Serialize(email, JsonOpts);
    }

    private sealed record ColdEmailReply(string? Subject, string? Body, string? CtaLabel);

    /// <summary>
    /// A social post or an ad for one platform, written from one page of the project
    /// (<see cref="GccRepurpose"/>). See <see cref="RepurposeEmailAsync"/> for what it is handed.
    /// </summary>
    public async Task<string> RepurposeSocialPostAsync(
        GccCreateDto create,
        string platform,
        GccRepurposeSource source,
        SiteSectionContextDto? section,
        ContentGeneratorProvider provider,
        CancellationToken ct)
    {
        var llm = GetLlm(provider);
        var briefBlock = $"Topic: {create.Topic}\nNotes: {create.Notes}";
        var groundingBlock = BuildAudience(create, section);

        var (styleGuidance, lengthGuidance, maxTokens) = platform switch
        {
            "facebook" => (
                "Casual B2B link-share post: 30-50 words (~40-250 characters). Put the hook in the first line before \"See more\" truncates (~200 chars). 1 emoji max. End with a light CTA.",
                "Keep under 250 characters total when possible.",
                512),
            "linkedin" => (
                "Professional thought-leadership post: 200-300 words. Structure: (1) hook in first 30 words — mobile \"see more\" folds at ~210 chars, (2) context/problem, (3) 1-2 insights, (4) CTA. No emojis or at most one.",
                "Aim for 1,300-1,900 characters. Maximum 3,000 characters.",
                2048),
            _ => ("Professional tone, concise.", "Keep concise.", 1024)
        };

        var system = new StringBuilder()
            .AppendLine($"You write {platform} posts for an IT consulting firm that specializes in AI implementation.")
            .AppendLine(styleGuidance)
            .AppendLine(lengthGuidance)
            .AppendLine(Guardrail.GccEmDash.Instruction)
            .AppendLine("Respond with ONLY a single valid JSON object — no code fences:")
            .AppendLine("{\"text\": string}")
            .AppendLine("JSON rules: one string value for text. Use \\n for line breaks.")
            .ToString();

        var piece = GccRepurpose.PieceName(platform);
        var user = new StringBuilder()
            .AppendLine(briefBlock)
            .AppendLine()
            .AppendLine(groundingBlock);
        if (ShortFormFraming(create) is { } framing)
            user.AppendLine().AppendLine(framing);
        user.AppendLine().AppendLine(GccRepurpose.SourceBlock(source, piece));

        var request = new ChatCompletionRequest(
            Messages: [new ChatMessage(ChatRole.System, system), new ChatMessage(ChatRole.User, user.ToString())],
            Temperature: 0.65,
            MaxOutputTokens: maxTokens);

        var result = await llm.CompleteAsync(request, ct);

        // Stored as this code wrote it from the model's text field; see RepurposeEmailAsync.
        var post = LlmResponseJsonParser.Parse<SocialPostReply>(
            result.Content ?? string.Empty,
            $"the {platform} page",
            "social post",
            static r => string.IsNullOrWhiteSpace(r.Text) ? "the reply carried no text" : null);

        post = await WithoutEmDashesAsync(post, $"the {platform} post");
        if (GccRepurpose.FigureRefusal(piece, [post.Text], source, OperatorsOwnWords(create)) is { } figures)
            throw new InvalidOperationException(figures);

        return JsonSerializer.Serialize(post, JsonOpts);
    }

    private sealed record SocialPostReply(string? Text);

    /// <summary>The pillar's standing section plan. Headings the writer must fill, not invent.</summary>

    private ProjectGenerationContext BuildPillarContext(
        GccPublisherProfileResolver.PublisherProfile publisherProfile,
        IReadOnlyList<KnownCrawlTool> knownTools,
        GccCreateDto create,
        SiteSectionContextDto? section,
        string? mustMentionBlock,
        ContentGeneratorProvider provider,
        // False for a deck. The appendix tells a writer to weave four phases of a method through a
        // narrative, and a deck has no narrative to weave them through: its slides are fixed, and the
        // slide on how the work is done is told whose method it describes.
        bool withConsultantAppendix = true)
    {
        var briefBlock = $"Topic: {create.Topic}\nNotes: {create.Notes}";
        // Without the brief: the pillar's prompt builders print it once themselves.
        var sourceContext = $"{briefBlock}\n\n{BuildAudience(create, section, withBrief: false)}";
        var consultantAppendix = withConsultantAppendix ? BuildConsultantAppendix(create) : string.Empty;
        if (consultantAppendix.Length > 0)
            sourceContext = $"{sourceContext}\n\n{consultantAppendix}";
        if (!string.IsNullOrWhiteSpace(mustMentionBlock))
            sourceContext = $"{sourceContext}\n\nMust mention:\n{mustMentionBlock}";

        var brief = ExtractBriefFields(create.BriefJson);
        return BuildMinimalContext(
            create.Topic,
            sourceContext,
            ToLlm(provider),
            create.Department,
            brief.Segment,
            brief.Details,
            brief.Notes,
            brief.Angle,
            brief.PrimaryIntent,
            brief.SecondaryIntent,
            brief.BuyingStage,
            brief.ToneOfVoice,
            brief.EeatSignals,
            brief.LengthBand,
            publisherProfile,
            knownTools);
    }

    /// <summary>
    /// A blog body as a <see cref="ContentDocument"/>, serialized — the same contract as the pillar
    /// and as the standalone blog path this service already used.
    /// </summary>
    public async Task<string> GenerateBlogBodyAsync(
        GccCreateDto create,
        SiteSectionContextDto? section,
        ContentGeneratorProvider provider,
        string? mustMentionBlock,
        CancellationToken ct,
        // The operator ticked "Also write image prompts". Off, no image-prompt call is made.
        bool imagePrompts = false)
    {
        var llm = GetLlm(provider);
        var competitorAnalyses = await ResolveCompetitorAnalysesAsync(create, ct);
        var partnerTools = await PartnerToolsAsync(create, ct);
        var context = BuildPillarContext(
            await _publisherProfile.ResolveAsync(create.ProjectId, ct),
            partnerTools.Linked,
            create, section, mustMentionBlock, provider);
        var partnerUrls = await PartnerUrlsForAsync(create, ct);
        var evidence = BuildProvenanceEvidence(create, competitorAnalyses, mustMentionBlock, partnerUrls);
        var evidenceBlock = BuildEvidenceBlock(create, competitorAnalyses, partnerTools.Unlisted);
        await RecordCompetitorPagesWithoutOutlineAsync("the blog", create, competitorAnalyses);
        // Whether a request of this page shows any competitor outline: the list of what licenses a
        // heading sends the writer to them, and says there is none when there is none to be sent to.
        var competitorHeadingsShown = GccCompetitorOutlines
            .For(GccResearchFetchService.Deserialize(create.ResearchJson)?.CompetitorQuoteables, competitorAnalyses)
            .Any(outline => outline is not null);
        // Metadata first, because everything downstream needs what it produces. The title has to
        // exist before the lede is written or the hook just restates it, and the section outline is
        // what the body is actually written against.
        //
        // This used to run last, and the body was handed a hardcoded ["Overview", "Key
        // considerations", "Next steps"] instead -- three generic sections where the metadata
        // prompt itself asks for "5-6 conversational H2 headings -- hooks, numbered angles, or
        // how-to framing" and BlogSectionCountMin is 5. The model generated a real outline and it
        // was thrown away, which is why a blog came back at 791 words opening with "Overview"
        // (Jeff, 2026-09-23).
        var blogMetaResult = await llm.CompleteAsync(_prompts.BuildStandaloneBlogMetadataPrompt(context), ct);
        var blogMeta = await WithoutEmDashesAsync(
            RequireCompleteMetadata(
                LlmResponseJsonParser.Parse<BlogMetadataDraft>(blogMetaResult.Content, "blog metadata"), "blog metadata"),
            "blog metadata");
        var blogMetaDescription = blogMeta.MetaDescription.Length > 160
            ? blogMeta.MetaDescription[..160]
            : blogMeta.MetaDescription;
        var metadata = blogMeta with { MetaDescription = blogMetaDescription };

        var blogType = RequireType("blog");
        // The opening gets the retrieved evidence too. It did not until 2026-09-29: evidenceBlock
        // was built here and handed only to the body, so the lede and introduction -- the most-read
        // paragraphs on the page, and the ones that set every factual claim after them -- were
        // written from brief text alone while the evidence sat in a local three lines above. The
        // pillar lede prompt has always told the model "a number may appear only if it is in the
        // supplied evidence or published by this publisher"; no evidence was supplied, so that rule
        // could not be met or broken.
        //
        // The research half, not the whole block: see BuildPillarLedePrompt for why the competitor
        // headings stay out of a prompt that states no provenance rules.
        var ledeEvidence = WithPublisherPositions(BuildResearchBlock(create), create, partnerTools.Unlisted);
        // The amounts in this page's evidence that are not in US dollars, named for the opening and
        // for each part of the body.
        var blogForeignAmounts = Guardrail.GccCurrencyGrammar.ForeignAmountsInstruction(
            $"{evidenceBlock}{Environment.NewLine}{ledeEvidence}");
        // The operator's framing of the category, as the pillar gets it: what the post argues from.
        var blogPromptCtx = new ContentTypes.ContentTypePromptContext(
            context,
            BlogMetadata: metadata,
            EvidenceBlock: WithForeignAmountsNamed(ledeEvidence, blogForeignAmounts),
            NicheFraming: GccNicheFramingReader.ForEveryPartner(create.BriefJson, partnerTools.FailuresAreUnderThePartners));

        // In batches, same reason as pillar and tool: one response cannot hold the 1,800-word floor
        // in this JSON, so asking for the whole post in one call capped it by arithmetic -- 1,199
        // words and a 0.2% keyword density were the symptom (Jeff, 2026-09-28).
        var blogOutline = blogType.OutlineFor(blogPromptCtx);

        // What each request of this page carries of the partner research: all of it while the request
        // is within what its model accepts, and otherwise what is chosen for the room it has, the
        // opening first (RequestThatFitsAsync). How the research divides by label goes on the run's
        // record once, before any request's count.
        var blogResearch = new GccResearchPerRequest(
            GccPageResearch.PagesOf(GccResearchFetchService.Deserialize(create.ResearchJson)), partnerUrls);
        await GccRunLog.RecordIfAnyAsync("evidence-labels", blogResearch.LabelsRecord());
        var ledeResult = await llm.CompleteAsync(
            await RequestThatFitsAsync(
                llm,
                blogResearch,
                // The opening states the problem, as the body's first section does.
                [GccResearchLabel.Problem],
                "Blog opening",
                call: 0,
                of: (blogOutline.Count + SectionsPerBatch - 1) / SectionsPerBatch,
                // The opening shows no competitor page, so only its partner research can give way.
                carries => blogType.Lede(carries.Passages is null
                    ? blogPromptCtx
                    : blogPromptCtx with
                    {
                        EvidenceBlock = WithForeignAmountsNamed(
                            WithPublisherPositions(BuildResearchBlock(create, carries.Passages), create, partnerTools.Unlisted),
                            blogForeignAmounts),
                    })),
            ct);
        // Same mismatch as pillar above: this prompt asks for LedeJsonContract, so it is read with
        // ParseLede. Reading it as a sections array failed every blog generation.
        var (blogLede, _) = LlmResponseJsonParser.ParseLede(ledeResult.Content, "blog lede");

        var blogRequiredTools = partnerTools.Required;
        var blogToolInstruction = partnerTools.Instruction;
        // The valid tags are stated up front: with no retry to name them after a refusal, the first
        // attempt has to be told what resolves.
        //
        // A body request's evidence, with all of the research or with what gave way left out of it: the
        // competitor pages beyond the first few, then the partner passages not chosen for it. The
        // publisher's positions, the site's own coverage, the partners to name and the heading sources
        // are whole in every request.
        string BlogEvidenceWith(GccRequestCarries carries) => string.Join(
            Environment.NewLine,
            new[]
                {
                    carries.IsEverything
                        ? evidenceBlock
                        : BuildEvidenceBlock(create, competitorAnalyses, partnerTools.Unlisted, carries),
                    blogToolInstruction,
                    GccHeadingProvenanceGuard.LicensedValues(evidence, competitorHeadingsShown),
                }
                .Where(b => !string.IsNullOrWhiteSpace(b)));
        // All of the research: what a request carries when nothing gives way, and what the page's
        // checks read whatever a request carried.
        var blogEvidence = BlogEvidenceWith(GccRequestCarries.Everything);

        // The blog's FAQ, from the brief's own questions and the answers entered for them (2026-10-08:
        // the pillar had its People Also Ask and the blog had nothing). Written before the body like
        // the pillar's, and carried onto the draft after the closing, where the guards check it like
        // the body.
        Section? blogFaq = null;
        // The questions left out, each with why: reported with the draft, never a refusal.
        var blogFaqGaps = new List<string>();
        var blogFaqEntries = ExtractBriefFields(create.BriefJson).BlogFaq ?? [];
        if (blogFaqEntries.Count > 0)
        {
            blogFaq = await WriteFaqInBatchesAsync(
                llm,
                answers => _prompts.BuildBlogFaqFromAnswersPrompt(context, metadata, answers),
                blogFaqEntries,
                "the blog's FAQ",
                GccFaqAnswers.BlogBox,
                blogFaqGaps,
                ct);
        }

        var blogGuardInputs = GuardInputsFor(
            create,
            context,
            ContentTypes.GccLongFormTypes.Blog,
            evidence,
            blogRequiredTools,
            // The answers entered for the FAQ are in the brief, which the figure and currency checks
            // read whole as the operator's own statements.
            blogEvidence,
            appendedSections: blogFaq is null ? 0 : 1,
            partnerTools: partnerTools);

        // Every check, once -- see GccDraftGuard.
        async Task<GccDraft> WriteBlogDraftAsync()
        {
            var shortfalls = new List<string>();
            var callsUnderFloor = new List<string>();
            var sections = await GenerateSectionsInBatchesAsync(
                llm,
                blogType,
                blogPromptCtx with
                {
                    EvidenceBlock = WithForeignAmountsNamed(blogEvidence, blogForeignAmounts),
                    Lede = blogLede,
                },
                blogOutline,
                "Blog body",
                ct,
                callsUnderFloor,
                // Each request is counted before it is sent, and carries what is chosen for it only
                // when all of the research is more than its model accepts.
                blogResearch,
                carries => WithForeignAmountsNamed(BlogEvidenceWith(carries), blogForeignAmounts),
                CompetitorPagesThatGiveWay(create));
            // Every block quotation resolved first: a point of law's, by its words on a page the writer
            // was shown, cited by code; what matches nothing is deleted and named, and the page is kept
            // (GccQuotations; Jeff, 2026-10-22: "and blog posts").
            var blogResearchDocument = GccResearchFetchService.Deserialize(create.ResearchJson);
            var (blogHook, blogResolved) = await ResolveQuotationsAsync(
                "the blog", "blog", blogLede with { Tag = "h2" }, sections,
                new Guardrail.GccQuotations.Evidence(null, QuotablePages(blogResearchDocument), null), shortfalls);
            // The keyword's shortenings put back on the opening and the body as written, then the links,
            // the closing and the FAQ, none of which is remapped.
            var (blogOpening, blogBody) = await RemapKeywordAsync(
                "the blog", blogHook, blogResolved, blogPromptCtx.Context.TargetKeyword);
            sections = blogBody;
            sections = await LinkToolsAsync("the blog", sections, blogPromptCtx.Context.KnownCrawlTools ?? []);
            (blogOpening, sections) = await CiteFiguresAsync(
                "the blog", "blog", blogOpening, sections,
                SourcesFor(create, blogPromptCtx.Context, partnerUrls, blogResearchDocument), shortfalls);
            sections = GccClosing.AppendTo(sections, ClosingFor(create));
            if (blogFaq is not null) sections.Add(blogFaq);
            shortfalls.AddRange(blogFaqGaps);
            var whole = new ContentDocument(blogOpening, sections);
            return new GccDraft(ContentGuardrail.Apply(whole).Document, shortfalls, callsUnderFloor);
        }

        var (document, blogWarnings) = await GuardedDraftAsync(
            "the blog", WriteBlogDraftAsync, doc => Guardrail.GccDraftGuard.Blog(doc, blogGuardInputs),
            blogPromptCtx.Context.TargetKeyword,
            type: "blog",
            numberEvidence: blogGuardInputs.NumberEvidence);

        // Image prompts are attached here rather than by the caller, the way the tool page already
        // does it. The caller used to run them on the returned JSON, which only worked while this
        // returned a bare ContentDocument -- it now returns the same envelope Tool does, so the
        // step has to happen before wrapping.
        document = await WithSectionImagePromptsAsync(
            imagePrompts, "blog", create.Topic, document, section, create, provider, blogWarnings, ct);
        await AddKeywordPlacementAsync(
            "the blog", "blog", blogPromptCtx.Context.TargetKeyword, metadata.Title, blogMetaDescription, blogWarnings);

        var blogNow = DateTime.UtcNow;
        // GccContentPath, for the reason the pillar gives: the export's canonical is built there.
        var blogUrl = GccContentPath.For(_company.BlogBaseUrl, create, Slugify(metadata.Title));
        var blogSchemaMeta = ContentMetadataFactory.For(
            context, metadata.Title, blogMetaDescription, blogUrl, metadata.Keywords, document, blogNow);

        return JsonSerializer.Serialize(new
        {
            title = metadata.Title,
            metaDescription = blogMetaDescription,
            summary = metadata.Summary,
            warnings = blogWarnings,
            body = document,
            // Empty, not the blog's own URL -- passing blogUrl made the BlogPosting cite itself.
            // Pillar and Blog are independent artifacts on this path, so there is no companion
            // article to cite; the builder omits the citation when this is blank.
            jsonLdSchema = _blogSchema.Build(blogSchemaMeta, relatedArticleUrl: string.Empty),
        }, CwDocumentJson);
    }

    /// <summary>
    /// Stage 8a's resolver, called for the first time from generation itself. Returns empty --
    /// never throws -- when the create has no project or the project has no indexed competitor
    /// crawl; a missing competitor analysis is not a reason to refuse pillar/blog generation, only
    /// a reason the "competitor:" provenance tag has nothing to resolve against.
    /// </summary>
    private async Task<IReadOnlyList<GccCompetitorPageAnalysis>> ResolveCompetitorAnalysesAsync(
        GccCreateDto create, CancellationToken ct) =>
        create.ProjectId is { } projectId
            ? await _competitorAnalysis.ResolveAsync(projectId, ct)
            : [];

    /// <summary>
    /// Stage 2: research + competitor evidence, rendered as one block the caller appends directly
    /// into the body prompt's own system text. Not routed through <c>ProjectGenerationContext
    /// .CrawledParagraphs</c> -- <c>ResearchBriefBuilder</c>'s <c>ArticleSection</c> phase (the
    /// pillar body's own phase) never renders that field at all, so evidence merged there would
    /// have reached the same silent dead end this stage exists to close. A direct parameter can't
    /// depend on which phase happens to render it.
    /// </summary>
    /// <param name="unlistedTools">
    /// Tools the publisher's site lists that are not this project's partners. An own-site page about
    /// one of them is left out of the block, and the names are redacted from the rest of it.
    /// </param>
    /// <param name="carries">What of the page's research this request carries
    /// (<see cref="GccRequestCarries"/>): all of it unless that is more than the request's model
    /// accepts. Everything else in the block is whole in every request.</param>
    /// <param name="tagged">Whether the piece tags its headings with their sources, which decides how
    /// the competitor outlines are worded: a pillar and a blog do; a deck, whose slides carry no tag,
    /// does not.</param>
    private static string BuildEvidenceBlock(
        GccCreateDto create,
        IReadOnlyList<GccCompetitorPageAnalysis> competitorAnalyses,
        IReadOnlyList<string> unlistedTools,
        GccRequestCarries? carries = null,
        bool tagged = true)
    {
        carries ??= GccRequestCarries.Everything;
        var sb = new StringBuilder();
        var researchBlock = BuildResearchBlock(create, carries.Passages);
        if (researchBlock.Length > 0)
            sb.AppendLine(researchBlock);

        // The publisher's own positions, before anything read for difference or for coverage: the
        // method the page describes and the subjects it covers are the publisher's first.
        var positionsBlock = BuildPublisherPositionsBlock(create, unlistedTools);
        if (positionsBlock.Length > 0)
            sb.AppendLine(positionsBlock);

        var competitorBlock = BuildCompetitorHeadingBlock(
            competitorAnalyses,
            GccResearchFetchService.Deserialize(create.ResearchJson)?.CompetitorQuoteables,
            carries.EveryCompetitorPage,
            tagged);
        if (competitorBlock.Length > 0)
            sb.AppendLine(competitorBlock);

        var competitorResearch = BuildCompetitorResearchBlock(create, carries.EveryCompetitorPage);
        if (competitorResearch.Length > 0)
            sb.AppendLine(competitorResearch);

        var ownSite = BuildOwnSiteCoverageBlock(create, unlistedTools);
        if (ownSite.Length > 0)
            sb.AppendLine(ownSite);

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// What this publisher has already published on this topic — so the piece does not say it again.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The third instruction, and the reason these are a third list. Partner evidence is cited,
    /// competitor evidence is never cited, and the publisher's own pages are neither: they are the
    /// ground already covered. Writing the same page twice splits its own ranking and gives a
    /// returning reader nothing.
    /// </para>
    /// <para>
    /// Distinct from <c>BuildPublisherSiteBlock</c>, which carries the home page — who this
    /// publisher is, their framework, their figures, their offer — and is about staying consistent
    /// with them. This is retrieved against the create's own topic and is about not repeating them.
    /// </para>
    /// </remarks>
    /// <summary>
    /// What the publisher states on their own site page, by heading, as the research recorded it for
    /// this run (<see cref="GccPublisherPositionsReader"/>). Empty when the run read none.
    /// </summary>
    internal static string BuildPublisherPositionsBlock(GccCreateDto create, IReadOnlyList<string> unlistedTools)
    {
        var research = GccResearchFetchService.Deserialize(create.ResearchJson);
        return GccPublisherPositions.Block(research?.PublisherPositions, GccTopic.KeywordOf(create.Topic), unlistedTools);
    }

    /// <param name="unlistedTools">
    /// Tools this site lists that are not this project's partners. The site's own page about one of
    /// them -- its tool page for a partner of another project -- is a page about a tool this piece does
    /// not name, so it is left out; where a remaining page mentions one, the name is redacted. On
    /// 2026-10-06 the 8:26 run's pillar named Tipalti, a partner on another Accounts Payable project,
    /// twice while being told not to: the site's Tipalti page was printed here, title and URL, beside
    /// the instruction. An instruction against a name the prompt shows is a weak instruction.
    /// </param>
    internal static string BuildOwnSiteCoverageBlock(GccCreateDto create, IReadOnlyList<string> unlistedTools)
    {
        var research = GccResearchFetchService.Deserialize(create.ResearchJson);
        var all = research?.SiteQuoteables;
        if (all is not { Count: > 0 })
            return string.Empty;

        var names = GccCompetitorNames.Names(unlistedTools);
        var pages = all
            .Where(page => !GccCompetitorNames.Mentions(page.Url, names) && !GccCompetitorNames.Mentions(page.Title, names))
            .ToList();
        if (pages.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("=== ALREADY PUBLISHED ON THIS SITE (do not write these again) ===");
        sb.AppendLine("Pages this publisher has already published on this topic, retrieved from their");
        sb.AppendLine("own crawl. They are here so this piece adds something rather than repeating it:");
        sb.AppendLine("1. Do not restate what these already cover. Where the subject overlaps, go past");
        sb.AppendLine("   where they stop -- the reader who found this one may have read those.");
        sb.AppendLine("2. Reference them the way a writer references their own publication: name the");
        sb.AppendLine("   thing and carry on. Never reprint a passage.");
        sb.AppendLine("3. Never contradict them. Where they state this publisher's approach, figures or");
        sb.AppendLine("   offer, those are the ones that hold.");
        sb.AppendLine();

        // Every page the search of the publisher's own site returned, whole. Until 2026-10-12 the first
        // five were printed, each cut to eight headings and six passages.
        foreach (var page in pages)
        {
            sb.AppendLine($"[{page.Title}] ({page.Url})");
            foreach (var h in page.Headings ?? [])
                sb.AppendLine($"- H{h.Level}: {GccCompetitorNames.Redact(h.Text, names, GccCompetitorNames.AnotherTool)}");
            foreach (var para in page.Paragraphs ?? [])
                sb.AppendLine($"- {GccCompetitorNames.Redact(para, names, GccCompetitorNames.AnotherTool)}");
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// Retrieved competitor prose, under rules that are the opposite of the partner block's.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The partner block tells the model to attribute every claim and carry the source URL. Applied
    /// to a rival that is exactly wrong: a page about our partner that links a competitor and cites
    /// them by name has advertised for them. So this block is read-only evidence — know what they
    /// claim, write something they have not, and never quote, cite or link them.
    /// </para>
    /// <para>
    /// Distinct from <see cref="BuildCompetitorHeadingBlock"/>, which carries heading *structure*
    /// for gap awareness. This carries what the rival actually says. Both are useful and neither
    /// substitutes for the other: an outline says a topic is covered, the prose says what the claim
    /// is, and you cannot be differentiated from a claim you were never shown.
    /// </para>
    /// </remarks>
    /// <param name="allPages">
    /// False for a request that is more than its model accepts with every competitor page in it: it
    /// then shows the ones <see cref="GccCompetitorOutlines.Shown"/> keeps, under the numbers they have
    /// in the whole list, so a page is the same number in every request and in the heading block.
    /// </param>
    internal static string BuildCompetitorResearchBlock(GccCreateDto create, bool allPages = true)
    {
        var research = GccResearchFetchService.Deserialize(create.ResearchJson);
        var pages = research?.CompetitorQuoteables;
        if (pages is not { Count: > 0 })
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("=== COMPETITOR RESEARCH (read it; never quote, cite or link it) ===");
        sb.AppendLine("Rival pages, retrieved from the crawl index. They are here so this piece can be");
        sb.AppendLine("different from them, and for nothing else. The rules are the opposite of the");
        sb.AppendLine("partner evidence above:");
        sb.AppendLine("1. Never quote a competitor, never name one as a recommended tool, and never");
        sb.AppendLine("   include a rival URL -- not as a citation, not as a link, not as a CTA.");
        sb.AppendLine("2. Use it to find what they have not said, or have said thinly, and say that");
        sb.AppendLine("   better. Covering what they cover, in their order, is the failure mode here.");
        sb.AppendLine("3. Never repeat a competitor's claim as this publisher's own. Their numbers are");
        sb.AppendLine("   theirs and unverified; a figure from here is not a figure you may write.");
        sb.AppendLine("4. These pages were retrieved because they rank, not because they are good.");
        sb.AppendLine("   Read them as what a reader has already seen, never as a standard to match.");
        sb.AppendLine();

        // Every page the competitor searches returned, whole (2026-10-12). Until then the first five of
        // them were printed, which on a project of five competitors at eight pages each was five pages
        // of the first competitor and none of the other four.
        //
        // Their identity stays out of the text the writer reads -- see GccCompetitorNames. Every
        // competitor's name is redacted whichever pages are shown: a page of one names another.
        var shown = GccCompetitorOutlines.Shown(pages, allPages);
        var names = GccCompetitorNames.FromUrls(pages.Select(p => p?.Url));
        for (var index = 0; index < pages.Count; index++)
        {
            if (!shown.Contains(index) || pages[index] is not { } page) continue;
            sb.AppendLine($"[Competitor page {index + 1}: {GccCompetitorNames.Redact(page.Title ?? string.Empty, names)}]");
            foreach (var h in page.Headings ?? [])
                sb.AppendLine($"- H{h.Level}: {GccCompetitorNames.Redact(h.Text, names)}");
            foreach (var para in page.Paragraphs ?? [])
                sb.AppendLine($"- {GccCompetitorNames.Redact(para, names)}");
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// The heading outline of each competitor page the searches returned, every heading of it, flat
    /// with level markers. For a pillar or a blog a subsection drawn from one is tagged
    /// "competitor:&lt;exact heading text&gt;"; a tool page carries no heading tags and is shown the
    /// outlines for what a reader expects covered, with no word of a tag.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Until 2026-10-12 this printed the first five entries of <paramref name="analyses"/>, which is
    /// every page of every competitor's crawl in crawl order, each cut at twenty-five headings: the
    /// first five pages of the first competitor's crawl, whatever they were, and not the pages whose
    /// passages the writer was shown. It prints the outlines of the pages the competitor searches
    /// returned (<see cref="GccCompetitorOutlines.For"/>), under the same numbers the competitor
    /// research block gives those pages, and every heading.
    /// </para>
    /// <para>
    /// <see cref="BuildProvenanceEvidence"/> still reads every outline of every crawled page, so a
    /// tag is checked against exactly what it was before; the pages shown are among those.
    /// </para>
    /// </remarks>
    /// <param name="returned">The competitor pages the searches returned (<c>CompetitorQuoteables</c>).</param>
    /// <param name="allPages">False for a request that is over what its model accepts: the pages
    /// <see cref="GccCompetitorOutlines.Shown"/> keeps, as in the competitor research block.</param>
    /// <param name="tagged">Whether the piece tags its headings with their sources: a pillar and a
    /// blog do, a tool page does not.</param>
    internal static string BuildCompetitorHeadingBlock(
        IReadOnlyList<GccCompetitorPageAnalysis> analyses,
        IReadOnlyList<GccQuoteablePage>? returned,
        bool allPages = true,
        bool tagged = true)
    {
        var outlines = GccCompetitorOutlines.For(returned, analyses);
        var shown = GccCompetitorOutlines.Shown(returned, allPages);
        if (!Enumerable.Range(0, outlines.Count).Any(index => shown.Contains(index) && outlines[index] is not null))
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("=== COMPETITOR HEADING STRUCTURE (for content-gap awareness) ===");
        if (tagged)
        {
            sb.AppendLine("Real heading outlines from indexed competitor pages. They show what a reader expects to");
            sb.AppendLine("find covered -- they do not show what to call it. Draw a subsection from one when it fills");
            sb.AppendLine("a real gap this article should cover, then write your own heading for it and tag it");
            sb.AppendLine("\"competitor:<exact heading text>\", the text only, not the \"(hN)\" level marker");
            sb.AppendLine("(see provenance rules). Reusing the cited heading as your own is rejected outright, and");
            sb.AppendLine("copying competitor prose is never acceptable.");
        }
        else
        {
            sb.AppendLine("Real heading outlines from indexed competitor pages. They show what a reader expects to");
            sb.AppendLine("find covered -- they do not show what to call it. Where one names something a buyer of");
            sb.AppendLine("this product would look for and this page's sections do not yet cover, cover it from");
            sb.AppendLine("this product's own evidence, under a heading of your own. Never reuse a heading from");
            sb.AppendLine("here as your own, and never copy competitor prose.");
        }

        sb.AppendLine("These pages were indexed because they rank, not because they are well written. Most are");
        sb.AppendLine("thin local SEO pages. Read them as a checklist of what a reader expects covered -- never");
        sb.AppendLine("as an example of how to cover it, and never as a standard to match.");
        sb.AppendLine("A page here has the number it has under COMPETITOR RESEARCH, where its text is.");
        sb.AppendLine();
        // The URL and the competitor's name stay out of the text the writer reads; the heading text is
        // redacted with the same names BuildProvenanceEvidence uses, so a tag written from what is
        // shown here still matches the lookup set. See GccCompetitorNames.
        var names = CompetitorNamesOf(analyses);
        for (var index = 0; index < outlines.Count; index++)
        {
            if (!shown.Contains(index) || outlines[index] is not { } page) continue;
            sb.AppendLine($"[Competitor page {index + 1}]");
            var flat = new List<(string Text, int Level)>();
            FlattenCompetitorHeadings(page.Headings, flat);
            // The level is a parenthetical, not a prefix -- "competitor:<exact heading text>" must
            // not have to guess whether "H2: " counts as part of the heading it's quoting.
            foreach (var h in flat)
                sb.AppendLine($"- {GccCompetitorNames.Redact(h.Text, names)} (h{h.Level})");
            sb.AppendLine();
        }

        return sb.ToString().TrimEnd();
    }

    /// <summary>The one set of names both the shown heading block and the provenance lookup redact with.</summary>
    private static IReadOnlyList<string> CompetitorNamesOf(IReadOnlyList<GccCompetitorPageAnalysis> analyses) =>
        GccCompetitorNames.FromUrls(analyses.Select(a => a.Url));

    /// <summary>Flattens a competitor page's heading tree to (text, level) pairs, depth-first. The
    /// one shared traversal for both the rendered prompt block above (which also shows the level)
    /// and <see cref="BuildProvenanceEvidence"/>'s lookup set (which only needs the bare text) --
    /// so the two can never see a different tree.</summary>
    private static void FlattenCompetitorHeadings(
        IReadOnlyList<GeekAPI.Services.GeekCrawler.SiteStructureNode> nodes,
        List<(string Text, int Level)> into)
    {
        foreach (var node in nodes)
        {
            if (!string.IsNullOrWhiteSpace(node.HeadingText))
                into.Add((node.HeadingText.Trim(), node.Level));
            if (node.Children.Count > 0)
                FlattenCompetitorHeadings(node.Children, into);
        }
    }

    /// <summary>
    /// How many sections one call writes.
    ///
    /// <para>
    /// A single call cannot exceed the model's output ceiling, and prose in this contract costs
    /// roughly twice its own tokens -- every run carries four required fields, every section its
    /// tag, heading, href, children and provenance. So a long page written in one response is
    /// capped by arithmetic rather than by what it has to say: the blog stopped near 1,200 words of
    /// an 1,800 floor, and a tool page's own outline asks for 3,200-4,400 words against a ceiling
    /// that holds about 3,000.
    /// </para>
    ///
    /// <para>
    /// Two sections a call leaves the budget three to four times what a pair of sections needs, so
    /// a batch is never the thing that ends a section early. The cost is one extra call per pair,
    /// against drafts that currently fail their own floor.
    /// </para>
    /// </summary>
    internal const int SectionsPerBatch = 2;

    /// <summary>
    /// What one body call writes, measured: the 21 body calls of the 2026-10-07 run, two sections each, none
    /// cut off and none near its output limit, stopped on their own at 470 to 900 words, median 640.
    /// </summary>
    /// <remarks>
    /// A page's length is its number of body calls times this, whatever its prompts ask for. So a page reaches
    /// its floor by having enough sections, and no call may owe more than this: a floor above it is reported
    /// short on every page however the call is worded (<c>NoCallOwesMoreThanACallWritesTests</c>). Re-measure
    /// from a run's <c>batch</c> events before changing it.
    /// </remarks>
    internal const int MeasuredWordsPerBodyCall = 650;

    /// <summary>
    /// The most questions one FAQ request writes. The reply is limited to 3,072 tokens
    /// (<c>ContentPromptBuilder.FaqSectionPrompt</c>), and a request closes sooner when its answers are
    /// long (<see cref="GccFaqAnswers.MaxAnswerCharsPerCall"/>). On 2026-10-08 a brief with 37
    /// questions went to one call, the reply stopped at the limit, and the whole pillar was refused
    /// for an appendix.
    /// </summary>
    private const int PaaQuestionsPerFaqCall = 8;

    /// <summary>
    /// A page's FAQ, written from the operator's questions and the answers the operator entered for
    /// them: the pillar's People Also Ask, the blog's FAQ, and a tool page's own questions. Null when
    /// no question was written: the page then carries no such section.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The answer is the operator's</b> (<see cref="GccFaqAnswers"/>). Each question is sent with
    /// its answer, and the writer writes that answer in the brief's voice, adding nothing. No crawl is
    /// searched for a question and no passage is shown: from 2026-10-10 to 2026-10-13 one was, and the
    /// writer was told to answer only where a passage answered.
    /// </para>
    /// <para>
    /// <b>What is reported, never a refusal of the page.</b> Questions with no answer entered are left
    /// out and named in one line, with the box their answers go in; nothing is sent for them. A
    /// request that fails loses its own questions and is named in one line with why
    /// (<see cref="FaqRequestFailed"/>), and the requests after it are still sent: until 2026-10-13
    /// that failure was thrown out of here and refused the page, which is how that day's run lost its
    /// blog to one reply that ended in 2,913 tabs, and ADP's tool page to one that ended in 2,481
    /// spaces. A question sent and not written is left out. An answer under a heading that is none of
    /// the request's questions is dropped. Nothing is sent a second time.
    /// </para>
    /// <para>
    /// The questions go in requests of at most <see cref="PaaQuestionsPerFaqCall"/>, fewer when their
    /// answers are long, and what was written is joined in the brief's order under the first
    /// request's heading.
    /// </para>
    /// </remarks>
    /// <param name="prompt">The request for some questions, given them with their answers as the writer is shown them.</param>
    /// <param name="faq">The page's questions, each with the answer entered for it or none.</param>
    /// <param name="label">Whose questions they are, as a line of the report begins: "the pillar's People Also Ask", or "FAQ" on a tool page.</param>
    /// <param name="box">The box on the Brief the answers are entered in, by the label the form shows.</param>
    /// <param name="recordAs">What the run's record and a failure name these requests as, when <paramref name="label"/> alone would not say which page.</param>
    private async Task<Section?> WriteFaqInBatchesAsync(
        IContentGenerationProvider llm,
        Func<string, ChatCompletionRequest> prompt,
        IReadOnlyList<GccFaqEntry> faq,
        string label,
        string box,
        List<string> gaps,
        CancellationToken ct,
        string? recordAs = null)
    {
        var page = recordAs ?? label;
        // What becomes of each question, for the run's record: the outcomes the operator is told,
        // readable without the prompts.
        var outcomes = new List<object>(faq.Count);
        var unanswered = faq.Where(entry => !entry.HasAnswer).Select(entry => entry.Question).ToList();
        if (unanswered.Count > 0)
        {
            gaps.Add(GccFaqAnswers.NoAnswerEntered(label, box, unanswered));
            outcomes.AddRange(unanswered.Select(question => (object)new { question, outcome = "no answer entered" }));
        }

        Section? head = null;
        var children = new List<Section>();
        var sent = 0;
        foreach (var batch in GccFaqAnswers.Calls([.. faq.Where(entry => entry.HasAnswer)], PaaQuestionsPerFaqCall))
        {
            var first = sent + 1;
            sent += batch.Count;

            Section section;
            try
            {
                var result = await llm.CompleteAsync(prompt(GccFaqAnswers.Render(batch)), ct);
                section = LlmResponseJsonParser.ParseSection(result.Content, "h2", $"{page}, questions {first}-{sent}");
            }
            catch (ContentGenerationException ex)
            {
                gaps.Add(FaqRequestFailed(label, GccFaqAnswers.QuestionsOf(batch), ex.Message));
                outcomes.AddRange(batch.Select(entry => (object)new
                {
                    question = entry.Question,
                    outcome = "request failed",
                    reason = ex.Message,
                }));
                continue;
            }

            head ??= section;

            // One definition of "this child is that question" on every page that has an FAQ
            // (AnswersQuestion). By reference: two answers may read alike, and each is still its own
            // child.
            var kept = new HashSet<Section>(ReferenceEqualityComparer.Instance);
            foreach (var entry in batch)
            {
                var answer = section.Children.FirstOrDefault(c => AnswersQuestion(c.Heading, entry.Question));
                if (answer is null)
                {
                    gaps.Add(
                        $"{label}: the writer was sent the answer entered for \"{entry.Question}\" and did not write it; "
                        + "it was left out.");
                    outcomes.Add(new { question = entry.Question, outcome = "not written" });
                    continue;
                }

                outcomes.Add(new { question = entry.Question, outcome = "written" });
                if (kept.Add(answer)) children.Add(answer);
            }

            // An answer under a heading that is none of the request's questions cannot be filed under
            // one, and guessing which it meant would put an answer under a question it may not address.
            foreach (var stray in section.Children.Where(c => !kept.Contains(c)))
            {
                gaps.Add(
                    $"{label}: the writer answered under \"{stray.Heading}\", which is not a question it was sent; "
                    + "the answer was dropped.");
                outcomes.Add(new { question = stray.Heading, outcome = "answered under another heading" });
            }
        }

        await GccRunLog.RecordIfAnyAsync("faq", new { page, questions = outcomes });

        if (head is null || children.Count == 0) return null;
        return head with { Children = children };
    }

    /// <summary>
    /// What the operator is told when a request for some of a page's questions failed: how many were
    /// left out, why in the request's own words, and which. One line for the request, not one for each
    /// question: they share one cause.
    /// </summary>
    /// <param name="label">Whose questions they are: "the pillar's People Also Ask", or "FAQ" on a tool page.</param>
    /// <param name="reason">Why the request failed, as the failure itself says it.</param>
    internal static string FaqRequestFailed(string label, IReadOnlyList<string> questions, string reason)
    {
        var named = string.Join("; ", questions.Select(q => $"\"{q}\""));
        var why = reason.Trim();
        return questions.Count == 1
            ? $"{label}: the request that answers {named} failed, and the question was left out. {why}"
            : $"{label}: the request that answers {questions.Count} questions failed, and all {questions.Count} "
                + $"were left out. {why} The questions: {named}.";
    }

    /// <summary>
    /// Whether an FAQ child answers one of the operator's questions: the same words ignoring case,
    /// punctuation and a trailing question mark, or one wording containing the other -- the prompt
    /// lets the heading be "lightly tightened".
    /// </summary>
    internal static bool AnswersQuestion(string heading, string question)
    {
        var h = NormalizeQuestion(heading);
        var q = NormalizeQuestion(question);
        if (h.Length == 0 || q.Length == 0) return false;
        return h == q || h.Contains(q, StringComparison.Ordinal) || q.Contains(h, StringComparison.Ordinal);
    }

    /// <summary>
    /// A question as its words: lower case, letters and digits, one space between words.
    /// </summary>
    /// <remarks>
    /// Any run of whitespace is one space. Until 2026-10-10 only the space character was kept and every
    /// other character was deleted, so a tab or a non-breaking space between two words -- what a
    /// question pasted from a web page carries -- joined them into one, and two spaces stayed two. A
    /// heading the writer returned with an ordinary space then matched nothing.
    /// </remarks>
    internal static string NormalizeQuestion(string text)
    {
        var words = new StringBuilder();
        var betweenWords = false;
        foreach (var ch in (text ?? string.Empty).ToLowerInvariant())
        {
            if (char.IsWhiteSpace(ch))
            {
                betweenWords = words.Length > 0;
                continue;
            }
            if (!char.IsLetterOrDigit(ch)) continue;
            if (betweenWords)
            {
                words.Append(' ');
                betweenWords = false;
            }
            words.Append(ch);
        }

        return words.ToString();
    }

    /// <summary>
    /// The body, written in batches of <see cref="SectionsPerBatch"/> and concatenated.
    ///
    /// <para>
    /// Each call is told which sections it owns and which the other calls own, so a batch neither
    /// re-covers its neighbours nor writes a conclusion for a page it cannot see continuing. The
    /// outline is the plan either way -- batching changes how many responses build it, never what
    /// it contains.
    /// </para>
    ///
    /// <para>
    /// A batch that returns nothing is a failure, not a short page: continuing would store a draft
    /// missing whole sections of its own plan and call it finished.
    /// </para>
    /// </summary>
    /// <summary>
    /// One written draft, what it is short of, and the calls that came back under their own word floor.
    /// </summary>
    /// <param name="Shortfalls">Reported with the draft whatever else is true of it.</param>
    /// <param name="CallsUnderFloor">Reported only when the finished page is under its floor
    /// (<see cref="Guardrail.GccDraftGuard.PageLengthCheck"/>): a call's floor is its share of the
    /// page's, and a page that reached its floor has no call to answer for.</param>
    internal sealed record GccDraft(
        ContentDocument Document, IReadOnlyList<string> Shortfalls, IReadOnlyList<string> CallsUnderFloor);

    /// <summary>
    /// Write a draft, guard it once, and refuse or ship with its gaps reported.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A draft that fails a check is refused on that attempt. Nothing is sent to the model a second
    /// time, and there is no second draft to prefer (Jeff, 2026-10-06: <i>"NO RETRIES ... So I paid
    /// twice for nothing"</i>). The verdict and the draft it judged are on the run's record, so the
    /// refusal can be read afterwards.
    /// </para>
    /// <para>
    /// Refusals throw with the "Refused:" prefix GenerateAsync answers as a 400. Gaps -- a partner
    /// never named, a closing never linked, a page short of its floor -- are the draft's warnings:
    /// saved, recorded with the version and pushed to the workspace by name.
    /// </para>
    /// <para>
    /// A call under its own word floor is a warning only when the page is under its floor, and is then
    /// listed straight after the page's line. Every call's words are on the run's record either way
    /// (the <c>batch</c> event, and <c>callsUnderFloor</c> on the verdict).
    /// </para>
    /// </remarks>
    /// <param name="page">The page's name as its lines carry it, for a type a run writes several of:
    /// "Tool page 'Bill'". Every warning then names it (<see cref="NamedFor"/>). Null for the pillar
    /// and the blog, of which a run writes one each and whose lines the run's list already names by
    /// type.</param>
    private async Task<(ContentDocument Document, List<string> Warnings)> GuardedDraftAsync(
        string label,
        Func<Task<GccDraft>> write,
        Func<ContentDocument, Guardrail.GccGuardVerdict> guard,
        string? keyword = null,
        string? page = null,
        string? type = null,
        string? numberEvidence = null)
    {
        var draft = await write();
        // No em dash on the page (Jeff, 2026-10-13), taken out before anything reads the draft, so what
        // is checked is what is saved. A quotation keeps the source's own.
        var (withoutEmDashes, emDashesRemoved) = Guardrail.GccEmDash.Clean(draft.Document);
        draft = draft with { Document = withoutEmDashes };
        // No heading split by a colon (Jeff, 2026-10-18: "no more colons"): the part before it is kept.
        // The writer is told as well; the run of 15:06 UTC that day showed that is not enough. Not on the
        // deck: its slide titles are an ad's, and he asked for no change to the deck unless he asks.
        var headingCuts = (IReadOnlyList<Guardrail.GccHeadingColon.Cut>)[];
        if (type != GccLinkedInDocument.Label)
        {
            var (withoutColons, cuts) = Guardrail.GccHeadingColon.Remove(draft.Document, keyword);
            draft = draft with { Document = withoutColons };
            headingCuts = cuts;
        }

        if (headingCuts.Count > 0)
        {
            await GccRunLog.RecordIfAnyAsync("headings-cut", new
            {
                label,
                cuts = headingCuts.Select(c => new { written = c.Written, saved = c.Saved }).ToList(),
            });
        }
        // A sentence that states a figure the writer was shown nowhere is taken out, and the page is
        // kept (Jeff, 2026-10-13: "Stop the sentence, not the pillar or blog?"). Before the check, which
        // then reads the page as it will be saved and still refuses what could not be taken out.
        var invented = Guardrail.GccInventedFigures.Remove(draft.Document, numberEvidence);
        draft = draft with { Document = invented.Document };
        if (invented.Sentences.Count > 0)
        {
            await GccRunLog.RecordIfAnyAsync("figures-removed", new
            {
                label,
                sentences = invented.Sentences
                    .Select(s => new { heading = s.Heading, figures = s.Figures, sentence = s.Sentence })
                    .ToList(),
                headings = invented.Headings,
            });
        }

        var verdict = guard(draft.Document);
        // The page's keyword count as its score will count it, on every page, passed or not.
        var counted = string.IsNullOrWhiteSpace(keyword)
            ? null
            : Gcw.GcwSeoAnalyzer.CountKeyword(JsonSerializer.Serialize(draft.Document, CwDocumentJson), keyword);
        // The verdict and the draft it judged, on the run's record -- a refused draft is otherwise text
        // nobody can read afterwards.
        await GccRunLog.RecordIfAnyAsync("verdict", new
        {
            label,
            clean = verdict.Clean,
            words = ContentDocumentText.CountWords(draft.Document),
            keywordUses = counted?.Uses,
            keywordDensity = counted?.DensityPercent,
            emDashesRemoved,
            findings = verdict.Findings.Select(f => new { f.Check, f.Detail, f.Refuses }).ToList(),
            shortfalls = draft.Shortfalls,
            callsUnderFloor = draft.CallsUnderFloor,
            document = draft.Document,
        });

        if (verdict.Refusals.Count > 0)
        {
            throw new InvalidOperationException(
                $"Refused: {label}. " + string.Join(" ", verdict.Refusals.Select(f => f.Detail)));
        }

        var warnings = new List<string>();
        if (invented.Sentences.Count > 0)
        {
            warnings.Add(Guardrail.GccInventedFigures.Line(type ?? "page", invented));
        }

        foreach (var gap in verdict.Gaps)
        {
            warnings.Add(gap.Detail);
            if (gap.Check == Guardrail.GccDraftGuard.PageLengthCheck) warnings.AddRange(draft.CallsUnderFloor);
        }

        warnings.AddRange(draft.Shortfalls);
        if (page is not null) warnings = [.. warnings.Select(warning => NamedFor(page, warning))];
        foreach (var warning in warnings)
        {
            _logger.LogWarning("{Label} ships with: {Warning}", label, warning);
        }

        return (draft.Document, warnings);
    }

    /// <summary>
    /// A reply's own record (a title and meta description, a tool page's summaries, an email, a post)
    /// with no em dash in any of its strings; how many were taken out is on the run's record
    /// (<c>em-dash</c>). The rule and what takes a dash's place are <c>GccEmDash</c>.
    /// </summary>
    private static async Task<T> WithoutEmDashesAsync<T>(T reply, string label) where T : class
    {
        var (cleaned, removed) = Guardrail.GccEmDash.Strings(reply);
        if (removed > 0) await GccRunLog.RecordIfAnyAsync("em-dash", new { label, removed });
        return cleaned;
    }

    /// <summary>
    /// The keyword in a page's title and meta description, read once both are final, added to the
    /// page's lines and put on the run's record (<c>placement</c>).
    /// </summary>
    /// <remarks>
    /// Its own step because a pillar's and a tool page's title and meta description are written after
    /// the body's checks have run. The rule and its wording are <c>GccDraftGuard.KeywordPlacement</c>.
    /// </remarks>
    private async Task AddKeywordPlacementAsync(
        string label,
        string type,
        string? keyword,
        string? title,
        string? metaDescription,
        List<string> warnings,
        string? page = null)
    {
        var findings = Guardrail.GccDraftGuard.KeywordPlacement(type, keyword, title, metaDescription);
        await GccRunLog.RecordIfAnyAsync("placement", new
        {
            label,
            keyword,
            title,
            metaDescription,
            findings = findings.Select(f => new { f.Check, f.Detail }).ToList(),
        });

        foreach (var finding in findings)
        {
            var line = page is null ? finding.Detail : NamedFor(page, finding.Detail);
            warnings.Add(line);
            _logger.LogWarning("{Label} ships with: {Warning}", label, line);
        }
    }

    /// <summary>
    /// A warning with the page it is about in front, unless it already names it.
    /// </summary>
    /// <remarks>
    /// A run writes one tool page per partner and lists every page's warnings together under "tool:".
    /// A call's word line named its page ("Tool page 'Bill' sections 1-2 is ..."); the page's own
    /// lines did not ("The tool page uses ... 15 times", "The page carries no block quotation"), so
    /// on the run of 2026-10-10 four keyword lines and a quotation line could be matched to their
    /// pages only by reading the run log.
    /// </remarks>
    internal static string NamedFor(string page, string warning) =>
        warning.Contains(page, StringComparison.OrdinalIgnoreCase) ? warning : $"{page}: {warning}";

    /// <summary>
    /// What every guard on this create checks a draft against, built from what the writer was shown.
    /// </summary>
    /// <param name="evidenceText">The evidence block the body was written from. The brief, topic and notes
    /// are added to it for the figure check -- the operator's own statements -- and nothing else: the
    /// generation context and the outline carry instruction numbers (word floors, "600-850 words"), and
    /// licensing a figure because the prompt said it licenses nothing (review, 2026-10-04).</param>
    /// <summary>
    /// The tools a pillar or blog names: which it must name, which it links and where, and which of
    /// the site's other tools are kept out of the site's own blocks it reads.
    /// </summary>
    /// <param name="Required">The partner tools the piece is obliged to name.</param>
    /// <param name="Linked">The declared partners, each with its tool page's path -- the only tool
    /// links the piece may carry.</param>
    /// <param name="Unlisted">Tools the publisher's own site lists under this keyword that are not this
    /// project's partners and that neither the Brief nor a partner's own pages name
    /// (<see cref="GccRequiredToolMentions.Unlisted"/>). The site's own pages about them are left out of
    /// what the piece reads. The writer is told nothing about them and no check reads the list.</param>
    /// <param name="Answers">What the operator's research says each partner answers
    /// (<see cref="GccPartnerAnswers"/>), or null when the brief holds no row under any partner.</param>
    /// <param name="FailuresAreUnderThePartners">Whether the failures the piece argues are the ones in
    /// <paramref name="Answers"/>, the operator having entered none for the category
    /// (<see cref="GccPartnerAnswers.CarryThePagesFailures"/>).</param>
    private sealed record PartnerTools(
        IReadOnlyList<string> Required,
        IReadOnlyList<KnownCrawlTool> Linked,
        IReadOnlyList<string> Unlisted,
        string? Answers,
        bool FailuresAreUnderThePartners)
    {
        /// <summary>
        /// What the writer is told: the names it must use, and which failure each answers. It is told of
        /// no name it must not use.
        /// </summary>
        public string? Instruction
        {
            get
            {
                var blocks = new[]
                {
                    GccRequiredToolMentions.Instruction(Required),
                    Answers,
                }.Where(b => !string.IsNullOrWhiteSpace(b)).ToList();
                return blocks.Count == 0 ? null : string.Join(Environment.NewLine, blocks);
            }
        }
    }

    /// <remarks>
    /// The site's own tool list is still read -- not to hand to the writer, which is how Melio and
    /// Plooto reached a pillar whose project did not list them, but to know which of the site's own
    /// pages to leave out of what a piece reads.
    /// </remarks>
    /// <summary>
    /// The project's declared partners, each with the path its tool page is published at -- the only
    /// tool links a pillar or a blog may carry. For the run to check a piece's links against the tool
    /// pages the project actually has.
    /// </summary>
    public async Task<IReadOnlyList<GccPartnerToolPage>> PartnerToolPagesAsync(GccCreateDto create, CancellationToken ct) =>
        GccPartnerToolPages.For(create, await PartnerUrlsForAsync(create, ct), _company.ToolBaseUrl);

    private async Task<PartnerTools> PartnerToolsAsync(GccCreateDto create, CancellationToken ct)
    {
        var partnerUrls = await PartnerUrlsForAsync(create, ct);
        var required = GccRequiredToolMentions.For(create.BriefJson, partnerUrls);
        var linked = GccPartnerToolPages.For(create, partnerUrls, _company.ToolBaseUrl)
            .Select(page => new KnownCrawlTool(page.ProductName, Href: null, PublicPath: page.Path))
            .ToList();
        // The site's tools that are not this project's partners, less any the Brief or a partner's
        // own pages name. They are kept out of the site's own blocks and nothing else: no writer is
        // told of them and no check reads them.
        var (unlisted, shown) = GccRequiredToolMentions.Unlisted(
            (await _knownTools.ResolveAsync(create, ct)).Select(tool => tool.Name),
            required,
            OperatorsOwnWords(create),
            BuildResearchBlock(create));
        if (unlisted.Count > 0 || shown.Count > 0)
        {
            await GccRunLog.RecordIfAnyAsync("site-tools", new
            {
                keptOutOfTheSitesOwnBlocks = unlisted,
                shown = shown.Select(tool => new { name = tool.Name, namedIn = tool.Where }).ToList(),
            });
        }

        return new PartnerTools(
            required,
            linked,
            unlisted,
            GccPartnerAnswers.Instruction(create.BriefJson, partnerUrls),
            GccPartnerAnswers.CarryThePagesFailures(create.BriefJson, partnerUrls));
    }

    /// <summary>
    /// A call's evidence with the page's non-dollar amounts named after it, or the evidence as it was
    /// when the page has none.
    /// </summary>
    /// <remarks>
    /// Added to what the writer is shown and never to what the checks read: the note repeats the
    /// amounts, and evidence that repeated them on one line would be read as stating them.
    /// </remarks>
    /// <summary>The research half with the publisher's positions after it, for the opening of a pillar or blog.</summary>
    private static string WithPublisherPositions(string research, GccCreateDto create, IReadOnlyList<string> unlistedTools)
    {
        var positions = BuildPublisherPositionsBlock(create, unlistedTools);
        if (positions.Length == 0) return research;
        return research.Length == 0 ? positions : $"{research}{Environment.NewLine}{positions}";
    }

    /// <summary>A request built with none of the page's partner research: what choosing cannot make smaller.</summary>
    private static readonly IReadOnlySet<(string Url, int Position)> NoPassages = new HashSet<(string Url, int Position)>();

    /// <summary>
    /// The competitor pages a request of this create leaves out when it cannot show them all, by
    /// address: what <see cref="RequestThatFitsAsync"/> puts on the run's record when they give way.
    /// </summary>
    private static IReadOnlyList<string> CompetitorPagesThatGiveWay(GccCreateDto create) =>
        GccCompetitorOutlines.GivenWay(GccResearchFetchService.Deserialize(create.ResearchJson)?.CompetitorQuoteables);

    /// <summary>
    /// The competitor pages the searches returned that the crawl holds no heading outline for, put on
    /// the run's record by address. The writer is shown each such page's text and no outline for it;
    /// a page passed over in silence would read as a page with nothing on it.
    /// </summary>
    private static async Task RecordCompetitorPagesWithoutOutlineAsync(
        string label, GccCreateDto create, IReadOnlyList<GccCompetitorPageAnalysis> competitorAnalyses)
    {
        var missing = GccCompetitorOutlines.WithoutOutline(
            GccResearchFetchService.Deserialize(create.ResearchJson)?.CompetitorQuoteables, competitorAnalyses);
        if (missing.Count == 0) return;
        await GccRunLog.RecordIfAnyAsync("left-out", new
        {
            label,
            pages = missing
                .Select(url => new { url, why = "no heading outline in the competitor crawl for this address; its text is shown" })
                .ToList(),
        });
    }

    /// <summary>
    /// How many times a choice is made smaller before the request is refused. Passages differ in how
    /// many tokens their characters are, so a choice sized from the research's average can come out a
    /// little over; each further choice is given a twentieth less room. No model is called.
    /// </summary>
    private const int MaxFittings = 20;

    /// <summary>
    /// The request to send for one opening or one body request of a page: built with all of the page's
    /// research when that is within what the request's model accepts, and otherwise with what has to
    /// give way left out, the competitor pages first and then the partner passages chosen for the room
    /// it has. Its size and what it carries go on the run's record before it is sent.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The one limit on what a request carries (Jeff, 2026-10-12: nothing is left out for a count).
    /// The request is counted as it will be sent (<see cref="GccRequestSize"/>) against what its model
    /// accepts in one request, the reply's reservation included (<see cref="OpenAiModelLimits"/>).
    /// Within it, everything is sent and nothing is chosen.
    /// </para>
    /// <para>
    /// <b>Over it, in this order.</b> First the competitor pages beyond the first few give way, each
    /// with its outline (<see cref="GccCompetitorOutlines"/>): they are read for difference and never
    /// cited, and the partners are what the page is about. If the request is then within the limit it
    /// is sent with all of the partner research. If not, the room for partner research is what the
    /// model accepts less the reply's reservation and less the request built with no partner research
    /// at all, turned into characters at the rate this page's own research counts at, and
    /// <see cref="GccResearchSelector"/> shares that room between the partners. A request that is over
    /// with no partner research in it has nothing here that can give way, and is refused before it is
    /// paid for.
    /// </para>
    /// <para>
    /// A model with no known limit refuses here too, as it does where the request would be sent
    /// (<c>OpenAiProvider</c>) and before a run starts (<see cref="ModelRefusal"/>).
    /// </para>
    /// </remarks>
    /// <param name="labels">The labels of the sections the request writes; they decide the order a
    /// partner's passages are taken in when not all of them fit.</param>
    /// <param name="build">The request with what it is given to carry
    /// (<see cref="GccRequestCarries"/>): everything else in it is what every request of the page
    /// carries.</param>
    /// <param name="competitorPagesThatGiveWay">The competitor pages the request leaves out when it
    /// cannot show them all, by address, for the run's record; null or empty for a request that shows
    /// no competitor page, which is every opening.</param>
    internal static async Task<ChatCompletionRequest> RequestThatFitsAsync(
        IContentGenerationProvider llm,
        GccResearchPerRequest research,
        IReadOnlyList<string> labels,
        string request,
        int call,
        int of,
        Func<GccRequestCarries, ChatCompletionRequest> build,
        IReadOnlyList<string>? competitorPagesThatGiveWay = null)
    {
        var everything = build(GccRequestCarries.Everything);
        var model = llm.ModelFor(everything);
        if (OpenAiModelLimits.RequestTokensFor(model) is not { } accepts)
        {
            throw new InvalidOperationException(OpenAiModelLimits.Refusal(model));
        }

        var withEverything = GccRequestSize.TokensOf(everything);
        if (withEverything + everything.MaxOutputTokens <= accepts)
        {
            var whole = research.Send(
                research.Choose(labels, room: null), request, call, of,
                new GccRequestCount(model, accepts, everything.MaxOutputTokens, withEverything, withEverything));
            await GccRunLog.RecordIfAnyAsync("evidence", whole.Record);
            return everything;
        }

        // Over. The competitor pages give way before any partner research does.
        var competitorsGiveWay = competitorPagesThatGiveWay is { Count: > 0 };
        if (competitorsGiveWay)
        {
            var fewer = build(new GccRequestCarries(Passages: null, EveryCompetitorPage: false));
            var fewerTokens = GccRequestSize.TokensOf(fewer);
            if (fewerTokens + fewer.MaxOutputTokens <= accepts)
            {
                var allPartners = research.Send(
                    research.Choose(labels, room: null), request, call, of,
                    new GccRequestCount(model, accepts, fewer.MaxOutputTokens, fewerTokens, withEverything),
                    competitorPagesThatGiveWay);
                await GccRunLog.RecordIfAnyAsync("evidence", allPartners.Record);
                return fewer;
            }
        }

        var everyCompetitorPage = !competitorsGiveWay;
        var leftOut = competitorsGiveWay ? competitorPagesThatGiveWay : null;
        var withAllPartners = competitorsGiveWay
            ? GccRequestSize.TokensOf(build(new GccRequestCarries(Passages: null, everyCompetitorPage)))
            : withEverything;
        var withNone = GccRequestSize.TokensOf(build(new GccRequestCarries(NoPassages, everyCompetitorPage)));
        var roomTokens = accepts - everything.MaxOutputTokens - withNone;
        var researchTokens = withAllPartners - withNone;
        if (roomTokens <= 0 || researchTokens <= 0)
        {
            throw new InvalidOperationException(
                $"Refused: {request} is {withNone:N0} tokens with none of the partner research in it and "
                + $"reserves {everything.MaxOutputTokens:N0} for its reply; {model} accepts {accepts:N0} in one "
                + "request. Nothing in it can be left out, so it was not sent and nothing was billed for it.");
        }

        var room = (int)Math.Min(int.MaxValue, (long)roomTokens * research.Chars / researchTokens);
        for (var fitting = 0; fitting < MaxFittings && room > 0; fitting++)
        {
            var selection = research.Choose(labels, room);
            var chosen = build(new GccRequestCarries(GccResearchPerRequest.CarriedOf(selection), everyCompetitorPage));
            var tokens = GccRequestSize.TokensOf(chosen);
            if (tokens + chosen.MaxOutputTokens <= accepts)
            {
                var part = research.Send(
                    selection, request, call, of,
                    new GccRequestCount(model, accepts, chosen.MaxOutputTokens, tokens, withEverything),
                    leftOut);
                await GccRunLog.RecordIfAnyAsync("evidence", part.Record);
                return chosen;
            }

            room -= Math.Max(1, room / 20);
        }

        throw new InvalidOperationException(
            $"Refused: {request} is {withEverything:N0} tokens with all of the partner research and "
            + $"{withNone:N0} with none, and reserves {everything.MaxOutputTokens:N0} for its reply; {model} "
            + $"accepts {accepts:N0} in one request, and no choice of the research brought it within that. "
            + "It was not sent and nothing was billed for it.");
    }

    private static string? WithForeignAmountsNamed(string? evidence, string? foreignAmountsNote) =>
        foreignAmountsNote is null ? evidence
        : string.IsNullOrWhiteSpace(evidence) ? foreignAmountsNote
        : $"{evidence}{Environment.NewLine}{foreignAmountsNote}";

    /// <summary>
    /// What a page's figures may be cited to: the research pages the writer was shown, each partner's
    /// name by its host, the publisher's name and hosts, and the operator's own words. Null on the
    /// create-less path and when the create holds no research: nothing is cited and nothing is listed.
    /// </summary>
    private Guardrail.GccFigureSources.Inputs? SourcesFor(
        GccCreateDto? create,
        ProjectGenerationContext context,
        IReadOnlyList<string>? partnerUrls,
        GccResearchDocument? research)
    {
        if (create is null || research is null) return null;

        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in GccPartnerToolPages.For(create, partnerUrls ?? [], _company.ToolBaseUrl))
        {
            names.TryAdd(page.Host, page.ProductName);
        }

        // The publisher's hosts as GuardInputsFor reads them, so a citation to one of the publisher's
        // own pages is named for the publisher and passes the same link check.
        var publisherHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in new[] { _company.ArticleBaseUrl, _company.BlogBaseUrl, _company.ToolBaseUrl, context.ProjectUrl }
                     .Concat((research.SiteQuoteables ?? []).Select(p => p.Url)))
        {
            var host = GccRequiredToolMentions.HostKeyOf(url);
            if (host.Length > 0) publisherHosts.Add(host);
        }

        return new Guardrail.GccFigureSources.Inputs(
            research.Quoteables ?? [],
            research.SiteQuoteables ?? [],
            research.CompetitorQuoteables ?? [],
            names,
            _company.PublisherName,
            publisherHosts,
            OperatorsOwnWords(create));
    }

    /// <summary>The pages a writer was shown and may quote: the partners' pages, then the publisher's own. Never a competitor's.</summary>
    private static IReadOnlyList<GccQuoteablePage> QuotablePages(GccResearchDocument? research) =>
        [.. research?.Quoteables ?? [], .. research?.SiteQuoteables ?? []];

    /// <summary>
    /// The opening and the body with every block quotation resolved (<see cref="Guardrail.GccQuotations"/>):
    /// the partner's by its number, a point of law's by its words on a page the writer was shown, each
    /// cited to its page by code. What matched nothing is deleted, named for the operator in one line, and
    /// on the run's record with what was kept (<c>quotations</c>). Nothing here refuses.
    /// </summary>
    /// <remarks>
    /// Before the keyword remap, the linker, the citations, the closing and the FAQ: every later step reads
    /// the page with its quotations as they will be saved, and the steps that skip a quotation skip the
    /// source's words, not the writer's.
    /// </remarks>
    private static async Task<(Section Lede, List<Section> Sections)> ResolveQuotationsAsync(
        string label,
        string type,
        Section lede,
        IReadOnlyList<Section> sections,
        Guardrail.GccQuotations.Evidence evidence,
        List<string> shortfalls)
    {
        var result = Guardrail.GccQuotations.Resolve(lede, sections, evidence);
        if (result.Kept.Count > 0 || result.Deleted.Count > 0)
        {
            await GccRunLog.RecordIfAnyAsync("quotations", new
            {
                label,
                kept = result.Kept.Select(q => new { heading = q.Heading, text = q.Text, url = q.Url, span = q.Span }).ToList(),
                deleted = result.Deleted.Select(q => new { heading = q.Heading, text = q.Text, why = q.Why }).ToList(),
                headings = result.Headings,
            });
        }

        if (Guardrail.GccQuotations.Line(type, result) is { } line) shortfalls.Add(line);
        return (result.Lede, [.. result.Sections]);
    }

    /// <summary>
    /// The opening and the body with every figure cited to the research page it is on
    /// (<see cref="Guardrail.GccFigureSources"/>), every citation and every sentence that could be cited
    /// to no page on the run's record (<c>citations</c>), and the latter named for the operator in one
    /// line. Nothing here refuses.
    /// </summary>
    /// <remarks>
    /// After the linker and before the closing and the FAQ: the closing is the operator's own questions
    /// and the FAQ the operator's own answers, neither of which comes from a research page.
    /// </remarks>
    private static async Task<(Section Lede, List<Section> Sections)> CiteFiguresAsync(
        string label,
        string type,
        Section lede,
        IReadOnlyList<Section> sections,
        Guardrail.GccFigureSources.Inputs? sources,
        List<string> shortfalls)
    {
        if (sources is null) return (lede, [.. sections]);

        var cited = Guardrail.GccFigureSources.Cite(lede, sections, sources);
        await GccRunLog.RecordIfAnyAsync("citations", new
        {
            label,
            placed = cited.Placed
                .Select(c => new { heading = c.Heading, sentence = c.Sentence, figures = c.Figures, url = c.Url, name = c.Name, asOf = c.AsOf, alsoOn = c.AlsoOn })
                .ToList(),
            uncited = cited.Uncited
                .Select(u => new { heading = u.Heading, sentence = u.Sentence, figures = u.Figures, why = u.Why })
                .ToList(),
        });
        if (Guardrail.GccFigureSources.Line(type, cited) is { } line) shortfalls.Add(line);
        return (cited.Lede, [.. cited.Sections]);
    }

    /// <summary>
    /// The body with each partner tool's page on the first mention of its name, and what was linked on
    /// the run's record. The writer links nothing (Jeff, 2026-10-10), so there is nothing here to
    /// refuse: a tool the body never names is a reported gap (<c>partner-mentions</c>), not a failure.
    /// Runs before the closing and the FAQ are added, so neither can carry a tool link.
    /// </summary>
    private static async Task<List<Section>> LinkToolsAsync(
        string label, IReadOnlyList<Section> sections, IReadOnlyList<KnownCrawlTool> tools)
    {
        var linked = Guardrail.GccToolLinker.Link(sections, tools);
        await GccRunLog.RecordIfAnyAsync("links", new
        {
            label,
            links = linked.Links.Select(l => new { l.Tool, l.Href, l.Heading, l.Words }).ToList(),
            notLinked = linked.NotLinked,
        });
        return linked.Sections;
    }

    /// <summary>
    /// The opening and the body with the keyword's shortenings put back where the grammar allows it
    /// (<see cref="Guardrail.GccKeywordRemap"/>), and every edit on the run's record.
    /// </summary>
    /// <remarks>
    /// Before the linker, the closing and the FAQ: the text it reads is the writer's, whole paragraphs
    /// in plain runs, and what code builds afterwards is never remapped. Nothing here refuses; a page
    /// still under its score's floor afterwards is reported by the page guard, with the sections that
    /// never use the phrase. The record carries each section's share, uses, places and edits, so a
    /// page that stopped short of its target shows where it ran out of places.
    /// </remarks>
    private static async Task<(Section Lede, List<Section> Sections)> RemapKeywordAsync(
        string label, Section lede, IReadOnlyList<Section> sections, string? keyword)
    {
        var remapped = Guardrail.GccKeywordRemap.Apply(new ContentDocument(lede, sections), keyword);
        await GccRunLog.RecordIfAnyAsync("keyword", new
        {
            label,
            keyword,
            target = remapped.Target,
            before = remapped.Before,
            after = remapped.After,
            edits = remapped.Edits.Select(e => new { e.Heading, e.From, e.To }).ToList(),
            // The opening first. A section with no place is one whose share went to the others; a
            // page still short of its target after this has no place left anywhere.
            sections = remapped.Sections.Select(u => new { u.Heading, u.Share, u.Before, u.Places, u.Edits }).ToList(),
        });
        return (remapped.Document.Lede, [.. remapped.Document.Sections]);
    }

    /// <summary>
    /// What the operator typed, as text: every value of the Brief on a line of its own, the topic and the
    /// notes. A figure in it is the operator's own statement, and no check refuses a page or a piece for
    /// it (Jeff, 2026-10-13: "You accept what I type").
    /// </summary>
    /// <remarks>
    /// The one reading of it, for a page's checks (<see cref="GuardInputsFor"/>), a short piece's
    /// (<see cref="GccRepurpose.FigureRefusal"/>) and which of the site's tools the Brief names. A short
    /// piece's check read the page alone until 2026-10-19, and the 16:44 UTC run of that day refused its
    /// social post for "in under 60 seconds", the operator's own pitch, which the writer had been handed.
    /// </remarks>
    private static string OperatorsOwnWords(GccCreateDto? create) => string.Join(
        Environment.NewLine,
        Guardrail.GccJsonEvidence.TextOf(create?.BriefJson),
        create?.Topic ?? string.Empty,
        create?.Notes ?? string.Empty);

    private Guardrail.GccGuardInputs GuardInputsFor(
        GccCreateDto? create,
        ProjectGenerationContext context,
        string contentType,
        GccHeadingProvenanceEvidence? provenance,
        IReadOnlyList<string> requiredTools,
        string? evidenceText,
        IReadOnlyList<GccQuoteCandidate>? quoteCandidates = null,
        int appendedSections = 0,
        string? extractionJson = null,
        PartnerTools? partnerTools = null)
    {
        var research = create is null ? null : GccResearchFetchService.Deserialize(create.ResearchJson);
        var allowedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in (research?.Quoteables ?? []).Concat(research?.SiteQuoteables ?? []))
        {
            if (!string.IsNullOrWhiteSpace(page.Url)) allowedUrls.Add(page.Url.Trim());
        }

        // The pages the listed spans were cut from: each is printed to the writer with its span, and a
        // quotation chosen by number is cited to it by GccQuotations.
        foreach (var candidate in quoteCandidates ?? [])
        {
            if (!string.IsNullOrWhiteSpace(candidate.PageUrl)) allowedUrls.Add(candidate.PageUrl.Trim());
        }

        var publisherHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in new[] { _company.ArticleBaseUrl, _company.BlogBaseUrl, _company.ToolBaseUrl, context.ProjectUrl }
                     .Concat((research?.SiteQuoteables ?? []).Select(p => p.Url)))
        {
            var host = GccRequiredToolMentions.HostKeyOf(url);
            if (host.Length > 0) publisherHosts.Add(host);
        }

        // The extraction and the brief as the text in them, a value to a line -- see GccJsonEvidence
        // for what reading the serialized string did to the currency check.
        var numberEvidence = string.Join(
            Environment.NewLine,
            evidenceText ?? string.Empty,
            Guardrail.GccJsonEvidence.TextOf(extractionJson),
            OperatorsOwnWords(create));

        return new Guardrail.GccGuardInputs(
            provenance,
            requiredTools,
            context.ConsultationAnchorHref,
            allowedUrls,
            publisherHosts,
            numberEvidence,
            quoteCandidates,
            appendedSections,
            // Under the tool base, a link goes to a tool page the writer was handed, or nowhere. A tool
            // page is handed none, so it carries no link to another tool page.
            ToolBasePath: GccContentPath.PathOf(_company.ToolBaseUrl),
            ToolPaths: (partnerTools?.Linked ?? [])
                .Select(tool => tool.PublicPath)
                .Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => path!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase),
            // The keyword the page is scored on: the one its prompts name and the SEO report counts.
            Keyword: context.TargetKeyword,
            // The floor the page is scored on: the SEO report's own, for this type.
            PageFloorWords: PageFloorFor(contentType));
    }

    /// <summary>The words the SEO report holds a page of this type to, or null for a type it holds to none.</summary>
    private static int? PageFloorFor(string contentType)
    {
        var (floor, _, applies) = ContentTypes.GccLongFormTypes.GetSeoLengthRules(contentType);
        return applies && floor > 0 ? floor : null;
    }

    /// <summary>
    /// The document with its per-section image prompts, or the document as it was and a warning when
    /// they could not be written.
    /// </summary>
    /// <remarks>
    /// An image-prompt failure discarded a draft that had passed every guard, with the money spent on
    /// it. The prompts are an aid for whoever makes the images, not part of the page; the draft is the
    /// known-good output. Saved and reported, the way the partner gap and the scheduler link already are.
    /// </remarks>
    private async Task<ContentDocument> WithSectionImagePromptsAsync(
        bool imagePrompts,
        string contentType,
        string title,
        ContentDocument document,
        SiteSectionContextDto? section,
        GccCreateDto? create,
        ContentGeneratorProvider provider,
        List<string> warnings,
        CancellationToken ct,
        string? page = null)
    {
        // Off unless the operator ticked "Also write image prompts": no call, no cost, no warning.
        if (!imagePrompts) return document;

        try
        {
            var withPrompts = await GenerateSectionImagePromptsAsync(
                contentType, title, JsonSerializer.Serialize(document, CwDocumentJson), section, provider, ct,
                ImageAudienceLines(create));
            return JsonSerializer.Deserialize<ContentDocument>(withPrompts, CwDocumentJson) ?? document;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Image prompts failed for {ContentType} '{Title}'; the draft is saved without them.", contentType, title);
            var warning = $"Image prompts were not written ({ex.Message}). The draft is saved without them; "
                + "regenerate them before the images are made.";
            warnings.Add(page is null ? warning : NamedFor(page, warning));
            return document;
        }
    }

    private async Task<List<Section>> GenerateSectionsInBatchesAsync(
        IContentGenerationProvider llm,
        ContentTypes.IContentTypePrompts type,
        ContentTypes.ContentTypePromptContext promptCtx,
        IReadOnlyList<SectionSlot> outline,
        string label,
        CancellationToken ct,
        List<string>? callsUnderFloor = null,
        // The page's partner research, and a request's evidence with what it is given to carry. With
        // both, each request is counted before it is sent and carries all of the research unless that
        // is more than its model accepts (RequestThatFitsAsync). Without them the request carries
        // promptCtx's evidence as it is and is not counted here: the orchestrator's tool page, which
        // has no research.
        GccResearchPerRequest? research = null,
        Func<GccRequestCarries, string?>? evidenceWith = null,
        // The competitor pages a request leaves out when it cannot show them all, for the run's record.
        IReadOnlyList<string>? competitorPagesThatGiveWay = null)
    {
        var written = new List<Section>();
        // The keyword the page is scored against: the one its prompts name and the SEO report counts.
        var keyword = promptCtx.Context.TargetKeyword;

        for (var i = 0; i < outline.Count; i += SectionsPerBatch)
        {
            var batch = outline.Skip(i).Take(SectionsPerBatch).ToList();
            var batchLabel = $"{label} sections {i + 1}-{i + batch.Count}";

            // What the calls before this one wrote, so this one does not make their points again. Each
            // call sees the outline and the opening; until 2026-10-10 none saw another call's text.
            var batchCtx = promptCtx with
            {
                SectionBatch = batch,
                SectionBatchIndex = i / SectionsPerBatch,
                WrittenSoFar = written.Count == 0 ? null : [.. written],
            };
            // The page's evidence as promptCtx holds it, all of the research, unless that is more than
            // the request's model accepts: then the passages chosen for the room this request has.
            var request = research is null || evidenceWith is null
                ? type.Body(batchCtx)
                : await RequestThatFitsAsync(
                    llm,
                    research,
                    GccResearchPerRequest.LabelsOf(batch),
                    batchLabel,
                    i / SectionsPerBatch + 1,
                    (outline.Count + SectionsPerBatch - 1) / SectionsPerBatch,
                    carries => type.Body(
                        carries.IsEverything ? batchCtx : batchCtx with { EvidenceBlock = evidenceWith(carries) }),
                    competitorPagesThatGiveWay);
            var sections = await WriteBatchAsync(llm, request, batchLabel, outline.Count, ct);

            // What the batch owes of its page, measured the moment it comes back: its words.
            //
            // The tool outline sizes every section ("600-850 words"), and a batch under its floor has
            // not written its share -- 2,108 words against 3,000, 2026-10-03. Nothing is written again
            // (Jeff, 2026-10-06: no retries). The shortfall is reported only if the page turns out short
            // (GuardedDraftAsync): a call's floor is its share of the page's, and the run of 2026-10-10
            // listed 17 calls under theirs on seven pages that were all over their own.
            //
            // Neither the keyword's count nor its heading is a batch's to owe. The count: Jeff,
            // 2026-10-10, "Do not rely on the LLM to count its own keyword usage" -- the writer writes,
            // GccKeywordRemap puts the exact phrase back where the writer shortened it, and the page is
            // judged by its own score, once. The heading: one call is asked for it, on the section its
            // outline names (SectionSlot.BatchOwnsKeywordHeading, the rule every body prompt hands
            // SeoBodyInstruction), and whether the page has one is judged on the finished page by
            // GccDraftGuard. Held to the call, the pillar of 2026-10-10 was reported for a first call
            // with no keyword heading while eight of its later headings carried the phrase.
            //
            // What the call used and wrote is on the record here, so the writer's own rate, and whether
            // the call that was asked for the heading wrote it, are readable call by call.
            var underFloor = BatchUnderFloor(sections, batch, batchLabel);
            await GccRunLog.RecordIfAnyAsync("batch", new
            {
                batch = batchLabel,
                // Which call of how many, and what it was held to: a drop in yield is then readable call by call.
                call = i / SectionsPerBatch + 1,
                of = (outline.Count + SectionsPerBatch - 1) / SectionsPerBatch,
                floor = BatchFloorWords(batch),
                words = ContentDocumentText.CountWords(sections),
                keywordUses = KeywordUses(sections, keyword),
                askedForKeywordHeading = SectionSlot.BatchOwnsKeywordHeading(batch, outline, i / SectionsPerBatch),
                headings = sections.Select(x => x.Heading).ToList(),
                shortfalls = underFloor is null ? new List<string>() : [underFloor],
            });
            if (underFloor is not null)
            {
                // Held for the page's own verdict: listed beside the page's length line, or not at all.
                _logger.LogInformation("{Shortfall}.", underFloor);
                callsUnderFloor?.Add($"{underFloor}.");
            }

            written.AddRange(sections);
        }

        return written;
    }

    private static async Task<List<Section>> WriteBatchAsync(
        IContentGenerationProvider llm,
        ChatCompletionRequest request,
        string batchLabel,
        int outlineCount,
        CancellationToken ct)
    {
        var result = await llm.CompleteAsync(request, ct);
        var sections = LlmResponseJsonParser.ParseSections(result.Content, batchLabel).ToList();

        if (sections.Count == 0)
        {
            throw new InvalidOperationException(
                $"{batchLabel} of {outlineCount} came back empty. "
                + "The draft is not saved -- a page missing part of its own plan is not a short "
                + "page, it is an incomplete one.");
        }

        return sections;
    }

    /// <summary>
    /// A metadata draft with every required field present, or a refusal naming the one that is not.
    /// </summary>
    /// <remarks>
    /// The metadata prompts carry no JSON schema, and System.Text.Json leaves a non-nullable record
    /// member null when the response omits it. So a response without "metaDescription" reached
    /// <c>.MetaDescription.Length</c> and the job failed with "NullReferenceException: Object
    /// reference not set" -- pushed to the operator with no field named. Required means declared
    /// non-nullable on the record; <c>Summary</c> and the like are <c>string?</c> and may be absent.
    /// </remarks>
    internal static T RequireCompleteMetadata<T>(T draft, string label) where T : class
    {
        var nullability = new System.Reflection.NullabilityInfoContext();
        foreach (var property in typeof(T).GetProperties())
        {
            if (!property.CanRead || property.GetIndexParameters().Length > 0) continue;
            if (nullability.Create(property).ReadState != System.Reflection.NullabilityState.NotNull) continue;

            var value = property.GetValue(draft);
            var missing = value is null || (value is string s && string.IsNullOrWhiteSpace(s));
            if (missing)
            {
                throw new InvalidOperationException(
                    $"{label} came back without \"{char.ToLowerInvariant(property.Name[0])}{property.Name[1..]}\". "
                    + "The draft is not saved: a page whose metadata is missing a required field is not finished.");
            }
        }

        return draft;
    }

    /// <summary>The leading figure of a slot's depth ("600-850 words" is 600), or 0 when it has none.</summary>
    private static readonly Regex SlotDepthLowerBound = new(@"^\s*(\d[\d,]*)", RegexOptions.Compiled, TimeSpan.FromSeconds(2));

    /// <summary>
    /// The words a batch owes: what each of its slots owes, summed. A slot owes its share of the page's
    /// floor when it carries one (<see cref="SectionSlot.OwedWords"/>), and otherwise its depth's lower
    /// figure. Zero when any slot in the batch carries neither, because a floor derived from half the slots
    /// would be a guess about the other half.
    /// </summary>
    internal static int BatchFloorWords(IReadOnlyList<SectionSlot> batch)
    {
        var total = 0;
        foreach (var slot in batch)
        {
            if (slot.OwedWords is { } owed)
            {
                if (owed <= 0) return 0;
                total += owed;
                continue;
            }

            if (slot.Depth is not { Length: > 0 } depth) return 0;
            var m = SlotDepthLowerBound.Match(depth);
            if (!m.Success || !int.TryParse(m.Groups[1].Value.Replace(",", ""), out var lower) || lower <= 0) return 0;
            total += lower;
        }

        return total;
    }

    /// <summary>
    /// What a call is short of the word floor its slots declare, as the start of a sentence the
    /// operator reads; null when it reached its floor or its slots carry none.
    /// </summary>
    /// <remarks>
    /// The page's to answer for: listed only when the finished page is under its own floor
    /// (<see cref="GuardedDraftAsync"/>). The keyword's count and its heading are not a call's to owe
    /// either; both are judged once, on the finished page, in <see cref="Guardrail.GccDraftGuard"/>.
    /// </remarks>
    internal static string? BatchUnderFloor(
        IReadOnlyList<Section> sections, IReadOnlyList<SectionSlot> batch, string batchLabel)
    {
        var floor = BatchFloorWords(batch);
        var words = ContentDocumentText.CountWords(sections);
        return floor > 0 && words < floor
            ? $"{batchLabel} is {words:N0} words against a {floor:N0}-word floor"
            : null;
    }

    /// <summary>
    /// How many times a batch uses the exact phrase, as the scorer counts it. For the run's record,
    /// where the writer's own rate is read call by call; nothing is owed.
    /// </summary>
    internal static int KeywordUses(IReadOnlyList<Section> sections, string? keyword) =>
        string.IsNullOrWhiteSpace(keyword)
            ? 0
            : Gcw.GcwSeoAnalyzer.CountPhraseOccurrences(ReadAsScorer(sections).PlainText, keyword.Trim());

    /// <summary>The sections as the scorer reads them: the same text, headings and match the SEO report uses.</summary>
    private static Gcw.GcwBodyDocument.Text ReadAsScorer(IReadOnlyList<Section> sections) =>
        Gcw.GcwBodyDocument.Read(JsonSerializer.Serialize(
            new ContentDocument(new Section("h2", string.Empty, [], null, []), sections), CwDocumentJson));

    /// <summary>
    /// Stage 2: the concrete evidence set this specific generation call had available -- the same
    /// research/brief/PAA/competitor material rendered into the prompt, reduced to lookup sets so
    /// <see cref="GccHeadingProvenanceGuard"/> can check the model's tags against exactly what it
    /// was shown, never a broader or narrower set.
    /// </summary>
    private static GccHeadingProvenanceEvidence BuildProvenanceEvidence(
        GccCreateDto create,
        IReadOnlyList<GccCompetitorPageAnalysis> competitorAnalyses,
        string? mustMentionBlock,
        IReadOnlyList<string>? partnerUrls = null)
    {
        var brief = ExtractBriefFields(create.BriefJson);
        var populatedBriefFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddIfPresent(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) populatedBriefFields.Add(name);
        }
        void AddIfAny(string name, IReadOnlyList<string>? values)
        {
            if (values is { Count: > 0 }) populatedBriefFields.Add(name);
        }
        AddIfPresent("segment", brief.Segment);
        AddIfAny("details", brief.Details);
        AddIfPresent("notes", brief.Notes);
        AddIfPresent("angle", brief.Angle);
        AddIfPresent("primaryIntent", brief.PrimaryIntent);
        AddIfPresent("secondaryIntent", brief.SecondaryIntent);
        AddIfPresent("buyingStage", brief.BuyingStage);
        AddIfPresent("toneOfVoice", brief.ToneOfVoice);
        AddIfAny("eeatSignals", brief.EeatSignals);
        AddIfPresent("lengthBand", brief.LengthBand);

        var paaQuestions = new HashSet<string>(
            (brief.PaaQuestions ?? []).Select(q => q.Trim()), StringComparer.OrdinalIgnoreCase);

        // Redacted exactly as BuildCompetitorHeadingBlock shows them, so a "competitor:<heading>" tag
        // written from the shown text matches here.
        var competitorNames = CompetitorNamesOf(competitorAnalyses);
        var competitorHeadings = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var page in competitorAnalyses)
        {
            var flat = new List<(string Text, int Level)>();
            FlattenCompetitorHeadings(page.Headings, flat);
            foreach (var h in flat)
                competitorHeadings.Add(GccCompetitorNames.Redact(h.Text, competitorNames));
        }

        var siteSubtopics = new HashSet<string>(
            GccMustMention.Subtopics(mustMentionBlock), StringComparer.OrdinalIgnoreCase);

        // What the Library actually retrieved. Four identifiers per passage, because a heading may
        // legitimately be about the partner, about the section the passage sat under, or about the
        // page -- and the model should not have to guess which spelling the guard will accept.
        //
        // The partner name comes from GccRequiredToolMentions rather than from the host, because a
        // host cannot know that "zoneandco" is written "Zone & Co". The brief's own tool rows decide
        // the spelling, which is the same precedence the required-mentions block and the retrieved
        // chunk labels already use -- so a heading tagged with the name the prompt asked for is the
        // name the guard licenses.
        var retrievedEvidence = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var retrievedResearch = GccResearchFetchService.Deserialize(create.ResearchJson);
        if (retrievedResearch?.Quoteables is { Count: > 0 } quoteables)
        {
            // partnerUrls as well as the brief, which GccGroundingResolver:219 already passes when
            // it labels retrieved chunks with the same lookup. Omitting them here licensed a
            // narrower set of partner spellings than the prompt uses: a partner declared on the
            // project but absent from the brief's tool rows was labelled on its chunks and then
            // refused when a heading cited it -- "evidence:Lightyear does not resolve to any
            // available source" (2026-10-01).
            var toolNames = GccRequiredToolMentions.AnchorLookup(create.BriefJson, partnerUrls);
            foreach (var page in quoteables)
            {
                if (!string.IsNullOrWhiteSpace(page.SectionTitle))
                    retrievedEvidence.Add(page.SectionTitle.Trim());
                if (!string.IsNullOrWhiteSpace(page.Title))
                    retrievedEvidence.Add(page.Title.Trim());

                var host = HostOfQuoteable(page.Url);
                if (host.Length == 0) continue;
                retrievedEvidence.Add(host);
                if (toolNames.TryGetValue(host, out var partnerName) && partnerName.Length > 0)
                    retrievedEvidence.Add(partnerName);
            }
        }

        return new GccHeadingProvenanceEvidence(
            populatedBriefFields, paaQuestions, competitorHeadings, siteSubtopics, retrievedEvidence);
    }

    /// <summary>
    /// The registrable host of a quoteable's URL, lowercased and without a leading "www.". Empty
    /// when the value is not an absolute http(s) URL, which is the only form a retrieved or fetched
    /// passage carries.
    /// </summary>
    /// <summary>
    /// The registrable host of a quoteable's URL. Delegates, rather than repeating the rule: this was a
    /// second copy of <see cref="GccRequiredToolMentions.HostKeyOf"/>, and a page bucketed by a key that
    /// drifts from the one the partner lookup was built with belongs to no partner.
    /// </summary>
    private static string HostOfQuoteable(string? url) => GccRequiredToolMentions.HostKeyOf(url);

    private sealed record SectionImagePrompt(string Section, string Prompt);
    private sealed record SectionImagePromptsResponse(List<SectionImagePrompt>? Prompts);

    /// <summary>
    /// Generates one image prompt per top-level section (plus a hero for the lede) and merges
    /// them into the document's own <see cref="Section.ImagePrompt"/> fields, returning the
    /// updated body JSON. Called only when the operator ticked "Also write image prompts": it is an
    /// extra paid call, and for a long time it ran on every page whether or not anyone read the
    /// result. Each prompt is the model's scene for that section's own text, with the palette and
    /// lighting appended by <see cref="GccImageStyle.Complete"/>.
    /// </summary>
    /// <param name="audienceLines">The Brief's audience lines (<see cref="BriefAudienceLines"/>), or
    /// null when the Brief gives none; a picture is not told an audience it was not given.</param>
    public async Task<string> GenerateSectionImagePromptsAsync(
        string contentType,
        string title,
        string body,
        SiteSectionContextDto? section,
        ContentGeneratorProvider provider,
        CancellationToken ct,
        string? audienceLines = null)
    {
        var llm = GetLlm(provider);
        var document = JsonSerializer.Deserialize<ContentDocument>(body, CwDocumentJson)
            ?? throw new InvalidOperationException("Could not read the generated body to write image prompts for it.");
        var sections = document.Sections;

        if (sections.Count == 0)
            throw new InvalidOperationException("No sections found in content body.");

        var system = new StringBuilder()
            .AppendLine("You write AI image-generation prompts for B2B article figures.")
            .AppendLine("CRITICAL: Return EXACTLY ONE prompt for EACH listed picture, in the exact order listed.")
            .AppendLine()
            .AppendLine(GccImageStyle.SceneRules())
            .AppendLine()
            .AppendLine("- The Hero picture is for the opening: show the whole page's problem, not one section's point.")
            .AppendLine()
            .AppendLine("Respond with ONLY a single valid JSON object:")
            .AppendLine("{\"prompts\": [{\"section\": string, \"prompt\": string}]}")
            .ToString();

        var user = new StringBuilder()
            .AppendLine($"Article title: {title}")
            .AppendLine($"Content type: {contentType}");
        if (!string.IsNullOrWhiteSpace(audienceLines))
            user.AppendLine(audienceLines);
        user.AppendLine()
            .AppendLine("Pictures requiring a prompt:")
            .AppendLine($"- Hero. Opening text: {ImagePromptExcerpt(ContentDocumentText.ParagraphTexts(document.Lede))}");
        for (int i = 0; i < sections.Count; i++)
        {
            var covers = sections[i].Children.Count == 0
                ? string.Empty
                : $" Covers: {string.Join("; ", sections[i].Children.Select(c => c.Heading))}.";
            user.AppendLine(
                $"- Section {i + 1}: {sections[i].Heading}. Text: "
                + $"{ImagePromptExcerpt(ContentDocumentText.ParagraphTexts(sections[i]))}{covers}");
        }

        var request = new ChatCompletionRequest(
            Messages: [new ChatMessage(ChatRole.System, system), new ChatMessage(ChatRole.User, user.ToString())],
            Temperature: 0.7,
            // Eleven scenes of up to 130 words and their JSON do not fit in 2048 tokens.
            MaxOutputTokens: 8192,
            // Utility: image prompts, short, no prose a reader reads (ProviderModels).
            TaskClass: LlmTaskClass.Utility);

        var result = await llm.CompleteAsync(request, ct);

        var parsed = LlmResponseJsonParser.Parse<SectionImagePromptsResponse>(
            result.Content ?? string.Empty,
            $"the {contentType} page",
            "set of section image prompts",
            static r => r.Prompts is { Count: > 0 } ? null : "the reply carried no prompts");
        var prompts = parsed.Prompts ?? [];

        // One per section is the whole contract -- the system prompt says "EXACTLY ONE prompt for
        // EACH listed section" and they are assigned positionally below. A short list used to be
        // absorbed by the bounds check on that assignment: ask for six, get one, and the hero kept
        // its prompt while five H2s silently kept none, with a paid call behind it and nothing
        // reported. Same shape as the extraction swallow that hid a total outage for two hours.
        //
        // Expected is the listed sections plus the hero at index 0.
        var expectedPrompts = sections.Count + 1;
        if (prompts.Count < expectedPrompts)
            throw LlmResponseJsonParser.UnusableReply(
                $"Image prompts for {contentType}: expected {expectedPrompts} (one hero plus one per "
                + $"H2), received {prompts.Count}. Not attaching a partial set.");

        // Positional, matching how the request was built: index 0 is always "Hero" (the lede),
        // index 1.. line up with the document's top-level sections one for one -- the system prompt
        // requires "EXACTLY ONE prompt for EACH listed picture, in the exact order listed", so
        // trusting position over re-matching by name text is the reliable read. Every scene is
        // checked and completed before any is attached: one outside the band refuses the set.
        var lede = document.Lede with { ImagePrompt = GccImageStyle.Complete(prompts[0].Prompt, "the hero") };

        var updatedSections = new List<Section>(sections.Count);
        for (var i = 0; i < sections.Count; i++)
        {
            var prompt = GccImageStyle.Complete(prompts[i + 1].Prompt, $"the section '{sections[i].Heading}'");
            updatedSections.Add(sections[i] with { ImagePrompt = prompt });
        }

        var updated = document with { Lede = lede, Sections = updatedSections };
        return JsonSerializer.Serialize(updated, CwDocumentJson);
    }

    /// <summary>
    /// A section's text for the image-prompt request, clipped at a word so the request stays small
    /// and the model is shown what the section says, not the whole page again.
    /// </summary>
    private static string ImagePromptExcerpt(IEnumerable<string> paragraphs)
    {
        const int max = 500;
        var text = string.Join(" ", paragraphs).Trim();
        if (text.Length <= max) return text;
        var cut = text.LastIndexOf(' ', max);
        return text[..(cut > 0 ? cut : max)].TrimEnd();
    }
}
