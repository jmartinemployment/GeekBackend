using Dapper;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using GeekRepository.Infrastructure;
using Npgsql;

using static GeekRepository.Repositories.Workspaces.StoreDb;

namespace GeekRepository.Repositories.Workspaces;

/// <summary>
/// Dapper persistence for geek_workspaces.agency_portals, geek_workspaces.agency_portal_aliases,
/// and geek_publishing.workspace_alert_settings (migration 0204).
/// </summary>
public sealed class AgencyPortalRepository(IDbConnectionFactory db, ILogger<AgencyPortalRepository> logger) : IAgencyPortalStore
{
    private const string PortalColumns = """
        id AS Id,
        owner_user_id AS OwnerUserId,
        slug AS Slug,
        app_name AS AppName,
        company_legal_name AS CompanyLegalName,
        tagline AS Tagline,
        logo_light_url AS LogoLightUrl,
        logo_dark_url AS LogoDarkUrl,
        favicon_url AS FaviconUrl,
        primary_color AS PrimaryColor,
        accent_color AS AccentColor,
        ground_color AS GroundColor,
        support_email AS SupportEmail,
        marketing_url AS MarketingUrl,
        privacy_url AS PrivacyUrl,
        terms_url AS TermsUrl,
        hide_powered_by AS HidePoweredBy,
        plan_code AS PlanCode,
        stripe_customer_id AS StripeCustomerId,
        stripe_subscription_id AS StripeSubscriptionId,
        subscription_status AS SubscriptionStatus,
        current_period_end AS CurrentPeriodEnd,
        created_at AS CreatedAt,
        updated_at AS UpdatedAt
        """;

    private const string AliasColumns = """
        id AS Id,
        portal_id AS PortalId,
        host AS Host,
        is_primary AS IsPrimary,
        verified_at AS VerifiedAt,
        verification_json::text AS VerificationJson,
        created_at AS CreatedAt
        """;

    public async Task<Result<AgencyPortal>> GetPortalByOwnerAsync(Guid ownerUserId, CancellationToken ct = default)
    {
        if (ownerUserId == Guid.Empty) return Invalid<AgencyPortal>("An owner user id is required.");
        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<PortalRow>(new CommandDefinition(
            $"SELECT {PortalColumns} FROM geek_workspaces.agency_portals WHERE owner_user_id = @ownerUserId;",
            new { ownerUserId }, cancellationToken: ct));
        return row is null ? NotFound<AgencyPortal>("No agency portal is configured yet.") : Result<AgencyPortal>.Success(row.ToModel());
    }

    public async Task<Result<AgencyPortal>> UpsertPortalAsync(Guid ownerUserId, UpsertAgencyPortalCommand command, CancellationToken ct = default)
    {
        if (ownerUserId == Guid.Empty) return Invalid<AgencyPortal>("An owner user id is required.");
        if (AgencyPortalLimits.PortalProblem(command) is { } problem) return Invalid<AgencyPortal>(problem);

        try
        {
            await using var conn = await OpenAsync(db, ct);
            var row = await conn.QuerySingleAsync<PortalRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.agency_portals (
                    owner_user_id, slug, app_name, company_legal_name, tagline,
                    logo_light_url, logo_dark_url, favicon_url,
                    primary_color, accent_color, ground_color,
                    support_email, marketing_url, privacy_url, terms_url, hide_powered_by)
                VALUES (
                    @ownerUserId, @Slug, @AppName, @CompanyLegalName, @Tagline,
                    @LogoLightUrl, @LogoDarkUrl, @FaviconUrl,
                    @PrimaryColor, @AccentColor, @GroundColor,
                    @SupportEmail, @MarketingUrl, @PrivacyUrl, @TermsUrl, @HidePoweredBy)
                ON CONFLICT (owner_user_id)
                DO UPDATE SET
                    slug = EXCLUDED.slug,
                    app_name = EXCLUDED.app_name,
                    company_legal_name = EXCLUDED.company_legal_name,
                    tagline = EXCLUDED.tagline,
                    logo_light_url = EXCLUDED.logo_light_url,
                    logo_dark_url = EXCLUDED.logo_dark_url,
                    favicon_url = EXCLUDED.favicon_url,
                    primary_color = EXCLUDED.primary_color,
                    accent_color = EXCLUDED.accent_color,
                    ground_color = EXCLUDED.ground_color,
                    support_email = EXCLUDED.support_email,
                    marketing_url = EXCLUDED.marketing_url,
                    privacy_url = EXCLUDED.privacy_url,
                    terms_url = EXCLUDED.terms_url,
                    hide_powered_by = EXCLUDED.hide_powered_by,
                    updated_at = now()
                RETURNING {PortalColumns};
                """,
                new
                {
                    ownerUserId,
                    Slug = command.Slug.Trim().ToLowerInvariant(),
                    AppName = command.AppName.Trim(),
                    CompanyLegalName = command.CompanyLegalName.Trim(),
                    Tagline = (command.Tagline ?? "").Trim(),
                    LogoLightUrl = CleanOptional(command.LogoLightUrl),
                    LogoDarkUrl = CleanOptional(command.LogoDarkUrl),
                    FaviconUrl = CleanOptional(command.FaviconUrl),
                    PrimaryColor = command.PrimaryColor.Trim().ToLowerInvariant(),
                    AccentColor = command.AccentColor.Trim().ToLowerInvariant(),
                    GroundColor = command.GroundColor.Trim().ToLowerInvariant(),
                    SupportEmail = (command.SupportEmail ?? "").Trim().ToLowerInvariant(),
                    MarketingUrl = CleanOptional(command.MarketingUrl),
                    PrivacyUrl = CleanOptional(command.PrivacyUrl),
                    TermsUrl = CleanOptional(command.TermsUrl),
                    command.HidePoweredBy,
                }, cancellationToken: ct));

            logger.LogInformation("Saved white-label agency portal {PortalId} for owner {OwnerUserId}.", row.Id, ownerUserId);
            return Result<AgencyPortal>.Success(row.ToModel());
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<AgencyPortal>("That portal slug is already taken by another agency.");
        }
    }

    public async Task<Result<AgencyPortal>> UpdateSubscriptionAsync(Guid ownerUserId, UpdateAgencySubscriptionCommand command, CancellationToken ct = default)
    {
        if (ownerUserId == Guid.Empty) return Invalid<AgencyPortal>("An owner user id is required.");
        if (!AgencyPlanCodes.All.Contains(command.PlanCode)) return Invalid<AgencyPortal>("Unknown plan code.");

        await using var conn = await OpenAsync(db, ct);
        var defaultSlug = $"agency-{ownerUserId.ToString("N")[..8]}";
        var row = await conn.QuerySingleAsync<PortalRow>(new CommandDefinition($"""
            INSERT INTO geek_workspaces.agency_portals (
                owner_user_id, slug, app_name, company_legal_name, plan_code, subscription_status,
                stripe_customer_id, stripe_subscription_id, current_period_end)
            VALUES (
                @ownerUserId, @defaultSlug, 'Social Studio', 'Agency Workspace', @PlanCode, @SubscriptionStatus,
                @StripeCustomerId, @StripeSubscriptionId, @CurrentPeriodEnd)
            ON CONFLICT (owner_user_id)
            DO UPDATE SET
                plan_code = EXCLUDED.plan_code,
                subscription_status = EXCLUDED.subscription_status,
                stripe_customer_id = COALESCE(EXCLUDED.stripe_customer_id, geek_workspaces.agency_portals.stripe_customer_id),
                stripe_subscription_id = COALESCE(EXCLUDED.stripe_subscription_id, geek_workspaces.agency_portals.stripe_subscription_id),
                current_period_end = COALESCE(EXCLUDED.current_period_end, geek_workspaces.agency_portals.current_period_end),
                updated_at = now()
            RETURNING {PortalColumns};
            """,
            new
            {
                ownerUserId,
                defaultSlug,
                command.PlanCode,
                command.SubscriptionStatus,
                command.StripeCustomerId,
                command.StripeSubscriptionId,
                CurrentPeriodEnd = command.CurrentPeriodEnd?.UtcDateTime,
            }, cancellationToken: ct));
        return Result<AgencyPortal>.Success(row.ToModel());
    }

    public async Task<Result<PublicPortalBrand>> GetPublicBrandByHostAsync(string host, CancellationToken ct = default)
    {
        if (!AgencyPortalLimits.IsValidCustomHost(host, out var canonical))
            return NotFound<PublicPortalBrand>("No custom portal matches that host.");

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<PublicBrandRow>(new CommandDefinition("""
            SELECT p.slug AS Slug,
                   p.app_name AS AppName,
                   p.company_legal_name AS CompanyLegalName,
                   p.tagline AS Tagline,
                   p.logo_light_url AS LogoLightUrl,
                   p.logo_dark_url AS LogoDarkUrl,
                   p.favicon_url AS FaviconUrl,
                   p.primary_color AS PrimaryColor,
                   p.accent_color AS AccentColor,
                   p.ground_color AS GroundColor,
                   p.support_email AS SupportEmail,
                   p.marketing_url AS MarketingUrl,
                   p.privacy_url AS PrivacyUrl,
                   p.terms_url AS TermsUrl,
                   p.hide_powered_by AS HidePoweredBy
              FROM geek_workspaces.agency_portal_aliases a
              JOIN geek_workspaces.agency_portals p ON p.id = a.portal_id
             WHERE a.host = @canonical
               AND a.verified_at IS NOT NULL
             LIMIT 1;
            """, new { canonical }, cancellationToken: ct));
        return row is null ? NotFound<PublicPortalBrand>("No verified custom portal matches that host.") : Result<PublicPortalBrand>.Success(row.ToModel());
    }

    public async Task<Result<IReadOnlyList<AgencyPortalAlias>>> ListAliasesAsync(Guid portalId, CancellationToken ct = default)
    {
        if (portalId == Guid.Empty) return Invalid<IReadOnlyList<AgencyPortalAlias>>("A portal id is required.");
        await using var conn = await OpenAsync(db, ct);
        var rows = await conn.QueryAsync<AliasRow>(new CommandDefinition(
            $"SELECT {AliasColumns} FROM geek_workspaces.agency_portal_aliases WHERE portal_id = @portalId ORDER BY is_primary DESC, created_at ASC;",
            new { portalId }, cancellationToken: ct));
        return Result<IReadOnlyList<AgencyPortalAlias>>.Success(rows.Select(r => r.ToModel()).ToList());
    }

    public async Task<Result<AgencyPortalAlias>> UpsertAliasAsync(Guid portalId, UpsertPortalAliasCommand command, CancellationToken ct = default)
    {
        if (portalId == Guid.Empty) return Invalid<AgencyPortalAlias>("A portal id is required.");
        if (!AgencyPortalLimits.IsValidCustomHost(command.Host, out var canonical))
            return Invalid<AgencyPortalAlias>("Enter a valid custom domain such as social.youragency.com.");

        try
        {
            await using var conn = await OpenAsync(db, ct);
            await using var tx = await conn.BeginTransactionAsync(ct);

            if (command.IsPrimary)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    "UPDATE geek_workspaces.agency_portal_aliases SET is_primary = false WHERE portal_id = @portalId;",
                    new { portalId }, tx, cancellationToken: ct));
            }

            var row = await conn.QuerySingleAsync<AliasRow>(new CommandDefinition($"""
                INSERT INTO geek_workspaces.agency_portal_aliases (portal_id, host, is_primary, verified_at, verification_json)
                VALUES (@portalId, @canonical, @IsPrimary, @VerifiedAt, @VerificationJson::jsonb)
                ON CONFLICT (host)
                DO UPDATE SET
                    is_primary = EXCLUDED.is_primary,
                    verified_at = COALESCE(EXCLUDED.verified_at, geek_workspaces.agency_portal_aliases.verified_at),
                    verification_json = EXCLUDED.verification_json
                 WHERE geek_workspaces.agency_portal_aliases.portal_id = @portalId
                RETURNING {AliasColumns};
                """,
                new
                {
                    portalId,
                    canonical,
                    command.IsPrimary,
                    VerifiedAt = command.VerifiedAt?.UtcDateTime,
                    VerificationJson = string.IsNullOrWhiteSpace(command.VerificationJson) ? "[]" : command.VerificationJson,
                }, tx, cancellationToken: ct));

            await tx.CommitAsync(ct);
            return Result<AgencyPortalAlias>.Success(row.ToModel());
        }
        catch (InvalidOperationException)
        {
            return Conflict<AgencyPortalAlias>("That custom domain is already registered by another agency.");
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict<AgencyPortalAlias>("That custom domain is already registered by another agency.");
        }
    }

    public async Task<Result<AgencyPortalAlias>> MarkAliasVerifiedAsync(Guid portalId, string host, bool setPrimary, CancellationToken ct = default)
    {
        if (portalId == Guid.Empty) return Invalid<AgencyPortalAlias>("A portal id is required.");
        if (!AgencyPortalLimits.IsValidCustomHost(host, out var canonical)) return Invalid<AgencyPortalAlias>("Invalid custom domain.");

        await using var conn = await OpenAsync(db, ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        if (setPrimary)
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "UPDATE geek_workspaces.agency_portal_aliases SET is_primary = false WHERE portal_id = @portalId;",
                new { portalId }, tx, cancellationToken: ct));
        }

        var row = await conn.QuerySingleOrDefaultAsync<AliasRow>(new CommandDefinition($"""
            UPDATE geek_workspaces.agency_portal_aliases
               SET verified_at = COALESCE(verified_at, now()),
                   is_primary = CASE WHEN @setPrimary THEN true ELSE is_primary END
             WHERE portal_id = @portalId AND host = @canonical
            RETURNING {AliasColumns};
            """, new { portalId, canonical, setPrimary }, tx, cancellationToken: ct));

        if (row is null) return NotFound<AgencyPortalAlias>("Custom domain not found on this agency portal.");
        await tx.CommitAsync(ct);
        return Result<AgencyPortalAlias>.Success(row.ToModel());
    }

    public async Task<Result<bool>> RemoveAliasAsync(Guid portalId, string host, CancellationToken ct = default)
    {
        if (portalId == Guid.Empty) return Invalid<bool>("A portal id is required.");
        if (!AgencyPortalLimits.IsValidCustomHost(host, out var canonical)) return Invalid<bool>("Invalid custom domain.");

        await using var conn = await OpenAsync(db, ct);
        var deleted = await conn.ExecuteAsync(new CommandDefinition(
            "DELETE FROM geek_workspaces.agency_portal_aliases WHERE portal_id = @portalId AND host = @canonical;",
            new { portalId, canonical }, cancellationToken: ct));
        return deleted > 0 ? Result<bool>.Success(true) : NotFound<bool>("Custom domain not found.");
    }

    public async Task<Result<WorkspaceAlertSettings>> GetAlertSettingsAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<WorkspaceAlertSettings>("A workspace is required.");
        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleOrDefaultAsync<AlertRow>(new CommandDefinition("""
            SELECT workspace_id AS WorkspaceId,
                   alert_emails AS AlertEmails,
                   notify_post_failed AS NotifyPostFailed,
                   notify_needs_reconnect AS NotifyNeedsReconnect,
                   notify_client_review_action AS NotifyClientReviewAction,
                   report_enabled AS ReportEnabled,
                   report_cadence AS ReportCadence,
                   report_recipients AS ReportRecipients,
                   report_window_days AS ReportWindowDays,
                   report_last_sent_at AS ReportLastSentAt,
                   updated_at AS UpdatedAt
              FROM geek_publishing.workspace_alert_settings
             WHERE workspace_id = @workspaceId;
            """, new { workspaceId }, cancellationToken: ct));

        if (row is not null) return Result<WorkspaceAlertSettings>.Success(row.ToModel());
        return Result<WorkspaceAlertSettings>.Success(new WorkspaceAlertSettings(
            workspaceId, [], true, true, true, false, "weekly", [], 30, null, DateTimeOffset.UtcNow));
    }

    public async Task<Result<WorkspaceAlertSettings>> UpsertAlertSettingsAsync(Guid workspaceId, UpsertWorkspaceAlertSettingsCommand command, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<WorkspaceAlertSettings>("A workspace is required.");
        if (AgencyPortalLimits.AlertSettingsProblem(command) is { } problem) return Invalid<WorkspaceAlertSettings>(problem);

        var alertEmails = command.AlertEmails.Select(e => e.Trim().ToLowerInvariant()).Distinct().ToArray();
        var reportRecipients = command.ReportRecipients.Select(e => e.Trim().ToLowerInvariant()).Distinct().ToArray();

        await using var conn = await OpenAsync(db, ct);
        var row = await conn.QuerySingleAsync<AlertRow>(new CommandDefinition("""
            INSERT INTO geek_publishing.workspace_alert_settings (
                workspace_id, alert_emails, notify_post_failed, notify_needs_reconnect, notify_client_review_action,
                report_enabled, report_cadence, report_recipients, report_window_days)
            VALUES (
                @workspaceId, @alertEmails, @NotifyPostFailed, @NotifyNeedsReconnect, @NotifyClientReviewAction,
                @ReportEnabled, @ReportCadence, @reportRecipients, @ReportWindowDays)
            ON CONFLICT (workspace_id)
            DO UPDATE SET
                alert_emails = EXCLUDED.alert_emails,
                notify_post_failed = EXCLUDED.notify_post_failed,
                notify_needs_reconnect = EXCLUDED.notify_needs_reconnect,
                notify_client_review_action = EXCLUDED.notify_client_review_action,
                report_enabled = EXCLUDED.report_enabled,
                report_cadence = EXCLUDED.report_cadence,
                report_recipients = EXCLUDED.report_recipients,
                report_window_days = EXCLUDED.report_window_days,
                updated_at = now()
            RETURNING workspace_id AS WorkspaceId,
                      alert_emails AS AlertEmails,
                      notify_post_failed AS NotifyPostFailed,
                      notify_needs_reconnect AS NotifyNeedsReconnect,
                      notify_client_review_action AS NotifyClientReviewAction,
                      report_enabled AS ReportEnabled,
                      report_cadence AS ReportCadence,
                      report_recipients AS ReportRecipients,
                      report_window_days AS ReportWindowDays,
                      report_last_sent_at AS ReportLastSentAt,
                      updated_at AS UpdatedAt;
            """,
            new
            {
                workspaceId,
                alertEmails,
                command.NotifyPostFailed,
                command.NotifyNeedsReconnect,
                command.NotifyClientReviewAction,
                command.ReportEnabled,
                command.ReportCadence,
                reportRecipients,
                command.ReportWindowDays,
            }, cancellationToken: ct));

        return Result<WorkspaceAlertSettings>.Success(row.ToModel());
    }

    public async Task<Result<bool>> MarkReportSentAsync(Guid workspaceId, CancellationToken ct = default)
    {
        if (workspaceId == Guid.Empty) return Invalid<bool>("A workspace is required.");
        await using var conn = await OpenAsync(db, ct);
        await conn.ExecuteAsync(new CommandDefinition("""
            INSERT INTO geek_publishing.workspace_alert_settings (workspace_id, report_last_sent_at)
            VALUES (@workspaceId, now())
            ON CONFLICT (workspace_id)
            DO UPDATE SET report_last_sent_at = now(), updated_at = now();
            """, new { workspaceId }, cancellationToken: ct));
        return Result<bool>.Success(true);
    }

    private static string? CleanOptional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class PortalRow
    {
        public Guid Id { get; init; }
        public Guid OwnerUserId { get; init; }
        public string Slug { get; init; } = "";
        public string AppName { get; init; } = "";
        public string CompanyLegalName { get; init; } = "";
        public string Tagline { get; init; } = "";
        public string? LogoLightUrl { get; init; }
        public string? LogoDarkUrl { get; init; }
        public string? FaviconUrl { get; init; }
        public string PrimaryColor { get; init; } = "#0b162a";
        public string AccentColor { get; init; } = "#c83803";
        public string GroundColor { get; init; } = "#f5f7fb";
        public string SupportEmail { get; init; } = "";
        public string? MarketingUrl { get; init; }
        public string? PrivacyUrl { get; init; }
        public string? TermsUrl { get; init; }
        public bool HidePoweredBy { get; init; }
        public string PlanCode { get; init; } = AgencyPlanCodes.AgencyWhiteLabel;
        public string? StripeCustomerId { get; init; }
        public string? StripeSubscriptionId { get; init; }
        public string SubscriptionStatus { get; init; } = "active";
        public DateTime? CurrentPeriodEnd { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public AgencyPortal ToModel() => new(
            Id, OwnerUserId, Slug, AppName, CompanyLegalName, Tagline, LogoLightUrl, LogoDarkUrl, FaviconUrl,
            PrimaryColor, AccentColor, GroundColor, SupportEmail, MarketingUrl, PrivacyUrl, TermsUrl, HidePoweredBy,
            PlanCode, StripeCustomerId, StripeSubscriptionId, SubscriptionStatus, Utc(CurrentPeriodEnd), Utc(CreatedAt), Utc(UpdatedAt));
    }

    private sealed class PublicBrandRow
    {
        public string Slug { get; init; } = "";
        public string AppName { get; init; } = "";
        public string CompanyLegalName { get; init; } = "";
        public string Tagline { get; init; } = "";
        public string? LogoLightUrl { get; init; }
        public string? LogoDarkUrl { get; init; }
        public string? FaviconUrl { get; init; }
        public string PrimaryColor { get; init; } = "#0b162a";
        public string AccentColor { get; init; } = "#c83803";
        public string GroundColor { get; init; } = "#f5f7fb";
        public string SupportEmail { get; init; } = "";
        public string? MarketingUrl { get; init; }
        public string? PrivacyUrl { get; init; }
        public string? TermsUrl { get; init; }
        public bool HidePoweredBy { get; init; }

        public PublicPortalBrand ToModel() => new(
            Slug, AppName, CompanyLegalName, Tagline, LogoLightUrl, LogoDarkUrl, FaviconUrl,
            PrimaryColor, AccentColor, GroundColor, SupportEmail, MarketingUrl, PrivacyUrl, TermsUrl, HidePoweredBy);
    }

    private sealed class AliasRow
    {
        public Guid Id { get; init; }
        public Guid PortalId { get; init; }
        public string Host { get; init; } = "";
        public bool IsPrimary { get; init; }
        public DateTime? VerifiedAt { get; init; }
        public string VerificationJson { get; init; } = "[]";
        public DateTime CreatedAt { get; init; }

        public AgencyPortalAlias ToModel() => new(Id, PortalId, Host, IsPrimary, Utc(VerifiedAt), VerificationJson, Utc(CreatedAt));
    }

    private sealed class AlertRow
    {
        public Guid WorkspaceId { get; init; }
        public string[]? AlertEmails { get; init; }
        public bool NotifyPostFailed { get; init; }
        public bool NotifyNeedsReconnect { get; init; }
        public bool NotifyClientReviewAction { get; init; }
        public bool ReportEnabled { get; init; }
        public string ReportCadence { get; init; } = "weekly";
        public string[]? ReportRecipients { get; init; }
        public int ReportWindowDays { get; init; } = 30;
        public DateTime? ReportLastSentAt { get; init; }
        public DateTime UpdatedAt { get; init; }

        public WorkspaceAlertSettings ToModel() => new(
            WorkspaceId, AlertEmails ?? [], NotifyPostFailed, NotifyNeedsReconnect, NotifyClientReviewAction,
            ReportEnabled, ReportCadence, ReportRecipients ?? [], ReportWindowDays, Utc(ReportLastSentAt), Utc(UpdatedAt));
    }
}
