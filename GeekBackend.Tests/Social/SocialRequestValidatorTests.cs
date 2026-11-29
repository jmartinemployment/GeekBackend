using GeekApplication.Models.Social;
using GeekApplication.Results;
using Xunit;

namespace GeekBackend.Tests.Social;

public class SocialRequestValidatorTests
{
    private static readonly DateTime Now = new(2026, 11, 9, 12, 0, 0, DateTimeKind.Utc);

    private static SocialPostRequest Link(string? title = "A title") => new()
    {
        Kind = SocialPostKinds.Link,
        Text = "Read this.",
        LinkUrl = "https://geekatyourspot.com/blog/example",
        LinkTitle = title,
    };

    private static SocialPostRequest Image() => new()
    {
        Kind = SocialPostKinds.Image,
        Text = "A caption.",
        ImageUrl = "https://geekatyourspot.com/images/example.jpg",
    };

    private static void AssertFails(Result result, string code)
    {
        Assert.False(result.IsSuccess);
        Assert.Equal(code, result.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(result.Error));
    }

    // --- publish ---------------------------------------------------------------------------

    [Fact]
    public void A_link_post_with_a_link_is_valid_on_facebook()
    {
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, Link(title: null), Now).IsSuccess);
    }

    [Theory]
    [InlineData(SocialPlatforms.LinkedInOrganization)]
    [InlineData(SocialPlatforms.LinkedInMember)]
    public void A_LinkedIn_link_post_needs_a_title(string platform)
    {
        AssertFails(SocialPostRequestValidator.Validate(platform, Link(title: " "), Now), SocialFailureCodes.InvalidRequest);
        Assert.True(SocialPostRequestValidator.Validate(platform, Link(), Now).IsSuccess);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/relative/path")]
    [InlineData("http://geekatyourspot.com/insecure")]
    public void A_link_post_needs_an_absolute_https_link(string? url)
    {
        var request = Link();
        request.LinkUrl = url;

        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void Instagram_has_no_link_posts()
    {
        var result = SocialPostRequestValidator.Validate(SocialPlatforms.Instagram, Link(), Now);

        AssertFails(result, SocialFailureCodes.NotSupported);
        Assert.Contains("image", result.Error);
    }

    [Fact]
    public void Instagram_needs_a_public_https_image()
    {
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Instagram, Image(), Now).IsSuccess);

        var noImage = Image();
        noImage.ImageUrl = null;
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Instagram, noImage, Now), SocialFailureCodes.InvalidRequest);

        var insecure = Image();
        insecure.ImageUrl = "http://geekatyourspot.com/images/example.jpg";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Instagram, insecure, Now), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void An_image_post_is_not_supported_where_the_matrix_has_not_verified_it()
    {
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInMember, Image(), Now), SocialFailureCodes.NotSupported);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.YouTube, Image(), Now), SocialFailureCodes.NotSupported);
    }

    private static SocialPostRequest Text() => new() { Kind = SocialPostKinds.Text, Text = "Open Saturday, 9 to 1." };

    [Fact]
    public void Facebook_publishes_a_text_post_with_no_link_and_no_picture()
    {
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, Text(), Now).IsSuccess);

        var withLink = Text();
        withLink.LinkUrl = "https://geekatyourspot.com/";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, withLink, Now), SocialFailureCodes.InvalidRequest);

        var withPicture = Text();
        withPicture.ImageUrl = "https://geekatyourspot.com/images/example.jpg";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, withPicture, Now), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void A_text_post_can_be_scheduled_inside_facebooks_window()
    {
        var scheduled = Text();
        scheduled.ScheduledFor = Now.AddHours(2);
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, scheduled, Now).IsSuccess);

        var tooSoon = Text();
        tooSoon.ScheduledFor = Now.AddMinutes(5);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, tooSoon, Now), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void Instagram_and_a_LinkedIn_profile_have_no_text_posts_and_a_LinkedIn_Page_has_them()
    {
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Instagram, Text(), Now), SocialFailureCodes.NotSupported);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInMember, Text(), Now), SocialFailureCodes.NotSupported);
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, Text(), Now).IsSuccess);
    }

    [Fact]
    public void Facebook_publishes_a_picture_post_with_a_public_https_image_and_no_link_and_may_schedule_it()
    {
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, Image(), Now).IsSuccess);

        var noImage = Image();
        noImage.ImageUrl = null;
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, noImage, Now), SocialFailureCodes.InvalidRequest);

        var insecure = Image();
        insecure.ImageUrl = "http://geekatyourspot.com/images/example.jpg";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, insecure, Now), SocialFailureCodes.InvalidRequest);

        var withLink = Image();
        withLink.LinkUrl = "https://geekatyourspot.com/";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, withLink, Now), SocialFailureCodes.InvalidRequest);

        var scheduled = Image();
        scheduled.ScheduledFor = Now.AddHours(2);
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, scheduled, Now).IsSuccess);

        var tooSoon = Image();
        tooSoon.ScheduledFor = Now.AddMinutes(5);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, tooSoon, Now), SocialFailureCodes.InvalidRequest);

        // Instagram's API has no way to schedule a post, so a scheduled picture is refused there.
        var instagram = Image();
        instagram.ScheduledFor = Now.AddHours(2);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Instagram, instagram, Now), SocialFailureCodes.NotSupported);
    }

    [Theory]
    [InlineData("title")]
    [InlineData("description")]
    [InlineData("image")]
    public void Facebook_refuses_a_link_title_description_or_picture_because_it_reads_them_from_the_page(string field)
    {
        var request = Link(title: null);
        switch (field)
        {
            case "title": request.LinkTitle = "Bookkeeping"; break;
            case "description": request.LinkDescription = "A guide."; break;
            default: request.ImageUrl = "https://geekatyourspot.com/a.png"; break;
        }

        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now), SocialFailureCodes.NotSupported);
    }

    [Fact]
    public void Only_the_platforms_whose_link_posts_take_a_preview_say_so_and_each_that_needs_a_title_takes_one()
    {
        foreach (var platform in SocialPlatforms.All)
        {
            var capabilities = SocialPlatformCapabilities.For(platform);
            if (capabilities.LinkPostNeedsTitle)
                Assert.True(capabilities.LinkPostTakesPreview, $"{platform} needs a title, so it must take one");
        }

        Assert.False(SocialPlatformCapabilities.For(SocialPlatforms.Facebook).LinkPostTakesPreview);
    }

    [Fact]
    public void A_LinkedIn_Page_link_post_takes_a_picture_and_a_LinkedIn_profile_link_post_does_not()
    {
        var request = Link();
        request.ImageUrl = "https://geekatyourspot.com/thumb.png";

        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, request, Now).IsSuccess);
        Assert.True(SocialPlatformCapabilities.For(SocialPlatforms.LinkedInOrganization).LinkPostTakesPicture);

        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInMember, request, Now), SocialFailureCodes.NotSupported);
        Assert.False(SocialPlatformCapabilities.For(SocialPlatforms.LinkedInMember).LinkPostTakesPicture);

        request.ImageUrl = "http://geekatyourspot.com/thumb.png";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, request, Now), SocialFailureCodes.InvalidRequest);
    }

    private static SocialPostRequest Video(string? address = "https://geekatyourspot.com/tour.mp4") => new()
    {
        Kind = SocialPostKinds.Video,
        Text = "A one-minute tour.",
        VideoUrl = address,
    };

    [Fact]
    public void A_LinkedIn_Page_takes_a_picture_post_and_a_video_post_with_an_https_address()
    {
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, Image(), Now).IsSuccess);
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, Video(), Now).IsSuccess);

        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, Video(null), Now), SocialFailureCodes.InvalidRequest);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, Video("http://geekatyourspot.com/tour.mp4"), Now), SocialFailureCodes.InvalidRequest);
    }

    [Theory]
    [InlineData(SocialPlatforms.Facebook)]
    [InlineData(SocialPlatforms.Instagram)]
    [InlineData(SocialPlatforms.LinkedInMember)]
    [InlineData(SocialPlatforms.YouTube)]
    public void Only_a_LinkedIn_Page_takes_a_video_post(string platform) =>
        AssertFails(SocialPostRequestValidator.Validate(platform, Video(), Now), SocialFailureCodes.NotSupported);

    [Fact]
    public void A_video_post_carries_no_link_or_picture_and_no_other_post_carries_a_video()
    {
        var withLink = Video();
        withLink.LinkUrl = "https://geekatyourspot.com";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, withLink, Now), SocialFailureCodes.InvalidRequest);

        var withPicture = Video();
        withPicture.ImageUrl = "https://geekatyourspot.com/a.png";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, withPicture, Now), SocialFailureCodes.InvalidRequest);

        var text = new SocialPostRequest { Kind = SocialPostKinds.Text, Text = "Hello.", VideoUrl = "https://geekatyourspot.com/tour.mp4" };
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, text, Now), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void An_unknown_platform_or_kind_is_invalid()
    {
        AssertFails(SocialPostRequestValidator.Validate("myspace", Link(), Now), SocialFailureCodes.InvalidRequest);

        var request = Link();
        request.Kind = "story";
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void Facebook_schedules_between_ten_minutes_and_thirty_days_in_UTC()
    {
        var request = Link(title: null);

        request.ScheduledFor = Now.AddMinutes(9);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now), SocialFailureCodes.InvalidRequest);

        request.ScheduledFor = Now.AddMinutes(10);
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now).IsSuccess);

        request.ScheduledFor = Now.AddDays(30);
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now).IsSuccess);

        request.ScheduledFor = Now.AddDays(30).AddMinutes(1);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now), SocialFailureCodes.InvalidRequest);

        request.ScheduledFor = DateTime.SpecifyKind(Now.AddHours(2), DateTimeKind.Unspecified);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, request, Now), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void A_platform_without_scheduling_refuses_a_scheduled_post()
    {
        var request = Link();
        request.ScheduledFor = Now.AddDays(1);

        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, request, Now), SocialFailureCodes.NotSupported);
    }

    [Fact]
    public void A_null_request_throws()
    {
        Assert.Throws<ArgumentNullException>(() => SocialPostRequestValidator.Validate(SocialPlatforms.Facebook, null!, Now));
    }

    // --- reply -----------------------------------------------------------------------------

    [Theory]
    [InlineData(SocialPlatforms.Facebook)]
    [InlineData(SocialPlatforms.Instagram)]
    [InlineData(SocialPlatforms.LinkedInOrganization)]
    public void A_reply_is_valid_where_the_agent_can_reply(string platform)
    {
        var request = new SocialReplyRequest { PlatformPostId = "p1", ParentPlatformCommentId = "c1", Text = "Thank you." };

        Assert.True(SocialReplyRequestValidator.Validate(platform, request).IsSuccess);
    }

    [Fact]
    public void A_LinkedIn_member_cannot_reply()
    {
        var request = new SocialReplyRequest { PlatformPostId = "p1", ParentPlatformCommentId = "c1", Text = "Thank you." };

        AssertFails(SocialReplyRequestValidator.Validate(SocialPlatforms.LinkedInMember, request), SocialFailureCodes.NotSupported);
    }

    [Theory]
    [InlineData("", "c1", "text")]
    [InlineData("p1", " ", "text")]
    [InlineData("p1", "c1", "  ")]
    public void A_reply_needs_a_post_a_comment_and_text(string post, string comment, string text)
    {
        var request = new SocialReplyRequest { PlatformPostId = post, ParentPlatformCommentId = comment, Text = text };

        AssertFails(SocialReplyRequestValidator.Validate(SocialPlatforms.Facebook, request), SocialFailureCodes.InvalidRequest);
    }

    // --- reaction --------------------------------------------------------------------------

    private static SocialReactionRequest Reaction(string type) => new()
    {
        TargetKind = SocialTargetKinds.Comment,
        PlatformTargetId = "c1",
        ReactionType = type,
    };

    [Fact]
    public void Facebook_accepts_LIKE_and_refuses_every_other_reaction()
    {
        Assert.True(SocialReactionRequestValidator.Validate(SocialPlatforms.Facebook, Reaction(SocialReactionTypes.Like)).IsSuccess);

        var result = SocialReactionRequestValidator.Validate(SocialPlatforms.Facebook, Reaction(SocialReactionTypes.Praise));
        AssertFails(result, SocialFailureCodes.NotSupported);
        Assert.Contains("LIKE", result.Error);
    }

    [Fact]
    public void LinkedIn_organization_accepts_its_six_reactions_and_refuses_MAYBE()
    {
        foreach (var type in SocialPlatformCapabilities.For(SocialPlatforms.LinkedInOrganization).ReactionTypes)
            Assert.True(SocialReactionRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, Reaction(type)).IsSuccess, type);

        AssertFails(SocialReactionRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, Reaction("MAYBE")), SocialFailureCodes.NotSupported);
    }

    [Theory]
    [InlineData(SocialPlatforms.Instagram)]
    [InlineData(SocialPlatforms.LinkedInMember)]
    public void A_platform_with_no_reactions_refuses_every_one(string platform)
    {
        AssertFails(SocialReactionRequestValidator.Validate(platform, Reaction(SocialReactionTypes.Like)), SocialFailureCodes.NotSupported);
    }

    [Fact]
    public void A_reaction_needs_a_known_target_kind_and_a_target_id()
    {
        var badKind = Reaction(SocialReactionTypes.Like);
        badKind.TargetKind = "profile";
        AssertFails(SocialReactionRequestValidator.Validate(SocialPlatforms.Facebook, badKind), SocialFailureCodes.InvalidRequest);

        var noTarget = Reaction(SocialReactionTypes.Like);
        noTarget.PlatformTargetId = "";
        AssertFails(SocialReactionRequestValidator.Validate(SocialPlatforms.Facebook, noTarget), SocialFailureCodes.InvalidRequest);
    }

    [Fact]
    public void A_file_from_the_computer_stands_in_for_a_LinkedIn_Pages_picture_or_video_address()
    {
        var id = Guid.NewGuid();

        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization,
            new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "A caption.", MediaUploadId = id }, Now).IsSuccess);
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization,
            new SocialPostRequest { Kind = SocialPostKinds.Video, Text = "A tour.", MediaUploadId = id }, Now).IsSuccess);
        var link = Link();
        link.MediaUploadId = id;
        Assert.True(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, link, Now).IsSuccess);
        Assert.True(SocialPlatformCapabilities.For(SocialPlatforms.LinkedInOrganization).TakesMediaUploads);
    }

    [Fact]
    public void A_file_from_the_computer_is_refused_where_the_network_needs_an_address_beside_an_address_on_a_text_post_or_with_a_time()
    {
        var id = Guid.NewGuid();
        var both = new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "A caption.", ImageUrl = "https://geekatyourspot.com/a.png", MediaUploadId = id };
        var text = new SocialPostRequest { Kind = SocialPostKinds.Text, Text = "Hello.", MediaUploadId = id };
        var scheduled = new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "A caption.", MediaUploadId = id, ScheduledFor = Now.AddDays(1) };
        var empty = new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "A caption.", MediaUploadId = Guid.Empty };

        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.Instagram,
            new SocialPostRequest { Kind = SocialPostKinds.Image, Text = "A caption.", MediaUploadId = id }, Now), SocialFailureCodes.NotSupported);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, both, Now), SocialFailureCodes.InvalidRequest);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, text, Now), SocialFailureCodes.InvalidRequest);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, scheduled, Now), SocialFailureCodes.InvalidRequest);
        AssertFails(SocialPostRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, empty, Now), SocialFailureCodes.InvalidRequest);
        Assert.Equal(new[] { SocialPlatforms.LinkedInOrganization },
            SocialPlatforms.All.Where(p => SocialPlatformCapabilities.For(p).TakesMediaUploads).ToArray());
    }
}
