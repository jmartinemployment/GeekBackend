using System.Text.Json;
using System.Text.Json.Nodes;
using GeekAPI.Services.ContentCreator.Guardrail;
using GeekAPI.Services.ContentCreator.MultiAgent.Media;
using GeekAPI.Services.Publishing.Sending;
using GeekApplication.Interfaces.Publishing;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.ContentCreator.MultiAgent;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Publishing;

/// <summary>
/// The one way a draft becomes a post: the Planner's Schedule (<c>PostsController</c>), and an approved daily or campaign draft's own
/// scheduling (Jeff, 9 Dec 2026: approving is the only step). The post holds a copy of the draft, so a later edit never changes a post
/// already scheduled; an Ad is drawn for the account it goes to; pre-flight checks, deterministic UTM params, and the pre-publish
/// content hash are stamped on the post row; the post's timers are armed on this instance and the change is announced. Every other rule
/// is GeekRepository's, checked with the draft and the account locked (one post under way per draft and account, among them).
/// </summary>
public sealed class DraftPosts(
    IPostStore posts,
    IPublishSchedule publishing,
    IPublishingNotifier notifier,
    AccountAds accountAds,
    IBrandBrainStore? brandBrain = null,
    TimeProvider? clock = null,
    IStagedMediaStore? stagedMedia = null)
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
        Guid workspaceId,
        AgentRunDraft draft,
        Guid accountId,
        DateTimeOffset scheduledFor,
        YouTubeSettings? youTube,
        CancellationToken ct,
        string? firstCommentText = null,
        UtmParams? utmParams = null,
        MediaAssetFacts? assetFacts = null,
        bool allowWithoutYouTubeUrl = false)
    {
        if (AwaitingYouTubeUrlGuard.Check(draft, allowWithoutYouTubeUrl) is { } awaitingRefusal)
            return awaitingRefusal;

        if (HasFailedValidationReport(draft.ValidationReport))
            return Result<Post>.Failure(
                "This draft failed copy guardrail validation and cannot be scheduled until its copy is fixed.",
                StoreFailureCodes.InvalidRequest);

        var trimmedFirstComment = ResolveFirstCommentText(draft, firstCommentText);
        if (trimmedFirstComment is not null)
        {
            if (!FirstCommentStatuses.SupportedForPlatform(draft.Platform))
                return Result<Post>.Failure("First comments are supported on LinkedIn and Facebook posts only.", StoreFailureCodes.InvalidRequest);

            var policy = await LoadPolicyAsync(workspaceId, ct).ConfigureAwait(false);
            if (!policy.IsSuccess)
                return Result<Post>.Failure(policy.Error!, policy.ErrorCode!);

            var commentReport = UnifiedCopyGuardrail.Evaluate(
                new CopyGuardrailInput(draft.Platform, "bodyText", trimmedFirstComment, EnforcePiiChecks: true),
                policy.Value);
            if (!commentReport.Passed)
            {
                var reasons = string.Join(" ", commentReport.Violations
                    .Where(v => string.Equals(v.Severity, BrandPolicySeverities.Blocker, StringComparison.Ordinal))
                    .Select(v => v.Message));
                return Result<Post>.Failure($"First comment failed copy guardrail: {reasons}", StoreFailureCodes.InvalidRequest);
            }
        }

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

        // A file the staging rule already cleared from the media server (its content was posted and it is in the Media Library) can no
        // longer be fetched by the network: a post of it would fail at its time (Gusto's Google post 58ee9155, 13 Dec 2026, scheduled
        // 15 seconds after its file was cleared, refused by Google with INVALID_ARGUMENT). Refused here instead, in words.
        if (!drawnForAccount && mediaId is { } namedFile && stagedMedia is not null
            && await stagedMedia.GetAsync(workspaceId, namedFile, ct).ConfigureAwait(false) is { IsSuccess: true } record
            && record.Value!.StagingDeletedAt is { } cleared)
            return Result<Post>.Failure(
                $"This draft's file was removed from the media server on {cleared:yyyy-MM-dd HH:mm} UTC after it was published, so it cannot be sent again. It is still in your Media Library; draw or attach it again, then schedule.",
                StoreFailureCodes.InvalidRequest);

        // Deterministic channel media & metadata pre-flight gate prior to scheduling.
        var nowUtc = (clock ?? TimeProvider.System).GetUtcNow();
        var preflight = MediaPreflightInspector.Evaluate(
            new MediaPreflightInput(
                draft.Platform,
                draft.PostType,
                draft.Title,
                draft.BodyText,
                mediaId,
                draft.CarouselSlides,
                scheduledFor,
                youTube,
                assetFacts,
                trimmedFirstComment,
                RequireMediaId: false,
                SlideMediaIds: draft.SlideMediaIds),
            nowUtc);
        if (!preflight.Passed)
        {
            if (drawnForAccount && mediaId is { } abandonedId)
                await accountAds.AbandonAsync(workspaceId, abandonedId).ConfigureAwait(false);
            var reason = string.Join(" ", preflight.Violations.Select(v => v.Message));
            return Result<Post>.Failure(reason, StoreFailureCodes.InvalidRequest);
        }

        var contentHash = UnifiedCopyGuardrail.ComputeContentHash(draft.Platform, "bodyText", draft.BodyText);
        var effectiveUtm = utmParams is not null
            ? (string.IsNullOrWhiteSpace(utmParams.Campaign) && !string.IsNullOrWhiteSpace(draft.Campaign)
                ? utmParams with { Campaign = draft.Campaign }
                : utmParams)
            : (!string.IsNullOrWhiteSpace(draft.Campaign) ? new UtmParams(Campaign: draft.Campaign) : null);
        var normalizedUtm = UtmLinkBuilder.NormalizeForStorage(draft.LinkUrl, effectiveUtm, draft.Platform, draft.Id);
        var preflightJson = BuildPostMediaPreflightJson(draft, preflight);

        var created = await posts.CreateAsync(workspaceId, new NewPostCommand(
            draft.Id, draft.Platform, draft.PostType, draft.Title, draft.BodyText, mediaId, draft.CarouselSlides, draft.Hashtags,
            accountId, scheduledFor, youTube, draft.LinkUrl, drawnForAccount,
            trimmedFirstComment, normalizedUtm, contentHash, preflightJson, draft.SlideMediaIds), ct).ConfigureAwait(false);
        if (!created.IsSuccess && drawnForAccount) await accountAds.AbandonAsync(workspaceId, mediaId!.Value).ConfigureAwait(false);
        if (created.IsSuccess)
        {
            publishing.Watch(PublishSchedule.SenderOf(created.Value!));
            await notifier.PostUpdatedAsync(workspaceId, created.Value!.Id, created.Value.Status, ct).ConfigureAwait(false);
        }

        return created;
    }

    private async Task<Result<WorkspaceBrandPolicy>> LoadPolicyAsync(Guid workspaceId, CancellationToken ct)
    {
        if (brandBrain is null) return Result<WorkspaceBrandPolicy>.Success(WorkspaceBrandPolicy.Empty);

        var profile = await brandBrain.GetBaseProfileAsync(workspaceId, ct).ConfigureAwait(false);
        if (!profile.IsSuccess && profile.ErrorCode != StoreFailureCodes.NotFound)
            return Result<WorkspaceBrandPolicy>.Failure(
                $"Brand Brain could not be read, so copy validation failed closed: {profile.Error}",
                profile.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        var rules = await brandBrain.ListPolicyRulesAsync(workspaceId, profile.IsSuccess ? profile.Value!.Id : null, activeOnly: true, ct).ConfigureAwait(false);
        if (!rules.IsSuccess)
            return Result<WorkspaceBrandPolicy>.Failure(
                $"Brand policy rules could not be read, so copy validation failed closed: {rules.Error}",
                rules.ErrorCode ?? StoreFailureCodes.StoreUnavailable);

        return Result<WorkspaceBrandPolicy>.Success(WorkspaceBrandPolicy.FromBrandBrain(profile.IsSuccess ? profile.Value : null, rules.Value));
    }

    private static string? ResolveFirstCommentText(AgentRunDraft draft, string? explicitFirstCommentText)
    {
        if (explicitFirstCommentText is not null)
        {
            var trimmed = explicitFirstCommentText.Trim();
            return trimmed.Length > 0 ? trimmed : null;
        }

        if (!FirstCommentStatuses.SupportedForPlatform(draft.Platform))
            return null;

        if (draft.RenderPreflightJson is { ValueKind: JsonValueKind.Object } meta
            && meta.TryGetProperty("firstCommentText", out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            var stored = prop.GetString();
            return string.IsNullOrWhiteSpace(stored) ? null : stored.Trim();
        }

        return null;
    }

    private static JsonElement BuildPostMediaPreflightJson(AgentRunDraft draft, MediaPreflightReport preflight)
    {
        var baseJson = MediaPreflightInspector.ToJson(preflight);
        if (draft.PostType != PostTypes.VideoLongForm
            || draft.RenderPreflightJson is not { ValueKind: JsonValueKind.Object } meta
            || !meta.TryGetProperty("thumbnailMediaId", out var thumbProp)
            || thumbProp.ValueKind != JsonValueKind.String
            || !Guid.TryParse(thumbProp.GetString(), out var thumbId)
            || thumbId == Guid.Empty)
        {
            return baseJson;
        }

        var obj = JsonNode.Parse(baseJson.GetRawText()) as JsonObject ?? new JsonObject();
        obj["thumbnailMediaId"] = thumbId.ToString("D");
        return JsonSerializer.SerializeToElement(obj);
    }

    private static bool HasFailedValidationReport(JsonElement? validationReport)
    {
        if (validationReport is not { ValueKind: JsonValueKind.Object } obj)
            return false;

        return (obj.TryGetProperty("passed", out var passedProp) || obj.TryGetProperty("Passed", out passedProp))
            && passedProp.ValueKind == JsonValueKind.False;
    }
}
