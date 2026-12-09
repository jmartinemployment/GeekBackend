using GeekApplication.Models.ContentCreator.MultiAgent;

namespace GeekAPI.Services.ContentCreator.DailyPosts;

/// <summary>
/// The partner a day is written about: its name as the posts and the graphic say it, its own site (which the posts are grounded on),
/// its landing page on Jeff's site, and the operator's project whose crawls ground it.
/// </summary>
public sealed record DailyPostDayPartner(string Name, string PartnerUrl, string? LandingUrl, Guid ProjectId);

/// <summary>
/// Which partner writes a day (migration 0129): from the plan's rotation start, the partners in order, one a day by the calendar, the turn
/// repeating; before the start, or with no rotation, the plan's own partner, as before. Deterministic: the same day is always the same
/// partner, whenever it is written or written again.
/// </summary>
public static class DailyPostRotationDays
{
    public static DailyPostDayPartner PartnerOn(DailyPostPlan plan, DailyPostRotation? rotation, DateOnly day)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var partners = rotation?.Partners.OrderBy(p => p.Position).ToList() ?? [];
        if (rotation?.StartsOn is not { } start || partners.Count == 0 || day < start)
            return new DailyPostDayPartner(DailyPostWriter.PartnerNameOf(plan.PartnerUrl), plan.PartnerUrl, plan.LandingUrl, plan.ProjectId);
        return Of(plan, partners[(day.DayNumber - start.DayNumber) % partners.Count]);
    }

    /// <summary>One partner of the rotation as a day is written about it; its project is the plan's when it names none.</summary>
    public static DailyPostDayPartner Of(DailyPostPlan plan, DailyPostPartner partner) =>
        new(partner.PartnerName, partner.PartnerUrl, partner.LandingUrl, partner.ProjectId ?? plan.ProjectId);
}
