using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Accounts;
using GeekAPI.Services.Social.LinkedIn;
using GeekAPI.Services.Social.Media;
using GeekApplication.Models.Publishing;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// A <c>short_video</c> (9:16 MP4) published through a LinkedIn Page (<c>urn:li:organization:{id}</c>) or Profile
/// (<c>urn:li:person:{id}</c>): verifies staged MP4 metadata via <see cref="IVpsMediaClient.ListAsync"/>, opens a streaming
/// fetch via <see cref="VpsMediaStreamClient"/> (<see cref="Timeout.InfiniteTimeSpan"/> + response headers read), streams
/// it in bounded 4 MB chunks via <see cref="LinkedInMediaUploader.UploadVideoAsync"/> (<c>videos?action=initializeUpload</c>,
/// chunked <c>PUT</c>s, <c>videos?action=finalizeUpload</c>), creates the <c>PUBLISHED</c> post on <c>/rest/posts</c>, and
/// chains any <c>firstCommentText</c> through <see cref="FirstCommentChainer"/>.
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

        var files = await services.GetRequiredService<IVpsMediaClient>().ListAsync(post.Post.WorkspaceId, ct).ConfigureAwait(false);
        if (!files.IsSuccess) return PublishFailures.NotSent($"The video could not be looked up on the media server: {files.Error}");
        if (files.Value!.Media.FirstOrDefault(m => m.MediaId == mediaId) is not { } clip)
            return PublishFailures.NotSent("The video file is no longer on the media server.");
        if (!MediaRules.Video.ContentTypes.Contains(clip.ContentType, StringComparer.OrdinalIgnoreCase))
            return PublishFailures.NotSent($"LinkedIn requires MP4 video (video/mp4); the staged file is {clip.ContentType}.");
        if (clip.Bytes < MediaRules.Video.MinBytes)
            return PublishFailures.NotSent($"LinkedIn requires video files to be at least {MediaRules.Video.MinBytes} bytes (75 KB); the file is {clip.Bytes} bytes.");
        if (clip.Bytes > LargestVideoBytes)
            return PublishFailures.NotSent($"The video file is {clip.Bytes} bytes, more than the {LargestVideoBytes} bytes LinkedIn short video publishing sends.");

        var opened = await services.GetRequiredService<VpsMediaStreamClient>()
            .OpenFetchAsync(post.Post.WorkspaceId, mediaId, LargestVideoBytes, ct)
            .ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent($"The video could not be streamed from the media server: {opened.Error}");

        string uploadedVideoUrn;
        await using (var mediaStream = opened.Value!)
        {
            if (mediaStream.ContentLength != clip.Bytes)
                return PublishFailures.NotSent($"The video file size changed on the media server (expected {clip.Bytes} bytes, got {mediaStream.ContentLength}).");

            var uploaded = await services.GetRequiredService<LinkedInMediaUploader>()
                .UploadVideoAsync(author.Value!, mediaStream.Stream, mediaStream.ContentLength, clip.ContentType, usable.Value.AccessToken, ct)
                .ConfigureAwait(false);
            if (!uploaded.IsSuccess) return PublishFailures.NotSent(uploaded.Error!);
            uploadedVideoUrn = uploaded.Value!;
        }

        var link = UtmLinkBuilder.Build(post.Post.LinkUrl, post.Post.UtmParamsJson, post.Post.Platform, post.Post.DraftId);
        var body = LinkedInPosting.Body(author.Value!, LinkedInPosting.Commentary(post.Post.BodyText, tags.Value!, link), uploadedVideoUrn);
        var created = await LinkedInPosting.CreateAsync(services.GetRequiredService<LinkedInClient>(), body, usable.Value.AccessToken, "video", ct)
            .ConfigureAwait(false);

        return created.Published && created.PlatformPostId is { } postUrn
            ? await FirstCommentChainer.ChainLinkedInAsync(services, post.Post, postUrn, author.Value!, usable.Value.AccessToken, ct).ConfigureAwait(false)
            : created;
    }
}
