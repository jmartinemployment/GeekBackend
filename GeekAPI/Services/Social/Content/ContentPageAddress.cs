using System.Text.Json;
using GeekAPI.HttpClients;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.MultiAgent;
using GeekApplication.Interfaces.ContentCreator;
using GeekApplication.Models.ContentCreator;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using Microsoft.Extensions.Caching.Memory;

namespace GeekAPI.Services.Social.Content;

/// <summary>Where one page of a person's own project is published.</summary>
public interface IContentPageAddress
{
    /// <summary>
    /// The address, or null when the crawl of the person's site holds no one page that is it. not_found for a project the
    /// person does not see (<see cref="IGccOwnProjectRepository"/>), a page that is not on it, or a person who is not a user id.
    /// The viewer comes from <see cref="RepurposingRagAccess.ViewerOf(Guid)"/> in a request, and from the workspace's operator mark
    /// in the run worker, which has no token.
    /// </summary>
    Task<Result<string?>> OfAsync(GccViewer viewer, Guid projectId, Guid pageId, CancellationToken ct);

    /// <summary>
    /// When the crawl a page of the project is looked for in was made, for a refusal to say; null when the project has no crawl or it
    /// cannot be read. Only a lookup that reads crawls knows it.
    /// </summary>
    Task<DateTimeOffset?> CrawledAtAsync(GccViewer viewer, Guid projectId, CancellationToken ct) => Task.FromResult<DateTimeOffset?>(null);
}

/// <summary>
/// Reads it from the newest finished crawl of the person's site (<see cref="ISiteCrawls"/>, Step 2b), not only the crawl the project
/// was made with (<see cref="GccPublishedAddresses"/>). Never from a browser: a post may carry this address, so whoever asks for the
/// post does not say what it is.
/// </summary>
public sealed class ContentPageAddress(
    IGccOwnProjectRepository own, HttpGccRepository projects, GccPublishedAddresses published, IMemoryCache found, ISiteCrawls crawls)
    : IContentPageAddress
{
    /// <summary>A crawl and a version do not change, so an address found in them does not either. Only a found one is kept.</summary>
    private static readonly TimeSpan Kept = TimeSpan.FromHours(1);

    public async Task<Result<string?>> OfAsync(GccViewer viewer, Guid projectId, Guid pageId, CancellationToken ct)
    {
        try
        {
            // A subject that is not a user id owns no client, so it sees no project.
            if (viewer.UserId == Guid.Empty
                || await own.GetAsync(projectId, viewer, ct).ConfigureAwait(false) is not { } project)
                return Result<string?>.Failure("That project is not one of yours.", SocialFailureCodes.NotFound);
            var page = await projects.GetArtifactAsync(pageId, ct).ConfigureAwait(false);
            if (page is null || page.ProjectId != projectId)
                return Result<string?>.Failure("That page is not one of this project's pages.", SocialFailureCodes.NotFound);
            if (project.ProjectSiteRunId is not Guid projectRun)
                return Result<string?>.Success(null);
            var siteRun = (await crawls.NewestAsync(projectRun, viewer.UserId, ct).ConfigureAwait(false)).RunId;

            var written = (await projects.ListVersionsAsync(pageId, ct).ConfigureAwait(false)).FirstOrDefault();
            var (source, unusable) = GccRepurpose.SourceOf(page, written?.BodyDocumentJson);
            if (source is null)
                return Result<string?>.Failure(unusable!, SocialFailureCodes.InvalidRequest);

            var key = (nameof(ContentPageAddress), siteRun, written!.Id);
            if (found.TryGetValue(key, out string? address))
                return Result<string?>.Success(address);

            address = await published.OfAsync(siteRun, source, ct).ConfigureAwait(false);
            if (address is not null) found.Set(key, address, Kept);
            return Result<string?>.Success(address);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Result<string?>.Failure(
                $"Where the page is published could not be read just now ({ex.GetType().Name}). Nothing was changed.", SocialFailureCodes.StoreUnavailable);
        }
    }

    public async Task<DateTimeOffset?> CrawledAtAsync(GccViewer viewer, Guid projectId, CancellationToken ct)
    {
        try
        {
            if (viewer.UserId == Guid.Empty
                || await own.GetAsync(projectId, viewer, ct).ConfigureAwait(false) is not { ProjectSiteRunId: Guid projectRun })
                return null;
            return (await crawls.NewestAsync(projectRun, viewer.UserId, ct).ConfigureAwait(false)).MadeAt;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
