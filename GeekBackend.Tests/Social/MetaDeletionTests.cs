using System.Security.Cryptography;
using System.Text;
using GeekAPI.Controllers.Social;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using GeekRepository.Repositories.Social;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Meta's deauthorize and data-deletion callbacks. The signature is checked before anything is read, a request that fails
/// it deletes nothing, and a callback that finds nothing is recorded as a failure the operator sees, never as a deletion.
/// </summary>
public class MetaDeletionTests
{
    private const string Secret = "PRIVATE-APP-SECRET";

    private static string Sign(string payloadJson, string secret = Secret)
    {
        var payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(payloadJson)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var signature = Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(payload)))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"{signature}.{payload}";
    }

    private static string Valid(string userId = "META-USER-1") => Sign($$"""{"algorithm":"HMAC-SHA256","user_id":"{{userId}}","issued_at":1}""");

    [Fact]
    public void A_correctly_signed_request_gives_the_user_id()
    {
        var user = MetaSignedRequest.ReadUserId(Valid(), Secret);

        Assert.True(user.IsSuccess, user.Error);
        Assert.Equal("META-USER-1", user.Value);
    }

    [Fact]
    public void A_numeric_user_id_is_read_as_text()
    {
        var user = MetaSignedRequest.ReadUserId(Sign("""{"algorithm":"HMAC-SHA256","user_id":1234567890123}"""), Secret);

        Assert.Equal("1234567890123", user.Value);
    }

    [Fact]
    public void A_request_signed_with_another_secret_is_forbidden_and_its_user_is_not_read()
    {
        var user = MetaSignedRequest.ReadUserId(Sign("""{"algorithm":"HMAC-SHA256","user_id":"X"}""", "OTHER-SECRET"), Secret);

        Assert.Equal(SocialFailureCodes.Forbidden, user.ErrorCode);
        Assert.Null(user.Value);
    }

    [Fact]
    public void A_payload_changed_after_signing_is_forbidden()
    {
        var parts = Valid().Split('.');
        var tampered = Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"algorithm":"HMAC-SHA256","user_id":"VICTIM"}""")).TrimEnd('=');

        var user = MetaSignedRequest.ReadUserId($"{parts[0]}.{tampered}", Secret);

        Assert.Equal(SocialFailureCodes.Forbidden, user.ErrorCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-dot")]
    [InlineData("a.b.c")]
    [InlineData("!!!.???")]
    public void A_malformed_request_is_invalid(string? signed) =>
        Assert.Equal(SocialFailureCodes.InvalidRequest, MetaSignedRequest.ReadUserId(signed, Secret).ErrorCode);

    [Fact]
    public void Another_algorithm_or_no_user_id_is_invalid_even_when_signed()
    {
        Assert.Equal(SocialFailureCodes.InvalidRequest, MetaSignedRequest.ReadUserId(Sign("""{"algorithm":"HMAC-SHA1","user_id":"X"}"""), Secret).ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, MetaSignedRequest.ReadUserId(Sign("""{"algorithm":"HMAC-SHA256"}"""), Secret).ErrorCode);
    }

    [Fact]
    public void Without_an_app_secret_nothing_can_be_checked_and_that_is_said()
    {
        Assert.Equal(SocialFailureCodes.NotConfigured, MetaSignedRequest.ReadUserId(Valid(), null).ErrorCode);
        Assert.Equal(SocialFailureCodes.NotConfigured, MetaSignedRequest.ReadUserId(Valid(), "  ").ErrorCode);
    }

    private sealed class Accounts : ISocialAccountRemover
    {
        public int Found { get; set; } = 1;
        public Result<int>? Failure { get; set; }
        public List<(IReadOnlyList<string> Platforms, string UserId, string? Code)> Calls { get; } = new();

        public Task<Result<SocialDisconnectCounts>> RemoveAccountAsync(Guid tenantId, Guid accountId, CancellationToken ct = default) =>
            throw new InvalidOperationException("not used");

        public Task<Result<int>> RemoveAccountsOfPlatformUserAsync(IReadOnlyList<string> platforms, string platformUserId, string? confirmationCode, DateTime at, CancellationToken ct = default)
        {
            Calls.Add((platforms, platformUserId, confirmationCode));
            return Task.FromResult(Failure ?? Result<int>.Success(Found));
        }

        public Task<Result<SocialDeletionRequest>> GetDeletionRequestAsync(string confirmationCode, CancellationToken ct = default) =>
            Task.FromResult(confirmationCode == "known-code-1"
                ? Result<SocialDeletionRequest>.Success(new SocialDeletionRequest { ConfirmationCode = "known-code-1", Status = SocialDeletionStatuses.Completed, AccountsRemoved = 2 })
                : Result<SocialDeletionRequest>.Failure("No such deletion request.", SocialFailureCodes.NotFound));
    }

    private static (MetaDeletionController Controller, Accounts Accounts, List<RecordSocialStepFailureCommand> Failures) Build(
        string? secret = Secret)
    {
        var accounts = new Accounts();
        var failures = new List<RecordSocialStepFailureCommand>();
        var store = new FakeSocialStore { OnRecordStepFailure = command => { failures.Add(command); return Result<SocialStepFailure>.Success(new SocialStepFailure()); } };
        var service = new MetaDeletionService(accounts, store, TimeProvider.System, NullLogger<MetaDeletionService>.Instance);
        var options = MetaOptions.From(name => name == MetaOptions.AppSecretVariable ? secret : null);
        var controller = new MetaDeletionController(options, service, accounts, NullLogger<MetaDeletionController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { Request = { Scheme = "https", Host = new HostString("api.example.test") } } },
        };
        return (controller, accounts, failures);
    }

    [Fact]
    public async Task A_data_deletion_deletes_by_the_signed_user_and_answers_metas_url_and_code()
    {
        var (controller, accounts, failures) = Build();

        var answer = Assert.IsType<OkObjectResult>(await controller.DataDeletion(Valid(), CancellationToken.None));

        var call = Assert.Single(accounts.Calls);
        // A Meta login carries Facebook Pages and the Instagram accounts linked to them: both are deleted, in one call.
        Assert.Equal(new[] { SocialPlatforms.Facebook, SocialPlatforms.Instagram }, call.Platforms);
        Assert.Equal("META-USER-1", call.UserId);
        Assert.NotNull(call.Code);
        var json = System.Text.Json.JsonSerializer.Serialize(answer.Value);
        Assert.Contains($"\"confirmation_code\":\"{call.Code}\"", json, StringComparison.Ordinal);
        Assert.Contains($"https://api.example.test/api/social/webhooks/meta/data-deletion-status?code={call.Code}", json, StringComparison.Ordinal);
        Assert.Empty(failures);
    }

    [Fact]
    public async Task A_data_deletion_that_finds_no_account_is_recorded_as_a_failure_the_operator_sees()
    {
        var (controller, accounts, failures) = Build();
        accounts.Found = 0;

        var answer = await controller.DataDeletion(Valid(), CancellationToken.None);

        Assert.IsType<OkObjectResult>(answer);
        var failure = Assert.Single(failures);
        Assert.Equal("no_account_for_meta_user", failure.Code);
        Assert.Null(failure.TenantId);
        Assert.DoesNotContain("META-USER-1", failure.Step, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_forged_request_deletes_nothing_and_is_forbidden()
    {
        var (controller, accounts, _) = Build();

        var answer = Assert.IsType<ObjectResult>(await controller.DataDeletion(Sign("""{"algorithm":"HMAC-SHA256","user_id":"X"}""", "OTHER"), CancellationToken.None));
        var deauthorize = Assert.IsType<ObjectResult>(await controller.Deauthorize("garbage", CancellationToken.None));

        Assert.Equal(403, answer.StatusCode);
        Assert.Equal(400, deauthorize.StatusCode);
        Assert.Empty(accounts.Calls);
    }

    [Fact]
    public async Task Without_the_app_secret_a_callback_is_503_and_deletes_nothing()
    {
        var (controller, accounts, _) = Build(secret: null);

        var answer = Assert.IsType<ObjectResult>(await controller.DataDeletion(Valid(), CancellationToken.None));

        Assert.Equal(503, answer.StatusCode);
        Assert.Empty(accounts.Calls);
    }

    [Fact]
    public async Task A_store_that_fails_is_never_answered_as_a_deletion()
    {
        var (controller, accounts, failures) = Build();
        accounts.Failure = Result<int>.Failure("The social store failed.", SocialFailureCodes.StoreUnavailable);

        var answer = Assert.IsType<ObjectResult>(await controller.DataDeletion(Valid(), CancellationToken.None));

        Assert.Equal(503, answer.StatusCode);
        Assert.Equal(SocialFailureCodes.StoreUnavailable, Assert.Single(failures).Code);
    }

    [Fact]
    public async Task Deauthorize_deletes_without_a_confirmation_code()
    {
        var (controller, accounts, _) = Build();

        Assert.IsType<OkObjectResult>(await controller.Deauthorize(Valid(), CancellationToken.None));

        Assert.Null(Assert.Single(accounts.Calls).Code);
    }

    [Fact]
    public async Task The_status_page_answers_only_a_code_that_was_issued_and_shows_no_one()
    {
        var (controller, _, _) = Build();

        var known = Assert.IsType<OkObjectResult>(await controller.Status("known-code-1", CancellationToken.None));
        var unknown = await controller.Status("nope-nope-1", CancellationToken.None);
        var missing = await controller.Status(null, CancellationToken.None);

        var json = System.Text.Json.JsonSerializer.Serialize(known.Value);
        Assert.Contains("\"status\":\"completed\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("user", json, StringComparison.OrdinalIgnoreCase);
        Assert.IsType<NotFoundObjectResult>(unknown);
        Assert.IsType<BadRequestObjectResult>(missing);
    }

    [Fact]
    public async Task The_store_refuses_a_bad_platform_user_or_code_before_the_database()
    {
        var repository = new SocialRepository(
            new GeekRepository.Data.SocialDbContext(new DbContextOptionsBuilder<GeekRepository.Data.SocialDbContext>().UseNpgsql("Host=localhost;Database=never-opened").Options),
            new ThrowingFactory(), TimeProvider.System, NullLogger<SocialRepository>.Instance);

        var noUser = await repository.RemoveAccountsOfPlatformUserAsync(new[] { SocialPlatforms.Facebook }, " ", null, DateTime.UtcNow);
        var badPlatform = await repository.RemoveAccountsOfPlatformUserAsync(new[] { SocialPlatforms.Facebook, "myspace" }, "u", null, DateTime.UtcNow);
        var noPlatform = await repository.RemoveAccountsOfPlatformUserAsync(Array.Empty<string>(), "u", null, DateTime.UtcNow);
        var shortCode = await repository.RemoveAccountsOfPlatformUserAsync(new[] { SocialPlatforms.Facebook }, "u", "abc", DateTime.UtcNow);

        Assert.Equal(SocialFailureCodes.InvalidRequest, noUser.ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, badPlatform.ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, noPlatform.ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, shortCode.ErrorCode);
    }

    private sealed class ThrowingFactory : GeekRepository.Infrastructure.IDbConnectionFactory
    {
        public System.Data.IDbConnection CreateConnection() => throw new InvalidOperationException("never opened");
    }
}
