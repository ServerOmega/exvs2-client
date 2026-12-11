using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-06 integrity gate] The same verdict in the running Client: the red banner (status and its own poll), the cab row, Play, presence,
/// "Use this server" and the launcher, with and without a server picked.
/// </summary>
public class IntegrityClientTests
{
    /// <summary>A game folder every check passes in a <see cref="TestClient"/>: fixture exe, the fixture bngrw.dll, and the shipped hook.</summary>
    static string Good(TestClient c, string name = "CAB1")
    {
        var d = ParityFixtures.GameFolderOnline(c.Dir, name);
        File.Copy(c.Rt.Hooks.ShippedDll, Path.Combine(d, ExeFingerprints.HookDllName), true);
        return d;
    }

    static void Break(string dir, string file) => File.WriteAllBytes(Path.Combine(dir, file), RandomNumberGenerator.GetBytes(24));

    static void SetServer(string dir)
    {
        var path = Path.Combine(dir, "cardserver.json");
        var cfg = JsonNode.Parse(File.ReadAllText(path))!;
        cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
        cfg["matchmaking"]!["label"] = "Server A";
        File.WriteAllText(path, cfg.ToJsonString());
    }

    [Fact]
    public async Task Dismiss_hides_the_banner_but_not_the_cab_row_or_the_play_line_and_a_cab_start_or_boot_shows_it_again()
    {
        await using var c = await TestClient.Start();
        var dir = Good(c);
        var entry = c.Rt.Games.Add(dir, "CAB1");
        File.Delete(Path.Combine(c.Data, GameExeTrust.OverrideFileName));
        var view = await c.Get("api/op/integrity");
        var key = Assert.Single(view["items"]!.AsArray())!["key"]!.GetValue<string>();
        Assert.Contains(entry.Id, key);
        // dismiss: the banner has nothing left, the status carries no banner line, but the row and Play still warn
        var after = await c.Post("api/op/integrity/dismiss", new { keys = new[] { key } });
        Assert.Empty(after["lines"]!.AsArray()); Assert.Empty(after["items"]!.AsArray());
        var st = await c.Get("api/status?fresh=1");
        Assert.Empty(st["integrity"]!["lines"]!.AsArray());
        Assert.NotNull(st["play"]!["integrity"]); Assert.StartsWith(c.Rt.CabName(entry.Id), st["play"]!["integrity"]!.GetValue<string>());
        Assert.Equal(entry.Id, st["integrity"]!["cabs"]![0]!["id"]!.GetValue<string>());
        Assert.NotNull(c.Rt.Parity.IntegrityLine(entry));
        Assert.Single((await c.Get("api/op/integrity"))["cabs"]!.AsArray());
        // Play / any start of that cab is a fresh check: it comes back while the exe is still modified
        c.Rt.Parity.Cabs.OnCabStart!(entry);
        Assert.Single((await c.Get("api/op/integrity"))["lines"]!.AsArray());
        // so does a boot of that cab
        await c.Post("api/op/integrity/dismiss", new { keys = new[] { key } });
        Assert.Empty((await c.Get("api/op/integrity"))["lines"]!.AsArray());
        c.Rt.Parity.Integrity.Reshow(entry);
        Assert.Single((await c.Get("api/op/integrity"))["lines"]!.AsArray());
        // a different problem (the hook file) shows at once even while the first stays dismissed
        await c.Post("api/op/integrity/dismiss", new { keys = new[] { key } });
        Break(dir, ExeFingerprints.HookDllName);
        var next = (await c.Get("api/op/integrity"))["lines"]!.AsArray();
        var hookLine = Assert.Single(next)!.GetValue<string>();
        Assert.Contains(": hook file is modified (" + ExeFingerprints.HookDllName + ", found SHA-256 ", hookLine);
        Assert.EndsWith(". Online play is off for this cab.", hookLine);
    }

    [Fact]
    public async Task The_dismissal_is_kept_in_memory_only_so_no_file_changes_and_a_new_Client_shows_the_banner_again()
    {
        string dataDir;
        string before;
        await using (var c = await TestClient.Start())
        {
            var dir = Good(c);
            c.Rt.Games.Add(dir, "CAB1");
            File.Delete(Path.Combine(c.Data, GameExeTrust.OverrideFileName));
            dataDir = c.Data;
            before = string.Join("\n", Directory.GetFiles(dataDir, "*.json", SearchOption.AllDirectories).OrderBy(x => x).Select(x => x + "=" + File.ReadAllText(x)));
            var key = (await c.Get("api/op/integrity"))["items"]![0]!["key"]!.GetValue<string>();
            await c.Post("api/op/integrity/dismiss", new { keys = new[] { key } });
            Assert.Empty((await c.Get("api/op/integrity"))["lines"]!.AsArray());
            var after = string.Join("\n", Directory.GetFiles(dataDir, "*.json", SearchOption.AllDirectories).OrderBy(x => x).Select(x => x + "=" + File.ReadAllText(x)));
            Assert.Equal(before.Replace("\r", ""), after.Replace("\r", ""));
            // no override file anywhere was written for it
            Assert.False(File.Exists(Path.Combine(dataDir, GameExeTrust.OverrideFileName)));
            Assert.False(File.Exists(Path.Combine(dataDir, HookTrust.OverrideFileName)));
        }
        // a Client restart: a fresh gate has no dismissals
        await using var c2 = await TestClient.Start();
        var dir2 = Good(c2);
        c2.Rt.Games.Add(dir2, "CAB1");
        File.Delete(Path.Combine(c2.Data, GameExeTrust.OverrideFileName));
        Assert.Single((await c2.Get("api/op/integrity"))["lines"]!.AsArray());
    }

    [Fact]
    public void The_page_draws_a_Dismiss_button_that_posts_the_shown_keys_and_the_banner_css_stays_plain()
    {
        string Find(string f) { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null) { var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", f); if (File.Exists(p)) return p; d = d.Parent; } throw new FileNotFoundException(f); }
        var js = File.ReadAllText(Find("app.js")); var css = File.ReadAllText(Find("app.css"));
        Assert.Contains("integrity-dismiss", js); Assert.Contains("/api/op/integrity/dismiss", js); Assert.Contains("text: \"Dismiss\"", js);
        Assert.DoesNotContain("localStorage", js[js.IndexOf("function showIntegrityBanner", StringComparison.Ordinal)..js.IndexOf("let integrityTimer", StringComparison.Ordinal)]);
        var banner = css[css.IndexOf(".integrity-banner{", StringComparison.Ordinal)..css.IndexOf("html.embed .integrity-banner", StringComparison.Ordinal)];
        Assert.DoesNotContain("box-shadow", banner); Assert.DoesNotContain("transform", banner); Assert.DoesNotContain("animation", banner);
    }

    [Fact]
    public async Task With_no_server_picked_a_modified_game_exe_still_puts_the_red_banner_the_row_line_and_the_play_line_up()
    {
        await using var c = await TestClient.Start();
        Assert.Equal("", c.Rt.Config.Config.Matchmaking.MatchUrl);
        var dir = Good(c);
        var entry = c.Rt.Games.Add(dir, "CAB1");
        var clean = await c.Get("api/status?fresh=1");
        Assert.Empty(clean["integrity"]!["lines"]!.AsArray());
        Assert.Null(clean["play"]!["integrity"]);
        Assert.Null(c.Rt.Parity.IntegrityLine(entry));

        File.Delete(Path.Combine(c.Data, GameExeTrust.OverrideFileName));       // the real rule: the fixture exe is not an original
        var st = await c.Get("api/status?fresh=1");
        var line = Assert.Single(st["integrity"]!["lines"]!.AsArray())!.GetValue<string>();
        Assert.Contains(": game exe is modified (" + ExactExeRunningCheck.CabExe + ", found SHA-256 ", line);
        Assert.Contains("; approved ", line);
        Assert.EndsWith(". Online play is off for this cab.", line);
        Assert.StartsWith(c.Rt.CabName(entry.Id), line);
        Assert.Equal(line, st["play"]!["integrity"]!.GetValue<string>());
        Assert.Equal(entry.Id, st["integrity"]!["cabs"]![0]!["id"]!.GetValue<string>());
        Assert.Equal("Game exe is modified. Online play is off for this cab. Use Local Match.", c.Rt.Parity.IntegrityLine(entry));
        Assert.Equal("Game exe is modified. Online play is off for this cab. Use Local Match.", c.Rt.Parity.CardLine(entry, running: false));
        var item = Assert.Single(st["integrity"]!["items"]!.AsArray())!;
        Assert.Equal(line, item["text"]!.GetValue<string>());
        Assert.Equal(64, line.Split("found SHA-256 ", 2)[1].Split(';', 2)[0].Trim().Length);

        // the banner's own poll says the same
        Assert.Equal(line, (await c.Get("api/op/integrity"))["lines"]![0]!.GetValue<string>());
        // and it goes away when the file is back
        File.WriteAllText(Path.Combine(c.Data, GameExeTrust.OverrideFileName), "[\"" + ParityFixtures.ExeFixtureShas[0] + "\"]");
        Assert.Empty((await c.Get("api/op/integrity"))["lines"]!.AsArray());
    }

    [Fact]
    public async Task A_modified_hook_file_and_a_modified_bngrw_dll_do_the_same_with_one_line_each_and_none_when_all_is_well()
    {
        await using var c = await TestClient.Start();
        var dir = Good(c);
        c.Rt.Games.Add(dir, "CAB1");
        Assert.Empty((await c.Get("api/op/integrity"))["lines"]!.AsArray());
        Break(dir, ExeFingerprints.HookDllName);
        var one = (await c.Get("api/op/integrity"))["lines"]!.AsArray();
        var hookOnly = Assert.Single(one)!.GetValue<string>();
        Assert.Contains(": hook file is modified (" + ExeFingerprints.HookDllName + ", found SHA-256 ", hookOnly);
        Assert.EndsWith(". Online play is off for this cab.", hookOnly);
        Break(dir, CardReaderTrust.FileName);
        var two = (await c.Get("api/op/integrity"))["lines"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Equal(2, two.Count);
        Assert.Contains(two, l => l.Contains(": hook file is modified (" + ExeFingerprints.HookDllName + ", found SHA-256 ") && l.EndsWith(". Online play is off for this cab."));
        Assert.Contains(two, l => l.Contains(": bngrw.dll isn't a supported one (" + CardReaderTrust.FileName + ", found SHA-256 ") && l.EndsWith(". Online play is off for this cab."));

    }

    [Fact]
    public async Task Every_added_game_folder_is_judged_and_named_in_its_own_line()
    {
        await using var c = await TestClient.Start();
        c.Rt.Games.Add(Good(c, "CAB1"), "CAB1");
        var d2 = Good(c, "CAB2");
        c.Rt.Games.Add(d2, "CAB2");
        Break(d2, CardReaderTrust.FileName);
        var lines = (await c.Get("api/op/integrity"))["lines"]!.AsArray();
        var l = Assert.Single(lines)!.GetValue<string>();
        Assert.Contains("CAB2", l, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Use_this_server_is_refused_only_when_every_game_folder_fails_and_one_good_cab_keeps_it_open()
    {
        await using var c = await TestClient.Start();
        var good = Good(c, "CAB1"); var bad = Good(c, "CAB2");
        c.Rt.Games.Add(good, "CAB1"); c.Rt.Games.Add(bad, "CAB2");
        Break(bad, ExeFingerprints.HookDllName);
        Break(bad, CardReaderTrust.FileName);
        Assert.Null(c.Rt.HookBlocksOnline());                                     // CAB1 passes: the card server cuts CAB2 off by itself
        var sid = (await c.Post("api/op/servers/add", new { matchUrl = "server-c.example.invalid:28090", label = "Server C", tagSecret = "fake-secret-c", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        var ok = await c.PostRaw($"api/op/servers/{sid}/use", new { });
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
        Break(good, CardReaderTrust.FileName);                                    // now none can go online
        var why = c.Rt.HookBlocksOnline();
        Assert.NotNull(why);
        Assert.NotNull(c.Rt.HookOnlineWarning);
    }

    [Fact]
    public async Task Pointing_one_cab_at_a_server_is_still_refused_for_that_cab_while_its_files_fail()
    {
        await using var c = await TestClient.Start();
        var dir = Good(c); var entry = c.Rt.Games.Add(dir, "CAB1");
        Break(dir, CardReaderTrust.FileName);
        var sid = (await c.Post("api/op/servers/add", new { matchUrl = "server-d.example.invalid:28090", label = "Server D", tagSecret = "fake-secret-d", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        var resp = await c.PostRaw("api/op/games/match-server", new { id = entry.Id, serverId = sid });
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    [Fact]
    public async Task A_card_in_a_cut_off_cab_has_no_presence_target_and_a_card_in_a_good_cab_still_does()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = Good(c);
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(61));
        var id = Assert.Single(c.Rt.Parity.Here.Active());
        Assert.NotNull(c.Rt.Parity.PresenceTarget(id));
        Break(dir, CardReaderTrust.FileName);
        Assert.Null(c.Rt.Parity.PresenceTarget(id));
        Assert.True(c.Rt.Parity.CardInBlockedCab(id));
        File.WriteAllBytes(Path.Combine(dir, CardReaderTrust.FileName), ParityFixtures.ReaderFixtureBytes);
        Assert.NotNull(c.Rt.Parity.PresenceTarget(id));
    }

    [Fact]
    public async Task Play_starts_a_cab_with_a_failing_file_for_local_play_only_even_when_it_would_go_online()
    {
        var root = Path.Combine(Path.GetTempPath(), "integrity-launch-" + Guid.NewGuid().ToString("n")[..10]);
        try
        {
            async Task<CabLaunchReceipt> Play(string name, bool exeOk, List<string> started)
            {
                var data = Path.Combine(root, "data-" + name); Directory.CreateDirectory(data);
                var cab = Path.Combine(root, name); Directory.CreateDirectory(cab);
                var exe = new byte[] { 7, 7, (byte)name.Length };
                File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), exe);
                File.WriteAllText(Path.Combine(cab, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n");   // no bngrw.dll in this folder
                var g = new GameFolderService(data, running: new NoCab());
                g.Add(cab, "V29");
                var l = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { started.Add(psi.FileName); return 1; },
                    delay: (_, _) => Task.CompletedTask, hooks: ParityFixtures.BundledHook(data, root, cab), reuseShim: () => "/pack/native/libexvs2reuse.so");
                File.WriteAllText(Path.Combine(data, GameExeTrust.OverrideFileName), exeOk ? "[\"" + Convert.ToHexString(SHA256.HashData(exe)).ToLowerInvariant() + "\"]" : "[]");
                l.OfficialHookRequiredFor = _ => true;                                // a server is picked
                return (await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero)).Single();
            }
            var started = new List<string>();
            var noReader = await Play("CAB1", exeOk: true, started);
            Assert.True(noReader.Started, noReader.Message);
            if (DevOverrides.HonoredInThisBuild) Assert.StartsWith("Started for local play only. Bngrw.dll is missing. Online play is off for this cab.", noReader.Message);
            else Assert.StartsWith(GameExeTrust.WarnOfflineModified, noReader.Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first
            var modified = await Play("CAB2", exeOk: false, started);
            Assert.True(modified.Started, modified.Message);
            Assert.StartsWith(GameExeTrust.WarnOfflineModified, modified.Message);   // the existing modified-exe warning names it first
            Assert.Equal(2, started.Count);
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    [Fact]
    public async Task A_failing_cab_puts_found_and_approved_hashes_in_its_details_and_the_Cabs_page_draws_them()
    {
        await using var c = await TestClient.Start();
        var dir = Good(c);
        var entry = c.Rt.Games.Add(dir, "CAB1");
        File.Delete(Path.Combine(c.Data, GameExeTrust.OverrideFileName));
        var view = await c.Get("api/op/integrity");
        var hashes = view["cabs"]![0]!["hashes"]!.AsArray();
        var h = Assert.Single(hashes)!;
        Assert.Equal("Game exe", h["label"]!.GetValue<string>());
        Assert.Equal(ExactExeRunningCheck.CabExe, h["file"]!.GetValue<string>());
        var found = h["found"]!.GetValue<string>();
        Assert.Equal(64, found.Length);
        Assert.Equal(found, found.ToUpperInvariant());
        Assert.DoesNotContain(found, view["cabs"]![0]!["row"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(found, view["items"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(ExactExeRunningCheck.CabExe, view["items"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(ExactExeRunningCheck.CabExe + ": Found " + found + " · Approved " + string.Join(", ", h["approved"]!.AsArray().Select(a => a!.GetValue<string>())), h["text"]!.GetValue<string>());
        Assert.NotEmpty(h["approved"]!.AsArray());
        Assert.All(h["approved"]!.AsArray(), a => { var s = a!.GetValue<string>(); Assert.Equal(64, s.Length); Assert.Equal(s, s.ToUpperInvariant()); });
        var cabs = await c.Get("api/op/cabs");
        Assert.Equal(h["text"]!.GetValue<string>(), cabs["integrityHashes"]![entry.Id]![0]!["text"]!.GetValue<string>());
        var home = await c.Get("api/op/client/home");
        var homeCab = Assert.Single(home["cabs"]!.AsArray(), x => x!["id"]!.GetValue<string>() == entry.Id)!;
        Assert.Equal(h["text"]!.GetValue<string>(), homeCab["integrityHashes"]![0]!["text"]!.GetValue<string>());
        Assert.Equal(ExactExeRunningCheck.CabExe, homeCab["integrityHashes"]![0]!["file"]!.GetValue<string>());

        string Find(string f) { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null) { var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", f); if (File.Exists(p)) return p; d = d.Parent; } throw new FileNotFoundException(f); }
        var js = File.ReadAllText(Find("app.js")) + File.ReadAllText(Find("parity.js")) + File.ReadAllText(Find("home.js")); var css = File.ReadAllText(Find("app.css"));
        Assert.Contains("fillIntegrityHashes", js);
        Assert.Contains("File hashes", js);
        Assert.Contains("integrityHashes", js);
        Assert.Contains("cab-hash-copy", js);
        Assert.Contains("Copy this SHA-256", js);
        Assert.Contains("c.integrityHashes", File.ReadAllText(Find("home.js")));
        Assert.Contains("integrityHashText", File.ReadAllText(Find("app.js")));
        Assert.Contains("approvedLine", File.ReadAllText(Find("app.js")));
        var from = css.IndexOf(".cab-hashes{", StringComparison.Ordinal);
        var to = css.IndexOf(".top button.play.integrity-bad", StringComparison.Ordinal);
        var block = css[from..to];
        Assert.DoesNotContain("box-shadow", block); Assert.DoesNotContain("transform", block); Assert.DoesNotContain("animation", block);
        Assert.DoesNotContain("server", h["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_hook_failure_puts_several_approved_hashes_on_a_second_banner_line_and_logs_the_file_once()
    {
        await using var c = await TestClient.Start();
        var dir = Good(c);
        var entry = c.Rt.Games.Add(dir, "CAB1");
        Break(dir, ExeFingerprints.HookDllName);
        var view = await c.Get("api/op/integrity");
        var item = Assert.Single(view["items"]!.AsArray())!;
        var text = item["text"]!.GetValue<string>();
        Assert.Contains(": hook file is modified (" + ExeFingerprints.HookDllName + ", found SHA-256 ", text);
        Assert.DoesNotContain("; approved ", text);                                          // several approved hashes go on the next line
        var approved = item["approvedLine"]!.GetValue<string>();
        Assert.StartsWith("Approved SHA-256: ", approved);
        Assert.Contains(", ", approved);
        var feed = c.Rt.Log.Since(0, 200).Select(l => l.Text).ToList();
        var log = Assert.Single(feed, l => l.Contains(ExeFingerprints.HookDllName) && l.Contains("found SHA-256 "));
        Assert.Contains("approved SHA-256 ", log);
        Assert.Contains(c.Rt.CabName(entry.Id), log);
        Assert.DoesNotContain(dir, log, StringComparison.OrdinalIgnoreCase);
        await c.Get("api/op/integrity");
        var again = c.Rt.Log.Since(0, 200).Count(l => l.Text.Contains(ExeFingerprints.HookDllName) && l.Text.Contains("found SHA-256 "));
        Assert.Equal(1, again);                                                             // a later poll does not repeat the line
    }


}
