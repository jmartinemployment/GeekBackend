using GeekAPI.Auth;
using GeekAPI.HttpClients;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Idempotent scripted DNN-style portal provisioning pipeline. Triggered by a verified SaaS purchase webhook
/// (Geek-POS) or manually by a platform SuperUser from /admin/portals.
/// </summary>
public sealed class CateringPortalProvisioner(
    ICateringBusinessStore store,
    IGeekOAuthCateringMemberships memberships,
    ILogger<CateringPortalProvisioner> logger,
    ICateringPortalStore? portal = null,
    ICateringSupplierStore? suppliers = null)
{
    public async Task<Result<SaasProvisionResult>> ProvisionAsync(
        ProvisionCateringBusinessCommand command,
        string? ownerUserId,
        string? ownerEmail,
        string? idempotencyKey,
        string? actorUserId,
        CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            var existingId = await store.FindSaasProvisionAsync(idempotencyKey.Trim(), ct);
            if (existingId.IsSuccess)
            {
                var existingBusiness = await store.GetAsync(existingId.Value, ct);
                if (existingBusiness.IsSuccess)
                {
                    var stubLocation = new CateringLocation(Guid.Empty, command.LocationName ?? "Main Kitchen", null, null, 0, command.TimeZone);
                    return Result<SaasProvisionResult>.Success(new SaasProvisionResult(
                        new ProvisionedCateringBusiness(existingBusiness.Value!, stubLocation),
                        AlreadyProvisioned: true,
                        OwnerGranted: true));
                }
            }
        }

        var created = await store.ProvisionAsync(command, ct);
        if (!created.IsSuccess)
            return Result<SaasProvisionResult>.Failure(created.Error ?? "Could not provision the portal.", created.ErrorCode ?? CateringFailureCodes.StoreUnavailable);

        var business = created.Value!.Business;
        var granted = false;
        string? inviteToken = null;

        if (!string.IsNullOrWhiteSpace(ownerUserId))
        {
            granted = await memberships.GrantAsync(business.Id, ownerUserId.Trim(), [CateringAuthConstants.AdminScope], ct);
            if (!granted)
            {
                await RollbackAsync(business.Id);
                return Result<SaasProvisionResult>.Failure("The portal could not be created because owner access could not be recorded. Try again.", CateringFailureCodes.StoreUnavailable);
            }
        }
        else if (!string.IsNullOrWhiteSpace(ownerEmail))
        {
            inviteToken = await memberships.InviteStaffAsync(business.Id, ownerEmail.Trim(), [CateringAuthConstants.AdminScope], actorUserId, ct);
            if (string.IsNullOrEmpty(inviteToken))
            {
                await RollbackAsync(business.Id);
                return Result<SaasProvisionResult>.Failure("The portal could not be created because the initial admin invitation could not be issued. Try again.", CateringFailureCodes.StoreUnavailable);
            }
            granted = true;
        }

        if (!string.IsNullOrWhiteSpace(idempotencyKey))
            await store.RecordSaasProvisionAsync(idempotencyKey.Trim(), business.Id, ownerEmail, ct);

        if (portal is not null)
        {
            var seeded = await portal.SeedDefaultsAsync(business.Id, business.Name, ct);
            if (!seeded.IsSuccess)
                logger.LogWarning("Portal default pages could not be seeded for {BusinessId}: {Error}", business.Id, seeded.Error);
        }

        if (suppliers is not null)
        {
            var seededSup = await suppliers.SeedStarterSuppliersAsync(business.Id, ct);
            if (!seededSup.IsSuccess)
                logger.LogWarning("Starter suppliers could not be seeded for {BusinessId}: {Error}", business.Id, seededSup.Error);
        }

        return Result<SaasProvisionResult>.Success(new SaasProvisionResult(created.Value!, AlreadyProvisioned: false, OwnerGranted: granted, InviteToken: inviteToken));
    }

    private async Task RollbackAsync(Guid businessId)
    {
        var undone = await store.DeleteUnusedAsync(businessId, CancellationToken.None);
        if (!undone.IsSuccess)
            logger.LogCritical("Business {BusinessId} was created but rollback failed after GeekOAuth error: {Error}", businessId, undone.Error);
    }
}
