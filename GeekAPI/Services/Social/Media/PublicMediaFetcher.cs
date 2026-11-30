using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using GeekApplication.Models.Social;
using GeekApplication.Results;

namespace GeekAPI.Services.Social.Media;

/// <summary>
/// Fetches a picture or video from a public https address so GeekSocial can upload it to a network that takes media only
/// as uploaded bytes (LinkedIn). The address is typed by a person, so the fetch is guarded: https only; every connection,
/// redirects included, is made only to an address on the public internet (the HTTP handler's connect step refuses
/// loopback, private, link-local, carrier-grade NAT, unique-local, multicast and unspecified addresses, so a name that
/// resolves to GeekSocial's own network is never reached); the type must be one the network takes; and the size is
/// capped while reading, so a large answer is stopped. The bytes are held in memory (<see cref="MediaBytes"/>) and never
/// written to disk. Every refusal is said in words.
/// </summary>
public sealed class PublicMediaFetcher
{
    /// <summary>The longest a whole fetch may take, the answer's body included, before it is abandoned.</summary>
    public static readonly TimeSpan FetchLimit = TimeSpan.FromMinutes(5);

    private readonly HttpClient _http;

    /// <param name="http">Built by <see cref="CreateHandler"/> in the app; any handler in a test.</param>
    public PublicMediaFetcher(HttpClient http) => _http = http;

    public async Task<Result<MediaBytes>> FetchAsync(string? address, MediaRules rules, CancellationToken ct)
    {
        // The client's own timeout ends when the headers arrive; this one covers the body too, so a source that trickles
        // bytes cannot hold a send open.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(FetchLimit);
        try
        {
            return await FetchWithinLimitAsync(address, rules, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<MediaBytes>.Failure(
                $"The {rules.What} did not arrive within {FetchLimit.TotalMinutes:0} minutes, so it was not uploaded.", SocialFailureCodes.PlatformUnavailable);
        }
    }

    private async Task<Result<MediaBytes>> FetchWithinLimitAsync(string? address, MediaRules rules, CancellationToken ct)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps)
            return Result<MediaBytes>.Failure($"The {rules.What}'s address must be an absolute https address.", SocialFailureCodes.InvalidRequest);
        if (IPAddress.TryParse(url.IdnHost, out var literal) && !IsPublicAddress(literal))
            return Refused(rules);

        HttpResponseMessage response;
        try
        {
            response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.InnerException is NotPublicAddressException || ex is { InnerException.InnerException: NotPublicAddressException })
        {
            return Refused(rules);
        }
        catch (HttpRequestException)
        {
            return Result<MediaBytes>.Failure($"The {rules.What} could not be fetched from its address.", SocialFailureCodes.PlatformUnavailable);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return Result<MediaBytes>.Failure($"The {rules.What}'s address did not answer in time.", SocialFailureCodes.PlatformUnavailable);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
                return Result<MediaBytes>.Failure(
                    $"The {rules.What}'s address answered HTTP {(int)response.StatusCode}, so there was nothing to upload.", SocialFailureCodes.InvalidRequest);

            var type = response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant();
            if (type is null || !rules.ContentTypes.Contains(type))
                return Result<MediaBytes>.Failure(
                    $"The {rules.What}'s address answered with {(type is null ? "no content type" : type)}; LinkedIn takes {string.Join(", ", rules.ContentTypes)}.",
                    SocialFailureCodes.InvalidRequest);

            if (response.Content.Headers.ContentLength is { } declared && declared > rules.MaxBytes)
                return TooLarge(rules);

            // Held in memory, never on disk. The declared size is at most MaxBytes here, so it is a safe starting capacity.
            using var held = new MemoryStream((int)(response.Content.Headers.ContentLength ?? 0));
            try
            {
                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += read;
                    if (total > rules.MaxBytes)
                        return TooLarge(rules);
                    held.Write(buffer, 0, read);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || ex is TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Result<MediaBytes>.Failure($"The {rules.What} stopped arriving before it was complete.", SocialFailureCodes.PlatformUnavailable);
            }

            if (held.Length < rules.MinBytes)
                return Result<MediaBytes>.Failure(
                    $"The {rules.What} is {held.Length} bytes; LinkedIn takes at least {rules.MinBytes} bytes.", SocialFailureCodes.InvalidRequest);

            return Result<MediaBytes>.Success(new MediaBytes(held.ToArray(), type));
        }
    }

    /// <summary>
    /// The handler the app fetches media with: every connection, a redirect's included, is made only after each address the
    /// name resolves to is checked as public. At most three redirects are followed, and never from https to http.
    /// </summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        // No proxy: the connect step must see the address it actually connects to.
        UseProxy = false,
        AllowAutoRedirect = true,
        MaxAutomaticRedirections = 3,
        ConnectCallback = async (context, ct) =>
        {
            var host = context.DnsEndPoint.Host;
            var addresses = IPAddress.TryParse(host, out var literal)
                ? new[] { literal }
                : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            if (addresses.Length == 0 || addresses.Any(a => !IsPublicAddress(a)))
                throw new NotPublicAddressException();

            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };

    /// <summary>True for an address on the public internet; false for every range that reaches a private or local network.</summary>
    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
            || address.Equals(IPAddress.Broadcast) || address.Equals(IPAddress.IPv6None))
            return false;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 0                                   // 0.0.0.0/8
                     || b[0] == 10                               // 10.0.0.0/8
                     || b[0] == 100 && b[1] >= 64 && b[1] <= 127 // 100.64.0.0/10 carrier-grade NAT
                     || b[0] == 127                              // 127.0.0.0/8
                     || b[0] == 169 && b[1] == 254               // 169.254.0.0/16 link-local, cloud metadata
                     || b[0] == 172 && b[1] >= 16 && b[1] <= 31  // 172.16.0.0/12
                     || b[0] == 192 && b[1] == 0 && b[2] == 0    // 192.0.0.0/24
                     || b[0] == 192 && b[1] == 168               // 192.168.0.0/16
                     || b[0] == 198 && (b[1] == 18 || b[1] == 19) // 198.18.0.0/15
                     || b[0] >= 224);                            // multicast and reserved
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = address.GetAddressBytes();
            return !(address.IsIPv6LinkLocal
                     || address.IsIPv6SiteLocal
                     || address.IsIPv6Multicast
                     || (b[0] & 0xFE) == 0xFC                    // fc00::/7 unique local
                     || b[0] == 0x00                             // ::/8 and the embedded-IPv4 forms
                     || b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0D && b[3] == 0xB8); // 2001:db8::/32 documentation
        }

        return false;
    }

    private static Result<MediaBytes> Refused(MediaRules rules) =>
        Result<MediaBytes>.Failure(
            $"The {rules.What}'s address leads to a private or local network address, so GeekSocial will not fetch it. Use a public web address.",
            SocialFailureCodes.InvalidRequest);

    private static Result<MediaBytes> TooLarge(MediaRules rules) =>
        Result<MediaBytes>.Failure(
            $"The {rules.What} is larger than {rules.MaxBytes / (1024 * 1024)} MB, so it was not uploaded.", SocialFailureCodes.InvalidRequest);

    /// <summary>Raised by the connect step when a name resolves to an address that is not public. Never leaves this class.</summary>
    private sealed class NotPublicAddressException : Exception
    {
        public NotPublicAddressException() : base("The address is not on the public internet.") { }
    }
}
