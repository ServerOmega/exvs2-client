using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Players page: a player's private room on a server known to be unlinked to the one in use is shown as
/// not clickable with the Open rooms "Not linked" pill and note. Linked, yours and unknown link info stay clickable.</summary>
public sealed class PlayersPrivateRoomCrossMatchTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Players_page_marks_an_unlinked_private_room_and_keeps_linked_and_unknown_clickable()
    {
        var js = Asset("parity.js");
        Assert.Contains("wantCross ? loadCrossRel()", js);                                   // the same cross-match data as Open rooms
        Assert.Contains("api(\"/api/op/crossmatch\")", js);
        var node = FindNode();
        if (node is null) return;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-plxm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string Slice(string src, string from, string to) { int a = src.IndexOf(from, StringComparison.Ordinal); int b = src.IndexOf(to, a, StringComparison.Ordinal); Assert.True(a >= 0 && b > a, from); return src[a..b]; }
            var helper = Slice(js, "// plNotLinked:begin", "// plNotLinked:end");
            var cell = Slice(js, "  const statusCell = (p, serverId", "\n  const nameCell = ");
            File.WriteAllText(Path.Combine(dir, "h.js"), HarnessHead + helper + cell + "\n" + HarnessTail);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", "").Trim();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Split('\n');
            Assert.Equal("s1: In a custom room Private: Night Owls (2/4) · Join | button", lines[0]);                  // yours
            Assert.Equal("s2: In a custom room Private: Night Owls (2/4) · Join | button", lines[1]);                  // linked
            Assert.Equal("s3: In a custom room Private: Night Owls (2/4) Not linkedNot linked to your server. Switch to C to join. | pill", lines[2]);   // unlinked
            Assert.Equal("s4: In a custom room Private: Night Owls (2/4) · Join | button", lines[3]);                  // unknown server
            Assert.Equal("none: In a custom room Private: Night Owls (2/4) · Join | button", lines[4]);                // no link info at all
            Assert.Equal("s3full: In a custom room Private: Night Owls (4/4) · full | pill", lines[5]);                // full: plain pill as before
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Open_rooms_combined_private_rows_use_the_Join_code_prompt_unless_not_linked()
    {
        var js = Asset("rooms.js");
        var node = FindNode();
        if (node is null) return;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-orxm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            int a = js.IndexOf("  const joinable =", StringComparison.Ordinal), b = js.IndexOf("  let openTimer =", a, StringComparison.Ordinal);
            int c = js.IndexOf("    body.replaceChildren(...rooms.map(x => {", b, StringComparison.Ordinal), d = js.IndexOf("    xmMark(body, rooms, xmRel);", c, StringComparison.Ordinal);
            Assert.True(a >= 0 && b > a && c > b && d > c);
            File.WriteAllText(Path.Combine(dir, "h.js"), OpenHead + js[a..b] + OpenRooms + js[c..d] + OpenTail);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", "").Trim();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Split('\n');
            Assert.Equal("0 public s1 act=Join:public note=", lines[0]);
            Assert.Equal("1 private s2 act=Join:code note=", lines[1]);                                                 // linked private: Join opens the code prompt
            Assert.Equal("2 public s3 act=Not linked note=Not linked to your server. Switch to C to join.", lines[2]);
            Assert.Equal("3 private s3 act=Not linked note=Not linked to your server. Switch to C to join.", lines[3]); // unlinked private
            Assert.Equal("4 private s3 act=Full note=", lines[4]);                                                      // full private: left as it was
            Assert.Equal("5 private s4 act=Join:code note=", lines[5]);                                                 // unknown private: Join opens the code prompt
            Assert.Equal("count=3", lines[6]);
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

    const string FakeDom = """
        class N {
          constructor(tag) { this.tag = tag; this.children = []; this.cls = new Set(); this._text = ""; this.classList = { add: c => this.cls.add(c) }; }
          setAttribute() {}
          set className(v) { String(v).split(/\s+/).filter(Boolean).forEach(c => this.cls.add(c)); }
          get textContent() { return this._text + this.children.map(c => c.textContent).join(""); }
          set textContent(v) { this._text = String(v); this.children = []; }
          wrap(c) { return typeof c === "string" ? Object.assign(new N("#t"), { _text: c }) : c; }
          append(...c) { this.children.push(...c.map(x => this.wrap(x))); }
          replaceChildren(...c) { this.children = c.map(x => this.wrap(x)); this._text = ""; }
          all() { return this.children.flatMap(c => c.all ? [c, ...c.all()] : [c]); }
          querySelector(sel) { if (sel.startsWith("[")) { const m = sel.match(/\[([^=\]]+)="([^"]*)"\]/); return this.all().find(n => n.attrs && n.attrs[m[1]] === m[2]) || null; } return this.all().find(n => sel.startsWith(".") ? n.cls.has(sel.slice(1)) : n.tag === sel) || null; }
        }
        const document = { createElementNS: (a, b) => new N(b) };
        const el = (tag, attrs, ...kids) => { const n = new N(tag); n.attrs = attrs || {}; for (const [k, v] of Object.entries(attrs || {})) { if (k === "class") n.className = v; else if (k === "text") n._text = v; }
          kids.flat().forEach(k => { if (k != null) n.append(typeof k === "string" ? Object.assign(new N("#t"), { _text: k }) : k); }); return n; };
        """;

    const string HarnessHead = FakeDom + """
        const STATE = { in_room: "In a custom room" };
        const PL_ACTIVITY = {};
        const badges = () => [];
        const seatOf = () => null;
        const roomSeats = [];
        const joinRoom = () => () => {};
        const status = { signedInCard: true };
        globalThis.window = { exvs2PrivateRoomPrompt: () => {} };
        const listed = [{ id: "s1", label: "A" }, { id: "s2", label: "B" }, { id: "s3", label: "C" }, { id: "s4", label: "D" }];
        let plCrossRel = {};
        const plLock = () => new N("svg");
        """;

    const string HarnessTail = """
        const rel = { s1: "active", s2: "linked", s3: "not-linked", s4: "unknown" };
        const player = (members) => ({ state: "in_room", room: { kind: "private" }, privateRoom: { id: 5, name: "Night Owls", members, limit: 4, open: true } });
        for (const [id, members, r] of [["s1", 2, rel], ["s2", 2, rel], ["s3", 2, rel], ["s4", 2, rel], [null, 2, {}], ["s3", 4, rel]]) {
          plCrossRel = r;
          const td = statusCell(player(members), id, null);
          const kinds = [...new Set(td.all().filter(n => n.tag === "button" || (n.cls && n.cls.has("pill"))).map(n => n.tag === "button" ? "button" : (n.cls.has("warn") ? "" : "pill")).filter(Boolean))];
          console.log((id || "none") + (members === 4 ? "full" : "") + ": " + td.textContent.replace(/\s+/g, " ").trim() + " | " + kinds.join(","));
        }
        """;

    const string OpenHead = FakeDom + """
        globalThis.window = { exvs2PrivateRoomPrompt: () => {} };
        const loadRooms = async () => {}; const loadPublic = async () => {};
        const busy = () => {}; const banner = () => {};
        const PUB_MODE = { solo: "Solo", team: "Team", mix: "Mix" }; const CLS = {};
        """;

    const string OpenRooms = """
        const rooms = [
          {server:"s1",kind:"public",members:2,limit:4,open:true,serverLabel:"A"},
          {server:"s2",kind:"private",members:1,limit:4,open:true,serverLabel:"B"},
          {server:"s3",kind:"public",members:1,limit:4,open:true,serverLabel:"C"},
          {server:"s3",kind:"private",members:1,limit:4,open:true,serverLabel:"C"},
          {server:"s3",kind:"private",members:4,limit:4,open:true,serverLabel:"C"},
          {server:"s4",kind:"private",members:1,limit:4,open:true,serverLabel:"D"},
        ];
        const rel = {s1:"active",s2:"linked",s3:"not-linked",s4:"unknown"};
        const body = new N("tbody");
        """;

    const string OpenTail = """
        xmMark(body, rooms, rel);
        body.children.forEach((tr, i) => {
          const act = tr.querySelector(".openroom-act");
          const btn = act.querySelector("button");
          const a = btn ? "Join:" + (btn.cls.has("privjoin") ? "code" : "public") : act.textContent;
          const srv = tr.querySelector('[data-label="Server"]');
          const note = srv ? srv.children.map(c => c.textContent).join("") : "";
          console.log(i, rooms[i].kind, rooms[i].server, "act=" + a, "note=" + note);
        });
        console.log("count=" + rooms.filter(x => joinable(x) && xmCounts(x, rel)).length);
        """;
}
