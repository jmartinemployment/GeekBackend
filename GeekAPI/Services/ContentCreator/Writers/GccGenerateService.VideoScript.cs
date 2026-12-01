using System.Text;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.ContentWriterV3;
using GeekApplication.Models.ContentCreator;

namespace GeekAPI.Services.ContentCreator;

// "Video script": written from one page of the project and from the research behind it, in one request,
// sized the way every request that carries research is (RequestThatFitsAsync). A part of the one
// GccGenerateService, like the Pillar's and the deck's files.
public partial class GccGenerateService
{
    /// <summary>
    /// A video script from one page (<see cref="GccVideoScript"/>), as the body a piece is saved with:
    /// <c>{ title, hook, length, shape, onCamera, scenes, caption, target, words, seconds, warnings }</c>.
    /// </summary>
    /// <param name="create">The create with what the searches returned merged into its research.</param>
    /// <param name="targetUrl">The page's address as the site's crawl has it, or null when it does not.</param>
    /// <param name="researchWarnings">What the searches said of themselves, saved with the script.</param>
    public async Task<string> RepurposeVideoScriptAsync(
        GccCreateDto create,
        GccRepurposeSource source,
        SiteSectionContextDto? section,
        ContentGeneratorProvider provider,
        GccVideoScriptOptions options,
        string? targetUrl,
        IReadOnlyList<string> researchWarnings,
        CancellationToken ct)
    {
        var llm = GetLlm(provider);
        var partnerUrls = await PartnerUrlsForAsync(create, ct);
        var partnerTools = await PartnerToolsAsync(create, ct);
        var research = GccVideoScript.ResearchFor(create, source, partnerUrls, OperatorsOwnWords(create), options.Research);
        var narrowed = research.Create;
        var deserialized = GccResearchFetchService.Deserialize(narrowed.ResearchJson);

        // All of it, or with what gives way left out: the partner passages, what the publisher states on
        // their own site, and the competitor pages, read for difference.
        string EvidenceWith(GccRequestCarries carries)
        {
            var evidence = WithPublisherPositions(BuildResearchBlock(narrowed, carries.Passages), narrowed, partnerTools.Unlisted);
            var competitors = BuildCompetitorResearchBlock(narrowed, carries.EveryCompetitorPage);
            return competitors.Length == 0 ? evidence
                : evidence.Length == 0 ? competitors
                : $"{evidence}{Environment.NewLine}{competitors}";
        }

        var foreignAmounts = GccCurrencyGrammar.ForeignAmountsInstruction(EvidenceWith(GccRequestCarries.Everything));
        var system = GccVideoScript.System(_company.PublisherName, options);
        var schema = GccVideoScript.Schema(research.Names);

        ChatCompletionRequest RequestWith(GccRequestCarries carries)
        {
            var user = new StringBuilder()
                .AppendLine($"Topic: {create.Topic}\nNotes: {create.Notes}")
                .AppendLine()
                .AppendLine(BuildAudience(create, section));
            if (ShortFormFraming(create) is { } framing) user.AppendLine().AppendLine(framing);
            user.AppendLine().AppendLine(GccVideoScript.SourceBlock(source));
            if (WithForeignAmountsNamed(EvidenceWith(carries), foreignAmounts) is { Length: > 0 } evidence)
                user.AppendLine().AppendLine(evidence);
            user.AppendLine().AppendLine(GccVideoScript.SourcesBlock(research.Names));

            return new ChatCompletionRequest(
                Messages: [new ChatMessage(ChatRole.System, system), new ChatMessage(ChatRole.User, user.ToString())],
                Temperature: 0.65,
                MaxOutputTokens: GccVideoScript.ReplyTokens(options.Length),
                JsonSchemaName: GccVideoScript.SchemaName,
                JsonSchema: schema);
        }

        var result = await llm.CompleteAsync(
            await RequestThatFitsAsync(
                llm,
                new GccResearchPerRequest(GccPageResearch.PagesOf(deserialized), partnerUrls),
                labels: [],
                GccVideoScript.Label,
                call: 0,
                of: 1,
                RequestWith,
                CompetitorPagesThatGiveWay(narrowed)),
            ct);

        var reply = GccVideoScript.Read(result.Content, research.Names);
        if (GccVideoScript.EmDashesIn(reply) is > 0 and var removed)
            await GccRunLog.RecordIfAnyAsync("em-dash", new { label = "the video script", removed });

        var script = GccVideoScript.Build(
            reply, options,
            new GccVideoScript.Target(TargetNameOf(source), targetUrl),
            GccLinkedInDocument.SiteAddress(_company),
            [.. researchWarnings, .. research.Warnings]);
        if (GccVideoScript.Refusal(script, research.Evidence) is { } refusal) throw new InvalidOperationException(refusal);

        script = script with
        {
            Warnings =
            [
                .. script.Warnings,
                .. GccVideoScript.Warnings(
                    script, research.Evidence, GccCompetitorNames.FromUrls((deserialized?.CompetitorQuoteables ?? []).Select(page => page.Url))),
            ],
        };
        await GccRunLog.RecordIfAnyAsync("video-script", new
        {
            page = source.Name,
            words = script.Words,
            seconds = script.Seconds,
            scenes = script.Scenes.Count,
            sources = research.Names,
            target = script.Target.Url,
        });

        return JsonSerializer.Serialize(script, JsonOpts);
    }

    /// <summary>What the page is called where the target is listed: "Cometly, tool page".</summary>
    private static string TargetNameOf(GccRepurposeSource source) =>
        GccGenerationCoordinator.WritesToolPages(source.Type)
            ? $"{source.Name}, tool page"
            : $"{source.Title}, {GccGenerationCoordinator.LettersOf(source.Type)}";
}
