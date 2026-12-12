using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;
using GeekBackend.Tests.Repurposing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static GeekBackend.Tests.Repurposing.PublisherTestKit;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekBackend.Tests.Video;

public sealed class LinkedInShortVideoPublisherTests
{
    private const string PageId = "2414183";
    private const string MemberId = "aBc-123_x";
    private const string VideoUrn = "urn:li:video:C5505AQH-short916";
    private const string PostUrn = "urn:li:share:7900001";
    private const string CommentUrn = "urn:li:comment:(urn:li:activity:7900001,1)";
    private const int FourMb = 4 * 1024 * 1024;
    private static readonly Guid VideoFileId = Guid.Parse("d4d4d4d4-0000-0000-0000-0000000000d4");

    // 9 MB + 123 bytes -> forces 3 chunks when split at 4 MB (4 MB + 4 MB + 1 MB + 123 bytes).
    private static readonly byte[] NineMbVideo = CreatePatternBytes((9 * 1024 * 1024) + 123);

    private static byte[] CreatePatternBytes(int length)
    {
        var data = new byte[length];
        for (var i = 0; i < data.Length; i++)
            data[i] = (byte)((i * 31 + 7) & 0xFF);
        return data;
    }

    [Fact]
    public void Sends_short_video_through_linkedin_organization_and_member_only_and_needs_no_preparation()
    {
        var setup = new Setup(_ => Created(PostUrn));
        var publisher = setup.Publisher();

        Assert.True(publisher.Sends(SocialAccountPlatforms.LinkedInOrganization, PostTypes.ShortVideo));
        Assert.True(publisher.Sends(SocialAccountPlatforms.LinkedInMember, PostTypes.ShortVideo));
        Assert.False(publisher.Sends(SocialAccountPlatforms.YouTube, PostTypes.ShortVideo));
        Assert.False(publisher.Sends(SocialAccountPlatforms.Facebook, PostTypes.ShortVideo));
        Assert.False(publisher.Sends(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo));
        Assert.False(publisher.Sends(SocialAccountPlatforms.LinkedInOrganization, PostTypes.VideoLongForm));
        Assert.False(publisher.Sends(SocialAccountPlatforms.LinkedInOrganization, PostTypes.AuthorityPost));
        Assert.False(publisher.NeedsPreparation);
    }

    [Fact]
    public async Task Publishes_to_linkedin_page_streaming_in_4mb_chunks_and_chains_first_comment()
    {
        var chunkBytes = new List<(string Part, byte[] Bytes, string? Auth, string? ContentType)>();
        var setup = new Setup(
            linkedIn: seen => HandleLinkedIn(seen, commentUrn: CommentUrn),
            uploads: (req, bytes) =>
            {
                chunkBytes.Add((
                    req.RequestUri!.ToString(),
                    bytes,
                    req.Headers.Authorization?.ToString(),
                    req.Content?.Headers.ContentType?.MediaType));
                var partNumber = req.RequestUri.Query.Split("part=")[1];
                var ok = new HttpResponseMessage(HttpStatusCode.OK);
                ok.Headers.TryAddWithoutValidation("ETag", $"\"etag-part-{partNumber}\"");
                return ok;
            });

        var page = setup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);
        var post = ShortVideoPost(
            body: "Stop manually copying leads (today).",
            linkUrl: "https://geekatyourspot.com/tools/zapier",
            firstCommentText: "Watch the full walkthrough: https://www.youtube.com/watch?v=dQw4w9WgXcQ");

        var outcome = await setup.Publisher().PublishAsync(Sending(post, page), CancellationToken.None);

        Assert.Equal(PublishOutcome.Done(PostUrn, CommentUrn, FirstCommentStatuses.Published), outcome);

        Assert.Equal(
            [
                "https://api.linkedin.com/rest/videos?action=initializeUpload",
                "https://api.linkedin.com/rest/videos?action=finalizeUpload",
                "https://api.linkedin.com/rest/posts",
                $"https://api.linkedin.com/rest/socialActions/{Uri.EscapeDataString(PostUrn)}/comments",
            ],
            setup.LinkedIn.Calls.Select(c => c.Address));

        var init = setup.LinkedIn.Calls[0].Json().GetProperty("initializeUploadRequest");
        Assert.Equal($"urn:li:organization:{PageId}", init.GetProperty("owner").GetString());
        Assert.Equal(NineMbVideo.LongLength, init.GetProperty("fileSizeBytes").GetInt64());

        // Chunks streamed in byte order even though instructions arrived reversed; each <= 4 MB; no Bearer token on upload PUTs.
        Assert.Equal(3, chunkBytes.Count);
        Assert.All(chunkBytes, c =>
        {
            Assert.True(c.Bytes.Length <= FourMb);
            Assert.Null(c.Auth);
            Assert.Equal("application/octet-stream", c.ContentType);
        });
        Assert.Equal(FourMb, chunkBytes[0].Bytes.Length);
        Assert.Equal(FourMb, chunkBytes[1].Bytes.Length);
        Assert.Equal(NineMbVideo.Length - (2 * FourMb), chunkBytes[2].Bytes.Length);

        var reassembled = chunkBytes.SelectMany(c => c.Bytes).ToArray();
        Assert.Equal(NineMbVideo, reassembled);

        var finalize = setup.LinkedIn.Calls[1].Json().GetProperty("finalizeUploadRequest");
        Assert.Equal(VideoUrn, finalize.GetProperty("video").GetString());
        Assert.Equal(
            ["\"etag-part-1\"", "\"etag-part-2\"", "\"etag-part-3\""],
            finalize.GetProperty("uploadedPartIds").EnumerateArray().Select(e => e.GetString()!).ToArray());

        var postPayload = setup.LinkedIn.Calls[2].Json();
        Assert.Equal($"urn:li:organization:{PageId}", postPayload.GetProperty("author").GetString());
        Assert.Equal(VideoUrn, postPayload.GetProperty("content").GetProperty("media").GetProperty("id").GetString());
        Assert.Contains("Stop manually copying leads \\(today\\).", postPayload.GetProperty("commentary").GetString(), StringComparison.Ordinal);

        var commentPayload = setup.LinkedIn.Calls[3].Json();
        Assert.Equal($"urn:li:organization:{PageId}", commentPayload.GetProperty("actor").GetString());
        Assert.Equal(PostUrn, commentPayload.GetProperty("object").GetString());
        Assert.Equal("Watch the full walkthrough: https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            commentPayload.GetProperty("message").GetProperty("text").GetString());

        setup.Rig.AssertNothingCarries([], setup.FetchTokens());
    }

    [Fact]
    public async Task Publishes_to_linkedin_profile_urn_and_isolates_first_comment_failure()
    {
        var stepFailures = new RecordingStepFailures();
        var setup = new Setup(
            linkedIn: seen => seen.Address.Contains("/comments", StringComparison.Ordinal)
                ? PlatformTestKit.Json(HttpStatusCode.UnprocessableEntity, """{"code":"UNPROCESSABLE_ENTITY","serviceErrorCode":100}""")
                : HandleLinkedIn(seen, commentUrn: CommentUrn),
            uploads: (req, _) =>
            {
                var partNumber = req.RequestUri!.Query.Split("part=")[1];
                var ok = new HttpResponseMessage(HttpStatusCode.OK);
                ok.Headers.TryAddWithoutValidation("ETag", $"\"etag-part-{partNumber}\"");
                return ok;
            },
            stepFailures: stepFailures);

        var profile = setup.Rig.Seed(SocialAccountPlatforms.LinkedInMember, MemberId);
        var post = ShortVideoPost(
            body: "Daily workflow tip.",
            linkUrl: null,
            firstCommentText: "Full guide in the main YouTube channel.");

        var outcome = await setup.Publisher().PublishAsync(Sending(post, profile), CancellationToken.None);

        Assert.True(outcome.Published);
        Assert.Equal(PostUrn, outcome.PlatformPostId);
        Assert.Null(outcome.FirstCommentPlatformId);
        Assert.Equal(FirstCommentStatuses.Failed, outcome.FirstCommentStatus);

        var init = setup.LinkedIn.Calls[0].Json().GetProperty("initializeUploadRequest");
        Assert.Equal($"urn:li:person:{MemberId}", init.GetProperty("owner").GetString());
        Assert.Equal($"urn:li:person:{MemberId}", setup.LinkedIn.Calls[2].Json().GetProperty("author").GetString());

        var failure = Assert.Single(stepFailures.Recorded);
        Assert.Equal("linkedin_first_comment", failure.Step);
    }

    [Fact]
    public async Task Fails_cleanly_without_posting_when_video_missing_or_chunk_upload_refused()
    {
        var missingSetup = new Setup(_ => throw new InvalidOperationException("No LinkedIn call expected."));
        var page = missingSetup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var missingOutcome = await missingSetup.Publisher().PublishAsync(
            Sending(ShortVideoPost() with { MediaId = null }, page), CancellationToken.None);
        Assert.False(missingOutcome.Published);
        Assert.EndsWith("Nothing was published.", missingOutcome.Error, StringComparison.Ordinal);

        var rejectedSetup = new Setup(
            linkedIn: seen => HandleLinkedIn(seen, commentUrn: CommentUrn),
            uploads: (_, _) => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var rejectedPage = rejectedSetup.Rig.Seed(SocialAccountPlatforms.LinkedInOrganization, PageId);

        var rejectedOutcome = await rejectedSetup.Publisher().PublishAsync(Sending(ShortVideoPost(), rejectedPage), CancellationToken.None);
        Assert.False(rejectedOutcome.Published);
        Assert.EndsWith("Nothing was published.", rejectedOutcome.Error, StringComparison.Ordinal);
        Assert.DoesNotContain(rejectedSetup.LinkedIn.Calls, c => c.Address.EndsWith("/rest/posts", StringComparison.Ordinal));
    }

    private static HttpResponseMessage HandleLinkedIn(Seen seen, string commentUrn)
    {
        if (seen.Address == "https://api.linkedin.com/rest/videos?action=initializeUpload")
        {
            var length = NineMbVideo.LongLength;
            return Answer(HttpStatusCode.OK, new
            {
                value = new
                {
                    uploadUrlsExpireAt = 1650567510704L,
                    video = VideoUrn,
                    uploadToken = "tok-1",
                    // Returned out of order to confirm sorting + 4 MB chunking.
                    uploadInstructions = new[]
                    {
                        new { uploadUrl = "https://www.linkedin.com/dms-uploads/C5505/part?part=3", firstByte = 2L * FourMb, lastByte = length - 1L },
                        new { uploadUrl = "https://www.linkedin.com/dms-uploads/C5505/part?part=1", firstByte = 0L, lastByte = FourMb - 1L },
                        new { uploadUrl = "https://www.linkedin.com/dms-uploads/C5505/part?part=2", firstByte = (long)FourMb, lastByte = (2L * FourMb) - 1L },
                    },
                },
            });
        }
        if (seen.Address == "https://api.linkedin.com/rest/videos?action=finalizeUpload")
            return new HttpResponseMessage(HttpStatusCode.OK);
        if (seen.Address == "https://api.linkedin.com/rest/posts")
            return Created(PostUrn);
        if (seen.Address.Contains("/rest/socialActions/", StringComparison.Ordinal))
            return Created(commentUrn);

        throw new InvalidOperationException($"Unexpected LinkedIn call: {seen.Method} {seen.Address}");
    }

    private static HttpResponseMessage Created(string urn)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created);
        response.Headers.Add("x-restli-id", urn);
        return response;
    }

    private static Post ShortVideoPost(
        string body = "Quick 9:16 tip.",
        string? linkUrl = null,
        string? firstCommentText = null) =>
        Post(PostPlatforms.LinkedIn, PostTypes.ShortVideo, "9:16 Tip", body, VideoFileId) with
        {
            LinkUrl = linkUrl,
            FirstCommentText = firstCommentText,
        };

    private sealed class Setup
    {
        public Rig Rig { get; } = new();
        public Network LinkedIn { get; }
        public Network Media { get; }
        public ServiceProvider Provider { get; }

        public Setup(
            Func<Seen, HttpResponseMessage> linkedIn,
            Func<HttpRequestMessage, byte[], HttpResponseMessage>? uploads = null,
            RecordingStepFailures? stepFailures = null)
        {
            LinkedIn = new Network(linkedIn);
            Media = new Network(seen =>
            {
                if (seen.Method != HttpMethod.Get || !seen.Address.StartsWith(MediaServer + "m/", StringComparison.Ordinal))
                    throw new InvalidOperationException($"No media call expected: {seen.Method} {seen.Address}");
                var content = new ByteArrayContent(NineMbVideo);
                content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            });

            var settings = PublisherTestKit.Media();
            var uploadHandler = new ByteHandler(uploads ?? ((req, _) => throw new InvalidOperationException($"No upload expected: {req.RequestUri}")));
            Provider = Rig.Services(services =>
            {
                services.AddTransient(_ => new LinkedInClient(new HttpClient(LinkedIn) { BaseAddress = new Uri("https://api.linkedin.com/") }));
                services.AddTransient(sp => new LinkedInMediaUploader(sp.GetRequiredService<LinkedInClient>(), new HttpClient(uploadHandler)));
                services.AddTransient<IVpsMediaClient>(sp => new VpsMediaClient(
                    new HttpClient(Media) { BaseAddress = settings.BaseUrl },
                    settings,
                    new MediaUploadTokenSigner(settings, Rig.Clock),
                    sp.GetRequiredService<ILogger<VpsMediaClient>>()));
                if (stepFailures is not null) services.AddSingleton<IPublishingStepFailureStore>(stepFailures);
            });
        }

        public LinkedInShortVideoPublisher Publisher() => new(Provider.GetRequiredService<IServiceScopeFactory>());

        public string[] FetchTokens() => Media.Calls
            .Select(c => c.Address[(MediaServer.Length + 2)..])
            .ToArray();
    }

    private sealed class ByteHandler(Func<HttpRequestMessage, byte[], HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var bytes = request.Content is null
                ? []
                : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return respond(request, bytes);
        }
    }

    private sealed class RecordingStepFailures : IPublishingStepFailureStore
    {
        public List<RecordPublishingStepFailureCommand> Recorded { get; } = [];

        public Task<Result<PublishingStepFailure>> RecordAsync(RecordPublishingStepFailureCommand command, CancellationToken ct = default)
        {
            Recorded.Add(command);
            return Task.FromResult(Result<PublishingStepFailure>.Success(new PublishingStepFailure(
                Guid.NewGuid(), command.WorkspaceId, command.Step, command.Code, command.OccurredAt)));
        }

        public Task<Result<IReadOnlyList<PublishingStepFailure>>> ListAsync(Guid? workspaceId, int limit, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<PublishingStepFailure>>.Success((IReadOnlyList<PublishingStepFailure>)[]));
    }
}
