using System.Security.Cryptography;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// Meta's deauthorize and data-deletion callbacks: every account the named person authorized is deleted with everything
/// held about it. A callback that finds nothing is never answered as if it had deleted something: it is recorded as
/// nothing found, and as a step failure for the operator, because the likeliest cause is an account connected before
/// GeekSocial kept Meta's user id, which the owner must then disconnect by hand.
/// </summary>
public sealed class MetaDeletionService(
    ISocialAccountRemover accounts,
    ISocialStore store,
    TimeProvider clock,
    ILogger<MetaDeletionService> logger)
{
    private static readonly IReadOnlyList<string> MetaPlatforms = new[] { SocialPlatforms.Facebook, SocialPlatforms.Instagram };

    /// <summary>Deletes what the person authorized and returns the confirmation code the status page answers to.</summary>
    public async Task<Result<string>> DataDeletionAsync(string metaUserId, CancellationToken ct)
    {
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var removed = await RemoveAsync(metaUserId, code, "answer Meta's data-deletion request", ct).ConfigureAwait(false);
        return removed.IsSuccess ? Result<string>.Success(code) : Result<string>.Failure(removed.Error!, removed.ErrorCode!);
    }

    /// <summary>Deletes what the person authorized because they removed the app. No code is issued; Meta shows no status page for this.</summary>
    public async Task<Result<int>> DeauthorizeAsync(string metaUserId, CancellationToken ct) =>
        await RemoveAsync(metaUserId, null, "answer Meta's deauthorize callback", ct).ConfigureAwait(false);

    private async Task<Result<int>> RemoveAsync(string metaUserId, string? code, string step, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        // A Meta login carries Facebook Pages and the Instagram accounts linked to them, so both are deleted.
        var removed = await accounts.RemoveAccountsOfPlatformUserAsync(MetaPlatforms, metaUserId, code, now, ct).ConfigureAwait(false);
        if (!removed.IsSuccess)
        {
            logger.LogError("Meta's deletion callback could not delete ({Code}): {Reason}", removed.ErrorCode, removed.Error);
            await RecordAsync(step, removed.ErrorCode ?? SocialFailureCodes.StoreUnavailable, now, ct).ConfigureAwait(false);
            return removed;
        }

        if (removed.Value == 0)
        {
            logger.LogError("Meta's deletion callback named a user and GeekSocial holds no account for that user id.");
            await RecordAsync(step, "no_account_for_meta_user", now, ct).ConfigureAwait(false);
        }

        return removed;
    }

    private async Task RecordAsync(string step, string code, DateTime at, CancellationToken ct)
    {
        var recorded = await store.RecordStepFailureAsync(new RecordSocialStepFailureCommand { TenantId = null, Step = step, Code = code, At = at }, ct).ConfigureAwait(false);
        if (!recorded.IsSuccess)
            logger.LogError("The failed step could not be recorded for the status page ({Code}): {Reason}", recorded.ErrorCode, recorded.Error);
    }
}
