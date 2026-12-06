using System.Net;

namespace Exvs2.CardServer.Local.Net.PortMap;

/// <summary>The real discovery: UPnP through SSDP, then PCP and NAT-PMP at the adapter's gateway.</summary>
public sealed class PortMapDiscovery : IPortMapDiscovery
{
    private readonly ISsdpSearch _ssdp;
    private readonly Func<HttpClient> _http;
    private static readonly Lazy<HttpClient> SharedHttp = new(() => new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(3) })
    { Timeout = TimeSpan.FromSeconds(5) });

    public TimeSpan SsdpWait { get; init; } = TimeSpan.FromMilliseconds(2500);

    public PortMapDiscovery(ISsdpSearch? ssdp = null, Func<HttpClient>? http = null)
    {
        _ssdp = ssdp ?? new UdpSsdpSearch(); _http = http ?? (() => SharedHttp.Value);
    }

    public async Task<IReadOnlyList<IPortMapBackend>> DiscoverAsync(IPAddress? lanIp, CancellationToken ct)
    {
        var list = new List<IPortMapBackend>();
        var upnp = await UpnpBackend.DiscoverAsync(_ssdp, lanIp, _http(), allowLoopback: false, SsdpWait, ct);
        if (upnp is not null) list.Add(upnp);
        var gw = PortMapNet.GatewayFor(lanIp);
        if (gw is not null && PortMapNet.IsPrivate(gw))
        {
            list.Add(new PcpBackend(gw));
            list.Add(new NatPmpBackend(gw));
        }
        return list;
    }

    public IPAddress? MainLanAddress() => PortMapNet.MainLan();
    public IReadOnlyCollection<IPAddress> OwnAddresses() => PortMapNet.OwnAddresses();
    public IPAddress? LanAddressFor(IPAddress? wanted) => PortMapNet.LanAddressFor(wanted);
}
