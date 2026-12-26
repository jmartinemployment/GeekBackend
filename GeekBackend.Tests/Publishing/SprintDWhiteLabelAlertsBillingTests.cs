using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.Workspaces;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing.Notifications;
using GeekAPI.Services.Workspaces;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Voice;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Voice;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace GeekBackend.Tests.Publishing;

public sealed class SprintDWhiteLabelAlertsBillingTests
{
    private static readonly Guid OwnerId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid WorkspaceId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static ClaimsPrincipal UserFor(Guid userId, string email = "owner@agency.test") =>
        new(new ClaimsIdentity(
        [
            new Claim("sub", userId.ToString("D")),
            new Claim("email", email),
            new Claim("name", "Agency Owner"),
        ], "test"));

    private static void AttachHttp(ControllerBase controller, ClaimsPrincipal? user = null)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = user ?? UserFor(OwnerId) },
        };
    }

    [Fact]
    public async Task PublicPortalBrand_ReturnsVerifiedBrand_And404ForUnknownOrBlockedHost()
    {
        var store = new InMemoryAgencyPortalStore();
        var workspaces = new StubWorkspaceStore(WorkspaceId, OwnerId, "Acme Agency");
        var ctrl = new AgencyPortalController(store, workspaces);
        AttachHttp(ctrl);

        var saved = await ctrl.UpsertPortal(new UpsertAgencyPortalCommand(
            "acme-social", "Acme Social", "Acme Agency LLC", "Client social ops",
            "https://cdn.acme.test/logo.png", null, null, "#102a43", "#2563eb", "#f8fafc",
            "help@acme.test", null, null, null, true), CancellationToken.None);
        Assert.IsType<OkObjectResult>(saved);

        var added = await ctrl.AddDomain(new AgencyPortalController.AddDomainRequest("social.acme.test", true), CancellationToken.None);
        Assert.IsType<OkObjectResult>(added);

        // Unverified custom host must fail closed with 404
        var beforeVerify = await ctrl.GetPublicBrand("social.acme.test", CancellationToken.None);
        var notFound = Assert.IsType<ObjectResult>(beforeVerify);
        Assert.Equal(StatusCodes.Status404NotFound, notFound.StatusCode);

        // Verify domain (no Vercel env vars -> fallback marks verified cleanly)
        var verified = await ctrl.VerifyDomain("social.acme.test", new AgencyPortalController.VerifyDomainRequest(true), CancellationToken.None);
        Assert.IsType<OkObjectResult>(verified);

        var afterVerify = await ctrl.GetPublicBrand("social.acme.test", CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(afterVerify);
        var brand = Assert.IsType<PublicPortalBrand>(ok.Value);
        Assert.Equal("Acme Social", brand.AppName);
        Assert.Equal("#102a43", brand.PrimaryColor);
        Assert.True(brand.HidePoweredBy);

        // Platform / blocked hosts always fail closed 404
        var blocked = await ctrl.GetPublicBrand("localhost", CancellationToken.None);
        Assert.Equal(StatusCodes.Status404NotFound, Assert.IsType<ObjectResult>(blocked).StatusCode);
    }

    [Fact]
    public async Task PlanQuotas_BlockCustomDomainAndHidePoweredByOnSolo_AndBlockSecondWorkspace()
    {
        var store = new InMemoryAgencyPortalStore();
        var workspaces = new StubWorkspaceStore(WorkspaceId, OwnerId, "Solo Brand");
        var members = new StubMemberStore(WorkspaceId, OwnerId, "Solo Brand");
        var portalCtrl = new AgencyPortalController(store, workspaces, members);
        AttachHttp(portalCtrl);

        // Switch plan to Solo (MaxWorkspaces=1, AllowCustomDomain=false, AllowHidePoweredBy=false)
        var switched = await portalCtrl.SelectPlan(new AgencyPortalController.SelectPlanRequest(AgencyPlanCodes.Solo), CancellationToken.None);
        Assert.IsType<OkObjectResult>(switched);

        // HidePoweredBy blocked with 403 plan_limit_reached
        var hideBlocked = await portalCtrl.UpsertPortal(new UpsertAgencyPortalCommand(
            "solo-brand", "Solo Studio", "Solo LLC", "Tagline",
            null, null, null, "#0b162a", "#1565c0", "#f8f9fb",
            "owner@solo.test", null, null, null, HidePoweredBy: true), CancellationToken.None);
        var hideRes = Assert.IsType<ObjectResult>(hideBlocked);
        Assert.Equal(StatusCodes.Status403Forbidden, hideRes.StatusCode);

        // Custom domain blocked with 403 plan_limit_reached
        var domainBlocked = await portalCtrl.AddDomain(new AgencyPortalController.AddDomainRequest("social.solo.test", true), CancellationToken.None);
        var domainRes = Assert.IsType<ObjectResult>(domainBlocked);
        Assert.Equal(StatusCodes.Status403Forbidden, domainRes.StatusCode);

        // Second client workspace blocked on WorkspaceController.CreateClient
        var wsCtrl = new WorkspaceController(workspaces, new StubOperators(WorkspaceId, OwnerId), new StubMediaLibrary(), new StubDemoData(), members);
        AttachHttp(wsCtrl);
        var secondWs = await wsCtrl.CreateClient(new WorkspaceController.CreateWorkspaceRequest("Client Two"), store, CancellationToken.None);
        var wsRes = Assert.IsType<ObjectResult>(secondWs);
        Assert.Equal(StatusCodes.Status403Forbidden, wsRes.StatusCode);

        // Upgrade to Agency White-Label -> custom domain and second workspace now succeed
        var upgraded = await portalCtrl.SelectPlan(new AgencyPortalController.SelectPlanRequest(AgencyPlanCodes.AgencyWhiteLabel), CancellationToken.None);
        Assert.IsType<OkObjectResult>(upgraded);

        var domainAllowed = await portalCtrl.AddDomain(new AgencyPortalController.AddDomainRequest("social.agency.test", true), CancellationToken.None);
        Assert.IsType<OkObjectResult>(domainAllowed);

        var secondWsAllowed = await wsCtrl.CreateClient(new WorkspaceController.CreateWorkspaceRequest("Client Two"), store, CancellationToken.None);
        Assert.IsType<OkObjectResult>(secondWsAllowed);
    }

    [Fact]
    public async Task PublishingAlertMailer_SendsFailedPost_ClientReview_AndAnalyticsReportEmails()
    {
        var store = new InMemoryAgencyPortalStore();
        var workspaces = new StubWorkspaceStore(WorkspaceId, OwnerId, "Northstar Coffee");
        var emailSender = new RecordingEmailSender();
        var analytics = new StubAnalyticsStore();
        var mailer = new PublishingAlertMailer(store, workspaces, emailSender, analytics);

        await store.UpsertAlertSettingsAsync(WorkspaceId, new UpsertWorkspaceAlertSettingsCommand(
            AlertEmails: ["ops@agency.test", "lead@agency.test"],
            NotifyPostFailed: true,
            NotifyNeedsReconnect: true,
            NotifyClientReviewAction: true,
            ReportEnabled: true,
            ReportCadence: "weekly",
            ReportRecipients: ["client@northstar.test"],
            ReportWindowDays: 7));

        var failedPost = new Post(
            Guid.NewGuid(), WorkspaceId, null, "instagram", "short_video",
            "Morning Pour", "Fresh espresso pulled every morning.", null, null, null,
            PostStatuses.Failed, DateTimeOffset.UtcNow, null, "Aspect ratio unsupported",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var failSent = await mailer.SendFailedPostAlertAsync(WorkspaceId, failedPost, "Aspect ratio unsupported");
        Assert.Equal(2, failSent);

        var draft = new AgentRunDraft(
            Guid.NewGuid(), WorkspaceId, Guid.NewGuid(), "manual", "linkedin", "graphic",
            "Q4 Roast Launch", "Introducing our seasonal single origin.", null,
            null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        var reviewSent = await mailer.SendClientReviewActionAlertAsync(WorkspaceId, draft, "request_changes", "Sarah (Client)", "Please swap the opening hook.");
        Assert.Equal(2, reviewSent);

        var portalCtrl = new AgencyPortalController(store, workspaces, alertMailer: mailer);
        AttachHttp(portalCtrl);
        var reportRes = await portalCtrl.SendReportNow(new AgencyPortalController.SendReportNowRequest(null, 7), CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(reportRes);
        var json = JsonSerializer.SerializeToElement(ok.Value, JsonSerializerOptions.Web);
        Assert.Equal(1, json.GetProperty("sentCount").GetInt32());
        Assert.True(json.GetProperty("emailConfigured").GetBoolean());

        Assert.Equal(5, emailSender.Sent.Count);
        Assert.Contains(emailSender.Sent, m => m.Purpose == "publishing_post_failed" && m.Subject.Contains("Northstar Coffee"));
        Assert.Contains(emailSender.Sent, m => m.Purpose == "client_review_action" && m.TextBody.Contains("swap the opening hook"));
        Assert.Contains(emailSender.Sent, m => m.Purpose == "workspace_analytics_report" && m.To == "client@northstar.test" && m.TextBody.Contains("12,400"));
    }

    [Fact]
    public async Task StripeCheckout_FailsClosedWith503_WhenStripeEnvVarsAreUnset()
    {
        var store = new InMemoryAgencyPortalStore();
        var workspaces = new StubWorkspaceStore(WorkspaceId, OwnerId, "Acme");
        var ctrl = new AgencyPortalController(store, workspaces);
        AttachHttp(ctrl);

        var res = await ctrl.CreateCheckout(new AgencyPortalController.CheckoutRequest(AgencyPlanCodes.Growth), CancellationToken.None);
        var obj = Assert.IsType<ObjectResult>(res);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, obj.StatusCode);
        var json = JsonSerializer.SerializeToElement(obj.Value, JsonSerializerOptions.Web);
        Assert.Equal(AgencyPortalController.BillingNotConfiguredCode, json.GetProperty("code").GetString());
    }

    private sealed class InMemoryAgencyPortalStore : IAgencyPortalStore
    {
        private readonly Dictionary<Guid, AgencyPortal> _portals = new();
        private readonly List<AgencyPortalAlias> _aliases = [];
        private readonly Dictionary<Guid, WorkspaceAlertSettings> _alerts = new();

        public Task<Result<AgencyPortal>> GetPortalByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(_portals.TryGetValue(ownerUserId, out var p)
                ? Result<AgencyPortal>.Success(p)
                : Result<AgencyPortal>.Failure("Not found.", StoreFailureCodes.NotFound));

        public Task<Result<AgencyPortal>> UpsertPortalAsync(Guid ownerUserId, UpsertAgencyPortalCommand cmd, CancellationToken ct = default)
        {
            var now = DateTimeOffset.UtcNow;
            var existing = _portals.TryGetValue(ownerUserId, out var prev) ? prev : null;
            var portal = new AgencyPortal(
                existing?.Id ?? Guid.NewGuid(),
                ownerUserId,
                cmd.Slug.Trim().ToLowerInvariant(),
                cmd.AppName.Trim(),
                cmd.CompanyLegalName.Trim(),
                cmd.Tagline?.Trim() ?? "",
                cmd.LogoLightUrl,
                cmd.LogoDarkUrl,
                cmd.FaviconUrl,
                cmd.PrimaryColor,
                cmd.AccentColor,
                cmd.GroundColor,
                cmd.SupportEmail,
                cmd.MarketingUrl,
                cmd.PrivacyUrl,
                cmd.TermsUrl,
                cmd.HidePoweredBy,
                existing?.PlanCode ?? AgencyPlanCodes.AgencyWhiteLabel,
                existing?.StripeCustomerId,
                existing?.StripeSubscriptionId,
                existing?.SubscriptionStatus ?? "active",
                existing?.CurrentPeriodEnd,
                existing?.CreatedAt ?? now,
                now);
            _portals[ownerUserId] = portal;
            return Task.FromResult(Result<AgencyPortal>.Success(portal));
        }

        public Task<Result<AgencyPortal>> UpdateSubscriptionAsync(Guid ownerUserId, UpdateAgencySubscriptionCommand cmd, CancellationToken ct = default)
        {
            if (!_portals.TryGetValue(ownerUserId, out var prev))
                return Task.FromResult(Result<AgencyPortal>.Failure("Not found.", StoreFailureCodes.NotFound));
            var updated = prev with
            {
                PlanCode = cmd.PlanCode,
                SubscriptionStatus = cmd.SubscriptionStatus,
                StripeCustomerId = cmd.StripeCustomerId ?? prev.StripeCustomerId,
                StripeSubscriptionId = cmd.StripeSubscriptionId ?? prev.StripeSubscriptionId,
                CurrentPeriodEnd = cmd.CurrentPeriodEnd ?? prev.CurrentPeriodEnd,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            _portals[ownerUserId] = updated;
            return Task.FromResult(Result<AgencyPortal>.Success(updated));
        }

        public Task<Result<PublicPortalBrand>> GetPublicBrandByHostAsync(string host, CancellationToken ct = default)
        {
            var alias = _aliases.FirstOrDefault(a => a.Host == host.ToLowerInvariant() && a.VerifiedAt is not null);
            if (alias is null) return Task.FromResult(Result<PublicPortalBrand>.Failure("Not found.", StoreFailureCodes.NotFound));
            var portal = _portals.Values.First(p => p.Id == alias.PortalId);
            return Task.FromResult(Result<PublicPortalBrand>.Success(new PublicPortalBrand(
                portal.Slug, portal.AppName, portal.CompanyLegalName, portal.Tagline,
                portal.LogoLightUrl, portal.LogoDarkUrl, portal.FaviconUrl,
                portal.PrimaryColor, portal.AccentColor, portal.GroundColor,
                portal.SupportEmail, portal.MarketingUrl, portal.PrivacyUrl, portal.TermsUrl, portal.HidePoweredBy)));
        }

        public Task<Result<IReadOnlyList<AgencyPortalAlias>>> ListAliasesAsync(Guid portalId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AgencyPortalAlias>>.Success(_aliases.Where(a => a.PortalId == portalId).ToList()));

        public Task<Result<AgencyPortalAlias>> UpsertAliasAsync(Guid portalId, UpsertPortalAliasCommand cmd, CancellationToken ct = default)
        {
            _aliases.RemoveAll(a => a.Host == cmd.Host);
            var alias = new AgencyPortalAlias(Guid.NewGuid(), portalId, cmd.Host, cmd.IsPrimary, cmd.VerifiedAt, cmd.VerificationJson, DateTimeOffset.UtcNow);
            _aliases.Add(alias);
            return Task.FromResult(Result<AgencyPortalAlias>.Success(alias));
        }

        public Task<Result<AgencyPortalAlias>> MarkAliasVerifiedAsync(Guid portalId, string host, bool setPrimary, CancellationToken ct = default)
        {
            var idx = _aliases.FindIndex(a => a.PortalId == portalId && a.Host == host);
            if (idx < 0) return Task.FromResult(Result<AgencyPortalAlias>.Failure("Not found.", StoreFailureCodes.NotFound));
            var updated = _aliases[idx] with { VerifiedAt = DateTimeOffset.UtcNow, IsPrimary = setPrimary || _aliases[idx].IsPrimary };
            _aliases[idx] = updated;
            return Task.FromResult(Result<AgencyPortalAlias>.Success(updated));
        }

        public Task<Result<bool>> RemoveAliasAsync(Guid portalId, string host, CancellationToken ct = default)
        {
            var removed = _aliases.RemoveAll(a => a.PortalId == portalId && a.Host == host) > 0;
            return Task.FromResult(removed ? Result<bool>.Success(true) : Result<bool>.Failure("Not found.", StoreFailureCodes.NotFound));
        }

        public Task<Result<WorkspaceAlertSettings>> GetAlertSettingsAsync(Guid workspaceId, CancellationToken ct = default)
        {
            if (_alerts.TryGetValue(workspaceId, out var existing))
                return Task.FromResult(Result<WorkspaceAlertSettings>.Success(existing));
            return Task.FromResult(Result<WorkspaceAlertSettings>.Success(new WorkspaceAlertSettings(
                workspaceId, [], true, true, true, false, "weekly", [], 7, null, DateTimeOffset.UtcNow)));
        }

        public Task<Result<WorkspaceAlertSettings>> UpsertAlertSettingsAsync(Guid workspaceId, UpsertWorkspaceAlertSettingsCommand cmd, CancellationToken ct = default)
        {
            var saved = new WorkspaceAlertSettings(
                workspaceId, cmd.AlertEmails, cmd.NotifyPostFailed, cmd.NotifyNeedsReconnect,
                cmd.NotifyClientReviewAction, cmd.ReportEnabled, cmd.ReportCadence,
                cmd.ReportRecipients, cmd.ReportWindowDays, null, DateTimeOffset.UtcNow);
            _alerts[workspaceId] = saved;
            return Task.FromResult(Result<WorkspaceAlertSettings>.Success(saved));
        }

        public Task<Result<bool>> MarkReportSentAsync(Guid workspaceId, CancellationToken ct = default)
        {
            if (_alerts.TryGetValue(workspaceId, out var prev))
                _alerts[workspaceId] = prev with { ReportLastSentAt = DateTimeOffset.UtcNow };
            return Task.FromResult(Result<bool>.Success(true));
        }
    }

    private sealed class RecordingEmailSender : IEmailSender
    {
        public List<EmailMessage> Sent { get; } = [];
        public Task<Result<string>> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Add(message);
            return Task.FromResult(Result<string>.Success($"msg_{Sent.Count}"));
        }
        public Task<Result<bool>> CancelAsync(string messageId, CancellationToken ct = default) =>
            Task.FromResult(Result<bool>.Success(true));
    }

    private sealed class StubAnalyticsStore : IAnalyticsStore
    {
        public Task<Result<IReadOnlyList<MetricSyncSchedule>>> EnqueueCheckpointsAsync(Guid workspaceId, EnqueueMetricCheckpointsCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<IReadOnlyList<MetricSyncSchedule>>> ListPendingSchedulesAsync(CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<int>> FailStaleSchedulesAsync(FailStaleMetricSyncsCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<MetricSyncTarget>> ClaimScheduleAsync(Guid scheduleId, ClaimMetricSyncCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<MetricSyncSchedule>> CompleteScheduleAsync(Guid scheduleId, CompleteMetricSyncCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<PostMetricSnapshot>> RecordSnapshotAsync(Guid workspaceId, RecordPostMetricSnapshotCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<FormatAnalyticsReport>> GetFormatsAsync(Guid workspaceId, int? days, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<LineageAnalyticsReport>> GetLineageAsync(Guid workspaceId, int? days, CancellationToken ct = default) => throw new NotImplementedException();

        public Task<Result<AnalyticsOverview>> GetOverviewAsync(Guid workspaceId, int? days, CancellationToken ct = default) =>
            Task.FromResult(Result<AnalyticsOverview>.Success(new AnalyticsOverview(
                days, 8, 8, 12400, 9100, 740, 597, 185, 12, 0,
                [new PlatformAnalyticsSummary("instagram", 5, 5, 8400, 6200, 510, 607, 120, 8)])));
    }

    private sealed class StubWorkspaceStore(Guid id, Guid ownerId, string name) : IWorkspaceStore
    {
        private readonly Workspace _ws = new(id, ownerId, name, 1024L, DateTimeOffset.UtcNow, false);
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
    }

    private sealed class StubMemberStore : IWorkspaceMemberStore
    {
        private readonly List<WorkspaceMembership> _memberships = [];

        public StubMemberStore(Guid workspaceId, Guid ownerId, string name)
        {
            var ws = new Workspace(workspaceId, ownerId, name, 1024L, DateTimeOffset.UtcNow, false);
            var member = new WorkspaceMember(Guid.NewGuid(), workspaceId, ownerId, WorkspaceRoles.Owner, ownerId, DateTimeOffset.UtcNow);
            _memberships.Add(new WorkspaceMembership(ws, member));
        }

        public Task<Result<WorkspaceMembership>> GetMembershipForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(Result<WorkspaceMembership>.Success(_memberships[0]));

        public Task<Result<WorkspaceMembership>> GetMembershipForUserInWorkspaceAsync(Guid userId, Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(_memberships.FirstOrDefault(m => m.Workspace.Id == workspaceId) is { } found
                ? Result<WorkspaceMembership>.Success(found)
                : Result<WorkspaceMembership>.Failure("Not found.", StoreFailureCodes.NotFound));

        public Task<Result<IReadOnlyList<WorkspaceMembership>>> ListMembershipsForUserAsync(Guid userId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceMembership>>.Success(_memberships.ToList()));

        public Task<Result<WorkspaceMembership>> CreateAdditionalWorkspaceAsync(CreateClientWorkspaceCommand command, CancellationToken ct = default)
        {
            var ws = new Workspace(Guid.NewGuid(), command.OwnerUserId, command.Name, 1024L, DateTimeOffset.UtcNow, false);
            var member = new WorkspaceMember(Guid.NewGuid(), ws.Id, command.OwnerUserId, WorkspaceRoles.Owner, command.OwnerUserId, DateTimeOffset.UtcNow);
            var m = new WorkspaceMembership(ws, member);
            _memberships.Add(m);
            return Task.FromResult(Result<WorkspaceMembership>.Success(m));
        }

        public Task<Result<IReadOnlyList<WorkspaceMember>>> ListMembersAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<WorkspaceMember>>.Success(_memberships.Where(m => m.Workspace.Id == workspaceId).Select(m => m.Member).ToList()));

        public Task<Result<WorkspaceMember>> UpsertMemberAsync(Guid workspaceId, UpsertWorkspaceMemberCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<bool>> RemoveMemberAsync(Guid workspaceId, Guid userId, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class StubOperators(Guid workspaceId, Guid ownerId) : IOperatorWorkspaces
    {
        private readonly Workspace _ws = new(workspaceId, ownerId, "Op", 1024L, DateTimeOffset.UtcNow, false);
        public Task<Result<Workspace>> SetOperatorAsync(Guid id, bool isOperator, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
        public Task<Result<Workspace>> GetOperatorAsync(CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(_ws));
    }

    private sealed class StubMediaLibrary : IMediaLibraryStore
    {
        public Task<Result<MediaLibrary>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<MediaLibrary>> SetAsync(Guid workspaceId, SetMediaLibraryCommand command, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<Result<MediaLibrary>> SetLogosFolderAsync(Guid workspaceId, SetLogosFolderCommand command, CancellationToken ct = default) => throw new NotImplementedException();
    }

    private sealed class StubDemoData : IDemoData
    {
        public Task<Result<Workspace>> FillAsync(Workspace workspace, CancellationToken ct = default) => Task.FromResult(Result<Workspace>.Success(workspace));
    }
}
