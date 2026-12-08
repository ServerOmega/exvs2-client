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
        Assert.Contains("if (!act || !act.querySelector(\"button\")) return;", js);   // Full / Opens later rows are left as they are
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
}
