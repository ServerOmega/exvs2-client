using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

// [2026-12-20 standing player list tags] presence ipv6 / portStatus, GET /players parsing, and the Players page name line. Fake data only.
public sealed class StandingPlayerListTagsTests
{
    [Theory]
    [InlineData(NetworkInterfaceType.Tunnel, OperationalStatus.Up, "2001:470:1::2", true)]
    [InlineData(NetworkInterfaceType.Ethernet, OperationalStatus.Up, "2001:db8::1", true)]
    [InlineData(NetworkInterfaceType.Ethernet, OperationalStatus.Up, "fd12:3456::1", false)]
    [InlineData(NetworkInterfaceType.Tunnel, OperationalStatus.Down, "2001:470:1::2", false)]
    [InlineData(NetworkInterfaceType.Tunnel, OperationalStatus.Up, "fe80::1", false)]
    [InlineData(NetworkInterfaceType.Tunnel, OperationalStatus.Up, "2001:0:1234::1", false)]
    [InlineData(NetworkInterfaceType.Tunnel, OperationalStatus.Up, "2002:c633:6401::1", false)]
    [InlineData(NetworkInterfaceType.Loopback, OperationalStatus.Up, "2001:db8::1", false)]
    public void Global_ipv6_counts_configured_tunnels_but_not_private_or_unusable_interfaces(
        NetworkInterfaceType type, OperationalStatus state, string address, bool expected)
    {
        var addresses = new[] { IPAddress.Parse(address) };
        Assert.Equal(expected, ClientRoomIssues.InterfaceHasGlobalV6(type, state, () => addresses));
        Assert.Equal(ClientRoomIssues.IsGlobalV6(addresses[0]), ClientNetDiag.PublicV6(addresses[0]));
    }

    [Fact]
    public async Task Tunnel_global_ipv6_clears_the_false_standing_tag_even_after_an_older_negative_diagnostic()
    {
        StandingNetTags.Reset();
        try
        {
            StandingNetTags.NoteDiagnostics(false, "closed");
            var available = ClientRoomIssues.InterfaceHasGlobalV6(NetworkInterfaceType.Tunnel, OperationalStatus.Up,
                () => new[] { IPAddress.Parse("2001:470:1::2") });
            using var capture = new Capture();
            var client = new PlayerListClient(capture);
            await client.SendWithReplyAsync("http://127.0.0.1:9", "test-secret",
                new PresenceReport(1, "Ann", false, "wired", "stable")
                    { Ipv6 = StandingNetTags.Ipv6(available), PortStatus = StandingNetTags.NotePortMap(null) }, CancellationToken.None);
            Assert.True(capture.Body!["ipv6"]!.GetValue<bool>());
            Assert.Equal("closed", capture.Body["portStatus"]!.GetValue<string>()); // port mapping is independent
            Assert.DoesNotContain("2001:", capture.Body.ToJsonString());
            Assert.Null(PlayerListClient.Clean(capture.Body.AsObject()).Ipv6); // a positive report has no No IPv6 tag
        }
        finally { StandingNetTags.Reset(); }
    }

    [Fact]
    public void Down_or_loopback_interfaces_do_not_enumerate_addresses()
    {
        Assert.False(ClientRoomIssues.InterfaceHasGlobalV6(NetworkInterfaceType.Tunnel, OperationalStatus.Down,
            () => throw new InvalidOperationException("Should not inspect a down interface")));
        Assert.False(ClientRoomIssues.InterfaceHasGlobalV6(NetworkInterfaceType.Loopback, OperationalStatus.Up,
            () => throw new InvalidOperationException("Should not inspect loopback")));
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

    private static PortMapReport Pm(string state, params (int Port, int Ext, bool Mapped)[] ports) =>
        new(state, null, ports.Select(p => new PortMapReportPort(p.Port, p.Ext, p.Mapped)).ToList());

    [Theory]
    [InlineData("failed", "closed")]
    [InlineData("mapped", "open")]
    [InlineData("shared", "open")]
    [InlineData("working", null)]
    public void PortMapperStatesBecomeStandingWords(string state, string? want) =>
        Assert.Equal(want, StandingNetTags.PortStatusOf(Pm(state, (48001, state == "mapped" ? 48001 : 0, state == "mapped"))));

    [Fact]
    public void APortOpenedOnAnotherNumberIsChangedAndAPartialResultWithAClosedPortIsClosed()
    {
        Assert.Equal("changed", StandingNetTags.PortStatusOf(Pm("mapped", (48001, 51234, true))));
        Assert.Equal("closed", StandingNetTags.PortStatusOf(Pm("partial", (48001, 48001, true), (48002, 0, false))));
        Assert.Null(StandingNetTags.PortStatusOf(null));
    }

    [Fact]
    public void TheLastKnownPortResultIsKeptAfterTheCabCloses()
    {
        StandingNetTags.Reset();
        Assert.Null(StandingNetTags.NotePortMap(null));
        Assert.Equal("closed", StandingNetTags.NotePortMap(Pm("failed", (48001, 0, false))));
        Assert.Equal("closed", StandingNetTags.NotePortMap(null));   // no cab running: still the last result
        Assert.Equal("open", StandingNetTags.NotePortMap(Pm("mapped", (48001, 48001, true))));
        StandingNetTags.Reset();
    }

    [Fact]
    public async Task PresenceSendsKnownValuesAndOmitsUnknownOnes()
    {
        var cap = new Capture();
        var c = new PlayerListClient(cap);
        await c.SendWithReplyAsync("http://127.0.0.1:9", "s", new PresenceReport(1, "Ann", false, "wired", "stable") { Ipv6 = false, PortStatus = "changed" }, CancellationToken.None);
        Assert.False(cap.Body!["ipv6"]!.GetValue<bool>());
        Assert.Equal("changed", cap.Body["portStatus"]!.GetValue<string>());

        await c.SendWithReplyAsync("http://127.0.0.1:9", "s", new PresenceReport(1, "Ann", false, "wired", "stable") { PortStatus = "bogus" }, CancellationToken.None);
        Assert.Null(cap.Body!["ipv6"]);
        Assert.Null(cap.Body["portStatus"]);
    }

    [Fact]
    public void PlayerRowsTakeOnlyExplicitTagsAndOlderServersGiveNone()
    {
        PlayerRow Row(string json) => PlayerListClient.Clean(JsonNode.Parse(json)!.AsObject());
        var tagged = Row("""{"name":"Ann","state":"idle","ipv6":false,"portStatus":"closed"}""");
        Assert.False(tagged.Ipv6);
        Assert.Equal("closed", tagged.PortStatus);
        var changed = Row("""{"name":"Ann","state":"idle","ipv6":true,"portStatus":"changed"}""");
        Assert.Null(changed.Ipv6);
        Assert.Equal("changed", changed.PortStatus);
        var older = Row("""{"name":"Ann","state":"idle"}""");
        Assert.Null(older.Ipv6);
        Assert.Null(older.PortStatus);
        var odd = Row("""{"name":"Ann","state":"idle","ipv6":"no","portStatus":"open"}""");
        Assert.Null(odd.Ipv6);
        Assert.Null(odd.PortStatus);
        var unnamed = Row("""{"state":"idle","ipv6":false,"portStatus":"closed"}""");
        Assert.Null(unnamed.Ipv6);
        Assert.Null(unnamed.PortStatus);
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Assert.DoesNotContain("ipv6", JsonSerializer.Serialize(older, web));
        Assert.Contains("\"ipv6\":false", JsonSerializer.Serialize(tagged, web));
    }

    [Fact]
    public void ThePlayersPageShowsStandingTagsOnceUnderEveryReportedName()
    {
        var node = FindNode();
        if (node is null) return;
        var js = File.ReadAllText(FindRepoFile("src/Exvs2.CardServer/Web/wwwroot/parity.js"));
        int a = js.IndexOf("// plNameNotes:begin", StringComparison.Ordinal);
        int b = js.IndexOf("// plNameNotes:end", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        Assert.Contains("plNameNote(plNoteSeat(noteIndex, p), p.hookNote, p)", js);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-standing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "t.js");
            File.WriteAllText(f, js[a..(b + "// plNameNotes:end".Length)] + """

                const out = [];
                const say = (seat, hook, p) => { const n = plNameNote(seat, hook, p); out.push(n ? n.text : "-"); };
                say(null, null, { name: "ANN", ipv6: false });
                say(null, null, { name: "BEN", portStatus: "closed" });
                say(null, null, { name: "CY", portStatus: "changed", ipv6: false });
                say(null, null, { name: "DI" });                                   // older Client: nothing reported
                say(null, null, { name: "ED", ipv6: true, portStatus: "open" });
                say(null, null, { name: "FY", ipv6: null, portStatus: null });
                say({ name: "ANN", noIpv6: true }, null, { name: "ANN", ipv6: false });   // room note already says No IPv6
                say({ name: "BEN", portIssue: { pill: "Port not opened", tip: "t" } }, null, { name: "BEN", portStatus: "closed", ipv6: false });
                say({ name: "CY", dropped: true }, "older", { name: "CY", portStatus: "changed" });
                say(null, null, { ipv6: false });                                  // unnamed row
                say(null, "different", { name: "GU", ipv6: false });
                console.log(out.join("\n"));
                """);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
            psi.ArgumentList.Add(f);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(new[]
            {
                "No IPv6", "Port not opened", "Port changed · No IPv6", "-", "-", "-",
                "No IPv6", "Port not opened · No IPv6", "Disconnected · Port changed · Older hook", "-", "No IPv6 · Different hook",
            }, lines);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ---- Settings > Network diagnostics tie-in -------------------------------------------------------------------

    [Theory]
    [InlineData("mapped", false, false, "open")]
    [InlineData("shared", false, false, "open")]
    [InlineData("failed", false, false, "closed")]
    [InlineData("failed", true, false, "open")]      // manual forward found on the router
    [InlineData("off", true, false, "open")]         // automatic opening off, manual forward found
    [InlineData("off", false, false, null)]          // off and nothing found: not known
    [InlineData("partial", true, true, "changed")]   // forward found, but to another port number
    [InlineData("nocabs", false, false, null)]
    [InlineData("working", false, false, null)]
    public void DiagnosticsReachResultBecomesAStandingPortWord(string state, bool found, bool moved, string? want)
    {
        var report = state switch
        {
            "mapped" => Pm("mapped", (48001, 48001, true)),
            "failed" => Pm("failed", (48001, 0, false)),
            "partial" => Pm("partial", (48001, 48001, true), (48002, 0, false)),
            "shared" => Pm("shared", (48001, 48001, true)),
            _ => null,
        };
        Assert.Equal(want, StandingNetTags.PortStatusOfDiagnostics(state, report, found, moved));
    }

    [Fact]
    public void DiagnosticsOverridesTheMapperUntilTheNetworkChanges()
    {
        StandingNetTags.Reset();
        // UPnP failed: standing says closed
        Assert.Equal("closed", StandingNetTags.NotePortMap(Pm("failed", (48001, 0, false))));
        // diagnostics proves a manual forward is on the router: open wins, even while the mapper still says failed
        StandingNetTags.NoteDiagnostics(true, StandingNetTags.PortStatusOfDiagnostics("failed", Pm("failed", (48001, 0, false)), true, false));
        Assert.Equal("open", StandingNetTags.NotePortMap(Pm("failed", (48001, 0, false))));
        Assert.Equal((true, "open"), StandingNetTags.Current(false));
        // the network changes: the diagnostics result is dropped and the mapper decides again
        StandingNetTags.NoteNetworkChanged();
        Assert.Equal("closed", StandingNetTags.NotePortMap(Pm("failed", (48001, 0, false))));
        StandingNetTags.Reset();
    }

    [Fact]
    public void DiagnosticsCanAlsoShowAClosedOrChangedPortAndMissingIpv6()
    {
        StandingNetTags.Reset();
        Assert.Equal("open", StandingNetTags.NotePortMap(Pm("mapped", (48001, 48001, true))));
        StandingNetTags.NoteDiagnostics(false, "changed");
        Assert.Equal("changed", StandingNetTags.NotePortMap(null));
        Assert.False(StandingNetTags.Ipv6(false));
        Assert.True(StandingNetTags.Ipv6(true));           // a newly configured global address supersedes the older negative
        Assert.Equal((true, "changed"), StandingNetTags.Current(true));
        StandingNetTags.NoteDiagnostics(null, null);       // couldn't tell: keeps what it knew
        Assert.Equal("changed", StandingNetTags.NotePortMap(null));
        Assert.True(StandingNetTags.Ipv6(true));
        StandingNetTags.Reset();
        Assert.True(StandingNetTags.Ipv6(true));
        Assert.Null(StandingNetTags.Ipv6(null));
        StandingNetTags.Reset();
    }

    [Fact]
    public void DiagnosticsSummaryLineUsesTheSameTagWords()
    {
        Assert.Equal("Players list: no connection tags are shown under your name.", Exvs2.CardServer.Web.ClientNetDiag.StandingLine(true, "open"));
        Assert.Equal("Players list: no connection tags are shown under your name.", Exvs2.CardServer.Web.ClientNetDiag.StandingLine(null, null));
        Assert.Equal("Players list: other players see \"Port not opened\" under your name.", Exvs2.CardServer.Web.ClientNetDiag.StandingLine(true, "closed"));
        Assert.Equal("Players list: other players see \"Port changed\" and \"No IPv6\" under your name.", Exvs2.CardServer.Web.ClientNetDiag.StandingLine(false, "changed"));
        Assert.Equal("Players list: other players see \"No IPv6\" under your name.", Exvs2.CardServer.Web.ClientNetDiag.StandingLine(false, null));
        var js = File.ReadAllText(FindRepoFile("src/Exvs2.CardServer/Web/wwwroot/settings-tabs.js"));
        Assert.Contains("nd.standing", js);
    }

    [Fact]
    public void TheNewTipsAreInAllSevenLanguages()
    {
        foreach (var lang in new[] { "en", "es", "ja", "ko", "pt", "zh-Hans", "zh-Hant" })
        {
            var t = File.ReadAllText(FindRepoFile($"src/Exvs2.CardServer/Web/wwwroot/i18n/{lang}.json"));
            Assert.Contains("\"extra.pl_standing_port_closed_tip\"", t);
            Assert.Contains("\"extra.pl_standing_port_changed_tip\"", t);
            Assert.Contains("\"extra.nd_standing_seen\"", t);
            Assert.DoesNotContain("ollback", js(t));
        }
        static string js(string s) => s;
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    static string FindRepoFile(string rel)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, rel))) d = d.Parent;
        Assert.NotNull(d);
        return Path.Combine(d!.FullName, rel);
    }
}
