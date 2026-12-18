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
internal static class MetaPhotoBytes
{
    public const long MaxBytes = MediaPreflightInspector.FacebookMaxImageBytes;

    /// <summary>
    /// Validates raw image bytes for Facebook Page photo upload (JPEG or PNG magic bytes, non-empty, <= 10 MB).
    /// </summary>
    public static Result<(string FileName, string ContentType)> Inspect(byte[] bytes, string baseName = "photo")
    {
        if (bytes is null || bytes.Length == 0)
            return Result<(string, string)>.Failure("The photo file on the media server is empty.", SocialFailureCodes.InvalidRequest);
        if (bytes.LongLength > MaxBytes)
            return Result<(string, string)>.Failure($"The photo is {bytes.LongLength:N0} bytes; Facebook allows at most {MaxBytes:N0} bytes.", SocialFailureCodes.InvalidRequest);
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return Result<(string, string)>.Success(($"{baseName}.jpg", "image/jpeg"));
        if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return Result<(string, string)>.Success(($"{baseName}.png", "image/png"));
        return Result<(string, string)>.Failure("Facebook photos must be valid JPEG or PNG image bytes.", SocialFailureCodes.InvalidRequest);
    }
}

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
        if (!media.Configured) return PublishFailures.NotSent(RepurposingMediaSettings.Unconfigured);
        if (post.Post.MediaId is not { } mediaId) return PublishFailures.NotSent("The graphic names no file on the media server.");

        await using var scope = scopes.CreateAsyncScope();
        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var caption = string.IsNullOrWhiteSpace(link)
            ? post.Post.BodyText.Trim()
            : $"{post.Post.BodyText.Trim()}\n\n{link}";

        var pagePath = $"{Uri.EscapeDataString(session.Account.PlatformAccountId)}/photos";
        Result<JsonElement> answer;

        // Upload the photo bytes directly via multipart/form-data ("source") whenever IVpsMediaClient is available,
        // avoiding Meta error 324 ("Missing or invalid image file") caused when Facebook's crawler fails to fetch /m/{jwt}.
        var vpsMedia = scope.ServiceProvider.GetService<IVpsMediaClient>();
        if (vpsMedia is not null)
        {
            var fetched = await vpsMedia.FetchAsync(post.Post.WorkspaceId, mediaId, MetaPhotoBytes.MaxBytes, ct).ConfigureAwait(false);
            if (!fetched.IsSuccess)
                return PublishFailures.NotSent($"The graphic could not be fetched from the media server: {fetched.Error}");

            var inspected = MetaPhotoBytes.Inspect(fetched.Value!, $"graphic-{post.Post.Id:N}");
            if (!inspected.IsSuccess)
                return PublishFailures.NotSent(inspected.Error!);

            answer = await session.Graph.PostMultipartWriteAsync(
                pagePath,
                session.Token,
                [new KeyValuePair<string, string>("caption", caption)],
                "source",
                inspected.Value.FileName,
                inspected.Value.ContentType,
                fetched.Value!,
                ct).ConfigureAwait(false);
        }
        else
        {
            var address = MetaPosts.FetchAddress(media, signer, post.Post);
            if (!address.IsSuccess) return PublishFailures.NotSent(address.Error!);
            answer = await session.Graph.PostWriteAsync(pagePath, session.Token,
            [
                new KeyValuePair<string, string>("url", address.Value!.AbsoluteUri),
                new("caption", caption),
            ], ct).ConfigureAwait(false);
        }

        if (!answer.IsSuccess)
            await session.MarkIfAuthRefusedAsync(answer.ErrorCode, answer.Error, ct).ConfigureAwait(false);
        var outcome = MetaPosts.Outcome(answer, "graphic", value => Reels.StringOf(value, "post_id") ?? Reels.StringOf(value, "id"));
        return outcome.Published && outcome.PlatformPostId is { } postId
            ? await FirstCommentChainer.ChainFacebookAsync(scope.ServiceProvider, session, post.Post, postId, ct).ConfigureAwait(false)
            : outcome;
    }
}

/// <summary>
/// A multi-photo <c>carousel_images</c> post through a Facebook Page:
/// <list type="number">
/// <item>Fetches each ordered slide image from <see cref="Post.SlideMediaIds"/> via <see cref="IVpsMediaClient"/> and validates JPEG/PNG bytes.</item>
/// <item>Uploads each photo unpublished via <c>POST /{page-id}/photos</c> with <c>published=false</c> and multipart <c>source</c> bytes, collecting photo ids in order.</item>
/// <item>Publishes one multi-photo feed post via <c>POST /{page-id}/feed</c> with <c>message</c> and <c>attached_media[0..N-1]={"media_fbid":"..."}</c>.</item>
/// </list>
/// </summary>
public sealed class FacebookCarouselPublisher(IServiceScopeFactory scopes, RepurposingMediaSettings media) : IPostPublisher
{
    private const string Network = "Facebook";
    public const int MinSlides = MediaPreflightInspector.InstagramCarouselMinSlides;
    public const int MaxSlides = MediaPreflightInspector.InstagramCarouselMaxSlides;

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Facebook && postType == PostTypes.CarouselImages;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText))
            return PublishFailures.NotSent("The Facebook multi-photo post has no caption.");
        if (!media.Configured)
            return PublishFailures.NotSent(RepurposingMediaSettings.Unconfigured);

        var slideIds = post.Post.SlideMediaIds;
        if (slideIds is null || slideIds.Count < MinSlides || slideIds.Count > MaxSlides)
            return PublishFailures.NotSent($"A Facebook multi-photo post requires between {MinSlides} and {MaxSlides} slide images.");
        if (slideIds.Any(id => id == Guid.Empty))
            return PublishFailures.NotSent("A Facebook multi-photo post contains an empty slide media id.");

        await using var scope = scopes.CreateAsyncScope();
        var vpsMedia = scope.ServiceProvider.GetRequiredService<IVpsMediaClient>();

        // Fetch and validate every slide image before uploading anything to Facebook.
        var slides = new List<(string FileName, string ContentType, byte[] Bytes)>(slideIds.Count);
        for (var i = 0; i < slideIds.Count; i++)
        {
            var fetched = await vpsMedia.FetchAsync(post.Post.WorkspaceId, slideIds[i], MetaPhotoBytes.MaxBytes, ct).ConfigureAwait(false);
            if (!fetched.IsSuccess)
                return PublishFailures.NotSent($"Facebook slide {i + 1} could not be fetched from the media server: {fetched.Error}");

            var inspected = MetaPhotoBytes.Inspect(fetched.Value!, $"slide-{i + 1}");
            if (!inspected.IsSuccess)
                return PublishFailures.NotSent($"Facebook slide {i + 1}: {inspected.Error}");

            slides.Add((inspected.Value.FileName, inspected.Value.ContentType, fetched.Value!));
        }

        var opened = await Reels.OpenAsync(scope.ServiceProvider, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;

        var pageId = Uri.EscapeDataString(session.Account.PlatformAccountId);
        var uploadedIds = new List<string>(slides.Count);
        for (var i = 0; i < slides.Count; i++)
        {
            var (fileName, contentType, bytes) = slides[i];
            var uploaded = await session.Graph.PostMultipartWriteAsync(
                $"{pageId}/photos",
                session.Token,
                [new KeyValuePair<string, string>("published", "false")],
                "source",
                fileName,
                contentType,
                bytes,
                ct).ConfigureAwait(false);
            if (!uploaded.IsSuccess)
            {
                await session.MarkIfAuthRefusedAsync(uploaded.ErrorCode, uploaded.Error, ct).ConfigureAwait(false);
                return PublishFailures.NotSent($"Facebook refused slide {i + 1} of {slides.Count}. {uploaded.Error}");
            }

            if (Reels.StringOf(uploaded.Value, "id") is not { } photoId || !Reels.IsMetaId(photoId))
                return PublishFailures.NotSent($"Facebook accepted slide {i + 1} without returning a photo id.");

            uploadedIds.Add(photoId);
        }

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var message = string.IsNullOrWhiteSpace(link)
            ? post.Post.BodyText.Trim()
            : $"{post.Post.BodyText.Trim()}\n\n{link}";

        var form = new List<KeyValuePair<string, string>> { new("message", message) };
        for (var i = 0; i < uploadedIds.Count; i++)
        {
            form.Add(new KeyValuePair<string, string>(
                $"attached_media[{i.ToString(CultureInfo.InvariantCulture)}]",
                JsonSerializer.Serialize(new { media_fbid = uploadedIds[i] })));
        }

        var answer = await session.Graph.PostWriteAsync($"{pageId}/feed", session.Token, form, ct).ConfigureAwait(false);
        if (!answer.IsSuccess)
            await session.MarkIfAuthRefusedAsync(answer.ErrorCode, answer.Error, ct).ConfigureAwait(false);

        var outcome = MetaPosts.Outcome(answer, "multi-photo post", value => Reels.StringOf(value, "id"));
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
