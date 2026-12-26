using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.ContentCreator.MultiAgent;
using GeekAPI.Controllers.Publishing;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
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
/// has passed; a run from a published page writes none. A carousel draft comes back as the PDF the media server holds for it, and an edit
/// of its slides draws and stages a new one, or is refused with nothing left behind. Scheduling copies
/// a draft into a post, so a later edit to the draft leaves the post as it was scheduled; an article or a script is never a post. A post
/// scheduled is armed and one deleted is disarmed; every change is announced to the workspace, and a refusal arms and announces nothing.
/// A graphic draft comes back as the JPEG the media server holds for it, and its words are never edited, since its file is drawn from
/// them; an ad is copied out, never scheduled; and a draft's link goes into its post as code set it.
/// </summary>
public class DraftsAndPostsRoutesTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a1");

    private sealed class OneWorkspace : IWorkspaceStore
    {
        public Task<Result<Workspace>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<Workspace>.Success(new Workspace(WorkspaceId, ownerUserId, "Geek", 1, DateTimeOffset.UtcNow, false)));
        public Task<Result<Workspace>> GetAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> CreateAsync(CreateWorkspaceCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<Workspace>> MarkDemoFilledAsync(Guid workspaceId, CancellationToken ct = default) => throw new NotSupportedException();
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

    /// <summary>
    /// One workspace's draft, edited in place, and the answer a delete or an edit gets. An edit naming a new PDF marks it stored in
    /// <see cref="Staged"/> as the repository's one write does, and is refused, changing nothing, when no such PDF is waiting.
    /// </summary>
    private sealed class OneDraft(AgentRunDraft draft) : IAgentRunDraftStore
    {
        public AgentRunDraft Current { get; private set; } = draft;
        public Result<AgentRunDraft>? DeleteAnswer { get; set; }
        public Result<AgentRunDraft>? UpdateAnswer { get; set; }
        public StagedFiles Staged { get; init; } = new();
        public List<UpdateDraftCommand> Edits { get; } = [];

        private bool Mine(Guid workspaceId, Guid draftId) => workspaceId == Current.WorkspaceId && draftId == Current.Id;

        public Task<Result<AgentRunDraft>> GetAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(Mine(workspaceId, draftId)
                ? Result<AgentRunDraft>.Success(Current)
                : Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));

        public Task<Result<AgentRunDraft>> UpdateAsync(Guid workspaceId, Guid draftId, UpdateDraftCommand command, CancellationToken ct = default)
        {
            Edits.Add(command);
            if (UpdateAnswer is { } answer) return Task.FromResult(answer);
            if (!Mine(workspaceId, draftId)) return Task.FromResult(Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound));
            if (command.PdfMediaId is { } pdf && !Staged.MarkDrawnStored(workspaceId, pdf, Current.RunId))
                return Task.FromResult(Result<AgentRunDraft>.Failure("The carousel's PDF is not one drawn for this draft and waiting for it.", StoreFailureCodes.Conflict));
            Current = Current with
            {
                Title = command.Title,
                BodyText = command.BodyText,
                CarouselSlides = command.CarouselSlides ?? Current.CarouselSlides,
                MediaId = command.PdfMediaId ?? Current.MediaId,
            };
            return Task.FromResult(Result<AgentRunDraft>.Success(Current));
        }

        public Task<Result<AgentRunDraft>> DeleteAsync(Guid workspaceId, Guid draftId, CancellationToken ct = default) =>
            Task.FromResult(DeleteAnswer ?? (Mine(workspaceId, draftId)
                ? Result<AgentRunDraft>.Success(Current)
                : Result<AgentRunDraft>.Failure("No draft has that id.", StoreFailureCodes.NotFound)));

        public List<CreateStandaloneDraftCommand> StandaloneCreated { get; } = [];

        public Task<Result<AgentRunDraft>> CreateStandaloneAsync(Guid workspaceId, CreateStandaloneDraftCommand command, CancellationToken ct = default)
        {
            StandaloneCreated.Add(command);
            var now = DateTimeOffset.UtcNow;
            var created = new AgentRunDraft(
                Guid.NewGuid(), workspaceId, null, AgentRunDraftMethods.Repurpose, command.Platform, command.PostType,
                command.Title, command.BodyText, command.MediaId, null, command.Hashtags, now, now,
                LinkUrl: command.LinkUrl, ReviewState: command.ReviewState, SlideMediaIds: command.SlideMediaIds);
            return Task.FromResult(Result<AgentRunDraft>.Success(created));
        }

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
                YouTubeAlteredContent: command.YouTube?.AlteredContent, LinkUrl: command.LinkUrl);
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

        public Task<Result<Post>> GetAsync(Guid workspaceId, Guid postId, CancellationToken ct = default)
        {
            var post = Stored.SingleOrDefault(p => p.WorkspaceId == workspaceId && p.Id == postId);
            return Task.FromResult(post is null
                ? Result<Post>.Failure("No post has that id.", StoreFailureCodes.NotFound)
                : Result<Post>.Success(post));
        }

        public Task<Result<IReadOnlyList<Post>>> ListAsync(Guid workspaceId, string? status, int limit, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>The release the route hands to the sender: what it was asked, and the answer it gives.</summary>
    private sealed class Release : IPostRelease
    {
        public List<Post> Released { get; } = [];
        public Result<Post>? Answer { get; set; }

        public Task<Result<Post>> ReleaseAsync(Post post)
        {
            Released.Add(post);
            return Task.FromResult(Answer ?? Result<Post>.Success(post with { Status = PostStatuses.Published, PlatformPostId = "urn:li:share:9" }));
        }
    }

    /// <summary>What the routes asked of the publishing schedule.</summary>
    private sealed class Publishing : IPublishSchedule
    {
        public List<SenderPost> Watched { get; } = [];
        public List<Guid> Forgotten { get; } = [];
        public bool SendsAll { get; set; } = true;
        public bool PreparesAll { get; set; }

        public bool Sends(string network, string postType) => SendsAll;

        public bool NeedsPreparation(string network, string postType) => PreparesAll;

        public void Watch(SenderPost post) => Watched.Add(post);

        public void Forget(Guid postId) => Forgotten.Add(postId);
    }

    private static Post StoredPost(string status = PostStatuses.Scheduled, Guid? workspace = null, string? failureKind = null, DateTimeOffset? preparedAt = null)
    {
        var now = DateTimeOffset.UtcNow;
        return new Post(
            Guid.NewGuid(), workspace ?? WorkspaceId, null, PostPlatforms.LinkedIn, PostTypes.AuthorityPost, null, "A post.", null, null, null,
            status, now.AddHours(3), null, status == PostStatuses.Failed ? "It failed." : null, now, now, Guid.NewGuid(),
            PreparedAt: preparedAt, FailureKind: failureKind);
    }

    [Fact]
    public async Task A_release_sends_the_scheduled_post_now_and_answers_what_the_send_left_it()
    {
        var posts = new Posts();
        var post = StoredPost();
        posts.Stored.Add(post);
        var release = new Release();
        var publishing = new Publishing();

        var answer = Assert.IsType<OkObjectResult>(await PostRoutes(new OneDraft(Carousel()), posts, publishing, release: release).Release(post.Id, default));

        Assert.Equal(new PostsController.ReleaseAnswer(PostStatuses.Published, "urn:li:share:9", null), answer.Value);
        Assert.Equal(post.Id, Assert.Single(release.Released).Id);
        // Sent now, it is forgotten by the schedule: nothing fires at its old time.
        Assert.Equal([post.Id], publishing.Forgotten);
    }

    [Theory]
    [InlineData(PostFailureKinds.MissedTime)]
    [InlineData(PostFailureKinds.StillProcessing)]
    public async Task Send_now_takes_a_failed_post_of_a_try_again_kind(string kind)
    {
        var posts = new Posts();
        var post = StoredPost(PostStatuses.Failed, failureKind: kind);
        posts.Stored.Add(post);
        var release = new Release();

        Assert.IsType<OkObjectResult>(await PostRoutes(new OneDraft(Carousel()), posts, release: release).Release(post.Id, default));
        Assert.Equal(post.Id, Assert.Single(release.Released).Id);
    }

    [Theory]
    [InlineData(PostFailureKinds.Rejected)]
    [InlineData(PostFailureKinds.Other)]
    public async Task Send_now_on_a_post_whose_failure_must_be_fixed_first_is_409_and_says_so(string kind)
    {
        var posts = new Posts();
        var post = StoredPost(PostStatuses.Failed, failureKind: kind);
        posts.Stored.Add(post);
        var release = new Release();

        var refused = await PostRoutes(new OneDraft(Carousel()), posts, release: release).Release(post.Id, default);

        Assert.Equal(409, StatusOf(refused));
        Assert.Contains("Move its draft to a new time in the Planner", ErrorOf(refused));
        Assert.Empty(release.Released);
    }

    [Fact]
    public async Task Send_now_on_a_reel_not_yet_prepared_is_409_and_sends_nothing_and_a_prepared_one_is_sent()
    {
        var posts = new Posts();
        var unprepared = StoredPost();
        var prepared = StoredPost(preparedAt: DateTimeOffset.UtcNow);
        posts.Stored.AddRange([unprepared, prepared]);
        var release = new Release();
        var publishing = new Publishing { PreparesAll = true };
        var routes = PostRoutes(new OneDraft(Carousel()), posts, publishing, release: release);

        var refused = await routes.Release(unprepared.Id, default);
        Assert.Equal(409, StatusOf(refused));
        Assert.Contains("has not been prepared yet", ErrorOf(refused));
        Assert.Empty(publishing.Forgotten);

        Assert.IsType<OkObjectResult>(await routes.Release(prepared.Id, default));
        Assert.Equal(prepared.Id, Assert.Single(release.Released).Id);
    }

    [Theory]
    [InlineData(PostStatuses.Publishing)]
    [InlineData(PostStatuses.Published)]
    [InlineData(PostStatuses.Failed)]
    [InlineData(PostStatuses.NotSent)]
    public async Task A_release_of_a_post_that_is_not_scheduled_is_409_and_sends_nothing(string status)
    {
        var posts = new Posts();
        var post = StoredPost(status);
        posts.Stored.Add(post);
        var release = new Release();

        var refused = await PostRoutes(new OneDraft(Carousel()), posts, release: release).Release(post.Id, default);

        Assert.Equal(409, StatusOf(refused));
        Assert.Empty(release.Released);
    }

    [Fact]
    public async Task A_release_of_an_unknown_or_another_workspaces_post_is_404_and_sends_nothing()
    {
        var posts = new Posts();
        var foreign = StoredPost(workspace: Guid.NewGuid());
        posts.Stored.Add(foreign);
        var release = new Release();
        var routes = PostRoutes(new OneDraft(Carousel()), posts, release: release);

        Assert.Equal(404, StatusOf(await routes.Release(Guid.NewGuid(), default)));
        Assert.Equal(404, StatusOf(await routes.Release(foreign.Id, default)));
        Assert.Empty(release.Released);
    }

    [Theory]
    [InlineData(StoreFailureCodes.Conflict, 409)]
    [InlineData(StoreFailureCodes.StoreUnavailable, 503)]
    public async Task A_release_the_sender_refuses_is_answered_with_its_reason_and_code(string code, int status)
    {
        var posts = new Posts();
        var post = StoredPost();
        posts.Stored.Add(post);
        var release = new Release { Answer = Result<Post>.Failure("The post is publishing, not scheduled.", code) };
        var publishing = new Publishing();

        var refused = await PostRoutes(new OneDraft(Carousel()), posts, publishing, release: release).Release(post.Id, default);

        Assert.Equal((status, "The post is publishing, not scheduled."), (StatusOf(refused), ErrorOf(refused)));
        Assert.Empty(publishing.Forgotten);
    }

    private static ControllerContext SignedIn() => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
    };

    private static MultiAgentRunsController Runs(
        AgentRun? run = null, OneDraft? drafts = null, RepurposingMediaTests.Heard? heard = null, StagingCalls? staging = null,
        StagingServer? server = null)
    {
        var drawn = CarouselPdfKit.Drawn(drafts?.Staged ?? new StagedFiles(), server ?? new StagingServer());
        return new(new OneWorkspace(), new OneRun(run ?? Run(RepurposeOutputs())), null!, drafts ?? new OneDraft(Carousel()), null!, null!,
            CarouselPdfKit.Pdfs(drawn), drawn, heard ?? new RepurposingMediaTests.Heard(), staging ?? new StagingCalls(),
            // No approved daily or campaign draft is listed here, so the look for one connected since reads nothing.
            new GeekAPI.Services.ContentCreator.DailyPosts.ApprovedDrafts(null!, null!, null!, null!, null!, null!, null!, TimeProvider.System,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<GeekAPI.Services.ContentCreator.DailyPosts.ApprovedDrafts>.Instance))
        {
            ControllerContext = SignedIn(),
        };
    }

    private static PostsController PostRoutes(
        OneDraft drafts, Posts? posts = null, Publishing? publishing = null, RepurposingMediaTests.Heard? heard = null, StagingCalls? staging = null,
        Release? release = null, AccountAds? ads = null)
    {
        posts ??= new Posts();
        publishing ??= new Publishing();
        heard ??= new RepurposingMediaTests.Heard();
        ads ??= new AccountAds(new Accounts(), new Rules(), new ChosenLogos(), CarouselPdfKit.Drawn(new StagedFiles(), new StagingServer()));
        return new(new OneWorkspace(), drafts, posts, publishing, heard, staging ?? new StagingCalls(), release ?? new Release(),
            new GeekAPI.Services.Publishing.DraftPosts(posts, publishing, heard, ads))
        {
            ControllerContext = SignedIn(),
        };
    }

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
        outputs.TextPosts is null && outputs.Article is null ? null : outputs.EditorialJson(), null, null,
        [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static AgentRunDraft Carousel(string type = PostTypes.CarouselPdf, Guid? pdf = null) => new(
        Guid.NewGuid(), WorkspaceId, Guid.NewGuid(), AgentRunMethods.Repurpose, PostPlatforms.LinkedIn, type, "Shorter close", "Shorter close", pdf,
        type == PostTypes.CarouselPdf ? JsonSerializer.SerializeToElement(Written().Carousels![0].Slides, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null,
        null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static AgentRunDraft YouTubeShort() => new(
        Guid.NewGuid(), WorkspaceId, Guid.NewGuid(), AgentRunMethods.Repurpose, PostPlatforms.YouTube, PostTypes.ShortVideo, "Close in three days",
        "How the close got shorter.", Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static AgentRunDraft Graphic(string place = PostPlatforms.LinkedIn, Guid? file = null, string link = "https://site.test/close-faster") => new(
        Guid.NewGuid(), WorkspaceId, Guid.NewGuid(), AgentRunMethods.Repurpose, place, PostTypes.Graphic, "Close in 4 days",
        "Daily matching cut the close to 4 days.", file ?? Guid.NewGuid(), null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, link);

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

    /// <summary>Bytes no renderer makes, so a test can tell the stored file from one drawn on the spot.</summary>
    private static readonly byte[] StoredPdf = "%PDF-1.7 the carousel as it was staged"u8.ToArray();

    [Fact]
    public async Task A_carousel_draft_comes_back_as_the_pdf_the_media_server_holds_and_any_other_draft_is_refused()
    {
        var pdf = Guid.NewGuid();
        var carousel = Carousel(pdf: pdf);
        var server = new StagingServer();
        server.Hold(pdf, StoredPdf);

        var file = Assert.IsType<FileContentResult>(await Runs(drafts: new OneDraft(carousel), server: server).CarouselPdf(carousel.Id, default));

        Assert.Equal("application/pdf", file.ContentType);
        Assert.Equal(StoredPdf, file.FileContents);
        Assert.Equal([(WorkspaceId, pdf)], server.Fetched);

        var post = Carousel(PostTypes.AuthorityPost);
        Assert.Equal(400, StatusOf(await Runs(drafts: new OneDraft(post)).CarouselPdf(post.Id, default)));
    }

    [Fact]
    public async Task A_carousel_preview_draws_nothing_when_its_pdf_is_missing_or_cannot_be_read()
    {
        var unstaged = Carousel();
        var none = await Runs(drafts: new OneDraft(unstaged)).CarouselPdf(unstaged.Id, default);
        Assert.Equal((404, "This carousel has no PDF on the media server. Edit its slides to draw one."), (StatusOf(none), ErrorOf(none)));

        var gone = Carousel(pdf: Guid.NewGuid());
        Assert.Equal(404, StatusOf(await Runs(drafts: new OneDraft(gone)).CarouselPdf(gone.Id, default)));

        var down = new StagingServer { FetchFailure = StoreFailureCodes.MediaUnavailable };
        var unreachable = await Runs(drafts: new OneDraft(gone), server: down).CarouselPdf(gone.Id, default);
        Assert.Equal(503, StatusOf(unreachable));
        Assert.StartsWith("The carousel's PDF could not be read from the media server:", ErrorOf(unreachable), StringComparison.Ordinal);
    }

    // ----- A run stored before 0116 -----

    /// <summary>
    /// A run as it was stored before counts and places: no pieces, its one LinkedIn post, one carousel and one script kept as <c>post</c>,
    /// <c>carousel</c> and <c>script</c>, and a brief with no link, violators, ads' CTA or brand.
    /// </summary>
    private static AgentRun StoredBefore0116()
    {
        var written = Written();
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        return Run(RepurposeOutputs()) with
        {
            Pieces = null,
            ContentBrief = JsonSerializer.SerializeToElement(new { brief = written.Brief, page = (object?)null }, web),
            EditorialOutputs = JsonSerializer.SerializeToElement(new
            {
                article = written.Article,
                cta = new ChosenCta(CtaId.ToString(), "Close review", "https://site.test/review"),
                post = written.TextPosts![0].LinkedIn,
                carousel = written.Carousels![0],
            }, GeekAPI.Services.Workflow.Services.LlmResponseJsonParser.SectionJsonOptions),
            VideoOutputs = JsonSerializer.SerializeToElement(new { script = written.Scripts![0] }, web),
        };
    }

    [Fact]
    public async Task A_run_stored_before_0116_reads_as_what_its_source_fixed_and_its_article_still_renders()
    {
        var run = StoredBefore0116();
        Assert.False(run.EditorialOutputs!.Value.TryGetProperty("textPosts", out _));

        var outputs = GeekAPI.Services.ContentCreator.MultiAgent.Agents.RepurposeOutputs.From(run);
        var pieces = RunPieces.Of(run);
        var pdf = Guid.NewGuid();
        var drafts = RepurposeWorkflowProcessor.DraftsOf(run, outputs, pieces, [pdf], []);

        Assert.True(pieces.FixedBySource);
        Assert.Equal((1, 1, 1), (outputs.TextPosts!.Count, outputs.Carousels!.Count, outputs.Scripts!.Count));
        Assert.Null(outputs.TextPosts[0].Facebook);
        Assert.Null(outputs.Graphics);
        Assert.Equal(
            [(PostPlatforms.LinkedIn, PostTypes.Article), (PostPlatforms.LinkedIn, PostTypes.AuthorityPost), (PostPlatforms.LinkedIn, PostTypes.CarouselPdf), (PostPlatforms.YouTube, PostTypes.ShortScript)],
            drafts.Select(d => (d.Platform, d.PostType)));
        Assert.All(drafts, d => Assert.Null(d.LinkUrl));
        Assert.Equal(pdf, drafts[2].MediaId);
        Assert.Equal(["accounting", "monthEnd", "finance"], drafts[1].Hashtags!.Value.EnumerateArray().Select(t => t.GetString()));

        var view = Assert.IsType<MultiAgentRunsController.ArticleView>(Assert.IsType<OkObjectResult>(await Runs(run).Article(run.Id, default)).Value);
        Assert.Contains("<h2", view.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://site.test/review\"", view.Html, StringComparison.Ordinal);
    }

    // ----- Graphics and ads -----

    /// <summary>Bytes no renderer makes, so a test can tell the stored graphic from one drawn on the spot.</summary>
    private static readonly byte[] StoredJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];

    [Fact]
    public async Task A_graphic_draft_comes_back_as_the_jpeg_the_media_server_holds_and_any_other_draft_is_refused()
    {
        var file = Guid.NewGuid();
        var graphic = Graphic(file: file);
        var server = new StagingServer();
        server.Hold(file, StoredJpeg);

        var jpeg = Assert.IsType<FileContentResult>(await Runs(drafts: new OneDraft(graphic), server: server).GraphicJpeg(graphic.Id, default));

        Assert.Equal("image/jpeg", jpeg.ContentType);
        Assert.Equal(StoredJpeg, jpeg.FileContents);
        Assert.Equal([(WorkspaceId, file)], server.Fetched);

        var carousel = Carousel(pdf: Guid.NewGuid());
        var notGraphic = await Runs(drafts: new OneDraft(carousel)).GraphicJpeg(carousel.Id, default);
        Assert.Equal((400, "That draft is not a graphic."), (StatusOf(notGraphic), ErrorOf(notGraphic)));

        var down = new StagingServer { FetchFailure = StoreFailureCodes.MediaUnavailable };
        var unreachable = await Runs(drafts: new OneDraft(graphic), server: down).GraphicJpeg(graphic.Id, default);
        Assert.Equal(503, StatusOf(unreachable));
        Assert.StartsWith("The graphic could not be read from the media server:", ErrorOf(unreachable), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PostPlatforms.LinkedIn, "Close in 4 days", "New words.")]
    [InlineData(PostPlatforms.Instagram, "A new headline", "Daily matching cut the close to 4 days.")]
    [InlineData(PostPlatforms.MetaAds, "Close in 4 days", "Meta ads, 1080 by 1080\n\nPrimary text: New words.\nHeadline: Close in 4 days")]
    public async Task A_change_to_a_graphics_or_an_ads_words_is_refused_and_nothing_is_written(string place, string title, string body)
    {
        var graphic = Graphic(place);
        var drafts = new OneDraft(graphic);
        var heard = new RepurposingMediaTests.Heard();

        var refused = await Runs(drafts: drafts, heard: heard).UpdateDraft(graphic.Id, new MultiAgentRunsController.DraftEdit(title, body, null), default);

        Assert.Equal((400, "A graphic's words, and an ad's, go with the files drawn from them, so they are not edited."), (StatusOf(refused), ErrorOf(refused)));
        Assert.Empty(drafts.Edits);
        Assert.Equal(graphic, drafts.Current);
    }

    [Theory]
    [InlineData(PostPlatforms.MetaAds, "An ad for Meta is not posted: copy its words and its files into Meta Ads Manager.")]
    [InlineData(PostPlatforms.GoogleAds, "An ad for Google is not posted: copy its words and its files into Google Ads.")]
    public async Task Scheduling_an_ad_is_refused_with_where_it_is_copied_and_arms_nothing(string place, string refusal)
    {
        var ad = Graphic(place, link: "https://site.test/review");
        var posts = new Posts();
        var publishing = new Publishing();

        var refused = await PostRoutes(new OneDraft(ad), posts, publishing).Schedule(Request(ad.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default);

        Assert.Equal((400, refusal), (StatusOf(refused), ErrorOf(refused)));
        Assert.Empty(posts.Created);
        Assert.Empty(publishing.Watched);
    }

    [Fact]
    public async Task A_scheduled_graphic_or_text_post_carries_the_link_code_set_on_its_draft()
    {
        var graphic = Graphic(PostPlatforms.Facebook);
        var post = Carousel(PostTypes.AuthorityPost) with { CarouselSlides = null, LinkUrl = "https://site.test/close-faster" };
        var posts = new Posts();

        Assert.IsType<OkObjectResult>(await PostRoutes(new OneDraft(graphic), posts).Schedule(Request(graphic.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default));
        Assert.IsType<OkObjectResult>(await PostRoutes(new OneDraft(post), posts).Schedule(Request(post.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default));

        Assert.Equal(
            [(PostTypes.Graphic, PostPlatforms.Facebook, graphic.MediaId, "https://site.test/close-faster"), (PostTypes.AuthorityPost, PostPlatforms.LinkedIn, (Guid?)null, "https://site.test/close-faster")],
            posts.Created.Select(c => (c.PostType, c.Platform, c.MediaId, c.LinkUrl)));
        Assert.All(posts.Stored, p => Assert.Equal("https://site.test/close-faster", p.LinkUrl));
    }

    private static readonly JsonSerializerOptions SlideJson = new(JsonSerializerDefaults.Web);

    private static JsonElement Slides(params (string Heading, string Body)[] slides) =>
        JsonSerializer.SerializeToElement(slides.Select(s => new CarouselSlide(s.Heading, s.Body)), SlideJson);

    [Fact]
    public async Task An_edit_of_the_slides_draws_a_new_pdf_names_it_and_puts_the_old_one_to_the_staging_rule()
    {
        var old = Guid.NewGuid();
        var carousel = Carousel(pdf: old);
        var drafts = new OneDraft(carousel);
        var server = new StagingServer();
        var heard = new RepurposingMediaTests.Heard();
        var staging = new StagingCalls();
        var order = new List<string>();
        drafts.Staged.Timeline = order.Add;
        server.Timeline = order.Add;
        var slides = Slides(("Close in three days", "Reconcile every day."), ("Why it works", "Less rework at month end."));

        var answer = await Runs(drafts: drafts, heard: heard, staging: staging, server: server)
            .UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit("Shorter close", "New words.", slides), default);

        var edited = Assert.IsType<AgentRunDraft>(Assert.IsType<OkObjectResult>(answer).Value);
        var drawn = edited.MediaId!.Value;
        Assert.NotEqual(old, drawn);
        Assert.Equal(["record-drawn", "upload", "drawn-stored"], order);

        var row = drafts.Staged.Row(drawn)!;
        Assert.Equal((MediaFileKinds.Pdf, MediaOrigins.Ai, carousel.RunId, "Shorter close.pdf", "application/pdf"),
            (row.Kind, row.Origin, row.RunId, row.Name, row.ContentType));
        Assert.NotNull(row.StoredAt);
        Assert.StartsWith("%PDF", System.Text.Encoding.ASCII.GetString(server.Bytes(drawn)!, 0, 4), StringComparison.Ordinal);
        Assert.Equal([(WorkspaceId, drawn, "application/pdf", "Shorter close.pdf", StoreLimits.DefaultStorageQuotaBytes)], server.Uploads);

        Assert.Equal([(WorkspaceId, drawn, MediaFileKinds.Pdf, MediaOrigins.Ai)], heard.Made);
        Assert.Equal([(carousel.Id, false)], heard.Drafts);
        Assert.Equal([(WorkspaceId, old)], staging.Asked);
    }

    [Fact]
    public async Task An_edit_that_leaves_the_slides_as_they_were_draws_nothing()
    {
        var pdf = Guid.NewGuid();
        var carousel = Carousel(pdf: pdf);
        var drafts = new OneDraft(carousel);
        var server = new StagingServer();
        var staging = new StagingCalls();

        Assert.IsType<OkObjectResult>(await Runs(drafts: drafts, staging: staging, server: server)
            .UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit("A new title", "New words.", carousel.CarouselSlides), default));

        Assert.Empty(server.Uploads);
        Assert.Empty(drafts.Staged.Rows);
        Assert.Null(Assert.Single(drafts.Edits).PdfMediaId);
        Assert.Equal(pdf, drafts.Current.MediaId);
        Assert.Empty(staging.Asked);
    }

    [Fact]
    public async Task A_carousel_written_before_pdfs_were_staged_gets_one_at_its_next_slide_edit()
    {
        var carousel = Carousel();
        var drafts = new OneDraft(carousel);
        var staging = new StagingCalls();

        Assert.IsType<OkObjectResult>(await Runs(drafts: drafts, staging: staging)
            .UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit(null, "Same words.", carousel.CarouselSlides), default));

        Assert.NotNull(drafts.Current.MediaId);
        Assert.NotNull(drafts.Staged.Row(drafts.Current.MediaId!.Value)!.StoredAt);
        Assert.Empty(staging.Asked);
    }

    [Fact]
    public async Task Slides_that_cannot_be_drawn_refuse_the_edit_with_the_reason_and_leave_nothing()
    {
        var old = Guid.NewGuid();
        var carousel = Carousel(pdf: old);
        var drafts = new OneDraft(carousel);
        var server = new StagingServer();
        var heard = new RepurposingMediaTests.Heard();

        var answer = await Runs(drafts: drafts, heard: heard, server: server)
            .UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit(null, "New words.", JsonDocument.Parse("[]").RootElement), default);

        Assert.Equal(400, StatusOf(answer));
        Assert.StartsWith("The carousel's PDF could not be drawn (ArgumentException: A carousel has slides.", ErrorOf(answer), StringComparison.Ordinal);
        Assert.Empty(drafts.Edits);
        Assert.Empty(drafts.Staged.Rows);
        Assert.Empty(server.Uploads);
        Assert.Equal(old, drafts.Current.MediaId);
        Assert.Empty(heard.Made);
        Assert.Empty(heard.Drafts);
    }

    [Fact]
    public async Task A_pdf_the_media_server_will_not_take_refuses_the_edit_and_takes_its_record_back()
    {
        var old = Guid.NewGuid();
        var carousel = Carousel(pdf: old);
        var drafts = new OneDraft(carousel);
        var server = new StagingServer { UploadFailure = StoreFailureCodes.MediaUnavailable };
        var heard = new RepurposingMediaTests.Heard();
        var staging = new StagingCalls();
        var slides = Slides(("Close in three days", "Reconcile every day."));

        var answer = await Runs(drafts: drafts, heard: heard, staging: staging, server: server)
            .UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit(null, "New words.", slides), default);

        Assert.Equal(503, StatusOf(answer));
        Assert.Equal("The carousel's PDF could not be put on the media server: The media server did not store the file (HTTP 507).", ErrorOf(answer));
        Assert.Equal(["record-drawn", "discard-drawn"], drafts.Staged.Calls);
        Assert.Empty(drafts.Staged.Rows);
        Assert.Equal([(WorkspaceId, Assert.Single(server.Uploads).Media)], server.Deleted);
        Assert.Empty(drafts.Edits);
        Assert.Equal(old, drafts.Current.MediaId);
        Assert.Empty(heard.Made);
        Assert.Empty(staging.Asked);
    }

    [Fact]
    public async Task An_edit_the_store_refuses_after_the_pdf_was_staged_takes_the_pdf_back_and_announces_nothing()
    {
        var old = Guid.NewGuid();
        var carousel = Carousel(pdf: old);
        var drafts = new OneDraft(carousel)
        {
            UpdateAnswer = Result<AgentRunDraft>.Failure("GeekRepository did not answer.", StoreFailureCodes.StoreUnavailable),
        };
        var server = new StagingServer();
        var heard = new RepurposingMediaTests.Heard();
        var staging = new StagingCalls();

        var answer = await Runs(drafts: drafts, heard: heard, staging: staging, server: server)
            .UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit(null, "New words.", Slides(("Close", "Faster."))), default);

        Assert.Equal(503, StatusOf(answer));
        var drawn = Assert.Single(server.Uploads).Media;
        Assert.Equal(drawn, Assert.Single(drafts.Edits).PdfMediaId);
        Assert.Empty(drafts.Staged.Rows);
        Assert.Null(server.Bytes(drawn));
        Assert.Equal(old, drafts.Current.MediaId);
        Assert.Empty(heard.Made);
        Assert.Empty(heard.Drafts);
        Assert.Empty(staging.Asked);
    }

    [Fact]
    public async Task A_post_scheduled_from_a_carousel_carries_its_pdf()
    {
        var pdf = Guid.NewGuid();
        var carousel = Carousel(pdf: pdf);
        var posts = new Posts();

        Assert.IsType<OkObjectResult>(await PostRoutes(new OneDraft(carousel), posts).Schedule(Request(carousel.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default));

        Assert.Equal(pdf, Assert.Single(posts.Created).MediaId);
        Assert.Equal(pdf, Assert.Single(posts.Stored).MediaId);
    }

    [Fact]
    public async Task A_draft_edit_or_delete_is_announced_and_a_refusal_announces_nothing()
    {
        var carousel = Carousel();
        var drafts = new OneDraft(carousel);
        var heard = new RepurposingMediaTests.Heard();
        var routes = Runs(drafts: drafts, heard: heard);

        Assert.IsType<OkObjectResult>(await routes.UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit(null, "Edited.", null), default));
        Assert.IsType<OkObjectResult>(await routes.DeleteDraft(carousel.Id, default));
        Assert.Equal([(carousel.Id, false), (carousel.Id, true)], heard.Drafts);

        Assert.Equal(404, StatusOf(await routes.UpdateDraft(Guid.NewGuid(), new MultiAgentRunsController.DraftEdit(null, "Edited.", null), default)));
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
        Assert.IsType<OkObjectResult>(await Runs(drafts: drafts).UpdateDraft(carousel.Id, new MultiAgentRunsController.DraftEdit("A new title", "New words.", null), default));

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
        Assert.StartsWith("Only a YouTube video is asked YouTube's questions", ErrorOf(refused), StringComparison.Ordinal);
        Assert.Empty(posts.Created);
    }

    // ----- An Ad drawn for the account it is posted to (Geek-Social-v2 plans/workflow-ready-to-test.md Step 2a, Phase E) -----

    private sealed class Accounts(params SocialAccount[] accounts) : ISocialAccountStore
    {
        public Task<Result<IReadOnlyList<SocialAccount>>> ListAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<SocialAccount>>.Success(accounts.Where(a => a.WorkspaceId == workspaceId).ToList()));
        public Task<Result<SocialAccount>> ConnectAsync(Guid workspaceId, ConnectSocialAccountCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SocialAccount>> ConnectDemoAsync(Guid workspaceId, ConnectDemoAccountCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<DisconnectedSocialAccount>> DisconnectAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SocialAccountTokens>> GetTokensAsync(Guid workspaceId, Guid accountId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SocialAccountTokens>> GetTokensForSenderAsync(Guid accountId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SocialAccountTokens>> RenewAsync(Guid accountId, RenewSocialAccountCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<SocialAccount>> MarkNeedsReconnectAsync(Guid accountId, SocialAccountProblemCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RemovedPublishingAccounts>> RemoveByPlatformUserAsync(RemovePublishingAccountsByPlatformUserCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class Rules(params AccountRule[] rules) : IAccountRuleStore
    {
        public Task<Result<IReadOnlyList<AccountRule>>> ListRulesAsync(Guid workspaceId, CancellationToken ct = default) =>
            Task.FromResult(Result<IReadOnlyList<AccountRule>>.Success(rules.ToList()));
        public Task<Result<AccountRule>> SetRuleAsync(Guid workspaceId, string accountKind, SetAccountRuleCommand command, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private static SocialAccount Account(string kind, string name) => new(
        Guid.NewGuid(), WorkspaceId, kind, "platform-1", name, false, true, null, null, SocialAccountStatuses.Connected, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static AccountRule Rule(string kind, int? width = 1200, int? height = 627, string? format = "png", string? logo = WorkspaceLogoColours.White) =>
        new(kind, width, height, format, logo, 300, 300, "png", true, DateTimeOffset.UtcNow);

    /// <summary>An Ad's draft that keeps its picture and what it is made of, with the picture on the stand-in media server.</summary>
    private sealed record KeptAd(AgentRunDraft Draft, StagingServer Server, StagedFiles Staged, AccountAds Ads);

    private static KeptAd AdFor(SocialAccount account, AccountRule rule, bool whiteLogo = true)
    {
        var server = new StagingServer();
        var staged = new StagedFiles();
        var picture = Guid.NewGuid();
        server.Keep(picture, GeekBackend.Tests.Social.SocialGraphicRendererTests.WebpPicture);
        var content = new GeekAPI.Services.Social.Graphics.SocialGraphicContent
        {
            Headline = "Close in 4 days", OrangeWords = "not 12", Line = "Daily matching cut the close.", Target = "site.test/close-faster",
        };
        var draft = Graphic() with
        {
            PictureMediaId = picture, Graphic = JsonSerializer.SerializeToElement(content, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
        };
        var logos = whiteLogo ? ChosenLogos.WhiteOn(server, WorkspaceId) : new ChosenLogos();
        return new(draft, server, staged, new AccountAds(new Accounts(account), new Rules(rule), logos, CarouselPdfKit.Drawn(staged, server)));
    }

    [Fact]
    public async Task A_scheduled_Ad_is_drawn_for_its_account_at_its_kinds_rule_and_its_post_names_that_file()
    {
        var page = Account(SocialAccountPlatforms.LinkedInOrganization, "Geek @ Your Spot");
        var ad = AdFor(page, Rule(SocialAccountPlatforms.LinkedInOrganization, 1200, 627, "png"));
        var posts = new Posts();

        var answer = await PostRoutes(new OneDraft(ad.Draft), posts, ads: ad.Ads).Schedule(Request(ad.Draft.Id, page.Id, DateTimeOffset.UtcNow.AddHours(3)), default);

        Assert.IsType<OkObjectResult>(answer);
        var copied = Assert.Single(posts.Created);
        Assert.True(copied.DrawnForAccount);
        Assert.NotEqual(ad.Draft.MediaId, copied.MediaId);
        var upload = Assert.Single(ad.Server.Uploads);
        Assert.Equal((copied.MediaId!.Value, "image/png", "Close in 4 days linkedin_organization 1200x627.png"), (upload.Media, upload.ContentType, upload.Name));

        // A PNG of the rule's size: its header's width and height.
        var png = ad.Server.Bytes(upload.Media)!;
        Assert.Equal([0x89, 0x50, 0x4E, 0x47], png[..4]);
        Assert.Equal((1200, 627), (System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16)), System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20))));

        // Recorded for the draft's run and not yet stored: the post's own write marks it stored.
        var row = ad.Staged.Row(upload.Media)!;
        Assert.Equal((ad.Draft.RunId, MediaFileKinds.Image, (DateTimeOffset?)null), (row.RunId, row.Kind, row.StoredAt));
    }

    [Theory]
    [InlineData(false, true, "Geek on YouTube takes no Ads, as the Accounts page says. Change that there to post Ads to it.")]
    [InlineData(true, false, "Ads to Geek on YouTube carry your white logo, and none is chosen. Choose it in Media Library settings.")]
    public async Task An_account_that_takes_no_Ads_or_whose_logo_is_not_chosen_is_refused_before_anything_is_drawn(bool takesAds, bool whiteLogo, string refusal)
    {
        var account = Account(SocialAccountPlatforms.LinkedInOrganization, "Geek on YouTube");
        var rule = takesAds ? Rule(account.Platform) : Rule(account.Platform, null, null, null, null);
        var ad = AdFor(account, rule, whiteLogo);
        var posts = new Posts();

        var answer = await PostRoutes(new OneDraft(ad.Draft), posts, ads: ad.Ads).Schedule(Request(ad.Draft.Id, account.Id, DateTimeOffset.UtcNow.AddHours(3)), default);

        Assert.Equal((400, refusal), (StatusOf(answer), ErrorOf(answer)));
        Assert.Empty(posts.Created);
        Assert.Empty(ad.Server.Uploads);
    }

    [Fact]
    public async Task An_Ad_whose_post_is_refused_is_taken_back_from_the_media_server()
    {
        var page = Account(SocialAccountPlatforms.Facebook, "Geek @ Your Spot");
        var ad = AdFor(page, Rule(SocialAccountPlatforms.Facebook, 1080, 1080, "jpeg"));
        var posts = new Posts { CreateAnswer = Result<Post>.Failure("This draft already has a post scheduled through that account.", StoreFailureCodes.Conflict) };

        var answer = await PostRoutes(new OneDraft(ad.Draft), posts, ads: ad.Ads).Schedule(Request(ad.Draft.Id, page.Id, DateTimeOffset.UtcNow.AddHours(3)), default);

        Assert.Equal(409, StatusOf(answer));
        var upload = Assert.Single(ad.Server.Uploads);
        Assert.Equal("image/jpeg", upload.ContentType);
        Assert.Null(ad.Staged.Row(upload.Media));
        Assert.Contains((WorkspaceId, upload.Media), ad.Server.Deleted);
    }

    [Fact]
    public async Task An_Ad_drafted_before_drafts_kept_its_picture_goes_with_the_file_it_was_drawn_with()
    {
        var graphic = Graphic();
        var posts = new Posts();

        Assert.IsType<OkObjectResult>(await PostRoutes(new OneDraft(graphic), posts).Schedule(Request(graphic.Id, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3)), default));

        var copied = Assert.Single(posts.Created);
        Assert.Equal((graphic.MediaId, false), (copied.MediaId, copied.DrawnForAccount));
    }

    [Fact]
    public async Task CreateDraft_supports_manual_linkedin_carousel_pdf_and_meta_multi_image_carousels()
    {
        var drafts = new OneDraft(Carousel());
        var routes = Runs(drafts: drafts);
        var pdfId = Guid.NewGuid();
        var slide1 = Guid.NewGuid();
        var slide2 = Guid.NewGuid();

        var missingPdf = await routes.CreateDraft(
            new MultiAgentRunsController.CreateDraftRequest(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, "Deck", "Swipe through.", MediaId: null),
            default);
        Assert.Equal(400, StatusOf(missingPdf));

        var pdfCreated = Assert.IsType<ObjectResult>(await routes.CreateDraft(
            new MultiAgentRunsController.CreateDraftRequest(PostPlatforms.LinkedIn, PostTypes.CarouselPdf, "Deck", "Swipe through.", MediaId: pdfId),
            default));
        Assert.Equal(StatusCodes.Status201Created, pdfCreated.StatusCode);
        var pdfDraft = Assert.IsType<AgentRunDraft>(pdfCreated.Value);
        Assert.Equal(pdfId, pdfDraft.MediaId);

        var oneSlide = await routes.CreateDraft(
            new MultiAgentRunsController.CreateDraftRequest(PostPlatforms.Instagram, PostTypes.CarouselImages, "IG", "Two slides min.", SlideMediaIds: [slide1]),
            default);
        Assert.Equal(400, StatusOf(oneSlide));

        var igCreated = Assert.IsType<ObjectResult>(await routes.CreateDraft(
            new MultiAgentRunsController.CreateDraftRequest(PostPlatforms.Instagram, PostTypes.CarouselImages, "IG", "Swipe both.", SlideMediaIds: [slide1, slide2]),
            default));
        Assert.Equal(StatusCodes.Status201Created, igCreated.StatusCode);
        var igDraft = Assert.IsType<AgentRunDraft>(igCreated.Value);
        Assert.Equal(slide1, igDraft.MediaId);
        Assert.Equal([slide1, slide2], igDraft.SlideMediaIds);
        Assert.Equal(2, drafts.StandaloneCreated.Count);
    }
}
