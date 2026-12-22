using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Inbox;

/// <summary>LinkedIn Standard-tier webhook challenge response payload (<c>challengeCode</c> + HMAC hex).</summary>
public sealed record LinkedInChallengeAnswer(string ChallengeCode, string ChallengeResponse);

/// <summary>Routes verified Meta (FB + IG) and LinkedIn Organization webhooks into <c>geek_publishing</c> inbox tables.</summary>
public interface IInboxWebhookIngestor
{
    Result<bool> VerifyMetaSignature(byte[] rawBody, IReadOnlyDictionary<string, string> headers);

    Task<Result<int>> IngestMetaWebhookAsync(byte[] rawBody, CancellationToken ct);

    Result<LinkedInChallengeAnswer> AnswerLinkedInChallenge(string? challengeCode);

    Result<bool> VerifyLinkedInSignature(byte[] rawBody, string? signatureHeader);

    Task<Result<int>> IngestLinkedInWebhookAsync(byte[] rawBody, CancellationToken ct);
}

public sealed class InboxWebhookIngestor(
    MetaOptions metaOptions,
    LinkedInOptions linkedInOptions,
    IInboxStore inbox,
    IInboxSlaScheduler slaScheduler,
    IPublishingNotifier notifier,
    TimeProvider clock,
    ILogger<InboxWebhookIngestor> logger,
    InboxTriageWake? triageWake = null) : IInboxWebhookIngestor
{
    public const string LinkedInSignatureHeader = "X-LI-Signature";

    public Result<bool> VerifyMetaSignature(byte[] rawBody, IReadOnlyDictionary<string, string> headers)
    {
        if (string.IsNullOrWhiteSpace(metaOptions.AppSecret))
            return Result<bool>.Failure($"{MetaOptions.AppSecretVariable} is not set.", SocialFailureCodes.NotConfigured);

        if (!headers.TryGetValue(MetaEngagementReader.SignatureHeader, out var presented) || string.IsNullOrWhiteSpace(presented))
            return Result<bool>.Failure("X-Hub-Signature-256 header is missing.", SocialFailureCodes.InvalidSignature);

        const string prefix = "sha256=";
        if (!presented.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return Result<bool>.Failure("X-Hub-Signature-256 must start with sha256=.", SocialFailureCodes.InvalidSignature);

        byte[] presentedBytes;
        try
        {
            presentedBytes = Convert.FromHexString(presented[prefix.Length..].Trim());
        }
        catch (FormatException)
        {
            return Result<bool>.Failure("X-Hub-Signature-256 is not valid hex.", SocialFailureCodes.InvalidSignature);
        }

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(metaOptions.AppSecret));
        var computed = hmac.ComputeHash(rawBody);
        if (presentedBytes.Length != computed.Length || !CryptographicOperations.FixedTimeEquals(presentedBytes, computed))
            return Result<bool>.Failure("X-Hub-Signature-256 does not match.", SocialFailureCodes.InvalidSignature);

        return Result<bool>.Success(true);
    }

    public async Task<Result<int>> IngestMetaWebhookAsync(byte[] rawBody, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return Result<int>.Failure("Meta webhook body is not valid JSON.", SocialFailureCodes.InvalidRequest);
        }

        using (doc)
        {
            var root = doc.RootElement;
            var obj = Str(root, "object");
            if (obj is not ("page" or "instagram"))
                return Result<int>.Success(0);

            if (!root.TryGetProperty("entry", out var entries) || entries.ValueKind != JsonValueKind.Array)
                return Result<int>.Success(0);

            var stored = 0;
            foreach (var entry in entries.EnumerateArray())
            {
                var platformAccountId = Str(entry, "id");
                if (string.IsNullOrWhiteSpace(platformAccountId)) continue;

                var platform = obj == "instagram" ? InboxPlatforms.Instagram : InboxPlatforms.Facebook;
                var accounts = await inbox.FindWebhookAccountsAsync(platform, platformAccountId, ct).ConfigureAwait(false);
                if (!accounts.IsSuccess || accounts.Value!.Count == 0) continue;

                if (entry.TryGetProperty("messaging", out var messagingEvents) && messagingEvents.ValueKind == JsonValueKind.Array)
                {
                    foreach (var evt in messagingEvents.EnumerateArray())
                    {
                        stored += await IngestMetaMessagingEventAsync(platform, accounts.Value!, evt, ct).ConfigureAwait(false);
                    }
                }

                if (!entry.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var change in changes.EnumerateArray())
                {
                    var field = Str(change, "field");
                    if (!change.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object)
                        continue;

                    if (platform == InboxPlatforms.Facebook && field == "feed" && Str(value, "item") == "comment")
                    {
                        var verb = Str(value, "verb");
                        if (verb is not (null or "add" or "edited")) continue;
                        var commentId = Str(value, "comment_id");
                        if (string.IsNullOrWhiteSpace(commentId)) continue;
                        var postId = Str(value, "post_id");
                        var parentId = Str(value, "parent_id");
                        var threadKey = !string.IsNullOrWhiteSpace(parentId) && parentId != postId ? parentId! : commentId;
                        var fromId = value.TryGetProperty("from", out var f) ? Str(f, "id") : null;
                        var fromName = value.TryGetProperty("from", out var f2) ? Str(f2, "name") : null;
                        var createdAt = value.TryGetProperty("created_time", out var ts) && ts.TryGetInt64(out var unix)
                            ? DateTimeOffset.FromUnixTimeSeconds(unix)
                            : clock.GetUtcNow();

                        foreach (var target in accounts.Value!)
                        {
                            var isOwn = string.Equals(fromId, target.PlatformAccountId, StringComparison.Ordinal);
                            var upserted = await inbox.UpsertMessageAsync(
                                target.WorkspaceId,
                                new UpsertInboxMessageCommand(
                                    target.AccountId,
                                    InboxPlatforms.Facebook,
                                    threadKey,
                                    commentId,
                                    isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
                                    postId,
                                    fromId,
                                    fromName,
                                    null,
                                    Str(value, "message"),
                                    createdAt),
                                ct).ConfigureAwait(false);
                            if (upserted.IsSuccess)
                            {
                                stored++;
                                await NotifyAndArmSlaAsync(upserted.Value!.Thread, !isOwn && upserted.Value.MessageInserted, ct).ConfigureAwait(false);
                            }
                        }
                    }
                    else if (platform == InboxPlatforms.Instagram && field is ("comments" or "mentions"))
                    {
                        var commentId = Str(value, "id") ?? Str(value, "comment_id");
                        if (string.IsNullOrWhiteSpace(commentId)) continue;
                        var mediaId = value.TryGetProperty("media", out var mediaEl) ? Str(mediaEl, "id") : Str(value, "media_id");
                        var parentId = Str(value, "parent_id");
                        var threadKey = !string.IsNullOrWhiteSpace(parentId) ? parentId! : commentId;
                        var fromId = value.TryGetProperty("from", out var f) ? Str(f, "id") : null;
                        var username = value.TryGetProperty("from", out var f2) ? Str(f2, "username") : Str(value, "username");
                        var createdAt = clock.GetUtcNow();

                        foreach (var target in accounts.Value!)
                        {
                            var isOwn = string.Equals(fromId, target.PlatformAccountId, StringComparison.Ordinal);
                            var upserted = await inbox.UpsertMessageAsync(
                                target.WorkspaceId,
                                new UpsertInboxMessageCommand(
                                    target.AccountId,
                                    InboxPlatforms.Instagram,
                                    threadKey,
                                    commentId,
                                    isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
                                    mediaId,
                                    fromId,
                                    username,
                                    null,
                                    Str(value, "text"),
                                    createdAt),
                                ct).ConfigureAwait(false);
                            if (upserted.IsSuccess)
                            {
                                stored++;
                                await NotifyAndArmSlaAsync(upserted.Value!.Thread, !isOwn && upserted.Value.MessageInserted, ct).ConfigureAwait(false);
                            }
                        }
                    }
                }
            }

            return Result<int>.Success(stored);
        }
    }

    private async Task<int> IngestMetaMessagingEventAsync(
        string platform,
        IReadOnlyList<WebhookAccountTarget> targets,
        JsonElement evt,
        CancellationToken ct)
    {
        var senderId = evt.TryGetProperty("sender", out var sender) ? Str(sender, "id") : null;
        var recipientId = evt.TryGetProperty("recipient", out var recipient) ? Str(recipient, "id") : null;
        if (string.IsNullOrWhiteSpace(senderId) && string.IsNullOrWhiteSpace(recipientId))
            return 0;

        var timestamp = evt.TryGetProperty("timestamp", out var tsEl) && tsEl.TryGetInt64(out var unixMs)
            ? DateTimeOffset.FromUnixTimeMilliseconds(unixMs)
            : clock.GetUtcNow();

        if (!evt.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
            return 0;

        var mid = Str(message, "mid");
        if (string.IsNullOrWhiteSpace(mid))
            return 0;

        var isEcho = message.TryGetProperty("is_echo", out var echoEl) && echoEl.ValueKind == JsonValueKind.True;
        var text = Str(message, "text");
        var messageKind = InboxMessageKinds.Text;
        var attachmentsJson = "[]";
        if (message.TryGetProperty("attachments", out var attEl) && attEl.ValueKind == JsonValueKind.Array && attEl.GetArrayLength() > 0)
        {
            var sanitized = new List<object>();
            foreach (var att in attEl.EnumerateArray())
            {
                var attType = Str(att, "type") ?? "file";
                string? url = null;
                string? title = null;
                if (att.TryGetProperty("payload", out var payload) && payload.ValueKind == JsonValueKind.Object)
                {
                    url = Str(payload, "url");
                    title = Str(payload, "title");
                }
                sanitized.Add(new { type = attType, url, title });
            }
            attachmentsJson = JsonSerializer.Serialize(sanitized);
            if (string.IsNullOrWhiteSpace(text))
            {
                messageKind = InboxMessageKinds.Attachment;
            }
        }
        else if (string.IsNullOrWhiteSpace(text))
        {
            messageKind = InboxMessageKinds.Unsupported;
        }

        var count = 0;
        foreach (var target in targets)
        {
            var isOwn = isEcho || string.Equals(senderId, target.PlatformAccountId, StringComparison.Ordinal);
            var participantId = isOwn ? recipientId : senderId;
            if (string.IsNullOrWhiteSpace(participantId))
                continue;

            var threadKey = $"dm:{participantId}";
            var upserted = await inbox.UpsertMessageAsync(
                target.WorkspaceId,
                new UpsertInboxMessageCommand(
                    AccountId: target.AccountId,
                    Platform: platform,
                    ExternalThreadId: threadKey,
                    ExternalMessageId: mid,
                    Direction: isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
                    ExternalPostId: null,
                    AuthorExternalId: senderId,
                    AuthorDisplayName: null,
                    AuthorHeadline: null,
                    BodyText: text,
                    CreatedAtPlatform: timestamp,
                    ChannelType: InboxChannelTypes.Dm,
                    ParticipantExternalId: participantId,
                    ParticipantDisplayName: null,
                    MessageKind: messageKind,
                    AttachmentsJson: attachmentsJson,
                    DeliveryStatus: isOwn ? InboxDeliveryStatuses.Sent : null),
                ct).ConfigureAwait(false);

            if (upserted.IsSuccess)
            {
                count++;
                await NotifyAndArmSlaAsync(upserted.Value!.Thread, !isOwn && upserted.Value.MessageInserted, ct).ConfigureAwait(false);
            }
        }

        return count;
    }

    public Result<LinkedInChallengeAnswer> AnswerLinkedInChallenge(string? challengeCode)
    {
        if (string.IsNullOrWhiteSpace(linkedInOptions.ClientSecret))
            return Result<LinkedInChallengeAnswer>.Failure($"{LinkedInOptions.ClientSecretVariable} is not set.", SocialFailureCodes.NotConfigured);

        if (string.IsNullOrWhiteSpace(challengeCode) || challengeCode.Length > 256 || challengeCode.Any(char.IsControl))
            return Result<LinkedInChallengeAnswer>.Failure("challengeCode is missing or invalid.", SocialFailureCodes.InvalidRequest);

        var code = challengeCode.Trim();
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(linkedInOptions.ClientSecret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(code));
        var hex = Convert.ToHexString(hash).ToLowerInvariant();
        return Result<LinkedInChallengeAnswer>.Success(new LinkedInChallengeAnswer(code, hex));
    }

    public Result<bool> VerifyLinkedInSignature(byte[] rawBody, string? signatureHeader)
    {
        if (string.IsNullOrWhiteSpace(linkedInOptions.ClientSecret))
            return Result<bool>.Failure($"{LinkedInOptions.ClientSecretVariable} is not set.", SocialFailureCodes.NotConfigured);

        if (string.IsNullOrWhiteSpace(signatureHeader))
            return Result<bool>.Failure("X-LI-Signature header is missing.", SocialFailureCodes.InvalidSignature);

        const string prefix = "hmacsha256=";
        if (!signatureHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return Result<bool>.Failure("X-LI-Signature must start with hmacsha256=.", SocialFailureCodes.InvalidSignature);

        byte[] presentedBytes;
        try
        {
            presentedBytes = Convert.FromHexString(signatureHeader[prefix.Length..].Trim());
        }
        catch (FormatException)
        {
            return Result<bool>.Failure("X-LI-Signature is not valid hex.", SocialFailureCodes.InvalidSignature);
        }

        // LinkedIn Webhooks spec: HMAC-SHA256(clientSecret, "hmacsha256=" + rawBody)
        var secretBytes = Encoding.UTF8.GetBytes(linkedInOptions.ClientSecret);
        var prefixedInput = new byte[prefix.Length + rawBody.Length];
        Encoding.UTF8.GetBytes(prefix, prefixedInput);
        Buffer.BlockCopy(rawBody, 0, prefixedInput, prefix.Length, rawBody.Length);

        using var hmac = new HMACSHA256(secretBytes);
        var computed = hmac.ComputeHash(prefixedInput);
        if (presentedBytes.Length == computed.Length && CryptographicOperations.FixedTimeEquals(presentedBytes, computed))
            return Result<bool>.Success(true);

        return Result<bool>.Failure("X-LI-Signature does not match.", SocialFailureCodes.InvalidSignature);
    }

    public async Task<Result<int>> IngestLinkedInWebhookAsync(byte[] rawBody, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(rawBody);
        }
        catch (JsonException)
        {
            return Result<int>.Failure("LinkedIn webhook body is not valid JSON.", SocialFailureCodes.InvalidRequest);
        }

        using (doc)
        {
            var root = doc.RootElement;
            var events = root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray().ToList()
                : [root];

            var stored = 0;
            foreach (var ev in events)
            {
                if (ev.ValueKind != JsonValueKind.Object) continue;
                var orgUrn = Str(ev, "organization") ?? Str(ev, "entity");
                if (string.IsNullOrWhiteSpace(orgUrn)) continue;

                var orgId = orgUrn.StartsWith("urn:li:organization:", StringComparison.Ordinal)
                    ? orgUrn["urn:li:organization:".Length..]
                    : orgUrn;

                var targets = await inbox.FindWebhookAccountsAsync(InboxPlatforms.LinkedInOrganization, orgId, ct).ConfigureAwait(false);
                if (!targets.IsSuccess || targets.Value!.Count == 0)
                {
                    targets = await inbox.FindWebhookAccountsAsync(InboxPlatforms.LinkedInOrganization, orgUrn, ct).ConfigureAwait(false);
                    if (!targets.IsSuccess || targets.Value!.Count == 0) continue;
                }

                var commentUrn = Str(ev, "commentUrn") ?? Str(ev, "activityId") ?? Str(ev, "id");
                if (string.IsNullOrWhiteSpace(commentUrn)) continue;
                var postUrn = Str(ev, "sourceEntity") ?? Str(ev, "postUrn");
                var actor = Str(ev, "actor");
                var body = Str(ev, "text")
                    ?? (ev.TryGetProperty("message", out var msgEl) && msgEl.ValueKind == JsonValueKind.Object ? Str(msgEl, "text") : null);
                var createdAt = ev.TryGetProperty("lastModifiedAt", out var msEl) && msEl.TryGetInt64(out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms)
                    : clock.GetUtcNow();

                foreach (var target in targets.Value!)
                {
                    var isOwn = string.Equals(actor, orgUrn, StringComparison.Ordinal);
                    var upserted = await inbox.UpsertMessageAsync(
                        target.WorkspaceId,
                        new UpsertInboxMessageCommand(
                            target.AccountId,
                            InboxPlatforms.LinkedInOrganization,
                            commentUrn,
                            commentUrn,
                            isOwn ? InboxMessageDirections.Outbound : InboxMessageDirections.Inbound,
                            postUrn,
                            actor,
                            Str(ev, "actorName"),
                            Str(ev, "actorHeadline"),
                            body,
                            createdAt),
                        ct).ConfigureAwait(false);

                    if (upserted.IsSuccess)
                    {
                        stored++;
                        await NotifyAndArmSlaAsync(upserted.Value!.Thread, !isOwn && upserted.Value.MessageInserted, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        logger.LogWarning("Could not store LinkedIn webhook inbox message {CommentUrn}: {Error}", commentUrn, upserted.Error);
                    }
                }
            }

            return Result<int>.Success(stored);
        }
    }

    private async Task NotifyAndArmSlaAsync(InboxThread thread, bool wakeTriage, CancellationToken ct)
    {
        if (InboxThreadStatuses.IsActiveForSla(thread.Status) && thread.SlaDueAt is { } dueAt && thread.SlaBreachedAt is null)
            slaScheduler.WatchThread(thread.Id, dueAt);
        await notifier.InboxThreadUpdatedAsync(thread.WorkspaceId, thread.Id, thread.Status, ct).ConfigureAwait(false);
        if (wakeTriage)
            triageWake?.Enqueue(thread.WorkspaceId, thread.Id);
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
