using GeekAPI.Services.Social.Connector;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Repositories.Social;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Disconnecting an account for its owner. The platform is told to stop sending events first, while a token is still held;
/// the deletion happens whatever the platform answers, and an answer that was not a confirmation is reported, never hidden.
/// A deletion that fails is a failure.
/// </summary>
public class SocialDisconnectTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private static SocialAccount Account(string status = SocialAccountStatuses.Connected) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Tenant,
        Platform = SocialPlatforms.Facebook,
        PlatformAccountId = "PAGE1",
        DisplayName = "Geek Page",
        Status = status,
    };

    private sealed class Remover : ISocialWebhookRemover
    {
        public Result<bool> Answer { get; set; } = Result<bool>.Success(true);
        public List<string> Log { get; } = new();

        public Task<Result<bool>> RemoveWebhookSubscriptionAsync(SocialAccount account, SocialToken token, CancellationToken ct = default)
        {
            Log.Add("webhook");
            return Task.FromResult(Answer);
        }
    }

    private sealed class Accounts(List<string> log) : ISocialAccountRemover
    {
        public Result<SocialDisconnectCounts> Answer { get; set; } = Result<SocialDisconnectCounts>.Success(new SocialDisconnectCounts { ReplyDrafts = 2, Comments = 5, Posts = 3, ActionRows = 9 });

        public Task<Result<SocialDisconnectCounts>> RemoveAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default)
        {
            log.Add("delete");
            return Task.FromResult(Answer);
        }

        public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, CancellationToken ct = default) =>
            throw new InvalidOperationException("not used");

        public Task<Result<SocialDeletionRequest>> GetDeletionRequestAsync(string confirmationCode, CancellationToken ct = default) =>
            throw new InvalidOperationException("not used");
    }

    private sealed class Tokens(Result<SocialToken> answer) : ISocialTokenProvider
    {
        public Task<Result<SocialToken>> GetTokenAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) => Task.FromResult(answer);
    }

    private static (SocialDisconnectService Service, Remover Webhook, Accounts Store) Build(
        SocialAccount account, Result<SocialToken>? token = null, bool withRemover = true)
    {
        var webhook = new Remover();
        var store = new Accounts(webhook.Log);
        var services = new ServiceCollection();
        if (withRemover)
            services.AddKeyedSingleton<ISocialWebhookRemover>(SocialPlatforms.Facebook, webhook);

        var social = new FakeSocialStore { OnGetAccount = _ => Result<SocialAccount>.Success(account) };
        var service = new SocialDisconnectService(
            social, store, new Tokens(token ?? Result<SocialToken>.Success(new SocialToken("PRIVATE-TOKEN"))),
            services.BuildServiceProvider(), NullLogger<SocialDisconnectService>.Instance);
        return (service, webhook, store);
    }

    [Fact]
    public async Task The_platform_is_told_first_then_everything_is_deleted_and_the_counts_come_back()
    {
        var account = Account();
        var (service, webhook, _) = Build(account);

        var result = await service.DisconnectAsync(Tenant, account.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "webhook", "delete" }, webhook.Log);
        Assert.True(result.Value!.SubscriptionRemoved);
        Assert.Null(result.Value.SubscriptionNote);
        Assert.Equal("Geek Page", result.Value.DisplayName);
        Assert.Equal(5, result.Value.Deleted.Comments);
        Assert.Equal(9, result.Value.Deleted.ActionRows);
        Assert.Null(result.Value.AccessRevoked);
        Assert.Null(result.Value.AccessNote);
    }

    // --- YouTube: GeekSocial's access is withdrawn at Google, unless another channel holds the same sign-in -------------

    private sealed class Revoker(List<string> log) : ISocialAccessRevoker
    {
        public Result<bool> Answer { get; set; } = Result<bool>.Success(true);
        public List<string> Revoked { get; } = new();

        public Task<Result<bool>> RevokeAccessAsync(SocialToken token, CancellationToken ct = default)
        {
            log.Add("revoke");
            Revoked.Add(token.Reveal());
            return Task.FromResult(Answer);
        }
    }

    private sealed class TokensById(Dictionary<Guid, Result<SocialToken>> answers) : ISocialTokenProvider
    {
        public Task<Result<SocialToken>> GetTokenAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
            Task.FromResult(answers[accountId]);
    }

    private static SocialAccount Channel(string name, string status = SocialAccountStatuses.Connected) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = Tenant,
        Platform = SocialPlatforms.YouTube,
        PlatformAccountId = "UC" + name,
        DisplayName = name,
        Status = status,
    };

    private static (SocialDisconnectService Service, List<string> Log, Revoker Revoker, Accounts Store) BuildYouTube(
        SocialAccount channel, Dictionary<Guid, Result<SocialToken>> tokens, params SocialAccount[] others)
    {
        var log = new List<string>();
        var remover = new Remover { Answer = Result<bool>.Success(false) };
        var revoker = new Revoker(log);
        var store = new Accounts(log);
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ISocialWebhookRemover>(SocialPlatforms.YouTube, remover);
        services.AddKeyedSingleton<ISocialAccessRevoker>(SocialPlatforms.YouTube, revoker);

        var social = new FakeSocialStore
        {
            OnGetAccount = _ => Result<SocialAccount>.Success(channel),
            OnListAccounts = _ => Result<IReadOnlyList<SocialAccount>>.Success(others.Prepend(channel).ToList()),
        };
        var service = new SocialDisconnectService(
            social, store, new TokensById(tokens), services.BuildServiceProvider(), NullLogger<SocialDisconnectService>.Instance);
        return (service, log, revoker, store);
    }

    [Fact]
    public async Task A_channel_alone_on_its_sign_in_has_its_access_withdrawn_at_Google_before_the_deletion()
    {
        var channel = Channel("Geek TV");
        var facebook = Account();
        var (service, log, revoker, _) = BuildYouTube(
            channel,
            new() { [channel.Id] = Result<SocialToken>.Success(new SocialToken("REFRESH-1")) },
            facebook);

        var result = await service.DisconnectAsync(Tenant, channel.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "revoke", "delete" }, log);
        Assert.Equal(new[] { "REFRESH-1" }, revoker.Revoked);
        Assert.True(result.Value!.AccessRevoked);
        Assert.Null(result.Value.AccessNote);
        Assert.True(result.Value.SubscriptionRemoved);
        Assert.Contains("Nothing was subscribed", result.Value.SubscriptionNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_channel_whose_sign_in_another_channel_holds_keeps_the_access_and_names_that_channel()
    {
        var channel = Channel("Geek TV");
        var sibling = Channel("Geek Shorts");
        var (service, log, revoker, _) = BuildYouTube(
            channel,
            new()
            {
                [channel.Id] = Result<SocialToken>.Success(new SocialToken("REFRESH-1")),
                [sibling.Id] = Result<SocialToken>.Success(new SocialToken("REFRESH-1")),
            },
            sibling);

        var result = await service.DisconnectAsync(Tenant, channel.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "delete" }, log);
        Assert.Empty(revoker.Revoked);
        Assert.False(result.Value!.AccessRevoked);
        Assert.Contains("Geek Shorts uses the same sign-in", result.Value.AccessNote, StringComparison.Ordinal);
        Assert.DoesNotContain("REFRESH", result.Value.AccessNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Another_channel_on_a_different_sign_in_does_not_stop_the_withdrawal()
    {
        var channel = Channel("Geek TV");
        var other = Channel("Other Login");
        var waiting = Channel("Needs Reconnect", SocialAccountStatuses.ReconnectRequired);
        var (service, log, revoker, _) = BuildYouTube(
            channel,
            new()
            {
                [channel.Id] = Result<SocialToken>.Success(new SocialToken("REFRESH-1")),
                [other.Id] = Result<SocialToken>.Success(new SocialToken("REFRESH-2")),
            },
            other, waiting);

        var result = await service.DisconnectAsync(Tenant, channel.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "revoke", "delete" }, log);
        Assert.True(result.Value!.AccessRevoked);
    }

    [Fact]
    public async Task A_withdrawal_Google_does_not_confirm_is_reported_and_the_deletion_still_happens()
    {
        var channel = Channel("Geek TV");
        var (service, log, revoker, _) = BuildYouTube(channel, new() { [channel.Id] = Result<SocialToken>.Success(new SocialToken("REFRESH-1")) });
        revoker.Answer = Result<bool>.Failure("Google did not confirm GeekSocial's access was withdrawn. Google did not answer in time.", SocialFailureCodes.PlatformUnavailable);

        var result = await service.DisconnectAsync(Tenant, channel.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "revoke", "delete" }, log);
        Assert.False(result.Value!.AccessRevoked);
        Assert.Contains("did not answer in time", result.Value.AccessNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_channel_that_needs_reconnecting_is_deleted_without_a_withdrawal_and_says_where_to_remove_GeekSocial()
    {
        var channel = Channel("Geek TV", SocialAccountStatuses.ReconnectRequired);
        var (service, log, _, _) = BuildYouTube(channel, new());

        var result = await service.DisconnectAsync(Tenant, channel.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "delete" }, log);
        Assert.False(result.Value!.AccessRevoked);
        Assert.Contains("own settings", result.Value.AccessNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deletion_that_fails_after_the_withdrawal_says_the_access_is_already_gone()
    {
        var channel = Channel("Geek TV");
        var (service, _, _, store) = BuildYouTube(channel, new() { [channel.Id] = Result<SocialToken>.Success(new SocialToken("REFRESH-1")) });
        store.Answer = Result<SocialDisconnectCounts>.Failure("The social store failed.", SocialFailureCodes.StoreUnavailable);

        var result = await service.DisconnectAsync(Tenant, channel.Id, CancellationToken.None);

        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Contains("access was already withdrawn", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("already told to stop", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_platform_that_does_not_confirm_still_gets_the_deletion_and_the_reason_is_reported()
    {
        var account = Account();
        var (service, webhook, _) = Build(account);
        webhook.Answer = Result<bool>.Failure("Meta did not remove the Page's subscription.", SocialFailureCodes.PlatformUnavailable);

        var result = await service.DisconnectAsync(Tenant, account.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "webhook", "delete" }, webhook.Log);
        Assert.False(result.Value!.SubscriptionRemoved);
        Assert.Contains("did not remove", result.Value.SubscriptionNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_that_needs_reconnecting_is_deleted_without_calling_the_platform_and_says_why()
    {
        var account = Account(SocialAccountStatuses.ReconnectRequired);
        var (service, webhook, _) = Build(account);

        var result = await service.DisconnectAsync(Tenant, account.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "delete" }, webhook.Log);
        Assert.False(result.Value!.SubscriptionRemoved);
        Assert.Contains("no working token", result.Value.SubscriptionNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_that_cannot_be_used_is_reported_and_the_deletion_still_happens()
    {
        var account = Account();
        var (service, webhook, _) = Build(account, Result<SocialToken>.Failure("The token has expired.", SocialFailureCodes.TokenInvalid));

        var result = await service.DisconnectAsync(Tenant, account.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "delete" }, webhook.Log);
        Assert.Contains("The token has expired.", result.Value!.SubscriptionNote, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE-TOKEN", result.Value.SubscriptionNote ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_platform_with_no_way_to_stop_events_is_reported_and_the_deletion_still_happens()
    {
        var account = Account();
        var (service, webhook, _) = Build(account, withRemover: false);

        var result = await service.DisconnectAsync(Tenant, account.Id, CancellationToken.None);

        Assert.True(result.IsSuccess, result.Error);
        Assert.Equal(new[] { "delete" }, webhook.Log);
        Assert.Contains("no way to stop", result.Value!.SubscriptionNote, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_deletion_that_fails_is_a_failure_and_says_whether_the_platform_was_already_told()
    {
        var account = Account();
        var (service, _, store) = Build(account);
        store.Answer = Result<SocialDisconnectCounts>.Failure("The social store failed.", SocialFailureCodes.StoreUnavailable);

        var result = await service.DisconnectAsync(Tenant, account.Id, CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, result.ErrorCode);
        Assert.Contains("was not deleted", result.Error, StringComparison.Ordinal);
        Assert.Contains("already told", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_account_that_is_not_the_tenants_is_not_found_and_nothing_is_called()
    {
        var webhook = new Remover();
        var store = new Accounts(webhook.Log);
        var services = new ServiceCollection();
        services.AddKeyedSingleton<ISocialWebhookRemover>(SocialPlatforms.Facebook, webhook);
        var social = new FakeSocialStore { OnGetAccount = _ => Result<SocialAccount>.Failure("No such account.", SocialFailureCodes.NotFound) };
        var service = new SocialDisconnectService(social, store, new Tokens(Result<SocialToken>.Failure("x", SocialFailureCodes.TokenInvalid)),
            services.BuildServiceProvider(), NullLogger<SocialDisconnectService>.Instance);

        var result = await service.DisconnectAsync(Tenant, Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(SocialFailureCodes.NotFound, result.ErrorCode);
        Assert.Empty(webhook.Log);
    }

    [Fact]
    public async Task The_store_refuses_an_empty_tenant_or_account_before_the_database()
    {
        var repository = new SocialRepository(
            new SocialDbContext(new DbContextOptionsBuilder<SocialDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options),
            new ThrowingFactory(),
            TimeProvider.System,
            NullLogger<SocialRepository>.Instance);

        var noTenant = await repository.RemoveAccountAsync(Guid.Empty, Guid.NewGuid());
        var noAccount = await repository.RemoveAccountAsync(Guid.NewGuid(), Guid.Empty);

        Assert.Equal(SocialFailureCodes.InvalidRequest, noTenant.ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, noAccount.ErrorCode);
    }

    private sealed class ThrowingFactory : GeekRepository.Infrastructure.IDbConnectionFactory
    {
        public System.Data.IDbConnection CreateConnection() => throw new InvalidOperationException("never opened");
    }
}
