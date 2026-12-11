using System.Text.Json;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Social;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;
using Post = GeekApplication.Models.Publishing.Post;

namespace GeekAPI.Services.Publishing.Sending;

/// <summary>
/// Executes one chained first comment immediately after a LinkedIn or Facebook main post publishes.
/// Validates the comment text against <see cref="UnifiedCopyGuardrail"/> (and workspace Brand Brain policy)
/// before calling the external API, and isolates any comment failure into <c>first_comment_status = 'failed'</c>
/// plus a <c>geek_publishing.step_failures</c> row without ever failing or re-posting the already-published main post.
/// </summary>
internal static class FirstCommentChainer
{
    public static async Task<PublishOutcome> ChainLinkedInAsync(
        IServiceProvider services,
        Post post,
        string postUrn,
        string authorUrn,
        SocialToken token,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.FirstCommentText))
            return PublishOutcome.Done(postUrn);

        var commentText = post.FirstCommentText.Trim();
        var guardrail = await ValidateCommentAsync(services, post.WorkspaceId, PostPlatforms.LinkedIn, commentText, ct).ConfigureAwait(false);
        if (!guardrail.IsSuccess)
        {
            await RecordFailureAsync(services, post, "linkedin_first_comment", guardrail.ErrorCode ?? PublishingFailureCodes.CopyGuardrailBlocked, guardrail.Error!, ct)
                .ConfigureAwait(false);
            return PublishOutcome.Done(postUrn, firstCommentPlatformId: null, firstCommentStatus: FirstCommentStatuses.Failed);
        }

        var client = services.GetRequiredService<LinkedInClient>();
        var body = JsonSerializer.Serialize(new
        {
            actor = authorUrn,
            @object = postUrn,
            message = new { text = commentText },
        });
        var path = $"socialActions/{Uri.EscapeDataString(postUrn)}/comments";
        var created = await client.CreateAsync(path, body, token, ct).ConfigureAwait(false);
        if (created.IsSuccess)
        {
            return PublishOutcome.Done(postUrn, firstCommentPlatformId: created.Value, firstCommentStatus: FirstCommentStatuses.Published);
        }

        await RecordFailureAsync(
            services,
            post,
            "linkedin_first_comment",
            created.ErrorCode ?? SocialFailureCodes.PlatformRejected,
            $"LinkedIn first comment failed after main post {postUrn} published: {created.Error}",
            ct).ConfigureAwait(false);

        return PublishOutcome.Done(postUrn, firstCommentPlatformId: null, firstCommentStatus: FirstCommentStatuses.Failed);
    }

    public static async Task<PublishOutcome> ChainFacebookAsync(
        IServiceProvider services,
        Reels.Session session,
        Post post,
        string postId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(post.FirstCommentText))
            return PublishOutcome.Done(postId);

        var commentText = post.FirstCommentText.Trim();
        var guardrail = await ValidateCommentAsync(services, post.WorkspaceId, PostPlatforms.Facebook, commentText, ct).ConfigureAwait(false);
        if (!guardrail.IsSuccess)
        {
            await RecordFailureAsync(services, post, "facebook_first_comment", guardrail.ErrorCode ?? PublishingFailureCodes.CopyGuardrailBlocked, guardrail.Error!, ct)
                .ConfigureAwait(false);
            return PublishOutcome.Done(postId, firstCommentPlatformId: null, firstCommentStatus: FirstCommentStatuses.Failed);
        }

        var path = $"{Uri.EscapeDataString(postId)}/comments";
        var created = await session.Graph.PostWriteAsync(
            path,
            session.Token,
            [new KeyValuePair<string, string>("message", commentText)],
            ct).ConfigureAwait(false);

        if (created.IsSuccess && Reels.StringOf(created.Value, "id") is { } commentId && MetaPosts.IsPostId(commentId))
        {
            return PublishOutcome.Done(postId, firstCommentPlatformId: commentId, firstCommentStatus: FirstCommentStatuses.Published);
        }

        var errorCode = created.IsSuccess ? SocialFailureCodes.OutcomeUnknown : (created.ErrorCode ?? SocialFailureCodes.PlatformRejected);
        var errorMessage = created.IsSuccess
            ? $"Facebook accepted the first comment on {postId} without returning a valid comment id."
            : $"Facebook first comment failed after main post {postId} published: {created.Error}";

        await RecordFailureAsync(services, post, "facebook_first_comment", errorCode, errorMessage, ct).ConfigureAwait(false);
        return PublishOutcome.Done(postId, firstCommentPlatformId: null, firstCommentStatus: FirstCommentStatuses.Failed);
    }

    private static async Task<Result<bool>> ValidateCommentAsync(
        IServiceProvider services,
        Guid workspaceId,
        string platform,
        string commentText,
        CancellationToken ct)
    {
        var policy = WorkspaceBrandPolicy.Empty;
        var brand = services.GetService<IBrandBrainStore>();
        if (brand is not null)
        {
            var profile = await brand.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
            if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
                return Result<bool>.Failure($"Brand Brain could not be read for first comment validation: {profile.Error}", PublishingFailureCodes.CopyGuardrailBlocked);

            var rules = await brand.ListPolicyRulesAsync(workspaceId, profile.IsSuccess ? profile.Value!.Id : null, activeOnly: true, ct).ConfigureAwait(false);
            if (!rules.IsSuccess)
                return Result<bool>.Failure($"Brand policy rules could not be read for first comment validation: {rules.Error}", PublishingFailureCodes.CopyGuardrailBlocked);

            policy = WorkspaceBrandPolicy.FromBrandBrain(profile.IsSuccess ? profile.Value : null, rules.Value);
        }

        var report = UnifiedCopyGuardrail.Evaluate(
            new CopyGuardrailInput(platform, "bodyText", commentText, EnforcePiiChecks: true),
            policy);
        if (!report.Passed)
        {
            var blockers = string.Join(" ", report.Violations
                .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
                .Select(v => v.Message));
            return Result<bool>.Failure($"First comment blocked by copy guardrail: {blockers}", PublishingFailureCodes.CopyGuardrailBlocked);
        }

        return Result<bool>.Success(true);
    }

    private static async Task RecordFailureAsync(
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
            // Never throw out of first-comment failure recording; main post is already published.
        }
    }
}
