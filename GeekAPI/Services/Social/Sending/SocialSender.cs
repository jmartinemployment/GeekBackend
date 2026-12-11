using GeekAPI.Services.Social.Meta;
using GeekAPI.Services.Social.Realtime;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// The Sender: the only component that changes anything on a platform (publish, reply, react). It
/// takes an account, a token the caller already holds and one request, hands it to the platform's
/// writer once, and writes one action_audit row for the attempt, whatever its outcome. It never decides
/// whether to send, never edits text and never retries: a failure is returned with its code and the
/// caller records it.
/// </summary>
/// <remarks>
/// A platform that has no writer registered answers not_configured and nothing is sent or audited,
/// because no call was attempted. An audit row that cannot be stored does not undo what the platform
/// already did: the platform's result is returned, and the missing row is logged as an error. A platform
/// that refuses the token (token_invalid) has the account marked reconnect_required, so the screen asks
/// for it and nothing more is sent from it; the platform's refusal is what is returned.
/// </remarks>
public sealed class SocialSender
{
    private readonly IServiceProvider _services;
    private readonly ISocialStore _store;
    private readonly ISocialRealtime _realtime;
    private readonly TimeProvider _clock;
    private readonly ILogger<SocialSender> _logger;

    public SocialSender(IServiceProvider services, ISocialStore store, ISocialRealtime realtime, TimeProvider clock, ILogger<SocialSender> logger)
    {
        _services = services;
        _store = store;
        _realtime = realtime;
        _clock = clock;
        _logger = logger;
    }

    public async Task<Result<SocialReplyResult>> ReplyAsync(
        SocialAccount account, SocialToken token, SocialReplyRequest request, Guid draftId, string? actorUserId, CancellationToken ct = default)
    {
        var writer = _services.GetKeyedService<ISocialEngagementWriter>(account.Platform);
        if (writer is null)
            return NoWriter<SocialReplyResult>(account, ActionKinds.Reply);

        var result = await writer.ReplyAsync(account, token, request, ct).ConfigureAwait(false);
        await AuditAsync(account, ActionKinds.Reply, result.IsSuccess, result.ErrorCode, result.Error,
            result.IsSuccess ? result.Value!.PlatformCommentId : null, draftId, actorUserId, ct).ConfigureAwait(false);
        await RequireReconnectIfRefusedAsync(account, result.ErrorCode, result.Error, ct).ConfigureAwait(false);
        return result;
    }

    public async Task<Result<SocialPostResult>> PublishAsync(
        SocialAccount account, SocialToken token, SocialPostRequest request, string? actorUserId, CancellationToken ct = default)
    {
        var publisher = _services.GetKeyedService<ISocialPublisher>(account.Platform);
        if (publisher is null)
            return NoWriter<SocialPostResult>(account, ActionKinds.Publish);

        var result = await publisher.PublishAsync(account, token, request, ct).ConfigureAwait(false);
        await AuditAsync(account, ActionKinds.Publish, result.IsSuccess, result.ErrorCode, result.Error,
            result.IsSuccess ? result.Value!.PlatformPostId : null, null, actorUserId, ct).ConfigureAwait(false);
        await RequireReconnectIfRefusedAsync(account, result.ErrorCode, result.Error, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Opens a video's upload. No audit row is written: nothing is on the platform until the file reaches it, which the
    /// person's browser does. A failure is logged and returned.
    /// </summary>
    public async Task<Result<SocialVideoUploadStart>> StartVideoUploadAsync(
        SocialAccount account, SocialToken token, SocialVideoUploadRequest request, CancellationToken ct = default)
    {
        var uploader = _services.GetKeyedService<ISocialVideoUploader>(account.Platform);
        if (uploader is null)
        {
            _logger.LogError("No video uploader is registered for {Platform}; nothing was opened for account {AccountId}.", account.Platform, account.Id);
            return Result<SocialVideoUploadStart>.Failure(
                $"GeekSocial cannot upload a video to {account.Platform}.", SocialFailureCodes.NotSupported);
        }

        var result = await uploader.StartAsync(account, token, request, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            _logger.LogError("A video upload on {Platform} for account {AccountId} was not opened: {Code}. {Error}", account.Platform, account.Id, result.ErrorCode, result.Error);
        await RequireReconnectIfRefusedAsync(account, result.ErrorCode, result.Error, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Asks the platform whether it has a video a person's browser sent, on exactly this account. It is on the platform from
    /// here on, so this is where the publish is written to the audit, once, when the platform says it has it.
    /// </summary>
    public async Task<Result<SocialVideoOnNetwork>> FindVideoAsync(
        SocialAccount account, SocialToken token, string videoId, string? actorUserId, CancellationToken ct = default)
    {
        var uploader = _services.GetKeyedService<ISocialVideoUploader>(account.Platform);
        if (uploader is null)
            return Result<SocialVideoOnNetwork>.Failure($"GeekSocial cannot upload a video to {account.Platform}.", SocialFailureCodes.NotSupported);

        var result = await uploader.FindAsync(account, token, videoId, ct).ConfigureAwait(false);
        if (result.IsSuccess)
            await AuditAsync(account, ActionKinds.Publish, true, null, null, videoId, null, actorUserId, ct).ConfigureAwait(false);
        else
            _logger.LogError("A video on {Platform} for account {AccountId} was not found: {Code}. {Error}", account.Platform, account.Id, result.ErrorCode, result.Error);
        await RequireReconnectIfRefusedAsync(account, result.ErrorCode, result.Error, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>Opens a thumbnail's upload. Like a video's, nothing is on the platform until the person's browser sends the file.</summary>
    public async Task<Result<SocialVideoUploadStart>> StartThumbnailAsync(
        SocialAccount account, SocialToken token, SocialThumbnailRequest request, CancellationToken ct = default)
    {
        var uploader = _services.GetKeyedService<ISocialVideoUploader>(account.Platform);
        if (uploader is null)
            return Result<SocialVideoUploadStart>.Failure($"GeekSocial cannot upload a video to {account.Platform}.", SocialFailureCodes.NotSupported);

        var result = await uploader.StartThumbnailAsync(account, token, request, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            _logger.LogError("A thumbnail on {Platform} for account {AccountId} was not opened: {Code}. {Error}", account.Platform, account.Id, result.ErrorCode, result.Error);
        await RequireReconnectIfRefusedAsync(account, result.ErrorCode, result.Error, ct).ConfigureAwait(false);
        return result;
    }

    public async Task<Result<SocialReactionResult>> ReactAsync(
        SocialAccount account, SocialToken token, SocialReactionRequest request, string? actorUserId, CancellationToken ct = default)
    {
        var writer = _services.GetKeyedService<ISocialEngagementWriter>(account.Platform);
        if (writer is null)
            return NoWriter<SocialReactionResult>(account, ActionKinds.React);

        var result = await writer.ReactAsync(account, token, request, ct).ConfigureAwait(false);
        await AuditAsync(account, ActionKinds.React, result.IsSuccess, result.ErrorCode, result.Error,
            result.IsSuccess ? result.Value!.PlatformReactionId ?? request.PlatformTargetId : null, null, actorUserId, ct).ConfigureAwait(false);
        await RequireReconnectIfRefusedAsync(account, result.ErrorCode, result.Error, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Marks the account reconnect_required when the platform refused its token or a Meta permission (codes 10, 200-299).
    /// A mark that cannot be stored is logged as an error and does not change what is returned: the caller already has the platform's refusal.
    /// </summary>
    private async Task RequireReconnectIfRefusedAsync(SocialAccount account, string? code, string? error, CancellationToken ct)
    {
        if (!MetaGraphClient.IsAuthOrPermissionRefusal(code, error))
            return;

        var marked = await _store.MarkReconnectRequiredAsync(account.TenantId, account.Id, ct).ConfigureAwait(false);
        if (!marked.IsSuccess)
        {
            _logger.LogError("{Platform} refused the token or permission of account {AccountId} and it could not be marked reconnect_required: {Code}.",
                account.Platform, account.Id, marked.ErrorCode);
            return;
        }

        _logger.LogWarning("{Platform} refused the token or permission of account {AccountId} ({Code}), which now needs reconnecting.", account.Platform, account.Id, code);
        await _realtime.AccountChangedAsync(account.TenantId, account.Id, SocialAccountStatuses.ReconnectRequired, ct).ConfigureAwait(false);
    }

    private Result<T> NoWriter<T>(SocialAccount account, string action)
    {
        _logger.LogError("No {Action} writer is registered for {Platform}; nothing was sent for account {AccountId}.",
            action, account.Platform, account.Id);
        return Result<T>.Failure($"GeekSocial cannot {action} on {account.Platform} yet.", SocialFailureCodes.NotConfigured);
    }

    private async Task AuditAsync(
        SocialAccount account, string action, bool succeeded, string? code, string? error,
        string? platformObjectId, Guid? draftId, string? actorUserId, CancellationToken ct)
    {
        var failureCode = succeeded ? null : SocialFailureCodes.IsKnown(code) ? code : SocialFailureCodes.PlatformRejected;
        var outcome = succeeded
            ? ActionOutcomes.Succeeded
            : failureCode == SocialFailureCodes.OutcomeUnknown ? ActionOutcomes.OutcomeUnknown : ActionOutcomes.Failed;

        if (!succeeded)
        {
            // The writers' messages name status codes and Meta trace ids, never a body, a token or a person.
            _logger.LogError("{Action} on {Platform} for account {AccountId} failed: {Code}. {Error}",
                action, account.Platform, account.Id, failureCode, error);
        }

        var stored = await _store.RecordAuditAsync(account.TenantId, new ActionAudit
        {
            AccountId = account.Id,
            Platform = account.Platform,
            Action = action,
            Outcome = outcome,
            PlatformObjectId = platformObjectId,
            ReplyDraftId = draftId,
            FailureCode = failureCode,
            FailureDetail = succeeded ? null : Shorten(error),
            ActorUserId = actorUserId,
            OccurredAt = _clock.GetUtcNow().UtcDateTime,
        }, ct).ConfigureAwait(false);

        if (!stored.IsSuccess)
        {
            _logger.LogError(
                "The audit row for {Action} on account {AccountId} (outcome {Outcome}) could not be stored: {Code}. The platform call stands.",
                action, account.Id, outcome, stored.ErrorCode);
        }
    }

    private static string? Shorten(string? text) =>
        text is null ? null : text.Length <= 500 ? text : text[..500];
}
