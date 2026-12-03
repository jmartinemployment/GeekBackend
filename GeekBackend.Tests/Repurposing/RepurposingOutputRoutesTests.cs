using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.Repurposing;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Agents;
using GeekAPI.Services.Publishing.Sending;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.Repurposing;
using GeekApplication.Models.Repurposing;
using GeekApplication.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using static GeekBackend.Tests.Repurposing.RepurposeOrchestratorTests;

namespace GeekBackend.Tests.Repurposing;

/// <summary>
/// The article is rendered by the one renderer, with its CTA as a closing link once the run has passed; a run from a published page
/// writes none. A carousel draft comes back as the PDF the deck renderer makes; any other post is refused. A post scheduled is armed
/// with the publishing schedule and one unscheduled is disarmed; a refusal arms nothing.
/// </summary>
public class RepurposingOutputRoutesTests
{
    private static readonly Guid Owner = Guid.Parse("aaaaaaaa-0000-0000-0000-0000000000a1");

    private sealed class OneTenant : IRepurposingTenantStore
    {
        public Task<Result<RepurposingTenant>> GetByOwnerAsync(Guid ownerUserId, CancellationToken ct = default) =>
            Task.FromResult(Result<RepurposingTenant>.Success(new RepurposingTenant(Tenant, ownerUserId, "Geek", 1, DateTimeOffset.UtcNow)));
        public Task<Result<RepurposingTenant>> GetAsync(Guid tenantId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposingTenant>> CreateAsync(CreateRepurposingTenantCommand command, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class OneWorkflow(RepurposeWorkflow workflow) : IRepurposeWorkflowStore
    {
        public Task<Result<RepurposeWorkflow>> GetAsync(Guid tenantId, Guid workflowId, CancellationToken ct = default) =>
            Task.FromResult(tenantId == workflow.TenantId && workflowId == workflow.Id
                ? Result<RepurposeWorkflow>.Success(workflow)
                : Result<RepurposeWorkflow>.Failure("No workflow has that id.", RepurposingFailureCodes.NotFound));
        public Task<Result<RepurposeWorkflow>> CreateAsync(Guid tenantId, CreateRepurposeWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RepurposeWorkflow>>> ListAsync(Guid tenantId, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<RecoverableWorkflow>>> ListRecoverableAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<VpsWait>>> ListVpsWaitsAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ExpireVpsWaitAsync(Guid workflowId, ExpireVpsWaitCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowClaim>> ClaimAsync(Guid workflowId, ClaimWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<WorkflowLease>> RenewLockAsync(Guid workflowId, RenewWorkflowLockCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> AdvanceAsync(Guid workflowId, AdvanceWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> WaitForVpsAsync(Guid workflowId, WaitForVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ReleaseAsync(Guid workflowId, ReleaseWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAsync(Guid workflowId, FailWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> ResumeAfterVpsAsync(Guid tenantId, Guid workflowId, ResumeAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<RepurposeWorkflow>> FailAfterVpsAsync(Guid tenantId, Guid workflowId, FailAfterVpsCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<IReadOnlyList<HeldPost>>> CompleteWithHeldPostsAsync(Guid workflowId, CompleteWorkflowCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<MediaReference>> IsMediaReferencedAsync(Guid tenantId, Guid mediaId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    /// <summary>What the routes asked of the publishing schedule.</summary>
    private sealed class Publishing : IPublishSchedule
    {
        public List<SenderHeldPost> Watched { get; } = [];
        public List<Guid> Forgotten { get; } = [];
        public bool SendsAll { get; set; } = true;

        public bool Sends(string network, string postType) => SendsAll;

        public void Watch(SenderHeldPost post) => Watched.Add(post);

        public void Forget(Guid heldPostId) => Forgotten.Add(heldPostId);
    }

    private sealed class OnePost(HeldPost post) : IHeldPostStore
    {
        public Result<HeldPost>? ScheduleAnswer { get; set; }
        public List<ScheduleHeldPostCommand> Scheduled { get; } = [];

        public Task<Result<HeldPost>> GetAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default) =>
            Task.FromResult(tenantId == post.TenantId && heldPostId == post.Id
                ? Result<HeldPost>.Success(post)
                : Result<HeldPost>.Failure("No post has that id.", RepurposingFailureCodes.NotFound));
        public Task<Result<IReadOnlyList<HeldPost>>> ListAsync(Guid tenantId, string? status, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<HeldPost>> UpdateDraftAsync(Guid tenantId, Guid heldPostId, UpdateHeldPostDraftCommand command, CancellationToken ct = default) =>
            Task.FromResult(tenantId == post.TenantId && heldPostId == post.Id
                ? Result<HeldPost>.Success(post with { BodyText = command.BodyText })
                : Result<HeldPost>.Failure("No post has that id.", RepurposingFailureCodes.NotFound));

        public Task<Result<bool>> DeleteAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default) =>
            Task.FromResult(tenantId == post.TenantId && heldPostId == post.Id
                ? Result<bool>.Success(true)
                : Result<bool>.Failure("No post has that id.", RepurposingFailureCodes.NotFound));
        public Task<Result<HeldPost>> ScheduleAsync(Guid tenantId, Guid heldPostId, ScheduleHeldPostCommand command, CancellationToken ct = default)
        {
            Scheduled.Add(command);
            return Task.FromResult(ScheduleAnswer ?? (tenantId == post.TenantId && heldPostId == post.Id
                ? Result<HeldPost>.Success(post with { Status = HeldPostStatuses.Scheduled, AccountId = command.AccountId, ScheduledFor = command.ScheduledFor })
                : Result<HeldPost>.Failure("No post has that id.", RepurposingFailureCodes.NotFound)));
        }

        public Task<Result<HeldPost>> UnscheduleAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default) =>
            Task.FromResult(tenantId == post.TenantId && heldPostId == post.Id
                ? Result<HeldPost>.Success(post with { Status = HeldPostStatuses.Draft })
                : Result<HeldPost>.Failure("No post has that id.", RepurposingFailureCodes.NotFound));
    }

    private static RepurposingController Controller(
        RepurposeWorkflow? workflow = null, HeldPost? post = null, OnePost? posts = null, Publishing? publishing = null, RepurposingMediaTests.Heard? heard = null)
    {
        var controller = new RepurposingController(
            new OneTenant(), new OneWorkflow(workflow ?? Workflow(RepurposeOutputs())), null!, null!, posts ?? new OnePost(post ?? Carousel()), null!,
            RepurposingRagAccess.From(_ => null), Options.Create(new CompanyProfileOptions()), publishing ?? new Publishing(), heard ?? new RepurposingMediaTests.Heard());
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", Owner.ToString())], "test")) },
        };
        return controller;
    }

    private static RepurposeOutputs RepurposeOutputs(bool passed = true)
    {
        var outputs = Written();
        if (passed) outputs.Cta = new ChosenCta(Cta.ToString(), "Close review", "https://site.test/review");
        return outputs;
    }

    private static RepurposeWorkflow Workflow(RepurposeOutputs outputs, Guid? page = null) => new(
        Guid.NewGuid(), Tenant, page is null ? RepurposeSourceTypes.Text : RepurposeSourceTypes.RagProject, page is null ? null : Guid.NewGuid(), null, page, null,
        page is null ? SourceText : null, "Closing faster", RepurposeWorkflowStatuses.InProgress, RepurposeWorkflowSteps.PlannerInsertion,
        outputs.Brief is null ? null : outputs.BriefJson(), outputs.Post is null && outputs.Article is null ? null : outputs.EditorialJson(), null, null,
        [], null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null);

    private static HeldPost Carousel(string type = HeldPostTypes.CarouselPdf) => new(
        Guid.NewGuid(), Tenant, null, HeldPostPlatforms.LinkedIn, type, "Shorter close", "Shorter close", null,
        type == HeldPostTypes.CarouselPdf ? JsonSerializer.SerializeToElement(Written().Carousel!.Slides, new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null,
        null, HeldPostStatuses.Draft, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static int StatusOf(IActionResult result) => Assert.IsAssignableFrom<ObjectResult>(result).StatusCode ?? 200;

    [Fact]
    public async Task A_passed_article_is_rendered_by_the_one_renderer_and_closes_on_its_cta()
    {
        var workflow = Workflow(RepurposeOutputs());

        var view = Assert.IsType<RepurposingController.ArticleView>(Assert.IsType<OkObjectResult>(await Controller(workflow).Article(workflow.Id, default)).Value);

        Assert.Equal("Why the close drags", view.Title);
        Assert.Contains("<h2", view.Html, StringComparison.Ordinal);
        Assert.Contains("href=\"https://site.test/review\"", view.Html, StringComparison.Ordinal);
        Assert.Equal("https://site.test/review", view.Cta!.TargetUrl);
    }

    [Fact]
    public async Task An_article_not_yet_passed_carries_no_link()
    {
        var workflow = Workflow(RepurposeOutputs(passed: false));

        var view = Assert.IsType<RepurposingController.ArticleView>(Assert.IsType<OkObjectResult>(await Controller(workflow).Article(workflow.Id, default)).Value);

        Assert.DoesNotContain("href=", view.Html, StringComparison.Ordinal);
        Assert.Null(view.Cta);
    }

    [Fact]
    public async Task A_run_from_a_published_page_or_without_its_article_yet_answers_not_found()
    {
        var fromPage = Workflow(RepurposeOutputs(), page: Guid.NewGuid());
        Assert.Equal(404, StatusOf(await Controller(fromPage).Article(fromPage.Id, default)));

        var unwritten = Workflow(new RepurposeOutputs { Brief = Written().Brief });
        Assert.Equal(404, StatusOf(await Controller(unwritten).Article(unwritten.Id, default)));

        Assert.Equal(404, StatusOf(await Controller(fromPage).Article(Guid.NewGuid(), default)));
    }

    [Fact]
    public async Task A_carousel_draft_comes_back_as_its_pdf_and_any_other_post_is_refused()
    {
        var carousel = Carousel();
        var file = Assert.IsType<FileContentResult>(await Controller(post: carousel).CarouselPdf(carousel.Id, default));

        Assert.Equal("application/pdf", file.ContentType);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(file.FileContents, 0, 4));

        var post = Carousel(HeldPostTypes.AuthorityPost);
        Assert.Equal(400, StatusOf(await Controller(post: post).CarouselPdf(post.Id, default)));
    }

    [Fact]
    public async Task A_scheduled_post_is_armed_one_unscheduled_is_disarmed_and_a_refusal_arms_nothing()
    {
        var carousel = Carousel();
        var posts = new OnePost(carousel);
        var publishing = new Publishing();
        var account = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(3);
        var controller = Controller(posts: posts, publishing: publishing);

        Assert.IsType<OkObjectResult>(await controller.ScheduleHeldPost(carousel.Id, new(account, at), default));
        var watched = Assert.Single(publishing.Watched);
        Assert.Equal((carousel.Id, HeldPostStatuses.Scheduled, at), (watched.Id, watched.Status, watched.ScheduledFor));
        Assert.Equal(new ScheduleHeldPostCommand(account, at), Assert.Single(posts.Scheduled));

        Assert.IsType<OkObjectResult>(await controller.UnscheduleHeldPost(carousel.Id, default));
        Assert.Equal([carousel.Id], publishing.Forgotten);

        Assert.Equal(400, StatusOf(await controller.ScheduleHeldPost(carousel.Id, new(null, at), default)));
        Assert.Equal(400, StatusOf(await controller.ScheduleHeldPost(carousel.Id, new(account, null), default)));
        posts.ScheduleAnswer = Result<HeldPost>.Failure("A Reel is scheduled at least 30 minutes ahead, so Meta has time to prepare it.", RepurposingFailureCodes.InvalidRequest);
        Assert.Equal(400, StatusOf(await controller.ScheduleHeldPost(carousel.Id, new(account, at), default)));
        posts.ScheduleAnswer = null;
        Assert.Equal(404, StatusOf(await controller.ScheduleHeldPost(Guid.NewGuid(), new(account, at), default)));
        publishing.SendsAll = false;
        Assert.Equal(400, StatusOf(await controller.ScheduleHeldPost(carousel.Id, new(account, at), default)));
        Assert.Equal(2, posts.Scheduled.Count);
        Assert.Equal(404, StatusOf(await controller.UnscheduleHeldPost(Guid.NewGuid(), default)));
        Assert.Single(publishing.Watched);
        Assert.Single(publishing.Forgotten);
    }

    [Fact]
    public async Task Every_change_a_person_makes_to_a_post_is_announced_to_the_workspace_and_a_refusal_announces_nothing()
    {
        var carousel = Carousel();
        var heard = new RepurposingMediaTests.Heard();
        var controller = Controller(posts: new OnePost(carousel), heard: heard);
        var at = DateTimeOffset.UtcNow.AddHours(3);

        Assert.IsType<OkObjectResult>(await controller.UpdateHeldPost(carousel.Id, new UpdateHeldPostDraftCommand(null, "Edited.", null, null), default));
        Assert.IsType<OkObjectResult>(await controller.ScheduleHeldPost(carousel.Id, new(Guid.NewGuid(), at), default));
        Assert.IsType<OkObjectResult>(await controller.UnscheduleHeldPost(carousel.Id, default));
        Assert.IsType<OkObjectResult>(await controller.DeleteHeldPost(carousel.Id, default));
        Assert.Equal(
            [(carousel.Id, carousel.Status), (carousel.Id, HeldPostStatuses.Scheduled), (carousel.Id, HeldPostStatuses.Draft)],
            heard.Posts);
        Assert.Equal([carousel.Id], heard.Removed);

        var other = Guid.NewGuid();
        Assert.Equal(404, StatusOf(await controller.UpdateHeldPost(other, new UpdateHeldPostDraftCommand(null, "Edited.", null, null), default)));
        Assert.Equal(404, StatusOf(await controller.ScheduleHeldPost(other, new(Guid.NewGuid(), at), default)));
        Assert.Equal(404, StatusOf(await controller.UnscheduleHeldPost(other, default)));
        Assert.Equal(404, StatusOf(await controller.DeleteHeldPost(other, default)));
        Assert.Equal(3, heard.Posts.Count);
        Assert.Single(heard.Removed);
    }

    private static HeldPost YouTubeShort() => new(
        Guid.NewGuid(), Tenant, null, HeldPostPlatforms.YouTube, HeldPostTypes.ShortVideo, "Close in three days", "How the close got shorter.", Guid.NewGuid(),
        null, null, HeldPostStatuses.Draft, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    private static string? ErrorOf(IActionResult result)
    {
        var value = Assert.IsAssignableFrom<ObjectResult>(result).Value!;
        return (string?)value.GetType().GetProperty("error")!.GetValue(value);
    }

    [Fact]
    public async Task A_youtube_short_is_scheduled_only_with_its_three_answers_each_refused_by_its_question()
    {
        var shortVideo = YouTubeShort();
        var posts = new OnePost(shortVideo);
        var publishing = new Publishing();
        var account = Guid.NewGuid();
        var at = DateTimeOffset.UtcNow.AddHours(3);
        var controller = Controller(posts: posts, publishing: publishing);

        var none = await controller.ScheduleHeldPost(shortVideo.Id, new(account, at), default);
        Assert.Equal((400, YouTubeShortRules.PrivacyQuestion), (StatusOf(none), ErrorOf(none)));
        var badPrivacy = await controller.ScheduleHeldPost(shortVideo.Id, new(account, at, new("friends", false, false)), default);
        Assert.Equal((400, YouTubeShortRules.PrivacyQuestion), (StatusOf(badPrivacy), ErrorOf(badPrivacy)));
        var noKids = await controller.ScheduleHeldPost(shortVideo.Id, new(account, at, new(YouTubePrivacies.Public, null, false)), default);
        Assert.Equal((400, YouTubeShortRules.MadeForKidsQuestion), (StatusOf(noKids), ErrorOf(noKids)));
        var noAltered = await controller.ScheduleHeldPost(shortVideo.Id, new(account, at, new(YouTubePrivacies.Public, false, null)), default);
        Assert.Equal((400, YouTubeShortRules.AlteredContentQuestion), (StatusOf(noAltered), ErrorOf(noAltered)));
        Assert.Empty(posts.Scheduled);
        Assert.Empty(publishing.Watched);

        Assert.IsType<OkObjectResult>(await controller.ScheduleHeldPost(shortVideo.Id, new(account, at, new(YouTubePrivacies.Unlisted, true, false)), default));
        Assert.Equal(new ScheduleHeldPostCommand(account, at, new YouTubeSettings(YouTubePrivacies.Unlisted, true, false)), Assert.Single(posts.Scheduled));
        Assert.Single(publishing.Watched);
    }

    [Fact]
    public async Task Youtubes_answers_on_any_post_but_a_youtube_short_are_refused()
    {
        var carousel = Carousel();
        var posts = new OnePost(carousel);
        var controller = Controller(posts: posts);

        var refused = await controller.ScheduleHeldPost(carousel.Id, new(Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(3), new(YouTubePrivacies.Public, false, false)), default);

        Assert.Equal(400, StatusOf(refused));
        Assert.StartsWith("Only a YouTube Short is asked YouTube's questions", ErrorOf(refused), StringComparison.Ordinal);
        Assert.Empty(posts.Scheduled);
    }
}
