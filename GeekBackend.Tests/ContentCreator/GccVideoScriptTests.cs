using System.Net;
using System.Text;
using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.ContentTypes;
using GeekAPI.Services.GeekCrawler;
using GeekAPI.Services.Workflow.Domain.Enums;
using GeekAPI.Services.Workflow.Providers;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentWriterV3;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.GeekCrawler;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace GeekBackend.Tests.ContentCreator;

/// <summary>
/// "Video script": a short piece written from a page and from the research behind it, whose every scene
/// names what it is from, and whose target is the page's own address as the site's crawl has it.
/// </summary>
public sealed class GccVideoScriptTests
{
    private const string VideoScript = "video-script";
    private const string PageAddress = "https://geekatyourspot.com/tools/marketing/ad-spend-optimization/ai-precision-lead-acquisition/partner-widget";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly Guid ProjectId = BriefFieldReachTests.ProjectId;
    private static readonly Guid SiteRun = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid PartnerRun = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid SecondRun = Guid.Parse("55555555-5555-5555-5555-555555555555");
    private static readonly Guid RivalRun = Guid.Parse("66666666-6666-6666-6666-666666666666");

    private const string PartnerPassage = "Partner matches every bank line to its ledger entry and saves 12 hours a close.";
    private const string SecondPassage = "Second routes each reconciliation to the reviewer who owns that account.";
    private const string RivalPassage = "Rival closes the books in 3 days.";

    private static readonly GccRepurposeSource Pillar = new(
        Guid.NewGuid(), "pillar", "Month end close", "A Month End Close That Ends",
        "The close runs late. Teams that match as they go cut the close by 60%.");

    // ---- the type ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("video-script", true)]
    [InlineData("videoScript", true)]
    [InlineData(" Video Script ", true)]
    [InlineData("video", false)]
    [InlineData(null, false)]
    public void The_type_is_read_in_one_place_however_it_is_spelled(string? type, bool isAScripts)
    {
        Assert.Equal(isAScripts, GccVideoScript.IsType(type));
        Assert.Equal(isAScripts, GccRepurpose.IsShortType(type));
    }

    [Fact]
    public void It_is_a_short_piece_the_runs_accept_and_it_is_named_as_one_in_a_refusal()
    {
        Assert.False(GccGenerateService.IsContentTypeDisabledPendingImplementation(VideoScript));
        Assert.Null(GccGenerationCoordinator.ValidateRequestedTypes([VideoScript]));
        Assert.Null(GccRepurpose.TypesRefusal([VideoScript]));
        Assert.Equal("video script", GccRepurpose.PieceOf(VideoScript));
        Assert.Equal(VideoScript, GccChannelTypes.VideoScript);
    }

    /// <summary>The one short piece that reads the research: searched for exactly what a pillar is.</summary>
    [Fact]
    public void It_is_searched_for_what_a_pillar_is_and_no_other_short_piece_is_searched_for()
    {
        Assert.Equal(GccGroundingResolver.RetrieveFor("pillar"), GccGroundingResolver.RetrieveFor(VideoScript));
        Assert.Empty(GccGroundingResolver.RequiredFor(VideoScript));
        Assert.Empty(GccGroundingResolver.RetrieveFor("social"));
        Assert.Empty(GccGroundingResolver.RetrieveFor("email-cold-outreach"));
    }

    // ---- the script --------------------------------------------------------------------------------

    [Fact]
    public void Each_scene_is_timed_from_the_words_before_it_and_the_closing_scene_is_codes()
    {
        var script = GccVideoScript.Build(
            new GccVideoScript.Reply(
                "Who called because of it?",
                [
                    new("Which of your ads brought you a customer this week?", "Which ad worked?", "Me, close", "The page"),
                    new("Most small businesses can't say. The dashboard shows clicks. It doesn't show who called.", "Clicks are not customers", "A dashboard", "cometly.com"),
                ],
                new("Read how it works.", "Closing card"),
                "Not sure which ads work? Read how to find out:"),
            GccVideoScriptOptions.ContentCreator,
            new("Cometly, tool page", PageAddress), "geekatyourspot.com", []);

        Assert.Equal([0, 4, 10], script.Scenes.Select(scene => scene.StartSeconds));
        Assert.Equal(script.Scenes[0].Say, script.Hook);
        Assert.Equal(28, script.Words);
        Assert.Equal(12, script.Seconds);
        Assert.Equal(("short", "tall", "me"), (script.Length, script.Shape, script.OnCamera));

        // The last scene: the writer's words, the site's name on the screen, from the target.
        var closing = script.Scenes[^1];
        Assert.Equal(("Read how it works.", "geekatyourspot.com", "Target"), (closing.Say, closing.OnScreen, closing.From));
        Assert.Equal(PageAddress, script.Target.Url);
    }

    [Fact]
    public void No_part_of_a_script_is_saved_with_an_em_dash()
    {
        var reply = new GccVideoScript.Reply(
            "Ads — and calls", [new("You pay — and wait.", "Pay — wait", "Me — close", "The page")], new("Read — it.", "A — card"), "See — this:");

        Assert.Equal(7, GccVideoScript.EmDashesIn(reply));
        var saved = JsonSerializer.Serialize(
            GccVideoScript.Build(reply, GccVideoScriptOptions.ContentCreator, new("A, pillar", null), "geekatyourspot.com", []), Web);
        Assert.DoesNotContain("—", saved, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u2014", saved, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"title":"","scenes":[{"say":"a","onScreen":"b","show":"c","from":"The page"}],"closing":{"say":"d","show":"e"},"caption":"f"}""", "no title")]
    [InlineData("""{"title":"t","scenes":[],"closing":{"say":"d","show":"e"},"caption":"f"}""", "no scenes")]
    [InlineData("""{"title":"t","scenes":[{"say":" ","onScreen":"b","show":"c","from":"The page"}],"closing":{"say":"d","show":"e"},"caption":"f"}""", "scene 1 carried nothing to say")]
    [InlineData("""{"title":"t","scenes":[{"say":"a","onScreen":"b","show":"c","from":"rival.test"}],"closing":{"say":"d","show":"e"},"caption":"f"}""", "rival.test")]
    [InlineData("""{"title":"t","scenes":[{"say":"a","onScreen":"b","show":"c","from":"The page"}],"closing":{"say":"","show":"e"},"caption":"f"}""", "no closing words")]
    [InlineData("""{"title":"t","scenes":[{"say":"a","onScreen":"b","show":"c","from":"The page"}],"closing":{"say":"d","show":"e"},"caption":""}""", "no caption")]
    [InlineData("not json at all", "video script")]
    public void A_reply_that_is_missing_a_part_or_names_a_source_it_was_not_given_is_refused(string reply, string why)
    {
        var refused = Assert.ThrowsAny<Exception>(() => GccVideoScript.Read(reply, ["The page", "The Brief"]));
        Assert.Contains(why, refused.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_reply_format_lets_a_scene_be_from_a_named_source_and_nothing_else()
    {
        using var schema = JsonDocument.Parse(GccVideoScript.Schema(["The page", "cometly.com"]));
        var scene = schema.RootElement.GetProperty("properties").GetProperty("scenes").GetProperty("items");
        Assert.Equal(
            ["The page", "cometly.com"],
            scene.GetProperty("properties").GetProperty("from").GetProperty("enum").EnumerateArray().Select(e => e.GetString()));
        Assert.False(scene.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(
            ["title", "scenes", "closing", "caption"],
            schema.RootElement.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void A_figure_nothing_states_refuses_the_script_and_so_does_an_address_of_the_writers_own()
    {
        var evidence = new Dictionary<string, string> { ["The page"] = "It cuts the close by 60%.", ["The Brief"] = "Done in 3 days." };

        Assert.Null(GccVideoScript.Refusal(Script("The close drops 60%.", "The page"), evidence));
        Assert.Null(GccVideoScript.Refusal(Script("It takes 3 days.", "The page"), evidence));
        var figure = GccVideoScript.Refusal(Script("The close drops 75%.", "The page"), evidence);
        Assert.StartsWith("Refused: the video script states a figure found in neither", figure);
        Assert.Contains("75%", figure);
        Assert.Contains("www.example.com", GccVideoScript.Refusal(Script("Go to www.example.com now.", "The page"), evidence));
    }

    [Fact]
    public void A_figure_under_the_wrong_source_is_saved_with_a_line_that_says_so()
    {
        var evidence = new Dictionary<string, string>
        {
            ["The page"] = "It cuts the close by 60%.", ["The Brief"] = "Done in 3 days.", ["partner.test"] = "Saves 12 hours.",
        };

        Assert.Empty(GccVideoScript.Warnings(Script("The close drops 60%.", "The page"), evidence, []));
        // The operator's own figure is licensed wherever it is said.
        Assert.Empty(GccVideoScript.Warnings(Script("It takes 3 days.", "partner.test"), evidence, []));
        Assert.Equal(
            "Scene 1 says it is from partner.test, which does not state 60%. Check where it comes from.",
            Assert.Single(GccVideoScript.Warnings(Script("The close drops 60%.", "partner.test"), evidence, [])));
    }

    [Fact]
    public void A_script_that_runs_long_or_has_no_target_or_names_a_competitor_says_so()
    {
        var evidence = new Dictionary<string, string> { ["The page"] = "words" };
        var long1 = Script(string.Join(' ', Enumerable.Repeat("word", 200)), "The page");
        Assert.Contains(GccVideoScript.Warnings(long1, evidence, []), line => line.Contains("and a short one is up to 60", StringComparison.Ordinal));

        var unpublished = Script("A plain line.", "The page") with { Target = new("A Guide, pillar", null) };
        Assert.Contains(GccVideoScript.Warnings(unpublished, evidence, []), line => line.Contains("has no target address", StringComparison.Ordinal));

        Assert.Contains(
            GccVideoScript.Warnings(Script("Better than Rivalware.", "The page"), evidence, ["Rivalware"]),
            line => line.Contains("names one of the project's competitors", StringComparison.Ordinal));
    }

    // ---- where the page is published ---------------------------------------------------------------

    [Fact]
    public async Task A_tool_pages_address_is_the_one_the_crawl_holds_and_not_the_one_worked_out() =>
        Assert.Equal(PageAddress, await AddressOfAsync(
            new GccRepurposeSource(Guid.NewGuid(), "tool", "Partner Widget", "Partner Widget: Ad Spend", "text"),
            Page(PageAddress), Page("https://geekatyourspot.com/tools/marketing/ad-spend-optimization"), Page("https://geekatyourspot.com/blog/partner-widget")));

    [Fact]
    public async Task Two_pages_that_could_be_the_one_are_no_answer() =>
        Assert.Null(await AddressOfAsync(
            new GccRepurposeSource(Guid.NewGuid(), "tool", "Dext", "Dext", "text"),
            Page("https://geekatyourspot.com/tools/accounting/accounts-payable/dext"),
            Page("https://geekatyourspot.com/tools/accounting/expense-management/dext")));

    [Fact]
    public async Task A_pillar_is_found_by_its_own_heading_and_a_page_that_failed_to_load_is_not_the_one()
    {
        Assert.Equal("https://geekatyourspot.com/use-cases/accounting/month-end", await AddressOfAsync(
            Pillar,
            Page("https://geekatyourspot.com/use-cases/accounting/month-end", "A Month End Close That Ends"),
            Page("https://geekatyourspot.com/use-cases/accounting", "Accounting")));
        Assert.Null(await AddressOfAsync(
            Pillar, Page("https://geekatyourspot.com/use-cases/accounting/month-end", "A Month End Close That Ends") with { StatusCode = 404 }));
        Assert.Null(await AddressOfAsync(Pillar));
    }

    // ---- a whole run -------------------------------------------------------------------------------

    [Fact]
    public async Task A_script_from_a_pillar_reads_the_page_and_every_partners_research_and_is_saved_under_the_page()
    {
        var model = new Writer(names => Reply("The close drops 60%.", "The page", "Partner saves 12 hours a close.", "partner.test"));
        var repository = new PagesRepository();

        var result = await RunAsync(model, repository, Pillar, Page("https://geekatyourspot.com/use-cases/accounting/month-end", Pillar.Title));

        // One request, with the page, both partners' passages and the competitor's, and no address of the target.
        var asked = Assert.Single(model.Requests);
        var text = string.Join('\n', asked.Messages.Select(message => message.Content));
        Assert.Contains(Pillar.Text, text, StringComparison.Ordinal);
        Assert.Contains(PartnerPassage, text, StringComparison.Ordinal);
        Assert.Contains(SecondPassage, text, StringComparison.Ordinal);
        Assert.Contains("COMPETITOR RESEARCH", text, StringComparison.Ordinal);
        Assert.DoesNotContain("month-end", text, StringComparison.Ordinal);
        Assert.Equal(GccVideoScript.SchemaName, asked.JsonSchemaName);

        // The research block has a page name every tool it carries. A script is told it need not.
        Assert.Contains("Rule 5 of the research above is for a page.", text, StringComparison.Ordinal);
        Assert.Contains("5. A tool named by a Target Entity Match line", text, StringComparison.Ordinal);

        // A competitor is read and is never a source.
        Assert.Contains("- partner.test:", text, StringComparison.Ordinal);
        Assert.Contains("- second.test:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("- rival.test", text, StringComparison.Ordinal);

        var piece = Assert.Single(Assert.Single(repository.Saves).Pieces);
        Assert.Equal((VideoScript, Pillar.Name, Pillar.PageId), (piece.Type, piece.Name, piece.ParentPageId!.Value));
        using var body = JsonDocument.Parse(piece.BodyDocumentJson);
        var root = body.RootElement;
        Assert.Equal("The close drops 60%.", root.GetProperty("hook").GetString());
        Assert.Equal(["The page", "partner.test", "Target"], root.GetProperty("scenes").EnumerateArray().Select(s => s.GetProperty("from").GetString()));
        Assert.Equal("https://geekatyourspot.com/use-cases/accounting/month-end", root.GetProperty("target").GetProperty("url").GetString());
        Assert.Equal("geekatyourspot.com", root.GetProperty("scenes").EnumerateArray().Last().GetProperty("onScreen").GetString());

        using var recorded = JsonDocument.Parse(JsonSerializer.Serialize(result, Web));
        Assert.Equal(0, recorded.RootElement.GetProperty("refusals").GetArrayLength());
    }

    [Fact]
    public async Task A_script_from_a_tool_page_reads_that_partners_research_and_no_other_partners()
    {
        var model = new Writer(names => Reply("Partner saves 12 hours a close.", "partner.test", "Start there.", "The page"));
        var toolPage = new GccRepurposeSource(Guid.NewGuid(), "tool", ProductName(), "Partner: Close", "Partner matches bank lines.");

        await RunAsync(model, new PagesRepository(), toolPage, Page($"https://geekatyourspot.com/tools/accounting/{GccGenerateService.ToolSlug(ProductName())}"));

        var text = string.Join('\n', Assert.Single(model.Requests).Messages.Select(message => message.Content));
        Assert.Contains(PartnerPassage, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SecondPassage, text, StringComparison.Ordinal);
        Assert.DoesNotContain("- second.test", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_script_reads_only_the_sites_a_person_left_ticked()
    {
        var model = new Writer(names => Reply("Start with the page.", "The page", "Start there.", "The page"));

        await RunAsync(
            model, new PagesRepository(), Pillar, Page("https://geekatyourspot.com/use-cases/a", Pillar.Title),
            options: GccVideoScriptOptions.ContentCreator with { Research = ["https://www.second.test/"] });

        var text = string.Join('\n', Assert.Single(model.Requests).Messages.Select(message => message.Content));
        Assert.Contains(SecondPassage, text, StringComparison.Ordinal);
        Assert.Contains("- second.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain(PartnerPassage, text, StringComparison.Ordinal);
        Assert.DoesNotContain("- partner.test", text, StringComparison.Ordinal);
        Assert.DoesNotContain(RivalPassage, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_nothing_ticked_a_script_is_written_from_the_page_and_the_brief()
    {
        var model = new Writer(names => Reply("Start with the page.", "The page", "Start there.", "The page"));

        await RunAsync(
            model, new PagesRepository(), Pillar, Page("https://geekatyourspot.com/use-cases/a", Pillar.Title),
            options: GccVideoScriptOptions.ContentCreator with { Research = [] });

        var text = string.Join('\n', Assert.Single(model.Requests).Messages.Select(message => message.Content));
        Assert.Contains(Pillar.Text, text, StringComparison.Ordinal);
        Assert.DoesNotContain(PartnerPassage, text, StringComparison.Ordinal);
        Assert.DoesNotContain(SecondPassage, text, StringComparison.Ordinal);
        Assert.DoesNotContain(RivalPassage, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_figure_from_a_site_that_was_not_ticked_refuses_the_script()
    {
        var model = new Writer(names => Reply("Partner saves 12 hours a close.", "The page", "Start there.", "The page"));
        var repository = new PagesRepository();

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            model, repository, Pillar, Page("https://geekatyourspot.com/use-cases/a", Pillar.Title),
            options: GccVideoScriptOptions.ContentCreator with { Research = ["second.test"] }));

        Assert.Contains("12 hours", failed.Message, StringComparison.Ordinal);
        Assert.Empty(repository.Saves);
    }

    [Fact]
    public async Task The_length_shape_and_camera_a_person_chose_are_what_is_written_and_saved()
    {
        var model = new Writer(names => Reply("Start with the page.", "The page", "Start there.", "The page"));
        var repository = new PagesRepository();

        await RunAsync(
            model, repository, Pillar, Page("https://geekatyourspot.com/use-cases/a", Pillar.Title),
            options: new GccVideoScriptOptions(GccVideoLength.Long, GccVideoShape.Wide, GccVideoOnCamera.VoiceOnly));

        using var body = JsonDocument.Parse(Assert.Single(Assert.Single(repository.Saves).Pieces).BodyDocumentJson);
        Assert.Equal("long", body.RootElement.GetProperty("length").GetString());
        Assert.Equal("wide", body.RootElement.GetProperty("shape").GetString());
        Assert.Equal("voice", body.RootElement.GetProperty("onCamera").GetString());
    }

    [Fact]
    public void Choices_for_a_script_nobody_asked_for_are_refused()
    {
        var (options, refusal) = GccVideoScriptRequest.Read(new("short", "tall", "me"), ["social"]);

        Assert.Null(options);
        Assert.Contains("no video script was asked for", refusal, StringComparison.Ordinal);
        Assert.Equal((null, null), GccVideoScriptRequest.Read(null, ["social"]));
    }

    [Fact]
    public async Task A_competitors_figure_refuses_the_script_and_nothing_is_saved()
    {
        var model = new Writer(names => Reply("Books close in 3 days.", "The page", "Start there.", "The page"));
        var repository = new PagesRepository();

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(
            () => RunAsync(model, repository, Pillar, Page("https://geekatyourspot.com/use-cases/a", Pillar.Title)));

        Assert.Contains("3 days", failed.Message, StringComparison.Ordinal);
        Assert.Empty(repository.Saves);
    }

    [Fact]
    public async Task An_index_that_cannot_be_reached_refuses_the_script_before_the_model_is_asked()
    {
        var model = new Writer(names => Reply("a", "The page", "b", "The page"));
        var repository = new PagesRepository();

        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            model, repository, Pillar, Page("https://geekatyourspot.com/use-cases/a", Pillar.Title),
            rag: new GccCompetitorAnalysisResolverTests.FakeRag(hosts: [], query: (run, _) => new GeekCrawlerRagQueryResult { RunId = run, Pages = [] })));

        Assert.Contains("The index could not be reached", failed.Message, StringComparison.Ordinal);
        Assert.Empty(model.Requests);
        Assert.Empty(repository.Saves);
    }

    [Fact]
    public async Task A_page_the_crawl_does_not_hold_is_saved_with_no_target_and_a_warning_that_says_so()
    {
        var model = new Writer(names => Reply("The close drops 60%.", "The page", "Start there.", "The page"));
        var repository = new PagesRepository();

        var result = await RunAsync(model, repository, Pillar);

        using var body = JsonDocument.Parse(Assert.Single(Assert.Single(repository.Saves).Pieces).BodyDocumentJson);
        Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("target").GetProperty("url").ValueKind);
        using var recorded = JsonDocument.Parse(JsonSerializer.Serialize(result, Web));
        Assert.Contains(
            recorded.RootElement.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()),
            line => line!.StartsWith("video-script: ", StringComparison.Ordinal) && line.Contains("no target address", StringComparison.Ordinal));
    }

    // ---- fixtures ----------------------------------------------------------------------------------

    private static GccVideoScript.Saved Script(string say, string from) => new(
        "Title", say, "short", "tall", "me", [new(0, say, "On screen", "Me", from)], "Caption:",
        new("A, pillar", "https://geekatyourspot.com/a"),
        say.Split(' ').Length, GccVideoScript.SecondsFor(say.Split(' ').Length), []);

    private static string Reply(string first, string firstFrom, string second, string secondFrom) => JsonSerializer.Serialize(new
    {
        title = "A close that ends",
        scenes = new[]
        {
            new { say = first, onScreen = "The close", show = "Me, close", from = firstFrom },
            new { say = second, onScreen = "What changes", show = "A ledger", from = secondFrom },
        },
        closing = new { say = "Read how it works.", show = "Closing card" },
        caption = "Still closing by hand? Read this:",
    });

    private static GeekCrawlerPageDto Page(string url, string? heading = null) => new(
        Guid.NewGuid(), SiteRun, "https://geekatyourspot.com", url, url, 200, true, null, null, DateTimeOffset.UnixEpoch,
        Title: heading,
        Blocks: JsonSerializer.SerializeToElement(
            heading is null ? [] : new object[] { new { kind = "heading", level = 1, text = heading } }));

    private static Task<string?> AddressOfAsync(GccRepurposeSource source, params GeekCrawlerPageDto[] pages) =>
        Addresses(pages).OfAsync(SiteRun, source, CancellationToken.None);

    private static GccPublishedAddresses Addresses(IReadOnlyList<GeekCrawlerPageDto> pages) =>
        new(new GccCompetitorAnalysisResolverTests.FakePages(pages), Options.Create(new CompanyProfileOptions()));

    private static readonly string[] PartnerUrls = ["https://partner.test/", "https://second.test/"];

    private static string ProductName() =>
        GccRequiredToolMentions.AnchorLookup(BriefFieldReachTests.CompleteBrief, PartnerUrls)["partner.test"];

    private static Task<object> RunAsync(
        Writer model, PagesRepository repository, GccRepurposeSource source, GeekCrawlerPageDto? published = null,
        IGeekCrawlerRagClient? rag = null, GccVideoScriptOptions? options = null)
    {
        var project = new GccProjectDto(
            ProjectId, BriefFieldReachTests.CreateId, "Acme", null, null, "active", "https://geekatyourspot.com", SiteRun, null,
            [.. PartnerUrls], ["https://rival.test/"], new DateOnly(2026, 10, 10), null, null, null, null, null,
            BriefFieldReachTests.At, BriefFieldReachTests.At);
        var pages = new GccCompetitorAnalysisResolverTests.FakePages();
        var grounding = new GccGroundingResolver(
            new GccCompetitorAnalysisResolverTests.FakeProjects(project), rag ?? Index(), new GccTypedPassageReader(pages),
            new GccPublisherPositionsReader(pages, NullLogger<GccPublisherPositionsReader>.Instance),
            NullLogger<GccGroundingResolver>.Instance);
        return new GccGenerationCoordinator(
                grounding, NullLogger<GccGenerationCoordinator>.Instance, Addresses(published is null ? [] : [published]))
            .RunRepurposeAsync(
                new HttpGccRepository(
                    new HttpClient(repository) { BaseAddress = new Uri("http://repo.test/") }, NullLogger<HttpGccRepository>.Instance),
                BriefFieldReachTests.Build(
                    model, GccPartnerExtractionFakes.NeverInvoked(new BriefFieldReachTests.FakeProviderFactory(model)), project),
                BriefFieldReachTests.Create("pillar", "Month end close", BriefFieldReachTests.CompleteBrief, null, ProjectId),
                section: null,
                ContentGeneratorProvider.OpenAi,
                [VideoScript],
                source,
                CancellationToken.None,
                videoScript: options);
    }

    private static GccCompetitorAnalysisResolverTests.FakeRag Index() => new(
        hosts:
        [
            new("https://partner.test/", "partner.test", true, PartnerRun.ToString()),
            new("https://second.test/", "second.test", true, SecondRun.ToString()),
            new("https://rival.test/", "rival.test", true, RivalRun.ToString()),
        ],
        // A crawl answers as the kind of crawl it is: a rival's never as a partner's.
        query: (run, crawlType) => new GeekCrawlerRagQueryResult
        {
            RunId = run,
            Pages = (run, crawlType) switch
            {
                _ when run == PartnerRun && crawlType == CrawlTypes.Partner => [Found("https://partner.test/reconciliation", "Partner reconciliation", PartnerPassage)],
                _ when run == SecondRun && crawlType == CrawlTypes.Partner => [Found("https://second.test/review", "Second review", SecondPassage)],
                _ when run == RivalRun && crawlType == CrawlTypes.Competitors => [Found("https://rival.test/close", "Rival close", RivalPassage)],
                _ when run == SiteRun => [Found("https://geekatyourspot.com/close-guide", "Our close guide", "We published this guide to the close.")],
                _ => [],
            },
        });

    private static GccQuoteablePage Found(string url, string title, string passage) =>
        new(url, title, [new HeadingDto(2, title)], [passage], RetrievalMode: GccQuoteablePage.RetrievalModeRagChunk);

    /// <summary>The model, answering the one request a script is.</summary>
    private sealed class Writer(Func<IReadOnlyList<string>, string> reply) : IContentGenerationProvider
    {
        public List<ChatCompletionRequest> Requests { get; } = [];
        public LlmProviderType ProviderType => LlmProviderType.OpenAi;
        public string ModelFor(ChatCompletionRequest request) => "gpt-4.1";

        public Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request);
            return Task.FromResult(new ChatCompletionResult(reply([]), "test-model", null, null));
        }
    }

    /// <summary>GeekRepository, as the two routes a Repurpose run calls.</summary>
    private sealed class PagesRepository : HttpMessageHandler
    {
        public List<SaveGccGeneratedPiecesCommand> Saves { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Delete && path.EndsWith("/pieces", StringComparison.Ordinal))
                return Json(new GccPiecesDeleteResult(false, 0));
            if (request.Method != HttpMethod.Post || !path.EndsWith("/generated", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotImplemented);

            var command = JsonSerializer.Deserialize<SaveGccGeneratedPiecesCommand>(await request.Content!.ReadAsStringAsync(ct), Web)!;
            Saves.Add(command);
            return Json(GccGeneratedPiecesSaveResult.Written([.. command.Pieces.Select(piece =>
            {
                var pieceId = Guid.NewGuid();
                return new GccSavedPieceDto(
                    new GccArtifactDto(
                        pieceId, command.CreateId, ProjectId, piece.ParentPageId, piece.Type, piece.Name, "draft",
                        DateTime.UtcNow, DateTime.UtcNow, 1, DateTime.UtcNow),
                    new GccArtifactVersionDto(
                        Guid.NewGuid(), pieceId, 1, piece.BodyDocumentJson, piece.MetadataJson, 1, DateTime.UtcNow),
                    NewPage: true);
            })]));
        }

        private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(value, Web), Encoding.UTF8, "application/json"),
        };
    }
}
