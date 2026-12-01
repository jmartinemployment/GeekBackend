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
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 16, 0, 0, TimeSpan.Zero);
    private static readonly Guid AccountId = Guid.NewGuid();

    private sealed record Call(HttpMethod Method, string Address, string? Body, string? Auth, string? Origin, string? Length, string? Type);

    private sealed class Google : HttpMessageHandler
    {
        public List<Call> Calls { get; } = new();
        public string Channels { get; init; } = """{"items":[{"id":"UC111"}]}""";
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
    }

    private static (SocialOperatorActions Actions, FakeUploader Uploader, List<Guid> Reconnects) Build(Action<SocialAccount>? change = null)
    {
        var account = Channel();
        change?.Invoke(account);
        var reconnects = new List<Guid>();
        var store = new FakeSocialStore
        {
            OnGetAccount = _ => Result<SocialAccount>.Success(account),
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
