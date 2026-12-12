using System.Text.RegularExpressions;
using GeekAPI.Services.ContentCreator.DailyPosts;
using GeekAPI.Services.Social.Graphics;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekRepository.Repositories.ContentCreator.MultiAgent;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The daily posts (Problem, Prize, News): the copy rules held by code, the turn of kinds by date, migration 0127 against the code that
/// reads and writes it, the writer's reading of the submitted posts, the schedule's day and hour, and each place's graphic drawn at its
/// size with the house renderer.
/// </summary>
public sealed class DailyPostTests
{
    private const string Sources = "Cometly shows which ads drive revenue. Teams saw 31% more conversions in 90 days.";

    private static string Caption(string words) => DailyPostCopyRules.WithClosing(words);

    private static DailyPostText Post(string caption, string headline = "Know Which Ads Pay", string burst = "Stop Guessing", string line = "See every sale your ads bring in.") =>
        new(PostPlatforms.Facebook, caption, headline, burst, line);

    private static readonly string Good = Caption(
        "Most small businesses spend on ads without knowing which ones bring in sales.\nGeek @ Your Spot sets up Cometly so you can see it.");

    // ----- Copy rules -----

    [Fact]
    public void A_post_that_keeps_every_rule_passes() => Assert.Empty(DailyPostCopyRules.Check(Post(Good), Sources));

    [Theory]
    [InlineData("—")]
    [InlineData("–")]
    [InlineData("‒")]
    [InlineData("―")]
    [InlineData("−")]
    [InlineData(" - ")]
    [InlineData("--")]
    public void A_dash_anywhere_is_refused(string dash)
    {
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption($"Ads cost money{dash}and most go unmeasured.\nGeek @ Your Spot can help.")), Sources));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Good, headline: $"Ads{dash}Measured"), Sources));
    }

    [Fact]
    public void A_hyphen_inside_a_word_is_not_a_dash() =>
        Assert.Empty(DailyPostCopyRules.Check(Post(Caption("Cometly gives small businesses real-time numbers on every ad.\nGeek @ Your Spot sets it up.")), Sources));

    [Theory]
    [InlineData("SMB owners lose money on ads.")]
    [InlineData("Most SMBs lose money on ads.")]
    [InlineData("Most smbs lose money on ads.")]
    public void Smb_is_refused(string sentence) =>
        Assert.Contains(DailyPostCopyRules.Check(Post(Caption(sentence + "\nGeek @ Your Spot can help.")), Sources), p => p.Contains("SMB", StringComparison.Ordinal));

    [Fact]
    public void Hypothetical_and_example_labels_are_refused()
    {
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption("Hypothetical: a bakery spends on ads it cannot measure.\nGeek @ Your Spot can help.")), Sources));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption("Example: a bakery spends on ads it cannot measure.\nGeek @ Your Spot can help.")), Sources));
    }

    [Fact]
    public void A_made_up_person_is_marked_as_an_example_inside_the_sentence()
    {
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption("Meet Maria, who runs a bakery in Hialeah.\nGeek @ Your Spot helped her.")), Sources));
        Assert.Empty(DailyPostCopyRules.Check(Post(Caption("Take Maria, for example, who runs a bakery in Hialeah.\nGeek @ Your Spot can help her.")), Sources));
    }

    [Theory]
    [InlineData("Read more at https://cometly.com today.")]
    [InlineData("Read more at www.cometly.com today.")]
    [InlineData("Read **more** about Cometly today.")]
    [InlineData("Read [more](cometly.com) about Cometly.")]
    [InlineData("Read more about #Cometly today.")]
    [InlineData("Read <b>more</b> about Cometly.")]
    public void Links_and_markup_are_refused(string sentence) =>
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption(sentence + "\nGeek @ Your Spot can help.")), Sources));

    [Fact]
    public void An_address_as_plain_text_is_allowed() =>
        Assert.Empty(DailyPostCopyRules.Check(Post(Caption("Cometly lives at cometly.com for small businesses.\nGeek @ Your Spot can set it up.")), Sources));

    [Fact]
    public void The_company_is_named_exactly_and_only_so()
    {
        Assert.Contains(DailyPostCopyRules.Check(Post(Caption("Ads cost small businesses money every day.")), Sources), p => p.Contains("does not name", StringComparison.Ordinal));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption("Geek at Your Spot can help small businesses.\nGeek @ Your Spot again.")), Sources));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption("GeekAtYourSpot can help small businesses.\nGeek @ Your Spot again.")), Sources));
    }

    [Fact]
    public void The_caption_ends_with_the_call_to_action_and_the_site()
    {
        Assert.EndsWith("\n\nGet Your Free AI Assessment\ngeekatyourspot.com", Good, StringComparison.Ordinal);
        var wrong = "Geek @ Your Spot helps small businesses measure ads.\n\nGet your free assessment\ngeekatyourspot.com";
        Assert.Contains(DailyPostCopyRules.Check(Post(wrong), Sources), p => p.Contains("does not end", StringComparison.Ordinal));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption("Get Your Free AI Assessment from Geek @ Your Spot today.")), Sources));
    }

    [Theory]
    [InlineData("Know which ads pay")]
    [InlineData("- Know which ads pay.")]
    [InlineData("1. Know which ads pay.")]
    [InlineData("ads pay.")]
    public void Every_caption_line_is_a_full_sentence(string line) =>
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption($"Geek @ Your Spot helps small businesses.\n{line}")), Sources));

    [Fact]
    public void The_line_on_the_graphic_is_a_sentence_and_the_headline_and_burst_are_short()
    {
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Good, line: "every sale your ads bring"), Sources));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Good, headline: "One two three four five six seven eight nine"), Sources));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Good, burst: "One two three four five"), Sources));
    }

    [Fact]
    public void A_figure_must_be_in_the_sources()
    {
        Assert.Empty(DailyPostCopyRules.Check(Post(Caption("Teams saw 31% more conversions in 90 days.\nGeek @ Your Spot can help small businesses.")), Sources));
        Assert.Contains(DailyPostCopyRules.Check(Post(Caption("Teams saw 45% more conversions.\nGeek @ Your Spot can help small businesses.")), Sources),
            p => p.Contains("45%", StringComparison.Ordinal));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Good, headline: "Save 3 Hours"), Sources));
    }

    [Fact]
    public void Each_place_has_its_caption_limit()
    {
        var instagram = new DailyPostText(PostPlatforms.Instagram, Caption(string.Concat(Enumerable.Repeat("Geek @ Your Spot helps small businesses. ", 60))),
            "Know Which Ads Pay", "Stop Guessing", "See every sale your ads bring in.");
        Assert.Contains(DailyPostCopyRules.Check(instagram, Sources), p => p.Contains("at most 2,200", StringComparison.Ordinal));
    }

    // ----- The turn of kinds -----

    [Theory]
    [InlineData(2026, 12, 9, DailyPostKinds.Problem)]
    [InlineData(2026, 12, 10, DailyPostKinds.Prize)]
    [InlineData(2026, 12, 11, DailyPostKinds.News)]
    [InlineData(2026, 12, 12, DailyPostKinds.Problem)]
    [InlineData(2026, 12, 8, DailyPostKinds.News)]
    [InlineData(2026, 12, 7, DailyPostKinds.Prize)]
    [InlineData(2027, 1, 1, DailyPostKinds.News)]
    public void The_kind_turns_by_the_date(int year, int month, int day, string kind) =>
        Assert.Equal(kind, DailyPostKinds.On(new DateOnly(year, month, day)));

    // ----- Migration 0127 -----

    private static string Script => Regex.Replace(File.ReadAllText(Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0127_daily_post_drafts.sql"))), @"--[^\n]*", string.Empty);

    private static string Script0116 => Regex.Replace(File.ReadAllText(Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0116_short_form_types_and_places.sql"))), @"--[^\n]*", string.Empty);

    private static string CheckOf(string sql, string name)
    {
        var match = Regex.Match(sql, $@"CONSTRAINT\s+{name}\s+CHECK\s*\((.*?)\)\s*(?:,\s*\n|\n\);|;)", RegexOptions.Singleline);
        Assert.True(match.Success, $"{name} is not in the script.");
        return Regex.Replace(match.Groups[1].Value, @"\s+", " ").Trim();
    }

    private static string[] Quoted(string text) => Regex.Matches(text, "'([^']+)'").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void The_migration_is_additive_drops_only_checks_it_adds_again_and_writes_no_row()
    {
        var script = Script;
        Assert.DoesNotMatch(@"(?im)\bDROP\s+(TABLE|COLUMN|INDEX|SCHEMA|VIEW)\b", script);
        Assert.DoesNotMatch(@"(?m)^\s*(INSERT|UPDATE|DELETE|TRUNCATE)\b", script);
        var dropped = Regex.Matches(script, @"DROP CONSTRAINT IF EXISTS (\w+);").Select(m => m.Groups[1].Value).ToList();
        foreach (var name in dropped)
        {
            var drop = script.IndexOf($"DROP CONSTRAINT IF EXISTS {name};", StringComparison.Ordinal);
            Assert.True(drop < script.IndexOf($"ADD CONSTRAINT {name} CHECK", StringComparison.Ordinal), $"{name} is not added again after it is dropped.");
        }

        // Every column added to a table with rows takes a default or is nullable, so no existing row is refused.
        foreach (Match column in Regex.Matches(script, @"ADD COLUMN IF NOT EXISTS (\w+) ([^;]+);"))
            Assert.True(column.Groups[2].Value.Contains("NULL", StringComparison.Ordinal) && (!column.Groups[2].Value.Contains("NOT NULL", StringComparison.Ordinal) || column.Groups[2].Value.Contains("DEFAULT", StringComparison.Ordinal)),
                $"{column.Groups[1].Value} would refuse an existing row.");
        Assert.Contains("review_state varchar(16) NOT NULL DEFAULT 'approved'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Each_check_it_replaces_admits_every_row_the_one_before_it_did()
    {
        Assert.Superset(Quoted(CheckOf(Script0116, "ck_agent_run_drafts_platform")).ToHashSet(), Quoted(CheckOf(Script, "ck_agent_run_drafts_platform")).ToHashSet());
        Assert.Contains(AgentRunMethods.Repurpose, Quoted(CheckOf(Script, "ck_agent_run_drafts_method")));

        var before = CheckOf(Script0116, "ck_agent_run_drafts_platform_fits");
        var after = CheckOf(Script, "ck_agent_run_drafts_platform_fits");
        foreach (var clause in Regex.Matches(before, @"\(post_type[^()]*(?:\([^)]*\)[^()]*)*\)").Select(m => m.Value))
        {
            var type = Regex.Match(clause, @"post_type (?:IN \(([^)]*)\)|= '(\w+)')");
            var places = Regex.Match(clause, @"platform (?:IN \(([^)]*)\)|= '(\w+)')");
            var types = type.Groups[1].Success ? Quoted(type.Groups[1].Value) : [type.Groups[2].Value];
            var platforms = places.Groups[1].Success ? Quoted(places.Groups[1].Value) : [places.Groups[2].Value];
            foreach (var t in types)
                foreach (var p in platforms)
                    Assert.True(PostTypes.Fits(t, p) && after.Contains($"'{p}'", StringComparison.Ordinal), $"({t}, {p}) is no longer admitted.");
        }
    }

    [Fact]
    public void The_checks_hold_the_vocabularies_the_code_uses()
    {
        // 0138 widened review_state to include in_review and changes_requested; 0127's are all among them.
        var script0138 = Regex.Replace(File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0138_workspace_rbac_and_approvals.sql"))), @"--[^\n]*", string.Empty);
        Assert.Equal(DraftReviewStates.All.Order(StringComparer.Ordinal), Quoted(CheckOf(script0138, "ck_agent_run_drafts_review_state")));
        Assert.Subset(DraftReviewStates.All.ToHashSet(), Quoted(CheckOf(Script, "ck_agent_run_drafts_review_state")).ToHashSet());
        Assert.Equal(DailyPostKinds.All.Order(StringComparer.Ordinal), Quoted(CheckOf(Script, "ck_agent_run_drafts_post_kind")));
        Assert.Equal(DailyPostPlanStates.All.Order(StringComparer.Ordinal), Quoted(CheckOf(Script, "ck_daily_post_plans_last_state")));
        // 0131 widened the methods to the campaign drafts; 0127's are all among them.
        var script0131 = Regex.Replace(File.ReadAllText(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", "0131_campaign_drafts.sql"))), @"--[^\n]*", string.Empty);
        Assert.Equal(AgentRunDraftMethods.All.Order(StringComparer.Ordinal), Quoted(CheckOf(script0131, "ck_agent_run_drafts_method")));
        Assert.Subset(AgentRunDraftMethods.All.ToHashSet(), Quoted(CheckOf(Script, "ck_agent_run_drafts_method")).ToHashSet());
        Assert.Contains(PostPlatforms.GoogleBusiness, Quoted(CheckOf(Script, "ck_agent_run_drafts_platform")));

        var daily = CheckOf(Script, "ck_agent_run_drafts_daily");
        Assert.Contains("post_type = 'graphic'", daily, StringComparison.Ordinal);
        Assert.Contains("media_id IS NOT NULL", daily, StringComparison.Ordinal);
        Assert.Contains("run_id IS NULL", daily, StringComparison.Ordinal);
        Assert.Equal(DailyPostPlaces.All.Order(StringComparer.Ordinal), Quoted(Regex.Match(daily, @"platform IN \(([^)]*)\)").Groups[1].Value));
        Assert.True(PostTypes.Fits(PostTypes.Graphic, PostPlatforms.GoogleBusiness));
        Assert.False(PostTypes.Fits(PostTypes.AuthorityPost, PostPlatforms.Instagram));
        Assert.Contains(PostPlatforms.GoogleBusiness, PostPlatforms.Posted);
        Assert.Null(PostPlatforms.CopiedOut(PostPlatforms.GoogleBusiness));
    }

    [Fact]
    public void The_daily_save_replaces_on_the_index_the_migration_makes()
    {
        Assert.Contains(
            "CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_run_drafts_daily_place ON content_creator.agent_run_drafts (workspace_id, planned_for, platform) WHERE method = 'daily_post';",
            Regex.Replace(Script, @"\s+", " "), StringComparison.Ordinal);
        var repository = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository",
            "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs")));
        // Since 0135 a day written again replaces the drafts written for it, wherever they were moved, and never a draft moved onto it:
        // found by written_for, a place a moved draft holds left to it, and a new one inserted on the day with both days set.
        var save = Regex.Match(repository, @"public async Task<Result<IReadOnlyList<AgentRunDraft>>> SaveDailyAsync.*?\n    \}\n", RegexOptions.Singleline).Value;
        Assert.Contains("AND (written_for = @day::date OR (written_for IS NULL AND planned_for = @day::date))", save, StringComparison.Ordinal);
        Assert.Contains("AND planned_for = @day::date;", save, StringComparison.Ordinal);
        Assert.Contains("continue;", save, StringComparison.Ordinal);
        Assert.Contains("planned_for, post_kind, written_for)", save, StringComparison.Ordinal);
        Assert.DoesNotContain("ON CONFLICT", save, StringComparison.Ordinal);
        var update = Regex.Match(save, @"UPDATE content_creator\.agent_run_drafts(.*?)WHERE id =", RegexOptions.Singleline).Groups[1].Value;
        Assert.DoesNotContain("planned_for", update, StringComparison.Ordinal);
        Assert.DoesNotContain("planned_at", update, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX IF NOT EXISTS ux_daily_post_plans_one_enabled", Script, StringComparison.Ordinal);
    }

    [Fact]
    public void A_day_is_refused_without_its_graphics_or_outside_its_places()
    {
        var ok = new SaveDailyDraftsCommand(new DateOnly(2026, 12, 9), DailyPostKinds.Problem,
            DailyPostPlaces.All.Select(p => new NewDailyDraft(p, "Know Which Ads Pay", Good, Guid.NewGuid())).ToList());
        Assert.Null(AgentRunDraftRepository.DailyDraftsProblem(ok));
        Assert.NotNull(AgentRunDraftRepository.DailyDraftsProblem(ok with { Drafts = [ok.Drafts[0] with { MediaId = Guid.Empty }] }));
        Assert.NotNull(AgentRunDraftRepository.DailyDraftsProblem(ok with { Drafts = [ok.Drafts[0] with { Platform = PostPlatforms.YouTube }] }));
        Assert.NotNull(AgentRunDraftRepository.DailyDraftsProblem(ok with { Drafts = [ok.Drafts[0], ok.Drafts[0]] }));
        Assert.NotNull(AgentRunDraftRepository.DailyDraftsProblem(ok with { PostKind = "rant" }));
    }

    [Fact]
    public void A_date_column_is_read_into_a_DateOnly_as_Npgsql_reads_it()
    {
        // Npgsql reads a date column as a DateOnly; a DateTime property fails every read of a row that has one (as on 8 Dec 2026).
        static Type PropertyOf(Type owner, string row, string property) =>
            owner.GetNestedType(row, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)!.GetProperty(property)!.PropertyType;
        Assert.Equal(typeof(DateOnly?), PropertyOf(typeof(DailyPostPlanRepository), "PlanRow", "LastDay"));
        Assert.Equal(typeof(DateOnly?), PropertyOf(typeof(AgentRunDraftRepository), "DraftRow", "PlannedFor"));
        Assert.Contains("last_day         date", Script, StringComparison.Ordinal);
        Assert.Contains("ADD COLUMN IF NOT EXISTS planned_for date NULL", Script, StringComparison.Ordinal);
    }

    // ----- The writer's reading -----

    [Fact]
    public void The_submitted_posts_are_read_one_for_each_place_with_the_closing_lines_added()
    {
        var json = "{\"posts\":[" + string.Join(",", DailyPostPlaces.All.Select(p =>
            $"{{\"place\":\"{p}\",\"headline\":\"Know Which Ads Pay\",\"burst\":\"Stop Guessing\",\"line\":\"See every sale.\",\"caption\":\"Geek @ Your Spot helps small businesses.\"}}")) + "]}";
        var (posts, refusal) = DailyPostWriter.Read(json);
        Assert.Null(refusal);
        Assert.Equal(DailyPostPlaces.All, posts!.Select(p => p.Place));
        Assert.All(posts!, p => Assert.EndsWith(DailyPostCopyRules.Closing, p.Caption, StringComparison.Ordinal));

        Assert.NotNull(DailyPostWriter.Read("{\"posts\":[]}").Refusal);
        Assert.NotNull(DailyPostWriter.Read("not json").Refusal);
    }

    [Fact]
    public void With_a_landing_page_each_submitted_caption_gets_exactly_one_landing_line_before_the_closing_lines()
    {
        // One caption already ends with the landing line, as a writer told not to might write it: it is not given a second.
        var json = "{\"posts\":[" + string.Join(",", DailyPostPlaces.All.Select((p, i) =>
            $"{{\"place\":\"{p}\",\"headline\":\"Know Which Ads Pay\",\"burst\":\"Stop Guessing\",\"line\":\"See every sale.\",\"caption\":\"Geek @ Your Spot helps small businesses.{(i == 0 ? "\\n\\nLearn more: " + Landing : "")}\"}}")) + "]}";
        var (posts, refusal) = DailyPostWriter.Read(json, Landing);
        Assert.Null(refusal);
        Assert.All(posts!, p =>
        {
            Assert.EndsWith(DailyPostCopyRules.LandingBlock(Landing) + DailyPostCopyRules.Closing, p.Caption, StringComparison.Ordinal);
            Assert.Single(Regex.Matches(p.Caption, "Learn more:"));
        });
        Assert.Equal(posts![1].Caption, posts[0].Caption);
        Assert.All(DailyPostWriter.Read(json.Replace("\\n\\nLearn more: " + Landing, "", StringComparison.Ordinal)).Posts!,
            p => Assert.DoesNotContain("Learn more:", p.Caption, StringComparison.Ordinal));
    }

    [Fact]
    public void Each_kind_searches_the_partner_by_name_and_the_partner_is_named_from_its_address()
    {
        Assert.Equal("Cometly", DailyPostWriter.PartnerNameOf("https://www.cometly.com/"));
        Assert.Equal("cometly.com", DailyPostWriter.HostOf("https://WWW.Cometly.com/pricing"));
        foreach (var kind in DailyPostKinds.All)
            Assert.All(DailyPostWriter.NeedsFor(kind, "Cometly"), need => Assert.Contains("Cometly", need, StringComparison.Ordinal));
    }

    // ----- The schedule -----

    private static DailyPostPlan Plan(DateOnly? lastDay) => new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "https://www.cometly.com", true, 7,
        "America/New_York", null, lastDay, lastDay is null ? null : DailyPostPlanStates.Ready, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    [Fact]
    public void At_its_hour_a_plan_writes_the_next_day_once()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var before = new DateTimeOffset(2026, 12, 8, 11, 59, 0, TimeSpan.Zero); // 6:59 in New York
        var after = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);   // 7:00 in New York
        Assert.Null(DailyPostSchedule.DueDay(Plan(null), zone, before));
        Assert.Equal(new DateOnly(2026, 12, 9), DailyPostSchedule.DueDay(Plan(null), zone, after));
        Assert.Equal(new DateOnly(2026, 12, 9), DailyPostSchedule.DueDay(Plan(new DateOnly(2026, 12, 8)), zone, after));
        Assert.Null(DailyPostSchedule.DueDay(Plan(new DateOnly(2026, 12, 9)), zone, after));
    }

    [Fact]
    public void The_next_hour_is_seven_in_new_york_across_a_clock_change()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        Assert.Equal(new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero), DailyPostSchedule.NextHour(7, zone, new DateTimeOffset(2026, 12, 8, 20, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2027, 3, 14, 11, 0, 0, TimeSpan.Zero), DailyPostSchedule.NextHour(7, zone, new DateTimeOffset(2027, 3, 13, 20, 0, 0, TimeSpan.Zero)));
    }

    // ----- The graphics -----

    private const string Logo = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"600\" height=\"184\" viewBox=\"0 0 600 184\"><rect width=\"600\" height=\"184\" rx=\"20\" fill=\"#FFFFFF\"/></svg>";

    /// <summary>
    /// Art shaped like Jeff's robot-starburst: a wide transparent ground, a big flat burnt orange disc on the left (the starburst), and on the
    /// right a grey "robot" with a small red antenna ring.
    /// </summary>
    private static byte[] StarburstAndRobot()
    {
        using var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Transparent, 1080, 1064);
        new ImageMagick.Drawing.Drawables()
            .FillColor(new ImageMagick.MagickColor("#C83803")).Circle(400, 520, 400, 270)
            .FillColor(new ImageMagick.MagickColor("#E6E6E6")).Rectangle(700, 330, 940, 790)
            .FillColor(new ImageMagick.MagickColor("#B0102A")).Circle(870, 300, 870, 285)
            .Draw(image);
        return image.ToByteArray(ImageMagick.MagickFormat.Png);
    }

    private static int OrangeAreas(byte[] picture, int minimum)
    {
        using var image = new ImageMagick.MagickImage(picture);
        image.Alpha(ImageMagick.AlphaAction.Set);
        using var pixels = image.GetPixelsUnsafe();
        var rgba = pixels.ToByteArray(ImageMagick.PixelMapping.RGBA)!;
        int width = (int)image.Width, height = (int)image.Height, areas = 0;
        var seen = new bool[width * height];
        for (var i = 0; i < seen.Length; i++)
        {
            if (seen[i] || !MascotCutout.IsStarburstOrange(rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], 255)) continue;
            var size = 0;
            var stack = new Stack<int>([i]);
            seen[i] = true;
            while (stack.Count > 0)
            {
                var p = stack.Pop();
                size++;
                foreach (var q in new[] { p - 1, p + 1, p - width, p + width })
                {
                    if (q < 0 || q >= seen.Length || seen[q] || Math.Abs(q % width - p % width) > 1) continue;
                    if (!MascotCutout.IsStarburstOrange(rgba[q * 4], rgba[q * 4 + 1], rgba[q * 4 + 2], 255)) continue;
                    seen[q] = true;
                    stack.Push(q);
                }
            }

            if (size >= minimum) areas++;
        }

        return areas;
    }

    [Fact]
    public void The_robots_own_starburst_is_taken_out_and_the_art_is_cut_to_the_robot()
    {
        var art = MascotCutout.Prepare(StarburstAndRobot());

        Assert.True(art.RemovedPixels > 150_000, $"{art.RemovedPixels} pixels taken out.");
        Assert.Equal(0, OrangeAreas(art.Png, 50));
        // The grey robot (240 by 460) and its ring above it are kept, with a small margin; the starburst and the empty ground are gone.
        Assert.InRange(art.Width, 240, 280);
        Assert.InRange(art.Height, 490, 545);
        using var cut = new ImageMagick.MagickImage(art.Png);
        Assert.Equal((uint)art.Width, cut.Width);
    }

    [Fact]
    public void Art_with_no_transparency_is_drawn_as_it_is()
    {
        var robot = MascotCutout.Prepare(SocialGraphicRenderer.Robot);
        Assert.Equal(0, robot.RemovedPixels);
        Assert.Same(SocialGraphicRenderer.Robot, robot.Png);
    }

    [Fact]
    public void Red_and_grey_are_never_taken_for_the_starburst()
    {
        Assert.True(MascotCutout.IsStarburstOrange(0xC8, 0x38, 0x03, 255));
        Assert.True(MascotCutout.IsStarburstOrange(0xE8, 0x50, 0x1A, 255));
        Assert.False(MascotCutout.IsStarburstOrange(0xB0, 0x10, 0x2A, 255));
        Assert.False(MascotCutout.IsStarburstOrange(0x80, 0x80, 0x80, 255));
        Assert.False(MascotCutout.IsStarburstOrange(0xC8, 0x38, 0x03, 10));
    }

    private static DailyPostArt Art()
    {
        var logo = Environment.GetEnvironmentVariable("DAILY_POST_LOGO_FILE") is { Length: > 0 } logoFile ? File.ReadAllText(logoFile) : Logo;
        var mascot = Environment.GetEnvironmentVariable("DAILY_POST_MASCOT_FILE") is { Length: > 0 } mascotFile ? File.ReadAllBytes(mascotFile) : StarburstAndRobot();
        return new DailyPostArt(SocialGraphicMark.OfSvg(logo), "logo.svg", MascotCutout.Prepare(mascot), "robot");
    }

    public static TheoryData<string, int, int, string, string> Places => new()
    {
        { PostPlatforms.Facebook, 1080, 1080, "Are Your Ad Dollars Wasted?", "Stop guessing now" },
        { PostPlatforms.Instagram, 1080, 1350, "See the Real Source of Revenue", "Clarity beats confusion" },
        { PostPlatforms.LinkedIn, 1200, 1200, "Optimize Ad Spend With True Attribution", "Get budget clarity" },
        { PostPlatforms.GoogleBusiness, 1200, 900, "Stop Wasting Ad Spend Today", "Find the hidden leaks" },
    };

    [Theory]
    [MemberData(nameof(Places))]
    public void Each_place_is_drawn_at_its_size_with_one_starburst_and_the_robot_large(string place, int width, int height, string headline, string burst)
    {
        var words = new DailyPostWords(place, headline, burst, "See every sale your ads bring in, from click to customer.", Good);
        var orange = DailyPostGraphics.OrangeLine(DailyPostKinds.Problem, "Cometly");
        Assert.Null(DailyPostGraphics.Refusal(words));

        var drawn = DailyPostGraphics.Draw(words, Art());
        Assert.True(drawn.IsSuccess, drawn.Error);
        var info = new ImageMagick.MagickImageInfo(drawn.Value!.Jpeg);
        Assert.Equal(((uint)width, (uint)height), (info.Width, info.Height));
        Assert.InRange(drawn.Value.HeroShare, 0.40, 0.50);
        // One starburst: the renderer's own, filled burnt orange; the robot's was taken out of its art.
        Assert.Equal(1, OrangeAreas(drawn.Value.Jpeg, width * height / 100));

        if (Environment.GetEnvironmentVariable("DAILY_POST_GRAPHICS_DIR") is { Length: > 0 } dir)
        {
            File.WriteAllBytes(Path.Combine(dir, $"{place}-{width}x{height}.jpg"), drawn.Value.Jpeg);
            File.WriteAllText(Path.Combine(dir, $"{place}-hero.txt"), drawn.Value.HeroShare.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Theory]
    [InlineData("STOP GUESSING NOW")]
    [InlineData("FIND THE HIDDEN LEAKS")]
    [InlineData("ATTRIBUTION TRANSFORMATION")]
    public void The_starburst_words_are_sized_so_the_longest_word_fits_inside(string words)
    {
        const float room = 300;
        var size = DailyPostGraphics.BurstWordSize(words, room, 120);
        Assert.True(SocialGraphicRenderer.LongestWordEms(words) * size <= room, $"{words} at {size} is wider than {room}.");
        Assert.Equal("ONE TWO THREE FOUR FIVE SIX SEVEN", DailyPostGraphics.BurstWords("one two three four five six seven eight"));
    }

    [Fact]
    public void The_orange_line_and_the_tagline_keep_the_copy_rules_and_the_address_is_on_the_graphic_only()
    {
        foreach (var kind in DailyPostKinds.All)
            Assert.Empty(DailyPostCopyRules.CheckDrawnWords("the orange line", DailyPostGraphics.OrangeLine(kind, "Cometly")));
        Assert.Empty(DailyPostCopyRules.CheckDrawnWords("the tagline", DailyPostGraphics.Tagline));
        Assert.NotEmpty(DailyPostCopyRules.CheckDrawnWords("the orange line", "Fix It \u2014 With Cometly"));
        Assert.Equal("https://geekatyourspot.com", DailyPostGraphics.Address);
        // A caption may still never carry a link scheme.
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Caption("Read more at https://geekatyourspot.com today.\nGeek @ Your Spot can help.")), Sources));
    }

    [Fact]
    public void Words_too_long_for_the_graphic_are_refused_before_drawing() =>
        Assert.NotNull(DailyPostGraphics.Refusal(new DailyPostWords(PostPlatforms.GoogleBusiness,
            string.Concat(Enumerable.Repeat("Attribution ", 30)), "Stop Guessing", "See every sale.", Good)));

    // ----- The partner's landing page (Jeff, 9 Dec 2026) -----

    private const string Landing = "https://geekatyourspot.com/tools/marketing/ad-spend-optimization/ai-precision-lead-acquisition/cometly";

    [Fact]
    public void The_landing_line_goes_just_before_the_closing_lines_and_nothing_else_changes()
    {
        var plainLanding = DailyPostCopyRules.PlainAddress(Landing);
        Assert.DoesNotContain("https://", plainLanding, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("geekatyourspot.com/tools/marketing/ad-spend-optimization/ai-precision-lead-acquisition/cometly", plainLanding);
        var withLine = DailyPostCopyRules.WithLandingLine(Good, Landing);
        Assert.Equal(Good[..^DailyPostCopyRules.Closing.Length] + "\n\nLearn more: " + plainLanding + DailyPostCopyRules.Closing, withLine);
        Assert.DoesNotContain("https://", withLine, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(withLine, DailyPostCopyRules.WithLandingLine(withLine, Landing));
        Assert.Equal(Landing, CampaignDays.LandingOf(withLine));
        // A legacy caption carrying https:// on its Learn more line is read and upgraded cleanly to plain URL text.
        var legacyWithScheme = Good[..^DailyPostCopyRules.Closing.Length] + "\n\nLearn more: " + Landing + DailyPostCopyRules.Closing;
        Assert.Equal(Landing, CampaignDays.LandingOf(legacyWithScheme));
        Assert.Equal(withLine, DailyPostCopyRules.WithLandingLine(legacyWithScheme, Landing));
        Assert.Equal(withLine, EditedDrafts.CaptionOf(legacyWithScheme, Landing));
        Assert.Throws<ArgumentException>(() => DailyPostCopyRules.WithLandingLine(withLine, "https://geekatyourspot.com/tools/other"));
        Assert.Equal(withLine, DailyPostCopyRules.WithClosing(Good[..^DailyPostCopyRules.Closing.Length], Landing));
    }

    [Fact]
    public void Exactly_the_configured_landing_page_is_allowed_and_every_other_link_is_still_refused()
    {
        var withLine = DailyPostCopyRules.WithLandingLine(Good, Landing);
        Assert.Empty(DailyPostCopyRules.Check(Post(withLine), Sources, Landing));
        // With no landing page configured, the same line is a link and is refused.
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(withLine), Sources));
        // Another address on the line, a second link in the words, or the line missing: refused.
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(withLine), Sources, "https://geekatyourspot.com/tools/other"));
        var extra = DailyPostCopyRules.WithLandingLine(Caption("Read more at https://cometly.com today.\nGeek @ Your Spot can help small businesses."), Landing);
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(extra), Sources, Landing));
        Assert.NotEmpty(DailyPostCopyRules.Check(Post(Good), Sources, Landing));
    }

    [Fact]
    public void The_landing_line_is_added_once_however_often_the_caption_is_closed()
    {
        var words = Good[..^DailyPostCopyRules.Closing.Length];
        var once = DailyPostCopyRules.WithClosing(words, Landing);
        Assert.Equal(once, DailyPostCopyRules.WithClosing(words + DailyPostCopyRules.LandingBlock(Landing), Landing));
        Assert.Equal(once, DailyPostCopyRules.WithLandingLine(once, Landing));
        Assert.Single(Regex.Matches(once, "Learn more:"));
        Assert.Equal(Good, DailyPostCopyRules.WithClosing(words));
    }

    [Fact]
    public void A_learn_more_line_the_writer_wrote_is_refused_and_learn_more_in_a_sentence_is_not()
    {
        var stray = Caption("Learn more: cometly.com.\nGeek @ Your Spot helps small businesses see which ads pay.");
        Assert.Contains(DailyPostCopyRules.Check(Post(stray), Sources), p => p.Contains("Learn more", StringComparison.Ordinal));
        var twice = DailyPostCopyRules.WithClosing(stray[..^DailyPostCopyRules.Closing.Length], Landing);
        Assert.Contains(DailyPostCopyRules.Check(Post(twice), Sources, Landing), p => p.Contains("exactly one", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => DailyPostCopyRules.WithLandingLine(stray, Landing));

        var prose = DailyPostCopyRules.WithClosing(Good[..^DailyPostCopyRules.Closing.Length] + "\nWe can help you learn more about your ads.", Landing);
        Assert.DoesNotContain(DailyPostCopyRules.Check(Post(prose), Sources, Landing), p => p.Contains("Learn more", StringComparison.Ordinal));
    }

    [Fact]
    public void A_plan_landing_page_is_held_to_the_same_rule_as_the_caption()
    {
        var plan = new SaveDailyPostPlanCommand(Guid.NewGuid(), "https://www.cometly.com", true, 7, "America/New_York", null, Landing);
        Assert.Null(DailyPostPlanLimits.Problem(plan));
        Assert.Null(DailyPostPlanLimits.Problem(plan with { LandingUrl = null }));
        Assert.NotNull(DailyPostPlanLimits.Problem(plan with { LandingUrl = "http://geekatyourspot.com/tools/x" }));
        Assert.NotNull(DailyPostPlanLimits.Problem(plan with { LandingUrl = "https://geekatyourspot.com/tools/x#y" }));
        Assert.NotNull(DailyPostPlanLimits.Problem(plan with { LandingUrl = "https://geekatyourspot.com/" + new string('a', 2048) }));
    }

    [Fact]
    public void Migration_0128_only_adds_the_landing_page_column_and_its_check()
    {
        var script = Regex.Replace(File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository",
            "Migrations", "Sql", "0128_daily_post_plans_landing_url.sql"))), @"--[^\n]*", string.Empty);
        var statements = script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(
        [
            "ALTER TABLE content_creator.daily_post_plans ADD COLUMN IF NOT EXISTS landing_url varchar(2048) NULL",
            "ALTER TABLE content_creator.daily_post_plans DROP CONSTRAINT IF EXISTS ck_daily_post_plans_landing_url",
            "ALTER TABLE content_creator.daily_post_plans ADD CONSTRAINT ck_daily_post_plans_landing_url CHECK (landing_url IS NULL OR landing_url ~ '^https://[^[:space:][:cntrl:]]+$')",
        ], statements);
        Assert.Equal(DailyPostPlanLimits.MaxPartnerUrlCharacters, 2048);
        // The check holds what the code's rule holds: https only, no spaces.
        var check = new Regex("^https://[^\\s\\p{Cc}]+$");
        Assert.Matches(check, Landing);
        Assert.DoesNotMatch(check, "http://geekatyourspot.com/tools/x");
        Assert.DoesNotMatch(check, "https://geekatyourspot.com/tools x");
    }

    [Fact]
    public void Drawing_a_day_again_keeps_each_caption_as_it_is()
    {
        var days = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekAPI",
            "Services", "ContentCreator", "DailyPosts", "DailyPostDays.cs")));
        var redraw = Regex.Match(days, @"RedrawAsync\(DailyPostPlan plan.*?private async Task FinishAsync", RegexOptions.Singleline).Value;
        Assert.Contains("new NewDailyDraft(draft.Platform, words.Headline, draft.BodyText, mediaId,", redraw, StringComparison.Ordinal);
        Assert.DoesNotContain("WithClosing", redraw, StringComparison.Ordinal);
        Assert.DoesNotContain("WithLandingLine", redraw, StringComparison.Ordinal);
        Assert.DoesNotContain("LandingUrl", redraw, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://geekatyourspot.com/tools/x")]
    [InlineData("https://geekatyourspot.com/tools/x?y=1")]
    [InlineData("https://geekatyourspot.com/tools x")]
    [InlineData("")]
    public void A_landing_page_is_one_plain_https_address(string url) => Assert.NotNull(DailyPostCopyRules.LandingUrlProblem(url));

    [Fact]
    public void A_daily_caption_is_changed_alone_and_only_while_it_waits()
    {
        var repository = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository",
            "Repositories", "ContentCreator", "MultiAgent", "AgentRunDraftRepository.cs")));
        var update = Regex.Match(repository, @"UpdateCaptionAsync.*?UPDATE content_creator\.agent_run_drafts(.*?)RETURNING", RegexOptions.Singleline).Groups[1].Value;
        Assert.Contains("SET body_text = @BodyText,", update, StringComparison.Ordinal);
        Assert.Contains("updated_at = now()", update, StringComparison.Ordinal);
        Assert.Contains("AND method = '{AgentRunDraftMethods.DailyPost}'", update, StringComparison.Ordinal);
        Assert.Contains("AND review_state = '{DraftReviewStates.Waiting}'", update, StringComparison.Ordinal);
        Assert.DoesNotContain("media_id", update, StringComparison.Ordinal);
        Assert.DoesNotContain("title", update, StringComparison.Ordinal);
        Assert.DoesNotContain("SET review_state", update, StringComparison.Ordinal);
    }

    // ----- The partner rotation (Jeff, 9 Dec 2026) -----

    private static readonly (string Name, string Site, string Landing)[] Six =
    [
        ("GoHighLevel", "https://www.gohighlevel.com", "https://geekatyourspot.com/tools/business-operations/ai-customer-relationship-management-crm/gohighlevel"),
        ("Gusto", "https://gusto.com", "https://geekatyourspot.com/tools/accounting/tax-compliance-regulations/ai-payroll-tax/gusto"),
        ("Melio", "https://melio.com", "https://geekatyourspot.com/tools/accounting/accounts-payable/ai-payment-execution/melio"),
        ("Deel", "https://www.deel.com", "https://geekatyourspot.com/tools/accounting/tax-compliance-regulations/ai-payroll-tax/deel"),
        ("Rippling", "https://www.rippling.com", "https://geekatyourspot.com/tools/accounting/tax-compliance-regulations/ai-payroll-tax/rippling"),
        ("QuickBooks", "https://quickbooks.intuit.com", "https://geekatyourspot.com/tools/accounting/cash-flow-forecasting/ai-resource-planning/quickbooks"),
    ];

    private static readonly Guid PlanProject = Guid.Parse("d21a4796-e460-46c1-96b8-a64090fb38e4");

    private static DailyPostPlan CometlyPlan(DateOnly? startsOn) => new(
        Guid.NewGuid(), Guid.NewGuid(), PlanProject, "https://www.cometly.com", true, 7, "America/New_York", null,
        null, null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, Landing, startsOn);

    private static DailyPostRotation RotationOf(DailyPostPlan plan) => new(plan.Id, plan.RotationStartsOn, Six.Select((p, i) =>
        new DailyPostPartner(Guid.NewGuid(), plan.WorkspaceId, plan.Id, (short)i, p.Name, p.Site, p.Landing, i == 0 ? Guid.NewGuid() : null,
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)).Reverse().ToList());

    [Theory]
    [InlineData(2026, 12, 10, "GoHighLevel")]
    [InlineData(2026, 12, 11, "Gusto")]
    [InlineData(2026, 12, 12, "Melio")]
    [InlineData(2026, 12, 13, "Deel")]
    [InlineData(2026, 12, 14, "Rippling")]
    [InlineData(2026, 12, 15, "QuickBooks")]
    [InlineData(2026, 12, 16, "GoHighLevel")]
    [InlineData(2027, 1, 1, "Rippling")]
    public void From_the_start_each_day_is_the_next_partner_in_order_and_the_turn_repeats(int year, int month, int day, string partner)
    {
        var plan = CometlyPlan(new DateOnly(2026, 12, 10));
        var on = DailyPostRotationDays.PartnerOn(plan, RotationOf(plan), new DateOnly(year, month, day));
        Assert.Equal(partner, on.Name);
        var six = Six.Single(p => p.Name == partner);
        Assert.Equal((six.Site, six.Landing), (on.PartnerUrl, on.LandingUrl));
    }

    [Fact]
    public void Before_the_start_or_with_no_rotation_the_plan_writes_its_own_partner()
    {
        var plan = CometlyPlan(new DateOnly(2026, 12, 10));
        var dec9 = DailyPostRotationDays.PartnerOn(plan, RotationOf(plan), new DateOnly(2026, 12, 9));
        Assert.Equal(new DailyPostDayPartner("Cometly", "https://www.cometly.com", Landing, PlanProject), dec9);
        Assert.Equal("Cometly", DailyPostRotationDays.PartnerOn(plan, new DailyPostRotation(plan.Id, null, []), new DateOnly(2026, 12, 10)).Name);
        Assert.Equal("Cometly", DailyPostRotationDays.PartnerOn(plan, null, new DateOnly(2026, 12, 20)).Name);
        // A partner names its own project, or is grounded on the plan's.
        var rotation = RotationOf(plan);
        Assert.NotEqual(PlanProject, DailyPostRotationDays.PartnerOn(plan, rotation, new DateOnly(2026, 12, 10)).ProjectId);
        Assert.Equal(PlanProject, DailyPostRotationDays.PartnerOn(plan, rotation, new DateOnly(2026, 12, 11)).ProjectId);
        // The kinds keep their own turn: 10 December is a Prize day.
        Assert.Equal(DailyPostKinds.Prize, DailyPostKinds.On(new DateOnly(2026, 12, 10)));
    }

    public static TheoryData<string, string> SixOnEachKind()
    {
        var data = new TheoryData<string, string>();
        foreach (var (name, _, _) in Six)
            foreach (var kind in DailyPostKinds.All)
                data.Add(name, kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(SixOnEachKind))]
    public void Each_partner_name_keeps_the_copy_rules_and_fits_the_approved_graphic(string partner, string kind)
    {
        var orange = DailyPostGraphics.OrangeLine(kind, partner);
        Assert.Empty(DailyPostCopyRules.CheckDrawnWords("the orange line", orange));
        if (kind != DailyPostKinds.News) Assert.EndsWith(partner, orange, StringComparison.Ordinal);
        foreach (var place in DailyPostPlaces.All)
            Assert.Null(DailyPostGraphics.Refusal(new DailyPostWords(place, "Stop Wasting Ad Spend Today", "Find the hidden leaks",
                "See every sale your ads bring in, from click to customer.", Good)));
    }

    [Fact]
    public void A_rotation_is_held_to_its_limits()
    {
        var good = new SaveDailyPostRotationCommand(new DateOnly(2026, 12, 10), Six.Select(p => new NewDailyPostPartner(p.Name, p.Site, p.Landing)).ToList());
        Assert.Null(DailyPostRotationLimits.Problem(good));
        Assert.Null(DailyPostRotationLimits.Problem(new SaveDailyPostRotationCommand(null, [])));
        Assert.NotNull(DailyPostRotationLimits.Problem(good with { StartsOn = null }));
        Assert.NotNull(DailyPostRotationLimits.Problem(good with { Partners = [.. good.Partners!, new NewDailyPostPartner("Gusto Again", "https://www.gusto.com")] }));
        Assert.NotNull(DailyPostRotationLimits.Problem(good with { Partners = [new NewDailyPostPartner("Go\u2013HighLevel", "https://www.gohighlevel.com")] }));
        Assert.NotNull(DailyPostRotationLimits.Problem(good with { Partners = [new NewDailyPostPartner("Go-HighLevel", "https://www.gohighlevel.com")] }));
        Assert.NotNull(DailyPostRotationLimits.Problem(good with { Partners = [new NewDailyPostPartner("Gusto", "gusto.com")] }));
        Assert.NotNull(DailyPostRotationLimits.Problem(good with { Partners = [new NewDailyPostPartner("Gusto", "https://gusto.com", "http://geekatyourspot.com/x")] }));
        Assert.NotNull(DailyPostRotationLimits.Problem(good with { Partners = [new NewDailyPostPartner("Gusto", "https://gusto.com", null, Guid.Empty)] }));
    }

    [Fact]
    public void Migration_0129_only_adds_the_rotation_table_and_the_plan_start_day()
    {
        var script = Regex.Replace(File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository",
            "Migrations", "Sql", "0129_daily_post_rotation.sql"))), @"--[^\n]*", string.Empty);
        Assert.DoesNotMatch(new Regex(@"\b(DROP\s+(TABLE|COLUMN|CONSTRAINT|INDEX)|DELETE\s+FROM|UPDATE\s+[\w.]+\s+SET|TRUNCATE|RENAME|ALTER\s+COLUMN)\b", RegexOptions.IgnoreCase), script);
        Assert.Contains("CREATE TABLE IF NOT EXISTS content_creator.daily_post_partners (", script, StringComparison.Ordinal);
        Assert.Contains("REFERENCES content_creator.daily_post_plans (workspace_id, id) ON DELETE CASCADE", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE content_creator.daily_post_plans ADD COLUMN IF NOT EXISTS rotation_starts_on date NULL", script, StringComparison.Ordinal);
        Assert.Contains($"partner_name varchar({DailyPostRotationLimits.MaxNameCharacters})", script, StringComparison.Ordinal);
        Assert.Contains($"position BETWEEN 0 AND {DailyPostRotationLimits.MaxPartners - 1}", script, StringComparison.Ordinal);
        // The plan's one-enabled index stands: one plan still writes a workspace's day.
        Assert.DoesNotContain("ux_daily_post_plans_one_enabled", script, StringComparison.Ordinal);
        Assert.Equal(typeof(DateOnly?), typeof(DailyPostPlanRepository).GetNestedType("PlanRow", System.Reflection.BindingFlags.NonPublic)!
            .GetProperty("RotationStartsOn")!.PropertyType);
    }

    [Fact]
    public void A_day_is_grounded_and_closed_on_its_own_partner()
    {
        var days = File.ReadAllText(Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekAPI",
            "Services", "ContentCreator", "DailyPosts", "DailyPostDays.cs")));
        Assert.Contains("var partner = DailyPostRotationDays.PartnerOn(plan, rotation.Value, day);", days, StringComparison.Ordinal);
        Assert.Contains("writer.GroundAsync(workspace.Value, partner, kind, day, ct)", days, StringComparison.Ordinal);
        Assert.Contains("writer.WriteAsync(sources, kind, day, partner.LandingUrl, ct)", days, StringComparison.Ordinal);
        Assert.Contains("DailyPostGraphics.OrangeLine(kind, sources.PartnerName)", days, StringComparison.Ordinal);
    }
}
