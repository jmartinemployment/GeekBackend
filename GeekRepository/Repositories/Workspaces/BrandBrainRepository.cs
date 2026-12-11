using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// Workspace-scoped Brand Brain store over Dapper: geek_workspaces.brand_profiles, brand_policy_rules, and brand_facts.
/// Every query is strictly scoped by workspace_id; missing parent workspaces or profiles fail loudly as not_found.
/// </summary>
public sealed class BrandBrainRepository(IDbConnectionFactory db, ILogger<BrandBrainRepository> logger) : IBrandBrainStore
{
    private const string ProfileColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        parent_profile_id AS ParentProfileId,
        kind AS Kind,
        display_name AS DisplayName,
        canonical_brand_name AS CanonicalBrandName,
        canonical_domain AS CanonicalDomain,
        primary_cta_text AS PrimaryCtaText,
        primary_cta_url AS PrimaryCtaUrl,
        stylometrics_json::text AS StylometricsJson,
        voice_json::text AS VoiceJson,
        brand_design_tokens_json::text AS BrandDesignTokensJson,
        brand_site_crawl_run_id AS BrandSiteCrawlRunId,
        brand_site_crawled_at AS BrandSiteCrawledAt,
        version AS Version,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    private const string RuleColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        brand_profile_id AS BrandProfileId,
        rule_type AS RuleType,
        platform_scope AS PlatformScope,
        pattern AS Pattern,
        replacement_or_hint AS ReplacementOrHint,
        severity AS Severity,
        is_active AS IsActive,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    private const string FactColumns = """
        id AS Id,
        workspace_id AS WorkspaceId,
        brand_profile_id AS BrandProfileId,
        category AS Category,
        claim_text AS ClaimText,
        source_url AS SourceUrl,
        source_crawl_run_id AS SourceCrawlRunId,
        source_page_id AS SourcePageId,
        source_digest AS SourceDigest,
        status AS Status,
        approved_by_user_id AS ApprovedByUserId,
        approved_at AS ApprovedAt,
        expires_at AS ExpiresAt,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    public async Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<BrandProfile>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<ProfileRow>(new CommandDefinition(
            $"SELECT {ProfileColumns} FROM geek_workspaces.brand_profiles WHERE workspace_id = @workspaceId ORDER BY CASE kind WHEN 'brand_base' THEN 0 ELSE 1 END, created_at;",
            new { workspaceId }, cancellationToken: ct));
        IReadOnlyList<BrandProfile> profiles = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<BrandProfile>>.Success(profiles);
    }

    public async Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<BrandProfile>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<ProfileRow>(new CommandDefinition(
            $"SELECT {ProfileColumns} FROM geek_workspaces.brand_profiles WHERE workspace_id = @workspaceId AND kind = 'brand_base';",
            new { workspaceId }, cancellationToken: ct));
        return row is null
            ? NotFound<BrandProfile>("No base brand profile exists for this workspace.")
            : Result<BrandProfile>.Success(row.ToModel());
    }

    public async Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<BrandProfile>("A workspace is required.");
        if (BrandBrainLimits.ProfileProblem(command) is { } problem) return Invalid<BrandProfile>(problem);

        var stylometrics = JsonText(command.StylometricsJson) ?? "{}";
        var voice = JsonText(command.VoiceJson) ?? "{}";
        var designTokens = JsonText(command.BrandDesignTokensJson);
        var designTokensForInsert = designTokens ?? "{}";

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<ProfileRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.brand_profiles (
                    workspace_id,
                    kind,
                    display_name,
                    canonical_brand_name,
                    canonical_domain,
                    primary_cta_text,
                    primary_cta_url,
                    stylometrics_json,
                    voice_json,
                    brand_design_tokens_json,
                    brand_site_crawl_run_id,
                    brand_site_crawled_at
                )
                VALUES (
                    @workspaceId,
                    'brand_base',
                    @DisplayName,
                    @CanonicalBrandName,
                    @CanonicalDomain,
                    @PrimaryCtaText,
                    @PrimaryCtaUrl,
                    @Stylometrics::jsonb,
                    @Voice::jsonb,
                    @DesignTokensForInsert::jsonb,
                    @BrandSiteCrawlRunId,
                    @BrandSiteCrawledAt
                )
                ON CONFLICT (workspace_id) WHERE kind = 'brand_base' DO UPDATE
                   SET display_name = EXCLUDED.display_name,
                       canonical_brand_name = EXCLUDED.canonical_brand_name,
                       canonical_domain = EXCLUDED.canonical_domain,
                       primary_cta_text = EXCLUDED.primary_cta_text,
                       primary_cta_url = EXCLUDED.primary_cta_url,
                       stylometrics_json = EXCLUDED.stylometrics_json,
                       voice_json = EXCLUDED.voice_json,
                       brand_design_tokens_json = COALESCE(@DesignTokens::jsonb, geek_workspaces.brand_profiles.brand_design_tokens_json),
                       brand_site_crawl_run_id = COALESCE(EXCLUDED.brand_site_crawl_run_id, geek_workspaces.brand_profiles.brand_site_crawl_run_id),
                       brand_site_crawled_at = COALESCE(EXCLUDED.brand_site_crawled_at, geek_workspaces.brand_profiles.brand_site_crawled_at),
                       version = geek_workspaces.brand_profiles.version + 1,
                       updated_at = now()
                RETURNING {ProfileColumns};
                """,
                new
                {
                    workspaceId,
                    DisplayName = command.DisplayName.Trim(),
                    CanonicalBrandName = command.CanonicalBrandName.Trim(),
                    CanonicalDomain = TrimOrNull(command.CanonicalDomain),
                    PrimaryCtaText = TrimOrNull(command.PrimaryCtaText),
                    PrimaryCtaUrl = TrimOrNull(command.PrimaryCtaUrl),
                    Stylometrics = stylometrics,
                    Voice = voice,
                    DesignTokens = designTokens,
                    DesignTokensForInsert = designTokensForInsert,
                    command.BrandSiteCrawlRunId,
                    command.BrandSiteCrawledAt,
                }, cancellationToken: ct));

            logger.LogInformation("Workspace {WorkspaceId} saved base brand profile {ProfileId} (v{Version}).", workspaceId, row.Id, row.Version);
            return Result<BrandProfile>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            logger.LogWarning("Base brand profile refused: workspace {WorkspaceId} does not exist.", workspaceId);
            return NotFound<BrandProfile>("No workspace has that id.");
        }
    }

    public async Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(
        Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<BrandPolicyRule>>("A workspace is required.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<RuleRow>(new CommandDefinition($"""
            SELECT {RuleColumns}
            FROM geek_workspaces.brand_policy_rules
            WHERE workspace_id = @workspaceId
              AND (@brandProfileId IS NULL OR brand_profile_id = @brandProfileId)
              AND (@activeOnly = false OR is_active = true)
            ORDER BY created_at, id;
            """,
            new { workspaceId, brandProfileId, activeOnly }, cancellationToken: ct));
        IReadOnlyList<BrandPolicyRule> rules = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<BrandPolicyRule>>.Success(rules);
    }

    public async Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(
        Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<BrandPolicyRule>("A workspace is required.");
        if (BrandBrainLimits.PolicyRuleProblem(command) is { } problem) return Invalid<BrandPolicyRule>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<RuleRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.brand_policy_rules (
                    workspace_id,
                    brand_profile_id,
                    rule_type,
                    platform_scope,
                    pattern,
                    replacement_or_hint,
                    severity
                )
                VALUES (
                    @workspaceId,
                    @BrandProfileId,
                    @RuleType,
                    @PlatformScope,
                    @Pattern,
                    @ReplacementOrHint,
                    @Severity
                )
                RETURNING {RuleColumns};
                """,
                new
                {
                    workspaceId,
                    command.BrandProfileId,
                    command.RuleType,
                    command.PlatformScope,
                    Pattern = command.Pattern.Trim(),
                    ReplacementOrHint = TrimOrNull(command.ReplacementOrHint),
                    command.Severity,
                }, cancellationToken: ct));

            logger.LogInformation("Workspace {WorkspaceId} added brand policy rule {RuleId} ({RuleType}).", workspaceId, row.Id, row.RuleType);
            return Result<BrandPolicyRule>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return NotFound<BrandPolicyRule>("No brand profile with that id belongs to this workspace.");
        }
    }

    public async Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<bool>("A workspace is required.");
        if (ruleId == Guid.Empty) return Invalid<bool>("A rule id is required.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM geek_workspaces.brand_policy_rules WHERE workspace_id = @workspaceId AND id = @ruleId;",
            new { workspaceId, ruleId }, cancellationToken: ct));
        return deleted == 0
            ? NotFound<bool>("No policy rule has that id in this workspace.")
            : Result<bool>.Success(true);
    }

    public async Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(
        Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<IReadOnlyList<BrandFact>>("A workspace is required.");
        if (status is not null && !BrandFactStatuses.All.Contains(status))
            return Invalid<IReadOnlyList<BrandFact>>($"Fact status must be one of: {string.Join(", ", BrandFactStatuses.All)}.");

        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<FactRow>(new CommandDefinition($"""
            SELECT {FactColumns}
            FROM geek_workspaces.brand_facts
            WHERE workspace_id = @workspaceId
              AND (@brandProfileId IS NULL OR brand_profile_id = @brandProfileId)
              AND (@status IS NULL OR status = @status)
            ORDER BY created_at DESC, id;
            """,
            new { workspaceId, brandProfileId, status }, cancellationToken: ct));
        IReadOnlyList<BrandFact> facts = rows.Select(r => r.ToModel()).ToList();
        return Result<IReadOnlyList<BrandFact>>.Success(facts);
    }

    public async Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<BrandFact>("A workspace is required.");
        if (BrandBrainLimits.FactProblem(command) is { } problem) return Invalid<BrandFact>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<FactRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.brand_facts (
                    workspace_id,
                    brand_profile_id,
                    category,
                    claim_text,
                    source_url,
                    source_crawl_run_id,
                    source_page_id,
                    source_digest,
                    expires_at
                )
                VALUES (
                    @workspaceId,
                    @BrandProfileId,
                    @Category,
                    @ClaimText,
                    @SourceUrl,
                    @SourceCrawlRunId,
                    @SourcePageId,
                    @SourceDigest,
                    @ExpiresAt
                )
                RETURNING {FactColumns};
                """,
                new
                {
                    workspaceId,
                    command.BrandProfileId,
                    command.Category,
                    ClaimText = command.ClaimText.Trim(),
                    SourceUrl = TrimOrNull(command.SourceUrl),
                    command.SourceCrawlRunId,
                    SourcePageId = TrimOrNull(command.SourcePageId),
                    SourceDigest = TrimOrNull(command.SourceDigest),
                    command.ExpiresAt,
                }, cancellationToken: ct));

            logger.LogInformation("Workspace {WorkspaceId} recorded brand fact {FactId} ({Category}).", workspaceId, row.Id, row.Category);
            return Result<BrandFact>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            return NotFound<BrandFact>("No brand profile with that id belongs to this workspace.");
        }
    }

    public async Task<Result<BrandFact>> UpdateFactStatusAsync(
        Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<BrandFact>("A workspace is required.");
        if (factId == Guid.Empty) return Invalid<BrandFact>("A fact id is required.");
        if (BrandBrainLimits.FactStatusProblem(command) is { } problem) return Invalid<BrandFact>(problem);

        var isApproval = string.Equals(command.Status, BrandFactStatuses.Approved, StringComparison.Ordinal);

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<FactRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.brand_facts
               SET status = @Status,
                   approved_by_user_id = CASE WHEN @isApproval THEN @ActorUserId ELSE approved_by_user_id END,
                   approved_at = CASE WHEN @isApproval THEN now() ELSE approved_at END,
                   updated_at = now()
             WHERE workspace_id = @workspaceId
               AND id = @factId
            RETURNING {FactColumns};
            """,
            new { workspaceId, factId, command.Status, isApproval, command.ActorUserId }, cancellationToken: ct));

        return row is null
            ? NotFound<BrandFact>("No brand fact has that id in this workspace.")
            : Result<BrandFact>.Success(row.ToModel());
    }

    private static string? TrimOrNull(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    internal sealed class ProfileRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid? ParentProfileId { get; init; }
        public string Kind { get; init; } = "";
        public string DisplayName { get; init; } = "";
        public string CanonicalBrandName { get; init; } = "";
        public string? CanonicalDomain { get; init; }
        public string? PrimaryCtaText { get; init; }
        public string? PrimaryCtaUrl { get; init; }
        public string StylometricsJson { get; init; } = "{}";
        public string VoiceJson { get; init; } = "{}";
        public string BrandDesignTokensJson { get; init; } = "{}";
        public Guid? BrandSiteCrawlRunId { get; init; }
        public DateTime? BrandSiteCrawledAt { get; init; }
        public int Version { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public BrandProfile ToModel() => new(
            Id,
            WorkspaceId,
            ParentProfileId,
            Kind,
            DisplayName,
            CanonicalBrandName,
            CanonicalDomain,
            PrimaryCtaText,
            PrimaryCtaUrl,
            ParseRequiredJson(StylometricsJson),
            ParseRequiredJson(VoiceJson),
            BrandSiteCrawlRunId,
            Utc(BrandSiteCrawledAt),
            Version,
            Utc(CreatedAt),
            Utc(UpdatedAt),
            ParseRequiredJson(BrandDesignTokensJson));
    }

    internal sealed class RuleRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid BrandProfileId { get; init; }
        public string RuleType { get; init; } = "";
        public string? PlatformScope { get; init; }
        public string Pattern { get; init; } = "";
        public string? ReplacementOrHint { get; init; }
        public string Severity { get; init; } = "";
        public bool IsActive { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public BrandPolicyRule ToModel() => new(
            Id,
            WorkspaceId,
            BrandProfileId,
            RuleType,
            PlatformScope,
            Pattern,
            ReplacementOrHint,
            Severity,
            IsActive,
            Utc(CreatedAt),
            Utc(UpdatedAt));
    }

    internal sealed class FactRow
    {
        public Guid Id { get; init; }
        public Guid WorkspaceId { get; init; }
        public Guid BrandProfileId { get; init; }
        public string Category { get; init; } = "";
        public string ClaimText { get; init; } = "";
        public string? SourceUrl { get; init; }
        public Guid? SourceCrawlRunId { get; init; }
        public string? SourcePageId { get; init; }
        public string? SourceDigest { get; init; }
        public string Status { get; init; } = "";
        public Guid? ApprovedByUserId { get; init; }
        public DateTime? ApprovedAt { get; init; }
        public DateTime? ExpiresAt { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public BrandFact ToModel() => new(
            Id,
            WorkspaceId,
            BrandProfileId,
            Category,
            ClaimText,
            SourceUrl,
            SourceCrawlRunId,
            SourcePageId,
            SourceDigest,
            Status,
            ApprovedByUserId,
            Utc(ApprovedAt),
            Utc(ExpiresAt),
            Utc(CreatedAt),
            Utc(UpdatedAt));
    }
}
