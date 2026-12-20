using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Exvs2.CardServer.Local.Net.PortMap;

/// <summary>
/// UPnP Internet Gateway Device client (IGD:1 and IGD:2): WANIPConnection 2 and 1, WANPPPConnection 1. Small and in-repo:
/// SSDP finds the device (<see cref="UdpSsdpSearch"/>), the description gives the control URL, and four SOAP actions
/// (AddPortMapping, DeletePortMapping, GetSpecificPortMappingEntry, GetExternalIPAddress) do the work.
/// Only addresses on the LAN are trusted: the description and control URL must be an IP literal on a private address (and the
/// control URL on the same host as the description), so a hostile reply can't aim this at the internet.
/// </summary>
public sealed class UpnpBackend : IPortMapBackend
{
    public static readonly string[] ServiceTypes =
    {
        "urn:schemas-upnp-org:service:WANIPConnection:2",
        "urn:schemas-upnp-org:service:WANIPConnection:1",
        "urn:schemas-upnp-org:service:WANPPPConnection:1",
    };

    public string Name => "UPnP";

    private readonly Uri _control;
    private readonly string _service;
    private readonly HttpClient _http;
    /// <summary>The router only takes lease 0 (permanent); learned from error 725.</summary>
    private bool _permanentOnly;

    public UpnpBackend(Uri controlUrl, string serviceType, HttpClient http)
    {
        _control = controlUrl; _service = serviceType; _http = http;
    }

    // ---- discovery ---------------------------------------------------------------------------------------------------

    /// <summary>Asks the search for gateways and returns the first one whose description has a usable WAN service.</summary>
    public static async Task<UpnpBackend?> DiscoverAsync(ISsdpSearch search, IPAddress? lanIp, HttpClient http, bool allowLoopback, TimeSpan wait, CancellationToken ct)
    {
        IReadOnlyList<SsdpHit> hits;
        try { hits = await search.SearchAsync(lanIp, wait, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
        // an answer from the default gateway first
        var gw = PortMapNet.GatewayFor(lanIp);
        foreach (var hit in hits.OrderByDescending(h => gw is not null && h.From.Equals(gw)))
        {
            if (await FromLocationAsync(hit.Location, http, allowLoopback, ct) is { } b) return b;
        }
        return null;
    }

    public static async Task<UpnpBackend?> FromLocationAsync(string location, HttpClient http, bool allowLoopback, CancellationToken ct)
    {
        if (!Uri.TryCreate(location, UriKind.Absolute, out var loc) || loc.Scheme != Uri.UriSchemeHttp || !LanHost(loc, allowLoopback)) return null;
        string xml;
        try
        {
            using var resp = await http.GetAsync(loc, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await ReadLimitedAsync(resp.Content, 256 * 1024, ct);
            if (bytes is null) return null;
            xml = Encoding.UTF8.GetString(bytes);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { return null; }
        if (ParseDescription(xml, loc, allowLoopback) is not { } found) return null;
        return new UpnpBackend(found.Control, found.Service, http);
    }

    private static async Task<byte[]?> ReadLimitedAsync(HttpContent c, int max, CancellationToken ct)
    {
        await using var s = await c.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > max) return null;
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    internal static bool LanHost(Uri u, bool allowLoopback) =>
        IPAddress.TryParse(u.Host, out var ip) && (PortMapNet.IsPrivate(ip) || (allowLoopback && IPAddress.IsLoopback(ip)));

    /// <summary>The control URL and service type of the best WAN connection service in a device description, or null.</summary>
    public static (Uri Control, string Service)? ParseDescription(string xml, Uri location, bool allowLoopback = false)
    {
        XDocument doc;
        try
        {
            using var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 256 * 1024 });
            doc = XDocument.Load(r);
        }
        catch (XmlException) { return null; }
        var baseUrl = location;
        var ub = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "URLBase")?.Value.Trim();
        if (!string.IsNullOrEmpty(ub) && Uri.TryCreate(ub, UriKind.Absolute, out var bu) && bu.Scheme == Uri.UriSchemeHttp && LanHost(bu, allowLoopback)) baseUrl = bu;
        var services = doc.Descendants().Where(e => e.Name.LocalName == "service")
            .Select(e => (Type: e.Elements().FirstOrDefault(x => x.Name.LocalName == "serviceType")?.Value.Trim(),
                          Ctl: e.Elements().FirstOrDefault(x => x.Name.LocalName == "controlURL")?.Value.Trim()))
            .Where(x => !string.IsNullOrEmpty(x.Type) && !string.IsNullOrEmpty(x.Ctl)).ToList();
        foreach (var want in ServiceTypes)
        {
            var s = services.FirstOrDefault(x => string.Equals(x.Type, want, StringComparison.OrdinalIgnoreCase));
            if (s.Type is null) continue;
            if (!Uri.TryCreate(baseUrl, s.Ctl, out var control)) continue;
            if (control.Scheme != Uri.UriSchemeHttp || !LanHost(control, allowLoopback)) continue;
            if (!control.Host.Equals(location.Host, StringComparison.OrdinalIgnoreCase)) continue;   // same device only
            return (control, want);
        }
        return null;
    }

    // ---- SOAP --------------------------------------------------------------------------------------------------------

    private sealed record Soap(bool Ok, int Error, Dictionary<string, string> Values, string? Why);

    private async Task<Soap> CallAsync(string action, IEnumerable<(string Name, string Value)> args, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\"><s:Body>");
        sb.Append($"<u:{action} xmlns:u=\"{_service}\">");
        foreach (var (n, v) in args) sb.Append($"<{n}>{System.Security.SecurityElement.Escape(v)}</{n}>");
        sb.Append($"</u:{action}></s:Body></s:Envelope>");
        using var req = new HttpRequestMessage(HttpMethod.Post, _control) { Content = new StringContent(sb.ToString(), Encoding.UTF8) };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
        req.Headers.TryAddWithoutValidation("SOAPAction", $"\"{_service}#{action}\"");
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            var bytes = await ReadLimitedAsync(resp.Content, 64 * 1024, ct);
            var text = bytes is null ? "" : Encoding.UTF8.GetString(bytes);
            var vals = ReadValues(text);
            if (resp.IsSuccessStatusCode) return new Soap(true, 0, vals, null);
            var code = vals.TryGetValue("errorCode", out var c) && int.TryParse(c, out var ec) ? ec : -(int)resp.StatusCode;
            return new Soap(false, code, vals, vals.TryGetValue("errorDescription", out var d) ? d : "HTTP " + (int)resp.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException) { return new Soap(false, 0, new(), "no answer"); }
    }

    private static Dictionary<string, string> ReadValues(string xml)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(xml)) return d;
        try
        {
            using var r = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 64 * 1024 });
            foreach (var e in XDocument.Load(r).Descendants().Where(e => !e.HasElements))
                d.TryAdd(e.Name.LocalName, e.Value.Trim());
        }
        catch (XmlException) { }
        return d;
    }

    private static string P(int port) => port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private Task<Soap> AddAsync(MapRequest r, int external, int lease, CancellationToken ct) => CallAsync("AddPortMapping", new[]
    {
        ("NewRemoteHost", ""), ("NewExternalPort", P(external)), ("NewProtocol", "UDP"), ("NewInternalPort", P(r.InternalPort)),
        ("NewInternalClient", r.LanIp.ToString()), ("NewEnabled", "1"), ("NewPortMappingDescription", r.Description), ("NewLeaseDuration", P(lease)),
    }, ct);

    private Task<Soap> GetAsync(int external, CancellationToken ct) => CallAsync("GetSpecificPortMappingEntry", new[]
    {
        ("NewRemoteHost", ""), ("NewExternalPort", P(external)), ("NewProtocol", "UDP"),
    }, ct);

    /// <summary>The external ports to try for an internal port: the same number first, then 2000, 4000 and 6000 higher.</summary>
    internal static IEnumerable<int> ExternalCandidates(int preferred)
    {
        yield return preferred;
        for (var k = 1; k <= 3; k++) if (preferred + 2000 * k <= 65535) yield return preferred + 2000 * k;
    }

    public async Task<MapOutcome> MapAsync(MapRequest req, CancellationToken ct)
    {
        var lease = _permanentOnly ? 0 : req.LeaseSeconds;
        string? last = null;
        foreach (var ext in ExternalCandidates(req.ExternalPort))
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var r = await AddAsync(req, ext, lease, ct);
                if (r.Ok) return await VerifyAsync(req, ext, lease, ct);
                last = $"UPnP error {r.Error}" + (string.IsNullOrWhiteSpace(r.Why) ? "" : " (" + r.Why + ")");
                switch (r.Error)
                {
                    case 725 or 402 when lease != 0 && attempt == 0:
                        // router wants a permanent mapping (some also report a bad lease as 402): ask again with lease 0 and remember
                        lease = 0; _permanentOnly = true;
                        continue;
                    case 718:
                    {
                        // something already holds this external port: ours (same PC) is refreshed, someone else's is left alone
                        var g = await GetAsync(ext, ct);
                        var mine = g.Ok && g.Values.TryGetValue("NewInternalClient", out var ic) && ic == req.LanIp.ToString()
                                   && g.Values.TryGetValue("NewInternalPort", out var ip) && ip == P(req.InternalPort);
                        if (mine)
                        {
                            await CallAsync("DeletePortMapping", new[] { ("NewRemoteHost", ""), ("NewExternalPort", P(ext)), ("NewProtocol", "UDP") }, ct);
                            continue;   // add again once
                        }
                        break;   // another host's: next external port
                    }
                }
                // only "this external port is taken" is worth another port; anything else (no answer, refused) won't change
                if (r.Error != 718) return MapOutcome.Fail(last);
                break;
            }
        }
        return MapOutcome.Fail(last ?? "no answer");
    }

    private async Task<MapOutcome> VerifyAsync(MapRequest req, int ext, int lease, CancellationToken ct)
    {
        var g = await GetAsync(ext, ct);
        // 714 = the router says it has no such mapping even though it accepted the add: not kept
        if (!g.Ok && g.Error == 714) return MapOutcome.Fail("router did not keep the mapping");
        var ipaddr = await ExternalAddressAsync(ct);
        return new MapOutcome(true, ext, lease, null, ipaddr);
    }

    public async Task<IPAddress?> ExternalAddressAsync(CancellationToken ct)
    {
        var r = await CallAsync("GetExternalIPAddress", Array.Empty<(string, string)>(), ct);
        return r.Ok && r.Values.TryGetValue("NewExternalIPAddress", out var v) && IPAddress.TryParse(v, out var ip) ? ip : null;
    }

    public async Task UnmapAsync(IPAddress lanIp, int internalPort, int externalPort, CancellationToken ct) =>
        await CallAsync("DeletePortMapping", new[] { ("NewRemoteHost", ""), ("NewExternalPort", P(externalPort)), ("NewProtocol", "UDP") }, ct);

    /// <summary>
    /// [2026-12-20 standing player list tags] Read-only: is there a UDP mapping on external port <paramref name="external"/> that
    /// points at this PC (<paramref name="ownIps"/>), whoever made it (this Client, or a forward added by hand on the router)?
    /// Returns the internal port it points at, or null when there is none or the router didn't answer. Changes nothing.
    /// </summary>
    public async Task<int?> MappedInternalPortAsync(int external, IReadOnlyCollection<IPAddress> ownIps, CancellationToken ct)
    {
        var g = await GetAsync(external, ct);
        if (!g.Ok) return null;
        if (!IPAddress.TryParse(g.Values.GetValueOrDefault("NewInternalClient"), out var client) || !ownIps.Any(o => o.Equals(client))) return null;
        if ((g.Values.GetValueOrDefault("NewEnabled") ?? "1") == "0") return null;
        return int.TryParse(g.Values.GetValueOrDefault("NewInternalPort"), out var ip) && ip > 0 ? ip : external;
    }

    public async Task<int> CleanStaleAsync(IReadOnlyCollection<int> ports, IReadOnlyCollection<IPAddress> ownIps, CancellationToken ct)
    {
        var n = 0;
        foreach (var port in ports)
        {
            var g = await GetAsync(port, ct);
            if (!g.Ok) continue;
            var desc = g.Values.GetValueOrDefault("NewPortMappingDescription") ?? "";
            if (!desc.StartsWith(PortMapper.DescriptionPrefix, StringComparison.Ordinal)) continue;
            if (!IPAddress.TryParse(g.Values.GetValueOrDefault("NewInternalClient"), out var client) || !ownIps.Any(o => o.Equals(client))) continue;
            await CallAsync("DeletePortMapping", new[] { ("NewRemoteHost", ""), ("NewExternalPort", P(port)), ("NewProtocol", "UDP") }, ct);
            n++;
        }
        return n;
    }
}
