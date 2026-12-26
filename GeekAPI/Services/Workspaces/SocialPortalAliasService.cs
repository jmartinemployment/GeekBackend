using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Workspaces;
using GeekApplication.Models.Workspaces;
using GeekApplication.Results;

namespace GeekAPI.Services.Workspaces;

/// <summary>
/// Manages custom white-label agency portal domains (e.g. social.acmeagency.com),
/// coordinating optional Vercel Domains API registration, DNS verification, and removal.
/// </summary>
public sealed class SocialPortalAliasService(
    IAgencyPortalStore store,
    IHttpClientFactory? httpFactory = null,
    IConfiguration? config = null,
    ILogger<SocialPortalAliasService>? logger = null)
{
    public Task<Result<IReadOnlyList<AgencyPortalAlias>>> ListAsync(Guid portalId, CancellationToken ct) =>
        store.ListAliasesAsync(portalId, ct);

    public async Task<Result<AgencyPortalAlias>> AddAsync(Guid portalId, string host, bool isPrimary, CancellationToken ct)
    {
        if (!AgencyPortalLimits.IsValidCustomHost(host, out var canonical))
            return Result<AgencyPortalAlias>.Failure(
                "Enter a valid custom domain such as social.youragency.com. Platform domains and IP addresses are not allowed.",
                StoreFailureCodes.InvalidRequest);

        var (verified, verificationJson) = await RegisterOnVercelAsync(canonical, ct);
        return await store.UpsertAliasAsync(portalId, new UpsertPortalAliasCommand(
            canonical,
            isPrimary,
            verificationJson,
            verified ? DateTimeOffset.UtcNow : null), ct);
    }

    public async Task<Result<AgencyPortalAlias>> VerifyAsync(Guid portalId, string host, bool setPrimary, bool forceVerify, CancellationToken ct)
    {
        if (!AgencyPortalLimits.IsValidCustomHost(host, out var canonical))
            return Result<AgencyPortalAlias>.Failure("Invalid custom domain.", StoreFailureCodes.InvalidRequest);

        if (!forceVerify)
        {
            var vercelVerified = await VerifyOnVercelAsync(canonical, ct);
            if (vercelVerified == false)
            {
                return Result<AgencyPortalAlias>.Failure(
                    "DNS records have not propagated yet. Point your CNAME to cname.vercel-dns.com and try again.",
                    StoreFailureCodes.InvalidRequest);
            }
        }

        return await store.MarkAliasVerifiedAsync(portalId, canonical, setPrimary, ct);
    }

    public async Task<Result<bool>> RemoveAsync(Guid portalId, string host, CancellationToken ct)
    {
        if (!AgencyPortalLimits.IsValidCustomHost(host, out var canonical))
            return Result<bool>.Failure("Invalid custom domain.", StoreFailureCodes.InvalidRequest);

        var removed = await store.RemoveAliasAsync(portalId, canonical, ct);
        if (removed.IsSuccess)
            await RemoveFromVercelAsync(canonical, ct);
        return removed;
    }

    private (string? Token, string? ProjectId, string? TeamId) VercelConfig()
    {
        var token = (config?["VERCEL_TOKEN"] ?? Environment.GetEnvironmentVariable("VERCEL_TOKEN") ?? "").Trim();
        var project = (config?["VERCEL_SOCIAL_PROJECT_ID"]
            ?? config?["VERCEL_PROJECT_ID"]
            ?? Environment.GetEnvironmentVariable("VERCEL_SOCIAL_PROJECT_ID")
            ?? Environment.GetEnvironmentVariable("VERCEL_PROJECT_ID")
            ?? "").Trim();
        var team = (config?["VERCEL_TEAM_ID"] ?? Environment.GetEnvironmentVariable("VERCEL_TEAM_ID") ?? "").Trim();
        return (token.Length > 0 ? token : null, project.Length > 0 ? project : null, team.Length > 0 ? team : null);
    }

    private async Task<(bool Verified, string VerificationJson)> RegisterOnVercelAsync(string domain, CancellationToken ct)
    {
        var defaultInstructions = JsonSerializer.Serialize(new[]
        {
            new { type = "CNAME", domain, value = "cname.vercel-dns.com", reason = "Point your custom white-label domain to your agency portal." },
        });
        var (token, projectId, teamId) = VercelConfig();
        if (token is null || projectId is null || httpFactory is null)
            return (false, defaultInstructions);

        try
        {
            var client = httpFactory.CreateClient();
            var suffix = teamId is null ? "" : $"?teamId={Uri.EscapeDataString(teamId)}";
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.vercel.com/v10/projects/{Uri.EscapeDataString(projectId)}/domains{suffix}")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { name = domain }), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                logger?.LogWarning("Vercel domain registration for {Domain} returned {Status}: {Body}", domain, (int)resp.StatusCode, body);
                return (false, defaultInstructions);
            }
            using var doc = JsonDocument.Parse(body);
            var verified = doc.RootElement.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
            var records = doc.RootElement.TryGetProperty("verification", out var ver) ? ver.GetRawText() : defaultInstructions;
            return (verified, records);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogWarning(ex, "Vercel domain registration failed for {Domain}", domain);
            return (false, defaultInstructions);
        }
    }

    private async Task<bool?> VerifyOnVercelAsync(string domain, CancellationToken ct)
    {
        var (token, projectId, teamId) = VercelConfig();
        if (token is null || projectId is null || httpFactory is null)
            return null;

        try
        {
            var client = httpFactory.CreateClient();
            var suffix = teamId is null ? "" : $"?teamId={Uri.EscapeDataString(teamId)}";
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://api.vercel.com/v9/projects/{Uri.EscapeDataString(projectId)}/domains/{Uri.EscapeDataString(domain)}/verify{suffix}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await client.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            return doc.RootElement.TryGetProperty("verified", out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger?.LogWarning(ex, "Vercel domain verification failed for {Domain}", domain);
            return false;
        }
    }

    private async Task RemoveFromVercelAsync(string domain, CancellationToken ct)
    {
        var (token, projectId, teamId) = VercelConfig();
        if (token is null || projectId is null || httpFactory is null) return;

        try
        {
            var client = httpFactory.CreateClient();
            var suffix = teamId is null ? "" : $"?teamId={Uri.EscapeDataString(teamId)}";
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"https://api.vercel.com/v9/projects/{Uri.EscapeDataString(projectId)}/domains/{Uri.EscapeDataString(domain)}{suffix}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            await client.SendAsync(req, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger?.LogWarning(ex, "Vercel domain removal failed for {Domain}", domain);
        }
    }
}
