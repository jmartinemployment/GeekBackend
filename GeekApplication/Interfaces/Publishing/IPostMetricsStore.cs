using GeekApplication.Models.Publishing;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Publishing;

/// <summary>geek_publishing.post_metrics: the newest engagement read for each of a workspace's published posts.</summary>
public interface IPostMetricsStore
{
    /// <summary>Records the counts read for a published post of the workspace, replacing the ones read before.</summary>
    Task<Result<PostMetrics>> SaveAsync(Guid workspaceId, SavePostMetricsCommand command, CancellationToken ct = default);

    /// <summary>The workspace's posts' newest engagement, newest published first; with <paramref name="campaign"/>, that campaign's only.</summary>
    Task<Result<IReadOnlyList<PostMetrics>>> ListAsync(Guid workspaceId, string? campaign, CancellationToken ct = default);
}
