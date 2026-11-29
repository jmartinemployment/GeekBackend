using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using GeekAPI.Services.Social.LinkedIn;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Sending;

/// <summary>
/// Replies and reacts as a LinkedIn company Page (Comments and Reactions API pages, read 2026-11-29; scope
/// <c>w_organization_social_feed</c>). A reply is <c>POST /rest/socialActions/{commentUrn}/comments</c> with the Page as
/// <c>actor</c>, the post as <c>object</c>, the text in <c>message.text</c> and the answered comment as
/// <c>parentComment</c>; LinkedIn returns its id in <c>x-restli-id</c>. A reaction is <c>POST
/// /rest/reactions?actor={Page URN}</c> with <c>root</c> (the comment or post) and <c>reactionType</c>; LinkedIn answers
/// 201 with the reaction's <c>id</c> in the body. One attempt each; an answer that does not prove LinkedIn refused it is
/// outcome_unknown. Only <see cref="SocialSender"/> calls it.
/// </summary>
/// <remarks>
/// The Comments page does not say a comment's text is "little text", so a reply is sent as written, not escaped (its
/// mentions are separate <c>attributes</c>, which a reply does not use). Not proven against LinkedIn: no LinkedIn app with
/// Community Management access exists yet.
/// </remarks>
public sealed class LinkedInEngagementWriter : ISocialEngagementWriter
{
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private readonly LinkedInClient _linkedIn;

    public LinkedInEngagementWriter(LinkedInClient linkedIn) => _linkedIn = linkedIn;

    public string Platform => SocialPlatforms.LinkedInOrganization;

    public async Task<Result<SocialReplyResult>> ReplyAsync(
        SocialAccount account, SocialToken token, SocialReplyRequest request, CancellationToken ct = default)
    {
        if (account.Platform != SocialPlatforms.LinkedInOrganization)
            return Result<SocialReplyResult>.Failure("This writer serves LinkedIn company Pages only.", SocialFailureCodes.InvalidRequest);

        var valid = SocialReplyRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, request);
        if (!valid.IsSuccess)
            return Result<SocialReplyResult>.Failure(valid.Error!, valid.ErrorCode!);

        if (Organization(account) is not { } actor)
            return Result<SocialReplyResult>.Failure(NotAnOrganization, SocialFailureCodes.InvalidRequest);
        if (!LinkedInUrns.IsPost(request.PlatformPostId) || !LinkedInUrns.IsComment(request.ParentPlatformCommentId))
            return Result<SocialReplyResult>.Failure(
                "A LinkedIn reply names a post URN and the comment URN it answers; these are not, so nothing was sent.",
                SocialFailureCodes.InvalidRequest);

        var body = JsonSerializer.Serialize(new
        {
            actor,
            @object = request.PlatformPostId,
            message = new { text = request.Text.Trim() },
            parentComment = request.ParentPlatformCommentId,
        }, Json);
        var created = await _linkedIn.CreateAsync($"socialActions/{request.ParentPlatformCommentId}/comments", body, token, ct).ConfigureAwait(false);
        return created.IsSuccess
            ? Result<SocialReplyResult>.Success(new SocialReplyResult { PlatformCommentId = created.Value! })
            : Result<SocialReplyResult>.Failure(created.Error!, created.ErrorCode!);
    }

    public async Task<Result<SocialReactionResult>> ReactAsync(
        SocialAccount account, SocialToken token, SocialReactionRequest request, CancellationToken ct = default)
    {
        if (account.Platform != SocialPlatforms.LinkedInOrganization)
            return Result<SocialReactionResult>.Failure("This writer serves LinkedIn company Pages only.", SocialFailureCodes.InvalidRequest);

        var valid = SocialReactionRequestValidator.Validate(SocialPlatforms.LinkedInOrganization, request);
        if (!valid.IsSuccess)
            return Result<SocialReactionResult>.Failure(valid.Error!, valid.ErrorCode!);

        if (Organization(account) is not { } actor)
            return Result<SocialReactionResult>.Failure(NotAnOrganization, SocialFailureCodes.InvalidRequest);
        var target = request.TargetKind == SocialTargetKinds.Comment
            ? LinkedInUrns.IsComment(request.PlatformTargetId)
            : LinkedInUrns.IsPost(request.PlatformTargetId);
        if (!target)
            return Result<SocialReactionResult>.Failure(
                $"The {request.TargetKind} to react to is not a LinkedIn {request.TargetKind} URN, so nothing was sent.",
                SocialFailureCodes.InvalidRequest);

        var body = JsonSerializer.Serialize(new { root = request.PlatformTargetId, reactionType = request.ReactionType }, Json);
        var created = await _linkedIn.CreateAsync($"reactions?actor={Uri.EscapeDataString(actor)}", body, token, ct).ConfigureAwait(false);
        return created.IsSuccess
            ? Result<SocialReactionResult>.Success(new SocialReactionResult { PlatformReactionId = created.Value })
            : Result<SocialReactionResult>.Failure(created.Error!, created.ErrorCode!);
    }

    private const string NotAnOrganization =
        "The stored LinkedIn Page id is not a LinkedIn organization id, so nothing was sent. Reconnect the Page.";

    /// <summary>The Page's URN, or null when the stored id is not an organization id.</summary>
    private static string? Organization(SocialAccount account) =>
        long.TryParse(account.PlatformAccountId, NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? LinkedInUrns.OrganizationPrefix + account.PlatformAccountId
            : null;
}
