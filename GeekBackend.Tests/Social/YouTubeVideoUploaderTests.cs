using System.Net;
using System.Text.Json;
using GeekAPI.Services.Social.Connector;
using GeekAPI.Services.Social.Orchestration;
using GeekAPI.Services.Social.Sending;
using GeekAPI.Services.Social.YouTube;
using GeekAPI.Services.Social.Review;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.DependencyInjection;

namespace GeekBackend.Tests.Social;

/// <summary>
/// Opening a YouTube upload, against the answers Google's resumable upload and videos.insert pages document: always private,
/// no subscriber notified, the two answers YouTube requires, only on exactly the account's own channel, and never an upload
/// address that is not Google's. The file is in none of these calls: the person's browser sends it.
/// </summary>
public class YouTubeVideoUploaderTests
{
    private const string UploadAddress = "https://www.googleapis.com/upload/youtube/v3/videos?uploadType=resumable&upload_id=PRIVATE-UPLOAD";
    private const string ThumbnailAddress = "https://www.googleapis.com/upload/youtube/v3/thumbnails/set?uploadType=resumable&upload_id=PRIVATE-THUMB";
    private const string VideoId = "abc123DEF45";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 16, 0, 0, TimeSpan.Zero);

    private static string VideoOn(string channel, string status = "\"uploadStatus\":\"uploaded\",\"privacyStatus\":\"public\"", string id = VideoId) =>
        "{\"items\":[{\"id\":\"" + id + "\",\"snippet\":{\"channelId\":\"" + channel + "\",\"title\":\"Payroll\",\"description\":\"How it works.\"},\"status\":{" + status + "}}]}";
    private static readonly Guid AccountId = Guid.NewGuid();

    private sealed record Call(HttpMethod Method, string Address, string? Body, string? Auth, string? Origin, string? Length, string? Type);

    private sealed class Google : HttpMessageHandler
    {
        public List<Call> Calls { get; } = new();
        public string Channels { get; init; } = """{"items":[{"id":"UC111"}]}""";
        public string Videos { get; init; } = VideoOn("UC111");
        public string? ThumbnailLocation { get; init; } = ThumbnailAddress;
        public HttpStatusCode UploadStatus { get; init; } = HttpStatusCode.OK;
        public string? Location { get; init; } = UploadAddress;
        public string UploadBody { get; init; } = string.Empty;
        public HttpStatusCode TokenStatus { get; init; } = HttpStatusCode.OK;
        public string Token { get; init; } = """{"access_token":"PRIVATE-YT-ACCESS","expires_in":3599,"scope":"https://www.googleapis.com/auth/youtube.force-ssl"}""";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? Header(string name) => request.Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;
            Calls.Add(new Call(request.Method, request.RequestUri!.AbsoluteUri,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(ct),
                request.Headers.Authorization?.ToString(), Header("Origin"), Header("X-Upload-Content-Length"), Header("X-Upload-Content-Type")));

            if (request.RequestUri.Host == "oauth2.googleapis.com")
                return ScriptedModelHandler.Json(TokenStatus, Token);
            if (request.RequestUri.AbsolutePath == "/youtube/v3/channels")
                return ScriptedModelHandler.Json(HttpStatusCode.OK, Channels);
            if (request.RequestUri.AbsolutePath == "/youtube/v3/videos")
                return ScriptedModelHandler.Json(HttpStatusCode.OK, Videos);
            if (request.RequestUri.AbsolutePath == "/upload/youtube/v3/thumbnails/set")
            {
                var answer = ScriptedModelHandler.Json(HttpStatusCode.OK, string.Empty);
                if (ThumbnailLocation is not null)
                    answer.Headers.Location = new Uri(ThumbnailLocation, UriKind.RelativeOrAbsolute);
                return answer;
            }
            if (request.RequestUri.AbsolutePath == "/upload/youtube/v3/videos")
            {
                var answer = ScriptedModelHandler.Json(UploadStatus, UploadBody);
                if (Location is not null)
                    answer.Headers.Location = new Uri(Location, UriKind.RelativeOrAbsolute);
                return answer;
            }

            throw new InvalidOperationException($"Unexpected call {request.Method} {request.RequestUri}");
        }

        public Call? Opened => Calls.SingleOrDefault(c => c.Address.Contains("/upload/", StringComparison.Ordinal));
    }

    private static YouTubeVideoUploader Uploader(Google google)
    {
        var client = new YouTubeClient(new HttpClient(google) { BaseAddress = new Uri("https://www.googleapis.com/") });
        var options = YouTubeOptions.From(name => name == YouTubeOptions.ClientIdVariable ? "ID" : "PRIVATE-YT-SECRET");
        return new YouTubeVideoUploader(new YouTubeAccountConnector(options, client, new MetaEngagementReaderTests.FixedClock(Now)), client);
    }

    private static SocialAccount Channel(string platform = SocialPlatforms.YouTube) => new()
    {
        Id = AccountId, TenantId = TestTenant.Id, Platform = platform, PlatformAccountId = "UC111", Status = SocialAccountStatuses.Connected,
    };

    private static SocialVideoUploadRequest Video(Action<SocialVideoUploadRequest>? change = null)
    {
        var video = new SocialVideoUploadRequest
        {
            Title = " Test video ", Description = "A private test.", FileBytes = 5_000_000, ContentType = "video/mp4",
            MadeForKids = false, SyntheticMedia = true,
        };
        change?.Invoke(video);
        return video;
    }

    private static Task<Result<SocialVideoUploadStart>> StartAsync(Google google, Action<SocialVideoUploadRequest>? change = null) =>
        Uploader(google).StartAsync(Channel(), new SocialToken("PRIVATE-YT-REFRESH"), Video(change));

    [Fact]
    public async Task The_upload_is_opened_private_on_the_accounts_own_channel_and_notifies_no_one()
    {
        var google = new Google();

        var started = await StartAsync(google);

        Assert.True(started.IsSuccess, started.Error);
        Assert.Equal(UploadAddress, started.Value!.UploadUrl);
        var open = google.Opened!;
        Assert.Equal(HttpMethod.Post, open.Method);
        Assert.Equal("https://www.googleapis.com/upload/youtube/v3/videos?uploadType=resumable&part=snippet,status&notifySubscribers=false", open.Address);
        Assert.Equal("Bearer PRIVATE-YT-ACCESS", open.Auth);
        Assert.Equal("https://geek-social.geekatyourspot.com", open.Origin);
        Assert.Equal("5000000", open.Length);
        Assert.Equal("video/mp4", open.Type);

        using var body = JsonDocument.Parse(open.Body!);
        var snippet = body.RootElement.GetProperty("snippet");
        Assert.Equal("Test video", snippet.GetProperty("title").GetString());
        Assert.Equal("A private test.", snippet.GetProperty("description").GetString());
        var status = body.RootElement.GetProperty("status");
        Assert.Equal("private", status.GetProperty("privacyStatus").GetString());
        Assert.False(status.GetProperty("selfDeclaredMadeForKids").GetBoolean());
        Assert.True(status.GetProperty("containsSyntheticMedia").GetBoolean());
    }

    [Theory]
    [InlineData("""{"items":[{"id":"UC222"}]}""")]
    [InlineData("""{"items":[{"id":"UC111"},{"id":"UC222"}]}""")]
    [InlineData("""{"items":[]}""")]
    [InlineData("""{}""")]
    public async Task A_sign_in_that_is_not_for_exactly_this_channel_opens_nothing(string channels)
    {
        var google = new Google { Channels = channels };

        var started = await StartAsync(google);

        Assert.Equal(SocialFailureCodes.Forbidden, started.ErrorCode);
        Assert.Null(google.Opened);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/upload/youtube/v3/videos?upload_id=1")]
    [InlineData("http://www.googleapis.com/upload/youtube/v3/videos?upload_id=1")]
    [InlineData("https://www.googleapis.com.evil.test/upload/youtube/v3/videos?upload_id=1")]
    [InlineData("https://user@www.googleapis.com/upload/youtube/v3/videos?upload_id=1")]
    [InlineData("https://www.googleapis.com:8443/upload/youtube/v3/videos?upload_id=1")]
    [InlineData("https://www.googleapis.com/youtube/v3/videos?upload_id=1")]
    public async Task An_upload_address_that_is_not_Googles_own_is_never_handed_to_the_browser(string? location)
    {
        var started = await StartAsync(new Google { Location = location });

        Assert.Equal(SocialFailureCodes.PlatformRejected, started.ErrorCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "uploadLimitExceeded", SocialFailureCodes.RateLimited)]
    [InlineData(HttpStatusCode.BadRequest, "invalidTitle", SocialFailureCodes.PlatformRejected)]
    [InlineData(HttpStatusCode.Forbidden, "quotaExceeded", SocialFailureCodes.RateLimited)]
    [InlineData(HttpStatusCode.Forbidden, "forbidden", SocialFailureCodes.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized, "authError", SocialFailureCodes.TokenInvalid)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "backendError", SocialFailureCodes.PlatformUnavailable)]
    public async Task Googles_refusal_is_named_by_its_status_and_fixed_word_and_never_by_its_text(HttpStatusCode status, string word, string code)
    {
        var google = new Google
        {
            UploadStatus = status,
            UploadBody = "{\"error\":{\"message\":\"PRIVATE-TEXT\",\"errors\":[{\"reason\":\"" + word + "\"}]}}",
        };

        var started = await StartAsync(google);

        Assert.Equal(code, started.ErrorCode);
        Assert.Contains(word, started.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("PRIVATE", started.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_sign_in_Google_no_longer_accepts_is_token_invalid_and_opens_nothing()
    {
        var google = new Google { TokenStatus = HttpStatusCode.BadRequest, Token = """{"error":"invalid_grant"}""" };

        var started = await StartAsync(google);

        Assert.Equal(SocialFailureCodes.TokenInvalid, started.ErrorCode);
        Assert.Null(google.Opened);
    }

    [Fact]
    public async Task Another_networks_account_is_refused_before_any_call()
    {
        var google = new Google();

        var started = await Uploader(google).StartAsync(Channel(SocialPlatforms.Facebook), new SocialToken("T"), Video());

        Assert.Equal(SocialFailureCodes.InvalidRequest, started.ErrorCode);
        Assert.Empty(google.Calls);
    }

    [Theory]
    [InlineData("public", null, "public", true)]
    [InlineData("unlisted", null, "unlisted", false)]
    [InlineData("private", null, "private", false)]
    [InlineData("public", "2026-12-04T14:00:00Z", "private", true)]
    public async Task A_video_goes_with_the_privacy_and_the_time_the_person_chose(string privacy, string? at, string sent, bool told)
    {
        var google = new Google();

        var started = await StartAsync(google, v =>
        {
            v.Privacy = privacy;
            v.PublishAt = at is null ? null : DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
        });

        Assert.True(started.IsSuccess, started.Error);
        Assert.EndsWith($"&notifySubscribers={(told ? "true" : "false")}", google.Opened!.Address, StringComparison.Ordinal);
        using var body = JsonDocument.Parse(google.Opened.Body!);
        var status = body.RootElement.GetProperty("status");
        Assert.Equal(sent, status.GetProperty("privacyStatus").GetString());
        Assert.Equal(at, status.TryGetProperty("publishAt", out var written) ? written.GetString() : null);
    }

    // ----- After the file arrived -----

    private static Task<Result<SocialVideoOnNetwork>> FindAsync(Google google, string id = VideoId) =>
        Uploader(google).FindAsync(Channel(), new SocialToken("PRIVATE-YT-REFRESH"), id);

    [Fact]
    public async Task A_video_that_arrived_is_read_from_YouTube_and_never_from_the_browser()
    {
        var found = await FindAsync(new Google { Videos = VideoOn("UC111", "\"uploadStatus\":\"uploaded\",\"privacyStatus\":\"private\",\"publishAt\":\"2026-12-04T14:00:00Z\"") });

        Assert.True(found.IsSuccess, found.Error);
        Assert.Equal(("Payroll", "How it works.", "private"), (found.Value!.Title, found.Value.Description, found.Value.Privacy));
        Assert.Equal(new DateTime(2026, 12, 4, 14, 0, 0, DateTimeKind.Utc), found.Value.PublishAt);
    }

    public static TheoryData<string, string, string> NotFound() => new()
    {
        { "another channel's", VideoOn("UC222"), SocialFailureCodes.NotFound },
        { "another video", VideoOn("UC111", id: "zzz999ZZZ99"), SocialFailureCodes.NotFound },
        { "none", """{"items":[]}""", SocialFailureCodes.NotFound },
        { "no list", "{}", SocialFailureCodes.NotFound },
        { "rejected", VideoOn("UC111", "\"uploadStatus\":\"rejected\",\"privacyStatus\":\"public\""), SocialFailureCodes.PlatformRejected },
        { "no privacy", VideoOn("UC111", "\"uploadStatus\":\"uploaded\""), SocialFailureCodes.PlatformRejected },
        { "a time that is none", VideoOn("UC111", "\"uploadStatus\":\"uploaded\",\"privacyStatus\":\"private\",\"publishAt\":\"soon\""), SocialFailureCodes.PlatformRejected },
    };

    [Theory]
    [MemberData(nameof(NotFound))]
    public async Task A_video_YouTube_does_not_have_on_this_channel_is_not_taken(string why, string answer, string code)
    {
        var found = await FindAsync(new Google { Videos = answer });

        Assert.True(found.ErrorCode == code, why);
    }

    [Theory]
    [InlineData("")]
    [InlineData("a&b=c/../d")]
    [InlineData("abc123DEF45abc123DEF45abc123DEF45")]
    public async Task An_id_that_is_not_plain_asks_Google_nothing(string id)
    {
        var google = new Google();

        Assert.Equal(SocialFailureCodes.InvalidRequest, (await FindAsync(google, id)).ErrorCode);
        Assert.Empty(google.Calls);
    }

    private static SocialThumbnailRequest Picture(string type = "image/png", long bytes = 1000) => new() { VideoId = VideoId, ContentType = type, FileBytes = bytes };

    private static Task<Result<SocialVideoUploadStart>> ThumbnailAsync(Google google, SocialThumbnailRequest picture) =>
        Uploader(google).StartThumbnailAsync(Channel(), new SocialToken("PRIVATE-YT-REFRESH"), picture);

    [Fact]
    public async Task A_thumbnail_is_opened_for_a_video_on_this_channel_at_Googles_own_address()
    {
        var google = new Google();

        var started = await ThumbnailAsync(google, Picture());

        Assert.True(started.IsSuccess, started.Error);
        Assert.Equal(ThumbnailAddress, started.Value!.UploadUrl);
        Assert.Equal("https://www.googleapis.com/upload/youtube/v3/thumbnails/set?uploadType=resumable&videoId=abc123DEF45", google.Opened!.Address);
        Assert.Equal(("1000", "image/png", "https://geek-social.geekatyourspot.com"), (google.Opened.Length, google.Opened.Type, google.Opened.Origin));
    }

    [Fact]
    public async Task A_thumbnail_is_refused_for_another_channels_video_a_wrong_type_or_an_address_that_is_not_Googles()
    {
        var other = new Google { Videos = VideoOn("UC222") };
        Assert.Equal(SocialFailureCodes.NotFound, (await ThumbnailAsync(other, Picture())).ErrorCode);
        Assert.Null(other.Opened);

        var none = new Google();
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await ThumbnailAsync(none, Picture("image/gif"))).ErrorCode);
        Assert.Equal(SocialFailureCodes.InvalidRequest, (await ThumbnailAsync(none, Picture(bytes: 50L * 1024 * 1024 + 1))).ErrorCode);
        Assert.Empty(none.Calls);

        Assert.Equal(SocialFailureCodes.PlatformRejected,
            (await ThumbnailAsync(new Google { ThumbnailLocation = "https://evil.test/upload/youtube/v3/thumbnails/set" }, Picture())).ErrorCode);
    }

    // ----- What YouTube's pages say a video must be -----

    public static TheoryData<string, Action<SocialVideoUploadRequest>> Refused() => new()
    {
        { "no title", v => v.Title = "  " },
        { "a title of 101 characters", v => v.Title = new string('a', 101) },
        { "a title with <", v => v.Title = "a < b" },
        { "a description with >", v => v.Description = "a > b" },
        { "a description of 5001 bytes", v => v.Description = new string('é', 2500) + "a" },
        { "an empty file", v => v.FileBytes = 0 },
        { "a file over 256 GB", v => v.FileBytes = 256L * 1024 * 1024 * 1024 + 1 },
        { "a picture", v => v.ContentType = "image/png" },
        { "no type", v => v.ContentType = string.Empty },
        { "a type that carries another header", v => v.ContentType = "video/mp4\r\nX-Other: 1" },
        { "no answer about kids", v => v.MadeForKids = null },
        { "no answer about altered content", v => v.SyntheticMedia = null },
        { "no such privacy", v => v.Privacy = "friends" },
        { "a time on a private video", v => v.PublishAt = Now.UtcDateTime.AddDays(1) },
        { "a time that is not UTC", v => { v.Privacy = "public"; v.PublishAt = DateTime.SpecifyKind(Now.UtcDateTime.AddDays(1), DateTimeKind.Unspecified); } },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_video_YouTube_would_not_take_is_refused_before_any_call(string why, Action<SocialVideoUploadRequest> change)
    {
        var google = new Google();

        var started = await StartAsync(google, change);

        Assert.True(started.ErrorCode == SocialFailureCodes.InvalidRequest, why);
        Assert.Empty(google.Calls);
    }

    [Fact]
    public void A_title_of_100_characters_and_a_description_of_5000_bytes_are_taken()
    {
        var valid = SocialVideoUploadValidator.Validate(Video(v =>
        {
            v.Title = string.Concat(Enumerable.Repeat("😀", 100));
            v.Description = new string('é', 2500);
        }));

        Assert.True(valid.IsSuccess, valid.Error);
    }

    // ----- The person's action -----

    private sealed class FakeUploader : ISocialVideoUploader
    {
        public List<SocialVideoUploadRequest> Requests { get; } = new();
        public Result<SocialVideoUploadStart> Answer { get; set; } =
            Result<SocialVideoUploadStart>.Success(new SocialVideoUploadStart { UploadUrl = UploadAddress });

        public Task<Result<SocialVideoUploadStart>> StartAsync(
            SocialAccount account, SocialToken token, SocialVideoUploadRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(Answer);
        }

        public int Found { get; private set; }
        public Result<SocialVideoOnNetwork> Video { get; set; } = Result<SocialVideoOnNetwork>.Success(new SocialVideoOnNetwork
        {
            VideoId = VideoId, Title = "Payroll", Description = "How it works.", Privacy = "public",
        });

        public Task<Result<SocialVideoOnNetwork>> FindAsync(SocialAccount account, SocialToken token, string videoId, CancellationToken ct = default)
        {
            Found++;
            return Task.FromResult(Video);
        }

        public Task<Result<SocialVideoUploadStart>> StartThumbnailAsync(
            SocialAccount account, SocialToken token, SocialThumbnailRequest request, CancellationToken ct = default) => Task.FromResult(Answer);
    }

    /// <summary>The store the last <see cref="Build"/> used.</summary>
    private FakeSocialStore? Store { get; set; }

    private (SocialOperatorActions Actions, FakeUploader Uploader, List<Guid> Reconnects) Build(Action<SocialAccount>? change = null)
    {
        var account = Channel();
        change?.Invoke(account);
        var reconnects = new List<Guid>();
        var store = Store = new FakeSocialStore
        {
            OnGetAccount = _ => Result<SocialAccount>.Success(account),
            OnRecordAudit = audit => Result<ActionAudit>.Success(audit),
            OnMarkReconnectRequired = id =>
            {
                reconnects.Add(id);
                return Result<SocialAccount>.Success(account);
            },
        };
        var uploader = new FakeUploader();
        var services = new ServiceCollection().AddKeyedSingleton<ISocialVideoUploader>(SocialPlatforms.YouTube, uploader).BuildServiceProvider();
        var clock = new MetaEngagementReaderTests.FixedClock(Now);
        var tokens = SocialSendStepTests.FakeTokens.Good();
        var realtime = new FakeRealtime();
        var sender = new SocialSender(services, store, realtime, clock, new RecordingLog<SocialSender>());
        var actions = new SocialOperatorActions(store, new OutboundTextReviewer(), new FakeSendStep(), tokens, sender,
            new GeekAPI.Services.Social.Listener.SocialResync(services, store, tokens, new SocialWake(), clock, new RecordingLog<GeekAPI.Services.Social.Listener.SocialResync>()),
            new GeekAPI.Services.Social.Publishing.PostWriter(FakeModelClient.Never(), new RecordingLog<GeekAPI.Services.Social.Publishing.PostWriter>()),
            realtime, new FakeHeldPostScheduler(), clock, new RecordingLog<SocialOperatorActions>());
        return (actions, uploader, reconnects);
    }

    [Fact]
    public async Task A_person_opens_an_upload_with_the_words_the_Reviewer_passed()
    {
        var (actions, uploader, _) = Build();

        var started = await actions.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(), "user", CancellationToken.None);

        Assert.True(started.IsSuccess, started.Error);
        Assert.Equal(UploadAddress, started.Value!.Value!.UploadUrl);
        Assert.Equal("Test video", Assert.Single(uploader.Requests).Title);
    }

    [Theory]
    [InlineData("Call 561 555 0199", "A test.")]
    [InlineData("A test", "Write to someone@example.com.")]
    public async Task Words_the_Reviewer_refuses_open_nothing(string title, string description)
    {
        var (actions, uploader, _) = Build();

        var started = await actions.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(v =>
        {
            v.Title = title;
            v.Description = description;
        }), "user", CancellationToken.None);

        Assert.True(started.IsSuccess, started.Error);
        Assert.NotEmpty(started.Value!.Violations!);
        Assert.Empty(uploader.Requests);
    }

    [Fact]
    public async Task The_words_may_carry_the_address_of_the_page_they_are_written_from_and_no_other()
    {
        const string page = "https://geekatyourspot.com/tools/rippling";
        var (actions, uploader, _) = Build();

        var own = await actions.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(v =>
        {
            v.Description = $"See {page}";
            v.ApprovedLink = page;
        }), "user", CancellationToken.None);
        var other = await actions.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(v =>
        {
            v.Description = "See https://example.test/other";
            v.ApprovedLink = page;
        }), "user", CancellationToken.None);

        Assert.Null(own.Value!.Violations);
        Assert.NotEmpty(other.Value!.Violations!);
        Assert.Single(uploader.Requests);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(400)]
    public async Task A_time_that_is_past_or_too_far_opens_nothing(int days)
    {
        var (actions, uploader, _) = Build();

        var started = await actions.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(v =>
        {
            v.Privacy = "public";
            v.PublishAt = Now.UtcDateTime.AddDays(days);
        }), "user", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.InvalidRequest, started.ErrorCode);
        Assert.Empty(uploader.Requests);
    }

    [Theory]
    [InlineData("public", null, true)]
    [InlineData("unlisted", null, false)]
    [InlineData("private", "2026-12-04T14:00:00Z", false)]
    public async Task A_video_that_arrived_is_kept_as_YouTube_answers_it_and_once(string privacy, string? at, bool published)
    {
        var publishAt = at is null ? (DateTime?)null : DateTimeOffset.Parse(at, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime;
        var (actions, uploader, _) = Build();
        uploader.Video = Result<SocialVideoOnNetwork>.Success(new SocialVideoOnNetwork
        {
            VideoId = VideoId, Title = "Payroll", Description = "How it works.", Privacy = privacy, PublishAt = publishAt,
        });
        var store = Store!;
        RecordSocialPostCommand? kept = null;
        var rows = new List<SocialPost>();
        store.OnListPosts = (_, _) => Result<IReadOnlyList<SocialPost>>.Success(rows);
        store.OnRecordPost = command =>
        {
            kept = command;
            var row = new SocialPost { Id = Guid.NewGuid(), AccountId = command.AccountId, PlatformPostId = command.PlatformPostId, Text = command.Text };
            rows.Add(row);
            return Result<SocialPost>.Success(row);
        };

        var first = await actions.FinishVideoAsync(TestTenant.Id, AccountId, VideoId, "user", CancellationToken.None);
        var again = await actions.FinishVideoAsync(TestTenant.Id, AccountId, VideoId, "user", CancellationToken.None);

        Assert.True(first.IsSuccess, first.Error);
        Assert.Equal(first.Value!.Id, again.Value!.Id);
        Assert.Equal(1, uploader.Found);
        Assert.Equal(VideoId, Assert.Single(store.Audits).PlatformObjectId);
        Assert.Equal((SocialPostKinds.Video, "Payroll\n\nHow it works.", "https://www.youtube.com/watch?v=abc123DEF45"), (kept!.Kind, kept.Text, kept.LinkUrl));
        Assert.Equal(publishAt, kept.ScheduledFor);
        Assert.Equal(published ? Now.UtcDateTime : null, kept.PublishedAt);
    }

    [Fact]
    public async Task A_video_on_YouTube_that_cannot_be_kept_says_not_to_send_it_again()
    {
        var (actions, _, _) = Build();
        Store!.OnListPosts = (_, _) => Result<IReadOnlyList<SocialPost>>.Success(new List<SocialPost>());
        Store.OnRecordPost = _ => Result<SocialPost>.Failure("down", SocialFailureCodes.StoreUnavailable);

        var finished = await actions.FinishVideoAsync(TestTenant.Id, AccountId, VideoId, "user", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.OutcomeUnknown, finished.ErrorCode);
        Assert.Contains("Do not send it again", finished.Error);
    }

    [Fact]
    public async Task A_paused_or_disconnected_channel_opens_nothing()
    {
        var (paused, pausedUploader, _) = Build(a => a.SendsDisabled = true);
        var (gone, goneUploader, _) = Build(a => a.Status = SocialAccountStatuses.ReconnectRequired);

        Assert.Equal(SocialFailureCodes.Conflict,
            (await paused.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(), "user", CancellationToken.None)).ErrorCode);
        Assert.Equal(SocialFailureCodes.TokenInvalid,
            (await gone.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(), "user", CancellationToken.None)).ErrorCode);
        Assert.Empty(pausedUploader.Requests);
        Assert.Empty(goneUploader.Requests);
    }

    [Fact]
    public async Task A_network_with_no_video_upload_is_not_supported()
    {
        var (actions, uploader, _) = Build(a => a.Platform = SocialPlatforms.Facebook);

        var started = await actions.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(), "user", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.NotSupported, started.ErrorCode);
        Assert.Empty(uploader.Requests);
    }

    [Fact]
    public async Task A_sign_in_Google_refuses_marks_the_channel_for_reconnecting()
    {
        var (actions, uploader, reconnects) = Build();
        uploader.Answer = Result<SocialVideoUploadStart>.Failure("refused", SocialFailureCodes.TokenInvalid);

        var started = await actions.StartVideoUploadAsync(TestTenant.Id, AccountId, Video(), "user", CancellationToken.None);

        Assert.Equal(SocialFailureCodes.TokenInvalid, started.ErrorCode);
        Assert.Equal(AccountId, Assert.Single(reconnects));
    }
}
