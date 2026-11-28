using GeekApplication.Interfaces.Social;
using GeekApplication.Models.Social;
using GeekApplication.Results;
using GeekRepository.Data;
using GeekRepository.Data.Entities.Social;
using Microsoft.EntityFrameworkCore;

namespace GeekRepository.Repositories.Social;

public sealed class ContentProfileRepository(SocialDbContext db, TimeProvider time) : IContentProfileStore
{
    public async Task<Result<ContentProfile>> GetProfileAsync(Guid tenantId, CancellationToken ct = default)
    {
        var row = await db.ContentProfiles.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        return Result<ContentProfile>.Success(ToProfile(row ?? new ContentProfileRow { TenantId = tenantId }));
    }

    public async Task<Result<ContentProfile>> SaveProfileAsync(Guid tenantId, SaveContentProfileCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || command is null) return Result<ContentProfile>.Failure("A content profile is required.", SocialFailureCodes.InvalidRequest);
        var row = await db.ContentProfiles.FirstOrDefaultAsync(x => x.TenantId == tenantId, ct);
        if (row is null) { row = new ContentProfileRow { TenantId = tenantId }; db.ContentProfiles.Add(row); }
        row.TargetAudiences = command.TargetAudiences.Trim(); row.DesiredOutcomes = command.DesiredOutcomes.Trim();
        row.RecurringObstacles = command.RecurringObstacles.Trim(); row.Offers = command.Offers.Trim();
        row.Evidence = command.Evidence.Trim(); row.PreferredVoice = command.PreferredVoice.Trim();
        row.UpdatedAt = time.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync(ct);
        return Result<ContentProfile>.Success(ToProfile(row));
    }

    public async Task<Result<ContentCallToAction>> CreateCtaAsync(Guid tenantId, CreateContentCallToActionCommand command, CancellationToken ct = default)
    {
        if (tenantId == Guid.Empty || command is null || string.IsNullOrWhiteSpace(command.Label) || string.IsNullOrWhiteSpace(command.Purpose))
            return Result<ContentCallToAction>.Failure("A CTA needs a label and purpose.", SocialFailureCodes.InvalidRequest);
        if (!Uri.TryCreate(command.TargetUrl.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            return Result<ContentCallToAction>.Failure("A CTA target must be an absolute https address.", SocialFailureCodes.InvalidRequest);
        var row = new ContentCallToActionRow { Id = Guid.NewGuid(), TenantId = tenantId, Label = command.Label.Trim(), Purpose = command.Purpose.Trim(), TargetUrl = uri.ToString(), IsActive = true };
        db.ContentCtas.Add(row); await db.SaveChangesAsync(ct); return Result<ContentCallToAction>.Success(ToCta(row));
    }

    public async Task<Result<IReadOnlyList<ContentCallToAction>>> ListCtasAsync(Guid tenantId, CancellationToken ct = default) =>
        Result<IReadOnlyList<ContentCallToAction>>.Success((await db.ContentCtas.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.Label).ToListAsync(ct)).Select(ToCta).ToList());

    private static ContentProfile ToProfile(ContentProfileRow r) => new() { TenantId=r.TenantId, TargetAudiences=r.TargetAudiences, DesiredOutcomes=r.DesiredOutcomes, RecurringObstacles=r.RecurringObstacles, Offers=r.Offers, Evidence=r.Evidence, PreferredVoice=r.PreferredVoice, UpdatedAt=r.UpdatedAt };
    private static ContentCallToAction ToCta(ContentCallToActionRow r) => new() { Id=r.Id, TenantId=r.TenantId, Label=r.Label, Purpose=r.Purpose, TargetUrl=r.TargetUrl, IsActive=r.IsActive };
}
