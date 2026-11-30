using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Publishing;

/// <summary>
/// Turns one source in a tenant's library into proposed short posts. The source is the business's own article, so no
/// comment clearance applies, but its text still goes to the AI provider, so it is refused until the tenant has accepted
/// the AI terms, as a comment is. Every proposal is held to the Reviewer's voice and safety rules here, and one that breaks
/// them stops the call with the rule named, so a person is never shown a post that could not be published. It stores
/// nothing: a person takes a proposal into the post form, edits it, and publishes through the same Reviewer and Sender as
/// any other post.
/// </summary>
public sealed class ShortPostService(ISocialStore social, IContentSourceStore sources, IContentProfileStore profiles, IShortPostWriter writer, IOutboundTextReviewer reviewer)
{
    public Task<Result<ShortPostSet>> GenerateAsync(Guid tenantId, Guid sourceId, int count, CancellationToken ct) =>
        GenerateAsync(tenantId, stop => sources.GetAsync(tenantId, sourceId, stop), count, ct);

    /// <summary>The same, from a source read by <paramref name="read"/>, which is called only once the AI terms are accepted.</summary>
    public async Task<Result<ShortPostSet>> GenerateAsync(Guid tenantId, Func<CancellationToken, Task<Result<ContentSource>>> read, int count, CancellationToken ct)
    {
        var tenant = await social.GetTenantAsync(tenantId, ct).ConfigureAwait(false);
        if (!tenant.IsSuccess)
            return Result<ShortPostSet>.Failure(tenant.Error ?? "The tenant could not be loaded.", tenant.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
        if (tenant.Value!.AiConsentAcceptedAt is null)
            return Result<ShortPostSet>.Failure("Accept the AI terms before GeekSocial sends an article to the AI provider.", SocialFailureCodes.Forbidden);

        var source = await read(ct).ConfigureAwait(false);
        if (!source.IsSuccess)
            return Result<ShortPostSet>.Failure(source.Error ?? "The source could not be loaded.", source.ErrorCode ?? SocialFailureCodes.StoreUnavailable);
        if (source.Value!.Status != ContentSourceStatuses.Ready)
            return Result<ShortPostSet>.Failure("The source has no text yet, so there is nothing to write posts from.", SocialFailureCodes.Conflict);

        var profile = await profiles.GetProfileAsync(tenantId, ct).ConfigureAwait(false);
        if (!profile.IsSuccess)
            return Result<ShortPostSet>.Failure(profile.Error ?? "The content profile could not be loaded.", profile.ErrorCode ?? SocialFailureCodes.StoreUnavailable);

        var written = await writer.WriteAsync(tenantId, tenant.Value.Name, source.Value, profile.Value, count, ct).ConfigureAwait(false);
        if (!written.IsSuccess)
            return Result<ShortPostSet>.Failure(written.Error ?? "The posts could not be written.", written.ErrorCode ?? SocialFailureCodes.ModelFailed);

        var number = 0;
        foreach (var proposal in written.Value!)
        {
            number++;
            var review = reviewer.Review(new OutboundText { Kind = OutboundTextKinds.Post, Platform = SocialPlatforms.Facebook, Text = proposal.Text });
            if (!review.IsSuccess)
                return Result<ShortPostSet>.Failure($"Post {number} could not be checked: {review.Error}", review.ErrorCode ?? SocialFailureCodes.ModelFailed);
            if (!review.Value!.Passed)
                return Result<ShortPostSet>.Failure($"Post {number} breaks the posting rules: {string.Join(", ", review.Value.Violations)}.", SocialFailureCodes.ModelFailed);
        }

        return Result<ShortPostSet>.Success(new ShortPostSet
        {
            SourceId = source.Value.Id,
            SourceTitle = source.Value.Title ?? string.Empty,
            LinkUrl = source.Value.CanonicalUrl,
            Posts = written.Value!.ToList(),
        });
    }
}
