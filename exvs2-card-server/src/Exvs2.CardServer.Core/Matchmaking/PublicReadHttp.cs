using System.Net;
using System.Net.Sockets;

namespace Exvs2.CardServer.Core.Matchmaking;

/// <summary>
/// [2026-12-08, from #15 by ahhlun] Reads of public servers a master list the player added lists: the master itself when it
/// is public, and status and player-list reads of the servers it lists. Such a read connects only to a checked public IP:
/// the host is resolved once at connect time, every answer must be public, and the socket connects to that checked IP, so a
/// second lookup can't rebind the name to this PC or the LAN. No redirects, proxy or cookies. TLS certificates are still
/// validated as usual, and plain HTTP is neither upgraded nor downgraded here.
/// Masters and saved servers on this PC or the LAN are not marked, so they connect exactly as before.
/// </summary>
public static class PublicReadHttp
{
    /// <summary>Set on a request that is a public discovered read.</summary>
    public static readonly HttpRequestOptionsKey<bool> Mark = new("exvs2.public-read");

    /// <summary>Marks <paramref name="req"/> as a public discovered read when <paramref name="publicRead"/> is true.</summary>
    public static HttpRequestMessage AsPublicRead(this HttpRequestMessage req, bool publicRead)
    {
        if (publicRead) req.Options.Set(Mark, true);
        return req;
    }

    internal static bool IsMarked(HttpRequestMessage? req) =>
        req is not null && req.Options.TryGetValue(Mark, out var on) && on;

    /// <summary>True when this URL's host is a public name or address (a master or server on this PC or the LAN is not).</summary>
    public static bool IsPublicTarget(string? url) =>
        Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && PublicAddress.IsPublicHost(u.Host)
        && (!IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip) || AllowedAddress(ip));

    /// <summary>A public address that isn't a cloud metadata, NAT64 or transition address.</summary>
    public static bool AllowedAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (!PublicAddress.IsPublic(address) || address.Equals(IPAddress.Parse("168.63.129.16"))) return false;
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return true;
        var b = address.GetAddressBytes();
        // global unicast 2000::/3 only; not 6to4 (2002::/16) or Teredo (2001::/32)
        return (b[0] & 0xe0) == 0x20 && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0 && b[3] == 0);
    }

    /// <summary>Every DNS answer must be an allowed public address. Throws <see cref="HttpRequestException"/> otherwise.</summary>
    public static void ValidateAddresses(IReadOnlyCollection<IPAddress> addresses)
    {
        if (addresses.Count == 0 || addresses.Any(a => !AllowedAddress(a)))
            throw new HttpRequestException("This public server's name points to a non-public address.");
    }

    /// <summary>Resolves the host (an IP literal is itself). Replaced in tests.</summary>
    internal static Func<string, CancellationToken, Task<IPAddress[]>> Resolve { get; set; } = DefaultResolve;

    private static async Task<IPAddress[]> DefaultResolve(string host, CancellationToken ct) =>
        IPAddress.TryParse(host.Trim('[', ']'), out var ip) ? new[] { ip } : await Dns.GetHostAddressesAsync(host, ct);

    /// <summary>The guarded transport for marked public reads.</summary>
    internal static SocketsHttpHandler GuardedHandler() => new()
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(3),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectCallback = ConnectPublicAsync,
    };

    internal static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        if (!PublicAddress.IsPublicHost(host)) throw new HttpRequestException("This read needs a public address.");
        var addresses = await Resolve(host, ct);
        ValidateAddresses(addresses);
        SocketException? last = null;
        foreach (var address in addresses)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                // Connect to the checked IP, not a second DNS lookup that could rebind to the LAN.
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException ex) { socket.Dispose(); last = ex; }
            catch { socket.Dispose(); throw; }
        }
        throw new HttpRequestException("Can't connect to this public server.", last);
    }
}

/// <summary>
/// Sends requests marked with <see cref="PublicReadHttp.Mark"/> whose host is public through the guarded transport (connect
/// only to a checked public IP, no proxy); everything else goes through the normal transport unchanged.
/// </summary>
public sealed class PublicReadRouter : HttpMessageHandler
{
    private readonly HttpMessageInvoker _normal;
    private readonly HttpMessageInvoker _guarded;

    /// <summary>Production: <paramref name="normal"/> is the transport these reads used before (unchanged for unmarked requests).</summary>
    public PublicReadRouter(HttpMessageHandler normal)
    {
        _normal = new HttpMessageInvoker(normal, disposeHandler: true);
        _guarded = new HttpMessageInvoker(PublicReadHttp.GuardedHandler(), disposeHandler: true);
    }

    /// <summary>Tests: both paths go to the given handlers.</summary>
    internal PublicReadRouter(HttpMessageHandler normal, HttpMessageHandler guarded)
    {
        _normal = new HttpMessageInvoker(normal, disposeHandler: true);
        _guarded = new HttpMessageInvoker(guarded, disposeHandler: true);
    }

    /// <summary>True when this request takes the guarded path.</summary>
    public static bool UsesGuard(HttpRequestMessage req) =>
        PublicReadHttp.IsMarked(req) && req.RequestUri is { } u && PublicReadHttp.IsPublicTarget(u.ToString());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
        (UsesGuard(request) ? _guarded : _normal).SendAsync(request, ct);

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _normal.Dispose(); _guarded.Dispose(); }
        base.Dispose(disposing);
    }
}
