using System.Reflection;
using System.Text.RegularExpressions;
using GeekApplication.Models.Repurposing;
using GeekRepository.Repositories.Repurposing;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// 0103_init_multi_agent_repurposing.sql against the code that reads and writes it, with no database: the CHECK lists against the
/// vocabularies in GeekApplication, each Dapper select list against the row it fills and the table it reads, each row against the
/// model it becomes, and the rules the plan depends on (the tenant keys, the version guard, the schema). Dapper drops a column the
/// row lacks and leaves a property the select lacks at its default without a word, so a misspelt alias is a quietly wrong value;
/// these tests are what make it a failing build. The integration suite runs the same script against a real Postgres when
/// TEST_DATABASE_URL is set.
/// </summary>
public sealed class RepurposingSchemaParityTests
{
    /// <summary>
    /// The schema's scripts, in the order they run: 0103 creates it, 0105 adds the connected accounts and what sending needs, 0109 a
    /// YouTube Short's three answers, 0110 the sign-in offers held while the person chooses.
    /// </summary>
    private static readonly string[] ScriptNames =
    [
        "0103_init_multi_agent_repurposing.sql", "0105_repurposing_social_accounts.sql", "0109_repurposing_youtube_settings.sql",
        "0110_repurposing_connect_choices.sql",
    ];

    private static string ScriptPath(string name) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", name));

    /// <summary>The scripts with their comments removed, so prose that names a rule cannot satisfy a test.</summary>
    private static string Sql => Regex.Replace(string.Join("\n", ScriptNames.Select(n => File.ReadAllText(ScriptPath(n)))), @"--[^\n]*", string.Empty);

    private static string[] Sorted(IEnumerable<string> values) => values.OrderBy(v => v, StringComparer.Ordinal).ToArray();

    private static string[] Quoted(string list) =>
        Sorted(Regex.Matches(list, "'([^']+)'").Select(m => m.Groups[1].Value));

    private static string[] CheckList(string constraint)
    {
        var match = Regex.Match(Sql, $@"CONSTRAINT\s+{constraint}\s+CHECK\s*\(\s*\w+\s+IN\s*\(([^)]*)\)");
        Assert.True(match.Success, $"{constraint} is not in the script as a CHECK ... IN (...).");
        return Quoted(match.Groups[1].Value);
    }

    /// <summary>
    /// The column names of one table: each line of its CREATE TABLE block that starts with a name and a type, and each column a later
    /// script adds to it.
    /// </summary>
    private static HashSet<string> TableColumns(string table)
    {
        var match = Regex.Match(Sql, $@"CREATE TABLE IF NOT EXISTS geek_repurposing\.{table} \((.*?)\n\);", RegexOptions.Singleline);
        Assert.True(match.Success, $"geek_repurposing.{table} is not created in the script.");
        return Regex.Matches(match.Groups[1].Value, @"^\s{4}(\w+)\s+(uuid|text|varchar|bigint|int|smallint|jsonb|timestamptz|boolean)", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Concat(Regex.Matches(Sql, $@"ALTER TABLE geek_repurposing\.{table} ADD COLUMN IF NOT EXISTS (\w+)").Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The (column, alias) pairs of a Dapper select list, a ::text cast and a table prefix aside.</summary>
    private static (string Column, string Alias)[] SelectList(string columns) =>
        Regex.Matches(columns, @"(?:\w+\.)?(\w+)(?:::text)?\s+AS\s+(\w+)")
            .Select(m => (m.Groups[1].Value, m.Groups[2].Value))
            .ToArray();

    private static string ConstantOf(Type type, string name) =>
        (string)type.GetField(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    private static Type NestedRow(Type owner, string name) =>
        owner.GetNestedType(name, BindingFlags.NonPublic | BindingFlags.Public)
        ?? throw new InvalidOperationException($"{owner.Name}.{name} is gone.");

    private static string[] Properties(Type type) =>
        Sorted(type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => p.Name));

    public static TheoryData<string, string, string, Type> SelectLists => new()
    {
        { "repurpose_workflows", ConstantOf(typeof(RepurposeWorkflowRepository), "Columns"), "WorkflowRow", typeof(RepurposeWorkflowRepository) },
        { "held_posts", ConstantOf(typeof(HeldPostRepository), "Columns"), "HeldPostRow", typeof(HeldPostRepository) },
        { "tenants", ConstantOf(typeof(RepurposingTenantRepository), "Columns"), "TenantRow", typeof(RepurposingTenantRepository) },
        { "ctas", ConstantOf(typeof(RepurposingCtaRepository), "Columns"), "CtaRow", typeof(RepurposingCtaRepository) },
        { "social_accounts", ConstantOf(typeof(SocialAccountRepository), "TokenColumns"), "TokenRow", typeof(SocialAccountRepository) },
        { "connect_choices", ConstantOf(typeof(ConnectChoiceRepository), "Columns"), "ChoiceRow", typeof(ConnectChoiceRepository) },
        {
            "workflow_step_logs",
            (string)typeof(WorkflowStepLogRepository).GetMethod("Columns", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [""])!,
            "StepLogRow",
            typeof(WorkflowStepLogRepository)
        },
    };

    [Theory]
    [MemberData(nameof(SelectLists))]
    public void Each_select_reads_every_column_of_its_table_into_a_row_property_of_the_same_name(string table, string columns, string row, Type owner)
    {
        var pairs = SelectList(columns);
        Assert.Equal(Sorted(TableColumns(table)), Sorted(pairs.Select(p => p.Column)));
        Assert.Equal(Properties(NestedRow(owner, row)), Sorted(pairs.Select(p => p.Alias)));
    }

    [Theory]
    [InlineData(typeof(RepurposeWorkflowRepository), "WorkflowRow", typeof(RepurposeWorkflow))]
    [InlineData(typeof(HeldPostRepository), "HeldPostRow", typeof(HeldPost))]
    [InlineData(typeof(RepurposingTenantRepository), "TenantRow", typeof(RepurposingTenant))]
    [InlineData(typeof(RepurposingCtaRepository), "CtaRow", typeof(RepurposingCta))]
    [InlineData(typeof(SocialAccountRepository), "TokenRow", typeof(SocialAccountTokens))]
    [InlineData(typeof(ConnectChoiceRepository), "ChoiceRow", typeof(HeldConnectChoice))]
    [InlineData(typeof(WorkflowStepLogRepository), "StepLogRow", typeof(WorkflowStepLog))]
    public void Each_row_becomes_a_model_with_the_same_fields(Type owner, string row, Type model) =>
        Assert.Equal(Properties(model), Properties(NestedRow(owner, row)));

    [Fact]
    public void The_check_lists_match_the_vocabularies_the_code_uses()
    {
        Assert.Equal(Sorted(RepurposeSourceTypes.All), CheckList("ck_repurpose_workflows_source_type"));
        Assert.Equal(Sorted(RepurposeWorkflowStatuses.All), CheckList("ck_repurpose_workflows_status"));
        Assert.Equal(Sorted(SocialAccountPlatforms.All), CheckList("ck_social_accounts_platform"));
        Assert.Equal(Sorted(SocialAccountPlatforms.All), CheckList("ck_connect_choices_platform"));
        Assert.Equal(Sorted(SocialAccountStatuses.All), CheckList("ck_social_accounts_status"));
        Assert.Equal(Sorted(RepurposeWorkflowSteps.All), CheckList("ck_repurpose_workflows_current_step"));
        Assert.Equal(Sorted(WorkflowStepLogStatuses.All), CheckList("ck_workflow_step_logs_status"));
        Assert.Equal(Sorted(RepurposeWorkflowSteps.All), CheckList("ck_workflow_step_logs_step"));
        Assert.Equal(Sorted(HeldPostStatuses.All), CheckList("ck_held_posts_status"));
        Assert.Equal(Sorted(HeldPostPlatforms.All), CheckList("ck_held_posts_platform"));
        Assert.Equal(Sorted(HeldPostTypes.All), CheckList("ck_held_posts_post_type"));
        Assert.Equal(Sorted(YouTubePrivacies.All), CheckList("ck_held_posts_youtube_privacy"));

        var failureStep = Regex.Match(Sql, @"ck_repurpose_workflows_failure_step\s+CHECK\s*\(\s*failure_step\s+IS\s+NULL\s+OR\s+failure_step\s+IN\s*\(([^)]*)\)");
        Assert.True(failureStep.Success, "ck_repurpose_workflows_failure_step is not in the script.");
        Assert.Equal(Sorted(RepurposeWorkflowSteps.All), Quoted(failureStep.Groups[1].Value));
    }

    [Fact]
    public void The_steps_run_in_the_order_the_directive_lists_them()
    {
        Assert.Equal(
            ["pending", "vps_transcription", "ingestion_agent", "parallel_generation", "vps_ffmpeg_slicing", "channel_qa_agent", "planner_insertion", "done"],
            RepurposeWorkflowSteps.All);
    }

    [Fact]
    public void The_database_holds_the_same_network_pairs_as_the_code()
    {
        var check = Regex.Match(Sql, @"ck_held_posts_platform_fits\s+CHECK\s*\((.*?)\)\s*,\s*\n", RegexOptions.Singleline);
        Assert.True(check.Success, "ck_held_posts_platform_fits is not in the script.");

        var allowed = new HashSet<(string Type, string Platform)>();
        foreach (Match clause in Regex.Matches(check.Groups[1].Value,
                     @"\(post_type\s+(?:IN\s*\(([^)]*)\)|=\s*'(\w+)')\s+AND\s+platform\s+(?:IN\s*\(([^)]*)\)|=\s*'(\w+)')\)"))
        {
            var types = clause.Groups[1].Success ? Quoted(clause.Groups[1].Value) : [clause.Groups[2].Value];
            var platforms = clause.Groups[3].Success ? Quoted(clause.Groups[3].Value) : [clause.Groups[4].Value];
            foreach (var type in types)
                foreach (var platform in platforms)
                    allowed.Add((type, platform));
        }

        Assert.Equal(7, allowed.Count);
        foreach (var type in HeldPostTypes.All)
            foreach (var platform in HeldPostPlatforms.All)
                Assert.Equal(allowed.Contains((type, platform)), HeldPostTypes.Fits(type, platform));
    }

    [Fact]
    public void No_row_can_point_at_another_tenants_workflow()
    {
        Assert.Matches(@"ux_repurpose_workflows_tenant_id\s+ON\s+geek_repurposing\.repurpose_workflows\s*\(tenant_id,\s*id\)", Sql);
        Assert.Matches(
            @"fk_workflow_step_logs_workflow_tenant\s+FOREIGN KEY\s*\(tenant_id,\s*workflow_id\)\s+REFERENCES\s+geek_repurposing\.repurpose_workflows\s*\(tenant_id,\s*id\)\s+ON DELETE CASCADE",
            Sql);

        // A post outlives its workflow, and its tenant is never nulled with it.
        Assert.Matches(
            @"fk_held_posts_workflow_tenant\s+FOREIGN KEY\s*\(tenant_id,\s*workflow_id\)\s+REFERENCES\s+geek_repurposing\.repurpose_workflows\s*\(tenant_id,\s*id\)\s+ON DELETE SET NULL\s*\(workflow_id\)",
            Sql);
    }

    [Fact]
    public void The_script_refuses_a_server_older_than_postgres_15() =>
        Assert.Matches(@"current_setting\('server_version_num'\)::int\s*<\s*150000\s+THEN\s+RAISE EXCEPTION", Sql);

    [Fact]
    public void Everything_lives_in_geek_repurposing_and_the_script_can_run_twice()
    {
        Assert.DoesNotMatch(@"CREATE TABLE(?! IF NOT EXISTS geek_repurposing\.)", Sql);
        Assert.DoesNotMatch(@"CREATE (UNIQUE )?INDEX(?! IF NOT EXISTS)", Sql);
        Assert.DoesNotMatch(@"CREATE TRIGGER", Sql);
        Assert.DoesNotMatch(@"CREATE FUNCTION", Sql);
        Assert.DoesNotMatch(@"EXECUTE FUNCTION (?!geek_repurposing\.)", Sql);
        Assert.Matches(@"CREATE OR REPLACE FUNCTION geek_repurposing\.set_row_updated_at\(\)", Sql);
        Assert.Matches(@"CREATE SCHEMA IF NOT EXISTS geek_repurposing;", Sql);
    }

    [Fact]
    public void A_cta_is_a_labelled_purposed_https_address_of_one_tenant_and_its_widths_are_the_codes()
    {
        Assert.Matches(@"tenant_id\s+uuid\s+NOT NULL REFERENCES geek_repurposing\.tenants \(id\) ON DELETE CASCADE,\s+label\s+varchar\(120\)", Sql);
        Assert.Matches($@"label\s+varchar\({RepurposingLimits.MaxCtaLabelCharacters}\)\s+NOT NULL", Sql);
        Assert.Matches($@"purpose\s+varchar\({RepurposingLimits.MaxCtaPurposeCharacters}\)\s+NOT NULL", Sql);
        Assert.Matches($@"target_url\s+varchar\({RepurposingLimits.MaxCtaUrlCharacters}\)\s+NOT NULL", Sql);
        Assert.Matches(@"ck_ctas_target_url\s+CHECK\s*\(target_url LIKE 'https://_%'\)", Sql);
    }

    [Fact]
    public void A_held_workflow_carries_its_lock_and_only_a_held_one_does()
    {
        Assert.Matches(@"ck_repurpose_workflows_lock\s+CHECK\s*\(\s*\(worker_lock_id IS NULL\)\s*=\s*\(locked_until IS NULL\)\s*\)", Sql);
        Assert.Matches(@"ck_repurpose_workflows_held\s+CHECK\s*\(\s*\(status = 'in_progress'\)\s*=\s*\(worker_lock_id IS NOT NULL\)\s*\)", Sql);
        Assert.Equal("in_progress", RepurposeWorkflowStatuses.InProgress);
    }

    [Fact]
    public void Every_failure_is_stored_with_what_failed()
    {
        Assert.Matches(@"ck_repurpose_workflows_failed\s+CHECK\s*\(\s*status <> 'failed' OR \(failure_step IS NOT NULL AND error_message IS NOT NULL", Sql);
        Assert.Matches(@"ck_workflow_step_logs_failed\s+CHECK\s*\(\s*status <> 'failed' OR \(error_details IS NOT NULL", Sql);
        Assert.Matches(@"ck_held_posts_failed\s+CHECK\s*\(\s*status <> 'failed' OR \(error_message IS NOT NULL", Sql);
    }

    [Fact]
    public void A_youtube_shorts_three_answers_are_typed_columns_held_by_state_and_nothing_else_has_any()
    {
        Assert.Matches(@"ADD COLUMN IF NOT EXISTS youtube_privacy varchar\(16\) NULL;", Sql);
        Assert.Matches(@"ADD COLUMN IF NOT EXISTS youtube_made_for_kids boolean NULL;", Sql);
        Assert.Matches(@"ADD COLUMN IF NOT EXISTS youtube_altered_content boolean NULL;", Sql);

        var check = Regex.Match(Sql, @"CONSTRAINT ck_held_posts_youtube_settings CHECK \((.*?)END\);", RegexOptions.Singleline);
        Assert.True(check.Success, "ck_held_posts_youtube_settings is not in the script.");
        var rule = Regex.Replace(check.Groups[1].Value, @"\s+", " ");
        Assert.Contains("WHEN post_type <> 'short_video' OR platform <> 'youtube' OR status = 'draft' THEN youtube_privacy IS NULL AND youtube_made_for_kids IS NULL AND youtube_altered_content IS NULL", rule, StringComparison.Ordinal);
        Assert.Contains("WHEN status IN ('scheduled', 'publishing', 'published') THEN youtube_privacy IS NOT NULL AND youtube_made_for_kids IS NOT NULL AND youtube_altered_content IS NOT NULL", rule, StringComparison.Ordinal);
        Assert.Equal((HeldPostTypes.ShortVideo, HeldPostPlatforms.YouTube), ("short_video", "youtube"));
    }

    [Fact]
    public void Every_write_that_returns_a_post_to_draft_clears_its_youtube_answers()
    {
        var repositories = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Repositories", "Repurposing"));
        var drafts = Directory.GetFiles(repositories, "*.cs")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"SET status = 'draft',(.*?)WHERE", RegexOptions.Singleline).Select(m => m.Groups[1].Value))
            .ToList();

        Assert.Equal(2, drafts.Count);
        Assert.All(drafts, set =>
        {
            Assert.Contains("youtube_privacy = NULL", set, StringComparison.Ordinal);
            Assert.Contains("youtube_made_for_kids = NULL", set, StringComparison.Ordinal);
            Assert.Contains("youtube_altered_content = NULL", set, StringComparison.Ordinal);
        });
    }
}
