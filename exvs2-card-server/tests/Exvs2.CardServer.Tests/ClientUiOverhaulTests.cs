using System.Text;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-17 client UI overhaul] Failed matches in Match history, Network diagnostics, the Current room scoreboard
/// and the Players page views.</summary>
public class ClientUiOverhaulTests
{
    private const uint Room = 4100000001;
    private static readonly long T0 = 1_800_000_000;

    private static string Pk(uint pilot) => SeatKeys.Pilot(Room, pilot);

    private static RoomSeat Seat(int side, uint pilot, string name) =>
        new(side, false, false, "self", "Server A", name, false, "NA", 4, "wired", "stable", 1001, 0, 0, Pk(pilot), null);

    private static RoomSnapshotStore.Entry Entry(string? ended, string? reason, params RoomSeat[] seats) => new()
    {
        RoomId = Room, FirstSeen = T0, LastSeen = T0 + 60, Mode = "class", HostServer = "Server A", Seats = seats.ToList(), Ended = ended, EndReason = reason,
    };

    private static RoomSeat[] Four() => new[] { Seat(1, 1, "ALPHA"), Seat(1, 2, "BRAVO"), Seat(2, 3, "CHARLIE"), Seat(2, 4, "DELTA") };

    [Fact]
    public void Noshow_room_is_listed_as_didnt_start_with_one_plain_reason()
    {
        var f = ClientFailedMatches.Classify(Entry(null, "noshow", Four()), Pk(1), "My card", hasResult: false, null, T0 + 3600);
        Assert.NotNull(f);
        Assert.Equal(ClientFailedMatches.NotStarted, f!.Kind);
        Assert.Equal("Match didn't start: a player never joined.", f.Reason);
        Assert.Equal("Ranked", f.Mode);
        Assert.Equal(new[] { "My card", "BRAVO" }, f.Team);
        Assert.Equal(new[] { "CHARLIE", "DELTA" }, f.Opponents);
    }

    [Fact]
    public void Dropped_player_makes_a_cancelled_match_and_names_who()
    {
        var seats = Four();
        seats[2] = seats[2] with { Dropped = true, FirstDrop = true };
        var f = ClientFailedMatches.Classify(Entry("drop", null, seats), Pk(1), "My card", false, null, T0 + 3600);
        Assert.Equal(ClientFailedMatches.Cancelled, f!.Kind);
        Assert.Equal("Match cancelled: CHARLIE disconnected.", f.Reason);

        seats[2] = seats[2] with { LoadExit = "quit" };
        Assert.Equal("Match cancelled: CHARLIE quit while loading.", ClientFailedMatches.Classify(Entry("drop", null, seats), Pk(1), "Me", false, null, T0 + 3600)!.Reason);

        var hidden = Four();
        hidden[3] = hidden[3] with { Hidden = true, Name = null, Dropped = true, FirstDrop = true };
        Assert.Equal("Match cancelled: Hidden player disconnected.", ClientFailedMatches.Classify(Entry("drop", null, hidden), Pk(1), "Me", false, null, T0 + 3600)!.Reason);
    }

    [Fact]
    public void Played_rooms_rooms_with_a_result_unknown_and_recent_rooms_are_not_listed()
    {
        Assert.Null(ClientFailedMatches.Classify(Entry(null, "played", Four()), Pk(1), "Me", false, null, T0 + 3600));
        Assert.Null(ClientFailedMatches.Classify(Entry(null, "noshow", Four()), Pk(1), "Me", hasResult: true, null, T0 + 3600));
        // no end reason and nobody dropped: can't tell
        Assert.Null(ClientFailedMatches.Classify(Entry(null, null, Four()), Pk(1), "Me", false, null, T0 + 3600));
        // still going (seen a moment ago)
        Assert.Null(ClientFailedMatches.Classify(Entry(null, "noshow", Four()), Pk(1), "Me", false, null, T0 + 90));
        // the presence reply's lastRoom reason fills in when the room view had none
        Assert.Equal(ClientFailedMatches.NotStarted, ClientFailedMatches.Classify(Entry(null, null, Four()), Pk(1), "Me", false, "failed", T0 + 3600)!.Kind);
        // a seat that isn't this card's
        Assert.Null(ClientFailedMatches.Classify(Entry(null, "noshow", Four()), SeatKeys.Pilot(Room, 99), "Me", false, null, T0 + 3600));
    }

    [Fact]
    public void Snapshots_keep_the_end_reason_and_list_a_pilots_rooms()
    {
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-fail-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var t = DateTimeOffset.FromUnixTimeSeconds(T0);
            var a = new RoomSnapshotStore(dir);
            var snap = new RoomSnap(Room, "class", false, "Server A", 3, Four());
            a.Note(snap with { EndReason = "noshow" }, t);
            a.Note(snap, t.AddSeconds(20));   // a later view without the words keeps them
            var b = new RoomSnapshotStore(dir);
            var mine = b.ForPilot(1);
            Assert.Single(mine);
            Assert.Equal("noshow", mine[0].EndReason);
            Assert.Empty(b.ForPilot(77));
            Assert.Empty(b.ForPilot(0));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Failed_match_history_endpoint_is_mapped_and_page_merges_it()
    {
        var web = File.ReadAllText(Src("ClientWeb.cs"));
        Assert.Contains("ClientFailedMatches.Map(app, rt, ctx);", web);
        Assert.Contains("ClientNetDiag.Map(app, rt);", web);
        var play = Asset("cardplay.js");
        Assert.Contains("DIDN'T START", play);
        Assert.Contains("CANCELLED", play);
        var hist = Asset("history.js");
        Assert.Contains("/api/card/history/failed?", hist);
        Assert.Contains(" Only failed matches", hist);
        Assert.Contains("exvs2.history.onlyFailed", hist);
    }

    private static ClientNetDiag.Inputs Good() => new(true, true, "Server A", true, true, 38, "wired", "mapped", null, true, false, 60f);

    [Fact]
    public void Network_diagnostics_has_seven_plain_checks_in_order()
    {
        var c = ClientNetDiag.Build(Good());
        Assert.Equal(new[] { "Internet connection", "Matchmaking server", "Wired or Wi-Fi", "Other players can reach you", "IPv6", "VPN", "Game frame rate" }, c.Select(x => x.Name));
        Assert.All(c, x => Assert.Equal(ClientNetDiag.Ok, x.State));
        Assert.Equal("Reached Server A in 38 ms.", c[1].Line);
        Assert.Equal("Wired connection.", c[2].Line);
        Assert.Equal("Running at 60 FPS.", c[6].Line);
        Assert.Equal("Wired connection (vEthernet (External) bound to Ethernet).",
            ClientNetDiag.Build(Good() with { LinkDetail = "vEthernet (External) bound to Ethernet" })[2].Line);
        // one line each, no addresses
        Assert.All(c, x => { Assert.DoesNotContain("\n", x.Line); Assert.DoesNotMatch(@"\d+\.\d+\.\d+\.\d+", x.Line); });
    }

    [Fact]
    public void Network_diagnostics_flags_problems_in_plain_words()
    {
        var c = ClientNetDiag.Build(Good() with { LinkKind = "wifi", PortMapState = "failed", HasPublicIpv6 = false, VpnOn = true, Fps = 41.6f, ServerReached = false });
        Assert.Equal(ClientNetDiag.Warn, c[1].State);
        Assert.Equal(ClientNetDiag.Warn, c[2].State);
        Assert.Equal(ClientNetDiag.Warn, c[3].State);
        Assert.Contains("UPnP", c[3].Line);
        Assert.Equal(ClientNetDiag.Warn, c[4].State);
        Assert.Equal(ClientNetDiag.Warn, c[5].State);
        Assert.Equal("Running at 42 FPS. Below 60 can cause slowdowns. Close other programs or lower the graphics settings.", c[6].Line);
        var idle = ClientNetDiag.Build(Good() with { Fps = null, PortMapState = "nocabs", NetworkUp = false });
        Assert.Equal(ClientNetDiag.Warn, idle[0].State);
        Assert.Equal(ClientNetDiag.Info, idle[3].State);
        Assert.Equal(ClientNetDiag.Info, idle[6].State);
        Assert.Equal(ClientNetDiag.Warn, ClientNetDiag.Build(Good() with { ServerSet = false })[1].State);
    }

    [Fact]
    public void Public_ipv6_check_ignores_link_local_ula_and_teredo()
    {
        Assert.True(ClientNetDiag.PublicV6(System.Net.IPAddress.Parse("2600:1700::1")));
        Assert.False(ClientNetDiag.PublicV6(System.Net.IPAddress.Parse("fe80::1")));
        Assert.False(ClientNetDiag.PublicV6(System.Net.IPAddress.Parse("fd00::1")));
        Assert.False(ClientNetDiag.PublicV6(System.Net.IPAddress.Parse("2001:0:4136:e378::1")));
        Assert.False(ClientNetDiag.PublicV6(System.Net.IPAddress.Parse("192.0.2.1")));
    }

    [Fact]
    public void Network_diagnostics_tab_is_under_play_online()
    {
        var tabs = Asset("settings-tabs.js");
        Assert.Contains("[\"netdiag\", \"Network diagnostics\"]", tabs);
        Assert.Contains("netdiag: \"online\"", tabs);
        Assert.Contains("/api/op/netdiag", tabs);
        var html = Asset("settings.html");
        Assert.Contains("data-stab=\"netdiag\"", html);
        Assert.Contains("Nothing is changed on your PC or router.", html);
    }

    [Fact]
    public void Current_room_has_a_scoreboard_and_a_remembered_network_stats_switch()
    {
        var room = Asset("room.js");
        Assert.Contains("box.append(scoreboard(ordered, teams, live));", room);
        Assert.Contains(" Show network stats", room);
        Assert.Contains("exvs2.room.netStats", room);
        Assert.Contains("The score shows here when the match ends.", room);
        Assert.Contains("patchScoreboard(box, seats, live);", room);
        var css = Asset("parity.css");
        Assert.Contains(".rsb.two {", css);
        // the room stays still: no animation in the scoreboard rules
        var rsb = string.Join("\n", css.Split('\n').Where(l => l.StartsWith(".rsb")));
        Assert.DoesNotContain("animation", rsb);
        Assert.DoesNotContain("transition", rsb);
    }

    [Fact]
    public void Current_room_scoreboard_fits_the_suit_and_pilot_pictures()
    {
        // The scoreboard art box holds the suit + pilot pair, which is wider than one 64 px thumbnail. A fixed
        // 64 px (48 px on narrow screens) column with overflow hidden clipped the suit and squeezed the pilot.
        var css = Asset("parity.css");
        var seat = css.Split('\n').First(l => l.StartsWith(".rsb-seat {"));
        Assert.Contains("grid-template-columns: auto minmax(0, 1fr)", seat);
        var art = css.Split('\n').First(l => l.StartsWith(".rsb-art {"));
        Assert.DoesNotContain("overflow: hidden", art);
        Assert.DoesNotContain(" width: 64px", art);
        Assert.Contains(".rsb-art .ms-pair { min-width: 0;", css);
        Assert.Contains(".rsb-art .ms-pair-name", css);
        Assert.DoesNotContain(".rsb-art { width: 48px; }", css);
        // the suit name label is not drawn inside the art box
        Assert.Contains("showName: false", Asset("room.js"));
    }

    [Fact]
    public void Players_page_has_three_views_and_sortable_headers()
    {
        var html = Asset("players.html");
        Assert.Contains("data-plview=\"large\"", html);
        Assert.Contains("data-plview=\"medium\"", html);
        Assert.Contains("data-plview=\"compact\"", html);
        Assert.Contains("<th data-head=\"Match type\">Match type</th>", html);
        Assert.Contains("id=\"plsort\"", html);
        var css = Asset("parity.css");
        Assert.Contains(".plfit table > tbody > tr[data-inmatch=\"1\"] { opacity: .45; }", css);
        Assert.DoesNotContain("grayscale", css);
        Assert.Contains(".plfit table:is(.plmode-medium, .plmode-compact) > tbody > tr[data-inmatch=\"1\"] > td { transform: translateX(22px); }", css);
        Assert.Contains("content: attr(data-inmatch-label)", css);
        // motion only when animations are on
        Assert.Contains(":root[data-motion=full] .plfit table:is(.plmode-medium, .plmode-compact) > tbody > tr > td { transition:", css);
    }

    [Fact]
    public void New_ui_text_has_no_unannounced_feature_names()
    {
        foreach (var n in new[] { "room.js", "cardplay.js", "history.js", "parity.js", "players.html", "settings.html", "settings-tabs.js", "parity.css" })
            Assert.DoesNotContain(string.Concat("roll", "back"), Asset(n), StringComparison.OrdinalIgnoreCase);
        foreach (var n in new[] { "ClientFailedMatches.cs", "ClientNetDiag.cs" })
            Assert.DoesNotContain(string.Concat("roll", "back"), File.ReadAllText(Src(n)), StringComparison.OrdinalIgnoreCase);
    }

    private static string Asset(string name) => Encoding.UTF8.GetString(ClientWeb.Asset(name)!);

    private static string Src(string name)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !Directory.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web"))) d = d.Parent;
        return Path.Combine(d!.FullName, "src", "Exvs2.CardServer", "Web", name);
    }
}
