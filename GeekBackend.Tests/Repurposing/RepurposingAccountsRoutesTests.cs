using GeekAPI.Controllers.Publishing;
using System.Security.Claims;
using System.Text.Json;
using GeekAPI;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The account routes (api/publishing/accounts): not_configured until the settings and the platform's app are there; a sign-in
/// address whose state only this workspace can finish; a login with one account connected at once, sealed and bound to its owner;
/// a login with several held sealed in GeekRepository, answered by id, and connected once as chosen; a platform's refusal passed through with its words and
/// code; a disconnect that reads the tokens first, deletes, then revokes, and says when the platform was not told; and no token in any
/// answer. The demo account's workspace takes demo connections only, which no other workspace may add, and a demo connection's
/// disconnect opens no sign-in and asks no platform anything.
/// </summary>
public sealed class RepurposingAccountsRoutesTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a1");
    private static readonly Guid Workspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
    private static readonly Guid OtherWorkspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b2");
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);

    private sealed class OneWorkspace(bool exists = true, bool demo = false) : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(exists
                ? Result<Workspace>.Success(new Workspace(Workspace, ownerUserId, "Geek", 1, Now, demo))
                : Result<Workspace>.Failure("No workspace.", StoreFailureCodes.NotFound));

        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>A platform's connector the test scripts: its address names the state and the challenge, and its exchange answers what the test says.</summary>
    private sealed class Platform(string platform, bool pkce = false) : IPlatformConnector, IPlatformAccessRevoker
    {
        public string Name => platform;

        public string? MissingText { get; set; }

        public List<(string Code, Uri Redirect, string? Verifier)> Exchanges { get; } = [];

        public List<string> Revoked { get; } = [];

        public Result<bool>? RevokeAnswer { get; set; }

        public Func<Result<ConnectOffers>> Exchange { get; set; } = () => throw new InvalidOperationException("No exchange scripted.");

        string IPlatformConnector.Platform => platform;

        string IPlatformAccessRevoker.Platform => platform;

        public bool UsesPkce => pkce;

        public string? Missing() => MissingText;

        public Result<Uri> AuthorizationUrl(string state, Uri redirectUri, string? codeChallenge) => Result<Uri>.Success(new Uri(
            $"https://platform.test/auth?state={Uri.EscapeDataString(state)}&redirect_uri={Uri.EscapeDataString(redirectUri.ToString())}&challenge={codeChallenge}"));

        public Task<Result<ConnectOffers>> ExchangeAsync(string code, Uri redirectUri, string? codeVerifier, CancellationToken ct)
        {
            Exchanges.Add((code, redirectUri, codeVerifier));
            return Task.FromResult(Exchange());
        }

        public Task<Result<bool>> RevokeAsync(SocialToken token, CancellationToken ct)
        {
            Revoked.Add(token.Reveal());
            return Task.FromResult(RevokeAnswer ?? Result<bool>.Success(true));
        }
    }

    private sealed class Rig
    {
        public Clock Clock { get; } = new(Now);
        public PublishingPlatformSettings Settings { get; init; } = Configured();
        public AccountStore Store { get; }
        public ChoiceStore Choices { get; }
        public Platform YouTube { get; } = new(SocialAccountPlatforms.YouTube, pkce: true);
        public Platform Facebook { get; } = new(SocialAccountPlatforms.Facebook);
        public Platform Instagram { get; } = new(SocialAccountPlatforms.Instagram);
        public Platform LinkedIn { get; } = new(SocialAccountPlatforms.LinkedInOrganization);
        public Platform GoogleBusiness { get; } = new(SocialAccountPlatforms.GoogleBusiness, pkce: true);
        public bool WorkspaceExists { get; init; } = true;
        public bool Demo { get; init; }
        public Guid ActingWorkspace { get; set; } = Workspace;

        public Rig()
        {
            Store = new AccountStore(Clock);
            Choices = new ChoiceStore(Clock);
        }

        public PublishingTokenProtector Protector => new(Settings);

        public AccountConnectService Service() => new(
            Settings,
            new PlatformConnectors([YouTube, Facebook, Instagram, LinkedIn, GoogleBusiness], [], [YouTube, GoogleBusiness]),
            new ConnectStateSigner(Settings, Clock),
            new ConnectChoiceSealer(Settings, Clock),
            Protector,
            Store,
            Choices,
            NullLogger<AccountConnectService>.Instance);

        /// <summary>The posts whose timers the routes dropped.</summary>
        public List<Guid> Forgotten { get; } = [];

        private sealed class Timers(List<Guid> forgotten) : GeekAPI.Services.Publishing.Sending.IPublishSchedule
        {
            public bool Sends(string network, string postType) => true;

            public bool NeedsPreparation(string network, string postType) => false;

            public void Watch(SenderPost post) => throw new NotSupportedException();

            public void Forget(Guid heldPostId) => forgotten.Add(heldPostId);
        }

        public RepurposingMediaTests.Heard Heard { get; } = new();

        /// <summary>The files the routes put to the staging rule.</summary>
        public StagingCalls Staging { get; } = new();

        public PublishingAccountsController Routes() => new(new OneWorkspace(WorkspaceExists, Demo), Store, Service(), Settings, new Timers(Forgotten), Heard, Staging)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
            },
        };

        public List<object?> Answers { get; } = [];

        public async Task<(int Status, T Value)> Ok<T>(Task<IActionResult> call)
        {
            var answer = Assert.IsType<OkObjectResult>(await call);
            Answers.Add(answer.Value);
            return (answer.StatusCode ?? 200, Assert.IsType<T>(answer.Value));
        }

        public async Task<(int Status, string Error, string? Code)> Refused(Task<IActionResult> call)
        {
            var answer = Assert.IsAssignableFrom<ObjectResult>(await call);
            Answers.Add(answer.Value);
            var json = JsonSerializer.SerializeToElement(answer.Value);
            return (answer.StatusCode!.Value, json.GetProperty("error").GetString()!, json.GetProperty("code").GetString());
        }

        /// <summary>Starts a connect and answers the state the platform would hand back.</summary>
        public async Task<string> StartAsync(string platform)
        {
            var (_, view) = await Ok<PublishingAccountsController.StartView>(Routes().Start(platform, default));
            var query = new Uri(view.AuthorizationUrl).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
            return query["state"];
        }
    }

    private static ConnectOffer Offer(string platform, string id, string name, string access = "PRIVATE-ACCESS", string? refresh = null) =>
        new(platform, id, name, new SocialToken(access, Now.UtcDateTime.AddHours(1)), refresh is null ? null : new SocialToken(refresh, Now.UtcDateTime.AddDays(365)));

    // ----- not_configured -----

    [Fact]
    public async Task Without_the_account_settings_every_route_answers_not_configured_naming_them()
    {
        var rig = new Rig { Settings = Unconfigured() };
        var routes = rig.Routes();

        foreach (var call in new Func<Task<IActionResult>>[]
        {
            () => routes.List(default),
            () => routes.Start(SocialAccountPlatforms.YouTube, default),
            () => routes.Complete(SocialAccountPlatforms.YouTube, new("CODE", "STATE"), default),
            () => routes.CompleteAtCallback("meta", new("CODE", "STATE"), default),
            () => routes.Choose(SocialAccountPlatforms.YouTube, new(Guid.NewGuid(), ["UC1"]), default),
            () => routes.Choice(Guid.NewGuid(), default),
            () => routes.Disconnect(Guid.NewGuid(), default),
        })
        {
            var (status, error, code) = await rig.Refused(call());
            Assert.Equal(503, status);
            Assert.Equal(StoreFailureCodes.NotConfigured, code);
            Assert.Contains(PublishingPlatformSettings.StateKeyVariable, error, StringComparison.Ordinal);
        }

        Assert.Empty(rig.Store.Calls);
        Assert.Empty(rig.Choices.Calls);
    }

    [Fact]
    public async Task A_platform_whose_app_is_not_set_up_answers_not_configured_and_the_list_says_which_and_why()
    {
        var rig = new Rig();
        rig.LinkedIn.MissingText = "LinkedIn Pages is not configured: GEEK_SOCIAL_LINKEDIN_CLIENT_ID is not set.";

        var (status, error, code) = await rig.Refused(rig.Routes().Start(SocialAccountPlatforms.LinkedInOrganization, default));
        Assert.Equal((503, StoreFailureCodes.NotConfigured), (status, code));
        Assert.Contains("GEEK_SOCIAL_LINKEDIN_CLIENT_ID", error, StringComparison.Ordinal);

        var (_, listed) = await rig.Ok<PublishingAccountsController.AccountsView>(rig.Routes().List(default));
        var linkedIn = Assert.Single(listed.Platforms, p => p.Platform == SocialAccountPlatforms.LinkedInOrganization);
        Assert.False(linkedIn.Configured);
        Assert.Contains("GEEK_SOCIAL_LINKEDIN_CLIENT_ID", linkedIn.Problem, StringComparison.Ordinal);
        Assert.True(Assert.Single(listed.Platforms, p => p.Platform == SocialAccountPlatforms.YouTube).Configured);
        Assert.False(Assert.Single(listed.Platforms, p => p.Platform == SocialAccountPlatforms.LinkedInMember).Configured);
    }

    [Fact]
    public async Task A_platform_Geek_Social_v2_does_not_connect_is_refused_and_one_without_a_workspace_is_forbidden()
    {
        var (status, _, code) = await new Rig().Refused(new Rig().Routes().Start("myspace", default));
        Assert.Equal((400, StoreFailureCodes.InvalidRequest), (status, code));

        var noWorkspace = new Rig { WorkspaceExists = false };
        var (forbidden, error, forbiddenCode) = await noWorkspace.Refused(noWorkspace.Routes().Start(SocialAccountPlatforms.YouTube, default));
        Assert.Equal((403, StoreFailureCodes.Forbidden), (forbidden, forbiddenCode));
        Assert.Contains("workspace first", error, StringComparison.Ordinal);
    }

    // ----- Connecting -----

    [Fact]
    public async Task Start_answers_the_platforms_address_returning_to_the_web_apps_callback_page_with_a_PKCE_challenge()
    {
        var rig = new Rig();

        var (_, view) = await rig.Ok<PublishingAccountsController.StartView>(rig.Routes().Start(SocialAccountPlatforms.YouTube, default));

        Assert.StartsWith("https://platform.test/auth?state=", view.AuthorizationUrl, StringComparison.Ordinal);
        Assert.Contains(Uri.EscapeDataString($"{AppUrl}/connect/youtube/callback"), view.AuthorizationUrl, StringComparison.Ordinal);
        Assert.Matches("challenge=[A-Za-z0-9_-]{43}$", view.AuthorizationUrl);
    }

    [Fact]
    public async Task A_login_with_one_account_connects_it_with_its_tokens_sealed_for_this_workspace_and_account()
    {
        var rig = new Rig();
        rig.YouTube.Exchange = () => Result<ConnectOffers>.Success(new([Offer(SocialAccountPlatforms.YouTube, "UC111", "Geek At Your Spot", refresh: "PRIVATE-REFRESH")], []));
        var state = await rig.StartAsync(SocialAccountPlatforms.YouTube);

        var (_, outcome) = await rig.Ok<ConnectOutcome>(rig.Routes().Complete(SocialAccountPlatforms.YouTube, new(" CODE1 ", state), default));

        var connected = Assert.Single(outcome.Connected);
        Assert.Equal(("UC111", "Geek At Your Spot", true), (connected.PlatformAccountId, connected.DisplayName, connected.CanRenew));
        Assert.Empty(outcome.Choices);
        Assert.Null(outcome.ChoiceId);
        Assert.Empty(rig.Choices.Rows);

        var exchange = Assert.Single(rig.YouTube.Exchanges);
        Assert.Equal("CODE1", exchange.Code);
        Assert.Equal($"{AppUrl}/connect/youtube/callback", exchange.Redirect.AbsoluteUri);
        Assert.NotNull(exchange.Verifier);

        var row = Assert.Single(rig.Store.Rows);
        Assert.Equal(Workspace, row.WorkspaceId);
        Assert.DoesNotContain("PRIVATE", row.AccessToken, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", row.RefreshToken, StringComparison.Ordinal);
        Assert.Equal(Now.AddHours(1), row.AccessExpiresAt);
        Assert.Equal(Now.AddDays(365), row.RefreshExpiresAt);
        var owner = TokenOwner.Of(row);
        Assert.Equal("PRIVATE-ACCESS", rig.Protector.Open(row.AccessToken, owner, null).Value!.Reveal());
        Assert.Equal("PRIVATE-REFRESH", rig.Protector.Open(row.RefreshToken, owner, null).Value!.Reveal());
        Assert.False(rig.Protector.Open(row.AccessToken, owner with { WorkspaceId = OtherWorkspace }, null).IsSuccess);
    }

    [Fact]
    public async Task A_login_with_several_accounts_is_held_sealed_answered_by_id_and_connected_once_as_chosen()
    {
        var rig = new Rig();
        rig.Facebook.Exchange = () => Result<ConnectOffers>.Success(new(
            [
                Offer(SocialAccountPlatforms.Facebook, "PAGE1", "One", "PRIVATE-PAGE-1"),
                Offer(SocialAccountPlatforms.Facebook, "PAGE2", "Two", "PRIVATE-PAGE-2"),
                Offer(SocialAccountPlatforms.Facebook, "PAGE3", "Three", "PRIVATE-PAGE-3"),
            ],
            ["You cannot create content on the Page Four, so it was left out."]));
        var state = await rig.StartAsync(SocialAccountPlatforms.Facebook);

        var (_, offered) = await rig.Ok<ConnectOutcome>(rig.Routes().Complete(SocialAccountPlatforms.Facebook, new("CODE1", state), default));

        Assert.Empty(offered.Connected);
        Assert.Equal(new[] { "PAGE1", "PAGE2", "PAGE3" }, offered.Choices.Select(c => c.PlatformAccountId));
        Assert.Equal(Now + ConnectChoiceSealer.Lifetime, offered.ChoiceExpiresAt);
        Assert.Contains("Page Four", Assert.Single(offered.Notices), StringComparison.Ordinal);
        Assert.Empty(rig.Store.Rows);

        var held = Assert.Single(rig.Choices.Rows);
        Assert.Equal((offered.ChoiceId, Workspace, SocialAccountPlatforms.Facebook, Now + ConnectChoiceSealer.Lifetime), (held.Id, held.WorkspaceId, held.Platform, held.ExpiresAt));
        Assert.DoesNotContain("PRIVATE", held.SealedOffers, StringComparison.Ordinal);

        var (_, waiting) = await rig.Ok<ConnectChoiceOffer>(rig.Routes().Choice(held.Id, default));
        Assert.Equal((held.Id, SocialAccountPlatforms.Facebook, held.ExpiresAt), (waiting.ChoiceId, waiting.Platform, waiting.ExpiresAt));
        Assert.Equal(new[] { ("PAGE1", "One"), ("PAGE2", "Two"), ("PAGE3", "Three") }, waiting.Accounts.Select(a => (a.PlatformAccountId, a.DisplayName)));

        var (_, chosen) = await rig.Ok<ConnectOutcome>(rig.Routes().Choose(SocialAccountPlatforms.Facebook, new(offered.ChoiceId, ["PAGE3", "PAGE1"]), default));

        Assert.Equal(new[] { "PAGE1", "PAGE3" }, chosen.Connected.Select(a => a.PlatformAccountId));
        Assert.Equal(new[] { "PAGE1", "PAGE3" }, rig.Store.Rows.Select(r => r.PlatformAccountId));
        Assert.Equal("PRIVATE-PAGE-3", rig.Protector.Open(rig.Store.Rows[1].AccessToken, TokenOwner.Of(rig.Store.Rows[1]), null).Value!.Reveal());
        Assert.Empty(rig.Choices.Rows);

        var (again, againError, againCode) = await rig.Refused(rig.Routes().Choose(SocialAccountPlatforms.Facebook, new(offered.ChoiceId, ["PAGE2"]), default));
        Assert.Equal((404, StoreFailureCodes.NotFound), (again, againCode));
        Assert.Contains("made already", againError, StringComparison.Ordinal);
        Assert.Equal(2, rig.Store.Rows.Count);
    }

    [Fact]
    public async Task A_choice_past_its_15_minutes_is_gone_and_connects_nothing()
    {
        var rig = new Rig();
        rig.Facebook.Exchange = () => Result<ConnectOffers>.Success(new(
            [Offer(SocialAccountPlatforms.Facebook, "PAGE1", "One"), Offer(SocialAccountPlatforms.Facebook, "PAGE2", "Two")], []));
        var (_, offered) = await rig.Ok<ConnectOutcome>(rig.Routes().Complete(SocialAccountPlatforms.Facebook, new("CODE1", await rig.StartAsync(SocialAccountPlatforms.Facebook)), default));

        rig.Clock.Now = Now + ConnectChoiceSealer.Lifetime;

        var (read, _, readCode) = await rig.Refused(rig.Routes().Choice(offered.ChoiceId!.Value, default));
        var (chose, error, code) = await rig.Refused(rig.Routes().Choose(SocialAccountPlatforms.Facebook, new(offered.ChoiceId, ["PAGE1"]), default));

        Assert.Equal((404, StoreFailureCodes.NotFound), (read, readCode));
        Assert.Equal((404, StoreFailureCodes.NotFound), (chose, code));
        Assert.Contains("lapsed 15 minutes after the sign-in", error, StringComparison.Ordinal);
        Assert.Empty(rig.Choices.Rows);
        Assert.Empty(rig.Store.Rows);
    }

    [Fact]
    public async Task An_offer_that_cannot_be_held_connects_nothing_and_says_so()
    {
        var rig = new Rig();
        rig.Choices.HoldFailure = "GeekRepository could not be reached.";
        rig.Facebook.Exchange = () => Result<ConnectOffers>.Success(new(
            [Offer(SocialAccountPlatforms.Facebook, "PAGE1", "One"), Offer(SocialAccountPlatforms.Facebook, "PAGE2", "Two")], []));

        var (status, error, code) = await rig.Refused(rig.Routes().Complete(SocialAccountPlatforms.Facebook, new("CODE1", await rig.StartAsync(SocialAccountPlatforms.Facebook)), default));

        Assert.Equal((503, StoreFailureCodes.StoreUnavailable), (status, code));
        Assert.Equal(
            "The 2 accounts the sign-in offered could not be kept for you to choose from, so nothing was connected. Connect again. GeekRepository could not be reached.",
            error);
        Assert.Empty(rig.Store.Rows);
    }

    [Fact]
    public async Task A_choice_of_an_account_not_offered_for_another_platform_altered_or_with_nothing_chosen_connects_nothing_and_stays_waiting()
    {
        var rig = new Rig();
        rig.Facebook.Exchange = () => Result<ConnectOffers>.Success(new(
            [Offer(SocialAccountPlatforms.Facebook, "PAGE1", "One"), Offer(SocialAccountPlatforms.Facebook, "PAGE2", "Two")], []));
        var state = await rig.StartAsync(SocialAccountPlatforms.Facebook);
        var (_, offered) = await rig.Ok<ConnectOutcome>(rig.Routes().Complete(SocialAccountPlatforms.Facebook, new("CODE1", state), default));

        foreach (var (platform, request) in new (string, PublishingAccountsController.ChooseRequest)[]
        {
            (SocialAccountPlatforms.Facebook, new(offered.ChoiceId, ["PAGE1", "PAGE7"])),
            (SocialAccountPlatforms.Facebook, new(offered.ChoiceId, [])),
            (SocialAccountPlatforms.Facebook, new(null, ["PAGE1"])),
            (SocialAccountPlatforms.LinkedInOrganization, new(offered.ChoiceId, ["PAGE1"])),
        })
        {
            var (status, _, code) = await rig.Refused(rig.Routes().Choose(platform, request, default));
            Assert.Equal((400, StoreFailureCodes.InvalidRequest), (status, code));
        }

        var held = Assert.Single(rig.Choices.Rows);
        rig.Choices.Rows[0] = held with { SealedOffers = held.SealedOffers[..^4] + "AAAA" };
        var (altered, alteredError, alteredCode) = await rig.Refused(rig.Routes().Choose(SocialAccountPlatforms.Facebook, new(offered.ChoiceId, ["PAGE1"]), default));
        Assert.Equal((400, StoreFailureCodes.InvalidRequest), (altered, alteredCode));
        Assert.Contains("altered", alteredError, StringComparison.Ordinal);

        Assert.Empty(rig.Store.Rows);
        Assert.Single(rig.Choices.Rows);
    }

    [Fact]
    public async Task Another_workspaces_choice_is_not_found_from_this_one()
    {
        var rig = new Rig();
        var sealedOffer = new ConnectChoiceSealer(rig.Settings, rig.Clock)
            .Seal(OtherWorkspace, SocialAccountPlatforms.Facebook, [Offer(SocialAccountPlatforms.Facebook, "PAGE9", "Theirs")]).Value!;
        var theirs = (await rig.Choices.HoldAsync(OtherWorkspace, new(SocialAccountPlatforms.Facebook, sealedOffer.Ticket, sealedOffer.ExpiresAt))).Value!;

        var (read, _, readCode) = await rig.Refused(rig.Routes().Choice(theirs.Id, default));
        var (chose, _, code) = await rig.Refused(rig.Routes().Choose(SocialAccountPlatforms.Facebook, new(theirs.Id, ["PAGE9"]), default));

        Assert.Equal((404, StoreFailureCodes.NotFound), (read, readCode));
        Assert.Equal((404, StoreFailureCodes.NotFound), (chose, code));
        Assert.Empty(rig.Store.Rows);
        Assert.Single(rig.Choices.Rows);
    }

    [Fact]
    public async Task An_altered_state_or_one_from_another_workspace_is_refused_before_the_code_is_traded()
    {
        var rig = new Rig();
        var state = await rig.StartAsync(SocialAccountPlatforms.LinkedInOrganization);
        var theirs = new ConnectStateSigner(rig.Settings, rig.Clock).Issue(OtherWorkspace, SocialAccountPlatforms.LinkedInOrganization, pkce: false).Value!.State;

        var (altered, _, alteredCode) = await rig.Refused(rig.Routes().Complete(SocialAccountPlatforms.LinkedInOrganization, new("CODE1", state + "A"), default));
        var (another, anotherError, anotherCode) = await rig.Refused(rig.Routes().Complete(SocialAccountPlatforms.LinkedInOrganization, new("CODE1", theirs), default));
        var (noCode, _, _) = await rig.Refused(rig.Routes().Complete(SocialAccountPlatforms.LinkedInOrganization, new(" ", state), default));

        Assert.Equal((400, StoreFailureCodes.InvalidRequest), (altered, alteredCode));
        Assert.Equal((403, StoreFailureCodes.Forbidden), (another, anotherCode));
        Assert.Contains("another workspace", anotherError, StringComparison.Ordinal);
        Assert.Equal(400, noCode);
        Assert.Empty(rig.LinkedIn.Exchanges);
    }

    // ----- The callbacks the first GeekSocial app registered -----

    [Theory]
    [InlineData(SocialAccountPlatforms.Facebook)]
    [InlineData(SocialAccountPlatforms.Instagram)]
    public async Task Metas_one_callback_finishes_a_Facebook_or_an_Instagram_connect_as_it_was_started(string platform)
    {
        var rig = new Rig();
        var (started, other) = platform == SocialAccountPlatforms.Facebook ? (rig.Facebook, rig.Instagram) : (rig.Instagram, rig.Facebook);
        started.Exchange = () => Result<ConnectOffers>.Success(new([Offer(platform, "ACCOUNT1", "Geek @ Your Spot")], []));

        var (_, view) = await rig.Ok<PublishingAccountsController.StartView>(rig.Routes().Start(platform, default));
        Assert.Contains($"redirect_uri={Uri.EscapeDataString($"{AppUrl}/connect/meta/callback")}&", view.AuthorizationUrl, StringComparison.Ordinal);
        var state = await rig.StartAsync(platform);

        var (_, answer) = await rig.Ok<CallbackOutcome>(rig.Routes().CompleteAtCallback("meta", new("CODE1", state), default));

        Assert.Equal(platform, answer.Platform);
        Assert.Equal((platform, "ACCOUNT1"), (Assert.Single(answer.Outcome.Connected).Platform, answer.Outcome.Connected[0].PlatformAccountId));
        var exchange = Assert.Single(started.Exchanges);
        Assert.Equal("CODE1", exchange.Code);
        Assert.Equal($"{AppUrl}/connect/meta/callback", exchange.Redirect.AbsoluteUri);
        Assert.Empty(other.Exchanges);
        Assert.Equal(platform, Assert.Single(rig.Store.Rows).Platform);
    }

    [Fact]
    public async Task A_Facebook_login_with_several_Pages_at_Metas_callback_is_held_for_Facebook_and_chosen_there()
    {
        var rig = new Rig();
        rig.Facebook.Exchange = () => Result<ConnectOffers>.Success(new(
            [Offer(SocialAccountPlatforms.Facebook, "PAGE1", "One"), Offer(SocialAccountPlatforms.Facebook, "PAGE2", "Two")], []));
        var state = await rig.StartAsync(SocialAccountPlatforms.Facebook);

        var (_, answer) = await rig.Ok<CallbackOutcome>(rig.Routes().CompleteAtCallback("meta", new("CODE1", state), default));

        Assert.Equal(SocialAccountPlatforms.Facebook, answer.Platform);
        Assert.Empty(answer.Outcome.Connected);
        Assert.Equal(SocialAccountPlatforms.Facebook, Assert.Single(rig.Choices.Rows).Platform);
        var (_, chosen) = await rig.Ok<ConnectOutcome>(rig.Routes().Choose(answer.Platform, new(answer.Outcome.ChoiceId, ["PAGE2"]), default));
        Assert.Equal("PAGE2", Assert.Single(chosen.Connected).PlatformAccountId);
    }

    [Theory]
    [InlineData(SocialAccountPlatforms.LinkedInOrganization, "linkedin")]
    [InlineData(SocialAccountPlatforms.YouTube, "youtube")]
    [InlineData(SocialAccountPlatforms.GoogleBusiness, "youtube")]
    public async Task Each_other_platform_finishes_at_its_own_callback_with_the_address_its_sign_in_was_sent(string platform, string callback)
    {
        var rig = new Rig();
        var connector = platform switch
        {
            SocialAccountPlatforms.YouTube => rig.YouTube,
            SocialAccountPlatforms.GoogleBusiness => rig.GoogleBusiness,
            _ => rig.LinkedIn,
        };
        connector.Exchange = () => Result<ConnectOffers>.Success(new([Offer(platform, "ACCOUNT1", "Geek @ Your Spot")], []));
        var (_, view) = await rig.Ok<PublishingAccountsController.StartView>(rig.Routes().Start(platform, default));
        var query = new Uri(view.AuthorizationUrl).Query.TrimStart('?').Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

        var (_, answer) = await rig.Ok<CallbackOutcome>(rig.Routes().CompleteAtCallback(callback, new("CODE1", query["state"]), default));

        Assert.Equal(platform, answer.Platform);
        Assert.Equal($"{AppUrl}/connect/{callback}/callback", query["redirect_uri"]);
        var exchange = Assert.Single(connector.Exchanges);
        Assert.Equal(query["redirect_uri"], exchange.Redirect.AbsoluteUri);
        if (connector.UsesPkce)
            Assert.Equal(query["challenge"], ConnectStateSigner.ChallengeOf(exchange.Verifier!));
    }

    [Theory]
    [InlineData(SocialAccountPlatforms.YouTube)]
    [InlineData(SocialAccountPlatforms.GoogleBusiness)]
    public async Task Googles_one_registered_callback_finishes_a_YouTube_or_a_Google_Business_Profile_connect_as_it_was_started(string platform)
    {
        var rig = new Rig();
        var (started, other) = platform == SocialAccountPlatforms.YouTube ? (rig.YouTube, rig.GoogleBusiness) : (rig.GoogleBusiness, rig.YouTube);
        started.Exchange = () => Result<ConnectOffers>.Success(new(
            [Offer(platform, "accounts/1/locations/2", "Geek @ Your Spot (Miami)"), Offer(platform, "accounts/1/locations/3", "Geek @ Your Spot (Fort Lauderdale)")], []));
        var state = await rig.StartAsync(platform);

        var (_, answer) = await rig.Ok<CallbackOutcome>(rig.Routes().CompleteAtCallback("youtube", new("CODE1", state), default));

        Assert.Equal(platform, answer.Platform);
        Assert.Equal($"{AppUrl}/connect/youtube/callback", Assert.Single(started.Exchanges).Redirect.AbsoluteUri);
        Assert.Empty(other.Exchanges);
        Assert.Equal(platform, Assert.Single(rig.Choices.Rows).Platform);
        var (_, chosen) = await rig.Ok<ConnectOutcome>(rig.Routes().Choose(answer.Platform, new(answer.Outcome.ChoiceId, ["accounts/1/locations/3"]), default));
        Assert.Equal((platform, "accounts/1/locations/3"), (Assert.Single(chosen.Connected).Platform, chosen.Connected[0].PlatformAccountId));
    }

    [Fact]
    public async Task A_callback_finishes_only_a_platform_that_returns_to_it_from_a_state_GeekAPI_signed_for_this_workspace()
    {
        var rig = new Rig();
        var linkedIn = await rig.StartAsync(SocialAccountPlatforms.LinkedInOrganization);
        var facebook = await rig.StartAsync(SocialAccountPlatforms.Facebook);
        var theirs = new ConnectStateSigner(rig.Settings, rig.Clock).Issue(OtherWorkspace, SocialAccountPlatforms.Facebook, pkce: false).Value!.State;

        var (wrongCallback, wrongError, wrongCode) = await rig.Refused(rig.Routes().CompleteAtCallback("meta", new("CODE1", linkedIn), default));
        Assert.Equal((400, StoreFailureCodes.InvalidRequest), (wrongCallback, wrongCode));
        Assert.Contains("started for linkedin_organization", wrongError, StringComparison.Ordinal);

        var (metaElsewhere, _, _) = await rig.Refused(rig.Routes().CompleteAtCallback("linkedin", new("CODE1", facebook), default));
        Assert.Equal(400, metaElsewhere);

        var (unknown, unknownError, unknownCode) = await rig.Refused(rig.Routes().CompleteAtCallback("facebook", new("CODE1", facebook), default));
        Assert.Equal((400, StoreFailureCodes.InvalidRequest), (unknown, unknownCode));
        Assert.Contains("meta", unknownError, StringComparison.Ordinal);

        var (altered, alteredError, _) = await rig.Refused(rig.Routes().CompleteAtCallback("meta", new("CODE1", facebook + "A"), default));
        Assert.Equal(400, altered);
        Assert.Contains("not one GeekAPI started", alteredError, StringComparison.Ordinal);

        var (another, anotherError, anotherCode) = await rig.Refused(rig.Routes().CompleteAtCallback("meta", new("CODE1", theirs), default));
        Assert.Equal((403, StoreFailureCodes.Forbidden), (another, anotherCode));
        Assert.Contains("another workspace", anotherError, StringComparison.Ordinal);

        var (noCode, _, _) = await rig.Refused(rig.Routes().CompleteAtCallback("meta", new(" ", facebook), default));
        Assert.Equal(400, noCode);
        var (noBody, _, _) = await rig.Refused(rig.Routes().CompleteAtCallback("meta", null, default));
        Assert.Equal(400, noBody);

        Assert.Empty(rig.Facebook.Exchanges);
        Assert.Empty(rig.Instagram.Exchanges);
        Assert.Empty(rig.LinkedIn.Exchanges);
        Assert.Empty(rig.Store.Rows);
    }

    [Theory]
    [InlineData(SocialFailureCodes.PlatformRejected, 502)]
    [InlineData(SocialFailureCodes.PlatformUnavailable, 502)]
    [InlineData(SocialFailureCodes.TokenInvalid, 502)]
    [InlineData(SocialFailureCodes.Forbidden, 403)]
    [InlineData(SocialFailureCodes.RateLimited, 429)]
    [InlineData(SocialFailureCodes.InvalidRequest, 400)]
    public async Task A_platforms_refusal_is_passed_through_with_its_words_and_code(string code, int status)
    {
        var rig = new Rig();
        rig.LinkedIn.Exchange = () => Result<ConnectOffers>.Failure("LinkedIn did not accept the sign-in. LinkedIn refused the call (HTTP 400, invalid_request).", code);
        var state = await rig.StartAsync(SocialAccountPlatforms.LinkedInOrganization);

        var refused = await rig.Refused(rig.Routes().Complete(SocialAccountPlatforms.LinkedInOrganization, new("CODE1", state), default));

        Assert.Equal((status, code), (refused.Status, refused.Code));
        Assert.Equal("LinkedIn did not accept the sign-in. LinkedIn refused the call (HTTP 400, invalid_request).", refused.Error);
        Assert.Empty(rig.Store.Rows);
    }

    [Fact]
    public async Task An_account_another_workspace_holds_is_a_conflict_passed_through()
    {
        var rig = new Rig();
        await rig.Store.ConnectAsync(OtherWorkspace, new(SocialAccountPlatforms.YouTube, "UC111", "Theirs", "sealed", null, null, null));
        rig.YouTube.Exchange = () => Result<ConnectOffers>.Success(new([Offer(SocialAccountPlatforms.YouTube, "UC111", "Theirs")], []));
        var state = await rig.StartAsync(SocialAccountPlatforms.YouTube);

        var (status, error, code) = await rig.Refused(rig.Routes().Complete(SocialAccountPlatforms.YouTube, new("CODE1", state), default));

        Assert.Equal((409, StoreFailureCodes.Conflict), (status, code));
        Assert.Contains("another workspace", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_choice_stopped_partway_says_which_account_was_refused_how_many_were_connected_and_how_many_were_not_tried()
    {
        var rig = new Rig();
        await rig.Store.ConnectAsync(OtherWorkspace, new(SocialAccountPlatforms.Facebook, "PAGE2", "Theirs", "sealed", null, null, null));
        rig.Facebook.Exchange = () => Result<ConnectOffers>.Success(new(
            [Offer(SocialAccountPlatforms.Facebook, "PAGE1", "One"), Offer(SocialAccountPlatforms.Facebook, "PAGE2", "Two"), Offer(SocialAccountPlatforms.Facebook, "PAGE3", "Three")], []));
        var state = await rig.StartAsync(SocialAccountPlatforms.Facebook);
        var (_, offered) = await rig.Ok<ConnectOutcome>(rig.Routes().Complete(SocialAccountPlatforms.Facebook, new("CODE1", state), default));

        var (status, error, _) = await rig.Refused(rig.Routes().Choose(SocialAccountPlatforms.Facebook, new(offered.ChoiceId, ["PAGE1", "PAGE2", "PAGE3"]), default));

        Assert.Equal(409, status);
        Assert.Contains("\"Two\" was not connected; 1 account(s) were connected before it and 1 after it were not tried.", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task No_answer_ever_carries_a_token()
    {
        var rig = new Rig();
        rig.Facebook.Exchange = () => Result<ConnectOffers>.Success(new(
            [Offer(SocialAccountPlatforms.Facebook, "PAGE1", "One", "PRIVATE-PAGE-1"), Offer(SocialAccountPlatforms.Facebook, "PAGE2", "Two", "PRIVATE-PAGE-2", "PRIVATE-REFRESH")], []));
        rig.YouTube.Exchange = () => Result<ConnectOffers>.Success(new([Offer(SocialAccountPlatforms.YouTube, "UC1", "Channel", "PRIVATE-YT", "PRIVATE-YT-REFRESH")], []));

        var (_, offered) = await rig.Ok<ConnectOutcome>(rig.Routes().Complete(SocialAccountPlatforms.Facebook, new("CODE1", await rig.StartAsync(SocialAccountPlatforms.Facebook)), default));
        var sealedOffers = Assert.Single(rig.Choices.Rows).SealedOffers;
        await rig.Ok<ConnectChoiceOffer>(rig.Routes().Choice(offered.ChoiceId!.Value, default));
        await rig.Ok<ConnectOutcome>(rig.Routes().Choose(SocialAccountPlatforms.Facebook, new(offered.ChoiceId, ["PAGE1", "PAGE2"]), default));
        await rig.Ok<ConnectOutcome>(rig.Routes().Complete(SocialAccountPlatforms.YouTube, new("CODE2", await rig.StartAsync(SocialAccountPlatforms.YouTube)), default));
        await rig.Ok<PublishingAccountsController.AccountsView>(rig.Routes().List(default));
        await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(rig.Store.Rows.Single(r => r.Platform == SocialAccountPlatforms.YouTube).Id, default));

        var json = JsonSerializer.Serialize(rig.Answers, GeekApiJsonOptions.ForBinding());
        Assert.DoesNotContain("PRIVATE", json, StringComparison.Ordinal);
        Assert.DoesNotContain(sealedOffers, json, StringComparison.Ordinal);
        Assert.Contains("choiceId", json, StringComparison.Ordinal);
        Assert.Contains("accessExpiresAt", json, StringComparison.Ordinal);
        Assert.DoesNotContain(rig.Store.Rows, row => json.Contains(row.AccessToken, StringComparison.Ordinal));
    }

    // ----- The demo account -----

    [Fact]
    public async Task The_demo_workspace_adds_a_demo_connection_with_no_sign_in_and_it_is_listed_as_one()
    {
        var rig = new Rig { Demo = true };
        rig.Store.DemoWorkspaces.Add(Workspace);

        var (_, account) = await rig.Ok<GeekApplication.Models.Publishing.SocialAccount>(
            rig.Routes().ConnectDemo(SocialAccountPlatforms.Facebook, new("  Juniper Ledger "), default));

        Assert.True(account.Demo);
        Assert.Equal((SocialAccountPlatforms.Facebook, "Juniper Ledger", false, SocialAccountStatuses.Connected), (account.Platform, account.DisplayName, account.CanRenew, account.Status));
        Assert.Matches("^demo-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$", account.PlatformAccountId);
        Assert.Null(account.AccessExpiresAt);
        Assert.Null(account.RefreshExpiresAt);
        var row = Assert.Single(rig.Store.Rows);
        Assert.Null(row.AccessToken);
        Assert.Null(row.RefreshToken);

        var json = JsonSerializer.SerializeToElement(account, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(json.GetProperty("demo").GetBoolean());
        var (_, listed) = await rig.Ok<PublishingAccountsController.AccountsView>(rig.Routes().List(default));
        Assert.True(Assert.Single(listed.Accounts).Demo);
    }

    [Fact]
    public async Task Any_workspace_but_the_demos_is_refused_a_demo_connection_and_nothing_is_stored()
    {
        var rig = new Rig();

        var (status, error, code) = await rig.Refused(rig.Routes().ConnectDemo(SocialAccountPlatforms.Facebook, new("Juniper Ledger"), default));

        Assert.Equal((403, StoreFailureCodes.Forbidden), (status, code));
        Assert.Contains("demo account's workspace only", error, StringComparison.Ordinal);
        Assert.Empty(rig.Store.Rows);
        Assert.Empty(rig.Store.Calls);
    }

    [Theory]
    [InlineData("linkedin", "Juniper Ledger")]
    [InlineData(SocialAccountPlatforms.Facebook, " ")]
    [InlineData(SocialAccountPlatforms.Facebook, null)]
    public async Task A_demo_connection_names_a_network_geek_social_connects_and_a_name(string platform, string? name)
    {
        var rig = new Rig { Demo = true };
        rig.Store.DemoWorkspaces.Add(Workspace);

        var (status, _, code) = await rig.Refused(rig.Routes().ConnectDemo(platform, new(name), default));

        Assert.Equal((400, StoreFailureCodes.InvalidRequest), (status, code));
        Assert.Empty(rig.Store.Rows);
    }

    [Fact]
    public async Task The_demo_workspace_is_refused_every_real_connect_so_it_never_holds_a_real_account()
    {
        var rig = new Rig { Demo = true };
        var routes = rig.Routes();

        foreach (var call in new Func<Task<IActionResult>>[]
        {
            () => routes.Start(SocialAccountPlatforms.YouTube, default),
            () => routes.Complete(SocialAccountPlatforms.YouTube, new("CODE", "STATE"), default),
            () => routes.CompleteAtCallback("youtube", new("CODE", "STATE"), default),
            () => routes.Choose(SocialAccountPlatforms.YouTube, new(Guid.NewGuid(), ["UC1"]), default),
        })
        {
            var (status, error, code) = await rig.Refused(call());
            Assert.Equal((403, StoreFailureCodes.Forbidden), (status, code));
            Assert.Contains("demo connections only", error, StringComparison.Ordinal);
        }

        Assert.Empty(rig.Store.Rows);
        Assert.Empty(rig.Choices.Rows);
    }

    [Fact]
    public async Task A_demo_connections_disconnect_opens_no_sign_in_asks_no_platform_and_says_there_was_nothing_to_withdraw()
    {
        var rig = new Rig { Demo = true };
        rig.Store.DemoWorkspaces.Add(Workspace);
        var (_, account) = await rig.Ok<GeekApplication.Models.Publishing.SocialAccount>(
            rig.Routes().ConnectDemo(SocialAccountPlatforms.YouTube, new("Juniper Ledger"), default));
        rig.Store.Calls.Clear();

        var (_, outcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(account.Id, default));

        Assert.Null(outcome.AccessRevoked);
        Assert.Null(outcome.AccessNote);
        Assert.Empty(rig.YouTube.Revoked);
        // The row is read for its name and platform, and holds no token to open; no other account is read for a shared sign-in.
        Assert.Equal(new[] { $"tokens {account.Id}", $"disconnect {account.Id}" }, rig.Store.Calls);
        Assert.Empty(rig.Store.Rows);
    }

    // ----- Disconnecting -----

    private static async Task<SocialAccountTokens> ConnectedAsync(Rig rig, string platform, string id, string refresh = "PRIVATE-REFRESH")
    {
        var owner = new TokenOwner(Workspace, platform, id);
        var connected = await rig.Store.ConnectAsync(Workspace, new(platform, id, $"Account {id}",
            rig.Protector.Seal(new SocialToken("PRIVATE-ACCESS"), owner).Value!, rig.Protector.Seal(new SocialToken(refresh), owner).Value!, Now.AddHours(1), null));
        return rig.Store.Rows.Single(r => r.Id == connected.Value!.Id);
    }

    [Fact]
    public async Task A_disconnect_reads_the_tokens_then_deletes_then_revokes_at_Google_and_answers_and_announces_the_posts_moved_back_to_draft()
    {
        var rig = new Rig();
        var account = await ConnectedAsync(rig, SocialAccountPlatforms.YouTube, "UC111");
        var post = Guid.NewGuid();
        var clip = Guid.NewGuid();
        rig.Store.Unscheduled[account.Id] = [post];
        rig.Store.UnscheduledMedia[account.Id] = [clip];
        rig.Store.Calls.Clear();

        var (_, outcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(account.Id, default));

        Assert.Equal(new[] { post }, outcome.RemovedPostIds);
        // The deleted post's file is put to the staging rule.
        Assert.Equal(new[] { clip }, outcome.RemovedMediaIds);
        Assert.Equal([(Workspace, clip)], rig.Staging.Asked);
        Assert.Equal(new[] { post }, rig.Forgotten);
        Assert.Equal([post], rig.Heard.Removed);
        Assert.Empty(rig.Heard.Posts);
        Assert.True(outcome.AccessRevoked);
        Assert.Null(outcome.AccessNote);
        Assert.Equal(new[] { $"tokens {account.Id}", $"disconnect {account.Id}", "list" }, rig.Store.Calls);
        Assert.Equal(new[] { "PRIVATE-REFRESH" }, rig.YouTube.Revoked);
        Assert.Empty(rig.Store.Rows);
    }

    [Fact]
    public async Task A_disconnect_refused_while_a_post_is_being_sent_revokes_nothing()
    {
        var rig = new Rig();
        var account = await ConnectedAsync(rig, SocialAccountPlatforms.YouTube, "UC111");
        rig.Store.DisconnectConflict = "A post is being sent through this account. Disconnect it when the send has finished.";

        var (status, error, code) = await rig.Refused(rig.Routes().Disconnect(account.Id, default));

        Assert.Equal((409, StoreFailureCodes.Conflict), (status, code));
        Assert.Contains("being sent", error, StringComparison.Ordinal);
        Assert.Empty(rig.YouTube.Revoked);
        Assert.Empty(rig.Staging.Asked);
        Assert.Empty(rig.Heard.Posts);
        Assert.Single(rig.Store.Rows);
    }

    [Fact]
    public async Task A_revoke_Google_refuses_is_reported_so_the_screen_can_say_the_platform_was_not_told()
    {
        var rig = new Rig();
        rig.YouTube.RevokeAnswer = Result<bool>.Failure("Google did not confirm Geek-Social-v2's access was withdrawn. Google could not be reached.", SocialFailureCodes.PlatformUnavailable);
        var account = await ConnectedAsync(rig, SocialAccountPlatforms.YouTube, "UC111");

        var (_, outcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(account.Id, default));

        Assert.False(outcome.AccessRevoked);
        Assert.Contains("Google could not be reached", outcome.AccessNote, StringComparison.Ordinal);
        Assert.Empty(rig.Store.Rows);
    }

    [Fact]
    public async Task A_platform_with_nothing_to_withdraw_answers_no_revoke_and_an_account_to_connect_again_is_not_revoked()
    {
        var rig = new Rig();
        var page = await ConnectedAsync(rig, SocialAccountPlatforms.Facebook, "PAGE1");
        var channel = await ConnectedAsync(rig, SocialAccountPlatforms.YouTube, "UC111");
        await rig.Store.MarkNeedsReconnectAsync(channel.Id, new("Google refused the call (HTTP 400, invalid_grant)."));

        var (_, pageOutcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(page.Id, default));
        var (_, channelOutcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(channel.Id, default));

        Assert.Null(pageOutcome.AccessRevoked);
        Assert.False(channelOutcome.AccessRevoked);
        Assert.Contains("own settings", channelOutcome.AccessNote, StringComparison.Ordinal);
        Assert.Empty(rig.YouTube.Revoked);
    }

    [Theory]
    [InlineData(SocialAccountPlatforms.YouTube, "UC111", SocialAccountPlatforms.GoogleBusiness, "accounts/1/locations/2")]
    [InlineData(SocialAccountPlatforms.GoogleBusiness, "accounts/1/locations/2", SocialAccountPlatforms.YouTube, "UC111")]
    public async Task A_Google_account_is_not_revoked_while_the_other_kind_signs_in_through_the_same_Google_app(
        string platform, string id, string otherPlatform, string otherId)
    {
        var rig = new Rig();
        var account = await ConnectedAsync(rig, platform, id, "PRIVATE-ONE");
        await ConnectedAsync(rig, otherPlatform, otherId, "PRIVATE-TWO");

        var (_, outcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(account.Id, default));

        Assert.False(outcome.AccessRevoked);
        Assert.Contains($"Account {otherId} signs in through the same Google app", outcome.AccessNote, StringComparison.Ordinal);
        Assert.Empty(rig.YouTube.Revoked);
        Assert.Empty(rig.GoogleBusiness.Revoked);
        Assert.Equal(otherPlatform, Assert.Single(rig.Store.Rows).Platform);
    }

    [Fact]
    public async Task A_Google_Business_Profile_location_alone_is_revoked_at_Google_on_disconnect()
    {
        var rig = new Rig();
        var location = await ConnectedAsync(rig, SocialAccountPlatforms.GoogleBusiness, "accounts/1/locations/2");

        var (_, outcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(location.Id, default));

        Assert.True(outcome.AccessRevoked);
        Assert.Equal(new[] { "PRIVATE-REFRESH" }, rig.GoogleBusiness.Revoked);
    }

    [Fact]
    public async Task A_channel_whose_sign_in_another_connected_channel_shares_keeps_its_access_and_names_that_channel()
    {
        var rig = new Rig();
        var main = await ConnectedAsync(rig, SocialAccountPlatforms.YouTube, "UC111", "PRIVATE-SHARED");
        await ConnectedAsync(rig, SocialAccountPlatforms.YouTube, "UC222", "PRIVATE-SHARED");

        var (_, outcome) = await rig.Ok<DisconnectOutcome>(rig.Routes().Disconnect(main.Id, default));

        Assert.False(outcome.AccessRevoked);
        Assert.Contains("Account UC222 uses the same sign-in", outcome.AccessNote, StringComparison.Ordinal);
        Assert.Empty(rig.YouTube.Revoked);
    }

    [Fact]
    public async Task Another_workspaces_account_is_not_found_and_nothing_is_deleted_or_revoked()
    {
        var rig = new Rig();
        await rig.Store.ConnectAsync(OtherWorkspace, new(SocialAccountPlatforms.YouTube, "UC999", "Theirs", "sealed", null, null, null));

        var (status, _, code) = await rig.Refused(rig.Routes().Disconnect(rig.Store.Rows[0].Id, default));

        Assert.Equal((404, StoreFailureCodes.NotFound), (status, code));
        Assert.Single(rig.Store.Rows);
        Assert.Empty(rig.YouTube.Revoked);
    }

    [Fact]
    public async Task The_list_shows_each_account_with_its_expiry_and_whether_it_renews_and_never_another_workspaces()
    {
        var rig = new Rig();
        await ConnectedAsync(rig, SocialAccountPlatforms.LinkedInOrganization, "111");
        await rig.Store.ConnectAsync(OtherWorkspace, new(SocialAccountPlatforms.YouTube, "UC999", "Theirs", "sealed", null, null, null));

        var (_, listed) = await rig.Ok<PublishingAccountsController.AccountsView>(rig.Routes().List(default));

        var account = Assert.Single(listed.Accounts);
        Assert.Equal(("111", true, Now.AddHours(1)), (account.PlatformAccountId, account.CanRenew, account.AccessExpiresAt));
        Assert.Equal(SocialAccountStatuses.Connected, account.Status);
        Assert.Equal(SocialAccountPlatforms.All, listed.Platforms.Select(p => p.Platform));
    }

    [Fact]
    public void Every_account_route_needs_the_manage_policy()
    {
        var authorize = typeof(PublishingAccountsController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .Single();

        Assert.Equal(GeekAPI.Auth.PublishingAuthConstants.ManagePolicy, authorize.Policy);
        Assert.DoesNotContain(typeof(PublishingAccountsController).GetMethods(),
            m => m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute), false).Length > 0);
    }

    // ----- Registration -----

    private static ServiceProvider Registered(Func<string, string?> environment)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient<MetaGraphClient>(client => client.BaseAddress = new Uri("https://graph.facebook.com/"));
        services.AddHttpClient<LinkedInClient>(client => client.BaseAddress = new Uri("https://api.linkedin.com/"));
        services.AddHttpClient<YouTubeClient>(client => client.BaseAddress = new Uri("https://www.googleapis.com/"));
        services.AddScoped<ISocialAccountStore>(_ => new AccountStore(TimeProvider.System));
        services.AddScoped<IConnectChoiceStore>(_ => new ChoiceStore(TimeProvider.System));
        PublishingAccountsRegistration.AddPublishingAccounts(services, environment);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    [Fact]
    public void Every_platform_is_registered_with_one_connector_and_renewal_where_its_tokens_expire_and_revoking_at_Google_only()
    {
        using var provider = Registered(Env(Everything()));
        using var scope = provider.CreateScope();

        var connectors = scope.ServiceProvider.GetRequiredService<PlatformConnectors>();
        Assert.Equal(SocialAccountPlatforms.All.OrderBy(p => p, StringComparer.Ordinal), connectors.All.Select(c => c.Platform).OrderBy(p => p, StringComparer.Ordinal));
        Assert.All(SocialAccountPlatforms.All, platform => Assert.Null(connectors.For(platform)!.Missing()));
        Assert.Equal(
            new[] { SocialAccountPlatforms.GoogleBusiness, SocialAccountPlatforms.InstagramDirect, SocialAccountPlatforms.LinkedInMember, SocialAccountPlatforms.LinkedInOrganization, SocialAccountPlatforms.Threads, SocialAccountPlatforms.YouTube },
            SocialAccountPlatforms.All.Where(p => connectors.RenewerFor(p) is not null).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal(
            new[] { SocialAccountPlatforms.GoogleBusiness, SocialAccountPlatforms.YouTube },
            SocialAccountPlatforms.All.Where(p => connectors.RevokerFor(p) is not null).OrderBy(p => p, StringComparer.Ordinal));
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AccountConnectService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AccountTokenProvider>());
        Assert.Same(provider.GetRequiredService<AccountRenewalLocks>(), provider.GetRequiredService<AccountRenewalLocks>());
    }

    [Fact]
    public void Unset_the_registration_still_starts_and_every_platform_answers_not_configured()
    {
        using var provider = Registered(_ => null);
        using var scope = provider.CreateScope();

        var connect = scope.ServiceProvider.GetRequiredService<AccountConnectService>();
        Assert.All(SocialAccountPlatforms.All, platform => Assert.Equal(StoreFailureCodes.NotConfigured, connect.Unavailable(platform)!.Value.Code));
    }

    [Fact]
    public void Half_set_the_registration_stops_the_start()
    {
        Assert.Throws<InvalidOperationException>(() => Registered(Env([.. Everything(), (PublishingPlatformSettings.StateKeyVariable, null)])));
    }

    [Fact]
    public void Only_the_platforms_own_codes_and_GeekAPIs_map_to_statuses_and_a_code_nobody_named_is_503()
    {
        Assert.Equal(502, PublishingAccountsController.StatusFor(SocialFailureCodes.OutcomeUnknown));
        Assert.Equal(503, PublishingAccountsController.StatusFor(SocialFailureCodes.EncryptionUnavailable));
        Assert.Equal(503, PublishingAccountsController.StatusFor("something_new"));
        Assert.Equal(409, PublishingAccountsController.StatusFor(StoreFailureCodes.Conflict));
    }

    [Fact]
    public void YouTubes_scope_is_GeekSocials_proven_one()
    {
        Assert.Equal("https://www.googleapis.com/auth/youtube.force-ssl", YouTubeOptions.Scope);
    }
}
