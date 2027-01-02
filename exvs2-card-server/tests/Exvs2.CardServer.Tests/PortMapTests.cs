using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Buffers.Binary;
using Exvs2.CardServer.Local.Net.PortMap;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-05] Router port mapping: a mocked UPnP IGD (HTTP/SOAP), a mocked NAT-PMP / PCP router (UDP on loopback),
/// the mapper's state machine with fake backends, and the Client glue. Nothing here touches this machine's real router.</summary>
public sealed class PortMapTests
{
    // ---------------------------------------------------------------- mocked UPnP IGD

    /// <summary>An in-memory IGD: a device description and one WANIPConnection control URL that keeps a mapping table.</summary>
    private sealed class FakeIgd : HttpMessageHandler
    {
        public sealed record Row(string Client, int InternalPort, string Description, int Lease);
        public readonly Dictionary<int, Row> Table = new();
        public readonly List<string> Actions = new();
        public string ServiceType = "urn:schemas-upnp-org:service:WANIPConnection:1";
        public bool RejectLeaseWith725, SamePortOnly, ForgetMappings, NoExternalIp;
        public string ExternalIp = "203.0.113.7";
        public const string Host = "192.168.1.1";

        public string Description(string extraServices = "") => $"""
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0"><device><deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>
            <deviceList><device><deviceList><device><serviceList>
            <service><serviceType>urn:schemas-upnp-org:service:WANCommonInterfaceConfig:1</serviceType><controlURL>/ctl/CmnIfCfg</controlURL></service>
            {extraServices}
            <service><serviceType>{ServiceType}</serviceType><controlURL>/ctl/IPConn</controlURL></service>
            </serviceList></device></deviceList></device></deviceList></device></root>
            """;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Assert.Equal(Host, req.RequestUri!.Host);
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath == "/rootDesc.xml")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Description()) };
            if (req.Method != HttpMethod.Post || req.RequestUri.AbsolutePath != "/ctl/IPConn") return new HttpResponseMessage(HttpStatusCode.NotFound);
            var action = req.Headers.GetValues("SOAPAction").Single().Trim('"').Split('#')[1];
            Assert.Equal(ServiceType, req.Headers.GetValues("SOAPAction").Single().Trim('"').Split('#')[0]);
            var body = await req.Content!.ReadAsStringAsync(ct);
            var x = System.Xml.Linq.XDocument.Parse(body);
            string Arg(string n) => x.Descendants().FirstOrDefault(e => e.Name.LocalName == n)?.Value ?? "";
            Actions.Add(action);
            switch (action)
            {
                case "AddPortMapping":
                {
                    Assert.Equal("UDP", Arg("NewProtocol"));
                    Assert.Equal("1", Arg("NewEnabled"));
                    var ext = int.Parse(Arg("NewExternalPort")); var lease = int.Parse(Arg("NewLeaseDuration"));
                    if (RejectLeaseWith725 && lease != 0) return Fault(725, "OnlyPermanentLeasesSupported");
                    if (SamePortOnly && ext != int.Parse(Arg("NewInternalPort"))) return Fault(724, "SamePortValuesRequired");
                    if (Table.TryGetValue(ext, out var old) && old.Client != Arg("NewInternalClient")) return Fault(718, "ConflictInMappingEntry");
                    Table[ext] = new Row(Arg("NewInternalClient"), int.Parse(Arg("NewInternalPort")), Arg("NewPortMappingDescription"), lease);
                    return Ok(action, "");
                }
                case "GetSpecificPortMappingEntry":
                {
                    var ext = int.Parse(Arg("NewExternalPort"));
                    if (ForgetMappings || !Table.TryGetValue(ext, out var r)) return Fault(714, "NoSuchEntryInArray");
                    return Ok(action, $"<NewInternalPort>{r.InternalPort}</NewInternalPort><NewInternalClient>{r.Client}</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>{r.Description}</NewPortMappingDescription><NewLeaseDuration>{r.Lease}</NewLeaseDuration>");
                }
                case "DeletePortMapping":
                    return Table.Remove(int.Parse(Arg("NewExternalPort"))) ? Ok(action, "") : Fault(714, "NoSuchEntryInArray");
                case "GetExternalIPAddress":
                    return NoExternalIp ? Fault(501, "ActionFailed") : Ok(action, $"<NewExternalIPAddress>{ExternalIp}</NewExternalIPAddress>");
            }
            return Fault(401, "InvalidAction");
        }

        private HttpResponseMessage Ok(string action, string inner) => new(HttpStatusCode.OK)
        { Content = new StringContent($"<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:{action}Response xmlns:u=\"{ServiceType}\">{inner}</u:{action}Response></s:Body></s:Envelope>") };

        private static HttpResponseMessage Fault(int code, string text) => new(HttpStatusCode.InternalServerError)
        { Content = new StringContent($"<?xml version=\"1.0\"?><s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail><UPnPError xmlns=\"urn:schemas-upnp-org:control-1-0\"><errorCode>{code}</errorCode><errorDescription>{text}</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>") };
    }

    private static async Task<(UpnpBackend B, FakeIgd Igd)> Igd(Action<FakeIgd>? setup = null)
    {
        var igd = new FakeIgd(); setup?.Invoke(igd);
        var http = new HttpClient(igd);
        var b = await UpnpBackend.FromLocationAsync($"http://{FakeIgd.Host}:5000/rootDesc.xml", http, allowLoopback: false, CancellationToken.None);
        Assert.NotNull(b);
        return (b!, igd);
    }

    private static readonly IPAddress Pc = IPAddress.Parse("192.168.1.50");
    private static MapRequest Req(int seat, int ext = 0) => new(Pc, 48000 + seat, ext == 0 ? 48000 + seat : ext, 3600, PortMapper.DescriptionFor(seat));

    [Fact]
    public async Task Upnp_opens_a_udp_mapping_with_the_cab_description_and_a_one_hour_lease_then_removes_it()
    {
        var (b, igd) = await Igd();
        var o = await b.MapAsync(Req(1), default);
        Assert.True(o.Ok);
        Assert.Equal(48001, o.ExternalPort);
        Assert.Equal(3600, o.LeaseSeconds);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), o.ExternalIp);
        var row = igd.Table[48001];
        Assert.Equal("192.168.1.50", row.Client);
        Assert.Equal(48001, row.InternalPort);
        Assert.Equal("EXVS2 Client cab 1", row.Description);
        Assert.Equal(3600, row.Lease);
        await b.UnmapAsync(Pc, 48001, 48001, default);
        Assert.Empty(igd.Table);
    }

    [Fact]
    public void Upnp_takes_wan_ip_connection_2_over_1_and_ppp_last_and_reads_a_relative_control_url()
    {
        var loc = new Uri("http://192.168.1.1:5000/rootDesc.xml");
        string Svc(string t, string c) => $"<service><serviceType>urn:schemas-upnp-org:service:{t}</serviceType><controlURL>{c}</controlURL></service>";
        var xml = $"<root><device><serviceList>{Svc("WANPPPConnection:1", "/ppp")}{Svc("WANIPConnection:1", "/ip1")}{Svc("WANIPConnection:2", "/ip2")}</serviceList></device></root>";
        var p = UpnpBackend.ParseDescription(xml, loc);
        Assert.Equal("http://192.168.1.1:5000/ip2", p!.Value.Control.ToString());
        Assert.EndsWith("WANIPConnection:2", p.Value.Service);
        var ppp = UpnpBackend.ParseDescription($"<root><device><serviceList>{Svc("WANPPPConnection:1", "ppp")}</serviceList></device></root>", loc);
        Assert.Equal("http://192.168.1.1:5000/ppp", ppp!.Value.Control.ToString());
        Assert.Null(UpnpBackend.ParseDescription($"<root><device><serviceList>{Svc("WANCommonInterfaceConfig:1", "/c")}</serviceList></device></root>", loc));
    }

    [Fact]
    public void Upnp_only_trusts_devices_on_the_lan_and_a_control_url_on_the_same_device_and_refuses_dtds()
    {
        string Svc(string c) => $"<service><serviceType>urn:schemas-upnp-org:service:WANIPConnection:1</serviceType><controlURL>{c}</controlURL></service>";
        var lan = new Uri("http://192.168.1.1:5000/d.xml");
        // control URL pointing at another host (even a LAN one) or at the internet is refused
        Assert.Null(UpnpBackend.ParseDescription($"<root><serviceList>{Svc("http://192.168.1.99/ctl")}</serviceList></root>", lan));
        Assert.Null(UpnpBackend.ParseDescription($"<root><serviceList>{Svc("http://203.0.113.9/ctl")}</serviceList></root>", lan));
        // a description at a public address is not a LAN gateway
        Assert.Null(UpnpBackend.ParseDescription($"<root><serviceList>{Svc("/ctl")}</serviceList></root>", new Uri("http://203.0.113.9/d.xml")));
        // a host name is never accepted
        Assert.False(UpnpBackend.LanHost(new Uri("http://router.example/d.xml"), false));
        Assert.False(UpnpBackend.LanHost(new Uri("http://127.0.0.1/d.xml"), false));
        Assert.True(UpnpBackend.LanHost(new Uri("http://127.0.0.1/d.xml"), true));
        // a DTD (entity expansion) is refused
        Assert.Null(UpnpBackend.ParseDescription("<!DOCTYPE r [<!ENTITY a \"x\">]><root>&a;</root>", lan));
    }

    [Fact]
    public async Task Upnp_leaves_another_hosts_mapping_alone_and_uses_the_next_external_port()
    {
        var (b, igd) = await Igd(i => i.Table[48001] = new FakeIgd.Row("192.168.1.77", 48001, "Other PC", 0));
        var o = await b.MapAsync(Req(1), default);
        Assert.True(o.Ok);
        Assert.Equal(50001, o.ExternalPort);   // 48001 + 2000
        Assert.Equal("Other PC", igd.Table[48001].Description);   // untouched
        Assert.Equal("192.168.1.50", igd.Table[50001].Client);
        Assert.Equal(48001, igd.Table[50001].InternalPort);
    }

    [Fact]
    public async Task Upnp_refreshes_its_own_older_mapping_instead_of_failing_on_the_conflict()
    {
        var (b, igd) = await Igd(i => i.Table[48002] = new FakeIgd.Row("192.168.1.50", 48002, "EXVS2 Client cab 2", 100));
        var o = await b.MapAsync(Req(2), default);
        Assert.True(o.Ok);
        Assert.Equal(48002, o.ExternalPort);
        Assert.Equal(3600, igd.Table[48002].Lease);
    }

    [Fact]
    public async Task Upnp_asks_again_with_a_permanent_lease_when_the_router_only_allows_that_and_remembers()
    {
        var (b, igd) = await Igd(i => i.RejectLeaseWith725 = true);
        var o = await b.MapAsync(Req(3), default);
        Assert.True(o.Ok);
        Assert.Equal(0, o.LeaseSeconds);
        Assert.Equal(0, igd.Table[48003].Lease);
        igd.Actions.Clear();
        await b.MapAsync(Req(4), default);
        Assert.Equal(1, igd.Actions.Count(a => a == "AddPortMapping"));   // no second try with a lease
    }

    [Fact]
    public async Task Upnp_gives_up_cleanly_when_the_router_only_maps_a_port_to_itself_and_that_port_is_taken()
    {
        var (b, igd) = await Igd(i => { i.SamePortOnly = true; i.Table[48005] = new FakeIgd.Row("192.168.1.77", 48005, "Other", 0); });
        // 48005 is another host's, and the next candidate (50005) is refused by this router (724): it fails, and the other host's mapping stays
        var o = await b.MapAsync(Req(5), default);
        Assert.False(o.Ok);
        Assert.Contains("724", o.Why);
        Assert.Equal("Other", igd.Table[48005].Description);
    }

    [Fact]
    public async Task Upnp_does_not_call_it_a_success_when_the_router_says_it_did_not_keep_the_mapping()
    {
        var (b, _) = await Igd(i => i.ForgetMappings = true);
        var o = await b.MapAsync(Req(1), default);
        Assert.False(o.Ok);
    }

    [Fact]
    public async Task Upnp_still_succeeds_when_the_router_does_not_say_its_public_address()
    {
        var (b, _) = await Igd(i => i.NoExternalIp = true);
        var o = await b.MapAsync(Req(1), default);
        Assert.True(o.Ok);
        Assert.Null(o.ExternalIp);
    }

    [Fact]
    public async Task Upnp_clears_only_our_stale_mappings_made_for_this_pc()
    {
        var (b, igd) = await Igd(i =>
        {
            i.Table[48001] = new FakeIgd.Row("192.168.1.50", 48001, "EXVS2 Client cab 1", 0);       // ours, this PC: removed
            i.Table[48002] = new FakeIgd.Row("192.168.1.77", 48002, "EXVS2 Client cab 2", 0);       // same description, another PC: kept
            i.Table[48003] = new FakeIgd.Row("192.168.1.50", 48003, "Something else", 0);           // this PC but not ours: kept
        });
        var n = await b.CleanStaleAsync(new[] { 48001, 48002, 48003, 48004 }, new[] { Pc }, default);
        Assert.Equal(1, n);
        Assert.False(igd.Table.ContainsKey(48001));
        Assert.True(igd.Table.ContainsKey(48002));
        Assert.True(igd.Table.ContainsKey(48003));
    }

    [Fact]
    public async Task Upnp_discovery_follows_the_ssdp_answer_to_the_description()
    {
        var igd = new FakeIgd();
        var search = new FakeSsdp(new SsdpHit($"http://{FakeIgd.Host}:5000/rootDesc.xml", "urn:schemas-upnp-org:device:InternetGatewayDevice:1", IPAddress.Parse(FakeIgd.Host)));
        var b = await UpnpBackend.DiscoverAsync(search, Pc, new HttpClient(igd), false, TimeSpan.FromMilliseconds(50), default);
        Assert.NotNull(b);
        Assert.Null(await UpnpBackend.DiscoverAsync(new FakeSsdp(), Pc, new HttpClient(igd), false, TimeSpan.FromMilliseconds(50), default));
    }

    private sealed class FakeSsdp(params SsdpHit[] hits) : ISsdpSearch
    {
        public Task<IReadOnlyList<SsdpHit>> SearchAsync(IPAddress? lanIp, TimeSpan wait, CancellationToken ct) => Task.FromResult<IReadOnlyList<SsdpHit>>(hits);
    }

    [Fact]
    public void Ssdp_request_and_reply_are_read_as_the_standard_says()
    {
        var req = Encoding.ASCII.GetString(UdpSsdpSearch.Request("urn:schemas-upnp-org:device:InternetGatewayDevice:1", "239.255.255.250:1900"));
        Assert.StartsWith("M-SEARCH * HTTP/1.1\r\n", req);
        Assert.Contains("MAN: \"ssdp:discover\"\r\n", req);
        Assert.Contains("ST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n", req);
        Assert.EndsWith("\r\n\r\n", req);
        var hit = UdpSsdpSearch.ParseReply("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=120\r\nLocation: http://192.168.1.1:5000/rootDesc.xml\r\nST: urn:schemas-upnp-org:device:InternetGatewayDevice:1\r\n\r\n", IPAddress.Parse("192.168.1.1"));
        Assert.Equal("http://192.168.1.1:5000/rootDesc.xml", hit!.Location);
        Assert.Null(UdpSsdpSearch.ParseReply("NOTIFY * HTTP/1.1\r\nLOCATION: http://x/\r\n\r\n", IPAddress.Loopback));
        Assert.Null(UdpSsdpSearch.ParseReply("HTTP/1.1 200 OK\r\nST: x\r\n\r\n", IPAddress.Loopback));
    }

    // ---------------------------------------------------------------- mocked NAT-PMP / PCP router (UDP on loopback)

    /// <summary>A loopback "router" that speaks NAT-PMP and/or PCP. Not a socket anything else uses.</summary>
    private sealed class FakeGateway : IAsyncDisposable
    {
        public readonly UdpClient Udp = new(new IPEndPoint(IPAddress.Loopback, 0));
        public int Port => ((IPEndPoint)Udp.Client.LocalEndPoint!).Port;
        public bool SpeaksPmp = true, SpeaksPcp = true, Silent;
        public int PmpResult, PcpResult;
        public int RemapTo;   // 0 = give the suggested port
        public readonly List<(string Proto, int Internal, int External, int Lease)> Seen = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public FakeGateway() { _loop = Task.Run(Loop); }

        private async Task Loop()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var r = await Udp.ReceiveAsync(_cts.Token);
                    if (Silent) continue;
                    var d = r.Buffer;
                    byte[]? reply = null;
                    if (d.Length >= 2 && d[0] == 0 && SpeaksPmp)
                    {
                        if (d[1] == 0) { reply = new byte[12]; reply[1] = 128; reply[8] = 203; reply[9] = 0; reply[10] = 113; reply[11] = 9; }
                        else if (d[1] == 1 && d.Length >= 12)
                        {
                            var ip = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(4)); var ep = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(6)); var lease = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(8));
                            lock (Seen) Seen.Add(("pmp", ip, ep, lease));
                            reply = new byte[16]; reply[1] = 129;
                            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(2), (ushort)PmpResult);
                            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(8), (ushort)ip);
                            BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(10), (ushort)(lease == 0 ? 0 : RemapTo != 0 ? RemapTo : ep));
                            BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(12), (uint)lease);
                        }
                    }
                    else if (d.Length >= 60 && d[0] == 2 && SpeaksPcp)
                    {
                        var ip = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(40)); var ep = BinaryPrimitives.ReadUInt16BigEndian(d.AsSpan(42)); var lease = (int)BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(4));
                        lock (Seen) Seen.Add(("pcp", ip, ep, lease));
                        reply = new byte[60];
                        d.AsSpan(0, 60).CopyTo(reply);
                        reply[1] |= 0x80; reply[3] = (byte)PcpResult;
                        for (var i = 8; i < 24; i++) reply[i] = 0;
                        BinaryPrimitives.WriteUInt32BigEndian(reply.AsSpan(4), (uint)lease);
                        BinaryPrimitives.WriteUInt16BigEndian(reply.AsSpan(42), (ushort)(RemapTo != 0 ? RemapTo : ep));
                        IPAddress.Parse("203.0.113.9").MapToIPv6().GetAddressBytes().CopyTo(reply, 44);
                    }
                    else if (d.Length >= 2 && d[0] == 2 && !SpeaksPcp && SpeaksPmp)
                    {
                        // a NAT-PMP-only router answers a newer version with "unsupported version"
                        reply = new byte[8]; reply[0] = 0; reply[1] = (byte)(128 | (d[1] & 0x7F)); reply[3] = 1;
                    }
                    if (reply is not null) await Udp.SendAsync(reply, r.RemoteEndPoint, _cts.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
        }

        public async ValueTask DisposeAsync() { _cts.Cancel(); Udp.Dispose(); try { await _loop; } catch { } }
    }

    private static readonly int[] Quick = { 150, 150 };
    private static MapRequest LoReq(int seat) => new(IPAddress.Loopback, 48000 + seat, 48000 + seat, 3600, PortMapper.DescriptionFor(seat));

    [Fact]
    public async Task NatPmp_maps_udp_reads_the_router_port_and_the_public_address_and_removes_the_mapping()
    {
        await using var gw = new FakeGateway { RemapTo = 60093 };
        var b = new NatPmpBackend(IPAddress.Loopback, gw.Port, Quick);
        var o = await b.MapAsync(LoReq(1), default);
        Assert.True(o.Ok);
        Assert.Equal(60093, o.ExternalPort);   // the router chose another port: it is reported, not assumed
        Assert.Equal(3600, o.LeaseSeconds);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), o.ExternalIp);
        Assert.Contains(("pmp", 48001, 48001, 3600), gw.Seen);
        await b.UnmapAsync(IPAddress.Loopback, 48001, 60093, default);
        Assert.Contains(("pmp", 48001, 0, 0), gw.Seen);
    }

    [Fact]
    public async Task NatPmp_reports_a_refusal_and_silence_as_failures_without_throwing()
    {
        await using (var gw = new FakeGateway { PmpResult = 2 })
        {
            var o = await new NatPmpBackend(IPAddress.Loopback, gw.Port, Quick).MapAsync(LoReq(1), default);
            Assert.False(o.Ok);
            Assert.Contains("not authorized", o.Why);
        }
        await using (var gw = new FakeGateway { Silent = true })
        {
            var o = await new NatPmpBackend(IPAddress.Loopback, gw.Port, new[] { 60, 60 }).MapAsync(LoReq(1), default);
            Assert.False(o.Ok);
            Assert.Equal("no answer", o.Why);
        }
    }

    [Fact]
    public async Task Pcp_maps_udp_with_a_nonce_and_unmaps_with_the_same_nonce()
    {
        await using var gw = new FakeGateway { RemapTo = 63227 };
        var b = new PcpBackend(IPAddress.Loopback, gw.Port, Quick);
        var o = await b.MapAsync(LoReq(4), default);
        Assert.True(o.Ok);
        Assert.Equal(63227, o.ExternalPort);
        Assert.Equal(IPAddress.Parse("203.0.113.9"), o.ExternalIp);
        Assert.Contains(("pcp", 48004, 48004, 3600), gw.Seen);
        await b.UnmapAsync(IPAddress.Loopback, 48004, 63227, default);
        Assert.Contains(("pcp", 48004, 63227, 0), gw.Seen);
    }

    [Fact]
    public async Task Pcp_refusals_are_failures_and_a_taken_port_is_asked_again_with_any_port()
    {
        await using (var gw = new FakeGateway { PcpResult = 2 })
        {
            var o = await new PcpBackend(IPAddress.Loopback, gw.Port, Quick).MapAsync(LoReq(1), default);
            Assert.False(o.Ok);
            Assert.Contains("not authorized", o.Why);
        }
        await using (var gw = new FakeGateway { SpeaksPcp = false })
        {
            var o = await new PcpBackend(IPAddress.Loopback, gw.Port, Quick).MapAsync(LoReq(1), default);
            Assert.False(o.Ok);
            Assert.Contains("unsupported version", o.Why);   // a NAT-PMP-only router: the mapper moves on to NAT-PMP
        }
        await using (var gw = new FakeGateway { PcpResult = 11 })
        {
            var o = await new PcpBackend(IPAddress.Loopback, gw.Port, Quick).MapAsync(LoReq(1), default);
            Assert.False(o.Ok);
            Assert.Equal(new[] { 48001, 0 }, gw.Seen.Select(x => x.External));   // second ask lets the router choose
        }
    }

    [Fact]
    public void Pcp_and_natpmp_requests_have_the_wire_layout_of_the_rfcs()
    {
        var pmp = NatPmpBackend.MapRequest(48001, 48001, 3600);
        Assert.Equal(new byte[] { 0, 1, 0, 0, 0xBB, 0x81, 0xBB, 0x81, 0, 0, 0x0E, 0x10 }, pmp);
        var nonce = Enumerable.Range(1, 12).Select(i => (byte)i).ToArray();
        var pcp = PcpBackend.MapRequest(IPAddress.Parse("192.168.1.50"), nonce, 48001, 48001, 3600);
        Assert.Equal(60, pcp.Length);
        Assert.Equal(2, pcp[0]); Assert.Equal(1, pcp[1]);
        Assert.Equal(3600u, BinaryPrimitives.ReadUInt32BigEndian(pcp.AsSpan(4)));
        Assert.Equal(IPAddress.Parse("192.168.1.50").MapToIPv6().GetAddressBytes(), pcp[8..24]);
        Assert.Equal(nonce, pcp[24..36]);
        Assert.Equal(17, pcp[36]);
        Assert.Equal(48001, BinaryPrimitives.ReadUInt16BigEndian(pcp.AsSpan(40)));
        Assert.Equal(48001, BinaryPrimitives.ReadUInt16BigEndian(pcp.AsSpan(42)));
    }

    // ---------------------------------------------------------------- the mapper's state machine

    private sealed class FakeBackend(string name) : IPortMapBackend
    {
        public string Name { get; } = name;
        public bool Works = true;
        public IPAddress? PublicIp = IPAddress.Parse("203.0.113.7");
        public int Lease = 3600;
        public int Remap;   // 0 = same port
        public readonly List<string> Calls = new();
        public readonly List<MapRequest> Maps = new();
        public int Stale;
        public Task<MapOutcome> MapAsync(MapRequest req, CancellationToken ct)
        {
            Maps.Add(req);
            Calls.Add($"map {req.InternalPort}->{req.ExternalPort} {req.Description}");
            return Task.FromResult(Works ? new MapOutcome(true, Remap != 0 ? Remap : req.ExternalPort, Lease, null, PublicIp) : MapOutcome.Fail("refused"));
        }
        public Task UnmapAsync(IPAddress lanIp, int internalPort, int externalPort, CancellationToken ct) { Calls.Add($"unmap {internalPort}/{externalPort}"); return Task.CompletedTask; }
        public Task<IPAddress?> ExternalAddressAsync(CancellationToken ct) => Task.FromResult(PublicIp);
        public Task<int> CleanStaleAsync(IReadOnlyCollection<int> ports, IReadOnlyCollection<IPAddress> ownIps, CancellationToken ct)
        { Calls.Add($"stale {ports.Count} ports, own {ownIps.Count}"); Stale++; return Task.FromResult(0); }
    }

    private sealed class FakeDiscovery(params IPortMapBackend[] backends) : IPortMapDiscovery
    {
        public int Discoveries;
        public IReadOnlyList<IPortMapBackend> Found = backends;
        public Task<IReadOnlyList<IPortMapBackend>> DiscoverAsync(IPAddress? lanIp, CancellationToken ct) { Discoveries++; return Task.FromResult(Found); }
        public IPAddress Lan = IPAddress.Parse("192.168.1.50");
        public IPAddress? MainLanAddress() => Lan;
        public IReadOnlyCollection<IPAddress> OwnAddresses() => new[] { Lan };
        public IPAddress? LanAddressFor(IPAddress? wanted) => wanted ?? Lan;
    }

    private sealed class Clock { public DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero); public DateTimeOffset Get() => Now; }

    private static (PortMapper M, Clock C, List<string> Info, List<string> Warn) Mapper(IPortMapDiscovery d)
    {
        var c = new Clock(); var info = new List<string>(); var warn = new List<string>();
        return (new PortMapper(d, info.Add, warn.Add, c.Get), c, info, warn);
    }

    private static PortWish Seat(int s) => PortWish.ForSeat(s, null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_network_change_rediscovers_the_router_even_with_the_same_IP_and_does_not_keep_the_old_lease(bool newRouterWorks)
    {
        var old = new FakeBackend("UPnP") { Lease = 0 };
        var discovery = new FakeDiscovery(old);
        var (mapper, _, _, _) = Mapper(discovery);
        await using var _mapper = mapper;
        Assert.Equal(PortMapState.Mapped, (await mapper.SyncAsync(new[] { Seat(1) }, true)).State);
        var next = new FakeBackend("PCP") { Works = newRouterWorks };
        discovery.Found = new[] { next };
        discovery.Lan = IPAddress.Parse("10.0.0.8");
        mapper.NoteNetworkChanged();
        var result = await mapper.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(newRouterWorks ? PortMapState.Mapped : PortMapState.Failed, result.State);
        Assert.Equal(2, discovery.Discoveries);
        Assert.Contains(next.Calls, s => s.StartsWith("map "));
        Assert.DoesNotContain(old.Calls, s => s.StartsWith("unmap "));
    }

    [Fact]
    public async Task A_network_change_keeps_a_permanent_lease_so_stop_or_the_same_router_can_remove_it()
    {
        var old = new FakeBackend("UPnP") { Lease = 0 };
        var discovery = new FakeDiscovery(old);
        var (mapper, _, _, _) = Mapper(discovery);
        await using var _mapper = mapper;
        Assert.Equal(PortMapState.Mapped, (await mapper.SyncAsync(new[] { Seat(1) }, true)).State);

        var next = new FakeBackend("PCP");
        discovery.Found = new[] { next };
        discovery.Lan = IPAddress.Parse("10.0.0.8");
        mapper.NoteNetworkChanged();
        await mapper.SyncAsync(new[] { Seat(1) }, true);
        Assert.DoesNotContain(old.Calls, s => s.StartsWith("unmap "));

        discovery.Lan = IPAddress.Parse("192.168.1.50");
        discovery.Found = new[] { old };
        mapper.NoteNetworkChanged();
        await mapper.SyncAsync(Array.Empty<PortWish>(), true);
        Assert.Contains(old.Calls, s => s.StartsWith("unmap "));
    }

    [Fact]
    public async Task Stopping_after_a_network_change_still_tries_to_remove_the_kept_lease()
    {
        var old = new FakeBackend("UPnP") { Lease = 0 };
        var discovery = new FakeDiscovery(old);
        var (mapper, _, _, _) = Mapper(discovery);
        Assert.Equal(PortMapState.Mapped, (await mapper.SyncAsync(new[] { Seat(1) }, true)).State);
        discovery.Lan = IPAddress.Parse("10.0.0.8");
        discovery.Found = new[] { new FakeBackend("PCP") };
        mapper.NoteNetworkChanged();
        await mapper.SyncAsync(new[] { Seat(1) }, true);
        Assert.DoesNotContain(old.Calls, s => s.StartsWith("unmap "));
        await mapper.StopAsync();
        Assert.Contains(old.Calls, s => s.StartsWith("unmap "));
        await mapper.DisposeAsync();
    }

    [Fact]
    public void The_game_port_is_48000_plus_the_seat_for_seats_1_to_16()
    {
        Assert.Equal(48001, PortWish.PortOfSeat(1));
        Assert.Equal(48008, PortWish.PortOfSeat(8));
        Assert.Equal(48014, PortWish.PortOfSeat(14));
        Assert.Equal(48016, PortWish.PortOfSeat(16));
        Assert.False(PortWish.ValidSeat(0));
        Assert.False(PortWish.ValidSeat(17));
    }

    [Fact]
    public async Task A_running_cab_gets_its_port_mapped_with_external_equal_to_internal_and_the_status_says_so()
    {
        var up = new FakeBackend("UPnP");
        var (m, _, info, warn) = Mapper(new FakeDiscovery(up));
        var s = await m.SyncAsync(new[] { Seat(1), Seat(8) }, true);
        Assert.Equal(PortMapState.Mapped, s.State);
        Assert.Equal("Router ports opened automatically.", s.Line);
        Assert.Equal("UPnP", s.Via);
        Assert.Equal(new[] { 48001, 48008 }, s.Ports.Select(p => p.ExternalPort));
        Assert.All(s.Ports, p => Assert.True(p.Mapped));
        Assert.Contains("map 48001->48001 EXVS2 Client cab 1", up.Calls);
        Assert.Contains("map 48008->48008 EXVS2 Client cab 8", up.Calls);
        Assert.Empty(warn);
        Assert.Equal(2, info.Count(i => i.StartsWith("Opened router port UDP")));
        // asking again with nothing changed does nothing
        up.Calls.Clear();
        await m.SyncAsync(new[] { Seat(1), Seat(8) }, true);
        Assert.Empty(up.Calls);
    }

    [Fact]
    public async Task A_router_that_picks_another_external_port_has_it_reported()
    {
        var up = new FakeBackend("NAT-PMP") { Remap = 60093 };
        var (m, _, info, _) = Mapper(new FakeDiscovery(up));
        var s = await m.SyncAsync(new[] { Seat(14) }, true);
        Assert.Equal(60093, s.Ports.Single().ExternalPort);
        Assert.Equal(48014, s.Ports.Single().InternalPort);
        Assert.Contains(info, i => i.Contains("48014") && i.Contains("as 60093"));
    }

    [Fact]
    public async Task A_cab_that_stops_has_its_mapping_removed_and_the_setting_off_removes_everything()
    {
        var up = new FakeBackend("UPnP");
        var (m, _, _, _) = Mapper(new FakeDiscovery(up));
        await m.SyncAsync(new[] { Seat(1), Seat(2) }, true);
        var s = await m.SyncAsync(new[] { Seat(2) }, true);
        Assert.Contains("unmap 48001/48001", up.Calls);
        Assert.DoesNotContain("unmap 48002/48002", up.Calls);
        Assert.Single(s.Ports);
        s = await m.SyncAsync(new[] { Seat(2) }, false);
        Assert.Contains("unmap 48002/48002", up.Calls);
        Assert.Equal(PortMapState.Off, s.State);
        Assert.Equal("Automatic router port opening is off.", s.Line);
        Assert.Empty(s.Ports);
        s = await m.SyncAsync(Array.Empty<PortWish>(), true);
        Assert.Equal(PortMapState.NoCabs, s.State);
    }

    [Fact]
    public async Task Stopping_the_client_removes_every_mapping()
    {
        var up = new FakeBackend("UPnP");
        var (m, _, _, _) = Mapper(new FakeDiscovery(up));
        await m.SyncAsync(new[] { Seat(1), Seat(3) }, true);
        await m.DisposeAsync();
        Assert.Contains("unmap 48001/48001", up.Calls);
        Assert.Contains("unmap 48003/48003", up.Calls);
        Assert.Equal(PortMapState.Off, m.Status.State);
    }

    [Fact]
    public async Task When_the_router_refuses_the_status_is_the_plain_failure_line_and_retries_back_off()
    {
        var up = new FakeBackend("UPnP") { Works = false };
        var d = new FakeDiscovery(up);
        var (m, clock, _, warn) = Mapper(d);
        var s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(PortMapState.Failed, s.State);
        Assert.Equal(PortMapper.LineFailed, s.Line);
        Assert.Contains("UPnP, PCP and NAT-PMP", s.Line);
        var w = Assert.Single(warn);
        Assert.Contains("UPnP:", w); Assert.Contains("PCP:", w); Assert.Contains("NAT-PMP:", w);   // every method named
        var tries = up.Calls.Count;
        clock.Now = clock.Now.AddSeconds(20);
        await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(tries, up.Calls.Count);   // not yet
        clock.Now = clock.Now.AddSeconds(15);
        await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(tries + 1, up.Calls.Count);   // after 30 s
        Assert.Single(warn);                       // the warning is not repeated
        Assert.True(d.Discoveries >= 2);           // and the router is looked for again
        // the router starts allowing it: it recovers by itself
        up.Works = true;
        clock.Now = clock.Now.AddMinutes(10);
        s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(PortMapState.Mapped, s.State);
    }

    [Fact]
    public async Task No_router_help_at_all_is_a_failure_too()
    {
        var (m, _, _, warn) = Mapper(new FakeDiscovery());
        var s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(PortMapState.Failed, s.State);
        Assert.Single(warn);
    }

    [Fact]
    public async Task The_next_protocol_is_tried_when_the_first_one_fails_and_it_is_remembered()
    {
        var upnp = new FakeBackend("UPnP") { Works = false };
        var pcp = new FakeBackend("PCP") { Works = false };
        var pmp = new FakeBackend("NAT-PMP");
        var (m, _, _, _) = Mapper(new FakeDiscovery(upnp, pcp, pmp));
        var s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(PortMapState.Mapped, s.State);
        Assert.Equal("NAT-PMP", s.Via);
        Assert.Single(upnp.Calls, c => c.StartsWith("map"));
        Assert.Single(pcp.Calls, c => c.StartsWith("map"));
        // the next cab goes straight to the one that worked
        await m.SyncAsync(new[] { Seat(1), Seat(2) }, true);
        Assert.Single(upnp.Calls, c => c.StartsWith("map"));
        Assert.Equal(2, pmp.Calls.Count(c => c.StartsWith("map")));
    }

    [Fact]
    public async Task Some_cabs_mapped_and_some_not_is_partial()
    {
        var up = new FakeBackend("UPnP");
        var (m, _, _, _) = Mapper(new FakeDiscovery(up));
        await m.SyncAsync(new[] { Seat(1) }, true);
        up.Works = false;
        var s = await m.SyncAsync(new[] { Seat(1), Seat(2) }, true);
        Assert.Equal(PortMapState.Partial, s.State);
        Assert.True(s.Ports.Single(p => p.Seat == 1).Mapped);
        Assert.False(s.Ports.Single(p => p.Seat == 2).Mapped);
        Assert.Equal(0, s.Ports.Single(p => p.Seat == 2).ExternalPort);
    }

    [Fact]
    public async Task A_mapping_is_renewed_before_its_lease_ends_and_kept_if_a_renewal_fails_until_the_lease_runs_out()
    {
        var up = new FakeBackend("UPnP");
        var (m, clock, _, _) = Mapper(new FakeDiscovery(up));
        await m.SyncAsync(new[] { Seat(1) }, true);
        up.Calls.Clear();
        clock.Now = clock.Now.AddMinutes(10);
        await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Empty(up.Calls);   // 10 minutes in: too early
        clock.Now = clock.Now.AddMinutes(11);   // past one third of the hour
        var s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Single(up.Calls, c => c.StartsWith("map"));
        Assert.Equal(PortMapState.Mapped, s.State);
        // a failing renewal keeps it open until the lease is over
        up.Works = false; up.Calls.Clear();
        clock.Now = clock.Now.AddMinutes(25);
        s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(PortMapState.Mapped, s.State);
        clock.Now = clock.Now.AddMinutes(40);
        s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(PortMapState.Failed, s.State);
    }

    [Fact]
    public async Task A_permanent_mapping_is_not_renewed_but_is_removed_on_stop()
    {
        var up = new FakeBackend("UPnP") { Lease = 0 };
        var (m, clock, _, _) = Mapper(new FakeDiscovery(up));
        await m.SyncAsync(new[] { Seat(1) }, true);
        up.Calls.Clear();
        clock.Now = clock.Now.AddHours(5);
        var s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Empty(up.Calls);
        Assert.Equal(PortMapState.Mapped, s.State);
        await m.StopAsync();
        Assert.Contains("unmap 48001/48001", up.Calls);
    }

    [Fact]
    public async Task A_public_address_that_is_private_or_carrier_grade_is_reported_as_shared_not_as_open()
    {
        foreach (var addr in new[] { "100.72.5.9", "192.168.0.2", "10.1.2.3" })
        {
            var up = new FakeBackend("UPnP") { PublicIp = IPAddress.Parse(addr) };
            var (m, _, _, warn) = Mapper(new FakeDiscovery(up));
            var s = await m.SyncAsync(new[] { Seat(1) }, true);
            Assert.Equal(PortMapState.Shared, s.State);
            Assert.Equal("Your internet provider shares one public address between customers, so online matches may fail to connect.", s.Line);
            Assert.Single(warn);
        }
        Assert.True(PortMapNet.IsCgnat(IPAddress.Parse("100.64.0.1")));
        Assert.False(PortMapNet.IsCgnat(IPAddress.Parse("100.128.0.1")));
        Assert.False(PortMapNet.IsNotPublic(IPAddress.Parse("203.0.113.7")));
    }

    [Fact]
    public async Task Old_mappings_from_an_earlier_run_are_looked_for_once_on_this_pcs_addresses()
    {
        var up = new FakeBackend("UPnP");
        var (m, _, _, _) = Mapper(new FakeDiscovery(up));
        await m.SyncAsync(new[] { Seat(1) }, true);
        await m.SyncAsync(new[] { Seat(1), Seat(2) }, true);
        Assert.Equal(1, up.Stale);
        Assert.Contains("stale 15 ports, own 1", up.Calls);   // the 16 seat ports minus the one in use
    }

    [Fact]
    public async Task A_second_pc_with_the_same_seat_does_not_get_its_mapping_removed_by_this_one_stopping()
    {
        // two PCs behind one router, both seat 1: this PC lands on 50001 (UPnP test above) and removes only that one on stop
        var (b, igd) = await Igd(i => i.Table[48001] = new FakeIgd.Row("192.168.1.77", 48001, "EXVS2 Client cab 1", 0));
        var d = new FakeDiscovery(b);
        var (m, _, _, _) = Mapper(d);
        var s = await m.SyncAsync(new[] { Seat(1) }, true);
        Assert.Equal(50001, s.Ports.Single().ExternalPort);
        await m.StopAsync();
        Assert.True(igd.Table.ContainsKey(48001));   // the other PC's mapping survives
        Assert.False(igd.Table.ContainsKey(50001));
    }

    [Fact]
    public async Task The_full_chain_falls_from_pcp_to_natpmp_against_a_natpmp_only_router()
    {
        await using var gw = new FakeGateway { SpeaksPcp = false, RemapTo = 63227 };
        var d = new FakeDiscovery(new PcpBackend(IPAddress.Loopback, gw.Port, Quick), new NatPmpBackend(IPAddress.Loopback, gw.Port, Quick))
        { };
        var (m, _, _, _) = Mapper(new LoopbackDiscovery(d.Found));
        var s = await m.SyncAsync(new[] { PortWish.ForSeat(4, IPAddress.Loopback) }, true);
        Assert.Equal(PortMapState.Mapped, s.State);
        Assert.Equal("NAT-PMP", s.Via);
        Assert.Equal(63227, s.Ports.Single().ExternalPort);
    }

    private sealed class LoopbackDiscovery(IReadOnlyList<IPortMapBackend> backends) : IPortMapDiscovery
    {
        public Task<IReadOnlyList<IPortMapBackend>> DiscoverAsync(IPAddress? lanIp, CancellationToken ct) => Task.FromResult(backends);
        public IPAddress? MainLanAddress() => IPAddress.Loopback;
        public IReadOnlyCollection<IPAddress> OwnAddresses() => new[] { IPAddress.Loopback };
        public IPAddress? LanAddressFor(IPAddress? wanted) => IPAddress.Loopback;
    }

    // ---------------------------------------------------------------- the Client: settings, running cabs, the report

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_stale_actual_game_bind_is_warned_and_not_mapped_until_the_new_process_uses_the_route(bool mappingEnabled)
    {
        await using var c = await TestClient.Start();
        c.Rt.Settings.RouterPortMap = mappingEnabled;
        c.Rt.AutoNetwork.Adapters = () => new[] { new LmLanCandidate("Ethernet", Pc, 24, true, true, false, 0, "Ethernet") };
        c.Rt.AutoNetwork.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = IPAddress.Parse("192.168.1.1") };
        var up = new FakeBackend("UPnP");
        await using var map = new ClientPortMap(c.Rt, new FakeDiscovery(up));
        var pid = 100;
        var bound = IPAddress.Parse("192.168.144.1");
        map.RunningCabs = () => new[] { new RunningCab("a", pid, 1, "192.168.144.1") };
        map.UdpBindings = () => new[]
        {
            new ClientPortMap.UdpBind(pid, 48001, bound),
            new ClientPortMap.UdpBind(999, 48001, IPAddress.Parse("10.8.0.2")),
        };
        await map.TickAsync();
        Assert.Equal(ClientPortMap.UnroutedGame, map.RouteWarning);
        Assert.DoesNotContain(up.Calls, x => x.StartsWith("map "));
        pid++;
        bound = Pc;
        var status = await map.TickAsync();
        Assert.Null(map.RouteWarning);
        Assert.Equal(mappingEnabled ? PortMapState.Mapped : PortMapState.Off, status.State);
        if (mappingEnabled) Assert.Contains("map 48001->48001 EXVS2 Client cab 1", up.Calls);
        else Assert.Empty(up.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_game_port_mapping_prefers_the_48000_seat_socket_over_lan_discovery(bool wildcard)
    {
        await using var c = await TestClient.Start();
        c.Rt.AutoNetwork.Adapters = () => new[]
        {
            new LmLanCandidate("Ethernet", Pc, 24, true, true, false, 0, "Ethernet"),
            new LmLanCandidate("Ethernet", IPAddress.Parse("192.168.1.51"), 24, true, true, false, 1, "Ethernet"),
        };
        c.Rt.AutoNetwork.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = IPAddress.Parse("192.168.1.1") };
        var up = new FakeBackend("UPnP");
        await using var map = new ClientPortMap(c.Rt, new FakeDiscovery(up));
        map.RunningCabs = () => new[] { new RunningCab("a", 100, 1, Pc.ToString()) };
        map.UdpBindings = () => new[]
        {
            new ClientPortMap.UdpBind(100, 49000, IPAddress.Parse("192.168.1.51")),
            new ClientPortMap.UdpBind(100, 48001, wildcard ? IPAddress.Any : Pc),
        };
        await map.TickAsync();
        Assert.Null(map.RouteWarning);
        Assert.Contains("map 48001->48001 EXVS2 Client cab 1", up.Calls);
        Assert.Equal(Pc, up.Maps.Single().LanIp);
    }

    [Fact]
    public async Task A_saved_cab_address_that_is_not_on_the_routed_adapter_is_not_mapped()
    {
        await using var c = await TestClient.Start();
        c.Rt.AutoNetwork.Adapters = () => new[]
        {
            new LmLanCandidate("Ethernet", Pc, 24, true, true, false, 0, "Ethernet"),
            new LmLanCandidate("vEthernet (Default Switch)", IPAddress.Parse("192.168.144.1"), 24, true, true, false, 1, "Hyper-V Virtual Ethernet Adapter"),
        };
        c.Rt.AutoNetwork.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = IPAddress.Parse("192.168.1.1") };
        var up = new FakeBackend("UPnP");
        await using var map = new ClientPortMap(c.Rt, new FakeDiscovery(up));
        map.RunningCabs = () => new[] { new RunningCab("a", 100, 1, "192.168.144.1") };
        map.UdpBindings = () => Array.Empty<ClientPortMap.UdpBind>();
        await map.TickAsync();
        Assert.Equal(ClientPortMap.UnroutedGame, map.RouteWarning);
        Assert.DoesNotContain(up.Calls, x => x.StartsWith("map "));
    }

    [Fact]
    public void The_Windows_udp_reader_reads_the_real_socket_address_port_and_owner()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
        Assert.Contains(ClientPortMap.ReadWindowsUdpBindings(),
            b => b.Pid == Environment.ProcessId && b.Port == port && b.Address.Equals(IPAddress.Loopback));
    }

    [Fact]
    public async Task Adding_an_alias_on_the_same_route_does_not_discard_a_working_router_lease()
    {
        await using var c = await TestClient.Start();
        var adapters = new List<LmLanCandidate> { new("Ethernet", Pc, 24, true, true, false, 0, "Ethernet") };
        c.Rt.AutoNetwork.Adapters = () => adapters;
        c.Rt.AutoNetwork.Gateways = () => new Dictionary<string, IPAddress> { ["Ethernet"] = IPAddress.Parse("192.168.1.1") };
        var up = new FakeBackend("PCP");
        var discovery = new FakeDiscovery(up);
        await using var map = new ClientPortMap(c.Rt, discovery)
        {
            RunningCabs = () => new[] { new RunningCab("a", 100, 1, Pc.ToString()) },
            UdpBindings = () => new[] { new ClientPortMap.UdpBind(100, 48001, Pc) },
        };
        await map.TickAsync();
        adapters.Add(new("Ethernet", IPAddress.Parse("192.168.1.51"), 24, true, true, false, 1, "Ethernet"));
        await map.TickAsync();
        Assert.Equal(1, discovery.Discoveries);
        Assert.Single(up.Calls, s => s.StartsWith("map "));
    }

    [Fact]
    public async Task The_client_opens_ports_for_running_cabs_by_seat_skips_unknown_seats_and_closes_them_when_the_setting_goes_off()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        var up = new FakeBackend("UPnP");
        var map = new ClientPortMap(c.Rt, new FakeDiscovery(up));
        var cabs = new List<RunningCab> { new("a", 100, 3, "192.168.1.50"), new("b", 101, null, null), new("c", 102, 99, null) };
        map.RunningCabs = () => cabs;
        Assert.True(c.Rt.Settings.RouterPortMap);   // on by default
        var s = await map.TickAsync();
        Assert.Equal(PortMapState.Mapped, s.State);
        Assert.Equal(48003, s.Ports.Single().InternalPort);
        Assert.Contains("map 48003->48003 EXVS2 Client cab 3", up.Calls);
        // the cab stops
        cabs.Clear();
        s = await map.TickAsync();
        Assert.Equal(PortMapState.NoCabs, s.State);
        Assert.Contains("unmap 48003/48003", up.Calls);
        // turned off in Settings: nothing is asked of the router
        cabs.Add(new("a", 100, 3, null));
        await c.Post("api/op/settings", new { routerPortMap = false });
        Assert.False(c.Rt.Settings.RouterPortMap);
        up.Calls.Clear();
        s = await map.TickAsync();
        Assert.Equal(PortMapState.Off, s.State);
        Assert.Empty(up.Calls);
        Assert.Null(map.Report());
        await map.DisposeAsync();
    }

    [Fact]
    public async Task The_settings_page_data_carries_the_one_line_status_and_the_switch()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        var j = await c.Get("api/op/settings");
        Assert.True(j["routerPortMap"]!["on"]!.GetValue<bool>());
        Assert.Equal("Router ports open automatically when a cab starts.", j["routerPortMap"]!["line"]!.GetValue<string>());
        Assert.Contains("id=\"routerportmap\"", File.ReadAllText(FindRepoFile("src/Exvs2.CardServer/Web/wwwroot/settings.html")));
    }

    [Fact]
    public async Task The_presence_report_carries_state_words_and_port_numbers_and_never_an_address()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        var up = new FakeBackend("UPnP") { Remap = 60093 };
        var map = new ClientPortMap(c.Rt, new FakeDiscovery(up)) { RunningCabs = () => new[] { new RunningCab("a", 1, 14, "192.168.1.50") } };
        await map.TickAsync();
        var r = map.Report()!;
        Assert.Equal("mapped", r.State);
        Assert.Equal("UPnP", r.Via);
        Assert.Equal(new PortMapReportPort(48014, 60093, true), r.Ports.Single());
        var h = new Capture();
        var ok = await new PlayerListClient(h).SendAsync("http://127.0.0.1:1/match", "secret", new PresenceReport(1234, "N", false, "wired", "stable") { PortMap = r }, default);
        Assert.True(ok);
        var pm = h.Body!["portMap"]!;
        Assert.Equal("mapped", pm["state"]!.GetValue<string>());
        Assert.Equal("UPnP", pm["via"]!.GetValue<string>());
        Assert.Equal(48014, pm["ports"]![0]!["port"]!.GetValue<int>());
        Assert.Equal(60093, pm["ports"]![0]!["externalPort"]!.GetValue<int>());
        Assert.True(pm["ports"]![0]!["mapped"]!.GetValue<bool>());
        Assert.DoesNotContain("192.168", pm.ToJsonString());
        Assert.DoesNotContain("203.0.113", pm.ToJsonString());
        await map.DisposeAsync();
    }

    [Fact]
    public async Task Presence_drops_unknown_words_and_ports_outside_the_cab_range_and_sends_nothing_when_not_reported()
    {
        Assert.Null(PlayerListClient.CleanPortMap(null));
        Assert.Null(PlayerListClient.CleanPortMap(new PortMapReport("192.168.1.1", null, Array.Empty<PortMapReportPort>())));
        var o = PlayerListClient.CleanPortMap(new PortMapReport("failed", "10.0.0.1", new[] { new PortMapReportPort(48001, 0, false), new PortMapReportPort(80, 80, true), new PortMapReportPort(48002, 70000, true) }));
        var j = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(o))!;
        Assert.Null(j["via"]);
        Assert.Single(j["ports"]!.AsArray());
        Assert.False(j["ports"]![0]!["mapped"]!.GetValue<bool>());
        var h = new Capture();
        await new PlayerListClient(h).SendAsync("http://127.0.0.1:1/match", "secret", new PresenceReport(1234, "N", false, "wired", "stable"), default);
        Assert.Null(h.Body!["portMap"]);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public JsonNode? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            if (req.Content is not null) Body = JsonNode.Parse(await req.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    [Fact]
    public void The_texts_are_plain_american_english_and_name_no_server_or_place()
    {
        var lines = new[] { PortMapper.LineOff, PortMapper.LineNoCabs, PortMapper.LineWorking, PortMapper.LineMapped, PortMapper.LineFailed, PortMapper.LinePartial, PortMapper.LineShared };
        foreach (var l in lines)
        {
            Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", l);
            Assert.DoesNotContain("colour", l);
        }
        var html = File.ReadAllText(FindRepoFile("src/Exvs2.CardServer/Web/wwwroot/settings.html"));
        var i = html.IndexOf("id=\"routerportmap\"", StringComparison.Ordinal);
        var chunk = html.Substring(i, 700);
        Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", chunk);
    }

    private static string FindRepoFile(string rel)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, rel))) d = d.Parent;
        return d is null ? throw new FileNotFoundException(rel) : Path.Combine(d.FullName, rel);
    }
}
