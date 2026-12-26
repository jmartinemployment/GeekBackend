using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// Shared container creation, bounded processing wait, and publishing flow for Meta's Threads API
/// (<c>graph.threads.net/v1.0</c>). Supports text posts, single images, multi-image carousels (2-10 slides),
/// and short videos. Signed media-server fetch URLs travel only in POST bodies and are never logged.
/// </summary>
internal static class ThreadsPublishing
{
    private const int MaxStatusChecks = 15;
    private static readonly TimeSpan StatusDelay = TimeSpan.FromSeconds(2);

    public static string ComposeCaption(Post post)
    {
        var text = post.BodyText?.Trim() ?? string.Empty;
        var link = UtmLinkBuilder.Build(post.LinkUrl, post.UtmParamsJson, post.Platform, post.DraftId);
        if (string.IsNullOrWhiteSpace(link)) return text;
        return string.IsNullOrWhiteSpace(text) ? link : $"{text}\n\n{link}";
    }

    public static async Task<Result<(UsableAccount Usable, ThreadsClient Client, ISocialAccountStore Accounts)>> OpenAsync(
        IServiceProvider services,
        PostForSending post,
        CancellationToken ct)
    {
        var tokens = services.GetRequiredService<AccountTokenProvider>();
        var usable = await tokens.GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
            return Result<(UsableAccount, ThreadsClient, ISocialAccountStore)>.Failure(usable.Error!, usable.ErrorCode!);
        if (string.IsNullOrWhiteSpace(usable.Value!.Account.PlatformAccountId))
            return Result<(UsableAccount, ThreadsClient, ISocialAccountStore)>.Failure("The Threads account has no platform id.", SocialFailureCodes.InvalidRequest);
        return Result<(UsableAccount, ThreadsClient, ISocialAccountStore)>.Success(
            (usable.Value, services.GetRequiredService<ThreadsClient>(), services.GetRequiredService<ISocialAccountStore>()));
    }

    public static async Task<PublishOutcome> CreateAndPublishSingleAsync(
        IServiceProvider services,
        PostForSending post,
        string mediaType,
        IReadOnlyList<KeyValuePair<string, string>> extraFields,
        bool waitForProcessing,
        CancellationToken ct)
    {
        var opened = await OpenAsync(services, post, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var (usable, client, accounts) = opened.Value;

        var token = usable.AccessToken.Reveal();
        var userId = Uri.EscapeDataString(usable.Account.PlatformAccountId);
        var form = new List<KeyValuePair<string, string>>
        {
            new("media_type", mediaType),
            new("access_token", token),
        };
        form.AddRange(extraFields);

        var created = await client.PostFormAsync(
            ThreadsClient.Versioned($"{userId}/threads"),
            form,
            outcomeMayBeUnknown: false,
            ct).ConfigureAwait(false);
        if (!created.IsSuccess)
        {
            await MarkIfAuthRefusedAsync(accounts, usable.Account, created.ErrorCode, created.Error, ct).ConfigureAwait(false);
            return PublishFailures.NotSent($"Threads refused to prepare the post. {created.Error}");
        }

        var creationId = StringOf(created.Value, "id");
        if (creationId is null)
            return PublishFailures.NotSent("Threads prepared the post container without returning an id.");

        if (waitForProcessing)
        {
            var ready = await WaitForContainerAsync(client, creationId, token, ct).ConfigureAwait(false);
            if (!ready.IsSuccess)
                return ready.ErrorCode == PostFailureKinds.StillProcessing
                    ? PublishOutcome.Failed(ready.Error!, PostFailureKinds.StillProcessing)
                    : PublishFailures.NotSent(ready.Error!);
        }

        return await PublishContainerAsync(client, accounts, usable.Account, userId, creationId, token, ct).ConfigureAwait(false);
    }

    public static async Task<PublishOutcome> PublishContainerAsync(
        ThreadsClient client,
        ISocialAccountStore accounts,
        SocialAccountTokens account,
        string escapedUserId,
        string creationId,
        string token,
        CancellationToken ct)
    {
        var published = await client.PostFormAsync(
            ThreadsClient.Versioned($"{escapedUserId}/threads_publish"),
            [
                new KeyValuePair<string, string>("creation_id", creationId),
                new KeyValuePair<string, string>("access_token", token),
            ],
            outcomeMayBeUnknown: true,
            ct).ConfigureAwait(false);

        if (!published.IsSuccess)
        {
            await MarkIfAuthRefusedAsync(accounts, account, published.ErrorCode, published.Error, ct).ConfigureAwait(false);
            return published.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent("Threads", $"Publishing to Threads ended without a clear answer. {published.Error}")
                : PublishFailures.NotSent($"Threads refused to publish the post. {published.Error}");
        }

        var postId = StringOf(published.Value, "id");
        return postId is not null
            ? PublishOutcome.Done(postId)
            : PublishFailures.MaybeSent("Threads", "Threads accepted the publish call and returned no post id.");
    }

    public static async Task<Result<bool>> WaitForContainerAsync(
        ThreadsClient client,
        string containerId,
        string token,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxStatusChecks; attempt++)
        {
            var check = await client.GetAsync(
                ThreadsClient.Versioned($"{Uri.EscapeDataString(containerId)}?fields=status,error_message&access_token={Uri.EscapeDataString(token)}"),
                ct).ConfigureAwait(false);
            if (!check.IsSuccess)
            {
                if (attempt + 1 < MaxStatusChecks)
                {
                    await Task.Delay(StatusDelay, ct).ConfigureAwait(false);
                    continue;
                }
                return Result<bool>.Failure($"Threads could not confirm media status. {check.Error}", PostFailureKinds.StillProcessing);
            }

            var status = StringOf(check.Value, "status")?.ToUpperInvariant();
            if (status is "FINISHED" or "PUBLISHED")
                return Result<bool>.Success(true);
            if (status is "ERROR" or "EXPIRED")
            {
                var detail = StringOf(check.Value, "error_message");
                return Result<bool>.Failure(
                    string.IsNullOrWhiteSpace(detail)
                        ? $"Threads media processing failed ({status})."
                        : $"Threads media processing failed ({status}): {detail}",
                    SocialFailureCodes.InvalidRequest);
            }

            if (attempt + 1 < MaxStatusChecks)
                await Task.Delay(StatusDelay, ct).ConfigureAwait(false);
        }

        return Result<bool>.Failure("Threads is still processing the media. Try Send now again in a moment.", PostFailureKinds.StillProcessing);
    }

    public static async Task MarkIfAuthRefusedAsync(
        ISocialAccountStore accounts,
        SocialAccountTokens account,
        string? errorCode,
        string? error,
        CancellationToken ct)
    {
        if (errorCode is SocialFailureCodes.TokenInvalid or SocialFailureCodes.Forbidden)
        {
            var reason = string.IsNullOrWhiteSpace(error) ? "Threads refused the account token. Connect Threads again." : error;
            await accounts.MarkNeedsReconnectAsync(account.Id, new SocialAccountProblemCommand(reason), ct).ConfigureAwait(false);
        }
    }

    public static string? StringOf(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out var prop)
        && prop.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(prop.GetString())
            ? prop.GetString()!.Trim()
            : null;
}

public sealed class ThreadsTextPostPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Threads && postType == PostTypes.AuthorityPost;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        var text = ThreadsPublishing.ComposeCaption(post.Post);
        if (string.IsNullOrWhiteSpace(text)) return PublishFailures.NotSent("The Threads post has no text.");

        await using var scope = scopes.CreateAsyncScope();
        return await ThreadsPublishing.CreateAndPublishSingleAsync(
            scope.ServiceProvider,
            post,
            mediaType: "TEXT",
            extraFields: [new KeyValuePair<string, string>("text", text)],
            waitForProcessing: false,
            ct).ConfigureAwait(false);
    }
}

public sealed class ThreadsGraphicPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Threads && postType == PostTypes.Graphic;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        var fetch = MetaPosts.FetchAddress(media, signer, post.Post);
        if (!fetch.IsSuccess) return PublishFailures.NotSent(fetch.Error!);

        var fields = new List<KeyValuePair<string, string>>
        {
            new("image_url", fetch.Value!.AbsoluteUri),
        };
        var text = ThreadsPublishing.ComposeCaption(post.Post);
        if (!string.IsNullOrWhiteSpace(text))
            fields.Add(new KeyValuePair<string, string>("text", text));

        await using var scope = scopes.CreateAsyncScope();
        return await ThreadsPublishing.CreateAndPublishSingleAsync(
            scope.ServiceProvider,
            post,
            mediaType: "IMAGE",
            extraFields: fields,
            waitForProcessing: true,
            ct).ConfigureAwait(false);
    }
}

public sealed class ThreadsShortVideoPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Threads && postType == PostTypes.ShortVideo;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (!media.Configured) return PublishFailures.NotSent(RepurposingMediaSettings.Unconfigured);
        if (post.Post.MediaId is not { } mediaId) return PublishFailures.NotSent("The video post names no file on the media server.");
        var videoUrl = signer.CreateFetchAddress(post.Post.WorkspaceId, mediaId).Address.AbsoluteUri;

        var fields = new List<KeyValuePair<string, string>>
        {
            new("video_url", videoUrl),
        };
        var text = ThreadsPublishing.ComposeCaption(post.Post);
        if (!string.IsNullOrWhiteSpace(text))
            fields.Add(new KeyValuePair<string, string>("text", text));

        await using var scope = scopes.CreateAsyncScope();
        return await ThreadsPublishing.CreateAndPublishSingleAsync(
            scope.ServiceProvider,
            post,
            mediaType: "VIDEO",
            extraFields: fields,
            waitForProcessing: true,
            ct).ConfigureAwait(false);
    }
}

public sealed class ThreadsCarouselPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Threads && postType == PostTypes.CarouselImages;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (!media.Configured) return PublishFailures.NotSent(RepurposingMediaSettings.Unconfigured);
        var slides = post.Post.SlideMediaIds;
        if (slides is null || slides.Count < 2)
            return PublishFailures.NotSent("A Threads carousel requires at least 2 images.");

        await using var scope = scopes.CreateAsyncScope();
        var opened = await ThreadsPublishing.OpenAsync(scope.ServiceProvider, post, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var (usable, client, tokens) = opened.Value;

        var token = usable.AccessToken.Reveal();
        var userId = Uri.EscapeDataString(usable.Account.PlatformAccountId);
        var childIds = new List<string>(slides.Count);

        foreach (var slideId in slides)
        {
            var slideUrl = signer.CreateFetchAddress(post.Post.WorkspaceId, slideId).Address.AbsoluteUri;
            var child = await client.PostFormAsync(
                ThreadsClient.Versioned($"{userId}/threads"),
                [
                    new KeyValuePair<string, string>("media_type", "IMAGE"),
                    new KeyValuePair<string, string>("image_url", slideUrl),
                    new KeyValuePair<string, string>("is_carousel_item", "true"),
                    new KeyValuePair<string, string>("access_token", token),
                ],
                outcomeMayBeUnknown: false,
                ct).ConfigureAwait(false);
            if (!child.IsSuccess)
            {
                await ThreadsPublishing.MarkIfAuthRefusedAsync(tokens, usable.Account, child.ErrorCode, child.Error, ct).ConfigureAwait(false);
                return PublishFailures.NotSent($"Threads refused a carousel image. {child.Error}");
            }

            var childId = ThreadsPublishing.StringOf(child.Value, "id");
            if (childId is null)
                return PublishFailures.NotSent("Threads did not return an id for a carousel image.");
            childIds.Add(childId);
        }

        var parentFields = new List<KeyValuePair<string, string>>
        {
            new("media_type", "CAROUSEL"),
            new("children", string.Join(",", childIds)),
            new("access_token", token),
        };
        var caption = ThreadsPublishing.ComposeCaption(post.Post);
        if (!string.IsNullOrWhiteSpace(caption))
            parentFields.Add(new KeyValuePair<string, string>("text", caption));

        var parent = await client.PostFormAsync(
            ThreadsClient.Versioned($"{userId}/threads"),
            parentFields,
            outcomeMayBeUnknown: false,
            ct).ConfigureAwait(false);
        if (!parent.IsSuccess)
        {
            await ThreadsPublishing.MarkIfAuthRefusedAsync(tokens, usable.Account, parent.ErrorCode, parent.Error, ct).ConfigureAwait(false);
            return PublishFailures.NotSent($"Threads refused to create the carousel container. {parent.Error}");
        }

        var creationId = ThreadsPublishing.StringOf(parent.Value, "id");
        if (creationId is null)
            return PublishFailures.NotSent("Threads did not return an id for the carousel container.");

        var ready = await ThreadsPublishing.WaitForContainerAsync(client, creationId, token, ct).ConfigureAwait(false);
        if (!ready.IsSuccess)
            return ready.ErrorCode == PostFailureKinds.StillProcessing
                ? PublishOutcome.Failed(ready.Error!, PostFailureKinds.StillProcessing)
                : PublishFailures.NotSent(ready.Error!);

        return await ThreadsPublishing.PublishContainerAsync(client, tokens, usable.Account, userId, creationId, token, ct).ConfigureAwait(false);
    }
}
