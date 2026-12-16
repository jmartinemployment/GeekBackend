using System.Net;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Social.Meta;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.DependencyInjection;
using static GeekBackend.Tests.Repurposing.PublisherTestKit;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The Instagram and Facebook Reel publishers. Preparation hands Meta the media server's one-hour fetch address and answers Meta's id;
/// at its time the status is read once, and only a ready Reel is published (Facebook: once its file is uploaded, since finish starts
/// Meta's processing). A Reel not ready fails with Meta's status, a Reel whose
/// preparation did not happen is prepared at its time and read once, and one prepared late says how short its lead was. Neither the
/// token nor the signed fetch address reaches a failure or a log line.
/// </summary>
public sealed class MetaReelPublishersTests
{
    private const string IgUser = "17841400000000001";
    private const string Page = "100000000000001";
    private const string Container = "17900000000000042";
    private const string Video = "1200000000000077";
    private static readonly string Graph = $"https://graph.facebook.test/{MetaOptions.GraphVersion}/";
    private static readonly string UploadAddress = $"https://{MetaGraphClient.UploadHost}/video-upload/{MetaOptions.GraphVersion}/{Video}";
    private static readonly Guid Clip = Guid.Parse("c2c2c2c2-0000-0000-0000-0000000000c2");

    private sealed class Setup
    {
        public Rig Rig { get; } = new();
        public Network Meta { get; }
        public ServiceProvider Provider { get; }
        private readonly RepurposingMediaSettings _media;

        public Setup(Func<Seen, HttpResponseMessage> meta, RepurposingMediaSettings? media = null)
        {
            Meta = new Network(meta);
            _media = media ?? PublisherTestKit.Media();
            Provider = Rig.Services(services =>
                services.AddTransient(_ => new MetaGraphClient(new HttpClient(Meta) { BaseAddress = new Uri("https://graph.facebook.test/") })));
        }

        private MediaUploadTokenSigner Signer() => new(_media, Rig.Clock);

        public InstagramReelPublisher Instagram() => new(Provider.GetRequiredService<IServiceScopeFactory>(), _media, Signer());

        public FacebookReelPublisher Facebook() => new(Provider.GetRequiredService<IServiceScopeFactory>(), _media, Signer());

        /// <summary>The fetch addresses Meta was handed, to show none of them reached a failure or a log line.</summary>
        public string[] FetchAddresses() => Meta.Calls
            .Select(c => c.Header("file_url") ?? (c.Body is { } body && body.Contains("video_url=", StringComparison.Ordinal) ? c.Form("video_url") : null))
            .Where(a => a is not null).Select(a => a!).ToArray();
    }

    private static Post Reel(string platform, string? preparedId = null, TimeSpan? lead = null) =>
        Post(platform, PostTypes.ShortVideo, "Close in three days", "How a monthly close got shorter.", Clip) with
        {
            PlatformMediaId = preparedId,
            PreparedAt = preparedId is null ? null : Time - (lead ?? PublishTimes.PrepareLead),
        };

    private static HttpResponseMessage Unexpected(Seen seen) => throw new InvalidOperationException($"No call expected: {seen.Method} {seen.Address}");

    // ----- Instagram -----

    private static Func<Seen, HttpResponseMessage> Instagram(string status = "FINISHED", Func<Seen, HttpResponseMessage>? publish = null, long used = 3) => seen =>
        seen.Address switch
        {
            var a when a == $"{Graph}{IgUser}/media" => Answer(HttpStatusCode.OK, new { id = Container }),
            var a when a == $"{Graph}{Container}?fields=status_code%2Cstatus" =>
                Answer(HttpStatusCode.OK, new { status_code = status, status = status == "ERROR" ? "Error: The video format is not supported." : status, id = Container }),
            var a when a == $"{Graph}{IgUser}/content_publishing_limit?fields=quota_usage%2Cconfig" =>
                Answer(HttpStatusCode.OK, new { data = new[] { new { quota_usage = used, config = new { quota_total = 100, quota_duration = 86400 } } } }),
            var a when a == $"{Graph}{IgUser}/media_publish" => (publish ?? (_ => Answer(HttpStatusCode.OK, new { id = "17950000000000099" })))(seen),
            _ => Unexpected(seen),
        };

    [Fact]
    public async Task Instagram_preparation_asks_for_a_reels_container_from_the_media_servers_fetch_address_and_answers_its_id()
    {
        var setup = new Setup(Instagram());
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var prepared = await setup.Instagram().PrepareAsync(Sending(Reel(PostPlatforms.Instagram), account), default);

        Assert.Equal(Container, prepared);
        var call = Assert.Single(setup.Meta.Calls);
        Assert.Equal((HttpMethod.Post, $"Bearer {AccessToken}"), (call.Method, call.Header("Authorization")));
        Assert.Equal(("REELS", "How a monthly close got shorter."), (call.Form("media_type"), call.Form("caption")));
        Assert.StartsWith($"{MediaServer}m/", call.Form("video_url"), StringComparison.Ordinal);
        setup.Rig.AssertNothingCarries([], setup.FetchAddresses());
    }

    [Fact]
    public async Task Instagrams_refusal_to_prepare_is_thrown_in_words_that_carry_no_token_or_address()
    {
        var setup = new Setup(_ => PlatformTestKit.Json(HttpStatusCode.BadRequest, """{"error":{"message":"Invalid parameter","type":"OAuthException","code":100,"error_subcode":2207026,"fbtrace_id":"AbC"}}"""));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var thrown = await Assert.ThrowsAsync<PostPreparationException>(() => setup.Instagram().PrepareAsync(Sending(Reel(PostPlatforms.Instagram), account), default));

        Assert.Equal("Instagram did not take the Reel to prepare. Meta refused the call (HTTP 400, error 100, subcode 2207026, trace AbC).", thrown.Message);
        setup.Rig.AssertNothingCarries([thrown.Message], setup.FetchAddresses());
    }

    [Fact]
    public async Task A_finished_instagram_reel_is_published_after_the_allowance_is_read_and_answers_the_media_id()
    {
        var setup = new Setup(Instagram());
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.Instagram().PublishAsync(Sending(Reel(PostPlatforms.Instagram, Container), account), default);

        Assert.Equal(PublishOutcome.Done("17950000000000099"), outcome);
        Assert.Equal(
            [$"{Graph}{Container}?fields=status_code%2Cstatus", $"{Graph}{IgUser}/content_publishing_limit?fields=quota_usage%2Cconfig", $"{Graph}{IgUser}/media_publish"],
            setup.Meta.Calls.Select(c => c.Address));
        Assert.Equal(Container, setup.Meta.Calls[2].Form("creation_id"));
    }

    [Fact]
    public async Task An_instagram_reel_not_finished_at_its_time_fails_naming_metas_status_and_is_not_published()
    {
        var setup = new Setup(Instagram("IN_PROGRESS"));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.Instagram().PublishAsync(Sending(Reel(PostPlatforms.Instagram, Container), account), default);

        Assert.Equal("Instagram had not finished preparing the Reel: its status was IN_PROGRESS: IN_PROGRESS. Nothing was published. Try Send now in a few minutes.", outcome.Error);
        Assert.Equal(PostFailureKinds.StillProcessing, outcome.FailureKind);
        Assert.Single(setup.Meta.Calls);
    }

    [Fact]
    public async Task An_instagram_reel_prepared_late_says_how_short_its_lead_was()
    {
        var setup = new Setup(Instagram("IN_PROGRESS"));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.Instagram().PublishAsync(Sending(Reel(PostPlatforms.Instagram, Container, TimeSpan.FromMinutes(4)), account), default);

        Assert.Contains("Meta was asked to prepare it only 4 minutes before its time, not 30, because GeekAPI was not running when it should have asked.", outcome.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_instagram_reel_never_prepared_is_prepared_at_its_time_and_read_once()
    {
        var setup = new Setup(Instagram("IN_PROGRESS"));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.Instagram().PublishAsync(Sending(Reel(PostPlatforms.Instagram), account), default);

        Assert.Equal([$"{Graph}{IgUser}/media", $"{Graph}{Container}?fields=status_code%2Cstatus"], setup.Meta.Calls.Select(c => c.Address));
        Assert.Contains("its status was IN_PROGRESS", outcome.Error, StringComparison.Ordinal);
        Assert.Contains("Meta was asked to prepare it only at its time, because the preparation 30 minutes ahead did not happen.", outcome.Error, StringComparison.Ordinal);
        Assert.EndsWith("Nothing was published. Try Send now in a few minutes.", outcome.Error, StringComparison.Ordinal);
        Assert.Equal(PostFailureKinds.StillProcessing, outcome.FailureKind);
        setup.Rig.AssertNothingCarries([outcome.Error], setup.FetchAddresses());
    }

    [Fact]
    public async Task An_instagram_reel_meta_could_not_prepare_fails_in_metas_words()
    {
        var setup = new Setup(Instagram("ERROR"));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.Instagram().PublishAsync(Sending(Reel(PostPlatforms.Instagram, Container), account), default);

        Assert.Equal("Instagram could not prepare the Reel (ERROR: Error: The video format is not supported.). Nothing was published.", outcome.Error);
    }

    [Fact]
    public async Task An_instagram_publish_that_ends_without_a_clear_answer_may_have_been_published()
    {
        var setup = new Setup(Instagram(publish: _ => PlatformTestKit.Json(HttpStatusCode.InternalServerError, """{"error":{"code":2,"message":"Service temporarily unavailable"}}""")));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.Instagram().PublishAsync(Sending(Reel(PostPlatforms.Instagram, Container), account), default);

        Assert.StartsWith("Publishing the Reel on Instagram ended without a clear answer.", outcome.Error, StringComparison.Ordinal);
        Assert.EndsWith("It may have been published: check the Instagram account before scheduling it again.", outcome.Error, StringComparison.Ordinal);
        setup.Rig.AssertNothingCarries([outcome.Error]);
    }

    [Fact]
    public async Task An_instagram_account_out_of_posts_for_the_day_publishes_nothing()
    {
        var setup = new Setup(Instagram(used: 100));
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var outcome = await setup.Instagram().PublishAsync(Sending(Reel(PostPlatforms.Instagram, Container), account), default);

        Assert.Equal("This Instagram account has published 100 of the 100 posts Instagram allows in 24 hours. Nothing was published.", outcome.Error);
        Assert.DoesNotContain(setup.Meta.Calls, c => c.Address.EndsWith("/media_publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_reel_is_not_prepared_without_the_media_server()
    {
        var setup = new Setup(Unexpected, NoMedia());
        var account = setup.Rig.Seed(SocialAccountPlatforms.Instagram, IgUser);

        var thrown = await Assert.ThrowsAsync<PostPreparationException>(() => setup.Instagram().PrepareAsync(Sending(Reel(PostPlatforms.Instagram), account), default));

        Assert.Equal(RepurposingMediaSettings.Unconfigured, thrown.Message);
        Assert.Empty(setup.Meta.Calls);
    }

    // ----- Facebook -----

    private static Func<Seen, HttpResponseMessage> Facebook(
        object? status = null, Func<Seen, HttpResponseMessage>? finish = null, string? uploadAddress = null) => seen =>
        seen.Address switch
        {
            var a when a == $"{Graph}{Page}/video_reels" && seen.Form("upload_phase") == "start" =>
                Answer(HttpStatusCode.OK, new { video_id = Video, upload_url = uploadAddress ?? UploadAddress }),
            var a when a == UploadAddress => Answer(HttpStatusCode.OK, new { success = true }),
            var a when a == $"{Graph}{Video}?fields=status" =>
                Answer(HttpStatusCode.OK, new { status = status ?? new { video_status = "ready", uploading_phase = new { status = "complete" }, processing_phase = new { status = "complete" } }, id = Video }),
            var a when a == $"{Graph}{Page}/video_reels" && seen.Form("upload_phase") == "finish" =>
                (finish ?? (_ => Answer(HttpStatusCode.OK, new { success = true })))(seen),
            _ => Unexpected(seen),
        };

    [Fact]
    public async Task Facebook_preparation_starts_the_reels_upload_and_has_meta_fetch_the_clip_by_its_hosted_address()
    {
        var setup = new Setup(Facebook());
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var prepared = await setup.Facebook().PrepareAsync(Sending(Reel(PostPlatforms.Facebook), page), default);

        Assert.Equal(Video, prepared);
        Assert.Equal([$"{Graph}{Page}/video_reels", UploadAddress], setup.Meta.Calls.Select(c => c.Address));
        Assert.Equal(($"Bearer {AccessToken}", "start"), (setup.Meta.Calls[0].Header("Authorization"), setup.Meta.Calls[0].Form("upload_phase")));
        var upload = setup.Meta.Calls[1];
        Assert.Equal((HttpMethod.Post, $"OAuth {AccessToken}"), (upload.Method, upload.Header("Authorization")));
        Assert.StartsWith($"{MediaServer}m/", upload.Header("file_url"), StringComparison.Ordinal);
        setup.Rig.AssertNothingCarries([], setup.FetchAddresses());
    }

    [Fact]
    public async Task An_upload_address_off_metas_upload_host_never_receives_the_token()
    {
        var setup = new Setup(Facebook(uploadAddress: "https://uploads.example.test/video"));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var thrown = await Assert.ThrowsAsync<PostPreparationException>(() => setup.Facebook().PrepareAsync(Sending(Reel(PostPlatforms.Facebook), page), default));

        Assert.Equal($"Facebook did not take the Reel's file. Meta named an upload address that is not https on {MetaGraphClient.UploadHost}, so nothing was sent to it.", thrown.Message);
        Assert.Single(setup.Meta.Calls);
    }

    [Fact]
    public async Task A_ready_facebook_reel_is_finished_as_published_with_its_description_and_answers_the_video_id()
    {
        var setup = new Setup(Facebook());
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook, Video), page), default);

        Assert.Equal(PublishOutcome.Done(Video), outcome);
        Assert.Equal([$"{Graph}{Video}?fields=status", $"{Graph}{Page}/video_reels"], setup.Meta.Calls.Select(c => c.Address));
        var finish = setup.Meta.Calls[1];
        Assert.Equal(("finish", Video, "PUBLISHED", "How a monthly close got shorter."),
            (finish.Form("upload_phase"), finish.Form("video_id"), finish.Form("video_state"), finish.Form("description")));
    }

    [Fact]
    public async Task An_uploaded_facebook_reel_whose_processing_has_not_started_is_finished_because_finish_starts_it()
    {
        // Post a12c1b22's status, read 7 hours apart on 16 Dec 2026: Meta processes a Reel only after upload_phase=finish.
        var setup = new Setup(Facebook(new
        {
            video_status = "upload_complete",
            uploading_phase = new { status = "complete" },
            processing_phase = new { status = "not_started" },
            publishing_phase = new { status = "not_started" },
        }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook, Video), page), default);

        Assert.Equal(PublishOutcome.Done(Video), outcome);
        Assert.Equal([$"{Graph}{Video}?fields=status", $"{Graph}{Page}/video_reels"], setup.Meta.Calls.Select(c => c.Address));
        var finish = setup.Meta.Calls[1];
        Assert.Equal(("finish", Video, "PUBLISHED", "How a monthly close got shorter."),
            (finish.Form("upload_phase"), finish.Form("video_id"), finish.Form("video_state"), finish.Form("description")));
    }

    [Fact]
    public async Task A_facebook_reel_whose_file_is_still_uploading_at_its_time_fails_naming_its_status_and_phases()
    {
        var setup = new Setup(Facebook(new { video_status = "processing", uploading_phase = new { status = "in_progress" }, processing_phase = new { status = "not_started" } }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook, Video), page), default);

        Assert.Equal(
            "Facebook had not finished receiving the Reel's file: its status was processing, uploading phase in_progress, processing phase not_started. Nothing was published. Try Send now in a few minutes.",
            outcome.Error);
        Assert.Equal(PostFailureKinds.StillProcessing, outcome.FailureKind);
        Assert.Single(setup.Meta.Calls);
    }

    [Fact]
    public async Task A_facebook_reel_whose_publishing_phase_is_complete_is_not_finished_again()
    {
        var setup = new Setup(Facebook(new { video_status = "ready", uploading_phase = new { status = "complete" }, publishing_phase = new { status = "complete" } }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook, Video), page), default);

        Assert.False(outcome.Published);
        Assert.Contains("Facebook says the Reel was published already", outcome.Error, StringComparison.Ordinal);
        Assert.Single(setup.Meta.Calls);
    }

    [Fact]
    public async Task A_facebook_reel_meta_could_not_process_fails_with_metas_message()
    {
        var setup = new Setup(Facebook(new { video_status = "error", processing_phase = new { status = "error", error = new { message = "The video file is corrupt." } } }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook, Video), page), default);

        Assert.Equal("Facebook could not prepare the Reel (its status was error, processing phase error, Meta said: The video file is corrupt.). Nothing was published.", outcome.Error);
    }

    [Fact]
    public async Task A_facebook_reel_never_prepared_is_uploaded_at_its_time_read_once_and_finished()
    {
        var setup = new Setup(Facebook(new { video_status = "upload_complete" }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook), page), default);

        Assert.Equal(PublishOutcome.Done(Video), outcome);
        Assert.Equal([$"{Graph}{Page}/video_reels", UploadAddress, $"{Graph}{Video}?fields=status", $"{Graph}{Page}/video_reels"],
            setup.Meta.Calls.Select(c => c.Address));
        Assert.Equal("finish", setup.Meta.Calls[3].Form("upload_phase"));
    }

    [Fact]
    public async Task A_facebook_reel_never_prepared_whose_upload_is_still_running_says_it_was_prepared_only_at_its_time()
    {
        var setup = new Setup(Facebook(new { video_status = "processing", uploading_phase = new { status = "in_progress" } }));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook), page), default);

        Assert.Equal([$"{Graph}{Page}/video_reels", UploadAddress, $"{Graph}{Video}?fields=status"], setup.Meta.Calls.Select(c => c.Address));
        Assert.Contains("uploading phase in_progress", outcome.Error, StringComparison.Ordinal);
        Assert.Contains("Meta was asked to prepare it only at its time", outcome.Error, StringComparison.Ordinal);
        setup.Rig.AssertNothingCarries([outcome.Error], setup.FetchAddresses());
    }

    [Fact]
    public async Task A_facebook_finish_that_ends_without_a_clear_answer_may_have_been_published()
    {
        var setup = new Setup(Facebook(finish: _ => throw new HttpRequestException("reset")));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook, Video), page), default);

        Assert.Equal(
            "Publishing the Reel on Facebook ended without a clear answer. The connection to Meta broke during the call. It may have been applied: check the Page before doing it again. It may have been published: check the Facebook account before scheduling it again.",
            outcome.Error);
        setup.Rig.AssertNothingCarries([outcome.Error]);
    }

    [Fact]
    public async Task Facebooks_refusal_to_finish_fails_with_nothing_published()
    {
        var setup = new Setup(Facebook(finish: _ => PlatformTestKit.Json(HttpStatusCode.Forbidden, """{"error":{"code":200,"message":"Permissions error","fbtrace_id":"XyZ"}}""")));
        var page = setup.Rig.Seed(SocialAccountPlatforms.Facebook, Page);

        var outcome = await setup.Facebook().PublishAsync(Sending(Reel(PostPlatforms.Facebook, Video), page), default);

        Assert.Equal("Facebook refused to publish the Reel. Meta refused the call (HTTP 403, error 200, trace XyZ). Nothing was published.", outcome.Error);
    }

    [Fact]
    public void Each_sends_a_short_video_through_its_own_network_and_needs_preparation()
    {
        var setup = new Setup(Unexpected);
        IPostPublisher instagram = setup.Instagram(), facebook = setup.Facebook();

        Assert.True(instagram.Sends(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo) && instagram.NeedsPreparation);
        Assert.True(facebook.Sends(SocialAccountPlatforms.Facebook, PostTypes.ShortVideo) && facebook.NeedsPreparation);
        Assert.False(instagram.Sends(SocialAccountPlatforms.Facebook, PostTypes.ShortVideo));
        Assert.False(facebook.Sends(SocialAccountPlatforms.Instagram, PostTypes.ShortVideo));
        Assert.False(facebook.Sends(SocialAccountPlatforms.Facebook, PostTypes.AuthorityPost));
    }
}
