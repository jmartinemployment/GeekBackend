using GeekRepository.Infrastructure.Catering;

namespace GeekRepository.Data.Entities.Catering;

public sealed class CateringPortalSettingsRow : ICateringTenantRow
{
    public Guid BusinessId { get; set; }
    public string PortalTitle { get; set; } = "Catering Portal";
    public string ThemeMode { get; set; } = "dark";
    public string PrimaryHex { get; set; } = "#0B162A";
    public string AccentHex { get; set; } = "#C83803";
    public string SurfaceHex { get; set; } = "#132340";
    public string FontPair { get; set; } = "sora-figtree";
    public string? LogoUrl { get; set; }
    public string? FaviconUrl { get; set; }
    public string HeaderLinks { get; set; } = "[]";
    public string? FooterText { get; set; }
    public string? SupportEmail { get; set; }
    public string? SupportPhone { get; set; }
    public bool ShowPoweredBy { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class CateringPortalPageRow : ICateringTenantRow
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int NavOrder { get; set; }
    public bool ShowInNav { get; set; } = true;
    public string Visibility { get; set; } = "public_anonymous";
    public string Modules { get; set; } = "[]";
    public bool Published { get; set; } = true;
    public uint Version { get; set; }
    public DateTime UpdatedAt { get; set; }
}
