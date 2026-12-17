using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-16] Players page: a small line under a name for the disconnect reasons Current room already knows,
/// plus an older hook or a different DLL when this Client already has that signal for its own card.</summary>
public sealed class PlayerListDisconnectNoteTests
{
    [Theory]
    [InlineData(null, false, null)]
    [InlineData("ready", false, null)]
    [InlineData("test", false, null)]
    [InlineData("missing", false, null)]
    [InlineData("gone", false, null)]
    [InlineData("old", false, "older")]
    [InlineData("other", false, "different")]
    [InlineData("ready", true, "older")]          // presence updateNeeded relay_unsupported
    [InlineData("old", true, "older")]
    [InlineData("other", true, "both")]
    public void The_note_uses_the_folder_state_and_the_relay_word_already_on_the_card(string? state, bool relay, string? word)
        => Assert.Equal(word, PlayerHookNote.Word(state, relay));

    [Fact]
    public void Classify_still_calls_an_older_exvs2_hook_old_and_a_different_dll_other()
    {
        Assert.Equal("old", SetupHookStep.Classify("Cab", true, "bb", "aa", official: true, testHook: false, running: null).State);
        Assert.Equal("old", SetupHookStep.Classify("Cab", true, "bb", "aa", official: false, testHook: false, running: null, exvs2Hook: true).State);
        Assert.Equal("other", SetupHookStep.Classify("Cab", true, "bb", "aa", official: false, testHook: false, running: null).State);
        Assert.Equal("ready", SetupHookStep.Classify("Cab", true, "aa", "aa", official: false, testHook: false, running: null).State);
    }

    [Fact]
    public async Task A_card_the_server_marked_relay_unsupported_shows_older_under_its_own_name_only()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var end = c;
        await ParityWebTests.CardIn(c, FakeCard.Make(81));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        c.Rt.Parity.ConnStatus[id] = ConnReply.NoFilters with { UpdateNeeded = TeamUpWire.ReasonRelayUnsupported };
        var here = c.Rt.Parity.HereRows().Single();
        Assert.Equal("older", here.HookNote);
        var mine = new PlayerRow(here.Name, "searching", "mix-match", "wired", "stable") { ProfileKey = here.ProfileKey };
        var other = new PlayerRow("OTHER", "searching", "mix-match", "wired", "stable") { ProfileKey = "0123456789abcdef0123456789abcdef" };
        var marked = c.Rt.Parity.WithHookNotes(new[] { mine, other });
        Assert.Equal("older", marked[0].HookNote);
        Assert.Null(marked[1].HookNote);
        var json = JsonSerializer.Serialize(PlayerListClient.Clean(new System.Text.Json.Nodes.JsonObject { ["name"] = "OTHER", ["state"] = "searching" }), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain("hookNote", json);
    }

    [Fact]
    public async Task A_dll_that_is_not_an_exvs2_hook_shows_different_under_that_cards_name()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var end = c;
        var dir = ParityFixtures.GameFolder(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        File.WriteAllBytes(Path.Combine(dir, ExeFingerprints.HookDllName), Encoding.ASCII.GetBytes("MZ some other xinput wrapper"));
        await ParityWebTests.CardIn(c, FakeCard.Make(82));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        c.Rt.Parity.CabCards["127.0.0.1"] = (id, DateTimeOffset.UtcNow);
        Assert.Equal("different", c.Rt.Parity.HereRows().Single().HookNote);
        Assert.Equal("other", SetupHookStep.StateOf(c.Rt, dir));
    }

    [Fact]
    public void The_page_puts_an_11px_line_under_the_name_on_both_player_lists()
    {
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        var css = Encoding.UTF8.GetString(ClientWeb.Asset("parity.css")!);
        Assert.Contains("appendNameNote(td, p);", js);
        Assert.Contains("class: \"pldiscnote\"", js);
        Assert.Contains(".pldiscnote { display: block; margin-top: 1px; font-size: 11px; font-weight: 500; line-height: 1.2; color: var(--bad); }", css);
        Assert.Contains("p.blockedByFilter", js);   // the filter note stays in the connection cell
        Assert.DoesNotContain("ollback", js);
        int a = js.IndexOf("const nameCell = (p, seat) => {", StringComparison.Ordinal);
        int b = js.IndexOf("const connCell", StringComparison.Ordinal);
        Assert.True(a > 0 && b > a);
        Assert.Contains("appendNameNote(td, p);", js[a..b]);
        Assert.DoesNotContain("badges(", js[a..b]);
    }

    [Fact]
    public void The_line_joins_the_room_labels_and_keeps_a_live_room_ahead_of_an_older_one()
    {
        var node = FindNode();
        if (node is null) return;
        var js = Encoding.UTF8.GetString(ClientWeb.Asset("parity.js")!);
        int a = js.IndexOf("// plNameNotes:begin", StringComparison.Ordinal);
        int b = js.IndexOf("// plNoteSeat:end", StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-plnote-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var f = Path.Combine(dir, "t.js");
            File.WriteAllText(f, js[a..(b + "// plNoteSeat:end".Length)] + """

                const out = [];
                const say = (seat, hook) => { const n = plNameNote(seat, hook); out.push(n ? n.text + "|" + (n.title || "") : "-"); };
                say(null, null);
                say({ name: "ANN", portIssue: { pill: "Port not opened", tip: "The Client couldn't open your game port automatically, and other players couldn't connect to you." }, noIpv6: true }, null);
                say({ name: "ANN", dropped: true }, null);
                say({ name: "ANN", dropped: true, noIpv6: true, issue: { pill: "Couldn't connect", tip: "Other players never got any data from this player." } }, null);
                say({ name: "ANN", hidden: true, noIpv6: true }, null);
                say({ cpu: true, name: "CPU", dropped: true }, null);
                say(null, "older");
                say(null, "different");
                say(null, "both");
                say({ name: "ANN", issue: { pill: "Older hook", tip: "This player's hook is older than the room needs." } }, "older");
                say({ name: "ANN", issue: { pill: "Older hook", tip: "This player's hook is older than the room needs." } }, "different");
                say({ name: "ANN", portIssue: { pill: "Port changed", tip: "Your router changed your game port, and other players couldn't connect to you." } }, "different");
                const live = { state: "live", seats: [{ name: "ANN", profileKey: "aa", you: true, portIssue: { pill: "Port not opened", tip: "tip" } }, { name: "BEN", profileKey: "bb" }, { name: "HID", hidden: true, noIpv6: true }] };
                const old = { state: "finished", seats: [{ name: "BEN", profileKey: "bb", noIpv6: true }, { name: "CYC", issue: { pill: "Lost connection", tip: "heard then lost" } }] };
                const idx = plNoteSeatIndex([old, live]);
                const line = p => { const n = plNameNote(plNoteSeat(idx, p), p.hookNote); return n ? n.text : ""; };
                const show = p => { const t = line(p); out.push(t || "-"); };
                show({ name: "ANN", profileKey: "aa" });
                show({ name: "BEN", profileKey: "bb" });
                show({ name: "CYC" });
                show({ name: "HID" });
                show({ name: "ANN", profileKey: "aa", hookNote: "different" });
                const pastOnly = plNoteSeatIndex([old]);
                out.push(plNameNote(plNoteSeat(pastOnly, { name: "BEN", profileKey: "bb" }), null).text);
                say({ name: "ANN", loadExit: { kind: "quit", pill: "Quit loading", tip: "Detected: quit tip" } }, null);
                say({ name: "ANN", dropped: true, loadExit: { kind: "killed", pill: "Process ended", tip: "Detected: ended tip" } }, null);
                say({ name: "ANN", loadExit: { kind: "closed", pill: "Stopped loading", tip: "Detected: stopped tip" } }, "older");
                console.log(out.join("\n"));
                """);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(f);
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal("-", lines[0]);
            Assert.StartsWith("Port not opened · No IPv6|", lines[1]);
            Assert.Contains("No IPv6", lines[1]);
            Assert.Equal("Disconnected|Disconnected or failed to load, so the match ended early.", lines[2]);
            Assert.Equal("Couldn't connect · No IPv6|Other players never got any data from this player. This player's PC has no IPv6", lines[3]);
            Assert.Equal("-", lines[4]);
            Assert.Equal("-", lines[5]);
            Assert.StartsWith("Older hook|", lines[6]);
            Assert.Equal("Different hook|A different XINPUT9_1_0.dll is here, so online play is blocked.", lines[7]);
            Assert.Equal("Older hook · Different hook|This player's hook is older than the room needs. A different XINPUT9_1_0.dll is here, so online play is blocked.", lines[8]);
            Assert.Equal("Older hook|This player's hook is older than the room needs.", lines[9]);
            Assert.StartsWith("Older hook · Different hook|", lines[10]);
            Assert.Equal("Port changed · Different hook|Your router changed your game port, and other players couldn't connect to you. A different XINPUT9_1_0.dll is here, so online play is blocked.", lines[11]);
            Assert.Equal("Port not opened", lines[12]);   // your own seat, live
            Assert.Equal("-", lines[13]);                  // live seat with no reason hides the finished room's No IPv6
            Assert.Equal("Lost connection", lines[14]);
            Assert.Equal("-", lines[15]);
            Assert.Equal("Port not opened · Different hook", lines[16]);
            Assert.Equal("No IPv6", lines[17]);
            Assert.Equal("Quit loading|Detected: quit tip", lines[18]);
            Assert.Equal("Process ended|Detected: ended tip", lines[19]);   // not also "Disconnected"
            Assert.Equal("Stopped loading · Older hook|Detected: stopped tip This player's hook is older than the room needs.", lines[20]);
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
