using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Media;
using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// A <c>short_video</c> (9:16 MP4) published through a LinkedIn Page (<c>urn:li:organization:{id}</c>) or Profile
/// (<c>urn:li:person:{id}</c>): fetches the staged MP4 from the VPS media server, streams it in 4 MB chunks via
/// <see cref="LinkedInMediaUploader.UploadVideoAsync"/> (<c>videos?action=initializeUpload</c>, chunked <c>PUT</c>s,
/// <c>videos?action=finalizeUpload</c>), creates the <c>PUBLISHED</c> post on <c>/rest/posts</c>, and chains any
/// <c>firstCommentText</c> through <see cref="FirstCommentChainer"/>.
/// </summary>
public sealed class LinkedInShortVideoPublisher(IServiceScopeFactory scopes) : IPostPublisher
{
    public const long LargestVideoBytes = 200L * 1024 * 1024;

    public bool Sends(string accountPlatform, string postType) =>
        LinkedInPosting.IsLinkedIn(accountPlatform) && postType == PostTypes.ShortVideo;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText)) return PublishFailures.NotSent("The video post has no caption.");
        if (post.Post.MediaId is not { } mediaId) return PublishFailures.NotSent("The video post names no file on the media server.");
        var tags = LinkedInPosting.TagsOf(post.Post.Hashtags);
        if (!tags.IsSuccess) return PublishFailures.NotSent($"The post's hashtags cannot be sent: {tags.Error}");

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var usable = await services.GetRequiredService<AccountTokenProvider>().GetAsync(post.Account.Id, ct).ConfigureAwait(false);
        if (!usable.IsSuccess) return PublishFailures.NotSent($"The LinkedIn account's sign-in could not be used: {usable.Error}");

        var author = LinkedInPosting.AuthorOf(usable.Value!.Account);
        if (!author.IsSuccess) return PublishFailures.NotSent(author.Error!);

        var video = await services.GetRequiredService<IVpsMediaClient>()
            .FetchAsync(post.Post.WorkspaceId, mediaId, LargestVideoBytes, ct)
            .ConfigureAwait(false);
        if (!video.IsSuccess) return PublishFailures.NotSent($"The video could not be fetched from the media server: {video.Error}");

        var uploaded = await services.GetRequiredService<LinkedInMediaUploader>()
            .UploadVideoAsync(author.Value!, new MediaBytes(video.Value!, "video/mp4"), usable.Value.AccessToken, ct)
            .ConfigureAwait(false);
        if (!uploaded.IsSuccess) return PublishFailures.NotSent(uploaded.Error!);

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var body = LinkedInPosting.Body(author.Value!, LinkedInPosting.Commentary(post.Post.BodyText, tags.Value!, link), uploaded.Value!);
        var created = await LinkedInPosting.CreateAsync(services.GetRequiredService<LinkedInClient>(), body, usable.Value.AccessToken, "video", ct)
            .ConfigureAwait(false);

        return created.Published && created.PlatformPostId is { } postUrn
            ? await FirstCommentChainer.ChainLinkedInAsync(services, post.Post, postUrn, author.Value!, usable.Value.AccessToken, ct).ConfigureAwait(false)
            : created;
    }
}
