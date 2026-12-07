using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// The two ways a publisher answers a send that did not publish, so the person reads which one it was:
/// <list type="bullet">
/// <item><see cref="NotSent"/>: the publisher knows nothing reached the network (it stopped before the call that makes the post, or
/// the network refused that call).</item>
/// <item><see cref="MaybeSent"/>: the call that makes the post went out and its outcome is not known, so it may be live.</item>
/// </list>
/// A publisher that throws is reported by the scheduler as failed partway, possibly published; these answers are for the outcomes a
/// publisher can name. No answer carries a token, a signed address or an upload address.
/// </summary>
internal static class PublishFailures
{
    public static PublishOutcome NotSent(string reason) => PublishOutcome.Failed($"{reason.TrimEnd()} Nothing was published.", PostFailureKinds.Other);

    /// <summary>The network had not finished preparing the media when it was sent. Nothing was published; Send now tries again.</summary>
    public static PublishOutcome StillProcessing(string reason) =>
        PublishOutcome.Failed($"{reason.TrimEnd()} Nothing was published. Try Send now in a few minutes.", PostFailureKinds.StillProcessing);

    /// <summary>The network refused the media, or what it had prepared expired. Nothing was published.</summary>
    public static PublishOutcome Rejected(string reason) => PublishOutcome.Failed($"{reason.TrimEnd()} Nothing was published.", PostFailureKinds.Rejected);

    public static PublishOutcome MaybeSent(string network, string reason) =>
        PublishOutcome.Failed($"{reason.TrimEnd()} It may have been published: check the {network} account before scheduling it again.", PostFailureKinds.Other);

    /// <summary>
    /// A publisher that needs no preparation is never asked for one (the scheduler asks only one whose <see cref="IPostPublisher.NeedsPreparation"/>
    /// is true); being asked is a wiring fault, said loudly.
    /// </summary>
    public static Task<string> NotPrepared(PostForSending post) => throw new InvalidOperationException(
        $"A {post.Post.PostType} for {post.Account.Platform} is not prepared ahead; only a publisher that needs preparation is asked to prepare.");
}

/// <summary>
/// Thrown by a publisher's <see cref="IPostPublisher.PrepareAsync"/> when Meta could not be asked to prepare a Reel. Its message is
/// the reason in words, safe to log: it never carries a token or the media server's signed address. The scheduler logs it, and the send
/// prepares the Reel again at its time.
/// </summary>
public sealed class PostPreparationException(string reason) : Exception(reason);
