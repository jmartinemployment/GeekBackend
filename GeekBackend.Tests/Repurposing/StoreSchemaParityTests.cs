using System.Reflection;
using System.Text.RegularExpressions;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekRepository.Repositories.ContentCreator.MultiAgent;
using GeekRepository.Repositories.Publishing;
using GeekRepository.Repositories.Workspaces;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The schema as 0113 leaves it, read from the scripts that made it, against the code that reads and writes it, with no database.
/// 0103, 0105, 0109 and 0110 made geek_repurposing; 0113 moves its tables to content_creator, geek_publishing and geek_workspaces,
/// renames tenant_id to workspace_id and a step's workflow_id to run_id, renames each constraint and index by one rule, and splits
/// held_posts into drafts and posts. These tests hold that rule to every old name, each Dapper select list to the columns its table has
/// after the move, each row to its model, and every CHECK list to the vocabulary in GeekApplication. Dapper drops a column the row lacks
/// and leaves a property the select lacks at its default without a word, so a misspelt alias is a quietly wrong value; these tests are
/// what make it a failing build.
/// </summary>
public sealed class StoreSchemaParityTests
{
    private static readonly string[] EarlierScriptNames =
    [
        "0103_init_multi_agent_repurposing.sql", "0105_repurposing_social_accounts.sql", "0109_repurposing_youtube_settings.sql",
        "0110_repurposing_connect_choices.sql",
    ];

    private const string RestructureName = "0113_content_creator_runs_and_publishing_posts.sql";

    /// <summary>Scripts after 0113 that change the moved tables: their added columns and re-added checks are the schema as it now stands.</summary>
    private static readonly string[] LaterScriptNames = ["0115_geek_social_demo.sql", ShortFormName, DemoDataName, "0121_post_failure_kind.sql", "0122_workspace_operator.sql", "0123_workspace_logos.sql", "0124_account_rules.sql", "0125_draft_graphic.sql", "0126_logos_folder.sql", DailyPostsName, "0128_daily_post_plans_landing_url.sql", "0129_daily_post_rotation.sql", "0130_google_business_accounts.sql", "0131_campaign_drafts.sql", "0132_post_metrics.sql", "0133_draft_publish_state.sql", "0134_daily_draft_planned_at.sql", "0135_draft_written_for.sql", "0137_publishing_hardening_and_v1_bridge.sql", "0138_workspace_rbac_and_approvals.sql", "0139_publishing_polish_and_quota.sql", "0140_brand_design_tokens_and_carousel_specs.sql", "0143_inbox_triage_and_reply_drafts.sql", "0147_google_business_posts.sql", "0153_publishing_long_form_and_linkedin_video.sql", "0201_carousel_multi_photo_and_slide_media.sql", "0205_threads_accounts_and_posts.sql", "0206_instagram_direct_accounts.sql"];

    private const string DailyPostsName = "0127_daily_post_drafts.sql";

    private const string ShortFormName = "0116_short_form_types_and_places.sql";

    private const string DemoDataName = "0117_demo_data.sql";

    private static string ScriptPath(string name) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", name));

    /// <summary>A script with its comments removed, so prose that names a rule cannot satisfy a test.</summary>
    private static string Stripped(string text) => Regex.Replace(text, @"--[^\n]*", string.Empty);

    /// <summary>geek_repurposing as it stood before 0113.</summary>
    private static string Earlier => Stripped(string.Join("\n", EarlierScriptNames.Select(n => File.ReadAllText(ScriptPath(n)))));

    private static string Restructure => Stripped(File.ReadAllText(ScriptPath(RestructureName)));

    private static string Later => Stripped(string.Join("\n", LaterScriptNames.Select(n => File.ReadAllText(ScriptPath(n)))));

    /// <summary>One script, its comments taken out.</summary>
    private static string Script(string name) => Stripped(File.ReadAllText(ScriptPath(name)));

    private static string[] Sorted(IEnumerable<string> values) => values.OrderBy(v => v, StringComparer.Ordinal).ToArray();

    private static string[] Quoted(string list) => Sorted(Regex.Matches(list, "'([^']+)'").Select(m => m.Groups[1].Value));

    private static string OneLine(string text) => Regex.Replace(text, @"\s+", " ").Trim();

    // ----- The moves -----

    /// <summary>A geek_repurposing table 0113 moves, with the schema and name it has after.</summary>
    private sealed record Moved(string OldTable, string Schema, string Table);

    private static readonly Moved[] MovedTables =
    [
        new("tenants", "geek_workspaces", "workspaces"),
        new("repurpose_workflows", "content_creator", "agent_runs"),
        new("workflow_step_logs", "content_creator", "agent_run_steps"),
        new("ctas", "content_creator", "ctas"),
        new("social_accounts", "geek_publishing", "social_accounts"),
        new("connect_choices", "geek_publishing", "connect_choices"),
    ];

    private static Moved MovedTo(string table) => MovedTables.Single(m => m.Table == table);

    [Fact]
    public void Each_table_but_held_posts_is_moved_out_of_geek_repurposing_and_held_posts_is_kept()
    {
        foreach (var moved in MovedTables)
        {
            Assert.Contains($"ALTER TABLE geek_repurposing.{moved.OldTable} SET SCHEMA {moved.Schema};", Restructure, StringComparison.Ordinal);
            if (moved.OldTable != moved.Table)
                Assert.Contains($"ALTER TABLE {moved.Schema}.{moved.OldTable} RENAME TO {moved.Table};", Restructure, StringComparison.Ordinal);
            Assert.Contains($"SELECT pg_temp.rename_constraints_and_indexes_0113('{moved.Schema}.{moved.Table}');", Restructure, StringComparison.Ordinal);
        }

        Assert.Equal(
            Sorted(MovedTables.Select(m => m.OldTable).Append("held_posts")),
            Sorted(Regex.Matches(Earlier, @"CREATE TABLE IF NOT EXISTS geek_repurposing\.(\w+)").Select(m => m.Groups[1].Value)));
        Assert.DoesNotMatch(@"DROP TABLE", Restructure);
        Assert.DoesNotMatch(@"DROP SCHEMA", Restructure);
        Assert.Matches(@"FROM pg_constraint WHERE conrelid = 'geek_repurposing\.held_posts'::regclass AND contype = 'f'", Restructure);
        Assert.Matches(@"ALTER TABLE geek_repurposing\.held_posts DROP CONSTRAINT %I", Restructure);
    }

    [Fact]
    public void The_new_tables_live_in_their_owners_schemas_and_the_scripts_helpers_go_with_it()
    {
        foreach (var schema in new[] { "content_creator", "geek_publishing", "geek_workspaces" })
            Assert.Contains($"CREATE SCHEMA IF NOT EXISTS {schema};", Restructure, StringComparison.Ordinal);
        Assert.Equal(
            ["content_creator.agent_run_drafts", "geek_publishing.posts"],
            Sorted(Regex.Matches(Restructure, @"CREATE TABLE (\w+\.\w+)").Select(m => m.Groups[1].Value)));
        Assert.Matches(@"DROP FUNCTION pg_temp\.rename_constraints_and_indexes_0113\(regclass\);\s*DROP FUNCTION pg_temp\.renamed_0113\(text\);\s*$", Restructure);
    }

    [Fact]
    public void Every_trigger_0113_makes_runs_its_own_schemas_function_and_replaces_the_old_one()
    {
        var triggers = Regex.Matches(Restructure, @"CREATE TRIGGER (\w+)\s+BEFORE UPDATE ON (\w+)\.(\w+)\s+FOR EACH ROW EXECUTE FUNCTION (\w+)\.set_row_updated_at\(\);")
            .Select(m => (Trigger: m.Groups[1].Value, Schema: m.Groups[2].Value, Table: m.Groups[3].Value, Function: m.Groups[4].Value))
            .ToList();

        Assert.Equal(
            ["agent_run_drafts", "agent_runs", "ctas", "posts", "social_accounts"],
            Sorted(triggers.Select(t => t.Table)));
        Assert.All(triggers, t =>
        {
            Assert.Equal(t.Schema, t.Function);
            Assert.Equal($"trg_{t.Table}_updated_at", t.Trigger);
        });
        foreach (var old in new[] { "trg_repurpose_workflows_updated_at", "trg_ctas_updated_at", "trg_social_accounts_updated_at" })
            Assert.Matches($@"DROP TRIGGER {old} ON \w+\.\w+;", Restructure);
        Assert.Matches(@"CREATE OR REPLACE FUNCTION content_creator\.set_row_updated_at\(\)", Restructure);
        Assert.Matches(@"CREATE OR REPLACE FUNCTION geek_publishing\.set_row_updated_at\(\)", Restructure);
    }

    // ----- The renaming rule -----

    /// <summary>
    /// pg_temp.renamed_0113, read out of 0113 and run here as Postgres runs it: each regexp_replace in turn, innermost first, replacing
    /// only the first match (no 'g' flag).
    /// </summary>
    private static string Renamed(string name)
    {
        var body = Regex.Match(Restructure, @"CREATE FUNCTION pg_temp\.renamed_0113\(old_name text\).*?\$\$(.*?)\$\$;", RegexOptions.Singleline);
        Assert.True(body.Success, "pg_temp.renamed_0113 is not in 0113.");
        var steps = Regex.Matches(body.Groups[1].Value, @"'([^']*)',\s*'([^']*)'\)").ToList();
        Assert.Equal(Regex.Matches(body.Groups[1].Value, "regexp_replace").Count, steps.Count);
        foreach (var step in steps)
        {
            var replacement = Regex.Replace(step.Groups[2].Value, @"\\(\d)", m => "${" + m.Groups[1].Value + "}");
            name = new Regex(step.Groups[1].Value).Replace(name, replacement, 1);
        }
        return name;
    }

    public static TheoryData<string, string> Renames => new()
    {
        { "chk_repurpose_source_valid", "ck_agent_runs_source" },
        { "ck_repurpose_workflows_source_type", "ck_agent_runs_source_type" },
        { "ux_repurpose_workflows_tenant_id", "ux_agent_runs_workspace_id" },
        { "ix_repurpose_workflows_tenant_status", "ix_agent_runs_workspace_status" },
        { "repurpose_workflows_pkey", "agent_runs_pkey" },
        { "repurpose_workflows_tenant_id_fkey", "agent_runs_workspace_id_fkey" },
        { "repurpose_workflows_tenant_id_not_null", "agent_runs_workspace_id_not_null" },
        { "fk_workflow_step_logs_workflow_tenant", "fk_agent_run_steps_run" },
        { "ix_workflow_step_logs_workflow", "ix_agent_run_steps_run" },
        { "workflow_step_logs_workflow_id_not_null", "agent_run_steps_run_id_not_null" },
        { "ux_workflow_step_logs_seq", "ux_agent_run_steps_seq" },
        { "tenants_pkey", "workspaces_pkey" },
        { "ck_repurposing_tenants_name", "ck_workspaces_name" },
        { "ux_repurposing_tenants_owner", "ux_workspaces_owner" },
        { "ctas_tenant_id_fkey", "ctas_workspace_id_fkey" },
        { "ix_ctas_tenant_active", "ix_ctas_workspace_active" },
        { "uq_social_accounts_tenant_id", "uq_social_accounts_workspace_id" },
        { "ix_social_accounts_tenant", "ix_social_accounts_workspace" },
        { "ck_social_accounts_platform", "ck_social_accounts_platform" },
        { "connect_choices_tenant_id_fkey", "connect_choices_workspace_id_fkey" },
    };

    [Theory]
    [MemberData(nameof(Renames))]
    public void The_rule_renames_an_old_name_to_the_new_one(string old, string renamed) => Assert.Equal(renamed, Renamed(old));

    /// <summary>
    /// Every name a moved table had before 0113: its named constraints and indexes, and the ones Postgres named itself (the primary
    /// key, an inline foreign key, and each NOT NULL, which Postgres 18 keeps as a named constraint).
    /// </summary>
    private static IReadOnlyList<(string Table, string Name)> OldNames()
    {
        var names = new List<(string, string)>();
        foreach (var moved in MovedTables)
        {
            var block = CreateBlock(Earlier, $"geek_repurposing.{moved.OldTable}", ifNotExists: true);
            names.AddRange(Regex.Matches(block, @"CONSTRAINT (\w+)").Select(m => (moved.OldTable, m.Groups[1].Value)));
            names.AddRange(Regex.Matches(Earlier, $@"CREATE (?:UNIQUE )?INDEX IF NOT EXISTS (\w+)\s+ON geek_repurposing\.{moved.OldTable} ")
                .Select(m => (moved.OldTable, m.Groups[1].Value)));
            names.Add((moved.OldTable, $"{moved.OldTable}_pkey"));
            names.AddRange(Regex.Matches(block, @"^\s{4}(\w+)\s+uuid\s+NOT NULL REFERENCES", RegexOptions.Multiline)
                .Select(m => (moved.OldTable, $"{moved.OldTable}_{m.Groups[1].Value}_fkey")));
            names.AddRange(Regex.Matches(block, @"^\s{4}(\w+)\s+[\w\[\]()]+\s+(?:PRIMARY KEY|NOT NULL|GENERATED)", RegexOptions.Multiline)
                .Select(m => (moved.OldTable, $"{moved.OldTable}_{m.Groups[1].Value}_not_null")));
        }
        return names;
    }

    [Fact]
    public void No_moved_tables_name_keeps_an_old_word_after_the_rule()
    {
        var left = OldNames()
            .Select(n => Renamed(n.Name))
            .Where(name => Regex.IsMatch(name, "tenant|workflow|repurpos"))
            .ToList();

        Assert.NotEmpty(OldNames());
        Assert.Empty(left);
    }

    [Fact]
    public void No_two_names_in_a_schema_are_the_same_after_the_rule()
    {
        // Indexes (and so primary keys and unique constraints) share one namespace per schema; constraints are unique per table.
        foreach (var schema in MovedTables.Select(m => m.Schema).Distinct())
        {
            var renamedIndexes = OldNames()
                .Where(n => MovedTables.Single(m => m.OldTable == n.Table).Schema == schema)
                .Where(n => n.Name.StartsWith("ix_", StringComparison.Ordinal) || n.Name.StartsWith("ux_", StringComparison.Ordinal)
                            || n.Name.StartsWith("uq_", StringComparison.Ordinal) || n.Name.EndsWith("_pkey", StringComparison.Ordinal))
                .Select(n => Renamed(n.Name));
            var created = Regex.Matches(Restructure, $@"CREATE (?:UNIQUE )?INDEX (\w+)\s+ON {schema}\.").Select(m => m.Groups[1].Value)
                .Concat(Regex.Matches(Restructure, $@"CREATE TABLE {schema}\.(\w+)").Select(m => $"{m.Groups[1].Value}_pkey"))
                .Concat(Regex.Matches(CreatedTablesOf(schema), @"CONSTRAINT (uq_\w+) UNIQUE").Select(m => m.Groups[1].Value));
            var all = renamedIndexes.Concat(created).ToList();
            Assert.Equal(all.Count, all.Distinct(StringComparer.Ordinal).Count());
        }

        foreach (var moved in MovedTables)
        {
            var mine = OldNames().Where(n => n.Table == moved.OldTable).Select(n => Renamed(n.Name))
                .Concat(Regex.Matches(Restructure, $@"ALTER TABLE {moved.Schema}\.{moved.Table} ADD CONSTRAINT (\w+)").Select(m => m.Groups[1].Value))
                .ToList();
            Assert.Equal(mine.Count, mine.Distinct(StringComparer.Ordinal).Count());
        }
    }

    // ----- Columns, select lists and rows -----

    private static string CreateBlock(string sql, string qualifiedTable, bool ifNotExists)
    {
        var match = Regex.Match(sql, $@"CREATE TABLE {(ifNotExists ? "IF NOT EXISTS " : "")}{Regex.Escape(qualifiedTable)} \((.*?)\n\);", RegexOptions.Singleline);
        Assert.True(match.Success, $"{qualifiedTable} is not created in the script.");
        return match.Groups[1].Value;
    }

    private static string CreatedTablesOf(string schema) => string.Join("\n",
        Regex.Matches(Restructure, $@"CREATE TABLE {schema}\.\w+ \((.*?)\n\);", RegexOptions.Singleline).Select(m => m.Groups[1].Value));

    private static IEnumerable<string> ColumnsOf(string block) =>
        Regex.Matches(block, @"^\s{4}(\w+)\s+(uuid|text|varchar|bigint|int|smallint|jsonb|timestamptz|boolean|bytea|date)", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Where(name => name != "CONSTRAINT");

    /// <summary>
    /// A table's columns as they now stand: one a later script creates, from its CREATE TABLE; any other as 0113 leaves it; either with
    /// the columns the later scripts add.
    /// </summary>
    private static HashSet<string> TableColumns(string schema, string table)
    {
        var columns = Regex.IsMatch(Later, $@"CREATE TABLE IF NOT EXISTS {schema}\.{table} \(")
            ? ColumnsOf(CreateBlock(Later, $"{schema}.{table}", ifNotExists: true)).ToHashSet(StringComparer.Ordinal)
            : ColumnsAfter0113(schema, table);
        columns.UnionWith(Regex.Matches(Later, $@"ALTER TABLE {schema}\.{table} ADD COLUMN IF NOT EXISTS (\w+)").Select(m => m.Groups[1].Value));
        return columns;
    }

    /// <summary>
    /// A table's columns after 0113: a created table's from its CREATE TABLE; a moved table's from the scripts that made it, with
    /// 0113's column renames and additions applied.
    /// </summary>
    private static HashSet<string> ColumnsAfter0113(string schema, string table)
    {
        if (Regex.IsMatch(Restructure, $@"CREATE TABLE {schema}\.{table} \("))
            return ColumnsOf(CreateBlock(Restructure, $"{schema}.{table}", ifNotExists: false)).ToHashSet(StringComparer.Ordinal);

        var moved = MovedTo(table);
        var columns = ColumnsOf(CreateBlock(Earlier, $"geek_repurposing.{moved.OldTable}", ifNotExists: true))
            .Concat(Regex.Matches(Earlier, $@"ALTER TABLE geek_repurposing\.{moved.OldTable} ADD COLUMN IF NOT EXISTS (\w+)").Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);
        foreach (Match rename in Regex.Matches(Restructure, $@"ALTER TABLE {schema}\.{table} RENAME COLUMN (\w+) TO (\w+);"))
        {
            Assert.True(columns.Remove(rename.Groups[1].Value), $"{table} has no {rename.Groups[1].Value} to rename.");
            columns.Add(rename.Groups[2].Value);
        }
        columns.UnionWith(Regex.Matches(Restructure, $@"ALTER TABLE {schema}\.{table} ADD COLUMN (\w+)").Select(m => m.Groups[1].Value));
        return columns;
    }

    [Fact]
    public void No_table_has_a_tenant_or_workflow_column_after_0113()
    {
        foreach (var moved in MovedTables)
            Assert.DoesNotContain(TableColumns(moved.Schema, moved.Table), c => c.Contains("tenant", StringComparison.Ordinal) || c.Contains("workflow", StringComparison.Ordinal));
        Assert.Contains("run_id", TableColumns("content_creator", "agent_run_steps"));
        Assert.Contains("method", TableColumns("content_creator", "agent_runs"));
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

    public static TheoryData<string, string, string, string, Type> SelectLists => new()
    {
        { "content_creator", "agent_runs", ConstantOf(typeof(AgentRunRepository), "Columns"), "AgentRunRow", typeof(AgentRunRepository) },
        { "content_creator", "agent_run_drafts", ConstantOf(typeof(AgentRunDraftRepository), "Columns"), "DraftRow", typeof(AgentRunDraftRepository) },
        { "content_creator", "ctas", ConstantOf(typeof(CtaRepository), "Columns"), "CtaRow", typeof(CtaRepository) },
        {
            "content_creator", "agent_run_steps",
            (string)typeof(AgentRunStepRepository).GetMethod("Columns", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [""])!,
            "StepRow", typeof(AgentRunStepRepository)
        },
        { "geek_publishing", "posts", ConstantOf(typeof(PostRepository), "Columns"), "PostRow", typeof(PostRepository) },
        { "geek_publishing", "social_accounts", ConstantOf(typeof(SocialAccountRepository), "TokenColumns"), "TokenRow", typeof(SocialAccountRepository) },
        { "geek_publishing", "connect_choices", ConstantOf(typeof(ConnectChoiceRepository), "Columns"), "ChoiceRow", typeof(ConnectChoiceRepository) },
        { "geek_workspaces", "workspaces", ConstantOf(typeof(GeekWorkspaceRepository), "Columns"), "WorkspaceRow", typeof(GeekWorkspaceRepository) },
        { "content_creator", "project_marks", ConstantOf(typeof(ProjectMarkRepository), "Columns"), "MarkRow", typeof(ProjectMarkRepository) },
        { "content_creator", "daily_post_plans", ConstantOf(typeof(DailyPostPlanRepository), "Columns"), "PlanRow", typeof(DailyPostPlanRepository) },
        { "content_creator", "daily_post_partners", ConstantOf(typeof(DailyPostPlanRepository), "PartnerColumns"), "PartnerRow", typeof(DailyPostPlanRepository) },
    };

    [Theory]
    [MemberData(nameof(SelectLists))]
    public void Each_select_reads_every_column_of_its_table_into_a_row_property_of_the_same_name(
        string schema, string table, string columns, string row, Type owner)
    {
        var pairs = SelectList(columns);
        Assert.Equal(Sorted(TableColumns(schema, table)), Sorted(pairs.Select(p => p.Column)));
        Assert.Equal(Properties(NestedRow(owner, row)), Sorted(pairs.Select(p => p.Alias)));
    }

    [Theory]
    [InlineData(typeof(AgentRunRepository), "AgentRunRow", typeof(AgentRun))]
    [InlineData(typeof(AgentRunDraftRepository), "DraftRow", typeof(AgentRunDraft))]
    [InlineData(typeof(PostRepository), "PostRow", typeof(Post))]
    [InlineData(typeof(GeekWorkspaceRepository), "WorkspaceRow", typeof(Workspace))]
    [InlineData(typeof(CtaRepository), "CtaRow", typeof(Cta))]
    [InlineData(typeof(SocialAccountRepository), "TokenRow", typeof(SocialAccountTokens))]
    [InlineData(typeof(SocialAccountRepository), "ViewRow", typeof(SocialAccount))]
    [InlineData(typeof(ConnectChoiceRepository), "ChoiceRow", typeof(HeldConnectChoice))]
    [InlineData(typeof(AgentRunStepRepository), "StepRow", typeof(AgentRunStep))]
    [InlineData(typeof(ProjectMarkRepository), "MarkRow", typeof(ProjectMark))]
    [InlineData(typeof(DailyPostPlanRepository), "PlanRow", typeof(DailyPostPlan))]
    [InlineData(typeof(DailyPostPlanRepository), "PartnerRow", typeof(DailyPostPartner))]
    public void Each_row_becomes_a_model_with_the_same_fields(Type owner, string row, Type model) =>
        Assert.Equal(Properties(model), Properties(NestedRow(owner, row)));

    [Fact]
    public void Nothing_in_geek_repository_reads_or_writes_geek_repurposing_and_the_moved_stores_know_no_tenant()
    {
        var repositories = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Repositories"));
        var everywhere = Directory.GetFiles(repositories, "*.cs", SearchOption.AllDirectories)
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"geek_repurposing"))
            .Select(file => Path.GetRelativePath(repositories, file));
        // CRM, Voice and Social have tenants of their own; the moved stores have none.
        var moved = new[] { "Workspaces", Path.Combine("ContentCreator", "MultiAgent"), "Publishing" }
            .SelectMany(folder => Directory.GetFiles(Path.Combine(repositories, folder), "*.cs", SearchOption.AllDirectories))
            .Where(file => Regex.IsMatch(File.ReadAllText(file), @"tenant", RegexOptions.IgnoreCase))
            .Select(file => Path.GetRelativePath(repositories, file));

        Assert.Empty(everywhere.Concat(moved));
    }

    // ----- CHECK lists against the vocabularies -----

    /// <summary>
    /// The text of a CHECK as it now stands: the last a later script adds again under that name, one 0113 writes under it, or one the
    /// earlier scripts wrote under the old name the rule renames to it.
    /// </summary>
    private static string Check(string name)
    {
        var pattern = @"CONSTRAINT\s+{0}\s+CHECK\s*\((.*?)\)\s*(?:,\s*\n|\n\);|;)";
        var readded = Regex.Matches(Later, string.Format(pattern, name), RegexOptions.Singleline).LastOrDefault();
        if (readded is not null) return readded.Groups[1].Value;

        var created = Regex.Match(Restructure, string.Format(pattern, name), RegexOptions.Singleline);
        if (created.Success) return created.Groups[1].Value;

        var old = OldNames().Select(n => n.Name).Where(n => Renamed(n) == name).ToList();
        Assert.True(old.Count == 1, $"{name} is neither written by 0113 nor renamed to by its rule.");
        var earlier = Regex.Match(Earlier, string.Format(pattern, old[0]), RegexOptions.Singleline);
        Assert.True(earlier.Success, $"{old[0]} (renamed {name}) is not a CHECK in the earlier scripts.");
        return earlier.Groups[1].Value;
    }

    private static string[] CheckList(string name)
    {
        var match = Regex.Match(Check(name), @"^\s*\w+\s+IN\s*\(([^)]*)\)\s*$", RegexOptions.Singleline);
        Assert.True(match.Success, $"{name} is not a CHECK ... IN (...).");
        return Quoted(match.Groups[1].Value);
    }

    [Fact]
    public void The_check_lists_match_the_vocabularies_the_code_uses()
    {
        Assert.Equal(Sorted(AgentRunMethods.All), CheckList("ck_agent_runs_method"));
        Assert.Equal(Sorted(AgentRunDraftMethods.All), CheckList("ck_agent_run_drafts_method"));
        Assert.Equal(Sorted(AgentRunSourceTypes.All), CheckList("ck_agent_runs_source_type"));
        Assert.Equal(Sorted(AgentRunStatuses.All), CheckList("ck_agent_runs_status"));
        Assert.Equal(Sorted(AgentRunSteps.All), CheckList("ck_agent_runs_current_step"));
        Assert.Equal(Sorted(AgentRunStepStatuses.All), CheckList("ck_agent_run_steps_status"));
        Assert.Equal(Sorted(AgentRunSteps.All), CheckList("ck_agent_run_steps_step"));
        Assert.Equal(Sorted(SocialAccountPlatforms.All), CheckList("ck_social_accounts_platform"));
        Assert.Equal(Sorted(SocialAccountPlatforms.All), CheckList("ck_connect_choices_platform"));
        Assert.Equal(Sorted(SocialAccountStatuses.All), CheckList("ck_social_accounts_status"));
        Assert.Equal(Sorted(PostPlatforms.All), CheckList("ck_agent_run_drafts_platform"));
        Assert.Equal(Sorted(PostTypes.All), CheckList("ck_agent_run_drafts_post_type"));
        Assert.Equal(Sorted(PostStatuses.All), CheckList("ck_posts_status"));
        Assert.Equal(Sorted(PostPlatforms.Posted), CheckList("ck_posts_platform"));
        Assert.Equal(Sorted(PostTypes.Publishable), CheckList("ck_posts_post_type"));
        Assert.Equal(Sorted(YouTubePrivacies.All), CheckList("ck_posts_youtube_privacy"));

        var failureKind = Regex.Match(Check("ck_posts_failure_kind"), @"failure_kind\s+IS\s+NULL\s+OR\s+failure_kind\s+IN\s*\(([^)]*)\)");
        Assert.True(failureKind.Success, "ck_posts_failure_kind is not failure_kind IS NULL OR failure_kind IN (...).");
        Assert.Equal(Sorted(PostFailureKinds.All), Quoted(failureKind.Groups[1].Value));

        var failureStep = Regex.Match(Check("ck_agent_runs_failure_step"), @"failure_step\s+IS\s+NULL\s+OR\s+failure_step\s+IN\s*\(([^)]*)\)");
        Assert.True(failureStep.Success, "ck_agent_runs_failure_step is not failure_step IS NULL OR failure_step IN (...).");
        Assert.Equal(Sorted(AgentRunSteps.All), Quoted(failureStep.Groups[1].Value));
    }

    [Fact]
    public void The_steps_run_in_the_order_the_directive_lists_them()
    {
        Assert.Equal(
            ["pending", "vps_transcription", "ingestion_agent", "parallel_generation", "vps_ffmpeg_slicing", "channel_qa_agent", "planner_insertion", "done"],
            AgentRunSteps.All);
    }

    private static HashSet<(string Type, string Platform)> NetworkPairs(string constraint)
    {
        var allowed = new HashSet<(string Type, string Platform)>();
        foreach (Match clause in Regex.Matches(Check(constraint),
                     @"\(post_type\s+(?:IN\s*\(([^)]*)\)|=\s*'(\w+)')\s+AND\s+platform\s+(?:IN\s*\(([^)]*)\)|=\s*'(\w+)')\)"))
        {
            var types = clause.Groups[1].Success ? Quoted(clause.Groups[1].Value) : [clause.Groups[2].Value];
            var platforms = clause.Groups[3].Success ? Quoted(clause.Groups[3].Value) : [clause.Groups[4].Value];
            foreach (var type in types)
                foreach (var platform in platforms)
                    allowed.Add((type, platform));
        }
        return allowed;
    }

    [Fact]
    public void A_draft_holds_the_same_network_pairs_as_the_code_and_a_post_only_the_sent_ones()
    {
        var drafts = NetworkPairs("ck_agent_run_drafts_platform_fits");
        var posts = NetworkPairs("ck_posts_platform_fits");

        Assert.Equal(22, drafts.Count);
        Assert.Equal(18, posts.Count);
        foreach (var type in PostTypes.All)
            foreach (var platform in PostPlatforms.All)
            {
                Assert.Equal(PostTypes.Fits(type, platform), drafts.Contains((type, platform)));
                Assert.Equal(PostTypes.Fits(type, platform) && PostTypes.Publishable.Contains(type) && PostPlatforms.Posted.Contains(platform),
                    posts.Contains((type, platform)));
            }
    }

    // ----- Workspace keys and the seam -----

    [Fact]
    public void No_row_can_point_at_another_workspaces_run_draft_or_account()
    {
        Assert.Matches(@"ux_repurpose_workflows_tenant_id\s+ON\s+geek_repurposing\.repurpose_workflows\s*\(tenant_id,\s*id\)", Earlier);
        Assert.Equal("ux_agent_runs_workspace_id", Renamed("ux_repurpose_workflows_tenant_id"));
        Assert.Matches(
            @"fk_workflow_step_logs_workflow_tenant\s+FOREIGN KEY\s*\(tenant_id,\s*workflow_id\)\s+REFERENCES\s+geek_repurposing\.repurpose_workflows\s*\(tenant_id,\s*id\)\s+ON DELETE CASCADE",
            Earlier);
        Assert.Matches(@"uq_social_accounts_tenant_id UNIQUE \(tenant_id, id\)", Earlier);

        var restructure = OneLine(Restructure);
        Assert.Contains("CONSTRAINT uq_agent_run_drafts_workspace_id UNIQUE (workspace_id, id)", restructure, StringComparison.Ordinal);
        // A draft outlives its run, and a post its draft and its account; the workspace is never nulled with them.
        Assert.Contains(
            "CONSTRAINT fk_agent_run_drafts_run FOREIGN KEY (workspace_id, run_id) REFERENCES content_creator.agent_runs (workspace_id, id) ON DELETE SET NULL (run_id)",
            restructure, StringComparison.Ordinal);
        Assert.Contains(
            "CONSTRAINT fk_posts_draft FOREIGN KEY (workspace_id, draft_id) REFERENCES content_creator.agent_run_drafts (workspace_id, id) ON DELETE SET NULL (draft_id)",
            restructure, StringComparison.Ordinal);
        Assert.Contains(
            "CONSTRAINT fk_posts_account FOREIGN KEY (workspace_id, account_id) REFERENCES geek_publishing.social_accounts (workspace_id, id) ON DELETE SET NULL (account_id)",
            restructure, StringComparison.Ordinal);
        foreach (var table in new[] { "agent_run_drafts", "posts" })
            Assert.Contains(
                $"CONSTRAINT fk_{table}_workspace FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE",
                restructure, StringComparison.Ordinal);
    }

    [Fact]
    public void A_draft_has_any_number_of_posts_and_one_under_way_per_account()
    {
        var restructure = OneLine(Restructure);
        var underWay = Regex.Match(restructure,
            @"CREATE UNIQUE INDEX ux_posts_draft_account_under_way ON geek_publishing\.posts \(draft_id, account_id\) WHERE status IN \(([^)]*)\);");
        Assert.True(underWay.Success, "ux_posts_draft_account_under_way is not a unique index on (draft_id, account_id) while under way.");
        Assert.Equal(Sorted(PostStatuses.UnderWay), Quoted(underWay.Groups[1].Value));
        Assert.Contains("CREATE INDEX ix_posts_draft ON geek_publishing.posts (draft_id) WHERE draft_id IS NOT NULL;", restructure, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Matches(restructure, @"CREATE UNIQUE INDEX \w+ ON geek_publishing\.posts").Count);
        Assert.Contains("CONSTRAINT ck_posts_under_way_account CHECK (status NOT IN ('scheduled', 'publishing') OR account_id IS NOT NULL)", restructure, StringComparison.Ordinal);
        Assert.Contains("scheduled_for timestamptz NOT NULL,", restructure, StringComparison.Ordinal);
    }

    /// <summary>An INSERT ... SELECT of 0113 out of held_posts: each target column with the held_posts expression that fills it.</summary>
    private static (IReadOnlyList<(string Target, string Source)> Pairs, string Where) CopyFromHeldPosts(string target)
    {
        var match = Regex.Match(OneLine(Restructure),
            $@"INSERT INTO {Regex.Escape(target)} \(([^)]*)\) SELECT (.*?) FROM geek_repurposing\.held_posts(.*?);");
        Assert.True(match.Success, $"{target} is not filled from held_posts.");
        var targets = match.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries);
        var sources = match.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries);
        Assert.Equal(targets.Length, sources.Length);
        return (targets.Zip(sources).ToList(), match.Groups[3].Value.Trim());
    }

    private static HashSet<string> HeldPostColumns() =>
        ColumnsOf(CreateBlock(Earlier, "geek_repurposing.held_posts", ifNotExists: true))
            .Concat(Regex.Matches(Earlier, @"ALTER TABLE geek_repurposing\.held_posts ADD COLUMN IF NOT EXISTS (\w+)").Select(m => m.Groups[1].Value))
            .ToHashSet(StringComparer.Ordinal);

    [Fact]
    public void Every_held_post_becomes_a_draft_keeping_its_id_with_every_column_filled()
    {
        var (pairs, where) = CopyFromHeldPosts("content_creator.agent_run_drafts");
        var held = HeldPostColumns();

        Assert.Equal(string.Empty, where);
        Assert.Equal(Sorted(ColumnsAfter0113("content_creator", "agent_run_drafts")), Sorted(pairs.Select(p => p.Target)));
        Assert.All(pairs, pair =>
        {
            var expected = pair.Target switch
            {
                "workspace_id" => "tenant_id",
                "run_id" => "workflow_id",
                "method" => $"'{AgentRunMethods.Repurpose}'",
                _ => pair.Target,
            };
            Assert.Equal(expected, pair.Source);
            if (!pair.Source.StartsWith('\'')) Assert.Contains(pair.Source, held);
        });
    }

    [Fact]
    public void Every_held_post_past_draft_becomes_a_post_naming_its_draft_with_every_column_filled()
    {
        var (pairs, where) = CopyFromHeldPosts("geek_publishing.posts");
        var held = HeldPostColumns();

        Assert.Equal("WHERE status <> 'draft'", where);
        Assert.Equal(Sorted(ColumnsAfter0113("geek_publishing", "posts").Where(c => c != "id")), Sorted(pairs.Select(p => p.Target)));
        Assert.All(pairs, pair =>
        {
            var expected = pair.Target switch
            {
                "workspace_id" => "tenant_id",
                "draft_id" => "id",
                _ => pair.Target,
            };
            Assert.Equal(expected, pair.Source);
            Assert.Contains(pair.Source, held);
        });
    }

    // ----- The rules the code depends on -----

    [Fact]
    public void The_earlier_scripts_refuse_a_server_older_than_postgres_15() =>
        Assert.Matches(@"current_setting\('server_version_num'\)::int\s*<\s*150000\s+THEN\s+RAISE EXCEPTION", Earlier);

    [Fact]
    public void A_cta_is_a_labelled_purposed_https_address_of_one_workspace_and_its_widths_are_the_codes()
    {
        Assert.Matches(@"tenant_id\s+uuid\s+NOT NULL REFERENCES geek_repurposing\.tenants \(id\) ON DELETE CASCADE,\s+label\s+varchar\(120\)", Earlier);
        Assert.Matches(@"ALTER TABLE content_creator\.ctas RENAME COLUMN tenant_id TO workspace_id;", Restructure);
        Assert.Matches($@"label\s+varchar\({CtaLimits.MaxLabelCharacters}\)\s+NOT NULL", Earlier);
        Assert.Matches($@"purpose\s+varchar\({CtaLimits.MaxPurposeCharacters}\)\s+NOT NULL", Earlier);
        Assert.Matches($@"target_url\s+varchar\({CtaLimits.MaxUrlCharacters}\)\s+NOT NULL", Earlier);
        Assert.Equal("target_url LIKE 'https://_%'", Check("ck_ctas_target_url"));
    }

    [Fact]
    public void A_held_run_carries_its_lock_and_only_a_held_one_does()
    {
        Assert.Equal("(worker_lock_id IS NULL) = (locked_until IS NULL)", OneLine(Check("ck_agent_runs_lock")));
        Assert.Equal("(status = 'in_progress') = (worker_lock_id IS NOT NULL)", OneLine(Check("ck_agent_runs_held")));
        Assert.Equal("in_progress", AgentRunStatuses.InProgress);
    }

    [Fact]
    public void Every_failure_is_stored_with_what_failed()
    {
        Assert.StartsWith("status <> 'failed' OR (failure_step IS NOT NULL AND error_message IS NOT NULL", OneLine(Check("ck_agent_runs_failed")), StringComparison.Ordinal);
        Assert.StartsWith("status <> 'failed' OR (error_details IS NOT NULL", OneLine(Check("ck_agent_run_steps_failed")), StringComparison.Ordinal);
        Assert.StartsWith("status <> 'failed' OR (error_message IS NOT NULL", OneLine(Check("ck_posts_failed")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_youtube_shorts_three_answers_are_typed_columns_held_by_state_and_nothing_else_has_any()
    {
        var restructure = OneLine(Restructure);
        Assert.Contains("youtube_privacy varchar(16) NULL,", restructure, StringComparison.Ordinal);
        Assert.Contains("youtube_made_for_kids boolean NULL,", restructure, StringComparison.Ordinal);
        Assert.Contains("youtube_altered_content boolean NULL,", restructure, StringComparison.Ordinal);

        var check = Regex.Match(Restructure, @"CONSTRAINT ck_posts_youtube_settings CHECK \((.*?)END\)", RegexOptions.Singleline);
        Assert.True(check.Success, "ck_posts_youtube_settings is not in 0113.");
        var rule = OneLine(check.Groups[1].Value);
        Assert.Contains("WHEN post_type <> 'short_video' OR platform <> 'youtube' THEN youtube_privacy IS NULL AND youtube_made_for_kids IS NULL AND youtube_altered_content IS NULL", rule, StringComparison.Ordinal);
        Assert.Contains("WHEN status IN ('scheduled', 'publishing', 'published') THEN youtube_privacy IS NOT NULL AND youtube_made_for_kids IS NOT NULL AND youtube_altered_content IS NOT NULL", rule, StringComparison.Ordinal);
        Assert.Equal((PostTypes.ShortVideo, PostPlatforms.YouTube), ("short_video", "youtube"));
    }

    [Fact]
    public void No_write_puts_a_post_in_a_state_it_cannot_have()
    {
        var publishing = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Repositories", "Publishing"));
        var states = Directory.GetFiles(publishing, "*.cs")
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"\bstatus\s*=\s*'(\w+)'").Select(m => m.Groups[1].Value))
            .Distinct()
            .ToList();

        Assert.NotEmpty(states);
        Assert.All(states, state => Assert.True(
            PostStatuses.All.Contains(state) || SocialAccountStatuses.All.Contains(state),
            $"'{state}' is neither a post's state nor an account's."));
    }

    // ----- 0114: the Media Library -----

    private const string MediaLibraryName = "0114_media_library.sql";

    private static string MediaLibraryScript => Stripped(File.ReadAllText(ScriptPath(MediaLibraryName)));

    /// <summary>Each column of a table 0114 creates, with its type as written.</summary>
    /// <summary>A media table's columns and types: those it was made with, and those a later script added (0126's logos_folder).</summary>
    private static Dictionary<string, string> MediaColumns(string qualifiedTable)
    {
        var columns = Regex.Matches(CreateBlock(MediaLibraryScript, qualifiedTable, ifNotExists: false), @"^\s{4}(\w+)\s+(uuid|varchar\(\d+\)|timestamptz)", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);
        foreach (Match added in Regex.Matches(Later, $@"ALTER TABLE {Regex.Escape(qualifiedTable)} ADD COLUMN IF NOT EXISTS (\w+) (uuid|varchar\(\d+\)|timestamptz)"))
            columns[added.Groups[1].Value] = added.Groups[2].Value;
        return columns;
    }

    [Fact]
    public void Media_library_creates_its_two_tables_empty_and_touches_nothing_else()
    {
        var script = MediaLibraryScript;

        Assert.Equal(
            ["content_creator.media", "geek_workspaces.media_libraries"],
            Sorted(Regex.Matches(script, @"CREATE TABLE (\w+\.\w+)").Select(m => m.Groups[1].Value)));
        Assert.DoesNotMatch(@"(?m)^\s*(INSERT|UPDATE|DELETE|DROP|ALTER|TRUNCATE)\b", script);
        Assert.DoesNotMatch(@"geek_repurposing", script);
    }

    public static TheoryData<string, string, string, Type> MediaLibrarySelectLists => new()
    {
        { "geek_workspaces.media_libraries", ConstantOf(typeof(MediaLibraryRepository), "Columns"), "LibraryRow", typeof(MediaLibraryRepository) },
        { "content_creator.media", ConstantOf(typeof(StagedMediaRepository), "Columns"), "MediaRow", typeof(StagedMediaRepository) },
    };

    [Theory]
    [MemberData(nameof(MediaLibrarySelectLists))]
    public void Each_media_library_select_reads_every_column_into_a_row_property_of_the_same_name(string table, string columns, string row, Type owner)
    {
        var pairs = SelectList(columns);
        Assert.Equal(Sorted(MediaColumns(table).Keys), Sorted(pairs.Select(p => p.Column)));
        Assert.Equal(Properties(NestedRow(owner, row)), Sorted(pairs.Select(p => p.Alias)));
    }

    [Theory]
    [InlineData(typeof(MediaLibraryRepository), "LibraryRow", typeof(MediaLibrary))]
    [InlineData(typeof(StagedMediaRepository), "MediaRow", typeof(StagedMedia))]
    public void Each_media_library_row_becomes_a_model_with_the_same_fields(Type owner, string row, Type model) =>
        Assert.Equal(Properties(model), Properties(NestedRow(owner, row)));

    [Fact]
    public void A_staged_files_kind_and_origin_are_the_codes_vocabularies_and_its_widths_are_the_codes_limits()
    {
        var kind = Regex.Match(MediaLibraryScript, @"CONSTRAINT ck_media_kind CHECK \(kind IN \(([^)]*)\)\)");
        var origin = Regex.Match(MediaLibraryScript, @"CONSTRAINT ck_media_origin CHECK \(origin IN \(([^)]*)\)\)");
        Assert.True(kind.Success && origin.Success, "ck_media_kind or ck_media_origin is not a CHECK ... IN (...).");
        Assert.Equal(Sorted(MediaFileKinds.All), Quoted(kind.Groups[1].Value));
        Assert.Equal(Sorted(MediaOrigins.All), Quoted(origin.Groups[1].Value));

        var media = MediaColumns("content_creator.media");
        var libraries = MediaColumns("geek_workspaces.media_libraries");
        Assert.Equal($"varchar({MediaLibraryLimits.MaxNameCharacters})", media["name"]);
        Assert.Equal($"varchar({MediaLibraryLimits.MaxContentTypeCharacters})", media["content_type"]);
        Assert.Equal($"varchar({MediaLibraryLimits.MaxLibraryNameCharacters})", media["library_name"]);
        Assert.Equal($"varchar({MediaLibraryLimits.MaxLocationCharacters})", libraries["location"]);
        Assert.Equal($"varchar({MediaLibraryLimits.MaxVolumeIdCharacters})", libraries["volume_id"]);
        Assert.Equal($"varchar({MediaLibraryLimits.MaxLibraryNameCharacters})", libraries["logos_folder"]);
        // A name the upload token keeps, and every content type staging takes, fit their columns; so do the kind and origin words.
        Assert.Equal(GeekAPI.Services.ContentCreator.MultiAgent.Media.MediaUploadToken.MaxNameCharacters, MediaLibraryLimits.MaxNameCharacters);
        Assert.All(GeekAPI.Services.ContentCreator.MultiAgent.Media.MediaUploadToken.ContentTypes,
            type => Assert.InRange(type.Length, 1, MediaLibraryLimits.MaxContentTypeCharacters));
        static int Width(string type) => int.Parse(Regex.Match(type, @"\d+").Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.All(MediaFileKinds.All, word => Assert.InRange(word.Length, 1, Width(media["kind"])));
        Assert.All(MediaOrigins.All, word => Assert.InRange(word.Length, 1, Width(media["origin"])));
    }

    [Fact]
    public void A_staged_file_is_saved_by_both_name_and_time_and_deleted_from_staging_only_once_stored_and_saved()
    {
        var script = OneLine(MediaLibraryScript);

        Assert.Contains("CONSTRAINT ck_media_saved CHECK ((library_name IS NULL) = (saved_to_library_at IS NULL))", script, StringComparison.Ordinal);
        Assert.Contains(
            "CONSTRAINT ck_media_staging_deleted CHECK ( staging_deleted_at IS NULL OR (stored_at IS NOT NULL AND saved_to_library_at IS NOT NULL))",
            script, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT ck_media_person_has_no_run CHECK (origin = 'ai' OR run_id IS NULL)", script, StringComparison.Ordinal);
    }

    [Fact]
    public void A_staged_file_belongs_to_one_workspace_and_can_name_only_that_workspaces_run()
    {
        var script = OneLine(MediaLibraryScript);

        Assert.Contains(
            "CONSTRAINT fk_media_run FOREIGN KEY (workspace_id, run_id) REFERENCES content_creator.agent_runs (workspace_id, id) ON DELETE SET NULL (run_id)",
            script, StringComparison.Ordinal);
        Assert.Contains(
            "CONSTRAINT fk_media_workspace FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE", script, StringComparison.Ordinal);
        Assert.Contains(
            "CONSTRAINT fk_media_libraries_workspace FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE",
            script, StringComparison.Ordinal);
        Assert.Matches(@"workspace_id uuid\s+PRIMARY KEY", CreateBlock(MediaLibraryScript, "geek_workspaces.media_libraries", ifNotExists: false));
    }

    [Fact]
    public void The_unsaved_list_and_the_start_pass_each_read_by_an_index_of_their_own()
    {
        var script = OneLine(MediaLibraryScript);

        Assert.Contains(
            "CREATE INDEX ix_media_unsaved ON content_creator.media (workspace_id, stored_at) WHERE stored_at IS NOT NULL AND saved_to_library_at IS NULL;",
            script, StringComparison.Ordinal);
        Assert.Contains(
            "CREATE INDEX ix_media_saved_on_staging ON content_creator.media (saved_to_library_at) WHERE saved_to_library_at IS NOT NULL AND staging_deleted_at IS NULL;",
            script, StringComparison.Ordinal);
    }

    // ----- 0115: the demo account -----

    [Fact]
    public void Demo_drops_each_check_it_changes_before_adding_it_again_and_adds_its_columns_only_when_absent()
    {
        var script = Script("0115_geek_social_demo.sql");
        var added = Regex.Matches(script, @"ADD CONSTRAINT (\w+) CHECK").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(["ck_posts_status", "ck_social_accounts_access_token"], Sorted(added));
        foreach (var name in added)
        {
            var drop = script.IndexOf($"DROP CONSTRAINT IF EXISTS {name};", StringComparison.Ordinal);
            Assert.True(drop >= 0 && drop < script.IndexOf($"ADD CONSTRAINT {name} CHECK", StringComparison.Ordinal), $"{name} is not dropped before it is added again.");
        }
        Assert.Equal(
            ["geek_publishing.social_accounts.demo", "geek_workspaces.workspaces.demo"],
            Sorted(Regex.Matches(script, @"ALTER TABLE (\w+\.\w+) ADD COLUMN IF NOT EXISTS (\w+) boolean NOT NULL DEFAULT false;")
                .Select(m => $"{m.Groups[1].Value}.{m.Groups[2].Value}")));
        Assert.Matches(@"ALTER TABLE geek_publishing\.social_accounts ALTER COLUMN access_token DROP NOT NULL;", script);
        Assert.DoesNotMatch(@"(?m)^\s*(INSERT|UPDATE|DELETE|TRUNCATE|CREATE)\b", script);
    }

    [Fact]
    public void A_demo_connection_holds_no_tokens_and_every_other_account_holds_an_access_token()
    {
        // A CHECK whose expression is null passes, so the rule for a real account names IS NOT NULL itself: length(NULL) > 0 is null.
        Assert.Equal(
            "(demo AND access_token IS NULL AND refresh_token IS NULL) OR (NOT demo AND access_token IS NOT NULL AND length(access_token) > 0)",
            OneLine(Check("ck_social_accounts_access_token")));
    }

    // ----- 0117: the demo's data -----

    [Fact]
    public void The_demos_data_adds_when_it_was_filled_only_when_absent_holds_it_to_the_demos_workspace_and_writes_no_row()
    {
        var script = Script(DemoDataName);

        Assert.Equal(
            ["geek_workspaces.workspaces.demo_filled_at"],
            Sorted(Regex.Matches(script, @"ALTER TABLE (\w+\.\w+) ADD COLUMN IF NOT EXISTS (\w+) timestamptz NULL;").Select(m => $"{m.Groups[1].Value}.{m.Groups[2].Value}")));
        Assert.Equal(["ck_workspaces_demo_filled_at"], Regex.Matches(script, @"ADD CONSTRAINT (\w+) CHECK").Select(m => m.Groups[1].Value));
        var drop = script.IndexOf("DROP CONSTRAINT IF EXISTS ck_workspaces_demo_filled_at;", StringComparison.Ordinal);
        Assert.True(drop >= 0 && drop < script.IndexOf("ADD CONSTRAINT ck_workspaces_demo_filled_at CHECK", StringComparison.Ordinal));
        Assert.Equal("demo_filled_at IS NULL OR demo", OneLine(Check("ck_workspaces_demo_filled_at")));
        Assert.Contains("demo_filled_at", TableColumns("geek_workspaces", "workspaces"));
        Assert.DoesNotMatch(@"(?m)^\s*(INSERT|UPDATE|DELETE|TRUNCATE|CREATE)\b", script);
    }

    // ----- 0116: short form with counts, and Where it goes -----

    [Fact]
    public void Short_form_drops_each_check_it_changes_before_adding_it_again_adds_its_columns_only_when_absent_and_writes_no_row()
    {
        var script = Script(ShortFormName);
        var added = Regex.Matches(script, @"ADD CONSTRAINT (\w+) CHECK").Select(m => m.Groups[1].Value).ToList();

        Assert.Equal(
            Sorted([
                "ck_agent_runs_pieces", "ck_agent_run_drafts_platform", "ck_agent_run_drafts_post_type", "ck_agent_run_drafts_platform_fits",
                "ck_agent_run_drafts_hashtags", "ck_agent_run_drafts_graphic_media", "ck_agent_run_drafts_link_url", "ck_posts_post_type",
                "ck_posts_platform_fits", "ck_posts_hashtags", "ck_posts_graphic_media", "ck_posts_link_url",
            ]),
            Sorted(added));
        foreach (var name in added)
        {
            var drop = script.IndexOf($"DROP CONSTRAINT IF EXISTS {name};", StringComparison.Ordinal);
            Assert.True(drop >= 0 && drop < script.IndexOf($"ADD CONSTRAINT {name} CHECK", StringComparison.Ordinal), $"{name} is not dropped before it is added again.");
        }
        Assert.Equal(
            ["content_creator.agent_run_drafts.link_url", "content_creator.agent_runs.pieces", "geek_publishing.posts.link_url"],
            Sorted(Regex.Matches(script, @"ALTER TABLE (\w+\.\w+) ADD COLUMN IF NOT EXISTS (\w+) \w+(?:\(\d+\))? NULL;").Select(m => $"{m.Groups[1].Value}.{m.Groups[2].Value}")));
        Assert.Contains("CREATE TABLE IF NOT EXISTS content_creator.project_marks (", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^\s*(INSERT|UPDATE|DELETE|TRUNCATE)\b", script);
        Assert.DoesNotContain("ck_posts_platform CHECK", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Tags_are_linkedins_alone_a_graphic_names_its_file_and_a_link_is_an_absolute_web_address_in_the_schema_as_in_the_code()
    {
        foreach (var table in new[] { "agent_run_drafts", "posts" })
        {
            Assert.Equal(
                "hashtags IS NULL OR (post_type = 'authority_post' AND platform = 'linkedin' AND jsonb_typeof(hashtags) = 'array')",
                OneLine(Check($"ck_{table}_hashtags")));
            Assert.Equal("post_type <> 'graphic' OR media_id IS NOT NULL", OneLine(Check($"ck_{table}_graphic_media")));
            Assert.Equal("link_url IS NULL OR link_url ~ '^https?://[^[:space:][:cntrl:]]+$'", OneLine(Check($"ck_{table}_link_url")));
        }
        Assert.Equal(
            [(PostTypes.AuthorityPost, PostPlatforms.LinkedIn)],
            PostTypes.All.SelectMany(type => PostPlatforms.All.Select(platform => (type, platform))).Where(pair => PostTypes.TakesHashtags(pair.type, pair.platform)));
        Assert.Equal(2, Regex.Matches(Script(ShortFormName), $@"ADD COLUMN IF NOT EXISTS link_url varchar\({PostLinks.MaxCharacters}\) NULL;").Count);
        Assert.Equal("pieces IS NULL OR jsonb_typeof(pieces) = 'object'", OneLine(Check("ck_agent_runs_pieces")));
    }

    [Fact]
    public void A_projects_mark_is_kept_under_its_workspace_and_held_to_the_limits_the_code_checks()
    {
        var block = OneLine(CreateBlock(Script(ShortFormName), "content_creator.project_marks", ifNotExists: true));

        Assert.Contains("project_id uuid PRIMARY KEY", block, StringComparison.Ordinal);
        Assert.Contains("FOREIGN KEY (workspace_id) REFERENCES geek_workspaces.workspaces (id) ON DELETE CASCADE", block, StringComparison.Ordinal);
        Assert.Contains($"CHECK (octet_length(image) BETWEEN 1 AND {ProjectMarkLimits.MaxImageBytes})", block, StringComparison.Ordinal);
        Assert.Contains($"content_type varchar({ProjectMarkLimits.MaxContentTypeCharacters}) NOT NULL", block, StringComparison.Ordinal);
        Assert.Contains($"CHECK (length(btrim(prompt)) BETWEEN 1 AND {ProjectMarkLimits.MaxPromptCharacters})", block, StringComparison.Ordinal);
        Assert.Equal(Sorted(ProjectMarkLimits.ContentTypes), CheckList("ck_project_marks_content_type"));
    }

    private static string Repository(params string[] path) => File.ReadAllText(Path.GetFullPath(Path.Combine(
        [AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Repositories", .. path])));

    [Fact]
    public void A_post_is_deleted_and_its_file_kept_by_the_same_states_the_vocabulary_names()
    {
        var delete = Regex.Match(Repository("Publishing", "PostRepository.cs"), @"DELETE FROM geek_publishing\.posts\s+WHERE id = @postId\s+AND workspace_id = @workspaceId\s+AND status IN \(([^)]*)\)");
        Assert.True(delete.Success, "PostRepository.DeleteAsync's state list is gone.");
        Assert.Equal(Sorted(PostStatuses.Deletable), Quoted(delete.Groups[1].Value));

        var references = Repository("Workspaces", "MediaReferenceRepository.cs");
        Assert.Contains("p.status = ANY (@done::text[])", references, StringComparison.Ordinal);
        Assert.Contains("done = DoneStatuses", references, StringComparison.Ordinal);
        // A draft's file is let go once one of its posts is past needing it: every state but those holding media and those under way.
        Assert.Equal(Sorted(PostStatuses.All.Except(PostStatuses.HoldingMedia).Except(PostStatuses.UnderWay)), Sorted(MediaReferenceRepository.DoneStatuses));
    }

    // ----- What still needs a staged file -----

    /// <summary>The tables the reasons query reads, by the alias it gives each.</summary>
    private static readonly Dictionary<string, (string Schema, string Table)> UseAliases = new(StringComparer.Ordinal)
    {
        ["r"] = ("content_creator", "agent_runs"),
        ["d"] = ("content_creator", "agent_run_drafts"),
        ["p"] = ("geek_publishing", "posts"),
        ["l"] = ("geek_workspaces", "workspace_logos"),
    };

    private static string[] Aliases(string select) => Sorted(Regex.Matches(select, @"\bAS\s+([A-Z]\w*)").Select(m => m.Groups[1].Value));

    [Fact]
    public void What_still_needs_a_staged_file_is_read_from_columns_its_tables_have_into_row_properties_of_the_same_name()
    {
        var uses = ConstantOf(typeof(MediaReferenceRepository), "UsesSql");
        foreach (Match column in Regex.Matches(uses, @"\b([rdpl])\.(\w+)"))
        {
            var (schema, table) = UseAliases[column.Groups[1].Value];
            Assert.True(TableColumns(schema, table).Contains(column.Groups[2].Value), $"{schema}.{table} has no column {column.Groups[2].Value}.");
        }

        var selects = uses.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal(4, selects.Length);
        Assert.Equal(Properties(NestedRow(typeof(MediaReferenceRepository), "RunRow")), Aliases(selects[0]));
        Assert.Equal(Properties(NestedRow(typeof(MediaReferenceRepository), "DraftRow")), Aliases(selects[1]));
        Assert.Equal(Properties(NestedRow(typeof(MediaReferenceRepository), "PostRow")), Aliases(selects[2]));
        Assert.Equal(Properties(NestedRow(typeof(MediaReferenceRepository), "LogoRow")), Aliases(selects[3]));

        var staged = ConstantOf(typeof(MediaReferenceRepository), "StagedSql");
        var media = MediaColumns("content_creator.media");
        foreach (var (column, _) in SelectList(staged)) Assert.True(media.ContainsKey(column), $"content_creator.media has no column {column}.");
        Assert.Equal(Properties(NestedRow(typeof(MediaReferenceRepository), "StagedRow")), Aliases(staged));
    }

    [Fact]
    public void Whether_a_staged_file_is_still_needed_is_decided_in_one_place_and_never_by_a_state_written_into_the_query()
    {
        var uses = ConstantOf(typeof(MediaReferenceRepository), "UsesSql");

        Assert.DoesNotMatch(@"'\w+'", uses);
        Assert.DoesNotMatch(@"\bstatus\s+IN\b", uses);
        Assert.Equal(
            Sorted(AgentRunStatuses.All.Except([AgentRunStatuses.Completed, AgentRunStatuses.Failed])),
            Sorted(AgentRunStatuses.Unfinished));
    }
}
