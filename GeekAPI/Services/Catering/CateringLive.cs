using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using GeekAPI.Auth;
using GeekAPI.Controllers.Catering.Hubs;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.SignalR;

namespace GeekAPI.Services.Catering;

/// <summary>
/// The short-lived, single-use ticket a browser opens the catering hub with (P1.4). Next.js asks for it with the sealed session, so the
/// browser never holds the GeekOAuth access token. It names the person, the business, and the scopes the token held there, lasts
/// <see cref="Lifetime"/>, and is refused the second time.
/// </summary>
public sealed class CateringLiveTickets(IDataProtectionProvider protection, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);
    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("GeekAPI.Catering.LiveTicket").ToTimeLimitedDataProtector();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _used = new(StringComparer.Ordinal);

    public sealed record Ticket(string Id, string UserId, Guid BusinessId, string[] Scopes);

    public string Mint(string userId, Guid businessId, IEnumerable<string> scopes)
    {
        var ticket = new Ticket(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), userId, businessId, [.. scopes]);
        return _protector.Protect(JsonSerializer.Serialize(ticket), clock.GetUtcNow() + Lifetime);
    }

    /// <summary>The ticket, once; null when it is forged, expired, or already used.</summary>
    public Ticket? Redeem(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        Ticket? ticket;
        try
        {
            ticket = JsonSerializer.Deserialize<Ticket>(_protector.Unprotect(raw, out var expires));
            if (ticket is null || expires <= clock.GetUtcNow()) return null;
            var now = clock.GetUtcNow();
            foreach (var (id, until) in _used) if (until <= now) _used.TryRemove(id, out _);
            return _used.TryAdd(ticket.Id, expires) ? ticket : null;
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

/// <summary>One live event as a screen receives it: what changed and its place in the business's sequence. Ids only, never content.</summary>
public sealed record CateringLiveEvent(long Seq, string Name, string Channel, Guid? JobId);

/// <summary>
/// Fans catering changes out to the business- and scope-isolated hub groups (P1.4). Every event gets the business's next sequence number
/// and is kept in a short per-business buffer, so a reconnecting screen asks for what it missed after its last seen number; when the
/// buffer no longer reaches back that far, the screen is told to reload once instead.
/// </summary>
public sealed class CateringLiveEvents(IHubContext<CateringHub> hub)
{
    public const string Today = "today";
    public const string Kitchen = "kitchen";
    public const string Drive = "drive";
    public const int Kept = 500;

    private readonly ConcurrentDictionary<Guid, Buffer> _buffers = new();

    private sealed class Buffer
    {
        public long Seq;
        public readonly LinkedList<CateringLiveEvent> Events = new();
    }

    public static string Group(Guid businessId, string channel) => $"business:{businessId:N}:{channel}";

    /// <summary>The channels a person's scopes open: sales Today, kitchen Kitchen, driver Drive; admin all three.</summary>
    public static IReadOnlyList<string> ChannelsFor(IEnumerable<string> scopes)
    {
        var set = scopes.ToHashSet(StringComparer.Ordinal);
        if (set.Contains(CateringAuthConstants.AdminScope)) return [Today, Kitchen, Drive];
        var channels = new List<string>();
        if (set.Contains(CateringAuthConstants.SalesScope)) channels.Add(Today);
        if (set.Contains(CateringAuthConstants.KitchenScope)) channels.Add(Kitchen);
        if (set.Contains(CateringAuthConstants.DriverScope)) channels.Add(Drive);
        return channels;
    }

    public async Task PublishAsync(Guid businessId, string name, Guid? jobId, params string[] channels)
    {
        var buffer = _buffers.GetOrAdd(businessId, _ => new Buffer());
        var sent = new List<CateringLiveEvent>();
        lock (buffer)
        {
            foreach (var channel in channels)
            {
                var e = new CateringLiveEvent(++buffer.Seq, name, channel, jobId);
                buffer.Events.AddLast(e);
                if (buffer.Events.Count > Kept) buffer.Events.RemoveFirst();
                sent.Add(e);
            }
        }
        foreach (var e in sent)
            await hub.Clients.Group(Group(businessId, e.Channel)).SendAsync("CateringEvent", e).ConfigureAwait(false);
    }

    /// <summary>What a reconnecting screen missed on its channels after <paramref name="lastSeq"/>; null when the buffer no longer reaches back.</summary>
    public IReadOnlyList<CateringLiveEvent>? Since(Guid businessId, IReadOnlyCollection<string> channels, long lastSeq)
    {
        if (!_buffers.TryGetValue(businessId, out var buffer)) return lastSeq == 0 ? [] : null;
        lock (buffer)
        {
            if (lastSeq > buffer.Seq) return null;
            var first = buffer.Events.First?.Value.Seq ?? buffer.Seq + 1;
            if (lastSeq > 0 && lastSeq < first - 1) return null;
            return buffer.Events.Where(e => e.Seq > lastSeq && channels.Contains(e.Channel)).ToList();
        }
    }
}
