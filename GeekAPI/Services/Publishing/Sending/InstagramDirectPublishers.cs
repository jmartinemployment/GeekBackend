using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// Shared container creation, bounded processing wait, and publishing flow for Meta's Instagram API with
/// Instagram Login (<c>graph.instagram.com/v21.0</c>). Publishes single images, multi-image carousels
/// (2-10 slides), and Reels directly to Instagram Creator/Business accounts without a Facebook Page.
/// </summary>
internal static class InstagramDirectPublishing
{
    private const int MaxStatusChecks = 15;
    private static readonly TimeSpan StatusDelay = TimeSpan.FromSeconds(2);

    public static async Task<Result<(UsableAccount Usable, InstagramDirectClient Client, ISocialAccountStore Accounts)>> OpenAsync(
        IServiceProvider services,
        PostForSending post,
        CancellationToken ct)
    {
        var tokens = services.GetRequiredService<AccountTokenProvider>();
        var usable = await tokens.GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess)
            return Result<(UsableAccount, InstagramDirectClient, ISocialAccountStore)>.Failure(usable.Error!, usable.ErrorCode!);
        if (string.IsNullOrWhiteSpace(usable.Value!.Account.PlatformAccountId))
            return Result<(UsableAccount, InstagramDirectClient, ISocialAccountStore)>.Failure("The Instagram account has no platform id.", SocialFailureCodes.InvalidRequest);
        return Result<(UsableAccount, InstagramDirectClient, ISocialAccountStore)>.Success(
            (usable.Value, services.GetRequiredService<InstagramDirectClient>(), services.GetRequiredService<ISocialAccountStore>()));
    }

    public static async Task<PublishOutcome> CreateAndPublishSingleAsync(
        IServiceProvider services,
        PostForSending post,
        IReadOnlyList<KeyValuePair<string, string>> fields,
        CancellationToken ct)
    {
        var opened = await OpenAsync(services, post, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var (usable, client, accounts) = opened.Value;

        var token = usable.AccessToken.Reveal();
        var userId = Uri.EscapeDataString(usable.Account.PlatformAccountId);
        var form = new List<KeyValuePair<string, string>>(fields)
        {
            new("access_token", token),
        };

        var created = await client.PostFormAsync(
            InstagramDirectClient.Versioned($"{userId}/media"),
            form,
            outcomeMayBeUnknown: false,
            ct).ConfigureAwait(false);
        if (!created.IsSuccess)
        {
            await MarkIfAuthRefusedAsync(accounts, usable.Account, created.ErrorCode, created.Error, ct).ConfigureAwait(false);
            return PublishFailures.NotSent($"Instagram refused to prepare the post. {created.Error}");
        }

        var creationId = StringOf(created.Value, "id");
        if (creationId is null)
            return PublishFailures.NotSent("Instagram prepared the media container without returning an id.");

        var ready = await WaitForContainerAsync(client, creationId, token, ct).ConfigureAwait(false);
        if (!ready.IsSuccess)
            return ready.ErrorCode == PostFailureKinds.StillProcessing
                ? PublishOutcome.Failed(ready.Error!, PostFailureKinds.StillProcessing)
                : PublishFailures.NotSent(ready.Error!);

        return await PublishContainerAsync(client, accounts, usable.Account, userId, creationId, token, ct).ConfigureAwait(false);
    }

    public static async Task<PublishOutcome> PublishContainerAsync(
        InstagramDirectClient client,
        ISocialAccountStore accounts,
        SocialAccountTokens account,
        string escapedUserId,
        string creationId,
        string token,
        CancellationToken ct)
    {
        var published = await client.PostFormAsync(
            InstagramDirectClient.Versioned($"{escapedUserId}/media_publish"),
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
                ? PublishFailures.MaybeSent("Instagram", $"Publishing to Instagram ended without a clear answer. {published.Error}")
                : PublishFailures.NotSent($"Instagram refused to publish the post. {published.Error}");
        }

        var postId = StringOf(published.Value, "id");
        return postId is not null
            ? PublishOutcome.Done(postId)
            : PublishFailures.MaybeSent("Instagram", "Instagram accepted the publish call and returned no post id.");
    }

    public static async Task<Result<bool>> WaitForContainerAsync(
        InstagramDirectClient client,
        string containerId,
        string token,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxStatusChecks; attempt++)
        {
            var check = await client.GetAsync(
                InstagramDirectClient.Versioned($"{Uri.EscapeDataString(containerId)}?fields=status_code,status&access_token={Uri.EscapeDataString(token)}"),
                ct).ConfigureAwait(false);
            if (!check.IsSuccess)
            {
                if (attempt + 1 < MaxStatusChecks)
                {
                    await Task.Delay(StatusDelay, ct).ConfigureAwait(false);
                    continue;
                }
                return Result<bool>.Failure($"Instagram could not confirm media status. {check.Error}", PostFailureKinds.StillProcessing);
            }

            var status = StringOf(check.Value, "status_code")?.ToUpperInvariant();
            if (status is "FINISHED" or "PUBLISHED")
                return Result<bool>.Success(true);
            if (status is "ERROR" or "EXPIRED")
            {
                var detail = StringOf(check.Value, "status");
                return Result<bool>.Failure(
                    string.IsNullOrWhiteSpace(detail)
                        ? $"Instagram media processing failed ({status})."
                        : $"Instagram media processing failed ({status}): {detail}",
                    SocialFailureCodes.InvalidRequest);
            }

            if (attempt + 1 < MaxStatusChecks)
                await Task.Delay(StatusDelay, ct).ConfigureAwait(false);
        }

        return Result<bool>.Failure("Instagram is still processing the media. Try Send now again in a moment.", PostFailureKinds.StillProcessing);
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
            var reason = string.IsNullOrWhiteSpace(error) ? "Instagram refused the account token. Connect Instagram again." : error;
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

public sealed class InstagramDirectGraphicPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.InstagramDirect && postType == PostTypes.Graphic;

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
        var caption = post.Post.BodyText?.Trim();
        if (!string.IsNullOrWhiteSpace(caption))
            fields.Add(new KeyValuePair<string, string>("caption", caption));

        await using var scope = scopes.CreateAsyncScope();
        return await InstagramDirectPublishing.CreateAndPublishSingleAsync(scope.ServiceProvider, post, fields, ct).ConfigureAwait(false);
    }
}

public sealed class InstagramDirectReelPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.InstagramDirect && postType == PostTypes.ShortVideo;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        var fetch = MetaPosts.FetchAddress(media, signer, post.Post);
        if (!fetch.IsSuccess) return PublishFailures.NotSent(fetch.Error!);

        var fields = new List<KeyValuePair<string, string>>
        {
            new("media_type", "REELS"),
            new("video_url", fetch.Value!.AbsoluteUri),
        };
        var caption = post.Post.BodyText?.Trim();
        if (!string.IsNullOrWhiteSpace(caption))
            fields.Add(new KeyValuePair<string, string>("caption", caption));

        await using var scope = scopes.CreateAsyncScope();
        return await InstagramDirectPublishing.CreateAndPublishSingleAsync(scope.ServiceProvider, post, fields, ct).ConfigureAwait(false);
    }
}

public sealed class InstagramDirectCarouselPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.InstagramDirect && postType == PostTypes.CarouselImages;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (!media.Configured) return PublishFailures.NotSent(RepurposingMediaSettings.Unconfigured);
        var slideIds = post.Post.SlideMediaIds;
        if (slideIds is null || slideIds.Count < 2 || slideIds.Count > 10)
            return PublishFailures.NotSent("An Instagram carousel requires between 2 and 10 slide images.");

        await using var scope = scopes.CreateAsyncScope();
        var opened = await InstagramDirectPublishing.OpenAsync(scope.ServiceProvider, post, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var (usable, client, accounts) = opened.Value;

        var token = usable.AccessToken.Reveal();
        var userId = Uri.EscapeDataString(usable.Account.PlatformAccountId);
        var childIds = new List<string>(slideIds.Count);

        foreach (var slideMediaId in slideIds)
        {
            var slideUrl = signer.CreateFetchAddress(post.Post.WorkspaceId, slideMediaId).Address.AbsoluteUri;
            var child = await client.PostFormAsync(
                InstagramDirectClient.Versioned($"{userId}/media"),
                [
                    new KeyValuePair<string, string>("image_url", slideUrl),
                    new KeyValuePair<string, string>("is_carousel_item", "true"),
                    new KeyValuePair<string, string>("access_token", token),
                ],
                outcomeMayBeUnknown: false,
                ct).ConfigureAwait(false);
            if (!child.IsSuccess)
            {
                await InstagramDirectPublishing.MarkIfAuthRefusedAsync(accounts, usable.Account, child.ErrorCode, child.Error, ct).ConfigureAwait(false);
                return PublishFailures.NotSent($"Instagram refused a carousel slide image. {child.Error}");
            }

            var childId = InstagramDirectPublishing.StringOf(child.Value, "id");
            if (childId is null)
                return PublishFailures.NotSent("Instagram created a carousel slide without returning an id.");
            childIds.Add(childId);
        }

        var parentForm = new List<KeyValuePair<string, string>>
        {
            new("media_type", "CAROUSEL"),
            new("children", string.Join(",", childIds)),
            new("access_token", token),
        };
        var caption = post.Post.BodyText?.Trim();
        if (!string.IsNullOrWhiteSpace(caption))
            parentForm.Add(new KeyValuePair<string, string>("caption", caption));

        var parent = await client.PostFormAsync(
            InstagramDirectClient.Versioned($"{userId}/media"),
            parentForm,
            outcomeMayBeUnknown: false,
            ct).ConfigureAwait(false);
        if (!parent.IsSuccess)
        {
            await InstagramDirectPublishing.MarkIfAuthRefusedAsync(accounts, usable.Account, parent.ErrorCode, parent.Error, ct).ConfigureAwait(false);
            return PublishFailures.NotSent($"Instagram refused to create the carousel container. {parent.Error}");
        }

        var parentId = InstagramDirectPublishing.StringOf(parent.Value, "id");
        if (parentId is null)
            return PublishFailures.NotSent("Instagram created the carousel container without returning an id.");

        var ready = await InstagramDirectPublishing.WaitForContainerAsync(client, parentId, token, ct).ConfigureAwait(false);
        if (!ready.IsSuccess)
            return ready.ErrorCode == PostFailureKinds.StillProcessing
                ? PublishOutcome.Failed(ready.Error!, PostFailureKinds.StillProcessing)
                : PublishFailures.NotSent(ready.Error!);

        return await InstagramDirectPublishing.PublishContainerAsync(client, accounts, usable.Account, userId, parentId, token, ct).ConfigureAwait(false);
    }
}
