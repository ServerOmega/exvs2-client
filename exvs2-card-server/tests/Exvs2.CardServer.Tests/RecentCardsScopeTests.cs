using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-23] The My card Recent list is scoped to this Client install (data/install.id via /api/status),
/// so two Clients at 127.0.0.1 do not share it. The old unscoped key is migrated only for cards or folders
/// this Client actually has. Access codes and chip ids are never stored.
/// </summary>
public class RecentCardsScopeTests
{
    static string Text(string f) => Encoding.UTF8.GetString(ClientWeb.Asset(f)!);

    [Fact]
    public void Install_id_is_stable_per_data_folder_and_is_not_derived_from_a_secret()
    {
        var a = Path.Combine(Path.GetTempPath(), "exvs2-install-" + Guid.NewGuid().ToString("N"));
        var b = Path.Combine(Path.GetTempPath(), "exvs2-install-" + Guid.NewGuid().ToString("N"));
        try
        {
            var first = ClientInstallId.LoadOrCreate(a);
            Assert.True(ClientInstallId.Valid(first));
            Assert.Equal(first, ClientInstallId.LoadOrCreate(a));
            Assert.Equal(first, File.ReadAllText(Path.Combine(a, ClientInstallId.FileName)).Trim());

            File.WriteAllText(Path.Combine(a, "tag.secret"), "fake-secret-do-not-use-as-id");
            Assert.Equal(first, ClientInstallId.LoadOrCreate(a));
            Assert.NotEqual("fake-secret-do-not-use-as-id", first);

            var other = ClientInstallId.LoadOrCreate(b);
            Assert.True(ClientInstallId.Valid(other));
            Assert.NotEqual(first, other);

            // An invalid leftover is replaced, not used as the id (and not taken from a secret).
            var bad = Path.Combine(Path.GetTempPath(), "exvs2-install-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(bad);
            File.WriteAllText(Path.Combine(bad, ClientInstallId.FileName), "not a valid id\n");
            var replaced = ClientInstallId.LoadOrCreate(bad);
            Assert.True(ClientInstallId.Valid(replaced));
            Assert.Equal(replaced, File.ReadAllText(Path.Combine(bad, ClientInstallId.FileName)).Trim());
            try { Directory.Delete(bad, true); } catch { }
        }
        finally
        {
            try { Directory.Delete(a, true); } catch { }
            try { Directory.Delete(b, true); } catch { }
        }

        Assert.False(ClientInstallId.Valid(null));
        Assert.False(ClientInstallId.Valid(""));
        Assert.False(ClientInstallId.Valid("short"));
        Assert.False(ClientInstallId.Valid(new string('g', 32))); // not hex
        Assert.False(ClientInstallId.Valid("../" + new string('a', 28)));
    }

    [Fact]
    public async Task Status_returns_the_same_install_id_as_the_data_folder()
    {
        await using var c = await TestClient.Start();
        var st = await c.Get("api/status");
        var id = st["installId"]!.GetValue<string>();
        Assert.True(ClientInstallId.Valid(id));
        Assert.Equal(c.Rt.InstallId, id);
        Assert.Equal(id, File.ReadAllText(Path.Combine(c.Data, ClientInstallId.FileName)).Trim());

        await using var d = await TestClient.Start();
        var other = (await d.Get("api/status"))["installId"]!.GetValue<string>();
        Assert.NotEqual(id, other);
    }

    [Fact]
    public void App_js_scopes_recent_cards_and_never_stores_codes()
    {
        var js = Text("app.js");
        Assert.Contains("const RECENT_CARDS = \"exvs2-recent-cards\";", js);
        Assert.Contains("function recentCardsKey(id) { return id ? RECENT_CARDS + \":\" + id : \"\"; }", js);
        Assert.Contains("status.installId", js);
        Assert.Contains("migrateRecents", js);
        Assert.Contains("recentOnThisClient", js);
        Assert.Contains("if (!entry || entry.accessCode || entry.chipId) return", js);
        Assert.Contains("!x.accessCode && !x.chipId && !x.access && !x.chip", js);
        Assert.Contains("writeRecentsKey(key, keep)", js);
        Assert.DoesNotContain("localStorage.setItem(RECENT_CARDS, JSON.stringify(cur.slice(0, 8).concat", js);
        // writes go to the scoped key, not the leftover unscoped one
        Assert.DoesNotContain("localStorage.setItem(RECENT_CARDS,", js);
        Assert.Contains("localStorage.setItem(key, JSON.stringify((list || []).slice(0, 8)))", js);
    }

    [Fact]
    public void Recent_cards_scope_migrate_and_hide_in_the_browser()
    {
        if (FindNode() is null) return;
        var js = Text("app.js");
        var start = js.IndexOf("const RECENT_CARDS = \"exvs2-recent-cards\";", StringComparison.Ordinal);
        var end = js.IndexOf("function renderAccount()", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "recent-cards helpers should sit just before renderAccount");
        var fns = js[start..end];
        Assert.DoesNotContain("accessCode:", fns.Replace("entry.accessCode", "").Replace("x.accessCode", "").Replace("!x.accessCode", ""));

        var outp = RunNode(Harness, fns);
        Assert.Equal("ok\n", outp);
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    static string RunNode(string harness, string fns)
    {
        var node = FindNode()!;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-recents-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "h.js"), harness);
            File.WriteAllText(Path.Combine(dir, "fns.js"), fns);
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add(Path.Combine(dir, "h.js"));
            psi.ArgumentList.Add(Path.Combine(dir, "fns.js"));
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEnd(); var e = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000));
            Assert.True(p.ExitCode == 0, e + o);
            return o.Replace("\r", "");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    const string Harness = """
        const vm = require("vm"), fs = require("fs");
        const store = new Map();
        const g = {
          status: { installId: "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", local: true },
          localStorage: {
            getItem: k => store.has(k) ? store.get(k) : null,
            setItem: (k, v) => store.set(k, String(v)),
            removeItem: k => store.delete(k),
          },
        };
        g.window = g;
        vm.runInContext(fs.readFileSync(process.argv[2], "utf8"), vm.createContext(g));
        const sayla = { name: "Sayla", masked: "•••• 4321", folder: "cab3-b", folderName: "Cab 3 (B)", at: 1 };
        const mine = { name: "Test", masked: "•••• 9999", folder: "cab1", folderName: "Cab 1", at: 2 };
        const choicesMine = { cabs: [{ folderId: "cab1", folderName: "Cab 1", name: "Test", masked: "•••• 9999" }], saved: [] };
        const choicesEmpty = { cabs: [], saved: [] };
        function fail(m) { console.error(m); process.exit(1); }
        function eq(a, b, m) { const A = JSON.stringify(a), B = JSON.stringify(b); if (A !== B) fail((m || "eq") + ": " + A + " !== " + B); }
        function names(list) { return list.map(x => x.name); }

        // A successful sign-in on this install writes only the scoped key, never the unscoped one, and drops codes.
        g.rememberRecent({ name: "Test", masked: "•••• 9999", folder: "cab1", folderName: "Cab 1", accessCode: "should-not-store", chipId: "nope" });
        eq(store.get("exvs2-recent-cards"), undefined, "no write when entry has a code");
        g.rememberRecent({ name: "Test", masked: "•••• 9999", folder: "cab1", folderName: "Cab 1" });
        const keyA = "exvs2-recent-cards:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        if (!store.has(keyA)) fail("scoped key missing");
        if (store.has("exvs2-recent-cards")) fail("unscoped key must not be written");
        const saved = JSON.parse(store.get(keyA));
        eq(saved.length, 1, "one recent");
        if (saved[0].accessCode || saved[0].chipId || saved[0].access || saved[0].chip) fail("secret stored");
        eq(saved[0].name, "Test", "name");
        eq(saved[0].masked, "•••• 9999", "masked");

        // A second install at the same origin has its own list.
        g.status.installId = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        eq(names(g.loadRecents(choicesEmpty)), [], "other install starts empty");
        g.rememberRecent({ name: "Other", masked: "•••• 1111", folder: "cabX", folderName: "Cab X" });
        const keyB = "exvs2-recent-cards:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        eq(JSON.parse(store.get(keyB))[0].name, "Other", "second install key");
        eq(JSON.parse(store.get(keyA))[0].name, "Test", "first install unchanged");

        // Clean install, local, known empty catalog: leftover unscoped Sayla is not migrated and is hidden.
        store.set("exvs2-recent-cards", JSON.stringify([sayla, mine]));
        g.status.installId = "cccccccccccccccccccccccccccccccc";
        g.status.local = true;
        eq(names(g.loadRecents(choicesEmpty)), [], "clean install hides and does not migrate unmatched");
        if (store.has("exvs2-recent-cards:cccccccccccccccccccccccccccccccc") && JSON.parse(store.get("exvs2-recent-cards:cccccccccccccccccccccccccccccccc")).length)
          fail("clean install must not copy the unscoped list");
        eq(store.get("exvs2-recent-cards-migrated:cccccccccccccccccccccccccccccccc"), "1", "migrated flag on empty catalog");
        // A later catalog match must not pull Sayla after the one-time migration.
        eq(names(g.loadRecents(choicesMine)), [], "no late migration");

        // The install that actually has Test migrates only that entry, not Sayla.
        g.status.installId = "dddddddddddddddddddddddddddddddd";
        const got = g.loadRecents(choicesMine);
        eq(names(got), ["Test"], "migrate only matching card");
        eq(got[0].masked, "•••• 9999", "migrated mask");
        const stored = JSON.parse(store.get("exvs2-recent-cards:dddddddddddddddddddddddddddddddd"));
        if (stored.some(x => x.name === "Sayla" || (x.masked && x.masked.endsWith("4321")))) fail("Sayla migrated");

        // Hide a scoped leftover whose card and folder are gone; keep last-4 or folder matches.
        store.set("exvs2-recent-cards:dddddddddddddddddddddddddddddddd", JSON.stringify([
          sayla, mine, { name: "Folder only", masked: "•••• 0000", folder: "cab1", folderName: "Cab 1", at: 3 }
        ]));
        const shown = g.loadRecents(choicesMine);
        eq(names(shown).sort(), ["Folder only", "Test"], "hide missing card/folder");

        // Local fetch failed (choices null): do not wipe the scoped list.
        eq(names(g.loadRecents(null)).sort(), ["Folder only", "Sayla", "Test"], "no hide when catalog unknown");

        // Remote browser: no catalog, still shows this install's scoped recents (not unscoped leftovers).
        g.status.local = false;
        eq(names(g.loadRecents(choicesEmpty)).sort(), ["Folder only", "Sayla", "Test"], "remote does not hide");

        console.log("ok");
        """;
}
