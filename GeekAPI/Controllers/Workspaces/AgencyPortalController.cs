using System.Net.Http.Headers;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Services.Publishing.Notifications;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Workspaces;

/// <summary>
/// White-label agency portal branding, custom domain management, plan tier / Stripe billing,
/// and per-workspace automated alert &amp; scheduled report settings.
/// </summary>
[ApiController]
public sealed class AgencyPortalController(
    IAgencyPortalStore portals,
    IWorkspaceStore workspaces,
    IWorkspaceMemberStore? members = null,
    ISocialAccountStore? accounts = null,
    SocialPortalAliasService? aliasService = null,
    PublishingAlertMailer? alertMailer = null,
    IHttpClientFactory? httpFactory = null,
    IConfiguration? configuration = null) : ControllerBase
{
    public const string PlanLimitReachedCode = "plan_limit_reached";
    public const string BillingNotConfiguredCode = "billing_not_configured";

    public sealed record AgencyPortalView(
        AgencyPortal Portal,
        IReadOnlyList<AgencyPortalAlias> Aliases,
        AgencyPlanTier Plan,
        bool Saved);

    public sealed record AddDomainRequest(string? Host, bool IsPrimary = false);
    public sealed record VerifyDomainRequest(bool SetPrimary = false);
    public sealed record SelectPlanRequest(string? PlanCode);
    public sealed record CheckoutRequest(string? PlanCode, string? SuccessUrl = null, string? CancelUrl = null);
    public sealed record BillingPortalRequest(string? ReturnUrl = null);
    public sealed record SendReportNowRequest(IReadOnlyList<string>? Recipients = null, int? WindowDays = null);

    public sealed record AgencyUsageView(
        int WorkspacesUsed,
        int WorkspacesMax,
        int AccountsUsed,
        int AccountsMax,
        int TeamMembersUsed,
        int TeamMembersMax);

    public sealed record AgencyBillingView(
        string PlanCode,
        string SubscriptionStatus,
        DateTimeOffset? CurrentPeriodEnd,
        bool StripeConfigured,
        bool HasStripeCustomer,
        AgencyPlanTier ActiveTier,
        IReadOnlyList<AgencyPlanTier> Tiers,
        AgencyUsageView Usage);

    /// <summary>Public unauthenticated host-to-brand lookup for verified custom white-label agency domains.</summary>
    [HttpGet("api/public/portal-brand")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPublicBrand([FromQuery] string? host, CancellationToken ct)
    {
        if (!AgencyPortalLimits.IsValidCustomHost(host, out var canonical))
            return Failure(this, "No verified white-label portal is bound to that host.", StoreFailureCodes.NotFound);

        var brand = await portals.GetPublicBrandByHostAsync(canonical, ct);
        if (!brand.IsSuccess) return Failure(this, brand.Error, brand.ErrorCode);

        Response.Headers.CacheControl = "public, max-age=60";
        return Ok(brand.Value);
    }

    /// <summary>Reads the signed-in agency owner's white-label portal branding and custom domains.</summary>
    [HttpGet("api/agency/portal")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> GetPortal(CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var existing = await portals.GetPortalByOwnerAsync(userId, ct);
        if (!existing.IsSuccess && existing.ErrorCode != StoreFailureCodes.NotFound)
            return Failure(this, existing.Error, existing.ErrorCode);

        if (!existing.IsSuccess)
        {
            var preview = DefaultPortalFor(userId);
            return Ok(new AgencyPortalView(preview, [], AgencyPlanCatalog.For(preview.PlanCode), Saved: false));
        }

        var portal = existing.Value!;
        var aliases = await portals.ListAliasesAsync(portal.Id, ct);
        var aliasList = aliases.IsSuccess ? aliases.Value! : [];
        return Ok(new AgencyPortalView(portal, aliasList, AgencyPlanCatalog.For(portal.PlanCode), Saved: true));
    }

    /// <summary>Creates or updates the signed-in agency owner's white-label portal branding.</summary>
    [HttpPut("api/agency/portal")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> UpsertPortal([FromBody] UpsertAgencyPortalCommand? command, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        if (AgencyPortalLimits.PortalProblem(command) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        var current = await portals.GetPortalByOwnerAsync(userId, ct);
        var plan = AgencyPlanCatalog.For(current.IsSuccess ? current.Value!.PlanCode : AgencyPlanCodes.AgencyWhiteLabel);
        if (command!.HidePoweredBy && !plan.AllowHidePoweredBy)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = $"The {plan.DisplayName} plan does not include removing the platform footer attribution. Upgrade to Growth or Agency White-Label.",
                code = PlanLimitReachedCode,
            });
        }

        var saved = await portals.UpsertPortalAsync(userId, command, ct);
        if (!saved.IsSuccess) return Answer(this, saved);

        var aliases = await portals.ListAliasesAsync(saved.Value!.Id, ct);
        return Ok(new AgencyPortalView(saved.Value, aliases.IsSuccess ? aliases.Value! : [], AgencyPlanCatalog.For(saved.Value.PlanCode), Saved: true));
    }

    /// <summary>Lists custom domains bound to the signed-in agency owner's portal.</summary>
    [HttpGet("api/agency/portal/domains")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> ListDomains(CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var portal = await portals.GetPortalByOwnerAsync(userId, ct);
        if (!portal.IsSuccess)
            return portal.ErrorCode == StoreFailureCodes.NotFound ? Ok(Array.Empty<AgencyPortalAlias>()) : Failure(this, portal.Error, portal.ErrorCode);

        return Answer(this, await portals.ListAliasesAsync(portal.Value!.Id, ct));
    }

    /// <summary>Registers a custom white-label domain (gated by AllowCustomDomain on the active plan).</summary>
    [HttpPost("api/agency/portal/domains")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> AddDomain([FromBody] AddDomainRequest? request, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);
        if (request is null || string.IsNullOrWhiteSpace(request.Host))
            return Failure(this, "A custom domain hostname is required.", StoreFailureCodes.InvalidRequest);

        var ensured = await EnsurePortalAsync(userId, ct);
        if (!ensured.IsSuccess) return Failure(this, ensured.Error, ensured.ErrorCode);

        var plan = AgencyPlanCatalog.For(ensured.Value!.PlanCode);
        if (!plan.AllowCustomDomain)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = $"Custom white-label domains require the Agency White-Label or Enterprise plan (current plan: {plan.DisplayName}).",
                code = PlanLimitReachedCode,
            });
        }

        var svc = aliasService ?? new SocialPortalAliasService(portals, httpFactory, configuration);
        return Answer(this, await svc.AddAsync(ensured.Value.Id, request.Host, request.IsPrimary, ct));
    }

    /// <summary>Verifies DNS propagation for a registered custom domain.</summary>
    [HttpPost("api/agency/portal/domains/{host}/verify")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> VerifyDomain(string host, [FromBody] VerifyDomainRequest? request, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var portal = await portals.GetPortalByOwnerAsync(userId, ct);
        if (!portal.IsSuccess) return Failure(this, portal.Error, portal.ErrorCode);

        var svc = aliasService ?? new SocialPortalAliasService(portals, httpFactory, configuration);
        return Answer(this, await svc.VerifyAsync(portal.Value!.Id, host, request?.SetPrimary ?? false, forceVerify: false, ct));
    }

    /// <summary>Removes a custom domain alias from the agency portal and Vercel.</summary>
    [HttpDelete("api/agency/portal/domains/{host}")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> RemoveDomain(string host, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var portal = await portals.GetPortalByOwnerAsync(userId, ct);
        if (!portal.IsSuccess) return Failure(this, portal.Error, portal.ErrorCode);

        var svc = aliasService ?? new SocialPortalAliasService(portals, httpFactory, configuration);
        var removed = await svc.RemoveAsync(portal.Value!.Id, host, ct);
        return removed.IsSuccess ? Ok(new { removed = true }) : Failure(this, removed.Error, removed.ErrorCode);
    }

    /// <summary>Returns active billing tier, plan catalog, Stripe configuration state, and live usage meters.</summary>
    [HttpGet("api/agency/billing")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> GetBilling(CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var existing = await portals.GetPortalByOwnerAsync(userId, ct);
        if (!existing.IsSuccess && existing.ErrorCode != StoreFailureCodes.NotFound)
            return Failure(this, existing.Error, existing.ErrorCode);

        var portal = existing.IsSuccess ? existing.Value! : DefaultPortalFor(userId);
        var tier = AgencyPlanCatalog.For(portal.PlanCode);
        var usage = await ComputeUsageAsync(userId, tier, ct);
        var stripeConfigured = !string.IsNullOrWhiteSpace(StripeSecretKey());

        return Ok(new AgencyBillingView(
            tier.PlanCode,
            portal.SubscriptionStatus,
            portal.CurrentPeriodEnd,
            stripeConfigured,
            !string.IsNullOrWhiteSpace(portal.StripeCustomerId),
            tier,
            AgencyPlanCatalog.Tiers,
            usage));
    }

    /// <summary>Switches active plan tier directly when billing is operator-managed (Stripe not enforced).</summary>
    [HttpPost("api/agency/billing/plan")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> SelectPlan([FromBody] SelectPlanRequest? request, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var planCode = request?.PlanCode?.Trim().ToLowerInvariant() ?? "";
        if (!AgencyPlanCodes.All.Contains(planCode, StringComparer.Ordinal))
            return Failure(this, "Choose a valid plan: solo, growth, agency_whitelabel, or enterprise.", StoreFailureCodes.InvalidRequest);

        var ensured = await EnsurePortalAsync(userId, ct);
        if (!ensured.IsSuccess) return Failure(this, ensured.Error, ensured.ErrorCode);

        if (!string.IsNullOrWhiteSpace(StripeSecretKey()) && !string.IsNullOrWhiteSpace(ensured.Value!.StripeSubscriptionId))
        {
            return Failure(this, "This subscription is managed by Stripe. Use the Billing Portal to change plans.", StoreFailureCodes.Conflict);
        }

        var updated = await portals.UpdateSubscriptionAsync(userId, new UpdateAgencySubscriptionCommand(planCode, "active"), ct);
        if (!updated.IsSuccess) return Answer(this, updated);

        var tier = AgencyPlanCatalog.For(updated.Value!.PlanCode);
        var usage = await ComputeUsageAsync(userId, tier, ct);
        return Ok(new AgencyBillingView(
            tier.PlanCode,
            updated.Value.SubscriptionStatus,
            updated.Value.CurrentPeriodEnd,
            !string.IsNullOrWhiteSpace(StripeSecretKey()),
            !string.IsNullOrWhiteSpace(updated.Value.StripeCustomerId),
            tier,
            AgencyPlanCatalog.Tiers,
            usage));
    }

    /// <summary>Creates a Stripe Checkout session for upgrading to the requested plan tier (fails closed when unconfigured).</summary>
    [HttpPost("api/agency/billing/checkout")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> CreateCheckout([FromBody] CheckoutRequest? request, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var planCode = request?.PlanCode?.Trim().ToLowerInvariant() ?? "";
        if (!AgencyPlanCodes.All.Contains(planCode, StringComparer.Ordinal))
            return Failure(this, "Choose a valid plan: solo, growth, agency_whitelabel, or enterprise.", StoreFailureCodes.InvalidRequest);

        var secretKey = StripeSecretKey();
        var priceId = StripePriceIdFor(planCode);
        if (string.IsNullOrWhiteSpace(secretKey) || string.IsNullOrWhiteSpace(priceId) || httpFactory is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = $"Stripe Checkout is not configured. Set STRIPE_SECRET_KEY and STRIPE_PRICE_{planCode.ToUpperInvariant()} on GeekAPI.",
                code = BillingNotConfiguredCode,
            });
        }

        var baseUrl = ResolvePublicOrigin();
        var successUrl = SafeRedirectUrl(request?.SuccessUrl) ?? $"{baseUrl}/agency/billing?checkout=success";
        var cancelUrl = SafeRedirectUrl(request?.CancelUrl) ?? $"{baseUrl}/agency/billing?checkout=canceled";

        var form = new Dictionary<string, string>
        {
            ["mode"] = "subscription",
            ["success_url"] = successUrl,
            ["cancel_url"] = cancelUrl,
            ["line_items[0][price]"] = priceId,
            ["line_items[0][quantity]"] = "1",
            ["client_reference_id"] = userId.ToString("D"),
            ["metadata[owner_user_id]"] = userId.ToString("D"),
            ["metadata[plan_code]"] = planCode,
        };
        if (ActorEmail(User) is { } email) form["customer_email"] = email;

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/checkout/sessions")
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        var client = httpFactory.CreateClient();
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Stripe rejected the checkout session request.", code = "stripe_error" });

        using var doc = JsonDocument.Parse(body);
        var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
        return string.IsNullOrWhiteSpace(url)
            ? StatusCode(StatusCodes.Status502BadGateway, new { error = "Stripe returned no checkout URL.", code = "stripe_error" })
            : Ok(new { url });
    }

    /// <summary>Creates a Stripe Customer Billing Portal session (fails closed when unconfigured).</summary>
    [HttpPost("api/agency/billing/portal")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> CreateBillingPortal([FromBody] BillingPortalRequest? request, CancellationToken ct)
    {
        if (OwnerId(User) is not { } userId)
            return Failure(this, "The token's subject is not a user id.", StoreFailureCodes.Forbidden);

        var secretKey = StripeSecretKey();
        if (string.IsNullOrWhiteSpace(secretKey) || httpFactory is null)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                error = "Stripe Billing Portal is not configured. Set STRIPE_SECRET_KEY on GeekAPI.",
                code = BillingNotConfiguredCode,
            });
        }

        var portal = await portals.GetPortalByOwnerAsync(userId, ct);
        if (!portal.IsSuccess || string.IsNullOrWhiteSpace(portal.Value?.StripeCustomerId))
            return Failure(this, "No Stripe customer is linked to this agency yet.", StoreFailureCodes.NotFound);

        var returnUrl = SafeRedirectUrl(request?.ReturnUrl) ?? $"{ResolvePublicOrigin()}/agency/billing";
        var form = new Dictionary<string, string>
        {
            ["customer"] = portal.Value.StripeCustomerId!,
            ["return_url"] = returnUrl,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.stripe.com/v1/billing_portal/sessions")
        {
            Content = new FormUrlEncodedContent(form),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secretKey);
        var client = httpFactory.CreateClient();
        using var resp = await client.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Stripe rejected the billing portal request.", code = "stripe_error" });

        using var doc = JsonDocument.Parse(body);
        var url = doc.RootElement.TryGetProperty("url", out var u) ? u.GetString() : null;
        return string.IsNullOrWhiteSpace(url)
            ? StatusCode(StatusCodes.Status502BadGateway, new { error = "Stripe returned no billing portal URL.", code = "stripe_error" })
            : Ok(new { url });
    }

    /// <summary>Gets automated email alert &amp; recurring report settings for the active workspace.</summary>
    [HttpGet("api/workspace/alerts")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> GetWorkspaceAlerts(CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await portals.GetAlertSettingsAsync(workspace!.Id, ct));
    }

    /// <summary>Saves automated email alert &amp; recurring report settings for the active workspace.</summary>
    [HttpPut("api/workspace/alerts")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> UpsertWorkspaceAlerts([FromBody] UpsertWorkspaceAlertSettingsCommand? command, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ManageWorkspace, ct);
        if (refusal is not null) return refusal;
        if (AgencyPortalLimits.AlertSettingsProblem(command) is { } problem)
            return Failure(this, problem, StoreFailureCodes.InvalidRequest);

        return Answer(this, await portals.UpsertAlertSettingsAsync(workspace!.Id, command!, ct));
    }

    /// <summary>Immediately sends an executive social performance report email to configured or specified recipients.</summary>
    [HttpPost("api/workspace/alerts/send-report-now")]
    [Authorize(Policy = MultiAgentAuthConstants.ManagePolicy)]
    public async Task<IActionResult> SendReportNow([FromBody] SendReportNowRequest? request, CancellationToken ct)
    {
        var (workspace, _, _, refusal) = await WorkspaceMemberOfAsync(this, workspaces, members, WorkspacePermission.ViewWorkspace, ct);
        if (refusal is not null) return refusal;

        var settings = await portals.GetAlertSettingsAsync(workspace!.Id, ct);
        if (!settings.IsSuccess) return Failure(this, settings.Error, settings.ErrorCode);

        var recipients = (request?.Recipients is { Count: > 0 } supplied ? supplied : settings.Value!.ReportRecipients)
            .Select(e => e.Trim())
            .Where(e => e.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (recipients.Count == 0 && ActorEmail(User) is { } selfEmail)
            recipients.Add(selfEmail);

        if (recipients.Count == 0)
            return Failure(this, "Add at least one report recipient email before sending.", StoreFailureCodes.InvalidRequest);

        foreach (var email in recipients)
        {
            if (WorkspaceInviteLimits.EmailProblem(email) is { } err)
                return Failure(this, $"Report recipient \"{email}\": {err}", StoreFailureCodes.InvalidRequest);
        }

        var windowDays = request?.WindowDays is 7 or 30 ? request.WindowDays.Value : settings.Value!.ReportWindowDays;
        var mailer = alertMailer ?? new PublishingAlertMailer(portals, workspaces);
        var outcome = await mailer.SendAnalyticsReportNowAsync(workspace.Id, recipients, windowDays, ct);
        return Ok(new
        {
            sentCount = outcome.SentCount,
            emailConfigured = outcome.EmailConfigured,
            windowDays = outcome.WindowDays,
            recipients,
            note = outcome.Note,
        });
    }

    private async Task<Result<AgencyPortal>> EnsurePortalAsync(Guid ownerUserId, CancellationToken ct)
    {
        var existing = await portals.GetPortalByOwnerAsync(ownerUserId, ct);
        if (existing.IsSuccess || existing.ErrorCode != StoreFailureCodes.NotFound) return existing;

        var seed = DefaultPortalFor(ownerUserId);
        return await portals.UpsertPortalAsync(ownerUserId, new UpsertAgencyPortalCommand(
            seed.Slug,
            seed.AppName,
            seed.CompanyLegalName,
            seed.Tagline,
            seed.LogoLightUrl,
            seed.LogoDarkUrl,
            seed.FaviconUrl,
            seed.PrimaryColor,
            seed.AccentColor,
            seed.GroundColor,
            seed.SupportEmail,
            seed.MarketingUrl,
            seed.PrivacyUrl,
            seed.TermsUrl,
            seed.HidePoweredBy), ct);
    }

    private async Task<AgencyUsageView> ComputeUsageAsync(Guid userId, AgencyPlanTier tier, CancellationToken ct)
    {
        var workspacesUsed = 0;
        var accountsUsed = 0;
        var teamMembersUsed = 0;

        if (members is not null)
        {
            var memberships = await members.ListMembershipsForUserAsync(userId, ct);
            if (memberships.IsSuccess)
            {
                var owned = memberships.Value!.Where(m => m.Workspace.OwnerUserId == userId).ToList();
                workspacesUsed = owned.Count;
                var uniqueMembers = new HashSet<Guid> { userId };

                foreach (var item in owned)
                {
                    if (accounts is not null)
                    {
                        var acc = await accounts.ListAsync(item.Workspace.Id, ct);
                        if (acc.IsSuccess) accountsUsed += acc.Value!.Count;
                    }

                    var team = await members.ListMembersAsync(item.Workspace.Id, ct);
                    if (team.IsSuccess)
                    {
                        foreach (var m in team.Value!) uniqueMembers.Add(m.UserId);
                    }
                }
                teamMembersUsed = uniqueMembers.Count;
            }
        }
        else
        {
            var ws = await workspaces.GetByOwnerAsync(userId, ct);
            if (ws.IsSuccess)
            {
                workspacesUsed = 1;
                teamMembersUsed = 1;
                if (accounts is not null)
                {
                    var acc = await accounts.ListAsync(ws.Value!.Id, ct);
                    if (acc.IsSuccess) accountsUsed = acc.Value!.Count;
                }
            }
        }

        return new AgencyUsageView(
            workspacesUsed,
            tier.MaxWorkspaces,
            accountsUsed,
            tier.MaxWorkspaces * tier.MaxAccountsPerWorkspace,
            teamMembersUsed,
            tier.MaxTeamMembers);
    }

    private AgencyPortal DefaultPortalFor(Guid ownerUserId)
    {
        var now = DateTimeOffset.UtcNow;
        var slug = $"agency-{ownerUserId.ToString("N")[..8]}";
        var email = ActorEmail(User) ?? "support@example.com";
        return new AgencyPortal(
            Guid.Empty,
            ownerUserId,
            slug,
            "Agency Social Studio",
            "Agency Social Studio LLC",
            "White-label social publishing, client approvals, and performance analytics.",
            null,
            null,
            null,
            "#0b162a",
            "#1565c0",
            "#f8f9fb",
            email,
            null,
            null,
            null,
            false,
            AgencyPlanCodes.AgencyWhiteLabel,
            null,
            null,
            "active",
            null,
            now,
            now);
    }

    private string? StripeSecretKey() =>
        FirstNonEmpty(configuration?["STRIPE_SECRET_KEY"], Environment.GetEnvironmentVariable("STRIPE_SECRET_KEY"));

    private string? StripePriceIdFor(string planCode)
    {
        var key = $"STRIPE_PRICE_{planCode.ToUpperInvariant()}";
        return FirstNonEmpty(configuration?[key], Environment.GetEnvironmentVariable(key));
    }

    private string ResolvePublicOrigin() =>
        FirstNonEmpty(configuration?["GEEK_SOCIAL_BASE_URL"], configuration?["PUBLIC_APP_URL"], "https://social.geekatyourspot.com")!
            .TrimEnd('/');

    private static string? SafeRedirectUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? uri.ToString()
            : null;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        }
        return null;
    }
}
