using GeekAPI.Services.Publishing.Accounts;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.Logging.Abstractions;
using static GeekBackend.Tests.Repurposing.PlatformTestKit;
using SocialAccountStatuses = GeekApplication.Models.Publishing.SocialAccountStatuses;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// Token renewal, adapted from GeekSocial's token provider tests: a token with no expiry or outside its window is used as stored; one
/// inside its window is renewed from its refresh token and written against the time it was read; one renewal at a time per account;
/// a platform's refusal marks the account to be connected again with the platform's reason, while an outage, a missing setting or a
/// conflict in the store never does; and a LinkedIn account with no refresh token is never renewed.
/// </summary>
public sealed class AccountTokenProviderTests
{
    private static readonly Guid Workspace = Guid.Parse("bbbbbbbb-0000-0000-0000-0000000000b1");
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 18, 0, 0, TimeSpan.Zero);

    private sealed class Renewer(string platform) : IPlatformTokenRenewer
    {
        private int _calls;

        public int Calls => _calls;

        public List<string> Seen { get; } = [];

        public Func<SocialToken, Task<Result<RenewedTokens>>> Answer { get; set; } = _ => Task.FromResult(
            Result<RenewedTokens>.Success(new RenewedTokens(new SocialToken("PRIVATE-NEW-ACCESS", Now.UtcDateTime.AddHours(1)), null)));

        public string Platform => platform;

        public Task<Result<RenewedTokens>> RenewAsync(SocialToken refreshToken, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            lock (Seen) Seen.Add(refreshToken.Reveal());
            return Answer(refreshToken);
        }
    }

    private sealed class Rig
    {
        public Clock Clock { get; } = new(Now);
        public PublishingTokenProtector Protector { get; } = new(Configured());
        public AccountStore Store { get; }
        public Renewer YouTube { get; } = new(SocialAccountPlatforms.YouTube);
        public Renewer LinkedIn { get; } = new(SocialAccountPlatforms.LinkedInOrganization);
        public AccountRenewalLocks Locks { get; } = new();

        public Rig() => Store = new AccountStore(Clock);

        public AccountTokenProvider Provider() => new(
            Store, Protector, new PlatformConnectors([], [YouTube, LinkedIn], []), Locks, Clock, NullLogger<AccountTokenProvider>.Instance);

        public SocialAccountTokens Seed(
            string platform, DateTimeOffset? accessExpires, string? refresh = "PRIVATE-REFRESH", DateTimeOffset? refreshExpires = null,
            string status = "connected", string accessToken = "PRIVATE-ACCESS")
        {
            var owner = new TokenOwner(Workspace, platform, "ACC1");
            var row = new SocialAccountTokens(
                Guid.NewGuid(), Workspace, platform, "ACC1", "The account", false,
                Protector.Seal(new SocialToken(accessToken), owner).Value!,
                refresh is null ? null : Protector.Seal(new SocialToken(refresh), owner).Value!,
                accessExpires, refreshExpires, status, status == SocialAccountStatuses.Connected ? null : "LinkedIn refused it.", Now.AddDays(-30), Now.AddMinutes(-5));
            Store.Rows.Add(row);
            return row;
        }
    }

    [Fact]
    public async Task A_token_with_no_expiry_is_used_as_stored_and_never_renewed()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.Facebook, accessExpires: null, refresh: null);

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.True(usable.IsSuccess, usable.Error);
        Assert.Equal("PRIVATE-ACCESS", usable.Value!.AccessToken.Reveal());
        Assert.Empty(rig.Store.Renewals);
        Assert.Equal(0, rig.YouTube.Calls + rig.LinkedIn.Calls);
    }

    [Fact]
    public async Task A_demo_connection_is_refused_loudly_with_nothing_opened_renewed_or_marked()
    {
        var rig = new Rig();
        rig.Store.DemoWorkspaces.Add(Workspace);
        var demo = await rig.Store.ConnectDemoAsync(Workspace, new ConnectDemoAccountCommand(SocialAccountPlatforms.YouTube, "Juniper Ledger"));

        var usable = await rig.Provider().GetAsync(demo.Value!.Id, default);

        Assert.False(usable.IsSuccess);
        Assert.Equal(StoreFailureCodes.Forbidden, usable.ErrorCode);
        Assert.Equal("This is a demo connection: it has no sign-in, and nothing is ever sent through it.", usable.Error);
        Assert.Empty(rig.Store.Renewals);
        Assert.Empty(rig.Store.Marked);
        Assert.Equal(0, rig.YouTube.Calls);
    }

    [Fact]
    public async Task A_token_outside_its_window_is_used_unchanged()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(30));

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal("PRIVATE-ACCESS", usable.Value!.AccessToken.Reveal());
        Assert.Equal(0, rig.YouTube.Calls);
    }

    [Fact]
    public async Task A_token_inside_its_window_is_renewed_from_its_refresh_token_sealed_written_against_when_it_was_read_and_returned()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-20));

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.True(usable.IsSuccess, usable.Error);
        Assert.Equal("PRIVATE-NEW-ACCESS", usable.Value!.AccessToken.Reveal());
        Assert.Equal(new[] { "PRIVATE-REFRESH" }, rig.YouTube.Seen);
        var written = Assert.Single(rig.Store.Renewals);
        Assert.Equal(account.UpdatedAt, written.ReadAt);
        Assert.Null(written.RefreshToken);
        Assert.Equal(Now.AddHours(1), written.AccessExpiresAt);
        Assert.DoesNotContain("PRIVATE", written.AccessToken, StringComparison.Ordinal);
        Assert.Equal("PRIVATE-NEW-ACCESS", rig.Protector.Open(written.AccessToken, TokenOwner.Of(account), null).Value!.Reveal());
    }

    [Fact]
    public async Task A_refresh_token_the_platform_answers_is_written_with_its_expiry()
    {
        var rig = new Rig();
        rig.LinkedIn.Answer = _ => Task.FromResult(Result<RenewedTokens>.Success(new RenewedTokens(
            new SocialToken("PRIVATE-NEW-ACCESS", Now.UtcDateTime.AddDays(60)), new SocialToken("PRIVATE-NEW-REFRESH", Now.UtcDateTime.AddDays(300)))));
        var account = rig.Seed(SocialAccountPlatforms.LinkedInOrganization, Now.AddDays(3));

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.True(usable.IsSuccess, usable.Error);
        var written = Assert.Single(rig.Store.Renewals);
        Assert.Equal(Now.AddDays(300), written.RefreshExpiresAt);
        Assert.Equal("PRIVATE-NEW-REFRESH", rig.Protector.Open(written.RefreshToken, TokenOwner.Of(account), null).Value!.Reveal());
    }

    [Fact]
    public async Task Two_requests_for_one_account_renew_it_once_and_the_second_uses_what_the_first_wrote()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1));
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.YouTube.Answer = async _ =>
        {
            reached.SetResult();
            await release.Task;
            return Result<RenewedTokens>.Success(new RenewedTokens(new SocialToken("PRIVATE-NEW-ACCESS", Now.UtcDateTime.AddHours(1)), null));
        };

        var first = rig.Provider().GetAsync(account.Id, default);
        await reached.Task;
        var second = rig.Provider().GetAsync(account.Id, default);
        Assert.False(second.IsCompleted);
        release.SetResult();
        var answers = await Task.WhenAll(first, second);

        Assert.All(answers, answer => Assert.Equal("PRIVATE-NEW-ACCESS", answer.Value!.AccessToken.Reveal()));
        Assert.Equal(1, rig.YouTube.Calls);
        Assert.Single(rig.Store.Renewals);
    }

    [Theory]
    [InlineData(SocialFailureCodes.TokenInvalid)]
    [InlineData(SocialFailureCodes.Forbidden)]
    public async Task A_renewal_the_platform_refuses_marks_the_account_with_the_platforms_reason(string code)
    {
        var rig = new Rig();
        rig.YouTube.Answer = _ => Task.FromResult(Result<RenewedTokens>.Failure("Google did not renew the channel's sign-in. Google refused the call (HTTP 400, invalid_grant).", code));
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1));

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal(code, usable.ErrorCode);
        var marked = Assert.Single(rig.Store.Marked);
        Assert.Equal(account.Id, marked.AccountId);
        Assert.Contains("invalid_grant", marked.Reason, StringComparison.Ordinal);
        Assert.Equal(SocialAccountStatuses.NeedsReconnect, Assert.Single(rig.Store.Rows).Status);
        Assert.Empty(rig.Store.Renewals);
    }

    [Theory]
    [InlineData(SocialFailureCodes.PlatformUnavailable)]
    [InlineData(SocialFailureCodes.RateLimited)]
    [InlineData(SocialFailureCodes.NotConfigured)]
    [InlineData(SocialFailureCodes.PlatformRejected)]
    public async Task A_renewal_that_failed_for_another_reason_fails_the_request_and_never_marks_the_account(string code)
    {
        var rig = new Rig();
        rig.YouTube.Answer = _ => Task.FromResult(Result<RenewedTokens>.Failure("Google could not be reached.", code));
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1));

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal(code, usable.ErrorCode);
        Assert.Empty(rig.Store.Marked);
    }

    [Fact]
    public async Task A_conflict_in_the_store_is_not_a_refusal_and_the_tokens_another_writer_left_are_used()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1));
        var theirs = rig.Protector.Seal(new SocialToken("PRIVATE-THEIRS"), TokenOwner.Of(account)).Value!;
        rig.Store.BeforeRenew = id =>
        {
            // Another instance renewed the account a moment earlier.
            var index = rig.Store.Rows.FindIndex(r => r.Id == id);
            rig.Store.Rows[index] = rig.Store.Rows[index] with { AccessToken = theirs, AccessExpiresAt = Now.AddMinutes(55), UpdatedAt = Now.AddSeconds(1) };
            rig.Store.BeforeRenew = null;
        };

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.True(usable.IsSuccess, usable.Error);
        Assert.Equal("PRIVATE-THEIRS", usable.Value!.AccessToken.Reveal());
        Assert.Empty(rig.Store.Marked);
    }

    [Fact]
    public async Task A_conflict_that_leaves_tokens_still_to_renew_fails_as_a_conflict_and_never_marks_the_account()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1));
        rig.Store.BeforeRenew = id =>
        {
            var index = rig.Store.Rows.FindIndex(r => r.Id == id);
            rig.Store.Rows[index] = rig.Store.Rows[index] with { UpdatedAt = Now.AddSeconds(1) };
        };

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal(StoreFailureCodes.Conflict, usable.ErrorCode);
        Assert.Empty(rig.Store.Marked);
        Assert.Equal(SocialAccountStatuses.Connected, Assert.Single(rig.Store.Rows).Status);
    }

    [Fact]
    public async Task A_LinkedIn_account_with_no_refresh_token_is_used_until_its_expiry_and_never_renewed()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.LinkedInOrganization, Now.AddDays(2), refresh: null);

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal("PRIVATE-ACCESS", usable.Value!.AccessToken.Reveal());
        Assert.Equal(0, rig.LinkedIn.Calls);
        Assert.Empty(rig.Store.Renewals);
    }

    [Fact]
    public async Task A_LinkedIn_account_with_no_refresh_token_past_its_expiry_is_marked_with_the_date_and_never_renewed()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.LinkedInMember, Now.AddDays(-1), refresh: null);

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal(SocialFailureCodes.TokenInvalid, usable.ErrorCode);
        Assert.Contains("1 December 2026", Assert.Single(rig.Store.Marked).Reason, StringComparison.Ordinal);
        Assert.Equal(0, rig.LinkedIn.Calls);
    }

    [Fact]
    public async Task A_refresh_token_past_its_own_expiry_marks_the_account_without_asking_the_platform()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.LinkedInOrganization, Now.AddDays(1), refreshExpires: Now.AddMinutes(-1));

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal(SocialFailureCodes.TokenInvalid, usable.ErrorCode);
        Assert.Single(rig.Store.Marked);
        Assert.Equal(0, rig.LinkedIn.Calls);
    }

    [Fact]
    public async Task An_account_already_marked_gets_no_token_and_is_not_renewed()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1), status: SocialAccountStatuses.NeedsReconnect);

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal(SocialFailureCodes.TokenInvalid, usable.ErrorCode);
        Assert.Contains("LinkedIn refused it.", usable.Error, StringComparison.Ordinal);
        Assert.Equal(0, rig.YouTube.Calls);
        Assert.Empty(rig.Store.Marked);
    }

    [Fact]
    public async Task A_token_sealed_under_a_key_the_settings_do_not_hold_is_the_operators_problem_and_never_marks_the_account()
    {
        var rig = new Rig();
        var account = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1));
        var unknownKey = new PublishingTokenProtector(Configured($"old:{Convert.ToBase64String(KeyB)}"));
        rig.Store.Rows[0] = account with { AccessToken = unknownKey.Seal(new SocialToken("PRIVATE-ACCESS"), TokenOwner.Of(account)).Value! };

        var usable = await rig.Provider().GetAsync(account.Id, default);

        Assert.Equal(SocialFailureCodes.EncryptionUnavailable, usable.ErrorCode);
        Assert.Contains("key old", usable.Error, StringComparison.Ordinal);
        Assert.Empty(rig.Store.Marked);
        Assert.Equal(0, rig.YouTube.Calls);
    }

    [Fact]
    public async Task No_failure_carries_a_token()
    {
        var rig = new Rig();
        rig.YouTube.Answer = _ => Task.FromResult(Result<RenewedTokens>.Failure("Google refused the call (HTTP 400, invalid_grant).", SocialFailureCodes.TokenInvalid));
        var refused = rig.Seed(SocialAccountPlatforms.YouTube, Now.AddMinutes(-1));
        var expired = rig.Seed(SocialAccountPlatforms.LinkedInMember, Now.AddDays(-1), refresh: null);

        foreach (var id in new[] { refused.Id, expired.Id })
        {
            var usable = await rig.Provider().GetAsync(id, default);
            Assert.False(usable.IsSuccess);
            Assert.DoesNotContain("PRIVATE", usable.Error, StringComparison.Ordinal);
        }

        Assert.All(rig.Store.Marked, marked => Assert.DoesNotContain("PRIVATE", marked.Reason, StringComparison.Ordinal));
    }
}
