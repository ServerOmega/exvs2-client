using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Open rooms: a room on a server that isn't linked to the one in use shows "Not linked" and a one-line note
/// instead of a Join that fails. Unknown link info (older master, no master) leaves the Join button alone.</summary>
public sealed class CrossMatchRoomsNoticeTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact]
    public void Open_rooms_asks_how_the_servers_relate_and_only_marks_rooms_that_are_not_linked()
    {
        var js = Asset("rooms.js");
        Assert.Contains("api(\"/api/op/crossmatch\")", js);
        Assert.Contains("if (rel[x.server] !== \"not-linked\") return;", js);        // active, linked and unknown rooms keep their Join button
        Assert.Contains("if (!act || !joinable(x)) return;", js);                       // Full / Opens later rows are left as they are
        Assert.Contains("catch { return {}; }", js);                                  // a failed lookup shows nothing
        Assert.Contains("Not linked to your server. Switch to ${x.serverLabel} to join.", js);
        Assert.Contains("xmMark(body, rooms, xmRel);", js);
    }

    [Fact]
    public void The_open_rooms_tab_count_leaves_out_rooms_marked_not_linked_but_keeps_unknown_ones()
    {
        var js = Asset("rooms.js");
        Assert.Contains("rooms.filter(x => joinable(x) && xmCounts(x, xmRel)).length", js);
        var node = FindNode();
        if (node is null) return;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-xmcount-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // pull the real count helpers out of rooms.js and run them on sample rooms
            string Slice(string from, string to) { int a = js.IndexOf(from, StringComparison.Ordinal); int b = js.IndexOf(to, a, StringComparison.Ordinal); return js[a..b]; }
            var helpers = Slice("const joinable =", "const openRank =") + Slice("const xmCounts =", "let openTimer =");
            File.WriteAllText(Path.Combine(dir, "h.js"), helpers + Harness);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", "").Trim();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Split('\n');
            // 6 rooms: yours, linked, unknown, not linked (open), not linked (full), yours but full -> 3 count
            Assert.Equal("count=3", lines[0]);
            Assert.Equal("none=0", lines[1]);     // nothing to count: the badge stays hidden
            Assert.Equal("unknown=3", lines[2]);  // no link info at all: every open room still counts
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_private_room_on_an_unlinked_server_shows_not_linked_instead_of_asking_for_its_code_and_is_not_counted()
    {
        var js = Asset("rooms.js");
        var node = FindNode();
        if (node is null) return;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-xmpriv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // pull the real row-marking and count helpers out of rooms.js and run them on sample rows in a tiny fake page
            int a = js.IndexOf("  const joinable =", StringComparison.Ordinal), b = js.IndexOf("  let openTimer =", a, StringComparison.Ordinal);
            File.WriteAllText(Path.Combine(dir, "h.js"), js[a..b] + PrivateHarness);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", "").Trim();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Split('\n');
            Assert.Equal("0 public s1 act=Join note=", lines[0]);
            Assert.Equal("1 private s2 act=Code needed note=", lines[1]);                       // linked: keeps the code prompt
            Assert.Equal("2 public s3 act=Not linked note=Not linked to your server. Switch to C to join.", lines[2]);
            Assert.Equal("3 private s3 act=Not linked note=Not linked to your server. Switch to C to join.", lines[3]);   // unlinked private
            Assert.Equal("4 private s3 act=Code needed note=", lines[4]);                       // full private: left as it was
            Assert.Equal("5 private s4 act=Code needed note=", lines[5]);                       // unknown: keeps the code prompt
            Assert.Equal("count=3", lines[6]);                                                  // yours, linked private, unknown private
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

    const string Harness = """
        const rooms = [
          {server:"s1",members:2,limit:4,open:true},
          {server:"s2",members:1,limit:4,open:true},
          {server:"s4",members:1,limit:4,open:true},
          {server:"s3",members:3,limit:4,open:true},
          {server:"s3",members:4,limit:4,open:true},
          {server:"s1",members:4,limit:4,open:true},
        ];
        const count = (list, rel) => list.filter(x => joinable(x) && xmCounts(x, rel)).length;
        console.log("count=" + count(rooms, {s1:"active",s2:"linked",s3:"not-linked",s4:"unknown"}));
        console.log("none=" + count(rooms.filter(x => x.server === "s3"), {s3:"not-linked"}));
        console.log("unknown=" + count(rooms.filter(x => x.server !== "s3"), {}));
        """;

    const string PrivateHarness = """
        class N {
          constructor(tag) { this.tag = tag; this.children = []; this.cls = new Set(); this._text = ""; this.classList = { add: c => this.cls.add(c) }; }
          set className(v) { String(v).split(/\s+/).filter(Boolean).forEach(c => this.cls.add(c)); }
          get textContent() { return this._text + this.children.map(c => c.textContent).join(""); }
          set textContent(v) { this._text = String(v); this.children = []; }
          append(...c) { this.children.push(...c); }
          replaceChildren(...c) { this.children = [...c]; this._text = ""; }
          all() { return this.children.flatMap(c => [c, ...c.all()]); }
          querySelector(sel) { if (sel.startsWith("[")) return this.all().find(n => n.srv) || null; return this.all().find(n => sel.startsWith(".") ? n.cls.has(sel.slice(1)) : n.tag === sel) || null; }
        }
        const el = (tag, attrs, ...kids) => { const n = new N(tag); for (const [k, v] of Object.entries(attrs || {})) { if (k === "class") n.className = v; else if (k === "text") n._text = v; }
          kids.flat().forEach(k => { if (k != null) n.append(typeof k === "string" ? Object.assign(new N("#t"), { _text: k }) : k); }); return n; };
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
        rooms.forEach(x => {
          const priv = x.kind === "private", full = x.limit && x.members >= x.limit;
          const act = el("td", { class: "openroom-act" }, priv ? el("span", { class: "pill", text: "Code needed" }) : full ? el("span", { class: "pill", text: "Full" }) : el("button", {}, "Join"));
          const srv = el("td", {}); srv.srv = true;
          body.append(el("tr", {}, srv, act));
        });
        xmMark(body, rooms, rel);
        body.children.forEach((tr, i) => console.log(i, rooms[i].kind, rooms[i].server, "act=" + tr.querySelector(".openroom-act").textContent, "note=" + tr.children[0].textContent));
        console.log("count=" + rooms.filter(x => joinable(x) && xmCounts(x, rel)).length);
        """;
}
