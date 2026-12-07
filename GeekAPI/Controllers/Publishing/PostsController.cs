using GeekAPI.Auth;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

using static GeekAPI.Controllers.Workspaces.StoreAnswers;

namespace GeekAPI.Controllers.Publishing;

/// <summary>
/// Publishing's posts (api/publishing/posts), Geek-Social-v2's scope. Scheduling reads a draft once, through Content Creator's draft
/// store, and writes a post holding a copy of it, so a later edit to the draft never changes a post already scheduled. A draft may have
/// several posts, one under way per account. Unscheduling deletes the post and the draft stays. Every change is announced on
/// <c>/hubs/publishing</c> and arms or drops the post's timers on this instance.
/// </summary>
[ApiController]
[Route("api/publishing/posts")]
[Authorize(Policy = PublishingAuthConstants.ManagePolicy)]
public sealed class PostsController(
    IWorkspaceStore workspaces,
    IAgentRunDraftStore drafts,
    IPostStore posts,
    IPublishSchedule publishing,
    IPublishingNotifier notifier,
    IMediaStaging staging,
    IPostRelease release) : ControllerBase
{
    /// <summary>A released post as the send left it: its status, the network's id when it was published, and why when it was not.</summary>
    public sealed record ReleaseAnswer(string Status, string? PlatformPostId, string? Error);

    /// <summary>
    /// A YouTube Short's three answers as the form sends them. Each is nullable so a missing answer is refused with its question, never
    /// read as false or as a privacy.
    /// </summary>
    public sealed record YouTubeSettingsRequest(string? Privacy, bool? MadeForKids, bool? AlteredContent);

    /// <param name="DraftId">The draft to copy into the post.</param>
    /// <param name="YouTube">Required for a YouTube Short, refused for any other post.</param>
    public sealed record SchedulePostRequest(Guid? DraftId, Guid? AccountId, DateTimeOffset? ScheduledFor, YouTubeSettingsRequest? YouTube = null);

    /// <summary>The workspace's posts, latest time first; only those in <paramref name="status"/> when it is given.</summary>
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? status, [FromQuery] int? limit, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await posts.ListAsync(workspace!.Id, status, limit ?? StoreLimits.DefaultListLimit, ct));
    }

    [HttpGet("{postId:guid}")]
    public async Task<IActionResult> Get(Guid postId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        return Answer(this, await posts.GetAsync(workspace!.Id, postId, ct));
    }

    /// <summary>
    /// Schedules a draft to be sent through one of the workspace's connected accounts of its network at a time still ahead (a Reel at
    /// least half an hour ahead), and arms its timer on this instance. Only a kind GeekAPI sends is scheduled; an article or a script is
    /// copied by hand, and so is an ad, into Meta Ads Manager or Google Ads. The draft's link is copied with it. A YouTube Short needs YouTube's three answers, each refused by its question when missing; any other post is refused
    /// with them. 409 while the draft already has a post scheduled or being sent through that account. Every other rule is
    /// GeekRepository's, checked with the draft and the account locked.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Schedule([FromBody] SchedulePostRequest? request, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        if (request is not { DraftId: { } draftId, AccountId: { } accountId, ScheduledFor: { } scheduledFor } || draftId == Guid.Empty || accountId == Guid.Empty)
            return Failure(this, "A draft, an account and a time are required.", StoreFailureCodes.InvalidRequest);

        var read = await drafts.GetAsync(workspace!.Id, draftId, ct);
        if (!read.IsSuccess) return Failure(this, read.Error, read.ErrorCode);
        var draft = read.Value!;

        // Refused now, not at its time: a post nothing can send would otherwise wait for its time only to fail.
        if (PostPlatforms.CopiedOut(draft.Platform) is { } copiedOut) return Failure(this, copiedOut, StoreFailureCodes.InvalidRequest);
        if (!PostTypes.Publishable.Contains(draft.PostType))
            return Failure(this, $"A {draft.PostType} is not published; copy it from the planner.", StoreFailureCodes.InvalidRequest);
        if (!publishing.Sends(draft.Platform, draft.PostType))
            return Failure(this, $"GeekAPI cannot publish a {draft.PostType} to {draft.Platform} yet.", StoreFailureCodes.InvalidRequest);

        YouTubeSettings? youTube = null;
        if (PostTypes.IsYouTubeShort(draft.PostType, draft.Platform))
        {
            var answers = request.YouTube;
            if (YouTubeShortRules.AnswersProblem(answers?.Privacy, answers?.MadeForKids, answers?.AlteredContent) is { } unanswered)
                return Failure(this, unanswered, StoreFailureCodes.InvalidRequest);
            youTube = new YouTubeSettings(answers!.Privacy!, answers.MadeForKids!.Value, answers.AlteredContent!.Value);
        }
        else if (request.YouTube is not null)
        {
            return Failure(this, $"Only a YouTube Short is asked YouTube's questions; this draft is a {draft.PostType} for {draft.Platform}.",
                StoreFailureCodes.InvalidRequest);
        }

        var created = await posts.CreateAsync(workspace.Id, new NewPostCommand(
            draft.Id, draft.Platform, draft.PostType, draft.Title, draft.BodyText, draft.MediaId, draft.CarouselSlides, draft.Hashtags,
            accountId, scheduledFor, youTube, draft.LinkUrl), ct);
        if (created.IsSuccess)
        {
            publishing.Watch(PublishSchedule.SenderOf(created.Value!));
            await notifier.PostUpdatedAsync(workspace.Id, created.Value!.Id, created.Value.Status, ct);
        }

        return Answer(this, created);
    }

    /// <summary>
    /// Deletes a post: a scheduled one (unscheduling it, its timers dropped) or a failed one. The draft stays. 409 for a post being sent
    /// or sent. Then the staging rule runs for the post's file; its outcome never changes this answer.
    /// </summary>
    [HttpDelete("{postId:guid}")]
    public async Task<IActionResult> Delete(Guid postId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        var deleted = await posts.DeleteAsync(workspace!.Id, postId, ct);
        if (deleted.IsSuccess)
        {
            publishing.Forget(postId);
            await notifier.PostRemovedAsync(workspace.Id, postId, ct);
            if (deleted.Value!.MediaId is { } mediaId) await staging.ClearIfDoneAsync(workspace.Id, mediaId, ct);
        }

        return Answer(this, deleted);
    }

    /// <summary>
    /// Sends a scheduled post now, through its account, and answers 200 with what the send left it: published (with the network's id),
    /// failed (with why; a Reel or image the network has not finished preparing is failed too, and is released again), or not sent (a
    /// demo workspace's post). The post is the caller's workspace's own: another workspace's, or an unknown one, is 404. A post that is
    /// not scheduled (being sent, sent, failed) is 409 and nothing is sent, so a second release never sends twice.
    /// </summary>
    [HttpPost("{postId:guid}/release")]
    public async Task<IActionResult> Release(Guid postId, CancellationToken ct)
    {
        var (workspace, _, refusal) = await WorkspaceOfAsync(this, workspaces, ct);
        if (refusal is not null) return refusal;
        var read = await posts.GetAsync(workspace!.Id, postId, ct);
        if (!read.IsSuccess) return Failure(this, read.Error, read.ErrorCode);
        if (read.Value!.Status != PostStatuses.Scheduled)
            return Failure(this, $"The post is {read.Value.Status}, not scheduled, so nothing was sent.", StoreFailureCodes.Conflict);

        var sent = await release.ReleaseAsync(read.Value, ct);
        return sent.IsSuccess
            ? Ok(new ReleaseAnswer(sent.Value!.Status, sent.Value.PlatformPostId, sent.Value.ErrorMessage))
            : Failure(this, sent.Error, sent.ErrorCode);
    }
}
