using System.Globalization;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// What a Facebook Page post and an Instagram graphic share (plans/screens.md, Stage 2 item 6): the graphic's file is fetched by Meta
/// from the media server's one-hour <c>/m/{token}</c> address, as a Reel's clip is, and each post is one attempt. The address carries a
/// signed token: it goes to Meta in the call's body only, and is never logged or put into a failure.
/// </summary>
internal static class MetaPosts
{
    /// <summary>The address Meta fetches the graphic from for the next hour. A media server that is not set up, or a graphic with no file, is refused in words.</summary>
    public static Result<Uri> FetchAddress(RepurposingMediaSettings media, MediaUploadTokenSigner signer, Post post)
    {
        if (!media.Configured) return Result<Uri>.Failure(RepurposingMediaSettings.Unconfigured, StoreFailureCodes.NotConfigured);
        if (post.MediaId is not { } mediaId) return Result<Uri>.Failure("The graphic names no file on the media server.", SocialFailureCodes.InvalidRequest);
        return Result<Uri>.Success(signer.CreateFetchAddress(post.WorkspaceId, mediaId).Address);
    }

    /// <summary>A Page post's id as the Graph API writes one: digits, or a Page's id and a post's joined by an underscore.</summary>
    public static bool IsPostId(string? id) => id is { Length: >= 1 and <= 128 } && id.Split('_') is { Length: 1 or 2 } parts && parts.All(Reels.IsMetaId);

    /// <summary>The outcome of the call that makes a Page post: its id, or why not, in the words a send is answered with.</summary>
    public static PublishOutcome Outcome(Result<JsonElement> answer, string what, Func<JsonElement, string?> idOf)
    {
        if (!answer.IsSuccess)
        {
            return answer.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent("Facebook", $"Posting the {what} to Facebook ended without a clear answer. {answer.Error}")
                : PublishFailures.NotSent($"Facebook refused the {what}. {answer.Error}");
        }

        return idOf(answer.Value) is { } id && IsPostId(id)
            ? PublishOutcome.Done(id)
            : PublishFailures.MaybeSent("Facebook", $"Facebook accepted the {what} and returned no id for it.");
    }
}

/// <summary>
/// An <c>authority_post</c> through a Facebook Page: <c>POST /{page-id}/feed</c> with the post's words as <c>message</c> and its link as
/// <c>link</c>, GeekSocial's <c>MetaPublisher</c> call re-used in place (Facebook reads the link's title and picture from the page
/// itself). A post with no link (its project has no published page) is the message alone. Meta's answer is the post's id.
/// </summary>
public sealed class FacebookTextPostPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    private const string Network = "Facebook";

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Facebook && postType == PostTypes.AuthorityPost;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The post has no text.");

        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;

        var form = new List<KeyValuePair<string, string>> { new("message", post.Post.BodyText.Trim()) };
        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        if (!string.IsNullOrWhiteSpace(link)) form.Add(new("link", link));
        var answer = await session.Graph.PostWriteAsync($"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/feed", session.Token, form, ct)
            .ConfigureAwait(false);
        if (!answer.IsSuccess)
            await session.MarkIfAuthRefusedAsync(answer.ErrorCode, answer.Error, ct).ConfigureAwait(false);
        var outcome = MetaPosts.Outcome(answer, "post", value => Reels.StringOf(value, "id"));
        return outcome.Published && outcome.PlatformPostId is { } postId
            ? await FirstCommentChainer.ChainFacebookAsync(scope.ServiceProvider, session, post.Post, postId, ct).ConfigureAwait(false)
            : outcome;
    }
}

/// <summary>
/// A <c>graphic</c> through a Facebook Page: <c>POST /{page-id}/photos</c> with <c>url</c> (the media server's fetch address for the
/// graphic's JPEG) and <c>caption</c>, GeekSocial's <c>MetaPublisher</c> photo call re-used in place. A photo takes no link of its own,
/// so the graphic's link is put after its caption, where Facebook shows it as a link. Meta's answer names the Page post as
/// <c>post_id</c>, and the photo's own id as <c>id</c>; the post's is kept.
/// </summary>
public sealed class FacebookGraphicPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media, MediaUploadTokenSigner signer) : IPostPublisher
{
    private const string Network = "Facebook";

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Facebook && postType == PostTypes.Graphic;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The graphic has no caption.");
        var address = MetaPosts.FetchAddress(media, signer, post.Post);
        if (!address.IsSuccess) return PublishFailures.NotSent(address.Error!);

        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var caption = string.IsNullOrWhiteSpace(link)
            ? post.Post.BodyText.Trim()
            : $"{post.Post.BodyText.Trim()}\n\n{link}";
        var answer = await session.Graph.PostWriteAsync($"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/photos", session.Token,
        [
            new KeyValuePair<string, string>("url", address.Value!.AbsoluteUri),
            new("caption", caption),
        ], ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            await session.MarkIfAuthRefusedAsync(answer.ErrorCode, answer.Error, ct).ConfigureAwait(false);
        var outcome = MetaPosts.Outcome(answer, "graphic", value => Reels.StringOf(value, "post_id"));
        return outcome.Published && outcome.PlatformPostId is { } postId
            ? await FirstCommentChainer.ChainFacebookAsync(scope.ServiceProvider, session, post.Post, postId, ct).ConfigureAwait(false)
            : outcome;
    }
}

/// <summary>
/// A <c>graphic</c> through an Instagram professional account, in two steps like a Reel's, because Instagram takes time to fetch and
/// process an image after its container is made:
/// <list type="bullet">
/// <item>Prepare, <see cref="PublishTimes.PrepareLead"/> before its time: <c>POST /{ig-user-id}/media</c> with <c>image_url</c> (the media
/// server's fetch address for the JPEG) and the caption makes a container nothing sees, and its id is kept.</item>
/// <item>Publish, at its time: the kept container is used, or, when no preparation happened (a Send now, a post scheduled inside the
/// lead, or a preparation that failed), one is made then. Its <c>status_code</c> is read through
/// <see cref="InstagramContainerReadiness"/> (bounded, a few seconds at most), the account's <c>content_publishing_limit</c> is read, and
/// <c>POST /{ig-user-id}/media_publish</c> with <c>creation_id</c> makes the post.</item>
/// </list>
/// Instagram links no caption, so the link is not sent: the caption points to the bio. Send now never waits for the preparation: a
/// graphic is ready within seconds, so it is made and checked at once.
/// </summary>
public sealed class InstagramGraphicPublisher(
    IServiceScopeFactory scopes,
    RepurposingMediaSettings media,
    MediaUploadTokenSigner signer,
    TimeSpan? statusCheckDelay = null) : IPostPublisher
{
    private const string Network = "Instagram";
    private readonly TimeSpan _statusCheckDelay = statusCheckDelay ?? InstagramContainerReadiness.DefaultDelay;

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Instagram && postType == PostTypes.Graphic;

    public bool NeedsPreparation => true;

    public bool SendNowWaitsForPreparation => false;

    public async Task<string> PrepareAsync(PostForSending post, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) throw new PostPreparationException(opened.Error!);
        var container = await ContainerAsync(opened.Value!, post.Post, ct).ConfigureAwait(false);
        return container.IsSuccess ? container.Value! : throw new PostPreparationException(container.Error!);
    }

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The graphic has no caption.");

        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;
        var accountPath = Uri.EscapeDataString(session.Account.PlatformAccountId);

        var allowance = await InstagramAllowance.CheckAsync(session, accountPath, ct).ConfigureAwait(false);
        if (allowance is not null) return PublishFailures.NotSent(allowance);

        string containerId;
        if (post.Post.PlatformMediaId is { } prepared)
        {
            if (!Reels.IsMetaId(prepared)) return PublishFailures.NotSent("The graphic's kept Instagram container id is not one Meta writes.");
            containerId = prepared;
        }
        else
        {
            var made = await ContainerAsync(session, post.Post, ct).ConfigureAwait(false);
            if (!made.IsSuccess) return PublishFailures.NotSent(made.Error!);
            containerId = made.Value!;
        }

        var ready = await InstagramContainerReadiness.CheckAsync(session, containerId, "graphic", Network, _statusCheckDelay, ct).ConfigureAwait(false);
        if (ready is not null) return ready;

        var published = await session.Graph.PostWriteAsync($"{accountPath}/media_publish", session.Token,
            [new KeyValuePair<string, string>("creation_id", containerId)], ct).ConfigureAwait(false);
        if (!published.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(published.ErrorCode, published.Error, ct).ConfigureAwait(false);
            return published.ErrorCode == SocialFailureCodes.OutcomeUnknown
                ? PublishFailures.MaybeSent(Network, $"Publishing the graphic on Instagram ended without a clear answer. {published.Error}")
                : PublishFailures.NotSent($"Instagram refused to publish the graphic. {published.Error}");
        }

        return Reels.StringOf(published.Value, "id") is { } id && Reels.IsMetaId(id)
            ? PublishOutcome.Done(id)
            : PublishFailures.MaybeSent(Network, "Instagram accepted the graphic and returned no id for it.");
    }

    /// <summary>Makes the graphic's container from the media server's fetch address and the caption; answers its id, or why not.</summary>
    private async Task<Result<string>> ContainerAsync(Reels.Session session, Post post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.BodyText)) return Result<string>.Failure("The graphic has no caption.", SocialFailureCodes.InvalidRequest);
        var address = MetaPosts.FetchAddress(media, signer, post);
        if (!address.IsSuccess) return Result<string>.Failure(address.Error!, address.ErrorCode!);

        var made = await session.Graph.PostFormAsync($"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/media", session.Token,
        [
            new KeyValuePair<string, string>("image_url", address.Value!.AbsoluteUri),
            new("caption", post.BodyText.Trim()),
        ], ct).ConfigureAwait(false);
        if (!made.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(made.ErrorCode, made.Error, ct).ConfigureAwait(false);
            return Result<string>.Failure($"Instagram did not take the graphic. {made.Error}", made.ErrorCode ?? SocialFailureCodes.InvalidRequest);
        }
        return Reels.StringOf(made.Value, "id") is { } containerId && Reels.IsMetaId(containerId)
            ? Result<string>.Success(containerId)
            : Result<string>.Failure("Instagram answered the graphic without a container id it could be read by.", SocialFailureCodes.InvalidRequest);
    }
}

/// <summary>
/// Reads an Instagram account's <c>content_publishing_limit</c>, as GeekSocial does before it publishes. Null when the account may
/// publish; otherwise why not, in words. An answer that cannot be read is a reason, not a go-ahead.
/// </summary>
internal static class InstagramAllowance
{
    public static async Task<string?> CheckAsync(Reels.Session session, string accountPath, CancellationToken ct)
    {
        var limit = await session.Graph.GetAsync($"{accountPath}/content_publishing_limit", session.Token,
            [new KeyValuePair<string, string>("fields", "quota_usage,config")], ct).ConfigureAwait(false);
        if (!limit.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(limit.ErrorCode, limit.Error, ct).ConfigureAwait(false);
            return $"Instagram did not say how many posts the account may still publish. {limit.Error}";
        }

        if (!limit.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return "Instagram answered the publishing limit without a data list.";

        var entry = data[0];
        if (!(entry.ValueKind == JsonValueKind.Object
              && entry.TryGetProperty("quota_usage", out var usageValue) && usageValue.ValueKind == JsonValueKind.Number && usageValue.TryGetInt64(out var used)
              && entry.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object
              && config.TryGetProperty("quota_total", out var totalValue) && totalValue.ValueKind == JsonValueKind.Number && totalValue.TryGetInt64(out var total)))
            return "Instagram answered the publishing limit without its usage and total.";

        return used >= total
            ? $"This Instagram account has published {used.ToString(CultureInfo.InvariantCulture)} of the {total.ToString(CultureInfo.InvariantCulture)} posts Instagram allows in 24 hours."
            : null;
    }

    public static async Task<(bool QuotaExceeded, string? Error)> CheckDetailedAsync(Reels.Session session, string accountPath, CancellationToken ct)
    {
        var limit = await session.Graph.GetAsync($"{accountPath}/content_publishing_limit", session.Token,
            [new KeyValuePair<string, string>("fields", "quota_usage,config")], ct).ConfigureAwait(false);
        if (!limit.IsSuccess)
        {
            await session.MarkIfAuthRefusedAsync(limit.ErrorCode, limit.Error, ct).ConfigureAwait(false);
            return (false, $"Instagram did not say how many posts the account may still publish. {limit.Error}");
        }

        if (!limit.Value.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array || data.GetArrayLength() == 0)
            return (false, "Instagram answered the publishing limit without a data list.");

        var entry = data[0];
        if (!(entry.ValueKind == JsonValueKind.Object
              && entry.TryGetProperty("quota_usage", out var usageValue) && usageValue.ValueKind == JsonValueKind.Number && usageValue.TryGetInt64(out var used)
              && entry.TryGetProperty("config", out var config) && config.ValueKind == JsonValueKind.Object
              && config.TryGetProperty("quota_total", out var totalValue) && totalValue.ValueKind == JsonValueKind.Number && totalValue.TryGetInt64(out var total)))
            return (false, "Instagram answered the publishing limit without its usage and total.");

        if (used >= total)
        {
            return (true, $"{PublishingFailureCodes.QuotaExceeded}: This Instagram account has published {used.ToString(CultureInfo.InvariantCulture)} of the {total.ToString(CultureInfo.InvariantCulture)} posts Instagram allows in 24 hours.");
        }

        return (false, null);
    }
}
