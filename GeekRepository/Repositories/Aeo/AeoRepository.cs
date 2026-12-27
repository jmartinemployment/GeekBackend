using System.Text.Json;
using Dapper;
using GeekApplication.Interfaces.Aeo;
using GeekApplication.Models.Aeo;
using GeekRepository.Infrastructure;
using Npgsql;

namespace GeekRepository.Repositories.Aeo;

/// <summary>
/// Dapper-backed PostgreSQL repository for the isolated <c>geek_aeo</c> schema.
/// </summary>
public sealed class AeoRepository(IDbConnectionFactory db) : IAeoRepository
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // ----- Sites -----

    public async Task<IReadOnlyList<AeoSite>> ListSitesAsync(string ownerUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(ownerUserId))
            return Array.Empty<AeoSite>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<SiteRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   owner_user_id AS OwnerUserId,
                   domain AS Domain,
                   brand_name AS BrandName,
                   brand_variants::text AS BrandVariantsJson,
                   competitors::text AS CompetitorsJson,
                   created_at AS CreatedAt,
                   updated_at AS UpdatedAt
              FROM geek_aeo.sites
             WHERE owner_user_id = @ownerUserId
             ORDER BY created_at DESC;
            """,
            new { ownerUserId },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    public async Task<AeoSite?> GetSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty || string.IsNullOrWhiteSpace(ownerUserId))
            return null;

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<SiteRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   owner_user_id AS OwnerUserId,
                   domain AS Domain,
                   brand_name AS BrandName,
                   brand_variants::text AS BrandVariantsJson,
                   competitors::text AS CompetitorsJson,
                   created_at AS CreatedAt,
                   updated_at AS UpdatedAt
              FROM geek_aeo.sites
             WHERE id = @siteId AND owner_user_id = @ownerUserId;
            """,
            new { siteId, ownerUserId },
            cancellationToken: ct));

        return row?.ToModel();
    }

    public async Task<AeoSite> CreateSiteAsync(AeoSite site, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(site);

        var id = site.Id == Guid.Empty ? Guid.NewGuid() : site.Id;
        var now = DateTime.UtcNow;
        var createdAt = site.CreatedAt == default ? now : EnsureUtc(site.CreatedAt);
        var updatedAt = site.UpdatedAt == default ? createdAt : EnsureUtc(site.UpdatedAt);

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleAsync<SiteRow>(new CommandDefinition(
            """
            INSERT INTO geek_aeo.sites (
                id, owner_user_id, domain, brand_name, brand_variants, competitors, created_at, updated_at
            )
            VALUES (
                @id, @OwnerUserId, @Domain, @BrandName, @brandVariantsJson::jsonb, @competitorsJson::jsonb, @createdAt, @updatedAt
            )
            RETURNING id AS Id,
                      owner_user_id AS OwnerUserId,
                      domain AS Domain,
                      brand_name AS BrandName,
                      brand_variants::text AS BrandVariantsJson,
                      competitors::text AS CompetitorsJson,
                      created_at AS CreatedAt,
                      updated_at AS UpdatedAt;
            """,
            new
            {
                id,
                site.OwnerUserId,
                site.Domain,
                site.BrandName,
                brandVariantsJson = Serialize(site.BrandVariants),
                competitorsJson = Serialize(site.Competitors),
                createdAt,
                updatedAt,
            },
            cancellationToken: ct));

        return row.ToModel();
    }

    public async Task<AeoSite?> UpdateSiteAsync(AeoSite site, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(site);
        if (site.Id == Guid.Empty || string.IsNullOrWhiteSpace(site.OwnerUserId))
            return null;

        var updatedAt = DateTime.UtcNow;

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<SiteRow>(new CommandDefinition(
            """
            UPDATE geek_aeo.sites
               SET domain = @Domain,
                   brand_name = @BrandName,
                   brand_variants = @brandVariantsJson::jsonb,
                   competitors = @competitorsJson::jsonb,
                   updated_at = @updatedAt
             WHERE id = @Id AND owner_user_id = @OwnerUserId
            RETURNING id AS Id,
                      owner_user_id AS OwnerUserId,
                      domain AS Domain,
                      brand_name AS BrandName,
                      brand_variants::text AS BrandVariantsJson,
                      competitors::text AS CompetitorsJson,
                      created_at AS CreatedAt,
                      updated_at AS UpdatedAt;
            """,
            new
            {
                site.Id,
                site.OwnerUserId,
                site.Domain,
                site.BrandName,
                brandVariantsJson = Serialize(site.BrandVariants),
                competitorsJson = Serialize(site.Competitors),
                updatedAt,
            },
            cancellationToken: ct));

        return row?.ToModel();
    }

    public async Task<bool> DeleteSiteAsync(Guid siteId, string ownerUserId, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty || string.IsNullOrWhiteSpace(ownerUserId))
            return false;

        await using var conn = await OpenAsync(ct);
        var affected = await conn.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM geek_aeo.sites
             WHERE id = @siteId AND owner_user_id = @ownerUserId;
            """,
            new { siteId, ownerUserId },
            cancellationToken: ct));

        return affected > 0;
    }

    // ----- Prompts -----

    public async Task<IReadOnlyList<AeoPrompt>> ListPromptsAsync(Guid siteId, bool activeOnly = false, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty)
            return Array.Empty<AeoPrompt>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<PromptRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   prompt_text AS PromptText,
                   topic AS Topic,
                   buying_stage AS BuyingStage,
                   target_url AS TargetUrl,
                   source AS Source,
                   is_active AS IsActive,
                   created_at AS CreatedAt
              FROM geek_aeo.prompts
             WHERE site_id = @siteId
               AND (@activeOnly = FALSE OR is_active = TRUE)
             ORDER BY created_at ASC;
            """,
            new { siteId, activeOnly },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    public async Task<AeoPrompt?> GetPromptAsync(Guid promptId, CancellationToken ct = default)
    {
        if (promptId == Guid.Empty)
            return null;

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<PromptRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   prompt_text AS PromptText,
                   topic AS Topic,
                   buying_stage AS BuyingStage,
                   target_url AS TargetUrl,
                   source AS Source,
                   is_active AS IsActive,
                   created_at AS CreatedAt
              FROM geek_aeo.prompts
             WHERE id = @promptId;
            """,
            new { promptId },
            cancellationToken: ct));

        return row?.ToModel();
    }

    public async Task<AeoPrompt> CreatePromptAsync(AeoPrompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);

        var id = prompt.Id == Guid.Empty ? Guid.NewGuid() : prompt.Id;
        var createdAt = prompt.CreatedAt == default ? DateTime.UtcNow : EnsureUtc(prompt.CreatedAt);

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleAsync<PromptRow>(new CommandDefinition(
            """
            INSERT INTO geek_aeo.prompts (
                id, site_id, prompt_text, topic, buying_stage, target_url, source, is_active, created_at
            )
            VALUES (
                @id, @SiteId, @PromptText, @Topic, @BuyingStage, @TargetUrl, @Source, @IsActive, @createdAt
            )
            RETURNING id AS Id,
                      site_id AS SiteId,
                      prompt_text AS PromptText,
                      topic AS Topic,
                      buying_stage AS BuyingStage,
                      target_url AS TargetUrl,
                      source AS Source,
                      is_active AS IsActive,
                      created_at AS CreatedAt;
            """,
            new
            {
                id,
                prompt.SiteId,
                prompt.PromptText,
                prompt.Topic,
                prompt.BuyingStage,
                prompt.TargetUrl,
                prompt.Source,
                prompt.IsActive,
                createdAt,
            },
            cancellationToken: ct));

        return row.ToModel();
    }

    public async Task<IReadOnlyList<AeoPrompt>> UpsertPromptsAsync(Guid siteId, IReadOnlyList<AeoPrompt> prompts, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompts);
        if (siteId == Guid.Empty || prompts.Count == 0)
            return Array.Empty<AeoPrompt>();

        await using var conn = await OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        var results = new List<AeoPrompt>(prompts.Count);
        var now = DateTime.UtcNow;

        foreach (var prompt in prompts)
        {
            var id = prompt.Id == Guid.Empty ? Guid.NewGuid() : prompt.Id;
            var createdAt = prompt.CreatedAt == default ? now : EnsureUtc(prompt.CreatedAt);

            var row = await conn.QuerySingleAsync<PromptRow>(new CommandDefinition(
                """
                INSERT INTO geek_aeo.prompts (
                    id, site_id, prompt_text, topic, buying_stage, target_url, source, is_active, created_at
                )
                VALUES (
                    @id, @siteId, @PromptText, @Topic, @BuyingStage, @TargetUrl, @Source, @IsActive, @createdAt
                )
                ON CONFLICT (site_id, prompt_text) DO UPDATE
                   SET topic = EXCLUDED.topic,
                       buying_stage = EXCLUDED.buying_stage,
                       target_url = EXCLUDED.target_url,
                       source = EXCLUDED.source,
                       is_active = EXCLUDED.is_active
                RETURNING id AS Id,
                          site_id AS SiteId,
                          prompt_text AS PromptText,
                          topic AS Topic,
                          buying_stage AS BuyingStage,
                          target_url AS TargetUrl,
                          source AS Source,
                          is_active AS IsActive,
                          created_at AS CreatedAt;
                """,
                new
                {
                    id,
                    siteId,
                    prompt.PromptText,
                    prompt.Topic,
                    prompt.BuyingStage,
                    prompt.TargetUrl,
                    prompt.Source,
                    prompt.IsActive,
                    createdAt,
                },
                transaction: tx,
                cancellationToken: ct));

            results.Add(row.ToModel());
        }

        await tx.CommitAsync(ct);
        return results;
    }

    public async Task<AeoPrompt?> UpdatePromptAsync(AeoPrompt prompt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        if (prompt.Id == Guid.Empty || prompt.SiteId == Guid.Empty)
            return null;

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<PromptRow>(new CommandDefinition(
            """
            UPDATE geek_aeo.prompts
               SET prompt_text = @PromptText,
                   topic = @Topic,
                   buying_stage = @BuyingStage,
                   target_url = @TargetUrl,
                   source = @Source,
                   is_active = @IsActive
             WHERE id = @Id AND site_id = @SiteId
            RETURNING id AS Id,
                      site_id AS SiteId,
                      prompt_text AS PromptText,
                      topic AS Topic,
                      buying_stage AS BuyingStage,
                      target_url AS TargetUrl,
                      source AS Source,
                      is_active AS IsActive,
                      created_at AS CreatedAt;
            """,
            new
            {
                prompt.Id,
                prompt.SiteId,
                prompt.PromptText,
                prompt.Topic,
                prompt.BuyingStage,
                prompt.TargetUrl,
                prompt.Source,
                prompt.IsActive,
            },
            cancellationToken: ct));

        return row?.ToModel();
    }

    public async Task<bool> DeletePromptAsync(Guid promptId, Guid siteId, CancellationToken ct = default)
    {
        if (promptId == Guid.Empty || siteId == Guid.Empty)
            return false;

        await using var conn = await OpenAsync(ct);
        var affected = await conn.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM geek_aeo.prompts
             WHERE id = @promptId AND site_id = @siteId;
            """,
            new { promptId, siteId },
            cancellationToken: ct));

        return affected > 0;
    }

    // ----- Sweep runs -----

    public async Task<AeoSweepRun> CreateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);

        var id = run.Id == Guid.Empty ? Guid.NewGuid() : run.Id;
        var startedAt = run.StartedAt == default ? DateTime.UtcNow : EnsureUtc(run.StartedAt);
        var completedAt = EnsureUtc(run.CompletedAt);

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleAsync<SweepRunRow>(new CommandDefinition(
            """
            INSERT INTO geek_aeo.sweep_runs (
                id, site_id, trigger_type, status, engines, sample_count,
                total_samples, completed_samples, failed_samples, error_message, started_at, completed_at
            )
            VALUES (
                @id, @SiteId, @TriggerType, @Status, @enginesJson::jsonb, @SampleCount,
                @TotalSamples, @CompletedSamples, @FailedSamples, @ErrorMessage, @startedAt, @completedAt
            )
            RETURNING id AS Id,
                      site_id AS SiteId,
                      trigger_type AS TriggerType,
                      status AS Status,
                      engines::text AS EnginesJson,
                      sample_count AS SampleCount,
                      total_samples AS TotalSamples,
                      completed_samples AS CompletedSamples,
                      failed_samples AS FailedSamples,
                      error_message AS ErrorMessage,
                      started_at AS StartedAt,
                      completed_at AS CompletedAt;
            """,
            new
            {
                id,
                run.SiteId,
                run.TriggerType,
                run.Status,
                enginesJson = Serialize(run.Engines),
                run.SampleCount,
                run.TotalSamples,
                run.CompletedSamples,
                run.FailedSamples,
                run.ErrorMessage,
                startedAt,
                completedAt,
            },
            cancellationToken: ct));

        return row.ToModel();
    }

    public async Task<AeoSweepRun?> GetSweepRunAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty)
            return null;

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<SweepRunRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   trigger_type AS TriggerType,
                   status AS Status,
                   engines::text AS EnginesJson,
                   sample_count AS SampleCount,
                   total_samples AS TotalSamples,
                   completed_samples AS CompletedSamples,
                   failed_samples AS FailedSamples,
                   error_message AS ErrorMessage,
                   started_at AS StartedAt,
                   completed_at AS CompletedAt
              FROM geek_aeo.sweep_runs
             WHERE id = @runId;
            """,
            new { runId },
            cancellationToken: ct));

        return row?.ToModel();
    }

    public async Task<IReadOnlyList<AeoSweepRun>> ListSweepRunsAsync(Guid siteId, int limit = 20, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty || limit <= 0)
            return Array.Empty<AeoSweepRun>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<SweepRunRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   trigger_type AS TriggerType,
                   status AS Status,
                   engines::text AS EnginesJson,
                   sample_count AS SampleCount,
                   total_samples AS TotalSamples,
                   completed_samples AS CompletedSamples,
                   failed_samples AS FailedSamples,
                   error_message AS ErrorMessage,
                   started_at AS StartedAt,
                   completed_at AS CompletedAt
              FROM geek_aeo.sweep_runs
             WHERE site_id = @siteId
             ORDER BY started_at DESC
             LIMIT @limit;
            """,
            new { siteId, limit },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    public async Task UpdateSweepRunAsync(AeoSweepRun run, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Id == Guid.Empty)
            return;

        await using var conn = await OpenAsync(ct);
        await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE geek_aeo.sweep_runs
               SET status = @Status,
                   engines = @enginesJson::jsonb,
                   sample_count = @SampleCount,
                   total_samples = @TotalSamples,
                   completed_samples = @CompletedSamples,
                   failed_samples = @FailedSamples,
                   error_message = @ErrorMessage,
                   completed_at = @completedAt
             WHERE id = @Id;
            """,
            new
            {
                run.Id,
                run.Status,
                enginesJson = Serialize(run.Engines),
                run.SampleCount,
                run.TotalSamples,
                run.CompletedSamples,
                run.FailedSamples,
                run.ErrorMessage,
                completedAt = EnsureUtc(run.CompletedAt),
            },
            cancellationToken: ct));
    }

    public async Task<int> FailStaleRunningSweepsAsync(string errorMessage, CancellationToken ct = default)
    {
        var completedAt = DateTime.UtcNow;

        await using var conn = await OpenAsync(ct);
        return await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE geek_aeo.sweep_runs
               SET status = 'failed',
                   error_message = @errorMessage,
                   completed_at = @completedAt
             WHERE status IN ('queued', 'running');
            """,
            new { errorMessage, completedAt },
            cancellationToken: ct));
    }

    // ----- Sweep results & score summaries -----

    public async Task<AeoSweepResult> InsertSweepResultAsync(AeoSweepResult result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        var id = result.Id == Guid.Empty ? Guid.NewGuid() : result.Id;
        var executedAt = result.ExecutedAt == default ? DateTime.UtcNow : EnsureUtc(result.ExecutedAt);

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleAsync<SweepResultRow>(new CommandDefinition(
            """
            INSERT INTO geek_aeo.sweep_results (
                id, sweep_run_id, site_id, prompt_id, engine, model, web_search_enabled,
                conditions_hash, sample_index, raw_answer, cited_urls, mentioned, cited,
                position, competitor_mentions, status, error_message, executed_at
            )
            VALUES (
                @id, @SweepRunId, @SiteId, @PromptId, @Engine, @Model, @WebSearchEnabled,
                @ConditionsHash, @SampleIndex, @RawAnswer, @citedUrlsJson::jsonb, @Mentioned, @Cited,
                @Position, @competitorMentionsJson::jsonb, @Status, @ErrorMessage, @executedAt
            )
            RETURNING id AS Id,
                      sweep_run_id AS SweepRunId,
                      site_id AS SiteId,
                      prompt_id AS PromptId,
                      engine AS Engine,
                      model AS Model,
                      web_search_enabled AS WebSearchEnabled,
                      conditions_hash AS ConditionsHash,
                      sample_index AS SampleIndex,
                      raw_answer AS RawAnswer,
                      cited_urls::text AS CitedUrlsJson,
                      mentioned AS Mentioned,
                      cited AS Cited,
                      position AS Position,
                      competitor_mentions::text AS CompetitorMentionsJson,
                      status AS Status,
                      error_message AS ErrorMessage,
                      executed_at AS ExecutedAt;
            """,
            new
            {
                id,
                result.SweepRunId,
                result.SiteId,
                result.PromptId,
                result.Engine,
                result.Model,
                result.WebSearchEnabled,
                result.ConditionsHash,
                result.SampleIndex,
                result.RawAnswer,
                citedUrlsJson = Serialize(result.CitedUrls),
                result.Mentioned,
                result.Cited,
                result.Position,
                competitorMentionsJson = Serialize(result.CompetitorMentions),
                result.Status,
                result.ErrorMessage,
                executedAt,
            },
            cancellationToken: ct));

        return row.ToModel();
    }

    public async Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsByRunAsync(Guid runId, CancellationToken ct = default)
    {
        if (runId == Guid.Empty)
            return Array.Empty<AeoSweepResult>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<SweepResultRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   sweep_run_id AS SweepRunId,
                   site_id AS SiteId,
                   prompt_id AS PromptId,
                   engine AS Engine,
                   model AS Model,
                   web_search_enabled AS WebSearchEnabled,
                   conditions_hash AS ConditionsHash,
                   sample_index AS SampleIndex,
                   raw_answer AS RawAnswer,
                   cited_urls::text AS CitedUrlsJson,
                   mentioned AS Mentioned,
                   cited AS Cited,
                   position AS Position,
                   competitor_mentions::text AS CompetitorMentionsJson,
                   status AS Status,
                   error_message AS ErrorMessage,
                   executed_at AS ExecutedAt
              FROM geek_aeo.sweep_results
             WHERE sweep_run_id = @runId
             ORDER BY executed_at ASC, sample_index ASC;
            """,
            new { runId },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    public async Task<IReadOnlyList<AeoSweepResult>> ListSweepResultsBySiteAsync(
        Guid siteId,
        string? conditionsHash = null,
        int limit = 500,
        CancellationToken ct = default)
    {
        if (siteId == Guid.Empty || limit <= 0)
            return Array.Empty<AeoSweepResult>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<SweepResultRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   sweep_run_id AS SweepRunId,
                   site_id AS SiteId,
                   prompt_id AS PromptId,
                   engine AS Engine,
                   model AS Model,
                   web_search_enabled AS WebSearchEnabled,
                   conditions_hash AS ConditionsHash,
                   sample_index AS SampleIndex,
                   raw_answer AS RawAnswer,
                   cited_urls::text AS CitedUrlsJson,
                   mentioned AS Mentioned,
                   cited AS Cited,
                   position AS Position,
                   competitor_mentions::text AS CompetitorMentionsJson,
                   status AS Status,
                   error_message AS ErrorMessage,
                   executed_at AS ExecutedAt
              FROM geek_aeo.sweep_results
             WHERE site_id = @siteId
               AND (@conditionsHash IS NULL OR conditions_hash = @conditionsHash)
             ORDER BY executed_at DESC
             LIMIT @limit;
            """,
            new { siteId, conditionsHash, limit },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    public async Task<IReadOnlyList<AeoScoreSummary>> GetScoreSummariesAsync(
        Guid siteId,
        string? conditionsHash = null,
        CancellationToken ct = default)
    {
        if (siteId == Guid.Empty)
            return Array.Empty<AeoScoreSummary>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<ScoreSourceRow>(new CommandDefinition(
            """
            SELECT site_id AS SiteId,
                   engine AS Engine,
                   model AS Model,
                   web_search_enabled AS WebSearchEnabled,
                   conditions_hash AS ConditionsHash,
                   date_trunc('day', executed_at AT TIME ZONE 'UTC') AS PeriodStart,
                   mentioned AS Mentioned,
                   cited AS Cited,
                   status AS Status,
                   competitor_mentions::text AS CompetitorMentionsJson
              FROM geek_aeo.sweep_results
             WHERE site_id = @siteId
               AND (@conditionsHash IS NULL OR conditions_hash = @conditionsHash)
             ORDER BY PeriodStart ASC, engine ASC, model ASC;
            """,
            new { siteId, conditionsHash },
            cancellationToken: ct));

        var buckets = new Dictionary<(string Engine, string Model, bool WebSearchEnabled, string ConditionsHash, DateTime PeriodStart), List<ScoreSourceRow>>();
        foreach (var row in rows)
        {
            var period = DateTime.SpecifyKind(row.PeriodStart, DateTimeKind.Utc);
            var key = (row.Engine, row.Model, row.WebSearchEnabled, row.ConditionsHash, period);
            if (!buckets.TryGetValue(key, out var list))
            {
                list = new List<ScoreSourceRow>();
                buckets[key] = list;
            }
            list.Add(row);
        }

        var summaries = new List<AeoScoreSummary>(buckets.Count);
        foreach (var (key, bucketRows) in buckets)
        {
            var totalSamples = bucketRows.Count;
            var successful = bucketRows.Where(static r => string.Equals(r.Status, "completed", StringComparison.OrdinalIgnoreCase)).ToList();
            var successfulSamples = successful.Count;
            var mentionCount = successful.Count(static r => r.Mentioned);
            var citationCount = successful.Count(static r => r.Cited);

            var competitorCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in successful)
            {
                foreach (var competitor in Deserialize<List<string>>(r.CompetitorMentionsJson) ?? Enumerable.Empty<string>())
                {
                    if (string.IsNullOrWhiteSpace(competitor)) continue;
                    competitorCounts[competitor] = competitorCounts.GetValueOrDefault(competitor) + 1;
                }
            }

            var totalCompetitorMentions = competitorCounts.Values.Sum();
            var sovDenominator = mentionCount + totalCompetitorMentions;

            summaries.Add(new AeoScoreSummary
            {
                SiteId = siteId,
                Engine = key.Engine,
                Model = key.Model,
                WebSearchEnabled = key.WebSearchEnabled,
                ConditionsHash = key.ConditionsHash,
                PeriodStart = key.PeriodStart,
                TotalSamples = totalSamples,
                SuccessfulSamples = successfulSamples,
                MentionCount = mentionCount,
                CitationCount = citationCount,
                MentionRate = successfulSamples > 0 ? (double)mentionCount / successfulSamples : 0d,
                CitationRate = successfulSamples > 0 ? (double)citationCount / successfulSamples : 0d,
                ShareOfVoice = sovDenominator > 0 ? (double)mentionCount / sovDenominator : 0d,
                CompetitorMentionCounts = competitorCounts,
            });
        }

        return summaries;
    }

    // ----- Audit snapshots -----

    public async Task<AeoAuditSnapshot> InsertAuditSnapshotAsync(AeoAuditSnapshot snapshot, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var id = snapshot.Id == Guid.Empty ? Guid.NewGuid() : snapshot.Id;
        var createdAt = snapshot.CreatedAt == default ? DateTime.UtcNow : EnsureUtc(snapshot.CreatedAt);

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleAsync<AuditSnapshotRow>(new CommandDefinition(
            """
            INSERT INTO geek_aeo.audit_snapshots (
                id, site_id, robots_allowed_bots, pages_checked, direct_answer_count,
                faq_schema_count, article_schema_count, how_to_schema_count, findings, created_at
            )
            VALUES (
                @id, @SiteId, @robotsJson::jsonb, @PagesChecked, @DirectAnswerCount,
                @FaqSchemaCount, @ArticleSchemaCount, @HowToSchemaCount, @findingsJson::jsonb, @createdAt
            )
            RETURNING id AS Id,
                      site_id AS SiteId,
                      robots_allowed_bots::text AS RobotsAllowedBotsJson,
                      pages_checked AS PagesChecked,
                      direct_answer_count AS DirectAnswerCount,
                      faq_schema_count AS FaqSchemaCount,
                      article_schema_count AS ArticleSchemaCount,
                      how_to_schema_count AS HowToSchemaCount,
                      findings::text AS FindingsJson,
                      created_at AS CreatedAt;
            """,
            new
            {
                id,
                snapshot.SiteId,
                robotsJson = Serialize(snapshot.RobotsAllowedBots),
                snapshot.PagesChecked,
                snapshot.DirectAnswerCount,
                snapshot.FaqSchemaCount,
                snapshot.ArticleSchemaCount,
                snapshot.HowToSchemaCount,
                findingsJson = Serialize(snapshot.Findings),
                createdAt,
            },
            cancellationToken: ct));

        return row.ToModel();
    }

    public async Task<AeoAuditSnapshot?> GetLatestAuditSnapshotAsync(Guid siteId, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty)
            return null;

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<AuditSnapshotRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   robots_allowed_bots::text AS RobotsAllowedBotsJson,
                   pages_checked AS PagesChecked,
                   direct_answer_count AS DirectAnswerCount,
                   faq_schema_count AS FaqSchemaCount,
                   article_schema_count AS ArticleSchemaCount,
                   how_to_schema_count AS HowToSchemaCount,
                   findings::text AS FindingsJson,
                   created_at AS CreatedAt
              FROM geek_aeo.audit_snapshots
             WHERE site_id = @siteId
             ORDER BY created_at DESC
             LIMIT 1;
            """,
            new { siteId },
            cancellationToken: ct));

        return row?.ToModel();
    }

    public async Task<IReadOnlyList<AeoAuditSnapshot>> ListAuditSnapshotsAsync(Guid siteId, int limit = 20, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty || limit <= 0)
            return Array.Empty<AeoAuditSnapshot>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<AuditSnapshotRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   robots_allowed_bots::text AS RobotsAllowedBotsJson,
                   pages_checked AS PagesChecked,
                   direct_answer_count AS DirectAnswerCount,
                   faq_schema_count AS FaqSchemaCount,
                   article_schema_count AS ArticleSchemaCount,
                   how_to_schema_count AS HowToSchemaCount,
                   findings::text AS FindingsJson,
                   created_at AS CreatedAt
              FROM geek_aeo.audit_snapshots
             WHERE site_id = @siteId
             ORDER BY created_at DESC
             LIMIT @limit;
            """,
            new { siteId, limit },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    // ----- Gap actions -----

    public async Task<IReadOnlyList<AeoGapAction>> ListGapActionsAsync(Guid siteId, string? status = null, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty)
            return Array.Empty<AeoGapAction>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<GapActionRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   prompt_id AS PromptId,
                   title AS Title,
                   description AS Description,
                   target_url AS TargetUrl,
                   priority AS Priority,
                   status AS Status,
                   created_at AS CreatedAt,
                   updated_at AS UpdatedAt
              FROM geek_aeo.gap_actions
             WHERE site_id = @siteId
               AND (@status IS NULL OR status = @status)
             ORDER BY updated_at DESC, created_at DESC;
            """,
            new { siteId, status },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    public async Task<AeoGapAction> UpsertGapActionAsync(AeoGapAction action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);

        var id = action.Id == Guid.Empty ? Guid.NewGuid() : action.Id;
        var now = DateTime.UtcNow;
        var createdAt = action.CreatedAt == default ? now : EnsureUtc(action.CreatedAt);
        var updatedAt = action.UpdatedAt == default ? now : EnsureUtc(action.UpdatedAt);

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleAsync<GapActionRow>(new CommandDefinition(
            """
            INSERT INTO geek_aeo.gap_actions (
                id, site_id, prompt_id, title, description, target_url, priority, status, created_at, updated_at
            )
            VALUES (
                @id, @SiteId, @PromptId, @Title, @Description, @TargetUrl, @Priority, @Status, @createdAt, @updatedAt
            )
            ON CONFLICT (id) DO UPDATE
               SET prompt_id = EXCLUDED.prompt_id,
                   title = EXCLUDED.title,
                   description = EXCLUDED.description,
                   target_url = EXCLUDED.target_url,
                   priority = EXCLUDED.priority,
                   status = EXCLUDED.status,
                   updated_at = EXCLUDED.updated_at
            RETURNING id AS Id,
                      site_id AS SiteId,
                      prompt_id AS PromptId,
                      title AS Title,
                      description AS Description,
                      target_url AS TargetUrl,
                      priority AS Priority,
                      status AS Status,
                      created_at AS CreatedAt,
                      updated_at AS UpdatedAt;
            """,
            new
            {
                id,
                action.SiteId,
                action.PromptId,
                action.Title,
                action.Description,
                action.TargetUrl,
                action.Priority,
                action.Status,
                createdAt,
                updatedAt,
            },
            cancellationToken: ct));

        return row.ToModel();
    }

    public async Task<bool> UpdateGapActionStatusAsync(Guid actionId, Guid siteId, string status, CancellationToken ct = default)
    {
        if (actionId == Guid.Empty || siteId == Guid.Empty || string.IsNullOrWhiteSpace(status))
            return false;

        await using var conn = await OpenAsync(ct);
        var affected = await conn.ExecuteAsync(new CommandDefinition(
            """
            UPDATE geek_aeo.gap_actions
               SET status = @status,
                   updated_at = @updatedAt
             WHERE id = @actionId AND site_id = @siteId;
            """,
            new { actionId, siteId, status, updatedAt = DateTime.UtcNow },
            cancellationToken: ct));

        return affected > 0;
    }

    // ----- Site change tags -----

    public async Task<IReadOnlyList<AeoChangeTag>> ListChangeTagsAsync(Guid siteId, int limit = 50, CancellationToken ct = default)
    {
        if (siteId == Guid.Empty || limit <= 0)
            return Array.Empty<AeoChangeTag>();

        await using var conn = await OpenAsync(ct);
        var rows = await conn.QueryAsync<ChangeTagRow>(new CommandDefinition(
            """
            SELECT id AS Id,
                   site_id AS SiteId,
                   tag_date AS TagDate,
                   category AS Category,
                   title AS Title,
                   notes AS Notes,
                   url AS Url,
                   created_at AS CreatedAt
              FROM geek_aeo.site_change_tags
             WHERE site_id = @siteId
             ORDER BY tag_date DESC, created_at DESC
             LIMIT @limit;
            """,
            new { siteId, limit },
            cancellationToken: ct));

        return rows.Select(static r => r.ToModel()).ToList();
    }

    public async Task<AeoChangeTag> CreateChangeTagAsync(AeoChangeTag tag, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(tag);

        var id = tag.Id == Guid.Empty ? Guid.NewGuid() : tag.Id;
        var createdAt = tag.CreatedAt == default ? DateTime.UtcNow : EnsureUtc(tag.CreatedAt);

        await using var conn = await OpenAsync(ct);
        var row = await conn.QuerySingleAsync<ChangeTagRow>(new CommandDefinition(
            """
            INSERT INTO geek_aeo.site_change_tags (
                id, site_id, tag_date, category, title, notes, url, created_at
            )
            VALUES (
                @id, @SiteId, @TagDate, @Category, @Title, @Notes, @Url, @createdAt
            )
            RETURNING id AS Id,
                      site_id AS SiteId,
                      tag_date AS TagDate,
                      category AS Category,
                      title AS Title,
                      notes AS Notes,
                      url AS Url,
                      created_at AS CreatedAt;
            """,
            new
            {
                id,
                tag.SiteId,
                tag.TagDate,
                tag.Category,
                tag.Title,
                tag.Notes,
                tag.Url,
                createdAt,
            },
            cancellationToken: ct));

        return row.ToModel();
    }

    public async Task<bool> DeleteChangeTagAsync(Guid tagId, Guid siteId, CancellationToken ct = default)
    {
        if (tagId == Guid.Empty || siteId == Guid.Empty)
            return false;

        await using var conn = await OpenAsync(ct);
        var affected = await conn.ExecuteAsync(new CommandDefinition(
            """
            DELETE FROM geek_aeo.site_change_tags
             WHERE id = @tagId AND site_id = @siteId;
            """,
            new { tagId, siteId },
            cancellationToken: ct));

        return affected > 0;
    }

    // ----- Helpers -----

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var created = db.CreateConnection();
        if (created is not NpgsqlConnection conn)
        {
            created.Dispose();
            throw new InvalidOperationException("AeoRepository requires a PostgreSQL connection.");
        }

        try
        {
            await conn.OpenAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static T? Deserialize<T>(string? json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, JsonOptions);

    private static DateTime EnsureUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static DateTime? EnsureUtc(DateTime? value) =>
        value is { } dt ? EnsureUtc(dt) : null;

    // ----- Row projections -----

    private sealed class SiteRow
    {
        public Guid Id { get; init; }
        public string OwnerUserId { get; init; } = string.Empty;
        public string Domain { get; init; } = string.Empty;
        public string BrandName { get; init; } = string.Empty;
        public string BrandVariantsJson { get; init; } = "[]";
        public string CompetitorsJson { get; init; } = "[]";
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public AeoSite ToModel() => new()
        {
            Id = Id,
            OwnerUserId = OwnerUserId,
            Domain = Domain,
            BrandName = BrandName,
            BrandVariants = Deserialize<List<string>>(BrandVariantsJson) ?? new(),
            Competitors = Deserialize<List<AeoCompetitor>>(CompetitorsJson) ?? new(),
            CreatedAt = EnsureUtc(CreatedAt),
            UpdatedAt = EnsureUtc(UpdatedAt),
        };
    }

    private sealed class PromptRow
    {
        public Guid Id { get; init; }
        public Guid SiteId { get; init; }
        public string PromptText { get; init; } = string.Empty;
        public string Topic { get; init; } = string.Empty;
        public string BuyingStage { get; init; } = string.Empty;
        public string? TargetUrl { get; init; }
        public string Source { get; init; } = "manual";
        public bool IsActive { get; init; }
        public DateTime CreatedAt { get; init; }

        public AeoPrompt ToModel() => new()
        {
            Id = Id,
            SiteId = SiteId,
            PromptText = PromptText,
            Topic = Topic,
            BuyingStage = BuyingStage,
            TargetUrl = TargetUrl,
            Source = Source,
            IsActive = IsActive,
            CreatedAt = EnsureUtc(CreatedAt),
        };
    }

    private sealed class SweepRunRow
    {
        public Guid Id { get; init; }
        public Guid SiteId { get; init; }
        public string TriggerType { get; init; } = "manual";
        public string Status { get; init; } = "queued";
        public string EnginesJson { get; init; } = "[]";
        public int SampleCount { get; init; }
        public int TotalSamples { get; init; }
        public int CompletedSamples { get; init; }
        public int FailedSamples { get; init; }
        public string? ErrorMessage { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime? CompletedAt { get; init; }

        public AeoSweepRun ToModel() => new()
        {
            Id = Id,
            SiteId = SiteId,
            TriggerType = TriggerType,
            Status = Status,
            Engines = Deserialize<List<string>>(EnginesJson) ?? new(),
            SampleCount = SampleCount,
            TotalSamples = TotalSamples,
            CompletedSamples = CompletedSamples,
            FailedSamples = FailedSamples,
            ErrorMessage = ErrorMessage,
            StartedAt = EnsureUtc(StartedAt),
            CompletedAt = EnsureUtc(CompletedAt),
        };
    }

    private sealed class SweepResultRow
    {
        public Guid Id { get; init; }
        public Guid SweepRunId { get; init; }
        public Guid SiteId { get; init; }
        public Guid PromptId { get; init; }
        public string Engine { get; init; } = string.Empty;
        public string Model { get; init; } = string.Empty;
        public bool WebSearchEnabled { get; init; }
        public string ConditionsHash { get; init; } = string.Empty;
        public int SampleIndex { get; init; }
        public string RawAnswer { get; init; } = string.Empty;
        public string CitedUrlsJson { get; init; } = "[]";
        public bool Mentioned { get; init; }
        public bool Cited { get; init; }
        public int? Position { get; init; }
        public string CompetitorMentionsJson { get; init; } = "[]";
        public string Status { get; init; } = "completed";
        public string? ErrorMessage { get; init; }
        public DateTime ExecutedAt { get; init; }

        public AeoSweepResult ToModel() => new()
        {
            Id = Id,
            SweepRunId = SweepRunId,
            SiteId = SiteId,
            PromptId = PromptId,
            Engine = Engine,
            Model = Model,
            WebSearchEnabled = WebSearchEnabled,
            ConditionsHash = ConditionsHash,
            SampleIndex = SampleIndex,
            RawAnswer = RawAnswer,
            CitedUrls = Deserialize<List<string>>(CitedUrlsJson) ?? new(),
            Mentioned = Mentioned,
            Cited = Cited,
            Position = Position,
            CompetitorMentions = Deserialize<List<string>>(CompetitorMentionsJson) ?? new(),
            Status = Status,
            ErrorMessage = ErrorMessage,
            ExecutedAt = EnsureUtc(ExecutedAt),
        };
    }

    private sealed class ScoreSourceRow
    {
        public Guid SiteId { get; init; }
        public string Engine { get; init; } = string.Empty;
        public string Model { get; init; } = string.Empty;
        public bool WebSearchEnabled { get; init; }
        public string ConditionsHash { get; init; } = string.Empty;
        public DateTime PeriodStart { get; init; }
        public bool Mentioned { get; init; }
        public bool Cited { get; init; }
        public string Status { get; init; } = "completed";
        public string CompetitorMentionsJson { get; init; } = "[]";
    }

    private sealed class AuditSnapshotRow
    {
        public Guid Id { get; init; }
        public Guid SiteId { get; init; }
        public string RobotsAllowedBotsJson { get; init; } = "{}";
        public int PagesChecked { get; init; }
        public int DirectAnswerCount { get; init; }
        public int FaqSchemaCount { get; init; }
        public int ArticleSchemaCount { get; init; }
        public int HowToSchemaCount { get; init; }
        public string FindingsJson { get; init; } = "[]";
        public DateTime CreatedAt { get; init; }

        public AeoAuditSnapshot ToModel() => new()
        {
            Id = Id,
            SiteId = SiteId,
            RobotsAllowedBots = Deserialize<Dictionary<string, bool>>(RobotsAllowedBotsJson) ?? new(),
            PagesChecked = PagesChecked,
            DirectAnswerCount = DirectAnswerCount,
            FaqSchemaCount = FaqSchemaCount,
            ArticleSchemaCount = ArticleSchemaCount,
            HowToSchemaCount = HowToSchemaCount,
            Findings = Deserialize<List<AeoAuditFinding>>(FindingsJson) ?? new(),
            CreatedAt = EnsureUtc(CreatedAt),
        };
    }

    private sealed class GapActionRow
    {
        public Guid Id { get; init; }
        public Guid SiteId { get; init; }
        public Guid? PromptId { get; init; }
        public string Title { get; init; } = string.Empty;
        public string Description { get; init; } = string.Empty;
        public string? TargetUrl { get; init; }
        public string Priority { get; init; } = "medium";
        public string Status { get; init; } = "open";
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public AeoGapAction ToModel() => new()
        {
            Id = Id,
            SiteId = SiteId,
            PromptId = PromptId,
            Title = Title,
            Description = Description,
            TargetUrl = TargetUrl,
            Priority = Priority,
            Status = Status,
            CreatedAt = EnsureUtc(CreatedAt),
            UpdatedAt = EnsureUtc(UpdatedAt),
        };
    }

    private sealed class ChangeTagRow
    {
        public Guid Id { get; init; }
        public Guid SiteId { get; init; }
        public DateOnly TagDate { get; init; }
        public string Category { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public string? Notes { get; init; }
        public string? Url { get; init; }
        public DateTime CreatedAt { get; init; }

        public AeoChangeTag ToModel() => new()
        {
            Id = Id,
            SiteId = SiteId,
            TagDate = TagDate,
            Category = Category,
            Title = Title,
            Notes = Notes,
            Url = Url,
            CreatedAt = EnsureUtc(CreatedAt),
        };
    }
}
