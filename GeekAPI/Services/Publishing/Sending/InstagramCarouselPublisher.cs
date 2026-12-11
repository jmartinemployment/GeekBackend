using System.Text.Json;
using GeekAPI.Services.ContentCreator;
using GeekAPI.Services.ContentCreator.MultiAgent.Agents;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Workflow.Services;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using Microsoft.Extensions.Options;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// Renders carousel slides to 4:5 (1080x1350) JPEG byte arrays for Instagram multi-image carousels.
/// </summary>
public interface IInstagramCarouselSlideRenderer
{
    IReadOnlyList<byte[]> RenderSlides(string title, IReadOnlyList<CarouselSlide> slides);
}

internal sealed class DefaultInstagramCarouselSlideRenderer(IOptions<CompanyProfileOptions> company) : IInstagramCarouselSlideRenderer
{
    public IReadOnlyList<byte[]> RenderSlides(string title, IReadOnlyList<CarouselSlide> slides) =>
        GccLinkedInDocumentPdfRenderer.RenderJpegSlides(
            CarouselDeckFitter.DeckOf(new CarouselOutput(title, slides)),
            company.Value);
}

/// <summary>
/// A <c>carousel_images</c> post through an Instagram Professional account:
/// <list type="number">
/// <item>Validates 2..10 slides from <c>carousel_slides</c> and renders each slide as a 4:5 (1080x1350) JPEG (&lt;= 8 MB).</item>
/// <item>Checks Meta's 24h publishing quota (<c>GET /{ig-user-id}/content_publishing_limit</c>) before creating any containers; fails loud with <c>QUOTA_EXCEEDED</c> when exhausted.</item>
/// <item>Stages each JPEG slide on the VPS media server with signed <c>/m/{jwt}</c> fetch URLs.</item>
/// <item>Creates child item containers (<c>is_carousel_item=true</c>), then creates the parent <c>media_type=CAROUSEL</c> container.</item>
/// <item>Performs a bounded container <c>status_code</c> check (max 5 checks, approved external no-webhook exception), then publishes via <c>POST /{ig-user-id}/media_publish</c>.</item>
/// </list>
/// </summary>
public sealed class InstagramCarouselPublisher(
    IServiceScopeFactory scopes,
    RepurposingMediaSettings media,
    MediaUploadTokenSigner signer,
    IOptions<CompanyProfileOptions> company,
    IInstagramCarouselSlideRenderer? slideRenderer = null,
    TimeSpan? statusCheckDelay = null) : IPostPublisher
{
    public const int MinSlides = MediaPreflightInspector.InstagramCarouselMinSlides;
    public const int MaxSlides = MediaPreflightInspector.InstagramCarouselMaxSlides;
    public const int MaxStatusChecks = 5;

    private const string Network = "Instagram";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly TimeSpan _statusCheckDelay = statusCheckDelay ?? TimeSpan.FromSeconds(2);

    public bool Sends(string accountPlatform, string postType) =>
        accountPlatform == SocialAccountPlatforms.Instagram && postType == PostTypes.CarouselImages;

    public bool NeedsPreparation => false;

    public Task<string> PrepareAsync(PostForSending post, CancellationToken ct) => PublishFailures.NotPrepared(post);

    public async Task<PublishOutcome> PublishAsync(PostForSending post, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.Post.BodyText))
            return PublishFailures.NotSent("The Instagram carousel has no caption.");
        if (!media.Configured)
            return PublishFailures.NotSent(RepurposingMediaSettings.Unconfigured);

        var slides = ParseSlides(post.Post);
        if (slides is null)
            return PublishFailures.NotSent("The Instagram carousel has invalid or missing slides.");
        if (slides.Count < MinSlides || slides.Count > MaxSlides)
            return PublishFailures.NotSent($"An Instagram carousel requires between {MinSlides} and {MaxSlides} slides; got {slides.Count}.");

        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var opened = await Reels.OpenAsync(services, post, Network, ct).ConfigureAwait(false);
        if (!opened.IsSuccess) return PublishFailures.NotSent(opened.Error!);
        var session = opened.Value!;
        var accountPath = Uri.EscapeDataString(session.Account.PlatformAccountId);

        // Check Meta 24h publishing quota BEFORE staging or creating any containers.
        var (quotaExceeded, quotaError) = await InstagramAllowance.CheckDetailedAsync(session, accountPath, ct).ConfigureAwait(false);
        if (quotaError is not null)
        {
            if (quotaExceeded)
            {
                await RecordStepFailureAsync(services, post.Post, "instagram_carousel_quota", PublishingFailureCodes.QuotaExceeded, quotaError, ct).ConfigureAwait(false);
                return PublishFailures.Rejected(quotaError);
            }
            return PublishFailures.NotSent(quotaError);
        }

        // Render 2..10 JPEG slides (4:5 1080x1350, <= 8 MB each).
        var title = string.IsNullOrWhiteSpace(post.Post.Title) ? slides[0].Heading : post.Post.Title.Trim();
        IReadOnlyList<byte[]> renderedSlides;
        try
        {
            var renderer = slideRenderer ?? new DefaultInstagramCarouselSlideRenderer(company);
            renderedSlides = renderer.RenderSlides(title, slides);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return PublishFailures.NotSent($"Instagram carousel slides could not be rendered ({ex.GetType().Name}: {ex.Message}).");
        }

        if (renderedSlides.Count < MinSlides || renderedSlides.Count > MaxSlides)
            return PublishFailures.NotSent($"Instagram carousel renderer produced {renderedSlides.Count} slides; expected between {MinSlides} and {MaxSlides}.");

        for (var i = 0; i < renderedSlides.Count; i++)
        {
            if (renderedSlides[i].LongLength == 0 || renderedSlides[i].LongLength > MediaPreflightInspector.InstagramMaxImageBytes)
            {
                return PublishFailures.Rejected(
                    $"Instagram carousel slide {i + 1} is {renderedSlides[i].LongLength:N0} bytes; Instagram requires JPEG slides up to {MediaPreflightInspector.InstagramMaxImageBytes:N0} bytes (8 MB).");
            }
        }

        var workspaceStore = services.GetRequiredService<IWorkspaceStore>();
        var workspace = await workspaceStore.GetAsync(post.Post.WorkspaceId, ct).ConfigureAwait(false);
        if (!workspace.IsSuccess)
            return PublishFailures.NotSent($"The workspace could not be read before staging carousel slides: {workspace.Error}");

        var vpsMedia = services.GetRequiredService<IVpsMediaClient>();
        var stagedIds = new List<Guid>(renderedSlides.Count);

        try
        {
            // Stage each JPEG slide on the VPS media server and build signed /m/{jwt} fetch URLs.
            var slideUrls = new List<Uri>(renderedSlides.Count);
            for (var i = 0; i < renderedSlides.Count; i++)
            {
                var slideId = Guid.NewGuid();
                var fileName = $"ig-carousel-{post.Post.Id:N}-slide-{i + 1}.jpg";
                var uploaded = await vpsMedia.UploadAsync(
                    post.Post.WorkspaceId,
                    slideId,
                    RunGraphics.ContentType,
                    renderedSlides[i],
                    workspace.Value!.StorageQuotaBytes,
                    fileName,
                    ct).ConfigureAwait(false);
                if (!uploaded.IsSuccess)
                    return PublishFailures.NotSent($"Carousel slide {i + 1} could not be staged on the media server: {uploaded.Error}");

                stagedIds.Add(slideId);
                slideUrls.Add(signer.CreateFetchAddress(post.Post.WorkspaceId, slideId).Address);
            }

            // Create child containers (is_carousel_item=true).
            var childContainerIds = new List<string>(slideUrls.Count);
            for (var i = 0; i < slideUrls.Count; i++)
            {
                var child = await session.Graph.PostFormAsync($"{accountPath}/media", session.Token,
                [
                    new KeyValuePair<string, string>("image_url", slideUrls[i].AbsoluteUri),
                    new("is_carousel_item", "true"),
                ], ct).ConfigureAwait(false);

                if (!child.IsSuccess)
                {
                    await session.MarkIfAuthRefusedAsync(child.ErrorCode, child.Error, ct).ConfigureAwait(false);
                    return PublishFailures.NotSent($"Instagram refused carousel slide {i + 1}. {child.Error}");
                }

                if (Reels.StringOf(child.Value, "id") is not { } childId || !Reels.IsMetaId(childId))
                    return PublishFailures.NotSent($"Instagram accepted carousel slide {i + 1} without a valid container id.");

                childContainerIds.Add(childId);
            }

            // Create parent CAROUSEL container.
            var parent = await session.Graph.PostFormAsync($"{accountPath}/media", session.Token,
            [
                new KeyValuePair<string, string>("media_type", "CAROUSEL"),
                new("children", string.Join(",", childContainerIds)),
                new("caption", post.Post.BodyText.Trim()),
            ], ct).ConfigureAwait(false);

            if (!parent.IsSuccess)
            {
                await session.MarkIfAuthRefusedAsync(parent.ErrorCode, parent.Error, ct).ConfigureAwait(false);
                return PublishFailures.NotSent($"Instagram refused the carousel container. {parent.Error}");
            }

            if (Reels.StringOf(parent.Value, "id") is not { } parentContainerId || !Reels.IsMetaId(parentContainerId))
                return PublishFailures.NotSent("Instagram created the carousel container without a valid container id.");

            // Bounded container status check (max 5 checks, approved external no-webhook exception).
            var ready = await WaitForContainerReadyAsync(session, parentContainerId, ct).ConfigureAwait(false);
            if (ready is not null)
                return ready;

            // Publish parent container.
            var published = await session.Graph.PostWriteAsync($"{accountPath}/media_publish", session.Token,
                [new KeyValuePair<string, string>("creation_id", parentContainerId)], ct).ConfigureAwait(false);
            if (!published.IsSuccess)
            {
                await session.MarkIfAuthRefusedAsync(published.ErrorCode, published.Error, ct).ConfigureAwait(false);
                return published.ErrorCode == SocialFailureCodes.OutcomeUnknown
                    ? PublishFailures.MaybeSent(Network, $"Publishing the carousel on Instagram ended without a clear answer. {published.Error}")
                    : PublishFailures.NotSent($"Instagram refused to publish the carousel. {published.Error}");
            }

            return Reels.StringOf(published.Value, "id") is { } publishedId && Reels.IsMetaId(publishedId)
                ? PublishOutcome.Done(publishedId)
                : PublishFailures.MaybeSent(Network, "Instagram accepted the carousel and returned no id for it.");
        }
        finally
        {
            foreach (var slideId in stagedIds)
            {
                try
                {
                    await vpsMedia.DeleteAsync(post.Post.WorkspaceId, slideId, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Best-effort cleanup of transient staged slide blobs.
                }
            }
        }
    }

    private async Task<PublishOutcome?> WaitForContainerReadyAsync(Reels.Session session, string containerId, CancellationToken ct)
    {
        string? lastCode = null;
        string? lastDetail = null;

        for (var attempt = 1; attempt <= MaxStatusChecks; attempt++)
        {
            var status = await session.Graph.GetAsync(
                Uri.EscapeDataString(containerId),
                session.Token,
                [new KeyValuePair<string, string>("fields", "status_code,status")],
                ct).ConfigureAwait(false);

            if (!status.IsSuccess)
            {
                await session.MarkIfAuthRefusedAsync(status.ErrorCode, status.Error, ct).ConfigureAwait(false);
                return PublishFailures.NotSent($"Instagram did not say whether the carousel was ready. {status.Error}");
            }

            lastCode = Reels.StringOf(status.Value, "status_code");
            lastDetail = Reels.StringOf(status.Value, "status") is { } said ? $": {said}" : string.Empty;

            switch (lastCode)
            {
                case "FINISHED":
                    return null;
                case "ERROR" or "EXPIRED":
                    return PublishFailures.Rejected($"Instagram could not prepare the carousel ({lastCode}{lastDetail}).");
                case "PUBLISHED":
                    return PublishFailures.MaybeSent(Network, "Instagram says the carousel container was published already.");
            }

            if (attempt < MaxStatusChecks && _statusCheckDelay > TimeSpan.Zero)
                await Task.Delay(_statusCheckDelay, ct).ConfigureAwait(false);
        }

        return PublishFailures.StillProcessing(
            $"Instagram had not finished preparing the carousel after {MaxStatusChecks} checks: its status was {lastCode ?? "not given"}{lastDetail}.");
    }

    private static List<CarouselSlide>? ParseSlides(Post post)
    {
        if (post.CarouselSlides is not { ValueKind: JsonValueKind.Array } stored)
            return null;
        try
        {
            return stored.Deserialize<List<CarouselSlide>>(Web);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task RecordStepFailureAsync(
        IServiceProvider services,
        Post post,
        string stepName,
        string errorCode,
        string errorMessage,
        CancellationToken ct)
    {
        var store = services.GetService<IPublishingStepFailureStore>();
        if (store is null) return;
        try
        {
            await store.RecordAsync(new RecordPublishingStepFailureCommand(
                post.WorkspaceId,
                stepName,
                errorCode,
                DateTimeOffset.UtcNow), ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Never mask quota refusal with telemetry errors.
        }
    }
}
