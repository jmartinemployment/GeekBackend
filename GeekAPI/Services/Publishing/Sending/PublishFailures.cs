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
    public static PublishOutcome NotSent(string reason) => PublishOutcome.Failed($"{reason.TrimEnd()} Nothing was published.");

    public static PublishOutcome MaybeSent(string network, string reason) =>
        PublishOutcome.Failed($"{reason.TrimEnd()} It may have been published: check the {network} account before scheduling it again.");
}
