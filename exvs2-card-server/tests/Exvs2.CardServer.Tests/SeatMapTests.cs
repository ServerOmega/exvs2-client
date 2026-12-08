using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Web;
using Exvs2LmStandin.Relay;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-11-19] LM seat map: local and relay (hub) seats, who sees what, and seat protection from the hub.</summary>
public class SeatMapTests
{
    private static readonly DateTime T0 = new(2026, 11, 19, 20, 0, 0, DateTimeKind.Utc);

    private static LmListing Hub(bool shared, params SeatInfo[] seats) => new("main", "Main", "", seats.Length, 16 - seats.Length, 16, 2, shared, true, seats);

    [Fact]
    public void Local_only_gives_16_seats_taken_or_free()
    {
        var map = LmSeatMapBuilder.Build(new[] { (3, "10.0.0.13", T0), (1, "10.0.0.11", T0) }, null, "MYPC");
        Assert.Equal(16, map.Count);
        Assert.Equal(new int?[] { 1, 3 }, map.Where(s => s.Blocks).Select(s => s.Seat));
        Assert.All(map.Where(s => s.Seat is 2 or > 3), s => Assert.Equal("free", s.State));
        Assert.Equal("10.0.0.13", map[2].CabIp);
    }

    [Fact]
    public void Shared_hub_seats_from_other_homes_block_and_ours_are_not_counted_twice()
    {
        var hub = Hub(true, new SeatInfo(1, "MYPC", T0), new SeatInfo(2, "FRIENDPC", T0), new SeatInfo(5, "FRIENDPC (reconnecting)", T0), new SeatInfo(null, "ODDPC", T0));
        var map = LmSeatMapBuilder.Build(new[] { (1, "10.0.0.11", T0) }, hub, "MYPC");
        Assert.Equal("here", map[0].State);
        Assert.Equal("hub", map[1].State);
        Assert.Equal("FRIENDPC", map[1].Relay);
        Assert.Equal("held", map[4].State);
        Assert.Equal(17, map.Count);                       // the cab on a non-standard port is listed after the 16
        Assert.Null(map[16].Seat);
        Assert.Equal(new int?[] { 1, 2, 5 }, map.Where(s => s.Blocks && s.Seat != null).Select(s => s.Seat));
        Assert.Null(map[1].CabIp);                         // hub seats never carry an address
    }

    [Fact]
    public void Isolated_hub_lm_other_homes_do_not_block()
    {
        var hub = Hub(false, new SeatInfo(2, "FRIENDPC", T0));
        var map = LmSeatMapBuilder.Build(Array.Empty<(int, string, DateTime)>(), hub, "MYPC");
        Assert.Equal("elsewhere", map[1].State);
        Assert.False(map[1].Blocks);
    }

    [Fact]
    public void Pick_prefers_joined_then_configured_then_default()
    {
        var a = new LmListing("a", "A", "", 0, 16, 16, 0, true, false);
        var b = new LmListing("b", "B", "", 0, 16, 16, 0, true, true);
        Assert.Equal("a", LmSeatMapBuilder.Pick(new[] { a, b }, "a", null)!.Id);
        Assert.Equal("a", LmSeatMapBuilder.Pick(new[] { a, b }, null, "a")!.Id);
        Assert.Equal("b", LmSeatMapBuilder.Pick(new[] { a, b }, null, null)!.Id);
    }

    [Fact]
    public void Rows_show_cab_and_card_to_the_operator_only_and_never_an_address()
    {
        var seats = LmSeatMapBuilder.Build(new[] { (2, "10.0.0.12", T0) }, Hub(true, new SeatInfo(4, "FRIENDPC", T0)), "MYPC");
        var folders = new List<(string, string, int?, string?)> { ("id-a", "Cab A", 2, "10.0.0.12"), ("id-b", "Cab B", 7, "10.0.0.17") };
        (long, DateTimeOffset)? CardAt(string ip) => ip == "10.0.0.12" ? (42L, DateTimeOffset.UtcNow) : null;
        var op = ClientSeats.Rows(seats, folders, CardAt, id => id == 42 ? "ALPHA" : null, op: true, ownerCard: null, DateTimeOffset.UtcNow);
        Assert.Equal(("Cab A", "id-a", "ALPHA"), (op[1].Cab, op[1].CabId, op[1].Card));
        Assert.Equal("FRIENDPC", op[3].Home);
        Assert.Equal(("Cab B", false), (op[6].Cab, op[6].Taken));   // configured for seat 7, not connected

        var visitor = ClientSeats.Rows(seats, folders, CardAt, _ => "ALPHA", op: false, ownerCard: 42, DateTimeOffset.UtcNow);
        Assert.True(visitor[1].Taken);
        Assert.True(visitor[1].Mine);                     // the signed-in owner sees which seat their own card is on
        Assert.All(visitor, r => { Assert.Null(r.Cab); Assert.Null(r.Card); Assert.Null(r.Home); Assert.Null(r.CabId); });

        var json = System.Text.Json.JsonSerializer.Serialize(op);
        Assert.DoesNotMatch(new Regex(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b"), json);

        // an old card (not seen for a while) isn't shown on the seat
        var stale = ClientSeats.Rows(seats, folders, _ => (42L, DateTimeOffset.UtcNow - TimeSpan.FromHours(1)), _ => "ALPHA", true, null, DateTimeOffset.UtcNow);
        Assert.Null(stale[1].Card);
    }

    [Fact]
    public void Rows_with_four_cabs_on_one_IP_match_by_seat_and_hide_the_shared_IPs_last_card()
    {
        // [2026-11-20 item 8] all four cabs on one PC: seat 3 used to show Cab 1 (first folder with that IP) and its old card
        var seats = LmSeatMapBuilder.Build(new[] { (1, "192.168.1.245", T0), (3, "192.168.1.245", T0) }, null, "MYPC");
        var folders = new List<(string, string, int?, string?)>
        {
            ("c1", "Cab 1", 1, "192.168.1.245"), ("c2", "Cab 2", 2, "192.168.1.245"), ("c3", "Cab 3", 3, "192.168.1.245"), ("c4", "Cab 4", 4, "192.168.1.245"),
        };
        var rows = ClientSeats.Rows(seats, folders, _ => (42L, DateTimeOffset.UtcNow), _ => "ALPHA", true, null, DateTimeOffset.UtcNow);
        Assert.Equal("Cab 1", rows[0].Cab);
        Assert.Equal("Cab 3", rows[2].Cab);
        Assert.Null(rows[2].Card);                         // one address, four cabs: the last card from it can't be placed
        Assert.Equal(("Cab 2", false), (rows[1].Cab, rows[1].Taken));
    }

    static int FreeUdpPort() { using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)); return ((IPEndPoint)u.Client.LocalEndPoint!).Port; }

    [Fact]
    public async Task Relay_mode_reads_the_hub_listing_caches_it_and_feeds_seat_protection()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2seat-" + Guid.NewGuid().ToString("n")[..8]);
        var lockDir = Path.Combine(dir, "locks"); Directory.CreateDirectory(lockDir);
        int calls = 0;
        await using var lm = new LmModule(dir, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
            LockDir = lockDir, SessionPort = (ushort)FreeUdpPort(), DiscoveryPort = (ushort)FreeUdpPort(), Discovery = false,
            RelayId = "MYPC",
            HubLister = (s, ct) => { calls++; return Task.FromResult<IReadOnlyList<LmListing>>(new[] { Hub(true, new SeatInfo(6, "FRIENDPC", T0)) }); },
        };
        lm.SetRelayToken(new string('t', 40));
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Relay, LanIp = "127.0.0.9", DetectMs = 0, HubHost = "127.0.0.1", HubPort = FreeUdpPort() });
        Assert.Equal(LmState.Running, lm.Status().State);
        Assert.Empty(lm.HubBlockedSeats());               // nothing read yet: protection only uses what was listed
        var map = await lm.SeatMapAsync();
        Assert.Equal("hub", map.Seats[5].State);
        Assert.True(map.Shared);
        Assert.True(map.HubOk);
        await lm.SeatMapAsync();
        Assert.Equal(1, calls);                            // cached for a few seconds
        Assert.Equal(new[] { 6 }, lm.HubBlockedSeats());
        await lm.StopAsync();
        Assert.Empty(lm.HubBlockedSeats());
    }

    [Fact]
    public async Task Hub_that_does_not_answer_still_shows_local_seats_with_a_message()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2seat-" + Guid.NewGuid().ToString("n")[..8]);
        var lockDir = Path.Combine(dir, "locks"); Directory.CreateDirectory(lockDir);
        await using var lm = new LmModule(dir, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
            LockDir = lockDir, SessionPort = (ushort)FreeUdpPort(), DiscoveryPort = (ushort)FreeUdpPort(), Discovery = false,
            HubLister = (s, ct) => throw new SocketException((int)SocketError.ConnectionRefused),
        };
        lm.SetRelayToken(new string('t', 40));
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Relay, LanIp = "127.0.0.9", DetectMs = 0, HubHost = "127.0.0.1", HubPort = FreeUdpPort() });
        var map = await lm.SeatMapAsync();
        Assert.Equal(16, map.Seats.Count);
        Assert.False(map.HubOk);
        Assert.Contains("only this PC's seats", map.HubMessage);
        Assert.DoesNotContain("127.0.0.1", map.HubMessage);
        await lm.StopAsync();
    }

    [Fact]
    public async Task Seat_api_answers_16_seats_without_addresses()
    {
        await using var c = await TestClient.Start();
        var r = await c.Get("api/lm/seats");
        Assert.True(r["seats"]!.AsArray().Count >= 16);
        Assert.True(r["canChange"]!.GetValue<bool>());     // this PC = operator
        Assert.DoesNotMatch(new Regex(@"\b\d{1,3}\.\d{1,3}\.\d{1,3}\.\d{1,3}\b"), r.ToJsonString());
        string Text(string n) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        Assert.Contains("id=\"seatmap\"", Text("cabs.html"));
        Assert.Contains("id=\"seatmap\"", Text("home.html"));
        Assert.Contains("/api/lm/seats", Text("parity.js"));
        Assert.Contains("id=\"hublms\"", Text("cabs.html"));
        Assert.Contains("id=\"hublms\"", Text("home.html"));
        Assert.Contains("id=\"seatcab\"", Text("cabs.html"));
        Assert.Contains("Load LMs from hub", Text("settings.html"));
        Assert.Contains("id=\"hublmpick\"", Text("settings.html"));
        Assert.Contains("id=\"hublmpartnerhint\"", Text("settings.html"));
        Assert.Contains("Route Battle partners need to be on the same home network.", Text("settings.html"));
        // [2026-12-03] the hub LM picker is in Settings › LM only; Setup starts the stand-in LM by itself
        Assert.DoesNotContain("id=\"s-hublm\"", Text("setup.html"));
        Assert.Contains("/api/op/lm/hub-lms", Text("app.js"));
        var js = Text("parity.js");
        Assert.Contains("dataset.fp", js);
        Assert.Contains("mapSeq", js);
        Assert.Contains("openSeatPick", js);
        Assert.Contains("(data?.cabs || []).length === 1", js);
        Assert.Contains("showCabPick", js);
        Assert.Contains("/api/op/lm/switch", js);
        Assert.Contains("Switch to this LM", js);
        Assert.Contains("exvs2HubLms", js);
        var css = Text("parity.css");
        Assert.Contains(".seat > * { pointer-events: none; }", css);
        Assert.Contains("box-shadow: inset 0 0 0 1px var(--c)", css);
        Assert.DoesNotContain(".seat.s-yours { --c: var(--seat-yours); border-width: 2px; }", css);
        Assert.Contains(".seat.picked { border: 1px solid var(--seat-yours);", css);
    }

    [Fact]
    public void Hub_lm_picker_says_route_battle_partners_need_the_same_home_network()
    {
        string Text(string n) => System.Text.Encoding.UTF8.GetString(ClientWeb.Asset(n)!);
        var settings = Text("settings.html");
        var picker = settings.IndexOf("id=\"hublmpick\"", StringComparison.Ordinal);
        var hint = settings.IndexOf("id=\"hublmpartnerhint\"", StringComparison.Ordinal);
        Assert.True(picker >= 0 && hint > picker, "the hint sits under the hub LM picker in Settings › LM");
        Assert.Contains("class=\"relayonly\"", settings[..picker]);
        Assert.Contains("Route Battle partners need to be on the same home network.", settings);
        Assert.DoesNotContain("id=\"hublmpartnerhint\"", Text("setup.html"));
    }

    [Fact]
    public async Task Relay_lists_every_public_hub_lm_even_when_the_configured_name_is_missing()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2seat-" + Guid.NewGuid().ToString("n")[..8]);
        var lockDir = Path.Combine(dir, "locks"); Directory.CreateDirectory(lockDir);
        var list = new LmListing[]
        {
            new("main", "Main", "Default room", 1, 15, 16, 2, true, true, new[] { new SeatInfo(1, "FRIENDPC", T0) }),
            new("lm2", "LM 2", "", 0, 16, 16, 0, true, false),
            new("lm3", "LM 3", "", 0, 16, 16, 0, true, false),
        };
        await using var lm = new LmModule(dir, new LogFeed())
        {
            Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
            LockDir = lockDir, SessionPort = (ushort)FreeUdpPort(), DiscoveryPort = (ushort)FreeUdpPort(), Discovery = false,
            RelayId = "MYPC",
            HubLister = (s, ct) => Task.FromResult<IReadOnlyList<LmListing>>(list),
        };
        lm.SetRelayToken(new string('t', 40));
        await lm.ApplyAsync(new LmSettings { Mode = LmMode.Relay, LanIp = "127.0.0.9", DetectMs = 0, HubHost = "127.0.0.1", HubPort = FreeUdpPort(), Lm = "Server A" });
        var map = await lm.SeatMapAsync();
        Assert.NotNull(map.HubLms);
        Assert.Equal(new[] { "main", "lm2", "lm3" }, map.HubLms!.Select(l => l.Id));
        Assert.All(map.HubLms, l => Assert.False(l.Joined));
        Assert.Equal("hub", map.HubLms.Single(l => l.Id == "main").Seats[0].State);
        Assert.Contains("didn't list the LM", map.HubMessage);
        var listed = await lm.ListHubLmsAsync();
        Assert.True(listed.Ok);
        Assert.Equal(3, listed.Lms.Count);
        await lm.StopAsync();
    }
}
