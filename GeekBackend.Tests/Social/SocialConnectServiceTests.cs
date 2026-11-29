using System.Security.Cryptography;
using GeekAPI.Services.Social;
using GeekAPI.Services.Social.Connector;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GeekBackend.Tests.Social;

/// <summary>
/// The connect flow: a state only the user who started it can finish, for the same address, within its
/// lifetime; each granted account stored with its token encrypted, audited and announced; a webhook
/// subscription that fails is shown with the account and logged, not hidden.
/// </summary>
public class SocialConnectServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 11, 18, 0, 0, TimeSpan.Zero);
    private static readonly Uri Redirect = new("https://geek-social.geekatyourspot.com/connect/meta/callback");
    private static readonly Uri Webhook = new("https://api.geekatyourspot.com/api/social/webhooks/meta");

    private sealed class FakeConnector : ISocialAccountConnector, ISocialBusinessConnector
    {
        /// <summary>What the platform lists under the business. Unset, it lists one ad account, one pixel and one catalog.</summary>
        public Func<string, SocialToken, Result<BusinessAssetListing>> OnListAssets { get; set; } = (_, _) =>
            Result<BusinessAssetListing>.Success(new BusinessAssetListing
            {
                Assets =
                {
                    new BusinessAssetEntry { Kind = BusinessAssetKinds.AdAccount, PlatformAssetId = "act_1", DisplayName = "Main ads", Relation = BusinessAssetRelations.Owned },
                    new BusinessAssetEntry { Kind = BusinessAssetKinds.Pixel, PlatformAssetId = "px_1", DisplayName = "Site pixel", Relation = BusinessAssetRelations.Owned },
                    new BusinessAssetEntry { Kind = BusinessAssetKinds.Catalog, PlatformAssetId = "cat_1", DisplayName = "Shop", Relation = BusinessAssetRelations.Client },
                },
            });

        public SocialToken? ListedWith { get; private set; }

        public Task<Result<BusinessAssetListing>> ListBusinessAssetsAsync(string businessId, SocialToken token, CancellationToken ct = default)
        {
            ListedWith = token;
            return Task.FromResult(OnListAssets(businessId, token));
        }

        public Task<Result<SocialToken>> RefreshBusinessTokenAsync(SocialToken token, CancellationToken ct = default) =>
            throw new InvalidOperationException("Not used.");

        public Func<Result<SocialWebhookSubscription>> OnSubscribe { get; set; } =
            () => Result<SocialWebhookSubscription>.Success(new SocialWebhookSubscription { Active = true, Fields = new List<string> { "feed" } });

        public string? LastState { get; private set; }
        public int Exchanges { get; private set; }

        /// <summary>When set, the login this returns instead of the one-Page default.</summary>
        public Func<SocialConnection>? Login { get; set; }

        /// <summary>When set, the login is a business login: the id and the token that reaches it.</summary>
        public string? BusinessId { get; set; }
        public SocialToken? BusinessToken { get; set; }

        public string Platform => SocialPlatforms.Facebook;

        public Result<Uri> BuildAuthorizationUrl(string state, Uri redirectUri)
        {
            LastState = state;
            return Result<Uri>.Success(new Uri($"https://www.facebook.test/dialog?state={Uri.EscapeDataString(state)}"));
        }

        public Task<Result<SocialConnection>> ExchangeAuthorizationCodeAsync(string code, Uri redirectUri, CancellationToken ct = default)
        {
            Exchanges++;
            if (Login is not null)
                return Task.FromResult(Result<SocialConnection>.Success(Login()));

            return Task.FromResult(Result<SocialConnection>.Success(new SocialConnection
            {
                BusinessId = BusinessId,
                BusinessToken = BusinessToken,
                Accounts =
                {
                    new SocialConnectedAccount
                    {
                        Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1", DisplayName = "Geek @ Your Spot",
                        Token = new SocialToken("PRIVATE-PAGE-TOKEN"),
                    },
                },
            }));
        }

        public Task<Result<SocialToken>> RefreshTokenAsync(SocialToken token, CancellationToken ct = default) =>
            throw new InvalidOperationException("Not used.");

        public Task<Result<SocialTokenStatus>> GetTokenStatusAsync(SocialToken token, CancellationToken ct = default) =>
            throw new InvalidOperationException("Not used.");

        public Task<Result<SocialWebhookSubscription>> EnsureWebhookSubscriptionAsync(SocialAccount account, SocialToken token, Uri callbackUrl, CancellationToken ct = default) =>
            Task.FromResult(OnSubscribe());
    }

    private sealed class Rig
    {
        public required SocialConnectService Service { get; init; }
        public required FakeConnector Connector { get; init; }
        public required FakeSocialStore Store { get; init; }
        public required FakeRealtime Realtime { get; init; }
        public required RecordingLog<SocialConnectService> Log { get; init; }
        public List<ConnectSocialAccountCommand> Connected { get; } = new();
        public List<string> Order { get; } = new();
    }

    private static Rig Build(TimeProvider? clock = null)
    {
        var connector = new FakeConnector();
        var store = new FakeSocialStore { OnRecordAudit = a => Result<ActionAudit>.Success(a) };
        var services = new ServiceCollection()
            .AddKeyedSingleton<ISocialAccountConnector>(SocialPlatforms.Facebook, connector)
            .AddKeyedSingleton<ISocialBusinessConnector>(SocialPlatforms.Facebook, connector)
            .BuildServiceProvider();
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var protector = new SocialCredentialProtector(() => key);
        var realtime = new FakeRealtime();
        var log = new RecordingLog<SocialConnectService>();
        var time = clock ?? new MetaEngagementReaderTests.FixedClock(Now);
        var rig = new Rig
        {
            Service = new SocialConnectService(services, store, protector,
                new EphemeralDataProtectionProvider(), realtime,
                new SocialBusinessService(store, protector, services, time, new RecordingLog<SocialBusinessService>()), time, log),
            Connector = connector,
            Store = store,
            Realtime = realtime,
            Log = log,
        };
        store.OnConnectBusiness = command =>
        {
            rig.Order.Add("business");
            return Result<BusinessConnection>.Success(new BusinessConnection
            {
                Id = Guid.NewGuid(), Platform = command.Platform, BusinessId = command.BusinessId,
                Status = SocialAccountStatuses.Connected, TokenExpiresAt = command.Token.ExpiresAt,
            });
        };
        store.OnReplaceBusinessAssets = (businessId, command) =>
        {
            rig.Order.Add("assets");
            return Result<IReadOnlyList<BusinessAsset>>.Success(command.Assets.Select(entry => new BusinessAsset
            {
                Id = Guid.NewGuid(), BusinessConnectionId = businessId, Kind = entry.Kind, PlatformAssetId = entry.PlatformAssetId,
                DisplayName = entry.DisplayName, Relation = entry.Relation, ListedAt = command.ListedAt,
            }).ToList());
        };
        store.OnConnectAccount = command =>
        {
            rig.Order.Add("account");
            rig.Connected.Add(command);
            return Result<SocialAccount>.Success(new SocialAccount
            {
                Id = Guid.NewGuid(), Platform = command.Platform, PlatformAccountId = command.PlatformAccountId,
                DisplayName = command.DisplayName, Status = SocialAccountStatuses.Connected,
            });
        };
        return rig;
    }

    private static string StartedState(Rig rig, string user = "user-1")
    {
        var started = rig.Service.Start(SocialPlatforms.Facebook, user, Redirect);
        Assert.True(started.IsSuccess, started.Error);
        return rig.Connector.LastState!;
    }

    [Fact]
    public async Task A_finished_connection_stores_each_account_with_its_token_encrypted_audits_it_and_subscribes_it()
    {
        var rig = Build();
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        var account = Assert.Single(result.Value!.Accounts);
        Assert.True(Assert.Single(result.Value.Subscriptions).Active);

        var stored = Assert.Single(rig.Connected);
        Assert.Equal("PAGE1", stored.PlatformAccountId);
        Assert.Equal(Now.UtcDateTime, stored.ConnectedAt);
        Assert.NotEmpty(stored.Token.Cipher);
        Assert.DoesNotContain("PRIVATE-PAGE-TOKEN", System.Text.Encoding.UTF8.GetString(stored.Token.Cipher), StringComparison.Ordinal);

        Assert.Equal(new[] { ActionKinds.Connect, ActionKinds.SubscribeWebhook }, rig.Store.Audits.Select(a => a.Action));
        Assert.All(rig.Store.Audits, a => Assert.Equal("user-1", a.ActorUserId));
        Assert.Contains(("accountChanged", account.Id, account.Id, SocialAccountStatuses.Connected), rig.Realtime.Sent);
        Assert.DoesNotContain(rig.Log.Messages, m => m.Contains("PRIVATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_instagram_account_the_login_carries_is_stored_audited_under_instagram_and_its_notices_are_returned()
    {
        var rig = Build();
        rig.Connector.Login = () => new SocialConnection
        {
            Accounts =
            {
                new SocialConnectedAccount { Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1", DisplayName = "Geek @ Your Spot", Token = new SocialToken("PRIVATE-PAGE-TOKEN") },
                new SocialConnectedAccount { Platform = SocialPlatforms.Instagram, PlatformAccountId = "IG1", DisplayName = "geekatyourspot", Token = new SocialToken("PRIVATE-PAGE-TOKEN") },
            },
            Notices = { "The Instagram account linked to the Page Other could not be read, so it was not connected." },
        };
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { SocialPlatforms.Facebook, SocialPlatforms.Instagram }, result.Value!.Accounts.Select(a => a.Platform));
        Assert.Equal(new[] { SocialPlatforms.Facebook, SocialPlatforms.Instagram }, rig.Connected.Select(c => c.Platform));
        Assert.Equal(
            new[] { SocialPlatforms.Facebook, SocialPlatforms.Facebook, SocialPlatforms.Instagram, SocialPlatforms.Instagram },
            rig.Store.Audits.Select(a => a.Platform));
        Assert.Equal(2, result.Value.Subscriptions.Count);
        Assert.Equal("The Instagram account linked to the Page Other could not be read, so it was not connected.", Assert.Single(result.Value.Notices));
    }

    [Fact]
    public async Task A_login_with_nothing_left_out_returns_no_notices()
    {
        var rig = Build();
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.Empty(result.Value!.Notices);
    }

    [Fact]
    public async Task A_state_started_by_another_user_is_refused_before_any_exchange()
    {
        var rig = Build();
        var state = StartedState(rig, "user-1");

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-2", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, rig.Connector.Exchanges);
    }

    [Fact]
    public async Task A_state_for_another_return_address_is_refused()
    {
        var rig = Build();
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state,
            new Uri("https://elsewhere.example.com/callback"), Webhook, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Forbidden, result.ErrorCode);
        Assert.Equal(0, rig.Connector.Exchanges);
    }

    [Fact]
    public async Task An_altered_or_expired_state_is_refused_and_logged()
    {
        var rig = Build();

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", "not-a-state", Redirect, Webhook, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Equal(0, rig.Connector.Exchanges);
        Assert.Equal(LogLevel.Warning, Assert.Single(rig.Log.Entries).Level);
    }

    private sealed class MovableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task A_state_past_its_lifetime_is_refused_before_any_exchange()
    {
        var clock = new MovableClock(Now);
        var rig = Build(clock);
        var state = StartedState(rig);
        clock.Now = Now + SocialConnectService.StateLifetime + TimeSpan.FromSeconds(1);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, result.ErrorCode);
        Assert.Equal(0, rig.Connector.Exchanges);
    }

    [Fact]
    public async Task A_login_with_no_business_stores_no_business()
    {
        var rig = Build();
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Null(result.Value!.Business);
        Assert.Empty(rig.Store.BusinessConnects);
    }

    [Fact]
    public async Task A_business_login_is_stored_encrypted_with_its_expiry_audited_and_kept_before_any_account()
    {
        var rig = Build();
        var expires = Now.UtcDateTime.AddDays(60);
        rig.Connector.BusinessId = "BUSINESS1";
        rig.Connector.BusinessToken = new SocialToken("PRIVATE-BUSINESS-TOKEN", expires);
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal("BUSINESS1", result.Value!.Business!.BusinessId);
        var stored = Assert.Single(rig.Store.BusinessConnects);
        Assert.Equal(SocialPlatforms.Facebook, stored.Platform);
        Assert.Equal("BUSINESS1", stored.BusinessId);
        Assert.Equal(expires, stored.Token.ExpiresAt);
        Assert.Equal(Now.UtcDateTime, stored.ConnectedAt);
        Assert.NotEmpty(stored.Token.Cipher);
        Assert.DoesNotContain("PRIVATE-BUSINESS-TOKEN", System.Text.Encoding.UTF8.GetString(stored.Token.Cipher), StringComparison.Ordinal);

        Assert.Equal(new[] { "business", "assets", "account" }, rig.Order);
        Assert.Equal(new[] { ActionKinds.Connect, ActionKinds.Connect, ActionKinds.SubscribeWebhook }, rig.Store.Audits.Select(a => a.Action));
        Assert.Equal("BUSINESS1", rig.Store.Audits[0].PlatformObjectId);
        Assert.DoesNotContain(rig.Log.Messages, m => m.Contains("PRIVATE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_business_the_store_refuses_fails_the_connection_before_any_account_is_stored()
    {
        var rig = Build();
        rig.Connector.BusinessId = "BUSINESS1";
        rig.Connector.BusinessToken = new SocialToken("PRIVATE-BUSINESS-TOKEN");
        rig.Store.OnConnectBusiness = _ => Result<BusinessConnection>.Failure("That business is already connected to another customer.", SocialFailureCodes.Conflict);
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
        Assert.Empty(rig.Connected);
        Assert.Equal(ActionOutcomes.Failed, Assert.Single(rig.Store.Audits).Outcome);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task A_refused_page_says_which_account_was_refused_how_many_were_not_tried_and_that_the_business_stayed_stored()
    {
        var rig = Build();
        rig.Connector.Login = () => new SocialConnection
        {
            BusinessId = "BUSINESS1",
            BusinessToken = new SocialToken("PRIVATE-BUSINESS-TOKEN"),
            Accounts =
            {
                new SocialConnectedAccount { Platform = SocialPlatforms.Facebook, PlatformAccountId = "PAGE1", DisplayName = "Geek @ Your Spot", Token = new SocialToken("PRIVATE-PAGE-TOKEN") },
                new SocialConnectedAccount { Platform = SocialPlatforms.Instagram, PlatformAccountId = "IG1", DisplayName = "geekatyourspot", Token = new SocialToken("PRIVATE-PAGE-TOKEN") },
            },
        };
        rig.Store.OnConnectAccount = _ => Result<SocialAccount>.Failure("That account is already connected to another customer.", SocialFailureCodes.Conflict);
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(SocialFailureCodes.Conflict, result.ErrorCode);
        Assert.Contains("That account is already connected to another customer.", result.Error, StringComparison.Ordinal);
        Assert.Contains("The facebook account \"Geek @ Your Spot\" was not stored", result.Error, StringComparison.Ordinal);
        Assert.Contains("0 account(s) were stored before it and 1 after it were not tried", result.Error, StringComparison.Ordinal);
        Assert.Contains("The business login was stored", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_login_that_names_a_business_and_gives_no_token_for_it_is_refused()
    {
        var rig = Build();
        rig.Connector.BusinessId = "BUSINESS1";
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.PlatformRejected, result.ErrorCode);
        Assert.Empty(rig.Store.BusinessConnects);
        Assert.Empty(rig.Connected);
    }

    [Fact]
    public async Task A_subscription_that_failed_is_shown_with_its_account_audited_and_logged()
    {
        var rig = Build();
        rig.Connector.OnSubscribe = () => Result<SocialWebhookSubscription>.Failure("Meta did not subscribe the Page.", SocialFailureCodes.Forbidden);
        var state = StartedState(rig);

        var result = await rig.Service.CompleteAsync(TestTenant.Id, SocialPlatforms.Facebook, "user-1", "CODE1", state, Redirect, Webhook, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        var subscription = Assert.Single(result.Value!.Subscriptions);
        Assert.False(subscription.Active);
        Assert.Equal(SocialFailureCodes.Forbidden, subscription.Code);
        Assert.Equal(ActionOutcomes.Failed, rig.Store.Audits[^1].Outcome);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public void A_platform_with_no_connector_cannot_be_started()
    {
        var rig = Build();

        var started = rig.Service.Start(SocialPlatforms.LinkedInOrganization, "user-1", Redirect);

        Assert.Equal(SocialFailureCodes.NotSupported, started.ErrorCode);
    }
}
