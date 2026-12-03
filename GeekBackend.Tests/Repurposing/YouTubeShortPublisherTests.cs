using System.Net;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.YouTube;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GeekBackend.Tests.Repurposing.PublisherTestKit;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The YouTube Short publisher, adapted from GeekSocial's uploader tests: the upload is opened without <c>Origin</c> with the person's
/// three answers, the media server is told to push the clip to exactly the address Google opened, and the post is answered with
/// YouTube's id only after one read finds the video on the channel picked at connect. A push YouTube refused fails in YouTube's words
/// with nothing published; a push whose end is unknown, or a video YouTube took but does not list, may have been published. The upload
/// address and the token reach no failure and no log line.
/// </summary>
public sealed class YouTubeShortPublisherTests
{
    private const string Channel = "UCchannel0000000000000001";
    private const string VideoId = "dQw4w9WgXcQ";
    private const string UploadId = "PRIVATE-UPLOAD-ID-91";
    private const string UploadUrl = "https://www.googleapis.com/upload/youtube/v3/videos?uploadType=resumable&upload_id=" + UploadId;
    private const long ClipBytes = 48_000_000;
    private static readonly Guid Clip = Guid.Parse("c1c1c1c1-0000-0000-0000-0000000000c1");

    private sealed class Setup
    {
        public Rig Rig { get; } = new();
        public Network Google { get; }
        public Network Media { get; }
        public ServiceProvider Provider { get; }

        public Setup(Func<Seen, HttpResponseMessage>? push = null, Func<Seen, HttpResponseMessage>? video = null, string[]? channels = null, long clipBytes = ClipBytes)
        {
            Google = new Network(seen =>
            {
                if (seen.Address.Contains("/youtube/v3/channels?", StringComparison.Ordinal))
                    return Answer(HttpStatusCode.OK, new { items = (channels ?? [Channel]).Select(id => new { id }) });
                if (seen.Address.StartsWith("https://www.googleapis.com/upload/youtube/v3/videos?", StringComparison.Ordinal))
                {
                    var opened = new HttpResponseMessage(HttpStatusCode.OK);
                    opened.Headers.Location = new Uri(UploadUrl);
                    return opened;
                }

                if (seen.Address.Contains("/youtube/v3/videos?", StringComparison.Ordinal))
                    return (video ?? Found)(seen);
                throw new InvalidOperationException($"No call expected: {seen.Address}");
            });
            Media = new Network(seen =>
            {
                if (seen.Method == HttpMethod.Get && seen.Address == $"{MediaServer}internal/media/{WorkspaceId:D}")
                {
                    return Answer(HttpStatusCode.OK, new
                    {
                        media = new[] { new { mediaId = Clip, kind = "derived", contentType = "video/mp4", bytes = clipBytes, name = "short-1.mp4", createdAt = Now } },
                        usedBytes = clipBytes,
                    });
                }

                if (seen.Method == HttpMethod.Post && seen.Address == $"{MediaServer}internal/push")
                    return (push ?? Pushed)(seen);
                throw new InvalidOperationException($"No call expected: {seen.Address}");
            });

            var media = PublisherTestKit.Media();
            Provider = Rig.Services(services =>
            {
                services.AddTransient(_ => new YouTubeClient(new HttpClient(Google) { BaseAddress = new Uri("https://www.googleapis.com/") }));
                services.AddTransient<IVpsMediaClient>(sp => new VpsMediaClient(MediaClient(media), media, new MediaUploadTokenSigner(media, TimeProvider.System), sp.GetRequiredService<ILogger<VpsMediaClient>>()));
                services.AddTransient(sp => new VpsMediaPushClient(MediaClient(media), media, sp.GetRequiredService<ILogger<VpsMediaPushClient>>()));
            });
        }

        /// <summary>The media server's client as GeekAPI registers it: its address and its key on every call.</summary>
        private HttpClient MediaClient(RepurposingMediaSettings media)
        {
            var http = new HttpClient(Media) { BaseAddress = media.BaseUrl };
            http.DefaultRequestHeaders.Add(VpsMediaClient.ApiKeyHeader, media.ApiKey);
            return http;
        }

        public YouTubeShortPublisher Publisher() => new(Provider.GetRequiredService<IServiceScopeFactory>());

        public PostForSending Short(string privacy = YouTubePrivacies.Unlisted, bool? madeForKids = false, bool? altered = true)
        {
            var channel = Rig.Seed(SocialAccountPlatforms.YouTube, Channel, expires: Now.AddHours(1));
            var post = Post(PostPlatforms.YouTube, PostTypes.ShortVideo, "Close in three days", "How a monthly close got shorter.", Clip) with
            {
                YouTubePrivacy = privacy, YouTubeMadeForKids = madeForKids, YouTubeAlteredContent = altered,
            };
            return Sending(post, channel);
        }
    }

    private static HttpResponseMessage Pushed(Seen _) => Answer(HttpStatusCode.OK, new { videoId = VideoId, bytes = ClipBytes });

    private static HttpResponseMessage Found(Seen _) => Answer(HttpStatusCode.OK, new
    {
        items = new[] { new { id = VideoId, snippet = new { channelId = Channel, title = "Close in three days" }, status = new { uploadStatus = "uploaded", privacyStatus = "unlisted" } } },
    });

    [Fact]
    public async Task A_short_is_opened_without_origin_pushed_to_the_opened_address_and_answered_once_youtube_lists_it_on_the_channel()
    {
        var setup = new Setup();

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.Equal(PublishOutcome.Done(VideoId), outcome);
        Assert.Equal(
            [
                "https://www.googleapis.com/youtube/v3/channels?part=id&mine=true&maxResults=50",
                "https://www.googleapis.com/upload/youtube/v3/videos?uploadType=resumable&part=snippet,status&notifySubscribers=false",
                $"https://www.googleapis.com/youtube/v3/videos?part=snippet,status&id={VideoId}",
            ],
            setup.Google.Calls.Select(c => c.Address));
        Assert.All(setup.Google.Calls, call => Assert.Equal($"Bearer {AccessToken}", call.Header("Authorization")));

        var open = setup.Google.Calls[1];
        Assert.Null(open.Header("Origin"));
        Assert.Equal((ClipBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), "video/mp4"), (open.Header("X-Upload-Content-Length"), open.Header("X-Upload-Content-Type")));
        var words = open.Json();
        Assert.Equal(("Close in three days", "How a monthly close got shorter."),
            (words.GetProperty("snippet").GetProperty("title").GetString(), words.GetProperty("snippet").GetProperty("description").GetString()));
        var status = words.GetProperty("status");
        Assert.Equal(("unlisted", false, true),
            (status.GetProperty("privacyStatus").GetString(), status.GetProperty("selfDeclaredMadeForKids").GetBoolean(), status.GetProperty("containsSyntheticMedia").GetBoolean()));

        Assert.Equal([HttpMethod.Get, HttpMethod.Post], setup.Media.Calls.Select(c => c.Method));
        var push = setup.Media.Calls[1].Json();
        Assert.Equal((WorkspaceId, Clip, UploadUrl), (push.GetProperty("workspaceId").GetGuid(), push.GetProperty("mediaId").GetGuid(), push.GetProperty("uploadUrl").GetString()));
        Assert.Equal("PRIVATE-MEDIA-KEY", setup.Media.Calls[1].Header(VpsMediaClient.ApiKeyHeader));
        setup.Rig.AssertNothingCarries([], UploadUrl, UploadId);
    }

    [Fact]
    public async Task A_public_short_tells_subscribers()
    {
        var setup = new Setup();

        await setup.Publisher().PublishAsync(setup.Short(YouTubePrivacies.Public), default);

        Assert.EndsWith("notifySubscribers=true", setup.Google.Calls[1].Address, StringComparison.Ordinal);
        Assert.Equal("public", setup.Google.Calls[1].Json().GetProperty("status").GetProperty("privacyStatus").GetString());
    }

    [Fact]
    public async Task A_push_youtube_refused_fails_in_youtubes_words_with_nothing_published_and_never_names_the_upload_address()
    {
        var setup = new Setup(push: _ => Answer(HttpStatusCode.BadGateway, new
        {
            error = $"YouTube answered 403 and did not take the video: The request cannot be completed because you have exceeded your quota. ({UploadUrl})",
            code = "push_failed",
        }));

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.False(outcome.Published);
        Assert.StartsWith(
            "The video was not sent to YouTube: YouTube answered 403 and did not take the video: The request cannot be completed because you have exceeded your quota.",
            outcome.Error, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was published.", outcome.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(setup.Google.Calls, c => c.Address.Contains("/youtube/v3/videos?part=", StringComparison.Ordinal));
        setup.Rig.AssertNothingCarries([outcome.Error], UploadUrl, UploadId);
    }

    [Fact]
    public async Task A_push_whose_end_is_unknown_may_have_been_published()
    {
        var setup = new Setup(push: _ => throw new HttpRequestException("The response ended prematurely.", null, null));

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.False(outcome.Published);
        Assert.Contains("The connection to the media server broke while it was sending the video to YouTube.", outcome.Error, StringComparison.Ordinal);
        Assert.Contains("It may have been published: check the YouTube account before scheduling it again.", outcome.Error, StringComparison.Ordinal);
        setup.Rig.AssertNothingCarries([outcome.Error], UploadUrl, UploadId);
    }

    [Fact]
    public async Task A_media_server_that_cannot_be_reached_sent_nothing()
    {
        var setup = new Setup(push: _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.Equal("The video was not sent to YouTube: The media server could not be reached, so the video was not sent to YouTube. Nothing was published.", outcome.Error);
    }

    [Fact]
    public async Task A_video_youtube_took_but_does_not_list_on_the_channel_may_have_been_published_and_names_its_id()
    {
        var setup = new Setup(video: _ => Answer(HttpStatusCode.OK, new
        {
            items = new[] { new { id = VideoId, snippet = new { channelId = "UCsomeoneelse000000000001" }, status = new { uploadStatus = "uploaded" } } },
        }));

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.Equal(
            $"YouTube took the video as {VideoId}, but does not list it on channel {Channel}. It may have been published: check the YouTube account before scheduling it again.",
            outcome.Error);
    }

    [Fact]
    public async Task A_video_youtube_did_not_keep_was_not_published()
    {
        var setup = new Setup(video: _ => Answer(HttpStatusCode.OK, new
        {
            items = new[] { new { id = VideoId, snippet = new { channelId = Channel }, status = new { uploadStatus = "rejected", rejectionReason = "duplicate" } } },
        }));

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.Equal($"YouTube took the upload as {VideoId} but did not keep the video: rejected (duplicate). Nothing was published.", outcome.Error);
    }

    [Fact]
    public async Task A_clip_larger_than_the_largest_short_opens_no_upload_and_sends_nothing()
    {
        var setup = new Setup(clipBytes: YouTubeShortPublisher.LargestShortBytes + 1);

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.Equal("The Short's clip is 1000000001 bytes, more than the 1000000000 bytes GeekAPI sends as a Short. Nothing was published.", outcome.Error);
        Assert.DoesNotContain(setup.Google.Calls, call => call.Address.Contains("/upload/", StringComparison.Ordinal));
        Assert.DoesNotContain(setup.Media.Calls, call => call.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task A_sign_in_that_no_longer_reaches_the_picked_channel_opens_no_upload()
    {
        var setup = new Setup(channels: ["UCother0000000000000000001", "UCother0000000000000000002"]);

        var outcome = await setup.Publisher().PublishAsync(setup.Short(), default);

        Assert.StartsWith($"The Google sign-in no longer reaches channel {Channel}", outcome.Error, StringComparison.Ordinal);
        Assert.Single(setup.Google.Calls);
        Assert.Empty(setup.Media.Calls);
    }

    [Fact]
    public async Task A_sign_in_listing_several_channels_uploads_when_the_picked_one_is_among_them()
    {
        var setup = new Setup(channels: ["UCother0000000000000000001", Channel]);

        Assert.Equal(PublishOutcome.Done(VideoId), await setup.Publisher().PublishAsync(setup.Short(), default));
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(YouTubePrivacies.Private, null, true)]
    [InlineData(YouTubePrivacies.Private, false, null)]
    public async Task A_short_without_its_three_answers_sends_nothing(string? privacy, bool? madeForKids, bool? altered)
    {
        var setup = new Setup();
        var sending = setup.Short(privacy ?? YouTubePrivacies.Private, madeForKids, altered);
        if (privacy is null) sending = sending with { Post = sending.Post with { YouTubePrivacy = null } };

        var outcome = await setup.Publisher().PublishAsync(sending, default);

        Assert.StartsWith("YouTube's questions were not answered when the Short was scheduled:", outcome.Error, StringComparison.Ordinal);
        Assert.Empty(setup.Google.Calls);
        Assert.Empty(setup.Media.Calls);
    }

    [Fact]
    public void A_push_is_waited_for_at_one_megabyte_a_second_plus_five_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(10), VpsMediaPushClient.PushLimit(300_000_000));
        Assert.Equal(TimeSpan.FromMinutes(5), VpsMediaPushClient.PushLimit(0));
        Assert.Equal("refused: [the upload address] and [the upload id]",
            VpsMediaPushClient.Scrub($"refused: {UploadUrl} and {UploadId}", new Uri(UploadUrl)));
    }

    [Fact]
    public void It_sends_a_short_through_a_youtube_channel_only()
    {
        var publisher = new Setup().Publisher();

        Assert.True(publisher.Sends(SocialAccountPlatforms.YouTube, PostTypes.ShortVideo));
        Assert.False(publisher.Sends(SocialAccountPlatforms.YouTube, PostTypes.ShortScript));
        Assert.False(publisher.Sends(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo));
        Assert.False(publisher.NeedsPreparation);
    }
}
