using System.Diagnostics;
using Exvs2.CardServer.Core.Play;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08 player list] HookLiveStats.IsFormingRoom tells whether a cab here is on the versus screen (game phase 2
/// or 3). The Players page does not limit its highlight to that. [2026-12-16] It highlights the other players in a live room
/// that includes the viewer (through the battle too) and does not highlight the viewer's own row. Those rows are yellow
/// until a cab here has reached the battle or the result screen, then blue.</summary>
public sealed class PlayerListFormingRoomTests : IDisposable
{
    private const uint Room = 77;
    private const string Cab = "TESTCAB0777";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-forming-" + Guid.NewGuid().ToString("N"));
    public PlayerListFormingRoomTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private GameFolderEntry CabWith(int phase, DateTimeOffset at, string serial = Cab)
    {
        var d = Path.Combine(_root, "cab-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, HookLiveStats.FileName),
            $"{{\"v\":1,\"ts\":{at.ToUnixTimeMilliseconds()},\"pid\":1,\"phase\":{phase},\"delay\":4,\"stalls\":0,\"maxRtt\":-1,\"serial\":\"{serial}\",\"peers\":[]}}");
        return new GameFolderEntry { Id = "x", Name = "cab", Path = d };
    }

    private static string Key(uint room, string serial) => SeatKeys.Serial(room, serial);

    [Theory]
    [InlineData(2, true)]
    [InlineData(3, true)]
    [InlineData(0, false)]    // menus or searching
    [InlineData(1, false)]
    [InlineData(4, false)]    // in battle
    [InlineData(5, false)]    // result screen
    [InlineData(7, false)]
    public void Only_the_versus_screen_phases_count_as_forming_the_room(int phase, bool forming)
    {
        var now = DateTimeOffset.UtcNow;
        var cab = CabWith(phase, now);
        Assert.Equal(forming, HookLiveStats.IsFormingRoom(Room, new[] { cab }, new[] { Key(Room, Cab) }, now));
    }

    [Fact]
    public void A_cab_that_is_not_in_this_room_or_a_stale_hook_file_is_not_forming()
    {
        var now = DateTimeOffset.UtcNow;
        var other = CabWith(2, now, "TESTCABOTHER");
        Assert.False(HookLiveStats.IsFormingRoom(Room, new[] { other }, new[] { Key(Room, Cab) }, now));
        var stale = CabWith(2, now.AddSeconds(-30));
        Assert.False(HookLiveStats.IsFormingRoom(Room, new[] { stale }, new[] { Key(Room, Cab) }, now));
        Assert.False(HookLiveStats.IsFormingRoom(Room, new[] { CabWith(2, now) }, Array.Empty<string?>(), now));   // room view without seat keys
        Assert.False(HookLiveStats.IsFormingRoom(0, new[] { CabWith(2, now) }, new[] { Key(Room, Cab) }, now));
    }

    [Theory]
    [InlineData(0, false)]    // menus or searching
    [InlineData(1, false)]
    [InlineData(2, false)]    // versus screen: still connecting
    [InlineData(3, false)]
    [InlineData(4, true)]     // in battle
    [InlineData(5, true)]     // result screen
    [InlineData(6, true)]
    [InlineData(7, true)]
    public void Battle_and_result_phases_mean_everyone_is_in_the_room(int phase, bool everyone)
    {
        var now = DateTimeOffset.UtcNow;
        var cab = CabWith(phase, now);
        Assert.Equal(everyone, HookLiveStats.IsEveryoneIn(Room, new[] { cab }, new[] { Key(Room, Cab) }, now));
    }

    [Fact]
    public void Everyone_is_in_only_when_no_local_cab_in_the_room_is_still_earlier()
    {
        var now = DateTimeOffset.UtcNow;
        var battle = CabWith(4, now, "TESTCAB0001");
        var versus = CabWith(2, now, "TESTCAB0002");
        var keys = new[] { Key(Room, "TESTCAB0001"), Key(Room, "TESTCAB0002") };
        Assert.False(HookLiveStats.IsEveryoneIn(Room, new[] { battle, versus }, keys, now));
        Assert.True(HookLiveStats.IsEveryoneIn(Room, new[] { battle }, keys, now));   // the other cab has no fresh hook file
        Assert.False(HookLiveStats.IsEveryoneIn(Room, new[] { battle, CabWith(0, now, "TESTCAB0002") }, keys, now));
        Assert.False(HookLiveStats.IsEveryoneIn(Room, new[] { CabWith(4, now.AddSeconds(-30)) }, new[] { Key(Room, Cab) }, now));
        Assert.False(HookLiveStats.IsEveryoneIn(Room, new[] { CabWith(4, now) }, Array.Empty<string?>(), now));
        Assert.False(HookLiveStats.IsEveryoneIn(0, new[] { CabWith(4, now) }, new[] { Key(Room, Cab) }, now));
        // a cab that is not in this room does not count, and does not keep the room yellow
        var other = CabWith(2, now, "TESTCABOTHER");
        Assert.True(HookLiveStats.IsEveryoneIn(Room, new[] { battle, other }, new[] { Key(Room, "TESTCAB0001") }, now));
    }

    [Fact]
    public void The_players_page_highlights_other_players_in_a_live_room_that_includes_the_viewer()
    {
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        // [2026-12-16 highlight] seats come from plHighlightSeats: a live room that includes the viewer, not every live room,
        // and not only a forming room. The viewer's own seat is left out.
        Assert.Contains("roomSeats = plHighlightSeats(r.rooms);", js);
        Assert.Contains("const plHighlightSeats = rooms => {", js);
        Assert.DoesNotContain("roomSeats = live.flatMap(others);", js);
        Assert.DoesNotContain("formingSeats", js);
        Assert.DoesNotContain("x.forming === true", js);
        // server view (one server or All servers) and "At this Client" both highlight from those seats
        // [2026-12-13] rows are keyed items ({ key, cls, title, cells }) handed to the keyed table: one per row builder
        Assert.Equal(2, js.Split("cls: rowHighlight(seat), title: rowTitle(seat)").Length - 1);
        Assert.Contains("const playerItem = (p, labels, serverLabel, serverId, showSrv = serverLabel != null) => {", js);
        Assert.Contains("const hereItem = (p, labels, seat = seatOf(p)) => {", js);
        // ping and "your room first" use the same seats (the other players, not the viewer's own row)
        Assert.Contains("const ms = p2p(seat);", js);
        Assert.Contains("plRoomFirst(rows, p => !!seatOf(p))", js);
        // yellow until everyoneIn, then blue, and red if they dropped. The name tooltip uses the same words.
        Assert.Contains("const plRowTone = seat => {", js);
        Assert.Contains("if (seat.connecting) return { cls: \"pl-connecting-row\", title: \"May be connecting to you\" };", js);
        Assert.Contains("return { cls: \"pl-matched-row\", title: \"In your room\" };", js);
        Assert.Contains("if (seat.dropped) return { cls: \"pl-dropped-row\", title: \"Disconnected from your room\" };", js);
        Assert.Contains("title: plRowTone(seat).title", js);
        Assert.Contains("const connecting = room.everyoneIn !== true;", js);
        var css = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        Assert.Contains("#pltbl tr.pl-connecting-row, #here tr.pl-connecting-row { --pl-c: var(--warn); }", css);
        Assert.Contains("#pltbl tr.pl-dropped-row, #here tr.pl-dropped-row { --pl-c: var(--bad); }", css);
        var html = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("players.html")!);
        Assert.Contains("yellow while they are connecting, blue once everyone is in the room", html);
    }

    [Fact]
    public void Highlight_choice_skips_the_viewer_and_rooms_that_do_not_include_them()
    {
        var node = FindNode();
        if (node is null) return;
        var js = System.Text.Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        int a = js.IndexOf("// plHighlightSeats:begin", StringComparison.Ordinal), b = js.IndexOf("// plHighlightSeats:end", StringComparison.Ordinal);
        int c = js.IndexOf("// plRowTone:begin", StringComparison.Ordinal), d = js.IndexOf("// plRowTone:end", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a && c > b && d > c);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-highlight-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "t.js");
            File.WriteAllText(f, js[a..b] + js[c..d] + """

                const assert = require("node:assert/strict");
                const seat = (name, extra = {}) => ({ name, ...extra });
                const room = (state, seats, everyoneIn) => ({ state, seats, everyoneIn });
                const names = rooms => plHighlightSeats(rooms).map(s => s.name).join(",");

                // This PC, operator view: the local seat is here, not you. Highlight the other player only.
                assert.equal(names([room("live", [
                  seat("Me", { here: true, you: false, profileKey: "me" }),
                  seat("Other", { profileKey: "o" }),
                ])]), "Other");

                // A dropped other player stays in the set, with dropped still set, so the red row still applies.
                const dropped = plHighlightSeats([room("live", [seat("Me", { here: true }), seat("Gone", { dropped: true })])]);
                assert.equal(dropped.length, 1);
                assert.equal(dropped[0].name, "Gone");
                assert.equal(dropped[0].dropped, true);

                // Signed-in card: you is set, so here on another local card is not "the viewer".
                // That other local player is highlighted. A second live room with no you seat is not.
                assert.equal(names([
                  room("live", [seat("Me", { you: true, here: true }), seat("Cab2", { here: true }), seat("Remote", {})]),
                  room("live", [seat("Stranger", { here: true }), seat("Pal", {})]),
                ]), "Cab2,Remote");

                // Operator view again (no you anywhere): a live room with no here/you seat is not highlighted.
                // Both local names in the viewer's room stay plain. The other room's players stay plain.
                assert.equal(names([
                  room("live", [seat("Me", { here: true }), seat("FriendOnThisPC", { here: true }), seat("Remote", {})]),
                  room("live", [seat("Stranger", {}), seat("Pal", {})]),
                ]), "Remote");

                // A finished room does not highlight, even when it includes you.
                assert.equal(names([room("finished", [seat("Me", { you: true }), seat("Old", {})])]), "");
                // CPU, hidden, and nameless seats never highlight. A hidden viewer (here, no you anywhere) still counts as in the room.
                assert.equal(names([room("live", [
                  seat(null, { here: true, hidden: true }),
                  seat("CPU", { cpu: true }),
                  seat("Hidden", { hidden: true }),
                  { name: "" },
                  { name: "Other" },
                ])]), "Other");

                assert.equal(names(null), "");
                assert.equal(names(undefined), "");
                assert.equal(names([null, { state: "live" }]), "");

                // Battle not reported (everyoneIn false, or omitted): yellow. The viewer's own row stays out. A dropped player stays red.
                const connecting = plHighlightSeats([room("live", [
                  seat("Me", { here: true }), seat("Other", {}), seat("Gone", { dropped: true }),
                ], false)]);
                assert.equal(connecting.map(s => s.name).join(","), "Other,Gone");
                assert.equal(connecting.every(s => s.connecting === true), true);
                assert.equal(plRowTone(connecting[0]).cls, "pl-connecting-row");
                assert.equal(plRowTone(connecting[0]).title, "May be connecting to you");
                assert.equal(plRowTone(connecting[1]).cls, "pl-dropped-row");
                assert.equal(plRowTone(connecting[1]).title, "Disconnected from your room");
                assert.equal(connecting[1].dropped, true);
                const omitted = plHighlightSeats([room("live", [seat("Me", { you: true }), seat("Other", {})])]);
                assert.equal(omitted[0].connecting, true);
                assert.equal(plRowTone(omitted[0]).cls, "pl-connecting-row");

                // everyoneIn (battle or result screen): blue. A dropped player in that room stays red.
                const inRoom = plHighlightSeats([room("live", [
                  seat("Me", { here: true }), seat("Other", {}), seat("Gone", { dropped: true }),
                ], true)]);
                assert.equal(inRoom.map(s => s.name).join(","), "Other,Gone");
                assert.equal(inRoom.every(s => s.connecting === false), true);
                assert.equal(plRowTone(inRoom[0]).cls, "pl-matched-row");
                assert.equal(plRowTone(inRoom[0]).title, "In your room");
                assert.equal(plRowTone(inRoom[1]).cls, "pl-dropped-row");
                assert.equal(plRowTone(null).cls, "");
                assert.equal(plRowTone(null).title, null);
                console.log("ok");
                """);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(f);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e + o);
            Assert.Contains("ok", o);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }
}
