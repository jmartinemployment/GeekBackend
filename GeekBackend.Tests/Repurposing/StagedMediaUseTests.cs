using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The one rule for whether a staged file is still needed (Geek-Social-v2/plans/media-library.md, "The media server, as staging"), read
/// from every run, draft and post that names it. The staging rule and the Media Server page both take their answer from it.
/// </summary>
public sealed class StagedMediaUseTests
{
    private static readonly Guid File = Guid.Parse("cccccccc-0000-0000-0000-0000000000a1");
    private static readonly DateTimeOffset March = DateTimeOffset.Parse("2027-03-01T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset May = DateTimeOffset.Parse("2027-05-01T09:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    private static MediaRunUse Run(string status) => new(Guid.NewGuid(), status);

    private static MediaDraftUse Draft(bool done) => new(Guid.NewGuid(), PostPlatforms.LinkedIn, "carousel_pdf", "Spring", done);

    private static MediaPostUse Post(string platform, string status, DateTimeOffset at) => new(Guid.NewGuid(), platform, "short_video", status, at);

    private static StagedMediaUse Use(MediaRunUse[]? runs = null, MediaDraftUse[]? drafts = null, MediaPostUse[]? posts = null) =>
        StagedMediaUse.From(File, "Ads/spring.png", runs ?? [], drafts ?? [], posts ?? []);

    [Fact]
    public void A_file_nothing_has_named_is_neither_used_nor_needed()
    {
        var use = Use();

        Assert.Equal((false, false), (use.Used, use.Needed));
        Assert.Equal(new MediaReference(File, Referenced: false, Used: false), use.ToReference());
        Assert.Equal("Ads/spring.png", use.LibraryName);
    }

    [Theory]
    [InlineData(AgentRunStatuses.Queued, true)]
    [InlineData(AgentRunStatuses.WaitingForVps, true)]
    [InlineData(AgentRunStatuses.InProgress, true)]
    [InlineData(AgentRunStatuses.Completed, false)]
    [InlineData(AgentRunStatuses.Failed, false)]
    public void A_run_needs_its_file_until_it_finishes_or_fails_and_has_used_it_either_way(string status, bool needed)
    {
        var run = Run(status);

        var use = Use(runs: [run]);

        Assert.Equal((true, needed), (use.Used, use.Needed));
        Assert.Equal(needed ? [run] : [], use.Runs);
    }

    [Fact]
    public void A_draft_needs_its_file_until_one_of_its_posts_is_published_or_not_sent()
    {
        var waiting = Draft(done: false);
        var sent = Draft(done: true);

        Assert.Equal([waiting], Use(drafts: [waiting, sent]).Drafts);
        var done = Use(drafts: [sent]);
        Assert.Equal((true, false), (done.Used, done.Needed));
    }

    [Theory]
    [InlineData(PostStatuses.Scheduled, true)]
    [InlineData(PostStatuses.Publishing, true)]
    [InlineData(PostStatuses.Failed, true)]
    [InlineData(PostStatuses.Published, false)]
    public void A_post_needs_its_file_until_it_is_published_and_a_failed_one_may_be_scheduled_again(string status, bool needed)
    {
        var post = Post(PostPlatforms.Facebook, status, March);

        var use = Use(posts: [post]);

        Assert.Equal((true, needed), (use.Used, use.Needed));
        Assert.Equal(needed ? [post] : [], use.Posts);
    }

    [Fact]
    public void A_file_going_to_facebook_in_march_and_linkedin_in_may_is_kept_until_may()
    {
        var facebook = Post(PostPlatforms.Facebook, PostStatuses.Scheduled, March);
        var linkedIn = Post(PostPlatforms.LinkedIn, PostStatuses.Scheduled, May);

        var before = Use(posts: [facebook, linkedIn]);
        var afterMarch = Use(posts: [facebook with { Status = PostStatuses.Published }, linkedIn]);
        var afterMay = Use(posts: [facebook with { Status = PostStatuses.Published }, linkedIn with { Status = PostStatuses.Published }]);

        Assert.Equal([facebook, linkedIn], before.Posts);
        Assert.Equal([linkedIn], afterMarch.Posts);
        Assert.True(afterMarch.ToReference().Referenced);
        Assert.Empty(afterMay.Posts);
        Assert.Equal(new MediaReference(File, Referenced: false, Used: true), afterMay.ToReference());
    }

    [Fact]
    public void A_long_video_cut_into_shorts_is_needed_while_its_run_works_and_then_only_by_what_names_it()
    {
        var running = Use(runs: [Run(AgentRunStatuses.InProgress)]);
        var finished = Use(runs: [Run(AgentRunStatuses.Completed)]);

        Assert.True(running.Needed);
        Assert.Equal(new MediaReference(File, Referenced: false, Used: true), finished.ToReference());
    }
}
