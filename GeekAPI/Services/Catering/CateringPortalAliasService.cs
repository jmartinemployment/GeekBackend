using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using GeekApplication.Interfaces.Catering;
using GeekApplication.Models.Catering;
using GeekApplication.Results;

namespace GeekAPI.Services.Catering;

/// <summary>
/// Manages custom DNN Parent Portal Aliases (e.g. order.xyzcatering.com) per catering business,
/// coordinating optional Vercel Domains API registration and verification.
/// </summary>
public sealed class CateringPortalAliasService(
    ICateringBusinessStore store,
    IHttpClientFactory? httpFactory = null,
    IConfiguration? config = null,
    ILogger<CateringPortalAliasService>? logger = null)
{
    public Task<Result<IReadOnlyList<CateringPortalAlias>>> ListAsync(Guid businessId, CancellationToken ct) =>
        store.ListAliasesAsync(businessId, ct);

    public async Task<Result<CateringPortalAlias>> AddAsync(Guid businessId, string host, bool isPrimary, CancellationToken ct)
    {
        if (!CateringBusinessRules.IsValidCustomPortalAlias(host, out var canonical))
            return Result<CateringPortalAlias>.Failure(
                "Enter a valid custom domain such as order.yourcatering.com. Platform domains and IP addresses are not allowed.",
                CateringFailureCodes.InvalidRequest);

        var (verified, verificationJson) = await RegisterOnVercelAsync(canonical, ct);
        return await store.UpsertAliasAsync(businessId, new CateringPortalAliasCommand(
            canonical,
            isPrimary,
            verificationJson,
            verified ? DateTime.UtcNow : null), ct);
    }

    public async Task<Result<CateringPortalAlias>> VerifyAsync(Guid businessId, string host, bool setPrimary, bool forceVerify, CancellationToken ct)
    {
        if (!CateringBusinessRules.IsValidCustomPortalAlias(host, out var canonical))
            return Result<CateringPortalAlias>.Failure("Invalid custom domain.", CateringFailureCodes.InvalidRequest);

        if (!forceVerify)
        {
            var vercelVerified = await VerifyOnVercelAsync(canonical, ct);
            if (vercelVerified == false)
                return Result<CateringPortalAlias>.Failure("DNS records have not propagated yet. Point your CNAME to cname.vercel-dns.com and try again.", CateringFailureCodes.InvalidRequest);
        }

        return await store.MarkAliasVerifiedAsync(businessId, canonical, setPrimary, ct);
    }

    public async Task<Result<string>> RemoveAsync(Guid businessId, string host, CancellationToken ct)
    {
        if (!CateringBusinessRules.IsValidCustomPortalAlias(host, out var canonical))
            return Result<string>.Failure("Invalid custom domain.", CateringFailureCodes.InvalidRequest);

        var removed = await store.RemoveAliasAsync(businessId, canonical, ct);
        if (removed.IsSuccess)
            await RemoveFromVercelAsync(canonical, ct);
        return removed;
    }

    private (string? Token, string? ProjectId, string? TeamId) VercelConfig()
    {
        var token = (config?["VERCEL_TOKEN"] ?? Environment.GetEnvironmentVariable("VERCEL_TOKEN") ?? "").Trim();
        var project = (config?["VERCEL_PROJECT_ID"] ?? Environment.GetEnvironmentVariable("VERCEL_PROJECT_ID") ?? "").Trim();
        var team = (config?["VERCEL_TEAM_ID"] ?? Environment.GetEnvironmentVariable("VERCEL_TEAM_ID") ?? "").Trim();
        return (token.Length > 0 ? token : null, project.Length > 0 ? project : null, team.Length > 0 ? team : null);
    }

    private async Task<(bool Verified, string VerificationJson)> RegisterOnVercelAsync(string domain, CancellationToken ct)
    {
        var defaultInstructions = JsonSerializer.Serialize(new[]
        {
            new { type = "CNAME", domain, value = "cname.vercel-dns.com", reason = "Point your custom catering portal domain to Geek-Cater." },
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
