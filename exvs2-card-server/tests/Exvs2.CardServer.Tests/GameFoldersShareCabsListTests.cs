using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Settings › Game folders (/games) and Cabs › Game folders share one list component, and folder IPs are the source of truth.</summary>
public class GameFoldersShareCabsListTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(ClientWeb.Asset(n)!);

    [Fact(Skip = "Replaced by CabsFaceliftTests: the 2026-12-13 Cabs facelift dropped the cab table and the Game folders tab")]
    public void Game_folders_and_cabs_use_the_same_cabfolders_list_markup_and_styling()
    {
        var games = Asset("games.html");
        var cabs = Asset("cabs.html");
        var css = Asset("app.css");
        var app = Asset("app.js");
        var parity = Asset("parity.js");

        foreach (var html in new[] { games, cabs })
        {
            Assert.Contains("id=\"cabfolders\"", html);
            Assert.Contains("cabfolders-wrap", html);
            Assert.Contains("<table class=\"tbl cabfolders\">", html);
            Assert.Contains("id=\"cabrows\"", html);
            Assert.Contains("Start with Play all</th>", html);
            Assert.Contains("id=\"startcabs\"", html);
            Assert.Contains("id=\"mc-linked\"", html);
            Assert.Contains("class=\"tbl linked-folders\"", html);
            Assert.DoesNotContain("class=\"tbl folderlist\"", html);
            Assert.DoesNotContain("id=\"folderrows\"", html);
        }
        Assert.DoesNotContain("min-width:1480px", css);
        Assert.Contains(".tbl.cabfolders{table-layout:fixed;width:100%;min-width:0}", css);
        Assert.Contains("#cabfolders .addfolder-row", css);
        Assert.DoesNotContain("body[data-page=cabs] #cabfolders .addfolder-row", css);
        Assert.Contains(".tbl.linked-folders{table-layout:fixed;width:100%;min-width:0}", css);
        Assert.Contains("if (typeof pages.cabs === \"function\") await pages.cabs();", app);
        Assert.Contains("pages.cabs = async", parity);
        Assert.Contains("const tbody = $(\"#cabrows\")", parity);
    }

    [Fact]
    public void Folder_ini_ips_that_disagree_with_the_running_lm_are_named_as_a_mismatch()
    {
        var root = RepoRoot();
        var src = File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer", "Web", "ClientCabIpRepair.cs"));
        Assert.Contains("still uses a folder address the game cannot bind", src);
        Assert.Contains("ClientCabIpRepair.Apply(rt)", File.ReadAllText(Path.Combine(root, "src", "Exvs2.CardServer", "Web", "ClientParity.cs")));
        var app = Asset("app.js");
        Assert.Contains("lm.mismatchLine", app);
        Assert.Contains("folder address", src);
    }

    [Fact]
    public void Shared_folder_page_initializes_without_linux_tab_and_linux_cabs_keep_their_controls()
    {
        var node = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .SelectMany(d => new[] { Path.Combine(d, "node"), Path.Combine(d, "node.exe") })
            .FirstOrDefault(File.Exists);
        if (node is null) return;
        var file = Path.Combine(Path.GetTempPath(), "exvs2-folder-init-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                app = Asset("app.js"), parity = Asset("parity.js"),
                games = Asset("games.html"), cabs = Asset("cabs.html")
            }));
            var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add(InitHarness);
            psi.ArgumentList.Add(file);
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd();
            var error = p.StandardError.ReadToEnd();
            Assert.True(p.WaitForExit(20000), "Folder initialization harness timed out");
            Assert.True(p.ExitCode == 0, error + output);
            Assert.Equal("ok\n", output.Replace("\r", ""));
        }
        finally { File.Delete(file); }
    }

    const string InitHarness = """
        const assert = require("node:assert/strict"), vm = require("node:vm");
        const assets = JSON.parse(require("node:fs").readFileSync(process.argv[1], "utf8"));
        function el(tag, attrs = {}, ...children) {
          return {
            tagName: tag.toUpperCase(), ...attrs, children, dataset: {}, listeners: {},
            classList: { add() {}, toggle() {} },
            addEventListener(type, fn) { this.listeners[type] = fn; },
            replaceChildren(...kids) { this.children = kids; this.painted = true; },
            querySelectorAll() { return []; }
          };
        }
        async function check(page, windows) {
          const nodes = new Map([...assets[page].matchAll(/\bid="([^"]+)"/g)].map(m => ["#" + m[1], el("div")]));
          const calls = [];
          const g = {
            pages: {}, status: { operatorAccess: true }, window: {}, URLSearchParams,
            location: { search: "", hash: "" }, document: { activeElement: null },
            el, $: s => nodes.get(s) || null, mountCabTabs() {}, pollVisible() {},
            emptyRow: () => el("tr"), bindFolderSettings: () => ({ wirePreview() {} }),
            bindAddFolder() {}, busy: (_, fn) => fn(), banner() {},
            api: async (path, body) => {
              calls.push({ path, body });
              if (path === "/api/op/cabs") return { windows, cabs: [], lm: { ready: true } };
              if (path === "/api/status") return {};
              if (path === "/api/lm/seats") return { seats: [] };
              if (path === "/api/op/linux/global") return { env: { EXAMPLE: "kept" }, gameMode: true, gamescope: { enabled: true, outputWidth: 1280 } };
              if (path.startsWith("/api/op/linux/runners")) return { runners: [], gameMode: { available: true }, gamescope: { available: true } };
              throw new Error("Unexpected API: " + path);
            }
          };
          g.window.exvs2SeatMap = () => {};
          g.window.exvs2HubLms = () => {};
          vm.createContext(g);
          const begin = assets.parity.indexOf("const lxEnvEditor = ");
          const end = assets.parity.indexOf("\n};", assets.parity.indexOf("pages.cabs = async")) + 3;
          assert.ok(begin >= 0 && end > begin);
          vm.runInContext(assets.parity.slice(begin, end), g);
          if (page === "games") {
            const start = assets.app.indexOf("pages.games = async");
            const stop = assets.app.indexOf("\n};", start) + 3;
            assert.ok(start >= 0 && stop > start);
            vm.runInContext(assets.app.slice(start, stop), g);
          }
          await g.pages[page]();
          await new Promise(resolve => setImmediate(resolve));
          assert.ok(nodes.get("#cabrows").painted, page + ": folder list must render");
          assert.equal(typeof nodes.get("#startcabs").listeners.click, "function", page + ": start action must be wired");
          const linux = page === "cabs" && !windows;
          assert.equal(calls.some(c => c.path === "/api/op/linux/global"), linux);
          assert.equal(calls.some(c => c.path.startsWith("/api/op/linux/runners")), linux);
          assert.ok(nodes.get("#penv").painted, "Per-cab profile editor must still initialize");
          if (linux) {
            assert.equal(nodes.get("#cabtab-btn-linux").hidden, false);
            assert.ok(nodes.get("#lx-env").painted);
            await nodes.get("#lx-refresh").listeners.click({ target: el("button") });
            assert.ok(calls.some(c => c.path === "/api/op/linux/runners?refresh=true"));
            await nodes.get("#lx-save").listeners.click({ target: el("button") });
            const saved = calls.find(c => c.path === "/api/op/linux/global" && c.body);
            assert.equal(saved.body.env.EXAMPLE, "kept");
            assert.equal(saved.body.gameMode, true);
            assert.equal(saved.body.gamescope.enabled, true);
            assert.equal(saved.body.gamescope.outputWidth, 1280);
          }
        }
        (async () => {
          for (const page of ["games", "cabs"])
            for (const windows of [true, false]) await check(page, windows);
          console.log("ok");
        })().catch(e => { console.error(e); process.exitCode = 1; });
        """;

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Hosting", "ServerHost.cs")))
            d = d.Parent;
        return d!.FullName;
    }
}
