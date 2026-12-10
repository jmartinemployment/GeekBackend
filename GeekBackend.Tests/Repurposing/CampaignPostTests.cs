using System.Text.Json;
using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.DailyPosts;
using GeekAPI.Services.Publishing.Metrics;
using GeekAPI.Services.Social.Graphics;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The test campaign (Jeff, 9 Dec 2026): three time slots a day, each with its own starburst callout and everything else the same; the
/// campaign drafts beside the daily drafts (migration 0131); approving a range of days; and reading back published posts' engagement
/// (migration 0132).
/// </summary>
public sealed class CampaignPostTests
{
    private const string Page = "https://geekatyourspot.com/tools/accounting/tax-compliance-regulations/ai-payroll-tax/gusto";
    private const string Sources = "Gusto runs payroll, files payroll taxes and pays teams on time. Small businesses save hours every month.";

    private static string Script(string name) => Regex.Replace(File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", name))), @"--[^\n]*", string.Empty);

    private static string Source(params string[] path) => File.ReadAllText(Path.GetFullPath(Path.Combine(
        [AppContext.BaseDirectory, "..", "..", "..", "..", .. path])));

    // ----- Slots and variants -----

    [Fact]
    public void Each_variant_has_its_slot_in_new_york_time()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(CampaignDays.TimeZone);
        var day = new DateOnly(2026, 12, 10);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero), CampaignVariants.PlannedAt(day, CampaignVariants.A, zone));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 17, 30, 0, TimeSpan.Zero), CampaignVariants.PlannedAt(day, CampaignVariants.B, zone));
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 23, 0, 0, TimeSpan.Zero), CampaignVariants.PlannedAt(day, CampaignVariants.C, zone));
        Assert.Equal(["A", "B", "C"], CampaignVariants.All);
    }

    // ----- The writer's day -----

    private static string Submitted(params string[] callouts) =>
        "{\"posts\":[" + string.Join(",", DailyPostPlaces.All.Select(p =>
            $"{{\"place\":\"{p}\",\"headline\":\"Payroll Night\",\"line\":\"Run payroll and file taxes in minutes.\",\"caption\":\"Sunday night, and payroll is still not done. You keep checking the forms twice.\\n\\nGusto files payroll taxes for small businesses, and Geek @ Your Spot sets it up for you.\"}}"))
        + "],\"callouts\":[" + string.Join(",", callouts.Select(c => $"\"{c}\"")) + "]}";

    [Fact]
    public void A_good_day_reads_with_the_landing_line_and_breaks_no_rule_with_any_callout()
    {
        var (day, refusal) = DailyPostWriter.ReadCampaign(Submitted("Still filing payroll taxes by hand?", "Dreading payroll again this Sunday?", "Ready to stop doing payroll alone?"), Page);
        Assert.Null(refusal);
        Assert.Equal(DailyPostPlaces.All, day!.Places.Select(p => p.Place));
        Assert.All(day.Places, p => Assert.EndsWith(DailyPostCopyRules.LandingBlock(Page) + DailyPostCopyRules.Closing, p.Caption, StringComparison.Ordinal));
        Assert.All(day.Places, p => Assert.Single(Regex.Matches(p.Caption, "Learn more:")));
        Assert.Empty(DailyPostWriter.CampaignProblems(day, Sources, Page, null, DailyPostKinds.Problem, "Gusto"));
    }

    [Theory]
    [InlineData("Payroll again?", "Dreading payroll again this Sunday?", "Ready to stop doing payroll alone?")]
    [InlineData("Still filing payroll taxes by hand?", "STILL FILING PAYROLL TAXES BY HAND?", "Ready to stop doing payroll alone?")]
    [InlineData("Still filing every payroll tax form by hand tonight?", "Dreading payroll again this Sunday?", "Ready to stop doing payroll alone?")]
    [InlineData("Payroll rules keep changing on you", "Dreading payroll again this Sunday?", "Ready to stop doing payroll alone?")]
    [InlineData("Payroll Taxes — Done Right", "Still Doing Payroll By Hand", "Get Your Weekends Back Now")]
    public void Callouts_are_three_to_seven_words_different_in_the_owners_voice_and_keep_the_copy_rules(string a, string b, string c)
    {
        var (day, _) = DailyPostWriter.ReadCampaign(Submitted(a, b, c), Page);
        Assert.NotEmpty(DailyPostWriter.CampaignProblems(day!, Sources, Page));
    }

    [Fact]
    public void Two_callouts_or_a_missing_place_are_refused()
    {
        var (day, _) = DailyPostWriter.ReadCampaign(Submitted("Still filing payroll taxes by hand?", "Dreading payroll again this Sunday?"), Page);
        Assert.NotEmpty(DailyPostWriter.CampaignProblems(day!, Sources, "Fix It With Gusto", Page));
        Assert.NotNull(DailyPostWriter.ReadCampaign("{\"posts\":[],\"callouts\":[]}", Page).Refusal);
        Assert.NotNull(DailyPostWriter.ReadCampaign("not json", Page).Refusal);
    }

    public static TheoryData<string> Places() => [.. DailyPostPlaces.All];

    [Theory]
    [MemberData(nameof(Places))]
    public void A_six_word_callout_fits_the_approved_graphic_at_every_place(string place)
    {
        var words = new DailyPostWords(place, "Payroll Taxes Without the Panic", "Stop Losing Sleep Over Payroll Taxes",
            "Run payroll and file taxes in minutes.", DailyPostCopyRules.WithClosing("Gusto runs payroll.\nGeek @ Your Spot sets it up.", Page));
        foreach (var tool in new[] { "GoHighLevel", "QuickBooks", "Gusto", "Melio" })
            Assert.Null(DailyPostGraphics.Refusal(words));
    }

    // ----- The request -----

    private static CampaignDayRequest Request(string kind = DailyPostKinds.Prize, string page = Page) =>
        new(kind, "AI Payroll Tax", "Gusto", page, null, Guid.NewGuid());

    [Fact]
    public void A_campaign_day_is_a_problem_or_prize_day_about_a_tool_page_on_jeffs_site()
    {
        Assert.Null(CampaignDays.Problem("test-week-1", Request()));
        Assert.NotNull(CampaignDays.Problem("Test Week", Request()));
        Assert.NotNull(CampaignDays.Problem("test-week-1", Request(DailyPostKinds.News)));
        Assert.NotNull(CampaignDays.Problem("test-week-1", Request(page: "https://gusto.com/payroll")));
        Assert.NotNull(CampaignDays.Problem("test-week-1", Request(page: "https://geekatyourspot.com/use-cases/accounting")));
        Assert.NotNull(CampaignDays.Problem("test-week-1", Request() with { Tool = "Go-HighLevel" }));
        Assert.NotNull(CampaignDays.Problem("test-week-1", Request() with { SiteProjectId = null }));
    }

    [Fact]
    public void A_tool_page_is_found_by_its_address_and_read_as_passages()
    {
        Assert.True(CampaignDays.SameAddress(Page + "/", "https://www.geekatyourspot.com/tools/accounting/tax-compliance-regulations/ai-payroll-tax/gusto"));
        Assert.False(CampaignDays.SameAddress(Page, Page.Replace("gusto", "deel", StringComparison.Ordinal)));
        var text = "Home\nTools\n" + string.Join("\n", Enumerable.Range(1, 12).Select(i => $"Sentence number {i} says what Gusto does for a small business."));
        var passages = CampaignDays.Paragraphs(text).ToList();
        Assert.NotEmpty(passages);
        Assert.All(passages, p => Assert.DoesNotContain("Home", p, StringComparison.Ordinal));
        Assert.All(passages, p => Assert.InRange(p.Length, 40, 900));
    }

    // ----- Saving and approving -----

    private static SaveCampaignDraftsCommand Day()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(CampaignDays.TimeZone);
        var day = new DateOnly(2026, 12, 10);
        return new SaveCampaignDraftsCommand("test-week-1", day, DailyPostKinds.Prize, "Gusto", "AI Payroll Tax",
            DailyPostPlaces.All.SelectMany(place => CampaignVariants.All.Select(v =>
                new NewCampaignDraft(place, v, $"Callout {v}", CampaignVariants.PlannedAt(day, v, zone), "Headline", "Caption.", Guid.NewGuid()))).ToList());
    }

    [Fact]
    public void A_campaign_day_is_held_to_its_limits()
    {
        var day = Day();
        Assert.Equal(12, day.Drafts.Count);
        Assert.Null(CampaignLimits.Problem(day));
        Assert.NotNull(CampaignLimits.Problem(day with { Drafts = [.. day.Drafts, day.Drafts[0]] }));
        Assert.NotNull(CampaignLimits.Problem(day with { Drafts = [day.Drafts[0] with { Variant = "D" }] }));
        Assert.NotNull(CampaignLimits.Problem(day with { Drafts = [day.Drafts[0] with { Platform = PostPlatforms.YouTube }] }));
        Assert.NotNull(CampaignLimits.Problem(day with { Drafts = [day.Drafts[0] with { PlannedAt = day.Drafts[0].PlannedAt.AddDays(2) }] }));
        Assert.NotNull(CampaignLimits.Problem(day with { PostKind = "ad" }));
        Assert.NotNull(CampaignLimits.Problem(day with { Tool = " " }));
    }

    [Fact]
    public void A_range_approval_is_a_week_or_a_month_at_most_and_runs_forwards()
    {
        Assert.Null(CampaignLimits.Problem(new ApproveDraftsCommand(new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 16))));
        Assert.Null(CampaignLimits.Problem(new ApproveDraftsCommand(new DateOnly(2026, 12, 10), new DateOnly(2026, 12, 10))));
        Assert.NotNull(CampaignLimits.Problem(new ApproveDraftsCommand(new DateOnly(2026, 12, 16), new DateOnly(2026, 12, 10))));
        Assert.NotNull(CampaignLimits.Problem(new ApproveDraftsCommand(new DateOnly(2026, 12, 1), new DateOnly(2027, 1, 31))));
        Assert.NotNull(CampaignLimits.Problem((ApproveDraftsCommand?)null));
    }

    [Fact]
    public void Approving_a_range_moves_only_waiting_daily_and_campaign_drafts_of_the_workspace_and_then_schedules_them()
    {
        var repository = Source("GeekRepository", "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs");
        var update = Regex.Match(repository, @"ApproveRangeAsync.*?UPDATE content_creator\.agent_run_drafts(.*?)RETURNING", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("WHERE workspace_id = @workspaceId", update, StringComparison.Ordinal);
        Assert.Contains("AND method IN ('{AgentRunDraftMethods.DailyPost}', '{AgentRunDraftMethods.CampaignPost}')", update, StringComparison.Ordinal);
        Assert.Contains("AND review_state = '{DraftReviewStates.Waiting}'", update, StringComparison.Ordinal);
        Assert.Contains("AND planned_for BETWEEN @from::date AND @to::date", update, StringComparison.Ordinal);
        var method = Regex.Match(repository, @"ApproveRangeAsync\(Guid workspaceId.*?\n    \}\n", RegexOptions.Singleline).Value;
        Assert.NotEmpty(method);
        Assert.DoesNotContain("geek_publishing", method, StringComparison.Ordinal);

        var controller = Source("GeekAPI", "Controllers", "ContentCreator", "MultiAgent", "DailyPostsController.cs");
        var route = Regex.Match(controller, @"\[HttpPost\(""drafts/approve-range""\)\](.*?)\n    \}", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("OperatorAsync(ct)", route, StringComparison.Ordinal);
        Assert.Contains("daily.ApproveRangeAsync", route, StringComparison.Ordinal);
        // Approving is scheduling (9 Dec 2026): each approved draft is then scheduled as one approved alone is.
        Assert.Contains("approvedDrafts.ScheduleAsync(workspace.Id, approved.Value!, ct)", route, StringComparison.Ordinal);
    }

    [Fact]
    public void Migration_0131_only_adds_campaign_columns_widens_two_checks_and_adds_its_own()
    {
        var script = Script("0131_campaign_drafts.sql");
        Assert.DoesNotMatch(new Regex(@"\b(DROP\s+(TABLE|COLUMN|INDEX)|DELETE\s+FROM|UPDATE\s+[\w.]+\s+SET|TRUNCATE|RENAME|ALTER\s+COLUMN)\b", RegexOptions.IgnoreCase), script);
        foreach (var column in new[] { "campaign varchar(64)", "variant varchar(1)", "callout varchar(64)", "tool varchar(64)", "use_case varchar(128)", "planned_at timestamptz" })
            Assert.Contains($"ADD COLUMN IF NOT EXISTS {column} NULL", script, StringComparison.Ordinal);
        Assert.Contains("CHECK (method IN ('repurpose', 'daily_post', 'campaign_post'))", script, StringComparison.Ordinal);
        Assert.Equal(AgentRunDraftMethods.All, ["repurpose", "daily_post", "campaign_post"]);
        Assert.Contains("ON content_creator.agent_run_drafts (workspace_id, campaign, planned_at, platform)", script, StringComparison.Ordinal);
        Assert.Contains("WHERE method = 'campaign_post'", script, StringComparison.Ordinal);
        Assert.Contains("variant IN ('A', 'B', 'C')", script, StringComparison.Ordinal);
        // The daily drafts' one-a-day index is not touched.
        Assert.DoesNotContain("ux_agent_run_drafts_daily_place", script, StringComparison.Ordinal);
        // Every constraint dropped is added again in the same script.
        foreach (Match dropped in Regex.Matches(script, @"DROP CONSTRAINT IF EXISTS (\w+)"))
            Assert.Contains($"ADD CONSTRAINT {dropped.Groups[1].Value} CHECK", script, StringComparison.Ordinal);
    }

    // ----- Engagement -----

    [Fact]
    public void Migration_0132_only_adds_the_post_metrics_table()
    {
        var script = Script("0132_post_metrics.sql");
        Assert.DoesNotMatch(new Regex(@"\b(DROP|DELETE\s+FROM|UPDATE\s+[\w.]+\s+SET|TRUNCATE|RENAME|ALTER\s+TABLE)\b", RegexOptions.IgnoreCase), script);
        Assert.Contains("CREATE TABLE IF NOT EXISTS geek_publishing.post_metrics (", script, StringComparison.Ordinal);
        Assert.Contains("REFERENCES geek_publishing.posts (id) ON DELETE CASCADE", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Meta_is_asked_the_counts_each_post_has_and_a_missing_count_stays_null()
    {
        Assert.Equal("like_count,comments_count", PostMetricsPull.FieldsFor(PostPlatforms.Instagram, "1789"));
        Assert.EndsWith(",shares", PostMetricsPull.FieldsFor(PostPlatforms.Facebook, "123_456"), StringComparison.Ordinal);
        Assert.DoesNotContain("shares", PostMetricsPull.FieldsFor(PostPlatforms.Facebook, "456"), StringComparison.Ordinal);

        var facebook = JsonDocument.Parse("""{"id":"123_456","reactions":{"data":[],"summary":{"total_count":12}},"comments":{"data":[],"summary":{"total_count":3}},"shares":{"count":2}}""").RootElement;
        Assert.Equal((12, 3, 2), PostMetricsPull.CountsOf(PostPlatforms.Facebook, facebook));
        var photo = JsonDocument.Parse("""{"id":"456","reactions":{"summary":{"total_count":5}}}""").RootElement;
        Assert.Equal((5, (int?)null, (int?)null), PostMetricsPull.CountsOf(PostPlatforms.Facebook, photo));
        var instagram = JsonDocument.Parse("""{"id":"1789","like_count":40,"comments_count":6}""").RootElement;
        Assert.Equal((40, 6, (int?)null), PostMetricsPull.CountsOf(PostPlatforms.Instagram, instagram));
    }

    [Fact]
    public void The_metrics_row_becomes_a_model_with_the_same_fields()
    {
        static IEnumerable<string> Names(Type type) => type.GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal);
        var row = typeof(GeekRepository.Repositories.Publishing.PostMetricsRepository).GetNestedType("MetricsRow", System.Reflection.BindingFlags.NonPublic)!;
        Assert.Equal(Names(typeof(PostMetrics)), Names(row));
        var constant = (string)typeof(GeekRepository.Repositories.Publishing.PostMetricsRepository)
            .GetField("Columns", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        var columns = Regex.Matches(constant, @"AS (\w+)").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal);
        Assert.Equal(Names(row), columns);
    }

    // ----- Jeff's page about the tool -----

    [Fact]
    public async Task A_tool_page_is_read_by_its_address_from_the_site_crawl_that_holds_it()
    {
        var pageId = Guid.NewGuid();
        var tool = "https://geekatyourspot.com/use-cases/ad-spend-optimization";
        GeekAPI.HttpClients.GeekCrawlerPageDto Listed(string url, Guid id) =>
            new(id, GeekBackend.Tests.Social.SitePagesTests.ThisMorning, "https://geekatyourspot.com", url, url, 200, true, null, null, DateTimeOffset.UtcNow, "Page");
        var library = new GeekBackend.Tests.ContentCreator.GccCompetitorAnalysisResolverTests.FakeRag(pageText: (id, run) =>
            id == pageId.ToString("D") && run == GeekBackend.Tests.Social.SitePagesTests.ThisMorning.ToString("D")
                ? new GeekAPI.Services.GeekCrawler.GeekCrawlerRagPageText { PageId = id, RunId = run, Url = tool, Title = "Ad Spend Optimization", Text = "Ad spend goes where the leads are." }
                : null);
        var pages = new GeekBackend.Tests.ContentCreator.GccCompetitorAnalysisResolverTests.FakePages([Listed("https://geekatyourspot.com/about", Guid.NewGuid()), Listed(tool, pageId)]);
        var sitePages = GeekBackend.Tests.Social.SitePagesTests.Over(library: library);
        var over = new GeekAPI.Services.Social.Content.SitePages(
            new GeekBackend.Tests.Social.SitePagesTests.OneProject(GeekBackend.Tests.Social.SitePagesTests.Jeff, GeekBackend.Tests.Social.SitePagesTests.Project),
            new GeekBackend.Tests.Social.SitePagesTests.NewestIsThisMorning(), pages, library);
        var viewer = GeekAPI.Services.ContentCreator.MultiAgent.RepurposingRagAccess.ViewerOf(GeekBackend.Tests.Social.SitePagesTests.Jeff, isOperator: true);

        var read = await over.ReadAddressAsync(viewer, GeekBackend.Tests.Social.SitePagesTests.Project, tool + "/", 12, default);
        Assert.True(read.IsSuccess, read.Error);
        Assert.Equal(GeekBackend.Tests.Social.SitePagesTests.ThisMorning, read.Value.RunId);
        Assert.Equal("Ad spend goes where the leads are.", read.Value.Page.Text);

        var missing = await over.ReadAddressAsync(viewer, GeekBackend.Tests.Social.SitePagesTests.Project, "https://geekatyourspot.com/tools/none", 12, default);
        Assert.False(missing.IsSuccess);
        Assert.Contains(GeekBackend.Tests.Social.SitePagesTests.ThisMorning.ToString(), missing.Error, StringComparison.Ordinal);
        Assert.NotNull(sitePages);
    }

    // ----- Drawing a campaign day again -----

    [Fact]
    public void A_campaign_redraw_keeps_each_callout_line_caption_and_orange_line_and_only_draws_waiting_drafts()
    {
        var days = Source("GeekAPI", "Services", "ContentCreator", "DailyPosts", "CampaignDays.cs");
        var redraw = Regex.Match(days, @"public async Task<IReadOnlyList<\(AgentRunDraft Before, AgentRunDraft After\)>> RedrawAsync.*?\n    \}\n", RegexOptions.Singleline).Value;
        Assert.NotEmpty(redraw);
        Assert.Contains("d.ReviewState != DraftReviewStates.Waiting", redraw, StringComparison.Ordinal);
        // The link at the foot comes from the tool page the captions name, checked live.
        Assert.Contains("var address = await pageLinks.VerifiedAsync(toolPage, ct)", redraw, StringComparison.Ordinal);
        Assert.Contains("ToolPageProblem(tool, toolPage)", redraw, StringComparison.Ordinal);
        // Every word and the layout are checked by the planner before anything is drawn; nothing is drawn when a check fails.
        Assert.Contains("var (planned, problems) = PlanRedraw(chosen, request, kind, tool, toolPage, address);", redraw, StringComparison.Ordinal);
        Assert.Contains("if (problems.Count > 0) throw new DailyPostRefusal", redraw, StringComparison.Ordinal);
        Assert.Contains("graphics.StageAsync(workspace.Id, post, art, day, ct, draft.Variant)", redraw, StringComparison.Ordinal);
        var plan = Regex.Match(days, @"public static \(IReadOnlyList<CampaignRedrawn> Planned, IReadOnlyList<string> Problems\) PlanRedraw.*?\n    \}\n", RegexOptions.Singleline).Value;
        // The orange line is kept on the draft (never drawn); a caption not given stays as it is; a caption given keeps the code's landing line and closing lines.
        Assert.Contains("var orangeLine = OrangeLineOf(draft) ?? DailyPostGraphics.OrangeLine(kind, tool);", plan, StringComparison.Ordinal);
        Assert.Contains("copy?.Caption is { } words ? DailyPostCopyRules.WithClosing(words, toolPage) : draft.BodyText", plan, StringComparison.Ordinal);
        Assert.Contains("DailyPostWriter.CampaignProblems(dayWords, figureSource, toolPage, address, kind, tool)", plan, StringComparison.Ordinal);
        Assert.Contains("DailyPostGraphics.Refusal(p.Words)", plan, StringComparison.Ordinal);
        Assert.DoesNotContain("writer.", redraw, StringComparison.Ordinal);
    }

    // ----- The tool's own page, printed in full at the foot (Jeff, 10 Dec 2026: the full tool page address, not a short link) -----

    /// <summary>The test week's tools, each with its own page on Jeff's site.</summary>
    public static TheoryData<string, string> WeekTools() => new()
    {
        { "GoHighLevel", "/tools/business-operations/ai-customer-relationship-management-crm/gohighlevel" },
        { "Gusto", "/tools/accounting/tax-compliance-regulations/ai-payroll-tax/gusto" },
        { "Dapta", "/tools/business-operations/ai-receptionist/dapta" },
        { "ActiveCampaign", "/tools/marketing/marketing-automation-platforms/ai-personalized-email-campaigns/activecampaign" },
        { "Melio", "/tools/accounting/accounts-payable/ai-payment-execution/melio" },
        { "QuickBooks", "/tools/accounting/cash-flow-forecasting/ai-resource-planning/quickbooks" },
        { "BotPenguin", "/tools/business-operations/ai-chatbot/botpenguin" },
    };

    [Theory]
    [MemberData(nameof(WeekTools))]
    public void Each_tool_is_paired_with_its_own_page_printed_in_full(string tool, string path)
    {
        var page = "https://geekatyourspot.com" + path;
        Assert.Null(CampaignDays.ToolPageProblem(tool, page));
        Assert.Equal("geekatyourspot.com" + path, ToolPageLinks.PrintedOf(page));
        Assert.Equal("geekatyourspot.com" + path, ToolPageLinks.PrintedOf(page + "/"));
        // The link printed on the graphic keeps the copy rules for words on a graphic: plain text, no scheme, no www, no dash.
        Assert.Empty(DailyPostCopyRules.CheckDrawnWords("the link at the foot", ToolPageLinks.PrintedOf(page)!));
    }

    [Fact]
    public void A_page_of_another_tool_or_a_use_case_page_is_refused_for_a_tool()
    {
        Assert.NotNull(CampaignDays.ToolPageProblem("GoHighLevel", "https://geekatyourspot.com/tools/marketing/pipedrive"));
        Assert.NotNull(CampaignDays.ToolPageProblem("GoHighLevel", "https://geekatyourspot.com/use-cases/business-operations/ai-customer-relationship-management-crm"));
        Assert.NotNull(CampaignDays.ToolPageProblem("Melio", "https://geekatyourspot.com/tools/accounting/accounts-payable/ai-payment-execution/bill"));
        Assert.NotNull(CampaignDays.ToolPageProblem("Gusto", "https://gusto.com/payroll"));
        Assert.Null(CampaignDays.ToolPageProblem("Performance Max", "https://geekatyourspot.com/tools/marketing/ad-spend-optimization/ai-precision-lead-acquisition/google-performance-max"));
        Assert.Null(CampaignDays.ToolPageProblem("QuickBooks Online Advanced", "https://geekatyourspot.com/tools/accounting/cash-flow-forecasting/ai-resource-planning/quickbooks"));
        Assert.NotNull(CampaignDays.Problem("test-week-1", new CampaignDayRequest(DailyPostKinds.Prize, "AI Customer Relationship Management (CRM)", "GoHighLevel",
            "https://geekatyourspot.com/tools/marketing/pipedrive", null, Guid.NewGuid())));
        Assert.Null(ToolPageLinks.PrintedOf("https://geekatyourspot.com/use-cases/accounting"));
        Assert.Null(ToolPageLinks.PrintedOf("https://example.com/tools/x/gusto"));
        Assert.Null(ToolPageLinks.PrintedOf("https://geekatyourspot.com/tools/x/gusto?ref=1"));
    }

    /// <summary>The site as the page check sees it: each address answers where it lands and with what status.</summary>
    private sealed class Site(Func<Uri, (int Status, string Landed)> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var (status, landed) = answer(request.RequestUri!);
            if (status < 0) throw new HttpRequestException("The site could not be reached.");
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)status) { RequestMessage = new HttpRequestMessage(HttpMethod.Get, landed) });
        }
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static ToolPageLinks Links(Func<Uri, (int, string)> answer) =>
        new(new Clients(new Site(answer)), Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolPageLinks>.Instance);

    [Fact]
    public async Task The_tool_page_is_printed_only_when_it_answers_200_at_its_own_address()
    {
        const string page = "https://geekatyourspot.com/tools/business-operations/ai-customer-relationship-management-crm/gohighlevel";
        Assert.Equal("geekatyourspot.com/tools/business-operations/ai-customer-relationship-management-crm/gohighlevel",
            await Links(_ => (200, page)).VerifiedAsync(page, default));
        Assert.Null(await Links(_ => (200, "https://geekatyourspot.com/tools/marketing/pipedrive")).VerifiedAsync(page, default));
        Assert.Null(await Links(uri => (404, uri.AbsoluteUri)).VerifiedAsync(page, default));
        Assert.Null(await Links(_ => (-1, "")).VerifiedAsync(page, default));
        Assert.Null(await Links(_ => (200, page)).VerifiedAsync("https://geekatyourspot.com/use-cases/accounting", default));
    }

    public static TheoryData<string, string> PlacesAndLinks()
    {
        var data = new TheoryData<string, string>();
        foreach (var place in DailyPostPlaces.All)
            foreach (var path in new[] { "/tools/marketing/marketing-automation-platforms/ai-personalized-email-campaigns/activecampaign",
                         "/tools/accounting/tax-compliance-regulations/ai-payroll-tax/gusto", "/tools/business-operations/ai-chatbot/botpenguin" })
                data.Add(place, "geekatyourspot.com" + path);
        return data;
    }

    [Theory]
    [MemberData(nameof(PlacesAndLinks))]
    public void The_full_tool_page_fits_at_the_foot_of_every_place_with_the_longest_words(string place, string link)
    {
        var words = new DailyPostWords(place, "Automate Payments, Reduce Errors, Improve Cash Flow", "Still recreating the same payments every month?",
            "See every sale your ads bring in, from click to customer.", DailyPostCopyRules.WithClosing("Gusto runs payroll.\nGeek @ Your Spot sets it up.", Page), link);
        Assert.Equal(link, DailyPostGraphics.AddressOf(words));
        Assert.Null(DailyPostGraphics.Refusal(words));

        // Jeff, 10 Dec 2026: smaller. 20 px on a 1080 wide graphic (22.2 on a 1200 wide one), on one line when it measures no wider than
        // the room there; two whole parts split at a slash only when it does not; never under 18 px on 1080 (20 on 1200).
        var size = DailyPostGraphics.SizeOf(place);
        var (lines, fontSize) = DailyPostGraphics.AddressLines(link, size);
        Assert.Equal(link, string.Concat(lines));
        Assert.InRange(lines.Count, 1, 2);
        Assert.True(fontSize >= size.Width * DailyPostGraphics.MinAddressShare, $"{link} at {fontSize} on {size.Width}");
        Assert.True(fontSize <= size.Width * DailyPostGraphics.PageAddressShare + 0.001f);
        Assert.InRange(fontSize * 1080f / size.Width, 18f, 20.001f);
        if (lines.Count == 2) Assert.StartsWith("/", lines[1], StringComparison.Ordinal);
        var oneLineFits = SocialGraphicRenderer.TextEms(link) * size.Width * DailyPostGraphics.PageAddressShare <= size.Width * 0.9f * 0.97f;
        Assert.Equal(oneLineFits ? 1 : 2, lines.Count);
        // The longest page, ActiveCampaign's, takes two lines everywhere; a short one, BotPenguin's, one.
        if (link.EndsWith("/activecampaign", StringComparison.Ordinal)) Assert.Equal(2, lines.Count);
        if (link.EndsWith("/botpenguin", StringComparison.Ordinal)) Assert.Single(lines);

        // A link with a scheme is refused on a graphic, as the copy rules refuse it anywhere else drawn.
        Assert.NotNull(DailyPostGraphics.Refusal(words with { Address = "https://" + link }));
        // A daily post keeps the site's address, on one line at the approved size.
        Assert.Equal("https://geekatyourspot.com", DailyPostGraphics.AddressOf(words with { Address = null }));
        Assert.Equal((1, size.Width * DailyPostGraphics.AddressShare), (DailyPostGraphics.AddressLines("https://geekatyourspot.com", size).Lines.Count,
            DailyPostGraphics.AddressLines("https://geekatyourspot.com", size).Size));
    }

    [Theory]
    [MemberData(nameof(Places))]
    public void A_seven_word_question_fits_the_starburst_at_every_place(string place)
    {
        var words = new DailyPostWords(place, "I Want to Be Home for Dinner", "Still recreating the same payments every month?",
            "Run payroll and file taxes in minutes.", DailyPostCopyRules.WithClosing("Gusto runs payroll.\nGeek @ Your Spot sets it up.", Page),
            "geekatyourspot.com/tools/marketing/marketing-automation-platforms/ai-personalized-email-campaigns/activecampaign");
        Assert.Null(DailyPostGraphics.Refusal(words));
        Assert.Equal("STILL RECREATING THE SAME PAYMENTS EVERY MONTH?", DailyPostGraphics.BurstWords(words.Burst));
    }

    [Fact]
    public void No_orange_line_is_drawn_under_the_headline_on_any_ad()
    {
        // Jeff, 10 Dec 2026: "Remove the Fix, Win... orange text after headline". The line is still named and kept on the draft; only the
        // link at the foot is drawn in orange, and the drawing and its checks no longer take the line at all.
        var graphics = Source("GeekAPI/Services/ContentCreator/DailyPosts/DailyPostGraphics.cs");
        var page = graphics[graphics.IndexOf("private static void Page(", StringComparison.Ordinal)..graphics.IndexOf("BurntOrangeStarburst = ", StringComparison.Ordinal)];
        Assert.Equal(1, page.Split(".FontColor(GccLinkedInDocumentPdfRenderer.Orange)").Length - 1);
        Assert.DoesNotContain("orangeLine", page, StringComparison.Ordinal);
        Assert.DoesNotContain("OrangeWords", graphics, StringComparison.Ordinal);
        Assert.Contains("public static string? Refusal(DailyPostWords words)", graphics, StringComparison.Ordinal);
        Assert.Equal("Win With Dapta", DailyPostGraphics.OrangeLine(DailyPostKinds.Prize, "Dapta"));
        Assert.Contains("graphic[\"orangeLine\"] = orangeLine;", Source("GeekAPI/Services/ContentCreator/DailyPosts/CampaignDays.cs"), StringComparison.Ordinal);
    }

    [Fact]
    public void A_headline_that_leaves_one_word_alone_on_its_last_line_is_refused()
    {
        // Jeff, 10 Dec 2026: v3's LinkedIn "A Team That Starts Monday Caught Up" left "Up" alone. Measured as the graphic sets it.
        CampaignDayWords Day(string place, string headline) => new(
            [new CampaignPlaceWords(place, headline, "Every call answered, even on the job.",
                Closed("You finish the job and every caller already has an answer. It feels like freedom.\n\nDapta and Geek @ Your Spot got you here."))],
            ["It answered calls while I worked", "I stayed calm with every customer", "They helped me build this calm day"]);
        var lone = Day(PostPlatforms.GoogleBusiness, "Home for Dinner, Leads Answered");
        Assert.Equal("Answered", DailyPostGraphics.HeadlineLines(lone.Places[0].With(lone.Callouts[0]))![^1]);
        Assert.Contains(DailyPostWriter.CampaignProblems(lone, Sources, ToolPage, null, DailyPostKinds.Prize, "Dapta"),
            p => p.Contains("alone on its last line", StringComparison.Ordinal));
        var two = Day(PostPlatforms.GoogleBusiness, "Dinner at Home, Every Lead Heard Back");
        Assert.Equal(2, DailyPostGraphics.HeadlineLines(two.Places[0].With(two.Callouts[0]))!.Count);
        Assert.Empty(DailyPostWriter.CampaignProblems(two, Sources, ToolPage, null, DailyPostKinds.Prize, "Dapta"));
        Assert.Single(DailyPostGraphics.HeadlineLines(Day(PostPlatforms.Facebook, "Home for Dinner").Places[0].With("It answered calls while I worked"))!);
    }

    // ----- New words for a campaign day: empathy copy (Jeff, 9 Dec 2026) -----

    private static IReadOnlyList<AgentRunDraft> DayDrafts()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(CampaignDays.TimeZone);
        var day = new DateOnly(2026, 12, 11);
        var graphic = JsonSerializer.SerializeToElement(new { line = "Run payroll and file taxes in minutes.", orangeLine = "Fix It With Gusto", address = "geekatyourspot.com/gusto" });
        return DailyPostPlaces.All.SelectMany(place => CampaignVariants.All.Select(v => new AgentRunDraft(
            Guid.NewGuid(), Guid.NewGuid(), null, AgentRunDraftMethods.CampaignPost, place, PostTypes.Graphic, "Payroll Taxes Without the Panic",
            DailyPostCopyRules.WithClosing("Gusto runs payroll and files payroll taxes.\nGeek @ Your Spot sets it up for small businesses.", Page), Guid.NewGuid(),
            null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Graphic: graphic, ReviewState: DraftReviewStates.Waiting, PlannedFor: day,
            PostKind: DailyPostKinds.Problem, Campaign: "test-week-1", Variant: v, Callout: $"Old callout number {v}", Tool: "Gusto", UseCase: "AI Payroll Tax",
            PlannedAt: CampaignVariants.PlannedAt(day, v, zone)))).ToList();
    }

    private const string Empathy =
        "It is Monday morning and you are at your desk with half finished tax forms. That worry follows you all week.\n\n" +
        "Gusto handles payroll tax filings and helps classify each worker. Geek @ Your Spot sets it up with you.";

    private static CampaignRedrawRequest EmpathyRequest(string? captionFor = null, string? caption = null) => new(
        Callouts: ["Still filing payroll taxes by hand?", "Dreading payroll again this Sunday?", "Ready to stop doing payroll alone?"],
        Places: DailyPostPlaces.All.ToDictionary(place => place, place => new CampaignPlaceCopy("Payroll Night Again",
            place == captionFor ? caption : Empathy)));

    [Fact]
    public void New_words_give_each_place_one_headline_and_caption_and_each_variant_its_callout()
    {
        var (planned, problems) = CampaignDays.PlanRedraw(DayDrafts(), EmpathyRequest(), DailyPostKinds.Problem, "Gusto", Page, "geekatyourspot.com/gusto");
        Assert.Empty(problems);
        Assert.Equal(12, planned.Count);
        foreach (var p in planned)
        {
            Assert.Equal(EmpathyRequest().Callouts![CampaignVariants.All.ToList().IndexOf(p.Draft.Variant!)], p.Callout);
            Assert.Equal("Payroll Night Again", p.Words.Headline);
            Assert.Equal(DailyPostCopyRules.WithClosing(Empathy, Page), p.Words.Caption);
            Assert.Single(Regex.Matches(p.Words.Caption, "Learn more:"));
            Assert.EndsWith(DailyPostCopyRules.LandingBlock(Page) + DailyPostCopyRules.Closing, p.Words.Caption, StringComparison.Ordinal);
            Assert.Equal(("Fix It With Gusto", "geekatyourspot.com/gusto", "Run payroll and file taxes in minutes."), (p.OrangeLine, p.Words.Address, p.Words.Line));
        }

        // The three slots of a place share one headline and one caption: the callout alone differs.
        Assert.All(planned.GroupBy(p => p.Draft.Platform), place => Assert.Single(place.Select(p => (p.Words.Headline, p.Words.Caption)).Distinct()));
        Assert.All(planned.GroupBy(p => p.Draft.Platform), place => Assert.Equal(3, place.Select(p => p.Callout).Distinct().Count()));
    }

    [Theory]
    [InlineData("You lost \u2014 again. Geek @ Your Spot helps.")]
    [InlineData("Most SMBs struggle here. Geek @ Your Spot helps.")]
    [InlineData("Owners lose 12 hours a week. Geek @ Your Spot helps.")]
    [InlineData("Payroll is hard, and nobody tells you why.")]
    [InlineData("Learn more: https://geekatyourspot.com/gusto. Geek @ Your Spot helps.")]
    public void New_words_that_break_a_rule_are_refused_before_anything_is_drawn(string caption)
    {
        var (_, problems) = CampaignDays.PlanRedraw(DayDrafts(), EmpathyRequest(PostPlatforms.Facebook, caption), DailyPostKinds.Problem, "Gusto", Page, "geekatyourspot.com/gusto");
        Assert.NotEmpty(problems);
    }

    [Fact]
    public void Callouts_must_be_three_different_ones_of_three_to_six_words_and_the_request_must_be_whole()
    {
        var drafts = DayDrafts();
        Assert.NotEmpty(CampaignDays.PlanRedraw(drafts, EmpathyRequest() with { Callouts = ["Too short", "That payroll dread is real", "You should not do this alone"] },
            DailyPostKinds.Problem, "Gusto", Page, null).Problems);
        Assert.NotEmpty(CampaignDays.PlanRedraw(drafts, EmpathyRequest() with { Callouts = ["That payroll dread is real", "That payroll dread is real", "You should not do this alone"] },
            DailyPostKinds.Problem, "Gusto", Page, null).Problems);
        Assert.NotNull(CampaignDays.RedrawProblem(new CampaignRedrawRequest(Callouts: ["One two three", "Four five six"])));
        Assert.NotNull(CampaignDays.RedrawProblem(new CampaignRedrawRequest(Place: PostPlatforms.Facebook, Callouts: ["A b c", "D e f", "G h i"])));
        Assert.NotNull(CampaignDays.RedrawProblem(EmpathyRequest() with { Place = PostPlatforms.Facebook }));
        Assert.NotNull(CampaignDays.RedrawProblem(new CampaignRedrawRequest(Places: new Dictionary<string, CampaignPlaceCopy> { ["tiktok"] = new("A", "B.") })));
        Assert.Null(CampaignDays.RedrawProblem(EmpathyRequest()));

        // With no new words, nothing changes but the drawing: the words stay, and only the layout is checked.
        var (kept, problems) = CampaignDays.PlanRedraw(drafts, new CampaignRedrawRequest(), DailyPostKinds.Problem, "Gusto", Page, "geekatyourspot.com/gusto");
        Assert.Empty(problems);
        Assert.All(kept, p => Assert.Equal((p.Draft.Title, p.Draft.BodyText, p.Draft.Callout), (p.Words.Headline, p.Words.Caption, p.Callout)));
    }

    [Fact]
    public void The_writer_is_asked_for_empathy_and_the_three_kinds_of_callout()
    {
        var brief = DailyPostWriter.CampaignBrief(new CampaignSources("Gusto", "AI Payroll Tax", Page, [new DailyPostPassage(Page, "Gusto", "Payroll tax.")], []),
            DailyPostKinds.Problem, new DateOnly(2026, 12, 11));
        Assert.Contains("Lead with empathy for the owner by showing their moment, never by announcing it.", brief, StringComparison.Ordinal);
        Assert.Contains("A is cognitive", brief, StringComparison.Ordinal);
        Assert.Contains("B is affective", brief, StringComparison.Ordinal);
        Assert.Contains("C is compassionate", brief, StringComparison.Ordinal);
        Assert.Contains("Never write a line that announces empathy", brief, StringComparison.Ordinal);
        Assert.Contains("each a question or a", brief, StringComparison.Ordinal);
        Assert.DoesNotContain("dream", brief, StringComparison.Ordinal);

        var prize = DailyPostWriter.CampaignBrief(new CampaignSources("Dapta", "AI Receptionist", Page, [new DailyPostPassage(Page, "Dapta", "Calls answered.")], []),
            DailyPostKinds.Prize, new DateOnly(2026, 12, 12));
        Assert.Contains("Put the owner in the good moment they are living now, then say how they got there.", prize, StringComparison.Ordinal);
        Assert.Contains("never a wish", prize, StringComparison.Ordinal);
        Assert.Contains("it never starts with the tool", prize, StringComparison.Ordinal);
        Assert.Contains("each says how it happened, in the owner's own first-person words, not a question", prize, StringComparison.Ordinal);
        Assert.Contains("A is cognitive (what happened, plainly)", prize, StringComparison.Ordinal);
        Assert.DoesNotContain("I want to be home for dinner", prize, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Never write a line that announces empathy", prize, StringComparison.Ordinal);
    }

    // ----- Prize and Problem days (Jeff, 10 Dec 2026) -----

    private const string ToolPage = "https://geekatyourspot.com/tools/business-operations/ai-receptionist/dapta";

    private static string Closed(string words) => DailyPostCopyRules.WithClosing(words, ToolPage);

    [Theory]
    [InlineData(DailyPostKinds.Problem, "You are with a customer and the phone rings again. It hurts to hear it go to voicemail.\n\nThat is your reality, not ours.\n\nDapta answers every call. Geek @ Your Spot sets it up.")]
    [InlineData(DailyPostKinds.Prize, "You finish the job and every caller already has an answer. It feels like freedom.\n\nDapta helps, and Geek @ Your Spot sets it up. We will not pretend to know your day.")]
    [InlineData(DailyPostKinds.Problem, "The phone rings while you work, and we know how you feel. It is a lot.\n\nDapta answers every call. Geek @ Your Spot sets it up.")]
    public void A_line_that_announces_empathy_is_refused_on_either_kind_of_day(string kind, string words) =>
        Assert.NotEmpty(DailyPostWriter.CaptionShapeProblems(Closed(words), kind, "Dapta"));

    [Fact]
    public void A_good_problem_caption_and_a_good_prize_caption_have_four_blocks_and_pass()
    {
        Assert.Empty(DailyPostWriter.CaptionShapeProblems(Closed(
            "You are with a customer when the phone rings and the call goes to voicemail. It hurts to know they probably called someone else.\n\n" +
            "Dapta answers calls in English or Spanish, around the clock. Geek @ Your Spot sets it up so every lead gets a real answer."), DailyPostKinds.Problem, "Dapta"));
        Assert.Empty(DailyPostWriter.CaptionShapeProblems(Closed(
            "You finish a job, look at your phone, and every caller already has an answer and a time on your calendar. You drive home knowing nothing slipped away.\n\n" +
            "Dapta and Geek @ Your Spot help you get there, so the phone keeps working while you do."), DailyPostKinds.Prize, "Dapta"));
        // Three blocks where four belong (no fix), or an opening of three sentences, is refused.
        Assert.NotEmpty(DailyPostWriter.CaptionShapeProblems(Closed("You are busy. The phone rings."), DailyPostKinds.Problem, "Dapta"));
        Assert.NotEmpty(DailyPostWriter.CaptionShapeProblems(Closed("You are busy. The phone rings. Nobody answers.\n\nDapta helps. Geek @ Your Spot sets it up."), DailyPostKinds.Problem, "Dapta"));
    }

    [Theory]
    [InlineData("Dapta answers every call for you. You finally get your evenings back.")]
    [InlineData("Every call lands in your calendar automatically. You finally get your evenings back.")]
    [InlineData("You get your evenings back. Dapta puts every call in one inbox.")]
    [InlineData("You get your evenings back. Our receptionist lets you relax.")]
    public void A_prize_caption_opens_in_the_owners_moment_not_the_tool_or_its_features(string opening) =>
        Assert.NotEmpty(DailyPostWriter.CaptionShapeProblems(Closed(opening + "\n\nDapta helps, and Geek @ Your Spot sets it up."), DailyPostKinds.Prize, "Dapta"));

    [Fact]
    public void A_prize_bridge_is_short_a_prize_headline_is_the_moment_now_and_callouts_say_how_it_happened()
    {
        Assert.NotEmpty(DailyPostWriter.CaptionShapeProblems(Closed("You get your evenings back. It feels like freedom.\n\n" +
            "Dapta helps. It answers calls. It books visits. Geek @ Your Spot sets it up."), DailyPostKinds.Prize, "Dapta"));
        // The same opening that stays about the owner passes on a Prize day, and a Problem day is not held to the Prize rules.
        Assert.Empty(DailyPostWriter.CaptionShapeProblems(Closed("Dapta answers every call for you. You finally get your evenings back.\n\nGeek @ Your Spot sets it up."), DailyPostKinds.Problem, "Dapta"));

        CampaignDayWords Day(string headline, params string[] callouts) => new(
            [new CampaignPlaceWords(PostPlatforms.Facebook, headline, "Every call answered, even on the job.",
                Closed("You finish the job and every caller already has an answer. It feels like freedom.\n\nDapta and Geek @ Your Spot got you here."))],
            callouts);
        // Jeff, 10 Dec 2026: a Prize headline puts the owner in the moment they are living now, and the starburst says how it happened.
        var good = Day("Home for Dinner", "It answered calls while I worked", "I stayed calm with every customer", "They helped me build this calm day");
        Assert.Empty(DailyPostWriter.CampaignProblems(good, Sources, ToolPage, null, DailyPostKinds.Prize, "Dapta"));
        // The problem, or a wish, is refused as a Prize headline.
        Assert.NotEmpty(DailyPostWriter.CampaignProblems(good with { Places = [good.Places[0] with { Headline = "Still Missing Calls on the Job" }] },
            Sources, ToolPage, null, DailyPostKinds.Prize, "Dapta"));
        Assert.NotEmpty(DailyPostWriter.CampaignProblems(good with { Places = [good.Places[0] with { Headline = "I Want to Be Home for Dinner" }] },
            Sources, ToolPage, null, DailyPostKinds.Prize, "Dapta"));
        // A question, or a line not in the owner's own first person, is refused as a Prize callout.
        Assert.NotEmpty(DailyPostWriter.CampaignProblems(good with { Callouts = ["Still answering calls on the job?", "I stayed calm with every customer", "They helped me build this calm day"] },
            Sources, ToolPage, null, DailyPostKinds.Prize, "Dapta"));
        Assert.NotEmpty(DailyPostWriter.CampaignProblems(good with { Callouts = ["Calls get answered on the job", "I stayed calm with every customer", "They helped me build this calm day"] },
            Sources, ToolPage, null, DailyPostKinds.Prize, "Dapta"));
        // A Problem day keeps its questions, and its headline may name the problem.
        var problem = Day("Still Missing Calls on the Job", "Still answering calls on the job?", "Worried every missed call is lost?", "Ready for every caller to hear back?");
        Assert.Empty(DailyPostWriter.CampaignProblems(problem, Sources, ToolPage, null, DailyPostKinds.Problem, "Dapta"));
        // A statement about the owner, rather than a question or a first-person line, is refused as a callout on either day.
        Assert.NotEmpty(DailyPostWriter.CampaignProblems(problem with { Callouts = ["Calls ring while you are busy", "Worried every missed call is lost?", "Ready for every caller to hear back?"] },
            Sources, ToolPage, null, DailyPostKinds.Problem, "Dapta"));
    }
}
