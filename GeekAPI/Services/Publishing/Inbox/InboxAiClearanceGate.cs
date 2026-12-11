using GeekAPI.Services.Social.LanguageModel;
using GeekAPI.Services.Workflow.Providers;
using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Publishing;
using GeekApplication.Models.Workspaces;
using Microsoft.Extensions.Options;

namespace GeekAPI.Services.Publishing.Inbox;

/// <summary>Deterministic compliance and consent decision checked before any inbox triage LLM call.</summary>
public sealed record InboxClearanceDecision(bool Allowed, string? Code = null, string? Reason = null)
{
    public static InboxClearanceDecision Clear() => new(true);

    public static InboxClearanceDecision Blocked(string code, string reason) => new(false, code, reason);
}

/// <summary>
/// Fail-closed gate checked before ANY inbox triage or reply-drafting LLM call:
/// (1) <c>LlmProviders:Enabled</c> is true and an explicit AI provider is configured (no default provider fallback),
/// (2) <c>workspace.AiConsentAcceptedAt</c> is recorded, and
/// (3) <c>{provider}:{platform}</c> is explicitly cleared in <c>GEEK_SOCIAL_AI_CLEARED_PLATFORMS</c>
///     (preserving LinkedIn L5 compliance hold and Meta M4/I6 gate).
/// </summary>
public sealed class InboxAiClearanceGate(
    IOptions<LlmProvidersOptions> llmOptions,
    ISocialModelClient model,
    SocialAiClearance clearance)
{
    public const string LlmDisabledCode = "llm_disabled";
    public const string ProviderNotConfiguredCode = "provider_not_configured";
    public const string WorkspaceConsentRequiredCode = "workspace_ai_consent_required";
    public const string PlatformNotClearedCode = "platform_not_cleared";

    public InboxClearanceDecision Evaluate(Workspace workspace, string platform)
    {
        if (!llmOptions.Value.Enabled)
        {
            return InboxClearanceDecision.Blocked(
                LlmDisabledCode,
                "AI triage is held because LlmProviders:Enabled is false. No comment text was sent to an AI provider.");
        }

        if (string.IsNullOrWhiteSpace(model.Provider) || string.IsNullOrWhiteSpace(model.Model))
        {
            return InboxClearanceDecision.Blocked(
                ProviderNotConfiguredCode,
                "AI triage is held because no AI provider and model are configured. No comment text was sent.");
        }

        if (workspace.AiConsentAcceptedAt is null)
        {
            return InboxClearanceDecision.Blocked(
                WorkspaceConsentRequiredCode,
                "AI triage is held until a workspace owner or admin accepts AI triage and reply drafting consent.");
        }

        if (!clearance.IsCleared(model.Provider, platform))
        {
            var reason = string.Equals(platform, InboxPlatforms.LinkedInOrganization, StringComparison.Ordinal)
                ? $"LinkedIn organization comment triage is held by compliance policy (L5): {SocialAiClearance.HoldReason(model.Provider, platform)}"
                : SocialAiClearance.HoldReason(model.Provider, platform);
            return InboxClearanceDecision.Blocked(PlatformNotClearedCode, reason);
        }

        return InboxClearanceDecision.Clear();
    }
}
