using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Update;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-05 hook lock] Out-of-date Client / hook notice, the prompt before Play, and the per-cab hook key sent with presence.</summary>
public class HookFreshnessTests
{
    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    [Fact]
    public void Notice_text_is_one_plain_line_and_the_fix_matches_what_is_behind()
    {
        Assert.Null(HookFreshness.Decide(false, false, false, 0, forPlay: true));
        Assert.Null(HookFreshness.Decide(false, false, false, 2, forPlay: true));          // Play updates old folders itself
        Assert.Equal(new OutOfDateNotice(HookFreshness.HookMessage, HookFreshness.FixHook), HookFreshness.Decide(false, false, false, 1, forPlay: false));
        Assert.Equal(new OutOfDateNotice(HookFreshness.HookMessage, HookFreshness.FixHook), HookFreshness.Decide(false, true, false, 0, forPlay: true));
        Assert.Equal(new OutOfDateNotice(HookFreshness.HookMessage, HookFreshness.FixUpdates), HookFreshness.Decide(false, false, true, 0, forPlay: true));
        Assert.Equal(new OutOfDateNotice(HookFreshness.ClientMessage, HookFreshness.FixUpdates), HookFreshness.Decide(true, false, false, 0, forPlay: true));
        Assert.Equal(new OutOfDateNotice(HookFreshness.BothMessage, HookFreshness.FixUpdates), HookFreshness.Decide(true, true, false, 0, forPlay: true));
        foreach (var m in new[] { HookFreshness.ClientMessage, HookFreshness.HookMessage, HookFreshness.BothMessage, HookFreshness.FixedMessage })
        {
            Assert.DoesNotContain("\n", m);
            Assert.True(m.Length < 100, m);
            foreach (var bad in new[] { "server", "http", "ip ", "address", "region" })
                Assert.DoesNotContain(bad, m, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Cached_update_status_drives_the_notice_without_any_check()
    {
        UpdateStatus Client(UpdateState s, string? avail = "0.1.0-pre.9") => new(s, "", "0.1.0-pre.4", avail, null, true, null, null, null);
        HookUpdateStatus Hook(HookUpdateState s) => new(s, "", "1.3.2", "1.3.3", null, true, null);
        Assert.Null(HookFreshness.FromStatus(null, null, 0, forPlay: true));
        Assert.Null(HookFreshness.FromStatus(Client(UpdateState.UpToDate, null), Hook(HookUpdateState.None), 0, forPlay: true));
        Assert.Null(HookFreshness.FromStatus(Client(UpdateState.Checking, null), null, 0, forPlay: true));
        Assert.Null(HookFreshness.FromStatus(Client(UpdateState.Failed), null, 0, forPlay: true));
        Assert.Equal(HookFreshness.ClientMessage, HookFreshness.FromStatus(Client(UpdateState.Available), null, 0, true)!.Message);
        Assert.Equal(HookFreshness.ClientMessage, HookFreshness.FromStatus(Client(UpdateState.Ready), null, 0, true)!.Message);
        Assert.Equal(HookFreshness.FixHook, HookFreshness.FromStatus(null, Hook(HookUpdateState.Ready), 0, true)!.Fix);
        Assert.Equal(HookFreshness.FixUpdates, HookFreshness.FromStatus(null, Hook(HookUpdateState.Downloading), 0, true)!.Fix);
        Assert.Equal(HookFreshness.BothMessage, HookFreshness.FromStatus(Client(UpdateState.Downloading), Hook(HookUpdateState.Available), 0, true)!.Message);
    }

    [Fact]
    public void Only_an_older_official_hook_counts_as_stale_never_a_test_hook_or_a_foreign_dll()
    {
        var root = Path.Combine(Path.GetTempPath(), "exvs2-fresh-" + Guid.NewGuid().ToString("n")[..10]);
        try
        {
            byte[] cur = Encoding.ASCII.GetBytes("current hook fixture"), old = Encoding.ASCII.GetBytes("older hook fixture"),
                   test = Encoding.ASCII.GetBytes("test hook fixture"), other = Encoding.ASCII.GetBytes("someone else's dll");
            string F(string n, byte[]? dll) { var d = ParityFixtures.GameFolder(root, n); if (dll is not null) File.WriteAllBytes(Path.Combine(d, ExeFingerprints.HookDllName), dll); return d; }
            var a = F("CUR", cur); var b = F("OLD", old); var t = F("TEST", test); var o = F("OTHER", other); var m = F("NONE", null);
            var stale = HookFreshness.StaleFolders(new[] { a, b, t, o, m, Path.Combine(root, "gone"), "" }, Sha(cur), new[] { Sha(old), Sha(cur), Sha(test) }, sha => sha == Sha(test));
            Assert.Equal(new[] { b }, stale);
            Assert.Empty(HookFreshness.StaleFolders(new[] { b }, null, new[] { Sha(old) }));   // nothing bundled: nothing to compare with
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public async Task Play_check_answers_from_cache_and_the_one_click_fix_updates_closed_cabs()
    {
        await using var c = await TestClient.Start();
        c.Rt.Hooks = new HookDllSettings(new NotRunning(), Path.GetDirectoryName(c.Rt.Hooks.ShippedDll)!);
        var shipped = File.ReadAllBytes(c.Rt.Hooks.ShippedDll);
        var old = Encoding.ASCII.GetBytes("older official hook fixture");
        c.Rt.OlderOfficialHooks = () => new[] { Sha(old) };
        var dir = ParityFixtures.GameFolder(c.Dir, "CAB1");
        c.Rt.Games.Add(dir, "CAB1");
        File.WriteAllBytes(Path.Combine(dir, ExeFingerprints.HookDllName), old);

        // no updater in a test copy: nothing about the Client; Play leaves the old folder to its own auto-install
        var pc = await c.Get("api/op/play-check");
        Assert.Null(pc["message"]);
        Assert.Null(pc["fix"]);

        // the persistent notice: one line and a one-click fix
        var st = await c.Get("api/status");
        Assert.Equal(HookFreshness.HookMessage, st["hookStale"]!["message"]!.GetValue<string>());
        Assert.Equal("hook", st["hookStale"]!["fix"]!.GetValue<string>());
        foreach (var bad in new[] { Sha(old), Sha(shipped), dir }) Assert.DoesNotContain(bad, st["hookStale"]!.ToJsonString(), StringComparison.OrdinalIgnoreCase);

        var r = await c.Post("api/op/hook/update-now", new { });
        Assert.Equal(HookFreshness.FixedMessage, r["message"]!.GetValue<string>());
        Assert.Equal(shipped, File.ReadAllBytes(Path.Combine(dir, ExeFingerprints.HookDllName)));
        Assert.Null((await c.Get("api/status"))["hookStale"]);
    }

    [Fact]
    public async Task The_one_click_fix_leaves_a_running_cab_alone_and_says_so_in_one_line()
    {
        await using var c = await TestClient.Start();
        c.Rt.Hooks = new HookDllSettings(new Running(), Path.GetDirectoryName(c.Rt.Hooks.ShippedDll)!);
        var old = Encoding.ASCII.GetBytes("older official hook fixture");
        c.Rt.OlderOfficialHooks = () => new[] { Sha(old) };
        var dir = ParityFixtures.GameFolder(c.Dir, "CAB1");
        c.Rt.Games.Add(dir, "CAB1");
        File.WriteAllBytes(Path.Combine(dir, ExeFingerprints.HookDllName), old);
        var resp = await c.PostRaw("api/op/hook/update-now", new { });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);
        var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert.DoesNotContain("\n", j["message"]!.GetValue<string>());
        Assert.Equal(old, File.ReadAllBytes(Path.Combine(dir, ExeFingerprints.HookDllName)));
    }

    [Fact]
    public async Task Presence_sends_the_hook_of_the_cab_the_card_is_in()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        File.Copy(c.Rt.Hooks.ShippedDll, Path.Combine(dir, ExeFingerprints.HookDllName), true);
        var bngrw = Encoding.ASCII.GetBytes("MZ custom bngrw fixture");
        var lmgrw = Encoding.ASCII.GetBytes("MZ lmgrw fixture");
        File.WriteAllBytes(Path.Combine(dir, GameDlls.CardDllName), bngrw);
        File.WriteAllBytes(Path.Combine(dir, GameDlls.LmDllName), lmgrw);
        // [2026-12-06 integrity gate] this custom bngrw.dll is a local test reader here, so the cab passes the check and presence is sent
        File.WriteAllText(Path.Combine(c.Data, CardReaderTrust.OverrideFileName), "[\"" + ParityFixtures.ReaderFixtureSha + "\", \"" + Sha(bngrw) + "\"]");
        c.Rt.Games.Add(dir, "CAB1");
        var other = ParityFixtures.GameFolder(c.Dir, "CAB2");
        File.AppendAllText(Path.Combine(other, "config.ini"), "IpAddress=127.0.0.2\r\n");
        File.WriteAllBytes(Path.Combine(other, ExeFingerprints.HookDllName), Encoding.ASCII.GetBytes("not an official hook"));
        c.Rt.Games.Add(other, "CAB2");

        var card = FakeCard.Make(43);
        await ParityWebTests.CardIn(c, card);
        var want = Sha(File.ReadAllBytes(c.Rt.Hooks.ShippedDll));
        var map = c.Rt.Parity.HookKeyByCard();
        Assert.Equal(want, Assert.Single(map).Value);
        var n0 = mm.Snapshot().Count(x => x.Path == "/tag/presence");
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        await ParityWebTests.Until(() => mm.Snapshot().Count(x => x.Path == "/tag/presence") > n0);
        var bodies = mm.Snapshot().Where(x => x.Path == "/tag/presence").Select(x => JsonNode.Parse(x.Body)!).Where(b => b["name"] is not null).ToList();
        var body = bodies.Last();
        Assert.Equal(want, body["hookKey"]!.GetValue<string>());
        Assert.Contains(want, body["hookSha256"]!.GetValue<string>());                 // older matchmakers still get the list
        Assert.Equal(Sha(bngrw), body["cardDllKey"]!.GetValue<string>());
        Assert.Equal(Sha(lmgrw), body["lmDllKey"]!.GetValue<string>());
        foreach (var bad in new[] { dir, GameDlls.CardDllName, "EnableFullDevMenu" })
            Assert.DoesNotContain(bad, body["cardDllKey"]!.GetValue<string>() + body["lmDllKey"]!.GetValue<string>());
    }

    [Fact]
    public void Cached_hook_hash_matches_the_plain_one_and_reads_again_only_when_the_file_changes()
    {
        var dir = Directory.CreateTempSubdirectory("hookhash").FullName;
        try
        {
            var p = Path.Combine(dir, ExeFingerprints.HookDllName);
            Assert.Null(HookTrust.CachedHashOf(p));                                   // missing = null, like HashOf
            var a = Encoding.ASCII.GetBytes("hook build A");
            File.WriteAllBytes(p, a);
            Assert.Equal(HookTrust.HashOf(p), HookTrust.CachedHashOf(p));
            Assert.Equal(Sha(a), HookTrust.CachedHashOf(p));
            var b = Encoding.ASCII.GetBytes("hook build B!");                        // different size: read again
            File.WriteAllBytes(p, b);
            Assert.Equal(Sha(b), HookTrust.CachedHashOf(p));
            // a game that has the DLL open for reading (loaded) must not stop the hash
            using (new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                Assert.Equal(Sha(b), HookTrust.CachedHashOf(p));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Bngrw_hash_and_the_dev_menu_probe_share_one_read_and_only_re_read_when_the_file_changes()
    {
        var dir = Directory.CreateTempSubdirectory("gamedlls").FullName;
        try
        {
            var p = Path.Combine(dir, GameDlls.CardDllName);
            File.WriteAllBytes(p, new byte[64]);
            Assert.False(DevMenuSupport.DllKnowsKey(dir));
            var sha = GameDlls.CardSha256(dir);
            Assert.Equal(Sha(new byte[64]), sha);
            Assert.False(DevMenuSupport.DllKnowsKey(dir));          // same size and time: no second read needed
            var bytes = new byte[64]; Encoding.ASCII.GetBytes(DevMenuSupport.Key).CopyTo(bytes, 0);
            File.WriteAllBytes(p, bytes); File.SetLastWriteTimeUtc(p, DateTime.UtcNow.AddMinutes(5));
            Assert.True(DevMenuSupport.DllKnowsKey(dir));
            Assert.Equal(Sha(bytes), GameDlls.CardSha256(dir));
            File.Delete(p);
            Assert.Null(DevMenuSupport.DllKnowsKey(dir));
            Assert.Null(GameDlls.CardSha256(dir));
            Assert.Null(GameDlls.LmSha256(dir));                   // no lmgrw.dll
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Log_export_manifest_lists_bngrw_and_lmgrw_hashes_and_never_a_path()
    {
        var card = Sha(Encoding.ASCII.GetBytes("bngrw"));
        var lm = Sha(Encoding.ASCII.GetBytes("lmgrw"));
        var cabs = new[]
        {
            new Exvs2.CardServer.Web.LogExportCab("CAB1", "id", "/secret/path/CAB1", "abcd1234", "Windows (native)", CardDllSha256: card, LmDllSha256: lm),
            new Exvs2.CardServer.Web.LogExportCab("CAB2", "id2", "/secret/path/CAB2", null, null),
        };
        var plan = new Exvs2.CardServer.Web.LogExportPlan { Files = Array.Empty<Exvs2.CardServer.Web.LogExportItem>(), TotalBytes = 0, SystemInfo = "", FileName = "x.zip", Cabs = cabs };
        var man = Exvs2.CardServer.Web.ClientLogExport.ManifestText(plan);
        Assert.Contains("Hook DLLs:", man);
        Assert.Contains("Card reader DLLs (bngrw):", man);
        Assert.Contains("LM DLLs (lmgrw):", man);
        Assert.Contains("SHA-256 " + card, man);
        Assert.Contains("SHA-256 " + lm, man);
        Assert.Contains("(no " + GameDlls.CardDllName + ")", man);
        Assert.Contains("(no " + GameDlls.LmDllName + ")", man);
        Assert.DoesNotContain("/secret/path", man);
        var info = Exvs2.CardServer.Web.ClientLogExport.SystemInfoText(cabs, new Exvs2.CardServer.Web.LogExportOptions(), DateTimeOffset.UnixEpoch, null, "test");
        Assert.Contains("Card reader (bngrw):", info);
        Assert.Contains("LM library (lmgrw):", info);
        Assert.Contains(card, info);
        Assert.DoesNotContain("/secret/path", info);
    }

    [Fact]
    public void Every_play_button_asks_first_and_the_prompt_has_update_and_play_anyway()
    {
        string A(string n) => Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset(n)!);
        var app = A("app.js");
        Assert.Contains("async function playGate()", app);
        Assert.Contains("/api/op/play-check", app);
        Assert.Contains("\"Play anyway\"", app);
        Assert.Contains("text: \"Update\"", app);
        Assert.Contains("/api/op/hook/update-now", app);
        Assert.Contains("setTimeout(() => r(null), 1500)", app);                        // never holds Play up
        Assert.Contains("if (!await playGate()) return;\n        const r = await api(\"/api/op/cabs/play\"", app.Replace("\r\n", "\n"));
        Assert.Contains("playGate()", A("home.js"));
        Assert.Contains("playGate()", A("parity.js"));
    }

    private sealed class NotRunning : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private sealed class Running : ICabRunningCheck { public string? RunningIn(string folder) => "vsac29_Release.exe is running"; }
}
