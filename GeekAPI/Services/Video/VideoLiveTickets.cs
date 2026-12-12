using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace GeekAPI.Services.Video;

/// <summary>
/// Short-lived, single-use ticket for browser connections to <c>/hubs/video-realtime</c>.
/// Next.js / Geek-Social-v2 exchanges the user's Bearer JWT at <c>POST /api/geek-video/live/ticket</c>
/// so the browser never exposes long-lived access tokens in WebSocket query strings.
/// </summary>
public sealed class VideoLiveTickets(IDataProtectionProvider protection, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    private readonly IDataProtector _protector = protection.CreateProtector("GeekAPI.Video.LiveTicket");
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    public sealed record Ticket(string Id, string UserId, Guid WorkspaceId);

    private sealed record ProtectedTicket(string Id, string UserId, Guid WorkspaceId, DateTimeOffset ExpiresAt);

    public string Mint(string userId, Guid workspaceId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            throw new ArgumentException("User id is required.", nameof(userId));
        if (workspaceId == Guid.Empty)
            throw new ArgumentException("Workspace id is required.", nameof(workspaceId));

        var envelope = new ProtectedTicket(
            Convert.ToHexString(RandomNumberGenerator.GetBytes(16)),
            userId.Trim(),
            workspaceId,
            clock.GetUtcNow() + Lifetime);
        return _protector.Protect(JsonSerializer.Serialize(envelope));
    }

    /// <summary>Redeems <paramref name="raw"/> once; returns null when missing, forged, expired, or replayed.</summary>
    public Ticket? Redeem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        try
        {
            var payload = _protector.Unprotect(raw.Trim());
            var envelope = JsonSerializer.Deserialize<ProtectedTicket>(payload);
            var now = clock.GetUtcNow();
            if (envelope is null
                || string.IsNullOrWhiteSpace(envelope.Id)
                || string.IsNullOrWhiteSpace(envelope.UserId)
                || envelope.WorkspaceId == Guid.Empty
                || envelope.ExpiresAt <= now)
            {
                return null;
            }

            foreach (var (id, until) in _used)
            {
                if (until <= now) _used.TryRemove(id, out _);
            }

            return _used.TryAdd(envelope.Id, envelope.ExpiresAt)
                ? new Ticket(envelope.Id, envelope.UserId, envelope.WorkspaceId)
                : null;
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
