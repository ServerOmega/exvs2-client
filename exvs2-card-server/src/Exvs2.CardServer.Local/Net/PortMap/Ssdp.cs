using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace Exvs2.CardServer.Local.Net.PortMap;

/// <summary>One SSDP answer: where the device description is, and which search target answered.</summary>
public sealed record SsdpHit(string Location, string Target, IPAddress From);

/// <summary>Looks for internet gateway devices on the LAN. Tests inject a fake.</summary>
public interface ISsdpSearch
{
    Task<IReadOnlyList<SsdpHit>> SearchAsync(IPAddress? lanIp, TimeSpan wait, CancellationToken ct);
}

/// <summary>SSDP M-SEARCH for the UPnP internet gateway (multicast on each LAN adapter, plus a unicast ask to each
/// gateway, which keeps working through a host firewall that drops the multicast reply).</summary>
public sealed class UdpSsdpSearch : ISsdpSearch
{
    public static readonly string[] Targets =
    {
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
        "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANIPConnection:2",
        "urn:schemas-upnp-org:service:WANPPPConnection:1",
    };
    public static readonly IPEndPoint Multicast = new(IPAddress.Parse("239.255.255.250"), 1900);

    public static byte[] Request(string target, string host) => Encoding.ASCII.GetBytes(
        "M-SEARCH * HTTP/1.1\r\n" +
        $"HOST: {host}\r\n" +
        "MAN: \"ssdp:discover\"\r\n" +
        "MX: 2\r\n" +
        $"ST: {target}\r\n\r\n");

    /// <summary>Reads one SSDP reply (an HTTP-style 200 with LOCATION and ST). Null for anything else.</summary>
    public static SsdpHit? ParseReply(string text, IPAddress from)
    {
        if (text.Length > 4096) return null;
        var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
        if (lines.Length == 0 || !lines[0].StartsWith("HTTP/1.", StringComparison.OrdinalIgnoreCase) || !lines[0].Contains(" 200")) return null;
        string? loc = null, st = null;
        foreach (var l in lines.Skip(1))
        {
            var i = l.IndexOf(':');
            if (i <= 0) continue;
            var k = l[..i].Trim();
            var v = l[(i + 1)..].Trim();
            if (k.Equals("LOCATION", StringComparison.OrdinalIgnoreCase)) loc = v;
            else if (k.Equals("ST", StringComparison.OrdinalIgnoreCase)) st = v;
        }
        return string.IsNullOrWhiteSpace(loc) ? null : new SsdpHit(loc, st ?? "", from);
    }

    public async Task<IReadOnlyList<SsdpHit>> SearchAsync(IPAddress? lanIp, TimeSpan wait, CancellationToken ct)
    {
        var hits = new List<SsdpHit>();
        var gate = new object();
        var sockets = new List<Socket>();
        var tasks = new List<Task>();
        try
        {
            var plan = Plan(lanIp);
            foreach (var (local, gateway) in plan)
            {
                Socket s;
                try
                {
                    s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                    s.Bind(new IPEndPoint(local, 0));
                }
                catch (SocketException) { continue; }
                sockets.Add(s);
                try
                {
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, local.GetAddressBytes());
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 2);
                }
                catch (SocketException) { }
                foreach (var t in Targets)
                {
                    try { await s.SendToAsync(Request(t, "239.255.255.250:1900"), SocketFlags.None, Multicast, ct); } catch (SocketException) { }
                    if (gateway is not null)
                        try { await s.SendToAsync(Request(t, gateway + ":1900"), SocketFlags.None, new IPEndPoint(gateway, 1900), ct); } catch (SocketException) { }
                }
                tasks.Add(ReceiveAsync(s, hits, gate, wait, ct));
            }
            try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }
        }
        finally { foreach (var s in sockets) s.Dispose(); }
        lock (gate) return hits.GroupBy(h => h.Location, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
    }

    private static async Task ReceiveAsync(Socket s, List<SsdpHit> hits, object gate, TimeSpan wait, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(wait);
        var buf = new byte[4096];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (!cts.IsCancellationRequested)
        {
            try
            {
                var r = await s.ReceiveFromAsync(buf, SocketFlags.None, any, cts.Token);
                if (r.RemoteEndPoint is not IPEndPoint from) continue;
                if (ParseReply(Encoding.ASCII.GetString(buf, 0, r.ReceivedBytes), from.Address) is { } hit)
                    lock (gate) hits.Add(hit);
            }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
        }
    }

    /// <summary>The (local address, gateway) pairs to search from: every adapter that is up and has an IPv4 gateway; the hint's
    /// adapter first. Without any gateway, the hint or every private address with no unicast ask.</summary>
    internal static List<(IPAddress Local, IPAddress? Gateway)> Plan(IPAddress? lanIp)
    {
        var list = new List<(IPAddress, IPAddress?)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var props = nic.GetIPProperties();
                var gw = props.GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !a.Equals(IPAddress.Any));
                foreach (var u in props.UnicastAddresses)
                {
                    if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    if (PortMapNet.IsLinkLocal(u.Address) || IPAddress.IsLoopback(u.Address)) continue;
                    if (gw is null && lanIp is null) continue;
                    if (gw is null && !u.Address.Equals(lanIp)) continue;
                    list.Add((u.Address, gw));
                    break;   // one address per adapter is enough to ask
                }
            }
        }
        catch (NetworkInformationException) { }
        if (lanIp is not null) list = list.OrderByDescending(x => x.Item1.Equals(lanIp)).ToList();
        return list;
    }
}
