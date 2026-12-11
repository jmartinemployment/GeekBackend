using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekApplication.Interfaces.Workspaces;

/// <summary>
/// Workspace-scoped Brand Brain persistence over geek_workspaces.brand_profiles, brand_policy_rules, and brand_facts.
/// Every method requires an explicit workspaceId and fails closed on invalid input or missing rows.
/// </summary>
public interface IBrandBrainStore
{
    Task<Result<IReadOnlyList<BrandProfile>>> ListProfilesAsync(Guid workspaceId, CancellationToken ct = default);

    Task<Result<BrandProfile>> GetBaseProfileAsync(Guid workspaceId, CancellationToken ct = default);

    Task<Result<BrandProfile>> UpsertBaseProfileAsync(Guid workspaceId, UpsertBrandProfileCommand command, CancellationToken ct = default);

    Task<Result<IReadOnlyList<BrandPolicyRule>>> ListPolicyRulesAsync(
        Guid workspaceId, Guid? brandProfileId = null, bool activeOnly = true, CancellationToken ct = default);

    Task<Result<BrandPolicyRule>> CreatePolicyRuleAsync(
        Guid workspaceId, CreateBrandPolicyRuleCommand command, CancellationToken ct = default);

    Task<Result<bool>> DeletePolicyRuleAsync(Guid workspaceId, Guid ruleId, CancellationToken ct = default);

    Task<Result<IReadOnlyList<BrandFact>>> ListFactsAsync(
        Guid workspaceId, Guid? brandProfileId = null, string? status = null, CancellationToken ct = default);

    Task<Result<BrandFact>> CreateFactAsync(Guid workspaceId, CreateBrandFactCommand command, CancellationToken ct = default);

    Task<Result<BrandFact>> UpdateFactStatusAsync(
        Guid workspaceId, Guid factId, UpdateBrandFactStatusCommand command, CancellationToken ct = default);
}
