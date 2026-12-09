using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing;

/// <summary>
/// The one way a draft becomes a post: the Planner's Schedule (<c>PostsController</c>), and an approved daily or campaign draft's own
/// scheduling (Jeff, 9 Dec 2026: approving is the only step). The post holds a copy of the draft, so a later edit never changes a post
/// already scheduled; an Ad is drawn for the account it goes to; the post's timers are armed on this instance and the change is
/// announced. Every other rule is GeekRepository's, checked with the draft and the account locked (one post under way per draft and
/// account, among them).
/// </summary>
public sealed class DraftPosts(IPostStore posts, IPublishSchedule publishing, IPublishingNotifier notifier, AccountAds accountAds)
{
    /// <summary>Why the draft can never be scheduled as it is (copied out, not a kind that is published, no publisher yet), or null.</summary>
    public string? Refusal(AgentRunDraft draft)
    {
        if (PostPlatforms.CopiedOut(draft.Platform) is { } copiedOut) return copiedOut;
        if (!PostTypes.Publishable.Contains(draft.PostType)) return $"A {draft.PostType} is not published; copy it from the planner.";
        if (!publishing.Sends(draft.Platform, draft.PostType)) return $"GeekAPI cannot publish a {draft.PostType} to {draft.Platform} yet.";
        return null;
    }

    /// <summary>Schedules the draft through the account at <paramref name="scheduledFor"/>, and answers the post or why not.</summary>
    public async Task<Result<Post>> ScheduleAsync(
        Guid workspaceId, AgentRunDraft draft, Guid accountId, DateTimeOffset scheduledFor, YouTubeSettings? youTube, CancellationToken ct)
    {
        // An Ad is drawn for the account it goes to, from its kind's rule, before the post's write (Step 2a, Phase E); one drafted before
        // Ads kept what they are made of goes with the file it was drawn with.
        var mediaId = draft.MediaId;
        var drawnForAccount = AccountAds.DrawnPerAccount(draft);
        if (drawnForAccount)
        {
            var drawnAd = await accountAds.DrawAsync(workspaceId, draft, accountId, ct).ConfigureAwait(false);
            if (!drawnAd.IsSuccess) return Result<Post>.Failure(drawnAd.Error!, drawnAd.ErrorCode!);
            mediaId = drawnAd.Value;
        }

        var created = await posts.CreateAsync(workspaceId, new NewPostCommand(
            draft.Id, draft.Platform, draft.PostType, draft.Title, draft.BodyText, mediaId, draft.CarouselSlides, draft.Hashtags,
            accountId, scheduledFor, youTube, draft.LinkUrl, drawnForAccount), ct).ConfigureAwait(false);
        if (!created.IsSuccess && drawnForAccount) await accountAds.AbandonAsync(workspaceId, mediaId!.Value).ConfigureAwait(false);
        if (created.IsSuccess)
        {
            publishing.Watch(PublishSchedule.SenderOf(created.Value!));
            await notifier.PostUpdatedAsync(workspaceId, created.Value!.Id, created.Value.Status, ct).ConfigureAwait(false);
        }

        return created;
    }
}
