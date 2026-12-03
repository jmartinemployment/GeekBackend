using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using static GeekBackend.Tests.Repurposing.RepurposeOrchestratorTests;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The seam between a run and Publishing. A run's article is rendered by the one renderer, with its CTA as a closing link once the run
/// has passed; a run from a published page writes none. A carousel draft comes back as the PDF the deck renderer makes. Scheduling copies
/// a draft into a post, so a later edit to the draft leaves the post as it was scheduled; an article or a script is never a post. A post
/// scheduled is armed and one deleted is disarmed; every change is announced to the workspace, and a refusal arms and announces nothing.
/// </summary>
public class DraftsAndPostsRoutesTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a1");

    private sealed class OneWorkspace : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(WorkspaceId, ownerUserId, "Geek", 1, DateTimeOffset.UtcNow)));
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class OneRun(AgentRun run) : IAgentRunStore
    {
        public Task<Result<AgentRun>> GetAsync(Guid workspaceId, Guid runId, CancellationToken ct = default) =>
            Task.FromResult(workspaceId == run.WorkspaceId && runId == run.Id
                ? Result<AgentRun>.Success(run)
                : Result<AgentRun>.Failure("No run has that id.", StoreFailureCodes.NotFound));
        public Task<Result<AgentRun>> CreateAsync(Guid workspaceId, CreateAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRun>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableAgentRun>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ExpireVpsWaitAsync(Guid runId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRunClaim>> ClaimAsync(Guid runId, ClaimAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> AdvanceAsync(Guid runId, AdvanceAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> WaitForVpsAsync(Guid runId, WaitForVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ReleaseAsync(Guid runId, ReleaseAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAsync(Guid runId, FailAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> ResumeAfterVpsAsync(Guid workspaceId, Guid runId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<AgentRun>> FailAfterVpsAsync(Guid workspaceId, Guid runId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<AgentRunDraft>>> CompleteWithDraftsAsync(Guid runId, CompleteAgentRunCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>One workspace's draft, edited in place, and the answer a delete gets.</summary>
    private sealed class OneDraft(AgentRunDraft draft) : IAgentRunDraftStore
    {
        public AgentRunDraft Current { get; private set; } = draft;
        public Result<AgentRunDraft>? DeleteAnswer { get; set; }

        private bool Mine(Guid workspaceId, Guid draftId) => workspaceId == Current.WorkspaceId && draftId == Current.Id;

        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Mine(workspaceId, draftId)
                ? Result<AgentRunDraft>.Success(Current)
                : Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));

        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default)
        {
            if (!Mine(workspaceId, draftId)) return Task.FromResult(Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));
            Current = Current with { Title = command.Title, BodyText = command.BodyText };
            return Task.FromResult(Result<AgentRunDraft>.Success(Current));
        }

        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(DeleteAnswer ?? (Mine(workspaceId, draftId)
                ? Result<AgentRunDraft>.Success(Current)
                : Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound)));

        public Task<Result<IReadOnlyList<AgentRunDraft>>> ListAsync(Guid workspaceId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The posts written from drafts, as Publishing's store keeps them, and the answer the next write gets instead.</summary>
    private sealed class Posts : IPostStore
    {
        public List<NewPostCommand> Created { get; } = [];
        public List<Post> Stored { get; } = [];
        public Result<Post>? CreateAnswer { get; set; }

        public Task<Result<Post>> CreateAsync(Guid workspaceId, NewPostCommand command, CancellationToken ct = default)
        {
            Created.Add(command);
            if (CreateAnswer is { } answer) return Task.FromResult(answer);
            var now = DateTimeOffset.UtcNow;
            var post = new Post(Guid.NewGuid(), workspaceId, command.DraftId, command.Platform, command.PostType, command.Title, command.BodyText,
                command.MediaId, command.CarouselSlides, command.Hashtags, PostStatuses.Scheduled, command.ScheduledFor, null, null, now, now,
                command.AccountId, YouTubePrivacy: command.YouTube?.Privacy, YouTubeMadeForKids: command.YouTube?.MadeForKids,
                YouTubeAlteredContent: command.YouTube?.AlteredContent);
            Stored.Add(post);
            return Task.FromResult(Result<Post>.Success(post));
        }

        public Task<Result<Post>> DeleteAsync(Guid workspaceId, Guid postId, CancellationToken ct = default)
        {
            var post = Stored.SingleOrDefault(p => p.WorkspaceId == workspaceId && p.Id == postId);
            if (post is null) return Task.FromResult(Result<Post>.Failure("No post has that id.", StoreFailureCodes.NotFound));
            Stored.Remove(post);
            return Task.FromResult(Result<Post>.Success(post));
        }

        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>What the routes asked of the publishing schedule.</summary>
    private sealed class Publishing : IPublishSchedule
    {
        public List<SenderPost> Watched { get; } = [];
        public List<Guid> Forgotten { get; } = [];
        public bool SendsAll { get; set; } = true;

        public bool Sends(string network, string postType) => SendsAll;

        public void Watch(SenderPost post) => Watched.Add(post);

        public void Forget(Guid postId) => Forgotten.Add(postId);
    }

    private static ControllerContext SignedIn() => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
    };

    private static MultiAgentRunsController Runs(
        AgentRun? run = null, OneDraft? drafts = null, RepurposingMediaTests.Heard? heard = null, StagingCalls? staging = null) =>
        new(new OneWorkspace(), new OneRun(run ?? Run(RepurposeOutputs())), null!, drafts ?? new OneDraft(Carousel()), null!, null!,
            Options.Create(new CompanyProfileOptions()), heard ?? new RepurposingMediaTests.Heard(), staging ?? new StagingCalls())
        {
            ControllerContext = SignedIn(),
        };

    private static PostsController PostRoutes(
        OneDraft drafts, Posts? posts = null, Publishing? publishing = null, RepurposingMediaTests.Heard? heard = null, StagingCalls? staging = null) =>
        new(new OneWorkspace(), drafts, posts ?? new Posts(), publishing ?? new Publishing(), heard ?? new RepurposingMediaTests.Heard(), staging ?? new StagingCalls())
        {
            ControllerContext = SignedIn(),
        };

    private static RepurposeOutputs RepurposeOutputs(bool passed = true)
    {
        var outputs = Written();
        if (passed) outputs.Cta = new ChosenCta(CtaId.ToString(), "Close review", "https://site.test/review");
        return outputs;
    }

    private static AgentRun Run(RepurposeOutputs outputs, Guid? page = null) => new(
        Guid.NewGuid(), WorkspaceId, AgentRunMethods.Repurpose, page is null ? AgentRunSourceTypes.Text : AgentRunSourceTypes.RagProject,
        page is null ? null : Guid.NewGuid(), null, page, null, page is null ? SourceText : null, "Closing faster", AgentRunStatuses.InProgress,
        AgentRunSteps.PlannerInsertion, outputs.Brief is null ? null : outputs.BriefJson(),
        outputs.Post is null && outputs.Article is null ? null : outputs.EditorialJson(), null, null,
        [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static AgentRunDraft Carousel(string type = PostTypes.CarouselPdf) => new(
        Guid.NewGuid(), WorkspaceId, Guid.NewGuid(), AgentRunMethods.Repurpose, PostPlatforms.LinkedIn, type, "Shorter close", "Shorter close", null,
        type == PostTypes.CarouselPdf ? JsonSerializer.SerializeToElement(Written().Carousel!.Slides, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null,
        null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static AgentRunDraft YouTubeShort() => new(
        Guid.NewGuid(), WorkspaceId, Guid.NewGuid(), AgentRunMethods.Repurpose, PostPlatforms.YouTube, PostTypes.ShortVideo, "Close in three days",
        "How the close got shorter.", Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static int StatusOf(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).StatusCode ?? 200;

    private static string? ErrorOf(IActionResult result)
    {
        var value = Assert.IsAssignableFrom<ObjectResult>(result).Value!;
        return (string?)value.GetType().GetProperty("error")!.GetValue(value);
    }

    private static PostsController.SchedulePostRequest Request(Guid? draft, Guid? account, DateTimeOffset? at, PostsController.YouTubeSettingsRequest? youTube = null) =>
        new(draft, account, at, youTube);

    // ----- The run's article and drafts -----

    [Fact]
    public async Task A_passed_article_is_rendered_by_the_one_renderer_and_closes_on_its_cta()
    {
        var run = Run(RepurposeOutputs());

        var view = Assert.IsType<MultiAgentRunsController.ArticleView>(Assert.IsType<OkObjectResult>(await Runs(run).Article(run.Id, default)).Value);

        Assert.Equal("Why the close drags", view.Title);
        Assert.Contains("<h2", view.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://site.test/review\"", view.Html, StringComparison.Ordinal);
        Assert.Equal("https://site.test/review", view.Cta!.TargetUrl);
    }

    [Fact]
    public async Task An_article_not_yet_passed_carries_no_link()
    {
        var run = Run(RepurposeOutputs(passed: false));

        var view = Assert.IsType<MultiAgentRunsController.ArticleView>(Assert.IsType<OkObjectResult>(await Runs(run).Article(run.Id, default)).Value);

        Assert.DoesNotContain("href=", view.Html, StringComparison.Ordinal);
        Assert.Null(view.Cta);
    }

    [Fact]
    public async Task A_run_from_a_published_page_or_without_its_article_yet_answers_not_found()
    {
        var fromPage = Run(RepurposeOutputs(), page: Guid.NewGuid());
        Assert.Equal(404, StatusOf(await Runs(fromPage).Article(fromPage.Id, default)));

        var unwritten = Run(new RepurposeOutputs { Brief = Written().Brief });
        Assert.Equal(404, StatusOf(await Runs(unwritten).Article(unwritten.Id, default)));

        Assert.Equal(404, StatusOf(await Runs(fromPage).Article(Guid.NewGuid(), default)));
    }

    [Fact]
    public async Task A_carousel_draft_comes_back_as_its_pdf_and_any_other_draft_is_refused()
    {
        var carousel = Carousel();
        var file = Assert.IsType<FileContentResult>(await Runs(drafts: new OneDraft(carousel)).CarouselPdf(carousel.Id, default));

        Assert.Equal("application/pdf", file.ContentType);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(file.FileContents, 0, 4));

        var post = Carousel(PostTypes.AuthorityPost);
        Assert.Equal(400, StatusOf(await Runs(drafts: new OneDraft(post)).CarouselPdf(post.Id, default)));
    }

    [Fact]
    public async Task A_draft_edit_or_delete_is_announced_and_a_refusal_announces_nothing()
    {
        var carousel = Carousel();
        var drafts = new OneDraft(carousel);
        var heard = new RepurposingMediaTests.Heard();
        var routes = Runs(drafts: drafts, heard: heard);

        Assert.IsType<OkObjectResult>(await routes.UpdateDraft(carousel.Id, new UpdateDraftCommand(null, "Edited.", null), default));
        Assert.IsType<OkObjectResult>(await routes.DeleteDraft(carousel.Id, default));
        Assert.Equal([(carousel.Id, false), (carousel.Id, true)], heard.Drafts);

        Assert.Equal(404, StatusOf(await routes.UpdateDraft(Guid.NewGuid(), new UpdateDraftCommand(null, "Edited.", null), default)));
        drafts.DeleteAnswer = Result<AgentRunDraft>.Failure("A post from this draft is scheduled or being sent.", StoreFailureCodes.Conflict);
        Assert.Equal(409, StatusOf(await routes.DeleteDraft(carousel.Id, default)));
        Assert.Equal(2, heard.Drafts.Count);
    }

    [Fact]
    public async Task A_deleted_draft_puts_its_file_to_the_staging_rule_and_a_refused_delete_does_not()
    {
        var shortVideo = YouTubeShort();
        var drafts = new OneDraft(shortVideo);
        var staging = new StagingCalls();
        var routes = Runs(drafts: drafts, staging: staging);

        drafts.DeleteAnswer = Result<AgentRunDraft>.Failure("A post from this draft is scheduled or being sent.", StoreFailureCodes.Conflict);
        Assert.Equal(409, StatusOf(await routes.DeleteDraft(shortVideo.Id, default)));
        Assert.Empty(staging.Asked);

        drafts.DeleteAnswer = null;
        var deleted = Assert.IsType<AgentRunDraft>(Assert.IsType<OkObjectResult>(await routes.DeleteDraft(shortVideo.Id, default)).Value);

        Assert.Equal(shortVideo.Id, deleted.Id);
        Assert.Equal([(WorkspaceId, shortVideo.MediaId!.Value)], staging.Asked);
    }

    [Fact]
    public async Task A_deleted_draft_with_no_file_asks_the_staging_rule_nothing()
    {
        var carousel = Carousel();
        var staging = new StagingCalls();

        Assert.IsType<OkObjectResult>(await Runs(drafts: new OneDraft(carousel), staging: staging).DeleteDraft(carousel.Id, default));

        Assert.Empty(staging.Asked);
    }

    [Fact]
    public async Task A_rule_that_fails_never_changes_the_deletes_answer()
    {
        var shortVideo = YouTubeShort();
        var staging = new StagingCalls { Answer = GeekAPI.Services.ContentCreator.MultiAgent.Media.MediaStagingOutcome.Failed };

        Assert.IsType<OkObjectResult>(await Runs(drafts: new OneDraft(shortVideo), staging: staging).DeleteDraft(shortVideo.Id, default));

        Assert.Single(staging.Asked);
    }

    // ----- Scheduling: a draft copied into a post -----

    [Fact]
    public async Task Scheduling_copies_the_draft_into_a_post_and_arms_it_and_deleting_the_post_disarms_it()
    {
        var carousel = Carousel();
        var posts = new Posts();
        var publishing = new Publishing();
        var account = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(3);
        var routes = PostRoutes(new OneDraft(carousel), posts, publishing);

        var post = Assert.IsType<Post>(Assert.IsType<OkObjectResult>(await routes.Schedule(Request(carousel.Id, account, at), default)).Value);

        var copied = Assert.Single(posts.Created);
        Assert.Equal((carousel.Id, carousel.Platform, carousel.PostType, carousel.Title, carousel.BodyText, account, at),
            (copied.DraftId, copied.Platform, copied.PostType, copied.Title, copied.BodyText, copied.AccountId, copied.ScheduledFor));
        Assert.Equal(carousel.CarouselSlides!.Value.GetRawText(), copied.CarouselSlides!.Value.GetRawText());
        var watched = Assert.Single(publishing.Watched);
        Assert.Equal((post.Id, PostStatuses.Scheduled, at), (watched.Id, watched.Status, watched.ScheduledFor));

        Assert.IsType<OkObjectResult>(await routes.Delete(post.Id, default));
        Assert.Equal([post.Id], publishing.Forgotten);
    }

    [Fact]
    public async Task An_unscheduled_post_puts_its_file_to_the_staging_rule_and_a_refused_delete_does_not()
    {
        var shortVideo = YouTubeShort();
        var staging = new StagingCalls();
        var routes = PostRoutes(new OneDraft(shortVideo), staging: staging);
        var post = Assert.IsType<Post>(Assert.IsType<OkObjectResult>(await routes.Schedule(
            Request(shortVideo.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3), new(YouTubePrivacies.Public, false, false)), default)).Value);
        Assert.Empty(staging.Asked);

        Assert.Equal(404, StatusOf(await routes.Delete(Guid.NewGuid(), default)));
        Assert.Empty(staging.Asked);

        Assert.IsType<OkObjectResult>(await routes.Delete(post.Id, default));
        Assert.Equal([(WorkspaceId, shortVideo.MediaId!.Value)], staging.Asked);
    }

    [Fact]
    public async Task A_later_edit_to_the_draft_leaves_the_post_as_it_was_scheduled()
    {
        var carousel = Carousel();
        var drafts = new OneDraft(carousel);
        var posts = new Posts();

        Assert.IsType<OkObjectResult>(await PostRoutes(drafts, posts).Schedule(Request(carousel.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default));
        Assert.IsType<OkObjectResult>(await Runs(drafts: drafts).UpdateDraft(carousel.Id, new UpdateDraftCommand("A new title", "New words.", null), default));

        Assert.Equal("New words.", drafts.Current.BodyText);
        Assert.Equal(("Shorter close", "Shorter close"), (Assert.Single(posts.Stored).Title, posts.Stored[0].BodyText));
    }

    [Fact]
    public async Task A_draft_scheduled_to_two_accounts_is_two_posts()
    {
        var carousel = Carousel();
        var posts = new Posts();
        var routes = PostRoutes(new OneDraft(carousel), posts);
        var at = DateTimeOffset.UtcNow.AddHours(3);

        Assert.IsType<OkObjectResult>(await routes.Schedule(Request(carousel.Id, Guid.NewGuid(), at), default));
        Assert.IsType<OkObjectResult>(await routes.Schedule(Request(carousel.Id, Guid.NewGuid(), at), default));

        Assert.Equal(2, posts.Stored.Select(p => p.Id).Distinct().Count());
        Assert.All(posts.Stored, p => Assert.Equal(carousel.Id, p.DraftId));
    }

    [Theory]
    [InlineData(PostTypes.Article)]
    [InlineData(PostTypes.ShortScript)]
    public async Task An_article_or_a_script_is_never_scheduled(string type)
    {
        var draft = Carousel(PostTypes.AuthorityPost) with { PostType = type, Platform = type == PostTypes.ShortScript ? PostPlatforms.YouTube : PostPlatforms.LinkedIn };
        var posts = new Posts();
        var publishing = new Publishing();

        var refused = await PostRoutes(new OneDraft(draft), posts, publishing).Schedule(Request(draft.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default);

        Assert.Equal(400, StatusOf(refused));
        Assert.Empty(posts.Created);
        Assert.Empty(publishing.Watched);
    }

    [Fact]
    public async Task A_refused_schedule_or_delete_arms_disarms_and_announces_nothing()
    {
        var carousel = Carousel();
        var posts = new Posts();
        var publishing = new Publishing();
        var heard = new RepurposingMediaTests.Heard();
        var account = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(3);
        var routes = PostRoutes(new OneDraft(carousel), posts, publishing, heard);

        Assert.Equal(400, StatusOf(await routes.Schedule(Request(null, account, at), default)));
        Assert.Equal(400, StatusOf(await routes.Schedule(Request(carousel.Id, null, at), default)));
        Assert.Equal(400, StatusOf(await routes.Schedule(Request(carousel.Id, account, null), default)));
        Assert.Equal(404, StatusOf(await routes.Schedule(Request(Guid.NewGuid(), account, at), default)));
        posts.CreateAnswer = Result<Post>.Failure("This draft already has a post scheduled or being sent through that account.", StoreFailureCodes.Conflict);
        Assert.Equal(409, StatusOf(await routes.Schedule(Request(carousel.Id, account, at), default)));
        posts.CreateAnswer = Result<Post>.Failure("That time has passed.", StoreFailureCodes.InvalidRequest);
        Assert.Equal(400, StatusOf(await routes.Schedule(Request(carousel.Id, account, at), default)));
        posts.CreateAnswer = null;
        publishing.SendsAll = false;
        Assert.Equal(400, StatusOf(await routes.Schedule(Request(carousel.Id, account, at), default)));
        Assert.Equal(404, StatusOf(await routes.Delete(Guid.NewGuid(), default)));

        Assert.Equal(2, posts.Created.Count);
        Assert.Empty(publishing.Watched);
        Assert.Empty(publishing.Forgotten);
        Assert.Empty(heard.Posts);
        Assert.Empty(heard.Removed);
    }

    [Fact]
    public async Task A_new_post_and_a_deleted_one_are_announced_to_the_workspace()
    {
        var carousel = Carousel();
        var heard = new RepurposingMediaTests.Heard();
        var routes = PostRoutes(new OneDraft(carousel), heard: heard);

        var post = Assert.IsType<Post>(Assert.IsType<OkObjectResult>(await routes.Schedule(Request(carousel.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default)).Value);
        Assert.IsType<OkObjectResult>(await routes.Delete(post.Id, default));

        Assert.Equal([(post.Id, PostStatuses.Scheduled)], heard.Posts);
        Assert.Equal([post.Id], heard.Removed);
    }

    [Fact]
    public async Task A_youtube_short_is_scheduled_only_with_its_three_answers_each_refused_by_its_question()
    {
        var shortVideo = YouTubeShort();
        var posts = new Posts();
        var publishing = new Publishing();
        var account = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(3);
        var routes = PostRoutes(new OneDraft(shortVideo), posts, publishing);

        var none = await routes.Schedule(Request(shortVideo.Id, account, at), default);
        Assert.Equal((400, YouTubeShortRules.PrivacyQuestion), (StatusOf(none), ErrorOf(none)));
        var badPrivacy = await routes.Schedule(Request(shortVideo.Id, account, at, new("friends", false, false)), default);
        Assert.Equal((400, YouTubeShortRules.PrivacyQuestion), (StatusOf(badPrivacy), ErrorOf(badPrivacy)));
        var noKids = await routes.Schedule(Request(shortVideo.Id, account, at, new(YouTubePrivacies.Public, null, false)), default);
        Assert.Equal((400, YouTubeShortRules.MadeForKidsQuestion), (StatusOf(noKids), ErrorOf(noKids)));
        var noAltered = await routes.Schedule(Request(shortVideo.Id, account, at, new(YouTubePrivacies.Public, false, null)), default);
        Assert.Equal((400, YouTubeShortRules.AlteredContentQuestion), (StatusOf(noAltered), ErrorOf(noAltered)));
        Assert.Empty(posts.Created);
        Assert.Empty(publishing.Watched);

        Assert.IsType<OkObjectResult>(await routes.Schedule(Request(shortVideo.Id, account, at, new(YouTubePrivacies.Unlisted, true, false)), default));
        Assert.Equal(new YouTubeSettings(YouTubePrivacies.Unlisted, true, false), Assert.Single(posts.Created).YouTube);
        Assert.Equal(shortVideo.MediaId, posts.Created[0].MediaId);
        Assert.Single(publishing.Watched);
    }

    [Fact]
    public async Task Youtubes_answers_on_any_post_but_a_youtube_short_are_refused()
    {
        var carousel = Carousel();
        var posts = new Posts();

        var refused = await PostRoutes(new OneDraft(carousel), posts).Schedule(
            Request(carousel.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3), new(YouTubePrivacies.Public, false, false)), default);

        Assert.Equal(400, StatusOf(refused));
        Assert.StartsWith("Only a YouTube Short is asked YouTube's questions", ErrorOf(refused), StringComparison.Ordinal);
        Assert.Empty(posts.Created);
    }
}
