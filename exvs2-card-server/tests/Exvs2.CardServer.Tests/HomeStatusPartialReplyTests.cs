using System.Diagnostics;
using System.Text;
using Exvs2.CardServer.Web;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Home: the status cards (Versions, the lights, the LM seats) must still draw when the status answer
/// has no LM or matchmaking part, instead of stopping the page with a red "Cannot read properties of undefined" toast.</summary>
public sealed class HomeStatusPartialReplyTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Append("/usr/bin").Append("/usr/local/bin"))
            foreach (var n in new[] { "node", "node.exe" })
                if (File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    static string Slice(string src, string from, string to)
    {
        int a = src.IndexOf(from, StringComparison.Ordinal), b = src.IndexOf(to, a + from.Length, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a, from);
        return src[a..b];
    }

    [Fact]
    public void Status_cards_draw_when_the_status_answer_has_no_lm_or_matchmaking_part()
    {
        var node = FindNode();
        if (node is null) return;   // no Node on this machine
        var app = Asset("app.js");
        var helpers = Slice(app, "const $ = (s, r = document)", "// The server's error JSON")
            + Slice(app, "function drawKeyChanged(", "\n") + "\n"
            + Slice(app, "function lmModeTitle(", "\nfunction lmLiveStatusText");
        var cards = Slice(app, "function drawStatusCards(s) {", "\nfunction bindStatusOperator()");
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-homestatus-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), FakeDom + helpers + cards + Tail);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd().Replace("\r", "").Trim();
            var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e);
            var lines = o.Split('\n');
            Assert.Equal("partial: ok", lines[0]);
            Assert.Equal("partial versions: This Client | 0.1.0 || Game | — (set by the operator) || Matchmaking server | —", lines[1]);
            Assert.Equal("full: ok", lines[2]);
            Assert.Contains("Matchmaking server · Home server | v1.2", lines[3]);
            Assert.Equal("full seats: No cabs on the LM yet.", lines[4]);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    const string FakeDom = """
        class Node {
          constructor(tag) { this.tag = tag; this.children = []; this.attrs = {}; this._text = ""; this.hidden = false; this.dataset = {}; this.className = ""; }
          setAttribute(k, v) { this.attrs[k] = v; }
          get textContent() { return this._text + this.children.map(c => c.textContent).join(""); }
          set textContent(v) { this._text = String(v); this.children = []; }
          wrap(c) { return typeof c === "string" ? Object.assign(new Node("#t"), { _text: c }) : c; }
          append(...c) { this.children.push(...c.map(x => this.wrap(x))); }
          replaceChildren(...c) { this.children = c.map(x => this.wrap(x)); this._text = ""; }
        }
        const byId = {};
        for (const id of ["versions", "lights", "lmmode-line", "lmnotice", "lmmsg", "seats", "oplogin"]) byId[id] = Object.assign(new Node("div"), { id });
        const document = { querySelector: s => s.startsWith("#") ? (byId[s.slice(1)] || null) : null, querySelectorAll: () => [],
          createElement: t => new Node(t), createTextNode: t => Object.assign(new Node("#t"), { _text: t }) };
        const rows = n => n.children.map(tr => tr.children.map(td => td.textContent).join(" | ")).join(" || ");
        """;

    const string Tail = """
        const run = (name, s) => { try { drawStatusCards(s); console.log(name + ": ok"); } catch (e) { console.log(name + ": threw " + e.message); } };
        // a status answer like a partial or older reply: no lm, no matchmaking
        run("partial", { name: "EXVS2 Client", operatorAccess: true, version: "0.1.0" });
        console.log("partial versions: " + rows(byId.versions));
        for (const n of Object.values(byId)) delete n.__drawKey;
        run("full", { version: "0.1.0", lm: { state: "running", mode: "local", seats: [] }, matchmaking: { label: "Home server", state: "online", version: "v1.2" } });
        console.log("full versions: " + rows(byId.versions));
        console.log("full seats: " + byId.seats.textContent);
        """;
}
