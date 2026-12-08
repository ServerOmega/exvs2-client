using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-11-19] The setup page's buttons did nothing: app.js threw at load (renderNav() read `status` before its
/// `let` declaration), so no handler was ever bound on any page. These tests keep the page scripts loading and every
/// setup step wired, plus the Browse fallback, the tag secret confirmation and the port box layout.
/// </summary>
public class SetupPageTests
{
    static string Asset(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);

    [Fact]
    public void App_js_declares_status_before_the_first_top_level_renderNav_call()
    {
        var js = Asset("app.js");
        int decl = js.IndexOf("\nlet status = null;", StringComparison.Ordinal);
        int call = Regex.Match(js, @"^renderNav\(\);", RegexOptions.Multiline).Index;
        Assert.True(decl >= 0 && call > 0 && decl < call, "let status must come before the top-level renderNav() call");
    }

    // Runs every page's scripts in Node with a do-nothing DOM, the way a browser loads them (shared global scope, in
    // page order). Any error at load, like the one that broke every button, fails the test. Skipped without node.
    [Fact]
    public void Every_page_script_loads_without_an_error()
    {
        string? node = FindNode(); if (node is null) return;
        var dir = Path.Combine(Path.GetTempPath(), "exvs2-jsload-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "harness.js"), Harness);
            foreach (var page in new[] { "setup.html", "index.html", "settings.html", "card.html", "games.html", "cabs.html", "patches.html", "binds.html", "event.html", "stats.html", "updates.html", "logs.html", "replays.html", "players.html", "rooms.html", "room.html" })
            {
                var html = Exvs2.CardServer.Web.ClientWeb.Asset(page); if (html is null) continue;
                var srcs = Regex.Matches(Encoding.UTF8.GetString(html), "<script src=\"/([a-z]+\\.js)").Select(m => m.Groups[1].Value).ToList();
                var files = new List<string>();
                foreach (var s in srcs) { var p = Path.Combine(dir, s); File.WriteAllBytes(p, Exvs2.CardServer.Web.ClientWeb.Asset(s)!); files.Add(p); }
                var psi = new ProcessStartInfo(node) { RedirectStandardOutput = true, RedirectStandardError = true };
                psi.ArgumentList.Add(Path.Combine(dir, "harness.js")); foreach (var f in files) psi.ArgumentList.Add(f);
                using var pr = Process.Start(psi)!;
                var err = pr.StandardError.ReadToEnd(); var outp = pr.StandardOutput.ReadToEnd();
                Assert.True(pr.WaitForExit(20000), page + ": node timed out");
                Assert.True(pr.ExitCode == 0, $"{page}: a script threw at load: {err}{outp}");
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // [2026-11-20] The matchmaking step offers the master list, saved to the same setting as
    // Servers > Master list; "Use" joins a listed server and never fills the manual address boxes.
    [Fact]
    public void Setup_step_3_has_a_master_list_entry_prefilled_with_the_public_master()
    {
        var html = Asset("setup.html");
        var step = Regex.Match(html, "<li class=\"step\" data-step=\"match\">.*?</li>", RegexOptions.Singleline).Value;
        Assert.Contains("id=\"s-master\"", step);
        Assert.Contains("id=\"s-mlload\"", step);
        Assert.Contains("id=\"s-mlrows\"", step);
        Assert.True(step.IndexOf("s-master", StringComparison.Ordinal) < step.IndexOf("id=\"s-match\"", StringComparison.Ordinal), "the master list comes before the typed address");
        var js = Asset("app.js");
        var setup = js[js.IndexOf("pages.setup = async", StringComparison.Ordinal)..];
        setup = setup[..setup.IndexOf("\n};", StringComparison.Ordinal)];
        Assert.Contains("const DEFAULT_MASTER = \"\";", setup);   // [2026-11-22] no built-in master server
        Assert.Contains("api(\"/api/op/servers/master\", { masters:", setup);   // same setting the Servers page saves
        Assert.Contains("await saveMasters()", setup);                            // the step's Save keeps it too
        Assert.DoesNotContain("filled in below", setup);                         // Use must not copy a listed server into the manual boxes
        Assert.DoesNotContain("$(\"#s-match\").value = m.addr", setup);
        Assert.Contains("useListed", setup);
        Assert.Contains("showInvite", setup);
        Assert.Contains("api(\"/api/op/servers/add\"", setup);                     // Use adds/joins the listed row itself
        Assert.Contains("`Joined ${name}.`", setup);
        Assert.Contains("api(\"/api/op/servers/master/import\"", setup);          // Load adds every listed server
        Assert.Contains("masterImportStatus", setup);
        Assert.DoesNotContain("#s-hub", setup);   // [2026-12-03] hub / Relay are in Settings › LM only; Setup never touches LM mode
        Assert.DoesNotContain("checked = r.value === \"relay\"", setup);
        Assert.DoesNotContain("198.51.100.11", setup);
        Assert.DoesNotContain("198.51.100.12", setup);
        Assert.DoesNotContain("198.51.100.13", setup);
    }

    [Fact]
    public void Setup_use_asks_for_an_invite_and_never_fills_the_manual_address()
    {
        var js = Asset("app.js");
        var html = Asset("setup.html");
        var setup = js[js.IndexOf("pages.setup = async", StringComparison.Ordinal)..];
        setup = setup[..setup.IndexOf("\n};", StringComparison.Ordinal)];
        var servers = js[js.IndexOf("pages.servers = async", StringComparison.Ordinal)..];
        // Bug 1: Use on an invite-only server must show an invite field right away, not only a red line with no box.
        Assert.Contains("This server needs an invite. Enter the code on this row.", setup);
        Assert.Contains("placeholder: \"Invite code\"", setup);
        Assert.Contains("inp.value = \"\"", setup);   // the code is cleared; it is never logged
        Assert.Contains("Enter the invite code, or press Skip.", setup);
        Assert.Contains("id=\"s-match-invite\"", html);
        Assert.Contains("$(\"#s-match-invite\")", setup);
        // Bug 2: the two paths stay separate; Save and next skips an empty manual entry.
        Assert.DoesNotContain("filled in below", js);
        Assert.Contains("const addr = val(\"s-match\");", setup);
        Assert.Contains("if (addr) {", setup);
        Assert.Contains("Joined ${listPick.name}.", setup);
        // Servers page: Use this server opens the invite dialog, including when the row was not yet marked locked.
        Assert.Contains("if (isLocked(s))", servers);
        Assert.Contains("openInvite(s)", servers);
        Assert.Contains("if (err.code === \"needs_invite\")", servers);
        Assert.DoesNotContain("198.51.100.11", setup);
        Assert.DoesNotContain("198.51.100.12", setup);
        Assert.DoesNotContain("198.51.100.13", setup);
    }

    [Fact]
    public void Setup_game_folder_server_dropdown_uses_a_distinct_client_default_label()
    {
        var js = Asset("app.js");
        Assert.Contains("md.label ? `Client default (${md.label})` : \"Client default\"", js);   // [2026-12-03] Setup's own copy went with its cab map
        Assert.Contains("md.set === false ? \"No default server chosen\"", js);   // [2026-12-08] plain wording instead of "Client default (not set)"
        // The old Setup label used only the active server's name, so the server name appeared twice in the dropdown.
        Assert.DoesNotContain("const def = (games.matchDefault && games.matchDefault.label) || \"Client default\";", js);
    }

    [Fact]
    public void Servers_page_imports_the_master_list_when_the_operator_saves_it()
    {
        var js = Asset("masterlist.js");
        Assert.Contains("api(\"/api/op/servers/master/import\"", js);
        Assert.Contains("activate: \"true\"", js);
        Assert.DoesNotContain("198.51.100.11", js);
    }

    [Fact]
    public void FillListedHub_never_changes_lm_mode()
    {
        var js = Asset("app.js");
        Assert.Contains("function fillListedHub(fields, hub, passUrl, card)", js);
        Assert.Contains("Must not change LM mode", js);
        var start = js.IndexOf("function fillListedHub", StringComparison.Ordinal);
        var end = js.IndexOf("\n}", start, StringComparison.Ordinal);
        var fn = js.Substring(start, end + 2 - start);
        Assert.DoesNotContain("lmmode", fn);
        Assert.DoesNotContain("relay", fn);
        // Setup no longer fills hub fields at all (Settings › LM only), and never assigns relay mode.
        var setup = js[js.IndexOf("pages.setup = async", StringComparison.Ordinal)..];
        setup = setup[..setup.IndexOf("\n};", StringComparison.Ordinal)];
        Assert.DoesNotContain("fillListedHub(", setup);
        Assert.DoesNotContain("lmmode", setup);
        Assert.DoesNotContain("checked = r.value === \"relay\"", setup);
    }


    [Fact]
    public async Task Masters_saved_the_way_setup_sends_them_show_on_the_servers_page_setting()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/servers/master", new { masters = "https://203.0.113.10" });
        var r = await c.Get("api/op/servers/master");
        Assert.Equal("https://203.0.113.10", r["masters"]!.AsArray().Single()!.GetValue<string>());
        Assert.True(File.Exists(Path.Combine(c.Data, "master_list.json")));
        await c.Post("api/op/servers/master", new { masters = "" });
        Assert.Empty((await c.Get("api/op/servers/master"))["masters"]!.AsArray());
    }

    static string? FindNode()
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            foreach (var n in new[] { "node", "node.exe" })
                if (d.Length > 0 && File.Exists(Path.Combine(d, n))) return Path.Combine(d, n);
        return null;
    }

    const string Harness = """
        const vm = require("vm"), fs = require("fs");
        const fake = () => new Proxy(function () { }, {
          get(t, k) {
            if (k === Symbol.toPrimitive) return () => "";
            if (k === Symbol.iterator) return function* () { };
            if (k === "then") return undefined;
            if (["length", "childElementCount"].includes(k)) return 0;
            if (["textContent", "value", "innerText", "className", "id", "href", "pathname", "search", "hash"].includes(k)) return "";
            if (["hidden", "checked", "disabled", "open"].includes(k)) return false;
            if (k === "dataset" || k === "style") return {};
            if (k === "querySelectorAll" || k === "getElementsByTagName") return () => [];
            if (k === "classList") return { add() { }, remove() { }, toggle() { }, contains() { return false; } };
            return fake();
          },
          apply() { return fake(); }, construct() { return fake(); }, set() { return true; },
        });
        const doc = fake();
        const listeners = [];
        const g = {
          console, setTimeout: () => 0, clearTimeout() { }, setInterval: () => 0, clearInterval() { }, queueMicrotask() { },
          URL, URLSearchParams, Promise, JSON, Math, Date, Intl, Map, Set, WeakMap, Symbol, Error, Event: class { constructor(t) { this.type = t; } }, CustomEvent: class { constructor(t, o) { this.type = t; this.detail = o?.detail; } },
          document: new Proxy({}, { get: (t, k) => k === "querySelectorAll" ? () => [] : k === "addEventListener" ? (n, f) => listeners.push(n) : k === "readyState" ? "loading" : k === "body" || k === "documentElement" ? fake() : k === "cookie" || k === "title" ? "" : fake() }),
          location: { pathname: "/setup", search: "", hash: "", href: "http://127.0.0.1/setup", origin: "http://127.0.0.1", host: "127.0.0.1" },
          localStorage: { getItem: () => null, setItem() { }, removeItem() { } }, sessionStorage: { getItem: () => null, setItem() { }, removeItem() { } },
          navigator: { clipboard: {}, language: "en", userAgent: "node" }, fetch: () => new Promise(() => { }),
          matchMedia: () => ({ matches: false, addEventListener() { }, addListener() { } }), addEventListener() { }, removeEventListener() { }, dispatchEvent() { },
          confirm: () => false, alert() { }, prompt: () => null, history: { replaceState() { }, pushState() { } }, requestAnimationFrame: () => 0,
          HTMLElement: function () { }, Node: function () { }, Element: function () { },
        };
        g.window = g; g.self = g; g.globalThis = g;
        const ctx = vm.createContext(g);
        for (const f of process.argv.slice(2)) {
          try { vm.runInContext(fs.readFileSync(f, "utf8"), ctx, { filename: f }); }
          catch (e) { console.error(require("path").basename(f) + ": " + (e && e.stack || e)); process.exit(1); }
        }
        """;

    // [2026-11-21] Setup is a wizard: the wizard's Next saves each step with its save handler and the wizard's Skip
    // skips it, so steps no longer carry their own Save / Skip buttons.
    [Fact]
    public void Every_setup_step_with_a_Save_has_a_save_handler_and_every_step_has_Skip_or_is_optional()
    {
        var html = Asset("setup.html"); var js = Asset("app.js");
        var steps = Regex.Matches(html, "<li class=\"step\" data-step=\"([a-z]+)\">(.*?)</li>", RegexOptions.Singleline);
        Assert.Equal(6, steps.Count);
        var saveBlock = js[js.IndexOf("const save = {", StringComparison.Ordinal)..];
        saveBlock = saveBlock[..saveBlock.IndexOf("\n  };", StringComparison.Ordinal)];
        foreach (Match s in steps)
        {
            var name = s.Groups[1].Value;
            if (name is "folder" or "card") continue;   // own Next paths (Set up this folder, Preview/Import)
            Assert.Matches(new Regex(@"\n\s+" + name + @":\s"), saveBlock);
        }
        // Hook install stays on its own button; Next only checks it was done. A missing handler must never block setup.
        Assert.Contains("Install the hook first, or press Skip.", js);
        Assert.Contains("typeof save[id] !== \"function\"", js);
        Assert.Contains("id=\"wizskip\"", html);
        Assert.Contains("$(\"#wizskip\").addEventListener(\"click\", skip)", js);
        Assert.Contains("You can change it later in Settings.", js);
        Assert.Contains("Preview failed: ", js);
        Assert.DoesNotContain("tag: async", js);
        Assert.Contains("Saved. Master list saved too.", js);
    }

    [Fact]
    public void Port_box_sits_in_a_row_and_does_not_stretch()
    {
        var css = Asset("app.css");
        Assert.Matches(new Regex(@"label\.inline\{display:flex;flex-direction:row;"), css);
        Assert.Contains("label.inline input,.row label.inline input{width:7rem;flex:0 0 auto", css);
        Assert.DoesNotContain(" style=\"", Asset("players.html"));   // inline styles are blocked by the page's CSP
    }

    [Fact]
    public void Every_path_box_has_a_Browse_button()
    {
        foreach (var (page, ids) in new[] { ("setup.html", new[] { "impcfg" }), ("settings.html", new[] { "impcfg" }), ("cabs.html", new[] { "ppath", "pprefix", "psteam" }) })
            foreach (var id in ids) Assert.Matches(new Regex("<input [^>]*id=\"" + id + "\"[^>]*data-browse=\""), Asset(page));
        Assert.Contains("id=\"impbrowse\"", Asset("setup.html"));
        Assert.Contains("class=\"browse\" id=\"qs-browse\"", Asset("setup.html"));
        Assert.Contains("$$(\".browse, .browse-old, .browse-any\").forEach(n => n.hidden = !status.operatorAccess)", Asset("app.js"));
    }

    [Fact]
    public async Task Path_browser_lists_one_folder_for_the_operator()
    {
        await using var c = await TestClient.Start();
        var d = Path.Combine(c.Dir, "browse-me"); Directory.CreateDirectory(Path.Combine(d, "sub")); File.WriteAllText(Path.Combine(d, "a.db"), "x");
        var r = await c.Get("api/op/fs/list?path=" + Uri.EscapeDataString(d));
        Assert.Equal(Path.GetFullPath(d), (string)r["path"]!);
        var names = r["entries"]!.AsArray().Select(e => (string)e!["name"]! + ((bool)e["dir"]! ? "/" : "")).ToList();
        Assert.Equal(new[] { "sub/", "a.db" }, names);
        Assert.Equal(Path.GetFullPath(c.Dir), (string)r["parent"]!);
        var roots = await c.Get("api/op/fs/list");
        Assert.True(roots["entries"]!.AsArray().Count > 0);
        var file = await c.Get("api/op/fs/list?path=" + Uri.EscapeDataString(Path.Combine(d, "a.db")));
        Assert.Equal(Path.GetFullPath(d), (string)file["path"]!);   // a file opens its folder
    }

    [Fact]
    public async Task Tag_secret_save_is_confirmed_by_the_server_and_never_returned()
    {
        await using var c = await TestClient.Start();
        Assert.False((bool)(await c.Get("api/op/settings"))["tagSecretSet"]!);
        await c.Post("api/op/settings", new { tagSecret = "setup-test-secret-xyz" });
        var after = await c.Get("api/op/settings");
        Assert.True((bool)after["tagSecretSet"]!);
        Assert.DoesNotContain("setup-test-secret-xyz", after.ToJsonString());
    }

    [Fact]
    public void Setup_label_has_its_own_labelled_row_and_inputs_turn_off_browser_suggestions()
    {
        var setup = Asset("setup.html");
        Assert.Contains("<label class=\"inline grow\">Server name <input autocomplete=\"off\" id=\"s-label\" maxlength=\"40\" placeholder=\"e.g. Server A\">", setup);
        var servers = Asset("players.html");
        Assert.Contains("<label class=\"inline grow\">Server name <input autocomplete=\"off\" id=\"a-label\"", servers);
        Assert.Contains("<label class=\"inline grow\">Server name <input autocomplete=\"off\" id=\"e-label\"", servers);
        Assert.Contains("label.inline.grow{flex:1 1 260px}", Asset("app.css"));
        Assert.DoesNotMatch(new Regex("id=\"s-label\"[^>]*value="), setup);
        Assert.DoesNotContain("$(\"#s-label\").value =", Asset("app.js"));   // the setup never pre-fills a server name (a config default isn't shown as a name)
        foreach (var page in new[] { "setup.html", "settings.html", "players.html" })
            foreach (Match m in Regex.Matches(Asset(page), "<input [^>]*>"))
            {
                var t = m.Value;
                if (Regex.IsMatch(t, "type=\"(checkbox|radio)\"")) continue;
                Assert.True(t.Contains("autocomplete="), page + ": no autocomplete on " + t);
                if (t.Contains("type=\"password\"") && !t.Contains("id=\"curpw\"")) Assert.Contains("autocomplete=\"new-password\"", t);
            }
    }

    [Fact]
    public async Task Empty_or_default_label_names_the_server_after_its_host()
    {
        Assert.Null(Exvs2.CardServer.Web.ClientRuntime.GivenLabel("local"));
        Assert.Null(Exvs2.CardServer.Web.ClientRuntime.GivenLabel("  "));
        Assert.Equal("Server A", Exvs2.CardServer.Web.ClientRuntime.GivenLabel(" Server A "));
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { matchUrl = "http://mm.example.net:28090", matchLabel = "" });
        var r = (await c.Get("api/op/servers")).ToJsonString();
        Assert.Contains("\"label\":\"mm.example.net\"", r);
        Assert.DoesNotContain("\"label\":\"local\"", r);
    }

    [Fact]
    public void Saving_never_scrolls_the_page_to_the_top()
    {
        var js = Asset("app.js");
        var banner = js[js.IndexOf("function banner(", StringComparison.Ordinal)..];
        banner = banner[..banner.IndexOf("\n}", StringComparison.Ordinal)];
        Assert.DoesNotContain("scrollIntoView", banner);
        Assert.Contains("try { await keepScroll(f); }", js);
        Assert.Contains("document.addEventListener(\"submit\", e => { if ((e.target.getAttribute(\"method\") || \"\").toLowerCase() !== \"dialog\") e.preventDefault(); });", js);
        Assert.Contains("#banner:not([hidden]){position:fixed;", Asset("app.css"));
    }

    [Fact]
    public void Online_tag_secret_explains_what_it_is_for_and_where_to_get_it()
    {
        // [2026-11-23] Setup no longer has an Online tag secret step; the private key is an Advanced option on Servers
        var setup = Asset("setup.html");
        Assert.DoesNotContain("data-step=\"tag\"", setup);
        Assert.DoesNotContain("id=\"s-tag\"", setup);
        Assert.DoesNotContain("5. Online features", setup);
        Assert.DoesNotContain("data-step=\"lm\"", setup);   // [2026-12-03] LM is set up with the game folder; other LMs are in Settings
        Assert.Contains("href=\"/settings#lmsec\"", setup);
        var servers = Asset("players.html");
        Assert.Contains("This Client gets its own key from each server by itself; an invite-only server asks for an invite code from its operator.", servers);
        Assert.Contains("A server that hands out no keys still takes a private key from its operator.", servers);
        Assert.Contains("Keys are saved write-only and never shown.", servers);
        Assert.Contains("<summary>Advanced: paste a private key</summary>", servers);
        Assert.Contains("<label>Private key (write-only) <input autocomplete=\"new-password\" id=\"a-secret\" type=\"password\"></label>", servers);
        Assert.Contains("Only for a server that hands out no keys: its operator gives you this key. It is never shown again.", servers);
        Assert.Contains("<dialog id=\"secdlg\">", servers);
        Assert.Contains("<dialog id=\"invdlg\">", servers);
        var settings = Asset("settings.html");
        Assert.Contains("use this Client's own key for the server, which it gets by itself.", settings);
        Assert.Contains("a server that hands out no keys takes a private key there.", settings);
        Assert.Contains("href=\"/players#servers\">Change server, invite code or private key", settings);
        var js = Asset("app.js");
        foreach (var w in new[] { "Connected (own key)", "Needs invite code", "Rejected, re-register", "Needs a private key" }) Assert.Contains(w, js);
    }

    [Fact]
    public void Relay_hub_and_token_fields_sit_in_separate_spaced_rows()
    {
        var setup = Asset("setup.html");
        Assert.DoesNotContain("id=\"s-hub\"", setup);   // [2026-12-03] Relay is in Settings › LM only
        var settings = Asset("settings.html");
        Assert.Matches(new Regex(@"<div class=""row""><label class=""inline grow"">Hub host <input[^>]*id=""hub""[^>]*>.*?</label><label class=""inline"">Port <input[^>]*id=""hubport""[^>]*></label></div>", RegexOptions.Singleline), settings);
        Assert.Contains("<div class=\"row\" id=\"tokenrow\"><label class=\"inline grow\">Relay token <input autocomplete=\"new-password\" id=\"relaytoken\"", settings);
        var css = Asset("app.css");
        Assert.Contains(".relay .relayonly{display:flex;flex-direction:column;gap:12px}", css);
        Assert.Contains(".relayonly .row{margin-top:0}", css);
        Assert.Matches(new Regex(@"label\.inline\{display:flex;flex-direction:row;"), css);
        Assert.Contains("id=\"hublmpick\"", settings);
        Assert.Contains("Load LMs from hub", settings);
        Assert.Contains("id=\"hublmpartnerhint\"", settings);
        Assert.Contains("Route Battle partners need to be on the same home network.", settings);
    }

    // [2026-11-23] Choosing a server or "Join its hub" fills hub prefs but must not switch LM mode off Local LM.
    // Auto-join of every listed hub should call fillListedHub and also leave the mode alone. Relay-only fields stay
    // hidden until Relay is picked; the token help hides when card sign-in is on; the checkbox stays next to its label.
    [Fact]
    public void Setup_and_settings_keep_local_lm_until_the_operator_picks_relay()
    {
        var setup = Asset("setup.html");
        Assert.DoesNotContain("name=\"lmmode\"", setup);   // [2026-12-03] Setup always uses the built-in stand-in LM
        Assert.Contains("built-in stand-in LM", setup);

        var settings = Asset("settings.html");
        Assert.Contains("<option value=\"local\">Stand-in · Local LM (built-in, default)</option>", settings);
        Assert.Contains("id=\"relayhelp\"", settings);
        Assert.Contains("class=\"relayonly\"", settings);
        Assert.Contains("id=\"cardsignin\"", settings);

        var js = Asset("app.js");
        Assert.Contains("function fillListedHub(", js);
        Assert.Contains("card?.use(hub, passUrl);", js);
        Assert.Contains("Local LM stays selected", js);
        Assert.Contains("help.hidden = !!check.checked", js);
        Assert.Contains("Auto-join of every master-list hub should call this", js);
        Assert.DoesNotContain("r.checked = r.value === \"relay\"", js);
        Assert.DoesNotContain("$(\"#lmmode\").value = \"relay\"", js);
        // load listed LMs only if the operator already picked Relay
        Assert.Contains("cardSignin && $(\"#lmmode\").value === \"relay\"", js);

        var css = Asset("app.css");
        Assert.Contains(".row input[type=checkbox]", css);
        Assert.Contains("label.check input{flex:none;width:auto;min-width:0;padding-right:0}", css);
        Assert.Contains(".relayonly{display:none}", css);
        Assert.Contains(".relay .relayonly{display:flex;", css);
    }

    [Fact]
    public void Quick_start_shows_an_admin_prompt_warning_before_apply()
    {
        var html = Asset("setup.html");
        var js = Asset("app.js");
        var settings = Asset("settings.html");
        Assert.Contains("id=\"qs-admin\"", html);
        Assert.Contains("<p class=\"banner warn\" id=\"qs-admin\"", html);
        Assert.True(html.IndexOf("id=\"qs-admin\"", StringComparison.Ordinal) < html.IndexOf("id=\"qs-apply\"", StringComparison.Ordinal));
        Assert.Contains("p.adminWarning", js);
        Assert.Contains("p.adminWarningKey", js);
        Assert.Contains("window.t(p.adminWarningKey)", js);
        Assert.Contains("Setting up… Windows may ask once for permission.", js);
        Assert.DoesNotContain("confirm(lines", js);   // [2026-12-03] no extra confirm: the folder pick is the go-ahead
        Assert.DoesNotContain("Windows or your system may show one or more administrator prompts.", js);
        Assert.Contains("href=\"/setup/quick\"", settings);
        Assert.Contains("Set up the stand-in LM", settings);
    }
}

/// <summary>Docs screenshots only: EXVS2_SETUP_LM_SHOTS=&lt;folder&gt; serves Setup on the LM step (fresh Local LM default).</summary>
public sealed class SetupLmDefaultScreenshotHarness
{
    [Fact]
    public async Task Serve_Setup_Lm_ForScreenshots()
    {
        var outDir = Environment.GetEnvironmentVariable("EXVS2_SETUP_LM_SHOTS");
        if (string.IsNullOrEmpty(outDir)) return;
        Directory.CreateDirectory(outDir);
        await using var c = await TestClient.Start();
        c.Rt.Settings.Name = "New player PC";
        c.Rt.Settings.Lm.Mode = Exvs2.CardServer.Local.Lm.LmMode.Local;   // TestClient starts LM off so tests don't bind ports
        c.Rt.Settings.SetupComplete = true;   // /settings is otherwise redirected to /setup on loopback
        await c.Post("api/op/setup/progress", new { step = "lm", done = new[] { "name", "import", "port", "match", "tag" }, skipped = Array.Empty<string>() });
        File.WriteAllText(Path.Combine(outDir, "url.txt"), c.Rt.WebUrl);
        var done = Path.Combine(outDir, "done");
        for (var i = 0; i < 1800 && !File.Exists(done); i++) await Task.Delay(100);
    }

}
