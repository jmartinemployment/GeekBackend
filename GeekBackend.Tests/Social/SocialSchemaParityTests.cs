using System.Reflection;
using System.Text.RegularExpressions;
using GeekApplication.Models.Social;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Social;
using GeekRepository.Repositories.Social;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GeekBackend.Tests.Social;

/// <summary>
/// 0043_geek_social_schema.sql against the code that reads and writes it, with no database: the
/// CHECK lists against the vocabularies in GeekApplication, each table's columns against the EF
/// mapping, and each Dapper select list against the model it fills. Dapper drops a column the
/// model lacks and leaves a property the select lacks at its default without a word, so a
/// misspelt alias is a quietly wrong value; these tests are what makes it a failing build. The
/// integration suite runs the same script against a real Postgres when TEST_DATABASE_URL is set.
/// </summary>
public class SocialSchemaParityTests
{
    private static string ScriptPath(string name) => Path.GetFullPath(Path.Combine(
        AppContext.BaseDirectory, "..", "..", "..", "..", "GeekRepository", "Migrations", "Sql", name));

    /// <summary>The geek_social scripts, in the order they apply.</summary>
    private static readonly string[] Scripts =
    {
        "0043_geek_social_schema.sql",
        "0064_geek_social_tenants.sql",
        "0072_geek_social_drop_auto_send.sql",
        "0073_geek_social_step_failures.sql",
        "0093_geek_social_business_connections.sql",
        "0094_geek_social_content_sources.sql",
        "0095_geek_social_content_profile_ctas.sql",
        "0096_geek_social_meta_deletion.sql",
        "0097_geek_social_text_posts.sql",
        "0098_geek_social_held_posts.sql",
        "0099_geek_social_youtube.sql",
        "0100_geek_social_video_posts.sql",
        "0101_geek_social_post_pictures.sql",
        "0102_geek_social_approved_link.sql",
    };

    /// <summary>
    /// The geek_social scripts, 0043 (the schema), 0064 (tenants), 0072 (auto-send dropped), 0073 (kept step failures), 0093 (business logins), 0094 (content sources) and 0095 (content profile and CTAs), 0096 (Meta data deletion), 0097 (text posts), 0098 (held posts), 0099 (YouTube), 0100 (video posts), 0101 (post pictures), 0102 (approved link), with their comments
    /// removed, so prose that names a constraint cannot satisfy a test.
    /// </summary>
    private static string Sql => Regex.Replace(
        string.Join("\n", Scripts.Select(name => File.ReadAllText(ScriptPath(name)))),
        @"--[^\n]*", string.Empty);

    private static SocialDbContext NewContext() =>
        new(new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options);

    private static string[] CheckList(string constraint)
    {
        // A later script may drop a rule and add it again with more values; the last definition is the one in force.
        var matches = Regex.Matches(Sql, $@"CONSTRAINT\s+{constraint}\s+CHECK\s*\(\s*\w+\s+IN\s*\(([^)]*)\)");
        Assert.True(matches.Count > 0, $"{constraint} is not in the scripts as a CHECK ... IN (...).");
        var match = matches[^1];
        return Regex.Matches(match.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value).OrderBy(v => v, StringComparer.Ordinal).ToArray();
    }

    private static string[] Sorted(IEnumerable<string> values) => values.OrderBy(v => v, StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData("ck_social_accounts_platform")]
    [InlineData("ck_engagement_events_platform")]
    [InlineData("ck_reply_drafts_platform")]
    [InlineData("ck_action_audit_platform")]
    [InlineData("ck_business_connections_platform")]
    [InlineData("ck_held_post_targets_platform")]
    public void Every_platform_check_lists_exactly_the_platforms_the_code_knows(string constraint) =>
        Assert.Equal(Sorted(SocialPlatforms.All), CheckList(constraint));

    [Fact]
    public void The_other_check_lists_match_their_vocabularies()
    {
        Assert.Equal(Sorted(SocialAccountStatuses.All), CheckList("ck_social_accounts_status"));
        Assert.Equal(Sorted(SocialPostKinds.All), CheckList("ck_social_posts_kind"));
        Assert.Equal(Sorted(EngagementKinds.All), CheckList("ck_engagement_events_kind"));
        Assert.Equal(Sorted(ReplyCategories.All), CheckList("ck_reply_drafts_category"));
        Assert.Equal(Sorted(ReplyDraftStatuses.All), CheckList("ck_reply_drafts_status"));
        Assert.Equal(Sorted(ActionKinds.All), CheckList("ck_action_audit_action"));
        Assert.Equal(Sorted(ActionOutcomes.All), CheckList("ck_action_audit_outcome"));
        Assert.Equal(Sorted(SocialAccountStatuses.All), CheckList("ck_business_connections_status"));
        Assert.Equal(Sorted(BusinessAssetKinds.All), CheckList("ck_business_assets_kind"));
        Assert.Equal(Sorted(BusinessAssetRelations.All), CheckList("ck_business_assets_relation"));
        Assert.Equal(Sorted(SocialHeldPostStatuses.All), CheckList("ck_held_posts_status"));
        Assert.Equal(Sorted(SocialHeldTargetStatuses.All), CheckList("ck_held_post_targets_status"));
        Assert.Equal(Sorted(SocialPostKinds.All), CheckList("ck_held_post_targets_kind"));
    }

    [Fact]
    public void A_held_post_is_finished_exactly_when_it_is_no_longer_queued_or_processing_and_only_a_queued_post_has_no_claim()
    {
        // The two rules the claim and the finish statements rely on, in the form the script states them.
        Assert.Matches(@"ck_held_posts_claim\s+CHECK\s*\(\s*status\s*<>\s*'queued'\s+OR\s+claimed_at\s+IS\s+NULL\s*\)", Sql);
        Assert.Matches(@"ck_held_posts_finish\s+CHECK\s*\(\s*\(status\s+IN\s*\('queued',\s*'processing'\)\)\s*=\s*\(finished_at\s+IS\s+NULL\)\s*\)", Sql);
        Assert.Matches(@"ck_held_post_targets_post_id\s+CHECK\s*\(\s*\(status\s*=\s*'published'\)\s*=\s*\(platform_post_id\s+IS\s+NOT\s+NULL\)\s*\)", Sql);

        // The states the code calls finished are exactly the ones the script gives a finish time.
        Assert.Equal(
            Sorted(SocialHeldPostStatuses.All.Where(SocialHeldPostStatuses.IsFinished)),
            Sorted(SocialHeldPostStatuses.All.Except(new[] { SocialHeldPostStatuses.Queued, SocialHeldPostStatuses.Processing })));
    }

    [Fact]
    public void Held_posts_are_read_at_startup_through_a_partial_index_on_the_queued_state()
    {
        Assert.Matches(@"ix_held_posts_queued\s+ON\s+geek_social\.held_posts\s*\(publish_at\)\s+WHERE\s+status\s*=\s*'queued'", Sql);
        Assert.Matches(@"ix_held_posts_processing\s+ON\s+geek_social\.held_posts\s*\(claimed_at\)\s+WHERE\s+status\s*=\s*'processing'", Sql);
        Assert.Equal("queued", SocialHeldPostStatuses.Queued);
        Assert.Equal("processing", SocialHeldPostStatuses.Processing);
    }

    private static readonly string[] StepFailureColumns = { "code", "id", "occurred_at", "step", "tenant_id" };

    [Fact]
    public void A_kept_failure_holds_a_step_a_code_and_a_time_and_may_belong_to_no_tenant()
    {
        Assert.Equal(StepFailureColumns, ScriptColumns("step_failures"));
        Assert.Matches(@"tenant_id\s+uuid\s+NULL\s+REFERENCES\s+geek_social\.tenants", Sql);
        Assert.Matches(@"ck_step_failures_code\s+CHECK\s*\(\s*code\s*~\s*'\^\[a-z_\]\{1,64\}\$'\s*\)", Sql);
    }

    [Fact]
    public void Auto_send_is_dropped_from_the_schema_by_0072()
    {
        var drop = File.ReadAllText(ScriptPath("0072_geek_social_drop_auto_send.sql"));

        Assert.Contains("DROP CONSTRAINT IF EXISTS ck_social_accounts_auto_send", drop, StringComparison.Ordinal);
        Assert.Contains("DROP COLUMN IF EXISTS auto_send_categories", drop, StringComparison.Ordinal);
    }

    [Fact]
    public void One_answer_per_comment_index_holds_the_states_and_the_unknown_outcome_the_code_names()
    {
        var match = Regex.Match(Sql, @"ux_reply_drafts_one_answer_per_event\s+ON[^;]*WHERE\s+status\s+IN\s*\(([^)]*)\)\s+OR\s+failure_code\s*=\s*'([^']+)'");
        Assert.True(match.Success, "ux_reply_drafts_one_answer_per_event is not in 0043 in the expected form.");

        var held = Regex.Matches(match.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value);
        Assert.Equal(
            Sorted(new[] { ReplyDraftStatuses.Pending, ReplyDraftStatuses.Approved, ReplyDraftStatuses.Sending, ReplyDraftStatuses.Sent }),
            Sorted(held));
        Assert.Equal(SocialFailureCodes.OutcomeUnknown, match.Groups[2].Value);
    }

    [Fact]
    public void The_triage_outcome_check_lists_exactly_the_outcomes_the_store_holds()
    {
        var match = Regex.Match(Sql, @"CONSTRAINT\s+ck_engagement_events_triage_outcome\s+CHECK\s*\(\s*triage_outcome\s+IS\s+NULL\s+OR\s+triage_outcome\s+IN\s*\(([^)]*)\)");
        Assert.True(match.Success, "ck_engagement_events_triage_outcome is not in 0043 in the expected form.");
        var listed = Regex.Matches(match.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value);

        Assert.Equal(Sorted(TriageOutcomes.All), Sorted(listed));
        Assert.DoesNotContain(TriageOutcomes.Untriaged, TriageOutcomes.All);
    }

    [Fact]
    public void Only_comment_events_are_triaged_and_the_recovery_index_reads_exactly_those_with_no_outcome()
    {
        Assert.Matches(@"ck_engagement_events_triage_is_comment\s+CHECK\s*\(\s*triage_outcome\s+IS\s+NULL\s+OR\s+kind\s*=\s*'comment_created'\s*\)", Sql);
        Assert.Matches(@"ix_engagement_events_untriaged\s+ON\s+geek_social\.engagement_events\s*\(received_at\)\s+WHERE\s+triage_outcome\s+IS\s+NULL\s+AND\s+kind\s*=\s*'comment_created'", Sql);
        Assert.Equal("comment_created", EngagementKinds.CommentCreated);
    }

    [Fact]
    public void A_refused_draft_names_only_rules_the_reviewer_has_and_is_always_rejected()
    {
        var match = Regex.Match(Sql, @"review_refusal\s*<@\s*ARRAY\[([^\]]*)\]");
        Assert.True(match.Success, "ck_reply_drafts_review_refusal is not in 0043.");
        var listed = Regex.Matches(match.Groups[1].Value, "'([^']+)'").Select(m => m.Groups[1].Value);

        Assert.Equal(Sorted(ReviewRules.All), Sorted(listed));
        Assert.Matches($@"ck_reply_drafts_review_refusal\s+CHECK\s*\(\s*review_refusal\s+IS\s+NULL\s+OR\s*\(\s*status\s*=\s*'{ReplyDraftStatuses.Rejected}'", Sql);
    }

    public static IEnumerable<object[]> Tables() => new[]
    {
        new object[] { typeof(SocialTenantRow), "tenants" },
        new object[] { typeof(SocialAccountRow), "social_accounts" },
        new object[] { typeof(SocialPostRow), "social_posts" },
        new object[] { typeof(EngagementEventRow), "engagement_events" },
        new object[] { typeof(ReplyDraftRow), "reply_drafts" },
        new object[] { typeof(ActionAuditRow), "action_audit" },
        new object[] { typeof(SocialStepFailureRow), "step_failures" },
        new object[] { typeof(BusinessConnectionRow), "business_connections" },
        new object[] { typeof(MetaDeletionRequestRow), "meta_deletion_requests" },
        new object[] { typeof(BusinessAssetRow), "business_assets" },
        new object[] { typeof(HeldPostRow), "held_posts" },
        new object[] { typeof(HeldPostTargetRow), "held_post_targets" },
    };

    private static string[] ScriptColumns(string table)
    {
        var block = Regex.Match(Sql, $@"CREATE TABLE IF NOT EXISTS geek_social\.{table}\s*\((.*?)\n\);", RegexOptions.Singleline);
        Assert.True(block.Success, $"geek_social.{table} is not created by 0043.");
        var created = Regex.Matches(block.Groups[1].Value, @"^ {4}([a-z_]+)\s+(?:uuid|text\[\]|text|boolean|integer|bytea|timestamptz)\b", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value);
        var added = Regex.Matches(Sql, $@"ALTER TABLE geek_social\.{table}\s+ADD COLUMN IF NOT EXISTS ([a-z_]+)\s+(?:uuid|text)\b")
            .Select(m => m.Groups[1].Value);
        var dropped = Regex.Matches(Sql, $@"ALTER TABLE geek_social\.{table}\s+DROP COLUMN IF EXISTS ([a-z_]+)\s*;")
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        return created.Concat(added).Where(c => !dropped.Contains(c)).OrderBy(c => c, StringComparer.Ordinal).ToArray();
    }

    [Theory]
    [MemberData(nameof(Tables))]
    public void A_table_has_exactly_the_columns_its_row_class_maps(Type row, string table)
    {
        using var db = NewContext();
        var entity = db.Model.FindEntityType(row)!;
        Assert.Equal(table, entity.GetTableName());
        Assert.Equal(SocialDbContext.Schema, entity.GetSchema());

        var id = StoreObjectIdentifier.Table(table, SocialDbContext.Schema);
        var mapped = entity.GetProperties().Select(p => p.GetColumnName(id)!).OrderBy(c => c, StringComparer.Ordinal).ToArray();

        Assert.Equal(ScriptColumns(table), mapped);
    }

    [Fact]
    public void The_unique_indexes_the_context_names_are_the_ones_the_script_creates()
    {
        using var db = NewContext();
        var named = db.Model.GetEntityTypes()
            .SelectMany(e => e.GetIndexes())
            .Select(i => i.GetDatabaseName()!)
            .ToArray();

        Assert.NotEmpty(named);
        foreach (var name in named)
            Assert.Contains($"INDEX IF NOT EXISTS {name}", Sql);
    }

    private static string Const(string name) =>
        (string)typeof(SocialRepository).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    private static string[] Properties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanWrite)
            .Select(p => p.Name)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

    public static IEnumerable<object[]> SelectLists()
    {
        yield return new object[] { "AccountColumns", "AccountReadRow", "social_accounts" };
        yield return new object[] { "PostColumns", nameof(SocialPost), "social_posts" };
        yield return new object[] { "DraftColumns", "DraftReadRow", "reply_drafts" };
        yield return new object[] { "AuditColumns", nameof(ActionAudit), "action_audit" };
        yield return new object[] { "FailureColumns", nameof(SocialStepFailure), "step_failures" };
        yield return new object[] { "BusinessConnectionColumns", nameof(BusinessConnection), "business_connections" };
        yield return new object[] { "BusinessAssetColumns", nameof(BusinessAsset), "business_assets" };
        yield return new object[] { "HeldPostColumns", "HeldPostReadRow", "held_posts" };
        yield return new object[] { "HeldTargetColumns", nameof(HeldPostTarget), "held_post_targets" };
    }

    private static Type ModelNamed(string name) =>
        typeof(SocialRepository).GetNestedType(name, BindingFlags.NonPublic)
        ?? typeof(SocialPost).Assembly.GetType($"GeekApplication.Models.Social.{name}")!;

    [Theory]
    [MemberData(nameof(SelectLists))]
    public void A_select_list_names_real_columns_and_fills_every_property_of_its_model(string constant, string model, string table)
    {
        var select = Const(constant);
        var pairs = Regex.Matches(select, @"^\s*(\w+)\s+AS\s+(\w+)", RegexOptions.Multiline)
            .Select(m => (Column: m.Groups[1].Value, Alias: m.Groups[2].Value))
            .ToArray();

        Assert.Equal(Properties(ModelNamed(model)), pairs.Select(p => p.Alias).OrderBy(a => a, StringComparer.Ordinal).ToArray());
        var columns = ScriptColumns(table);
        foreach (var (column, alias) in pairs)
        {
            Assert.Contains(column, columns);
            Assert.Equal(alias, SocialDbContextPascal(column));
        }
    }

    /// <summary>"platform_account_id" to "PlatformAccountId", the property it should fill.</summary>
    private static string SocialDbContextPascal(string column) =>
        string.Concat(column.Split('_').Select(part => char.ToUpperInvariant(part[0]) + part[1..]));

    [Fact]
    public void The_event_select_fills_every_property_of_the_event_from_real_columns()
    {
        var select = Const("EventSelect");
        var aliases = Regex.Matches(select, @"\bAS\s+(\w+)").Select(m => m.Groups[1].Value).OrderBy(a => a, StringComparer.Ordinal).ToArray();
        Assert.Equal(Properties(typeof(EngagementEvent)), aliases);

        var eventColumns = ScriptColumns("engagement_events");
        foreach (Match m in Regex.Matches(select, @"\be\.(\w+)"))
            Assert.Contains(m.Groups[1].Value, eventColumns);
        foreach (Match m in Regex.Matches(select, @"\ba\.(\w+)"))
            Assert.Contains(m.Groups[1].Value, ScriptColumns("social_accounts"));
    }
}
