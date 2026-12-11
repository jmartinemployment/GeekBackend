using System.Security.Cryptography;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Connector;

/// <summary>
/// Meta's deauthorize and data-deletion callbacks: every account the named person authorized is deleted with everything
/// held about it across both <c>geek_social</c> and <c>geek_publishing</c>. A callback that finds nothing is never answered
/// as if it had deleted something: it is recorded as nothing found, and as a step failure for the operator in both schemas,
/// because the likeliest cause is an account connected before GeekSocial or Publishing kept Meta's user id, which the owner
/// must then disconnect by hand.
/// </summary>
public sealed class MetaDeletionService(
    ISocialAccountRemover accounts,
    ISocialStore store,
    TimeProvider clock,
    ILogger<MetaDeletionService> logger,
    ISocialAccountStore? publishingAccounts = null,
    IPublishingStepFailureStore? publishingFailures = null,
    IPublishSchedule? publishSchedule = null)
{
    private static readonly IReadOnlyList<string> MetaPlatforms = new[] { SocialPlatforms.Facebook, SocialPlatforms.Instagram };
    private static readonly IReadOnlyList<string> PublishingMetaPlatforms = new[] { SocialAccountPlatforms.Facebook, SocialAccountPlatforms.Instagram };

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
        var nowOffset = clock.GetUtcNow();
        var now = nowOffset.UtcDateTime;

        var publishingRemoved = 0;
        if (publishingAccounts is not null)
        {
            var removedPub = await publishingAccounts
                .RemoveByPlatformUserAsync(new RemovePublishingAccountsByPlatformUserCommand(PublishingMetaPlatforms, metaUserId), ct)
                .ConfigureAwait(false);
            if (!removedPub.IsSuccess)
            {
                var failureCode = removedPub.ErrorCode ?? SocialFailureCodes.StoreUnavailable;
                logger.LogError("Meta's deletion callback could not delete geek_publishing rows ({Code}): {Reason}", failureCode, removedPub.Error);
                await RecordAsync(step, failureCode, nowOffset, ct).ConfigureAwait(false);
                return Result<int>.Failure(removedPub.Error!, failureCode);
            }

            publishingRemoved = removedPub.Value!.AccountsRemoved;
            if (publishSchedule is not null)
            {
                foreach (var postId in removedPub.Value.RemovedPostIds)
                    publishSchedule.Forget(postId);
            }
        }

        // A Meta login carries Facebook Pages and the Instagram accounts linked to them, so both are deleted.
        var removed = await accounts
            .RemoveAccountsOfPlatformUserAsync(MetaPlatforms, metaUserId, code, now, publishingRemoved, ct)
            .ConfigureAwait(false);
        if (!removed.IsSuccess)
        {
            var failureCode = removed.ErrorCode ?? SocialFailureCodes.StoreUnavailable;
            logger.LogError("Meta's deletion callback could not delete ({Code}): {Reason}", failureCode, removed.Error);
            await RecordAsync(step, failureCode, nowOffset, ct).ConfigureAwait(false);
            return removed;
        }

        // If the ISocialAccountRemover implementation did not fold publishingRemoved (for example a legacy mock), include it here.
        var totalRemoved = Math.Max(removed.Value, publishingRemoved);
        if (totalRemoved == 0)
        {
            logger.LogError("Meta's deletion callback named a user and neither geek_social nor geek_publishing holds an account for that user id.");
            await RecordAsync(step, "no_account_for_meta_user", nowOffset, ct).ConfigureAwait(false);
        }

        return Result<int>.Success(totalRemoved);
    }

    private async Task RecordAsync(string step, string code, DateTimeOffset at, CancellationToken ct)
    {
        var recorded = await store.RecordStepFailureAsync(
            new RecordSocialStepFailureCommand { TenantId = null, Step = step, Code = code, At = at.UtcDateTime }, ct).ConfigureAwait(false);
        if (!recorded.IsSuccess)
            logger.LogError("The failed step could not be recorded in geek_social.step_failures ({Code}): {Reason}", recorded.ErrorCode, recorded.Error);

        if (publishingFailures is not null)
        {
            var pubRecorded = await publishingFailures.RecordAsync(
                new RecordPublishingStepFailureCommand(null, step, code, at), ct).ConfigureAwait(false);
            if (!pubRecorded.IsSuccess)
                logger.LogError("The failed step could not be recorded in geek_publishing.step_failures ({Code}): {Reason}", pubRecorded.ErrorCode, pubRecorded.Error);
        }
    }
}
