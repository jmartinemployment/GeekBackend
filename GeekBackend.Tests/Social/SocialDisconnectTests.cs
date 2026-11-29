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
