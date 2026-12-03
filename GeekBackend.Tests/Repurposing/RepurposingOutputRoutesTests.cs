using System.Security.Claims;
using System.Text.Json;
using GeekAPI.Controllers.Repurposing;
using GeekAPI.Services.Repurposing;
using GeekAPI.Services.Repurposing.Agents;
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
/// writes none. A carousel draft comes back as the PDF the deck renderer makes; any other post is refused.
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

    private sealed class OnePost(HeldPost post) : IHeldPostStore
    {
        public Task<Result<HeldPost>> GetAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default) =>
            Task.FromResult(tenantId == post.TenantId && heldPostId == post.Id
                ? Result<HeldPost>.Success(post)
                : Result<HeldPost>.Failure("No post has that id.", RepurposingFailureCodes.NotFound));
        public Task<Result<IReadOnlyList<HeldPost>>> ListAsync(Guid tenantId, string? status, int limit, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<HeldPost>> UpdateDraftAsync(Guid tenantId, Guid heldPostId, UpdateHeldPostDraftCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<bool>> DeleteAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<HeldPost>> ScheduleAsync(Guid tenantId, Guid heldPostId, ScheduleHeldPostCommand command, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<Result<HeldPost>> UnscheduleAsync(Guid tenantId, Guid heldPostId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private static RepurposingController Controller(RepurposeWorkflow? workflow = null, HeldPost? post = null)
    {
        var controller = new RepurposingController(
            new OneTenant(), new OneWorkflow(workflow ?? Workflow(RepurposeOutputs())), null!, null!, new OnePost(post ?? Carousel()), null!,
            RepurposingRagAccess.From(_ => null), Options.Create(new CompanyProfileOptions()));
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
}
