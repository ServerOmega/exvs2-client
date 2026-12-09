using System.Diagnostics;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Friends intro wording: unknown or true auto-create capabilities keep the old combined sentence
/// (which has a locale key in all five tables); only an explicit autoCreateTagTeam=false says teams are managed separately.</summary>
public class FriendsIntroWordingTests
{
    [Fact]
    public async Task Friends_intro_keeps_old_wording_unless_server_says_no_auto_team()
    {
        var node = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .SelectMany(d => new[] { Path.Combine(d, "node"), Path.Combine(d, "node.exe") })
            .FirstOrDefault(File.Exists);
        if (node is null) return;
        var root = RepoRoot();
        var social = Path.Combine(root, "src", "Exvs2.CardServer", "Web", "wwwroot", "social.js");
        var i18n = Path.Combine(root, "src", "Exvs2.CardServer", "Web", "wwwroot", "i18n");
        var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        psi.ArgumentList.Add("-e");
        psi.ArgumentList.Add(Harness);
        psi.ArgumentList.Add(social);
        psi.ArgumentList.Add(i18n);
        using var p = Process.Start(psi)!;
        var outputTask = p.StandardOutput.ReadToEndAsync();
        var errorTask = p.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            p.Kill(true);
            Assert.Fail("Friends intro harness timed out");
        }
        var output = await outputTask;
        var error = await errorTask;
        Assert.True(p.ExitCode == 0, error + output);
        Assert.Equal("ok\n", output.Replace("\r", ""));
    }

    const string Harness = """
        const assert = require("node:assert/strict");
        // Runs the real social.js in a stubbed DOM and returns the Friends intro text for given capabilities.
        const fs = require("node:fs"), vm = require("node:vm");
        const social = fs.readFileSync(process.argv[1], "utf8");
        function makeEl(tag) {
          const e = {
            tagName: String(tag).toUpperCase(), children: [], dataset: {}, attrs: {}, style: {}, hidden: false,
            classList: { add() {}, remove() {}, toggle() {}, contains() { return false; } },
            setAttribute(k, v) { this.attrs[k] = v; }, getAttribute(k) { return this.attrs[k] ?? null; }, hasAttribute(k) { return k in this.attrs; },
            removeAttribute(k) { delete this.attrs[k]; },
            addEventListener() {}, removeEventListener() {}, append(...k) { this.children.push(...k.filter(x => x != null)); },
            prepend(...k) { this.children.unshift(...k.filter(x => x != null)); },
            replaceChildren(...k) { this.children = k.flat().filter(x => x != null); },
            querySelector() { return null; }, querySelectorAll() { return []; }, closest() { return null; },
            scrollIntoView() {}, focus() {}, remove() {}, contains() { return false; }, insertBefore(k) { this.children.push(k); },
          };
          return e;
        }
        function el(tag, attrs = {}, ...kids) {
          const e = makeEl(tag);
          for (const [k, v] of Object.entries(attrs || {})) {
            if (k === "text") e.textContent = v;
            else if (k.startsWith("on") && typeof v === "function") e["_" + k] = v;
            else if (k === "hidden") e.hidden = !!v;
            else if (k === "dataset") Object.assign(e.dataset, v);
            else e.attrs[k] = v;
          }
          e.children.push(...kids.flat(Infinity).filter(x => x != null && x !== false));
          return e;
        }
        const put = (node, ...kids) => node.replaceChildren(...kids.flat(Infinity).filter(k => k != null && k !== false));
        async function run(caps, hasCapsField = true) {
          const nodes = { "#friends-root": makeEl("div") };
          const body = makeEl("body"); body.dataset.page = "friends";
          const doc = { body, documentElement: makeEl("html"), activeElement: null,
            getElementById: id => nodes["#" + id] || (nodes["#" + id] = makeEl("div")),
            querySelector: s => nodes[s] || null, querySelectorAll: () => [], createElement: t => makeEl(t),
            addEventListener() {}, createTextNode: t => ({ textContent: t }) };
          const d = { enabled: true, configured: true, down: false, me: { friendId: 1, name: "Me", ngCount: 0 },
            page: { items: [], counts: { friends: 0, incoming: 0, outgoing: 0, blocked: 0 }, totalPages: 1 } };
          if (hasCapsField) d.capabilities = caps;
          const calls = [];
          const g = {
            document: doc, el, URLSearchParams, console,
            location: { search: "", hash: "", href: "/friends", pathname: "/friends", replace() {} },
            history: { replaceState() {} },
            addEventListener() {}, navigator: {},
            api: async path => { calls.push(path); if (path.startsWith("/api/card/friends?")) return d; if (path === "/api/card/teams") return { teams: [] }; return {}; },
            banner() {}, busy: (_, fn) => fn(), $: s => nodes[s] || (nodes[s] = makeEl("div")),
          };
          g.window = g; g.globalThis = g;
          g.exvs2Oe = { put, iconBtn: () => makeEl("button"), svg: () => makeEl("svg"), ICON: {} };
          vm.createContext(g);
          vm.runInContext(social, g);
          for (let i = 0; i < 20; i++) await new Promise(r => setImmediate(r));
          const sec = nodes["#friends-root"];
          const find = (n, cls) => { if (!n || typeof n !== "object") return null; if (n.attrs && String(n.attrs.class).split(" ").includes(cls)) return n; for (const k of n.children || []) { const r = find(k, cls); if (r) return r; } return null; };
          const intro = find(sec, "ft-intro");
          return intro ? intro.textContent : "(no intro)";
        }
        (async () => {
          const out = {
            missingField: await run(undefined, false),
            nullCaps: await run(null),
            unknownAuto: await run({ sharedAuthority: true }),
            autoTrue: await run({ sharedAuthority: false, autoCreateTagTeam: true }),
            autoFalse: await run({ sharedAuthority: true, autoCreateTagTeam: false }),
          };
          const OLD = "Friend requests you send from the results screen (hold Start \u2192 Friend Request) show up here. When both players ask, or one accepts here, you become friends and an online tag team is made for you. Players you block cannot send you requests and are kept out of your partner-recruit matches.";
          const SEPARATE = "Friend requests you send from the results screen (hold Start \u2192 Friend Request) show up here. When both players ask, or one accepts here, you become friends. Manage online tag teams separately in Teams. Players you block cannot send you requests and are kept out of your partner-recruit matches.";
          // Unknown capabilities (older server, 404, outage, or a reply without autoCreateTagTeam) and a confirmed true keep the old wording.
          assert.equal(out.missingField, OLD, "capabilities field missing");
          assert.equal(out.nullCaps, OLD, "capabilities null");
          assert.equal(out.unknownAuto, OLD, "autoCreateTagTeam missing");
          assert.equal(out.autoTrue, OLD, "autoCreateTagTeam true");
          // Only an explicit false says tag teams are managed separately.
          assert.equal(out.autoFalse, SEPARATE, "autoCreateTagTeam false");
          const i18n = process.argv[2];
          for (const loc of ["en", "ja", "ko", "zh-Hans", "zh-Hant"]) {
            const tbl = JSON.parse(fs.readFileSync(require("node:path").join(i18n, loc + ".json"), "utf8"));
            assert.equal(tbl["social.friend_requests_you_send_from"], loc === "en" ? OLD : tbl["social.friend_requests_you_send_from"], loc);
            assert.ok(tbl["social.friend_requests_you_send_from"], loc + ": old combined intro key must exist");
          }
          const en = JSON.parse(fs.readFileSync(require("node:path").join(i18n, "en.json"), "utf8"));
          assert.equal(en["social.friend_requests_you_send_from"], OLD, "English table must hold the old combined intro exactly");
          // The page translates sentence by sentence, so every sentence of the separate-teams wording and the routing error
          // needs its own key in all five tables (an untranslated sentence would show up in English).
          const sentences = SEPARATE.split(/(?<=[.!?\u2026:])\s+(?=[A-Z(\u201c"])/).concat(
            ["Shared friends are not set up on this server, so nothing was changed. Ask the operator to check its friends configuration."]);
          for (const sentence of sentences) {
            const keys = Object.keys(en).filter(k => en[k] === sentence);
            assert.equal(keys.length >= 1, true, "English table has no key for: " + sentence);
            for (const loc of ["ja", "ko", "zh-Hans", "zh-Hant"]) {
              const tbl = JSON.parse(fs.readFileSync(require("node:path").join(i18n, loc + ".json"), "utf8"));
              assert.ok(tbl[keys[0]] && tbl[keys[0]] !== sentence, loc + " is missing a translation for " + keys[0]);
            }
          }
          console.log("ok");
        })().catch(e => { console.error(e && e.stack || e); process.exitCode = 1; });
        """;

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Hosting", "ServerHost.cs")))
            d = d.Parent;
        return d!.FullName;
    }
}
