using System.Text.RegularExpressions;
using GeekApplication.Models.Video;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Video;
using GeekRepository.Infrastructure.Video;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GeekBackend.Tests.Video;

/// <summary>
/// P1.1: verifies 0152_geek_video_schema.sql against VideoDbContext, VideoModels vocabularies,
/// FORCE ROW LEVEL SECURITY, and SECURITY DEFINER functions with no live database required.
/// </summary>
public sealed class VideoSchemaParityTests
{
    private static string RepoRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GeekBackend.slnx")) && !Directory.Exists(Path.Combine(dir.FullName, "GeekRepository")))
            {
                dir = dir.Parent;
            }
            return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
        }
    }

    private static string Script(string relativePath) => Regex.Replace(
        File.ReadAllText(Path.Combine(RepoRoot, relativePath)),
        @"--[^\n]*",
        string.Empty);

    private static string Sql => Script("GeekRepository/Migrations/Sql/0152_geek_video_schema.sql");

    /// <summary>0200 replaces the content angle check that 0152 created and 0199 widened, so it holds the current vocabulary.</summary>
    private static string ContentAngleSql => Script("GeekRepository/Migrations/Sql/0200_geek_video_software_tutorial_content_angle.sql");

    private static VideoDbContext NewContext() =>
        new(
            new DbContextOptionsBuilder<VideoDbContext>()
                .UseNpgsql("Host=localhost;Database=never-opened")
                .Options,
            VideoTenant.For(Guid.NewGuid()));

    [Fact]
    public void Script_defines_non_bypass_app_role_and_grants_schema_usage()
    {
        var sql = Sql;
        Assert.Contains("CREATE ROLE geek_video_app NOLOGIN NOSUPERUSER NOBYPASSRLS", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT geek_video_app TO CURRENT_USER", sql, StringComparison.Ordinal);
        Assert.Contains("GRANT USAGE ON SCHEMA geek_video TO geek_video_app", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER DEFAULT PRIVILEGES IN SCHEMA geek_video GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO geek_video_app", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("PASSWORD", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BYPASSRLS", sql.Replace("NOBYPASSRLS", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Every_tenant_table_enables_and_forces_rls_and_matches_ef_model()
    {
        var sql0152 = Sql;
        var sql0186 = Script("GeekRepository/Migrations/Sql/0186_geek_video_quotas_and_billing_outbox.sql");
        var combinedSql = sql0152 + "\n" + sql0186;

        using var db = NewContext();
        var tenantTypes = db.Model.GetEntityTypes()
            .Where(t => typeof(IVideoTenantRow).IsAssignableFrom(t.ClrType))
            .ToList();

        Assert.Equal(7, tenantTypes.Count);

        var rlsTables = new HashSet<string>(StringComparer.Ordinal);
        foreach (var migrationSql in new[] { sql0152, sql0186 })
        {
            var rlsArrayMatch = Regex.Match(migrationSql, @"FOREACH\s+tbl\s+IN\s+ARRAY\s+ARRAY\[(.*?)\]", RegexOptions.Singleline);
            Assert.True(rlsArrayMatch.Success, "Missing FOREACH tbl IN ARRAY block for RLS setup.");
            foreach (Match m in Regex.Matches(rlsArrayMatch.Groups[1].Value, "'([a-z_]+)'"))
                rlsTables.Add(m.Groups[1].Value);

            Assert.Contains("ENABLE ROW LEVEL SECURITY", migrationSql, StringComparison.Ordinal);
            Assert.Contains("FORCE ROW LEVEL SECURITY", migrationSql, StringComparison.Ordinal);
            Assert.Contains("CREATE POLICY tenant_isolation ON geek_video.", migrationSql, StringComparison.Ordinal);
            Assert.Contains("USING (workspace_id = nullif(current_setting(''app.workspace_id'', true), '''')::uuid)", migrationSql, StringComparison.Ordinal);
            Assert.Contains("WITH CHECK (workspace_id = nullif(current_setting(''app.workspace_id'', true), '''')::uuid)", migrationSql, StringComparison.Ordinal);
        }

        Assert.Equal(tenantTypes.Count, rlsTables.Count);

        foreach (var entity in tenantTypes)
        {
            Assert.Equal("geek_video", entity.GetSchema());
            var table = entity.GetTableName()!;
            Assert.Contains(table, rlsTables);
            Assert.NotEmpty(entity.GetDeclaredQueryFilters());

            var workspaceProp = entity.FindProperty(nameof(IVideoTenantRow.WorkspaceId));
            Assert.NotNull(workspaceProp);
            Assert.Equal("workspace_id", workspaceProp!.GetColumnName());

            var efColumns = entity.GetProperties()
                .Select(p => p.GetColumnName())
                .OrderBy(name => name, StringComparer.Ordinal)
                .ToArray();
            var sqlColumns = TableColumns(combinedSql, table);
            Assert.Equal(sqlColumns, efColumns);
        }
    }

    [Fact]
    public void Version_columns_are_mapped_as_concurrency_tokens()
    {
        using var db = NewContext();

        var projectVersion = db.Model.FindEntityType(typeof(VideoProjectRow))!
            .FindProperty(nameof(VideoProjectRow.Version));
        Assert.NotNull(projectVersion);
        Assert.Equal("version", projectVersion!.GetColumnName());
        Assert.True(projectVersion.IsConcurrencyToken);

        var storyboardVersion = db.Model.FindEntityType(typeof(VideoStoryboardRow))!
            .FindProperty(nameof(VideoStoryboardRow.Version));
        Assert.NotNull(storyboardVersion);
        Assert.Equal("version", storyboardVersion!.GetColumnName());
        Assert.True(storyboardVersion.IsConcurrencyToken);
    }

    [Fact]
    public void Short_updated_at_is_mapped_as_concurrency_token()
    {
        using var db = NewContext();

        var shortUpdatedAt = db.Model.FindEntityType(typeof(VideoShortRow))!
            .FindProperty(nameof(VideoShortRow.UpdatedAt));
        Assert.NotNull(shortUpdatedAt);
        Assert.Equal("updated_at", shortUpdatedAt!.GetColumnName());
        Assert.True(shortUpdatedAt.IsConcurrencyToken);
    }

    [Fact]
    public void Check_constraints_match_video_model_vocabularies()
    {
        var sql = Sql;

        Assert.Equal(Ordered(VideoSourceTypes.All), CheckValues(sql, "ck_video_projects_source_type"));
        Assert.Equal(Ordered(VideoContentAngles.All), CheckValues(ContentAngleSql, "ck_video_projects_content_angle"));
        Assert.Equal(Ordered(VideoProjectStatuses.All), CheckValues(sql, "ck_video_projects_status"));
        Assert.Equal(Ordered(VideoAspectRatios.All), CheckValues(sql, "ck_video_storyboards_aspect_ratio"));
        Assert.Equal(Ordered(VideoShortSourceModes.All), CheckValues(sql, "ck_video_shorts_source_mode"));
        Assert.Equal(Ordered(VideoShortCropModes.All), CheckValues(sql, "ck_video_shorts_crop_mode"));
        Assert.Equal(Ordered(VideoShortStatuses.All), CheckValues(sql, "ck_video_shorts_status"));
        Assert.Equal(Ordered(RenderJobTypes.All), CheckValues(sql, "ck_render_jobs_job_type"));
        Assert.Equal(Ordered(RenderJobStatuses.All), CheckValues(sql, "ck_render_jobs_status"));
    }

    [Theory]
    [InlineData("resolve_tenant_brand_by_host(p_host text)", "resolve_tenant_brand_by_host(text)")]
    [InlineData("claim_next_render_job(p_worker_id text, p_lease_seconds integer)", "claim_next_render_job(text, integer)")]
    [InlineData("claim_render_job(p_job_id uuid, p_worker_id text, p_lease_seconds integer)", "claim_render_job(uuid, text, integer)")]
    [InlineData("extend_render_job_lease(p_job_id uuid, p_worker_id text, p_extend_seconds integer, p_status text DEFAULT NULL, p_progress_pct integer DEFAULT NULL)", "extend_render_job_lease(uuid, text, integer, text, integer)")]
    [InlineData("complete_render_job(p_job_id uuid, p_worker_id text, p_output_media_id uuid, p_thumbnail_media_id uuid, p_duration_ms integer, p_local_project_path text)", "complete_render_job(uuid, text, uuid, uuid, integer, text)")]
    [InlineData("fail_render_job(p_job_id uuid, p_worker_id text, p_error_message text)", "fail_render_job(uuid, text, text)")]
    [InlineData("get_render_job_for_worker(p_job_id uuid)", "get_render_job_for_worker(uuid)")]
    public void Security_definer_functions_pin_search_path_and_grant_execute_to_app_role(
        string signaturePrefix,
        string grantSignature)
    {
        var sql = Sql;
        var normalized = Regex.Replace(sql, @"\s+", " ");
        normalized = Regex.Replace(normalized, @"\(\s+", "(");
        normalized = Regex.Replace(normalized, @"\s+\)", ")");
        var fnStart = normalized.IndexOf($"CREATE OR REPLACE FUNCTION geek_video.{signaturePrefix}", StringComparison.Ordinal);
        Assert.True(fnStart >= 0, $"Missing function {signaturePrefix}");

        var fnEnd = normalized.IndexOf("$$;", fnStart, StringComparison.Ordinal);
        Assert.True(fnEnd > fnStart, $"Missing closing delimiter for {signaturePrefix}");

        var fnHeaderAndBody = normalized[fnStart..(fnEnd + 3)];
        Assert.Contains("SECURITY DEFINER", fnHeaderAndBody, StringComparison.Ordinal);
        Assert.Contains("SET search_path = pg_catalog, geek_video", fnHeaderAndBody, StringComparison.Ordinal);

        Assert.Contains($"REVOKE ALL ON FUNCTION geek_video.{grantSignature} FROM PUBLIC", normalized, StringComparison.Ordinal);
        Assert.Contains($"GRANT EXECUTE ON FUNCTION geek_video.{grantSignature} TO geek_video_app", normalized, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_tenant_brand_by_host_exposes_only_public_branding_columns()
    {
        var sql = Sql;
        var match = Regex.Match(
            sql,
            @"CREATE OR REPLACE FUNCTION geek_video\.resolve_tenant_brand_by_host\(p_host text\)\s*RETURNS TABLE\s*\((.*?)\)",
            RegexOptions.Singleline);
        Assert.True(match.Success, "Missing resolve_tenant_brand_by_host RETURNS TABLE signature.");

        var columns = Regex.Matches(match.Groups[1].Value, @"^\s*([a-z_]+)\s+", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .ToArray();

        Assert.Equal(
            ["workspace_id", "slug", "app_name", "logo_media_id", "favicon_media_id", "theme_tokens_json"],
            columns);
    }

    [Fact]
    public void Worker_functions_use_skip_locked_and_complete_handles_lapsed_lease_and_source_changed()
    {
        var sql = Sql;
        Assert.Contains("FOR UPDATE SKIP LOCKED", sql, StringComparison.Ordinal);
        Assert.Contains("duration_ms = p_duration_ms", sql, StringComparison.Ordinal);
        Assert.Contains("status = 'source_changed'", sql, StringComparison.Ordinal);
        Assert.Contains("v_job.worker_id IS DISTINCT FROM v_worker", sql, StringComparison.Ordinal);
        Assert.Contains("v_job.status IN ('ready', 'cancelled', 'failed', 'queued')", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Render_jobs_short_fk_cascades_on_delete_instead_of_setting_null()
    {
        var sql = Sql;
        var fkMatch = Regex.Match(sql, @"CONSTRAINT\s+fk_render_jobs_short\s+FOREIGN\s+KEY\s*\([^)]+\)\s*REFERENCES\s+geek_video\.video_shorts\s*\([^)]+\)\s*ON\s+DELETE\s+[A-Z\s()a-z_]+");
        Assert.True(fkMatch.Success, "Missing fk_render_jobs_short definition.");
        Assert.Contains("ON DELETE CASCADE", fkMatch.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("ON DELETE SET NULL", fkMatch.Value, StringComparison.Ordinal);

        using var db = NewContext();
        var shortEntity = db.Model.FindEntityType(typeof(VideoShortRow))!;
        var jobEntity = db.Model.FindEntityType(typeof(RenderJobRow))!;
        var boardEntity = db.Model.FindEntityType(typeof(VideoStoryboardRow))!;

        var shortProjectFk = Assert.Single(shortEntity.GetForeignKeys());
        Assert.Equal(DeleteBehavior.Cascade, shortProjectFk.DeleteBehavior);

        var boardProjectFk = Assert.Single(boardEntity.GetForeignKeys());
        Assert.Equal(DeleteBehavior.Cascade, boardProjectFk.DeleteBehavior);

        var jobFks = jobEntity.GetForeignKeys().ToList();
        Assert.Equal(2, jobFks.Count);
        Assert.All(jobFks, fk => Assert.Equal(DeleteBehavior.Cascade, fk.DeleteBehavior));
    }

    [Fact]
    public void Cancel_render_job_function_locks_row_atomically_under_invoker_rls()
    {
        var sql = Sql;
        var normalized = Regex.Replace(sql, @"\s+", " ");
        normalized = Regex.Replace(normalized, @"\(\s+", "(");
        normalized = Regex.Replace(normalized, @"\s+\)", ")");

        var fnStart = normalized.IndexOf("CREATE OR REPLACE FUNCTION geek_video.cancel_render_job(p_job_id uuid)", StringComparison.Ordinal);
        Assert.True(fnStart >= 0, "Missing function cancel_render_job(p_job_id uuid)");
        var fnEnd = normalized.IndexOf("$$;", fnStart, StringComparison.Ordinal);
        Assert.True(fnEnd > fnStart, "Missing closing delimiter for cancel_render_job");

        var fnBody = normalized[fnStart..(fnEnd + 3)];
        Assert.Contains("SECURITY INVOKER", fnBody, StringComparison.Ordinal);
        Assert.Contains("SET search_path = pg_catalog, geek_video", fnBody, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE", fnBody, StringComparison.Ordinal);
        Assert.Contains("status NOT IN ('ready', 'failed', 'cancelled')", fnBody, StringComparison.Ordinal);

        Assert.Contains("REVOKE ALL ON FUNCTION geek_video.cancel_render_job(uuid) FROM PUBLIC", normalized, StringComparison.Ordinal);
        Assert.Contains("GRANT EXECUTE ON FUNCTION geek_video.cancel_render_job(uuid) TO geek_video_app", normalized, StringComparison.Ordinal);

        var jobsControllerSource = Script("GeekRepository/Controllers/Video/VideoJobsRepoController.cs");
        Assert.Contains("geek_video.cancel_render_job", jobsControllerSource, StringComparison.Ordinal);

        using var db = NewContext();
        var statusProp = db.Model.FindEntityType(typeof(RenderJobRow))!.FindProperty(nameof(RenderJobRow.Status))!;
        Assert.True(statusProp.IsConcurrencyToken);
    }

    [Fact]
    public void Middleware_and_context_switch_to_app_role_and_workspace_setting()
    {
        var dbSource = Script("GeekRepository/Data/VideoDbContext.cs");
        var middlewareSource = Script("GeekRepository/Infrastructure/Video/VideoTenantMiddleware.cs");

        Assert.Contains("\"SET LOCAL ROLE geek_video_app\"", dbSource, StringComparison.Ordinal);
        Assert.Contains("set_config('app.workspace_id'", dbSource, StringComparison.Ordinal);
        Assert.Contains("SetAppRoleAsync", middlewareSource, StringComparison.Ordinal);
        Assert.Contains("UseWorkspaceAsync", middlewareSource, StringComparison.Ordinal);
    }

    private static string[] TableColumns(string sql, string table)
    {
        var match = Regex.Match(sql, $@"CREATE TABLE IF NOT EXISTS geek_video\.{table}\s*\((.*?)\)\s*;", RegexOptions.Singleline);
        Assert.True(match.Success, $"Table definition for geek_video.{table} not found.");
        return Regex.Matches(match.Groups[1].Value, @"^\s*([a-z_]+)\s+", RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value)
            .Where(name => name is not "constraint")
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] CheckValues(string sql, string constraintName)
    {
        var match = Regex.Match(sql, $@"CONSTRAINT\s+{constraintName}\s+CHECK\s*\([^)]*IN\s*\(([^)]*)\)");
        Assert.True(match.Success, $"Check constraint {constraintName} not found.");
        return Regex.Matches(match.Groups[1].Value, "'([^']+)'")
            .Select(m => m.Groups[1].Value)
            .OrderBy(v => v, StringComparer.Ordinal)
            .ToArray();
    }

    private static string[] Ordered(IEnumerable<string> values) =>
        values.OrderBy(v => v, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Complete_render_job_guard_migration_0157_matches_0152_and_controller_maps_invalid_param()
    {
        var sql0152 = Sql;
        var sql0157 = Script("GeekRepository/Migrations/Sql/0157_geek_video_complete_guard.sql");

        foreach (var (name, sql) in new[] { ("0152", sql0152), ("0157", sql0157) })
        {
            var normalized = Regex.Replace(sql, @"\s+", " ");
            normalized = Regex.Replace(normalized, @"\(\s+", "(");
            normalized = Regex.Replace(normalized, @"\s+\)", ")");

            var fnStart = normalized.IndexOf(
                "CREATE OR REPLACE FUNCTION geek_video.complete_render_job(p_job_id uuid, p_worker_id text, p_output_media_id uuid, p_thumbnail_media_id uuid, p_duration_ms integer, p_local_project_path text)",
                StringComparison.Ordinal);
            Assert.True(fnStart >= 0, $"Missing complete_render_job in {name}");
            var fnEnd = normalized.IndexOf("$$;", fnStart, StringComparison.Ordinal);
            Assert.True(fnEnd > fnStart, $"Missing closing delimiter in {name}");
            var body = normalized[fnStart..(fnEnd + 3)];

            Assert.Contains("SECURITY DEFINER", body, StringComparison.Ordinal);
            Assert.Contains("SET search_path = pg_catalog, geek_video", body, StringComparison.Ordinal);
            Assert.Contains("v_job.job_type IN ('long_form', 'short_repurpose', 're_export')", body, StringComparison.Ordinal);
            Assert.Contains("p_output_media_id IS NULL", body, StringComparison.Ordinal);
            Assert.Contains("ERRCODE = '22023'", body, StringComparison.Ordinal);
            Assert.Contains("REVOKE ALL ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) FROM PUBLIC", normalized, StringComparison.Ordinal);
            Assert.Contains("GRANT EXECUTE ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) TO geek_video_app", normalized, StringComparison.Ordinal);
        }

        var jobsControllerSource = Script("GeekRepository/Controllers/Video/VideoJobsRepoController.cs");
        Assert.Contains("PostgresErrorCodes.InvalidParameterValue", jobsControllerSource, StringComparison.Ordinal);
        Assert.Contains("VideoRepoSupport.Invalid(", jobsControllerSource, StringComparison.Ordinal);
    }

    [Fact]
    public void Preserve_custom_thumbnail_migration_0177_preserves_project_thumbnail_and_all_complete_guards()
    {
        var sql0177 = Script("GeekRepository/Migrations/Sql/0177_geek_video_preserve_custom_thumbnail.sql");
        var normalized = Regex.Replace(sql0177, @"\s+", " ");
        normalized = Regex.Replace(normalized, @"\(\s+", "(");
        normalized = Regex.Replace(normalized, @"\s+\)", ")");

        var fnStart = normalized.IndexOf(
            "CREATE OR REPLACE FUNCTION geek_video.complete_render_job(p_job_id uuid, p_worker_id text, p_output_media_id uuid, p_thumbnail_media_id uuid, p_duration_ms integer, p_local_project_path text)",
            StringComparison.Ordinal);
        Assert.True(fnStart >= 0, "Missing complete_render_job in 0177");
        var fnEnd = normalized.IndexOf("$$;", fnStart, StringComparison.Ordinal);
        Assert.True(fnEnd > fnStart, "Missing closing delimiter in 0177");
        var body = normalized[fnStart..(fnEnd + 3)];

        Assert.Contains("SECURITY DEFINER", body, StringComparison.Ordinal);
        Assert.Contains("SET search_path = pg_catalog, geek_video", body, StringComparison.Ordinal);
        Assert.Contains("v_job.job_type IN ('long_form', 'short_repurpose', 're_export')", body, StringComparison.Ordinal);
        Assert.Contains("p_output_media_id IS NULL", body, StringComparison.Ordinal);
        Assert.Contains("ERRCODE = '22023'", body, StringComparison.Ordinal);
        Assert.Contains("REVOKE ALL ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) FROM PUBLIC", normalized, StringComparison.Ordinal);
        Assert.Contains("GRANT EXECUTE ON FUNCTION geek_video.complete_render_job(uuid, text, uuid, uuid, integer, text) TO geek_video_app", normalized, StringComparison.Ordinal);

        // video_projects must preserve existing custom thumbnail_media_id when non-null.
        var projectUpdateMatch = Regex.Match(
            body,
            @"UPDATE geek_video\.video_projects SET .*? WHERE id = v_job\.video_project_id;",
            RegexOptions.Singleline);
        Assert.True(projectUpdateMatch.Success, "Missing UPDATE geek_video.video_projects statement in 0177");
        Assert.Contains("thumbnail_media_id = coalesce(thumbnail_media_id, p_thumbnail_media_id)", projectUpdateMatch.Value, StringComparison.Ordinal);
        Assert.DoesNotContain("thumbnail_media_id = coalesce(p_thumbnail_media_id, thumbnail_media_id)", projectUpdateMatch.Value, StringComparison.Ordinal);

        // render_jobs still records the worker's preview_frame thumbnail.
        var jobUpdateMatch = Regex.Match(
            body,
            @"UPDATE geek_video\.render_jobs SET .*? WHERE id = p_job_id",
            RegexOptions.Singleline);
        Assert.True(jobUpdateMatch.Success, "Missing UPDATE geek_video.render_jobs statement in 0177");
        Assert.Contains("thumbnail_media_id = coalesce(p_thumbnail_media_id, thumbnail_media_id)", jobUpdateMatch.Value, StringComparison.Ordinal);
    }
}
