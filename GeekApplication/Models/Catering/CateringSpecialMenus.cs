namespace GeekApplication.Models.Catering;

public static class CateringSpecialMenuModes
{
    /// <summary>On its dates the default storefront shows its items as well.</summary>
    public const string Add = "add";

    /// <summary>On its dates the default storefront shows only its items.</summary>
    public const string Replace = "replace";

    public static bool IsKnown(string? value) => value is Add or Replace;
}

/// <summary>
/// What a special menu changes about ordering on its dates (Sprint 5.8): the first and last slot, the notice, and the capacity per slot.
/// Null keeps the location's own setting.
/// </summary>
public sealed record CateringSpecialMenuOverrides(TimeOnly? OpensAt = null, TimeOnly? ClosesAt = null, int? LeadHours = null,
    string? CapacityKind = null, int? CapacityPerSlot = null);

/// <summary>
/// A special menu (Sprint 5.8): a name, its own link (/order?menu={Slug}), the first and last day it is offered, whether it adds to or
/// replaces the default menu on those days, its items, and what it overrides. Version is the row's xmin.
/// </summary>
public sealed record CateringSpecialMenu(Guid Id, Guid LocationId, string Name, string Slug, DateOnly StartsOn, DateOnly EndsOn, string Mode,
    IReadOnlyList<Guid> ItemIds, CateringSpecialMenuOverrides Overrides, uint Version = 0)
{
    public bool On(DateOnly day) => day >= StartsOn && day <= EndsOn;
}

/// <summary>Creates (Id null) or replaces a special menu.</summary>
public sealed record SaveCateringSpecialMenuCommand(Guid? Id, Guid LocationId, string Name, string Slug, DateOnly StartsOn, DateOnly EndsOn, string Mode,
    IReadOnlyList<Guid> ItemIds, CateringSpecialMenuOverrides? Overrides);

public static class CateringSpecialMenus
{
    /// <summary>Why a special menu cannot be saved; null when it can.</summary>
    public static string? Check(SaveCateringSpecialMenuCommand? c)
    {
        if (c is null) return "A special menu is required.";
        if (string.IsNullOrWhiteSpace(c.Name) || c.Name.Trim().Length > 80) return "A special menu needs a name of at most 80 characters.";
        if (!CateringBusinessRules.IsValidSlug(c.Slug?.Trim().ToLowerInvariant())) return "Its link is 2 to 42 lowercase letters, digits or hyphens, such as holiday-2026.";
        if (c.EndsOn < c.StartsOn) return "The last day must be on or after the first.";
        if (c.EndsOn.DayNumber - c.StartsOn.DayNumber > 366) return "A special menu runs at most a year.";
        if (!CateringSpecialMenuModes.IsKnown(c.Mode)) return "A special menu adds to or replaces the default menu.";
        if (c.ItemIds is not { Count: > 0 }) return "Choose at least one item for the special menu.";
        if (c.ItemIds.Count > 200 || c.ItemIds.Distinct().Count() != c.ItemIds.Count) return "An item is listed twice.";
        if (c.Overrides is { } o)
        {
            if (o.OpensAt is { } a && o.ClosesAt is { } b && a > b) return "The first slot must be before the last.";
            if (o.LeadHours is < 0 or > 24 * 60) return "Notice is 0 to 1,440 hours.";
            if (o.CapacityKind is not (null or CateringOrderingSettings.Orders or CateringOrderingSettings.Dollars)) return "Capacity is counted in orders or dollars.";
            if ((o.CapacityKind is null) != (o.CapacityPerSlot is null)) return "Give the capacity per slot with how it is counted, or neither.";
            if (o.CapacityPerSlot is < 1) return "Capacity per slot must be at least 1.";
        }
        return null;
    }

    /// <summary>
    /// The special menu that governs a day: the one the guest's link names (only on its dates), or else the first replace menu on that
    /// day, or else the first add menu. Null when none applies.
    /// </summary>
    public static CateringSpecialMenu? For(IReadOnlyList<CateringSpecialMenu> menus, DateOnly day, string? slug)
    {
        if (!string.IsNullOrWhiteSpace(slug))
            return menus.FirstOrDefault(m => string.Equals(m.Slug, slug.Trim(), StringComparison.OrdinalIgnoreCase) && m.On(day));
        var on = menus.Where(m => m.On(day)).OrderBy(m => m.StartsOn).ToList();
        return on.FirstOrDefault(m => m.Mode == CateringSpecialMenuModes.Replace) ?? on.FirstOrDefault();
    }

    /// <summary>The location's ordering settings with a special menu's overrides laid over them.</summary>
    public static CateringOrderingSettings Apply(CateringOrderingSettings settings, CateringSpecialMenu? menu)
    {
        if (menu?.Overrides is not { } o) return settings;
        return settings with
        {
            OpensAt = o.OpensAt ?? settings.OpensAt,
            ClosesAt = o.ClosesAt ?? settings.ClosesAt,
            LeadHours = o.LeadHours ?? settings.LeadHours,
            CapacityKind = o.CapacityKind ?? settings.CapacityKind,
            CapacityPerSlot = o.CapacityKind is null ? settings.CapacityPerSlot : o.CapacityPerSlot,
        };
    }

    /// <summary>
    /// The items a guest can order on a day. Through a special menu's link: that menu's active items, and nothing outside its dates. On
    /// the default storefront: its storefront items, plus the items of every add menu on that day; a replace menu on that day shows only
    /// its own items.
    /// </summary>
    public static IReadOnlySet<Guid> Offered(IReadOnlyList<CateringItem> items, IReadOnlyList<CateringSpecialMenu> menus, DateOnly day, string? slug)
    {
        var active = items.Where(i => i.Active).ToDictionary(i => i.Id);
        if (!string.IsNullOrWhiteSpace(slug))
        {
            var named = For(menus, day, slug);
            return named is null ? new HashSet<Guid>() : named.ItemIds.Where(active.ContainsKey).ToHashSet();
        }
        var on = menus.Where(m => m.On(day)).ToList();
        if (on.FirstOrDefault(m => m.Mode == CateringSpecialMenuModes.Replace) is { } replace)
            return replace.ItemIds.Where(active.ContainsKey).ToHashSet();
        var offered = active.Values.Where(i => i.OnStorefront).Select(i => i.Id).ToHashSet();
        foreach (var add in on) offered.UnionWith(add.ItemIds.Where(active.ContainsKey));
        return offered;
    }

    /// <summary>"Fri Dec 18 to Thu Dec 31".</summary>
    public static string Dates(CateringSpecialMenu menu) =>
        $"{menu.StartsOn.ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture)} to {menu.EndsOn.ToString("ddd MMM d", System.Globalization.CultureInfo.InvariantCulture)}";
}
