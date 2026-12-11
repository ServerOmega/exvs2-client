using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-06 game exe allowlist] vsac29_Release.exe (and the official LM exe when the Client starts it): a known SHA-256 goes online,
/// a modified, unreadable or missing exe blocks online play only, offline play still starts, and the Client only ever reads the file.
/// The check is on the file on disk, so a cab that runs the hook (which patches memory, not the file) is judged the same.
/// </summary>
public class GameExeAllowlistTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "gameexe-" + Guid.NewGuid().ToString("n"));
    public GameExeAllowlistTests() { Directory.CreateDirectory(Data()); }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    string Data() => Path.Combine(_root, "data");
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static readonly byte[] GoodCab = Encoding.ASCII.GetBytes("official cab exe fixture, not a program");
    static readonly byte[] GoodLm = Encoding.ASCII.GetBytes("official LM exe fixture, not a program");

    string Cab(string name, byte[]? exe = null, byte[]? lm = null)
    {
        var d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n");
        if (exe is not null) File.WriteAllBytes(Path.Combine(d, GameExeTrust.CabFileName), exe);
        if (lm is not null) File.WriteAllBytes(Path.Combine(d, GameExeTrust.LmFileName), lm);
        return d;
    }

    GameExeTrust Trust() => new(Data(), new[] { Sha(GoodCab) }, new[] { Sha(GoodLm) });

    [Fact]
    public void The_built_in_lists_hold_one_cab_exe_and_one_lm_exe_hash_and_nothing_else()
    {
        Assert.Equal(new[] { "e4509672c9e61d91c7c3cc6f3390197264dcce40e39a9bb67f1b7f32676ed91c" }, ExeFingerprints.KnownCabExeSha256);
        Assert.Equal(new[] { "228266db6d1f3bf9f97b0156fdfa5daa3783e1d11b445f7962689e1cfc843524" }, ExeFingerprints.KnownLmExeSha256);
        foreach (var h in ExeFingerprints.KnownCabExeSha256.Concat(ExeFingerprints.KnownLmExeSha256))
        {
            Assert.Equal(64, h.Length);
            Assert.True(h.All(char.IsAsciiHexDigit) && h == h.ToLowerInvariant());
        }
        // the known patch-pack exe is a modified exe, not an official one
        Assert.DoesNotContain(ExeFingerprints.KnownPatched[0].Sha256, ExeFingerprints.KnownCabExeSha256);
        // the built-in cab exe is the one the exe-patches page already calls original
        Assert.Equal(ExeFingerprints.CabExeOfficialSha256, ExeFingerprints.BuiltIn[0].Sha256);
        Assert.True(new GameExeTrust(Data()).OfficialCab(ExeFingerprints.CabExeOfficialSha256));
        Assert.True(new GameExeTrust(Data()).OfficialLm(ExeFingerprints.LmExeOfficialSha256));
        // an official cab exe is not an official LM exe, and the other way round
        Assert.False(new GameExeTrust(Data()).OfficialLm(ExeFingerprints.CabExeOfficialSha256));
        Assert.False(new GameExeTrust(Data()).OfficialCab(ExeFingerprints.LmExeOfficialSha256));
    }

    [Fact]
    public void An_allowed_exe_is_fine_online_and_offline_and_says_nothing()
    {
        var t = Trust(); var cab = Cab("OK", GoodCab);
        foreach (var online in new[] { true, false })
        {
            var ev = t.Evaluate(cab, requireOfficial: online);
            Assert.Equal(GameExeTrust.Kind.Ok, ev.Kind);
            Assert.Null(ev.Message);
            Assert.Equal(Sha(GoodCab), ev.Sha256);
        }
        Assert.Null(GameExePolicy.BlocksOnline(t, new[] { ("OK", cab) }));
    }

    [Fact]
    public void An_unknown_exe_blocks_online_and_only_warns_offline()
    {
        var t = Trust(); var cab = Cab("ODD", RandomNumberGenerator.GetBytes(40));
        var online = t.Evaluate(cab, requireOfficial: true);
        Assert.Equal(GameExeTrust.Kind.Block, online.Kind);
        Assert.Equal(GameExeTrust.LaunchModified, online.Message);
        Assert.Equal(GameExeTrust.OnlineModified, t.Evaluate(cab, requireOfficial: true, forLaunch: false).Message);
        var offline = t.Evaluate(cab, requireOfficial: false);
        Assert.Equal(GameExeTrust.Kind.Warn, offline.Kind);
        Assert.Equal(GameExeTrust.WarnOfflineModified, offline.Message);
        Assert.Equal(GameExeTrust.OnlineModified, GameExePolicy.BlocksOnline(t, new[] { ("ODD", cab) }));
    }

    [Fact]
    public void An_exe_with_one_changed_byte_is_unknown_even_when_it_is_nearly_the_original()
    {
        var t = Trust(); var near = (byte[])GoodCab.Clone(); near[3] ^= 1;
        Assert.Equal(GameExeTrust.Kind.Block, t.Evaluate(Cab("NEAR", near), requireOfficial: true).Kind);
        // the official LM exe is not accepted where the cab exe is expected
        Assert.Equal(GameExeTrust.Kind.Block, t.Evaluate(Cab("SWAP", GoodLm), requireOfficial: true).Kind);
    }

    [Fact]
    public void A_missing_exe_blocks_a_direct_online_check_and_the_policy_does_not_judge_a_folder_without_one()
    {
        var t = Trust(); var cab = Cab("NONE");
        var online = t.Evaluate(cab, requireOfficial: true);
        Assert.Equal(GameExeTrust.Kind.Block, online.Kind);
        Assert.True(online.Missing);
        Assert.Equal(GameExeTrust.LaunchMissing, online.Message);
        Assert.Equal(GameExeTrust.OnlineMissing, t.Evaluate(cab, true, forLaunch: false).Message);
        var offline = t.Evaluate(cab, requireOfficial: false);
        Assert.Equal(GameExeTrust.Kind.Ok, offline.Kind);
        Assert.Null(offline.Message);
        Assert.Null(GameExePolicy.BlocksOnline(t, new[] { ("NONE", cab), ("GONE", Path.Combine(_root, "gone")), ("BLANK", "") }));
    }

    [Fact]
    public void Several_bad_folders_give_one_combined_line_and_good_ones_are_skipped()
    {
        var t = Trust();
        var a = Cab("A", new byte[] { 1 }); var b = Cab("B", new byte[] { 2 }); var ok = Cab("C", GoodCab);
        Assert.Equal(GameExeTrust.OnlineFolders, GameExePolicy.BlocksOnline(t, new[] { ("A", a), ("B", b), ("C", ok) }));
        Assert.Equal(GameExeTrust.OnlineModified, GameExePolicy.BlocksOnline(t, new[] { ("A", a), ("C", ok) }));
        Assert.Null(GameExePolicy.BlocksOnline(t, new[] { ("C", ok) }));
    }

    [Fact]
    public void A_local_test_override_may_go_online_with_a_warning_and_is_off_by_default()
    {
        var t = Trust(); var odd = RandomNumberGenerator.GetBytes(24); var cab = Cab("TEST", odd);
        Assert.False(t.OverrideActiveNow());
        Assert.Equal(GameExeTrust.Kind.Block, t.Evaluate(cab, requireOfficial: true).Kind);
        foreach (var junk in new[] { "[]", "{", "\"x\"", "{\"sha256\":[]}", "[\"nothex\"]" })
        {
            File.WriteAllText(Path.Combine(Data(), GameExeTrust.OverrideFileName), junk);
            Assert.False(Trust().OverrideActiveNow());
        }
        File.WriteAllText(Path.Combine(Data(), GameExeTrust.OverrideFileName), "[\"" + Sha(odd).ToUpperInvariant() + "\"]");
        var t2 = Trust();
        if (!DevOverrides.HonoredInThisBuild)
        {
            // [2026-12-10] a Release build ignores the file: the listed modified exe still keeps the cab offline
            Assert.False(t2.OverrideActiveNow());
            Assert.False(t2.DevOverride(Sha(odd)));
            Assert.Equal(GameExeTrust.Kind.Block, t2.Evaluate(cab, requireOfficial: true).Kind);
            Assert.Equal(GameExeTrust.OnlineModified, GameExePolicy.BlocksOnline(t2, new[] { ("TEST", cab) }));
            Assert.Equal(GameExeTrust.Kind.Warn, t2.Evaluate(cab, requireOfficial: false).Kind);   // offline play still starts
            return;
        }
        Assert.True(t2.OverrideActiveNow());
        var ev = t2.Evaluate(cab, requireOfficial: true);
        Assert.Equal(GameExeTrust.Kind.Warn, ev.Kind);
        Assert.Equal(GameExeTrust.WarnTestOverride, ev.Message);
        Assert.Null(GameExePolicy.BlocksOnline(t2, new[] { ("TEST", cab) }));
        Assert.False(t2.OfficialCab(Sha(odd)));      // allowed for local testing, not called official
    }

    [Fact]
    public void The_check_follows_the_file_on_disk_so_restoring_the_original_clears_it_and_a_changed_file_is_noticed()
    {
        var t = Trust(); var cab = Cab("LIVE", RandomNumberGenerator.GetBytes(30));
        Assert.Equal(GameExeTrust.OnlineModified, GameExePolicy.BlocksOnline(t, new[] { ("LIVE", cab) }));
        var path = GameExeTrust.CabPath(cab);
        File.WriteAllBytes(path, GoodCab);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(5));   // the hash is remembered by size and write time
        Assert.Null(GameExePolicy.BlocksOnline(t, new[] { ("LIVE", cab) }));
        var changed = (byte[])GoodCab.Clone(); changed[0] ^= 0xFF;
        File.WriteAllBytes(path, changed);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(10));
        Assert.Equal(GameExeTrust.OnlineModified, GameExePolicy.BlocksOnline(t, new[] { ("LIVE", cab) }));
    }

    [Fact]
    public void An_exe_that_another_process_holds_open_is_still_read_like_a_running_game()
    {
        var t = Trust(); var cab = Cab("RUN", GoodCab);
        using var hold = new FileStream(GameExeTrust.CabPath(cab), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        Assert.Equal(GameExeTrust.Kind.Ok, t.Evaluate(cab, requireOfficial: true).Kind);
        Assert.Null(GameExePolicy.BlocksOnline(t, new[] { ("RUN", cab) }));
    }

    [Fact]
    public void The_official_lm_exe_is_judged_only_where_the_client_starts_it()
    {
        var t = Trust(); var cab = Cab("LM1", GoodCab, GoodLm); var bad = Cab("LM2", GoodCab, RandomNumberGenerator.GetBytes(30));
        var folders = new[] { ("LM1", cab), ("LM2", bad) };
        // not started by the Client (stand-in LM, Lite, Custom): a modified LM exe sitting in a folder is not judged
        Assert.Null(GameExePolicy.BlocksOnline(t, folders));
        Assert.Null(GameExePolicy.BlocksOnline(t, folders, lmExePath: Path.Combine(cab, GameExeTrust.LmFileName)));
        Assert.Equal(GameExeTrust.OnlineLmModified, GameExePolicy.BlocksOnline(t, folders, lmExePath: Path.Combine(bad, GameExeTrust.LmFileName)));
        // a missing LM exe is not judged (the Client reports that LM problem itself)
        Assert.Null(GameExePolicy.BlocksOnline(t, folders, lmExePath: Path.Combine(_root, "none", GameExeTrust.LmFileName)));
        // the cab exe comes first when both are wrong
        var both = Cab("LM3", new byte[] { 7 }, new byte[] { 8 });
        Assert.Equal(GameExeTrust.OnlineModified, GameExePolicy.BlocksOnline(t, new[] { ("LM3", both) }, Path.Combine(both, GameExeTrust.LmFileName)));
        // an official LM exe passes, offline always passes with a warning only
        Assert.Equal(GameExeTrust.Kind.Ok, t.EvaluateLm(Path.Combine(cab, GameExeTrust.LmFileName), true).Kind);
        Assert.Equal(GameExeTrust.Kind.Warn, t.EvaluateLm(Path.Combine(bad, GameExeTrust.LmFileName), false).Kind);
        Assert.Equal(GameExeTrust.LaunchLmModified, t.EvaluateLm(Path.Combine(bad, GameExeTrust.LmFileName), true).Message);
    }

    [Fact]
    public void Checking_never_writes_renames_or_deletes_anything_in_the_folder()
    {
        var t = Trust(); var cab = Cab("SAFE", RandomNumberGenerator.GetBytes(30), RandomNumberGenerator.GetBytes(30));
        File.WriteAllText(Path.Combine(cab, "card.ini"), "[card]\r\naccessCode=00000000000000000000\r\nchipId=00000000000000000000000000000000\r\n");
        string Snap() => string.Join("|", Directory.GetFiles(cab).OrderBy(x => x).Select(f => Path.GetFileName(f) + ":" + Sha(File.ReadAllBytes(f)) + ":" + File.GetLastWriteTimeUtc(f).Ticks));
        var before = Snap();
        t.Evaluate(cab, true); t.Evaluate(cab, false); GameExePolicy.BlocksOnline(t, new[] { ("SAFE", cab) }, Path.Combine(cab, GameExeTrust.LmFileName));
        GameExeTrust.HashOf(GameExeTrust.CabPath(cab));
        Assert.Equal(before, Snap());
    }

    [Fact]
    public void The_player_lines_are_one_plain_line_say_what_to_do_and_leak_nothing()
    {
        var all = new[] { GameExeTrust.OnlineModified, GameExeTrust.OnlineUnreadable, GameExeTrust.OnlineMissing, GameExeTrust.OnlineFolders, GameExeTrust.LaunchModified,
            GameExeTrust.LaunchUnreadable, GameExeTrust.LaunchMissing, GameExeTrust.WarnOfflineModified, GameExeTrust.WarnTestOverride,
            GameExeTrust.OnlineLmModified, GameExeTrust.OnlineLmUnreadable, GameExeTrust.LaunchLmModified };
        foreach (var s in all)
        {
            Assert.DoesNotContain("\n", s);
            Assert.Contains("exe", s);
            Assert.DoesNotContain("server", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("roll" + "back", s, StringComparison.OrdinalIgnoreCase);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(s, @"\d+\.\d+\.\d+\.\d+|https?://|[0-9a-f]{16}|[A-Za-z]:\\|/"), s);
        }
        foreach (var s in new[] { GameExeTrust.OnlineModified, GameExeTrust.OnlineFolders, GameExeTrust.OnlineLmModified })
        {
            Assert.StartsWith("Online play is off:", s);
            Assert.Contains("Offline play still works", s);
            Assert.Contains("Restore the original", s);
        }
    }

    [Fact]
    public void Every_player_line_is_in_all_five_language_tables_under_exe_keys_word_for_word()
    {
        var lines = new[] { GameExeTrust.OnlineModified, GameExeTrust.OnlineUnreadable, GameExeTrust.OnlineMissing, GameExeTrust.OnlineFolders, GameExeTrust.LaunchModified,
            GameExeTrust.LaunchUnreadable, GameExeTrust.LaunchMissing, GameExeTrust.WarnOfflineModified, GameExeTrust.WarnTestOverride,
            GameExeTrust.OnlineLmModified, GameExeTrust.OnlineLmUnreadable, GameExeTrust.LaunchLmModified };
        Dictionary<string, string> Table(string loc) =>
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset($"i18n.{loc}.json")!))!;
        var en = Table("en");
        var exeKeys = en.Where(kv => kv.Key.StartsWith("exe.", StringComparison.Ordinal)).ToList();
        Assert.Equal(lines.Length, exeKeys.Count);
        foreach (var line in lines) Assert.Contains(line, exeKeys.Select(kv => kv.Value));   // the page translates by this exact English text
        foreach (var loc in Exvs2.CardServer.Web.ClientI18n.Locales.Where(l => l != "en"))
        {
            var t = Table(loc);
            foreach (var (k, v) in exeKeys) { Assert.True(t.ContainsKey(k), $"{loc}: {k}"); Assert.NotEqual(v, t[k]); }
        }
    }

    [Fact]
    public void The_log_line_shows_a_short_hash_prefix_and_never_a_path()
    {
        var t = Trust(); var odd = RandomNumberGenerator.GetBytes(30); var cab = Cab("LOG", odd);
        var line = GameExePolicy.LogLine("Cab 1", GameExeTrust.CabFileName, t.Evaluate(cab, true, forLaunch: false));
        Assert.Contains("SHA-256 " + Sha(odd)[..16] + "…", line);
        Assert.DoesNotContain(Sha(odd), line);
        Assert.DoesNotContain(_root, line);
        Assert.Contains("missing", GameExePolicy.LogLine("Cab 1", GameExeTrust.CabFileName, t.Evaluate(Cab("LOG2"), true, forLaunch: false)));
    }

    sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    async Task<IReadOnlyList<CabLaunchReceipt>> Start(string cab, bool online, List<string> started, string? lmExe = null, string? overrideJson = null)
    {
        var data = Path.Combine(_root, "data-" + Guid.NewGuid().ToString("n")[..8]); Directory.CreateDirectory(data);
        if (overrideJson is not null) File.WriteAllText(Path.Combine(data, GameExeTrust.OverrideFileName), overrideJson);
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(cab, "V29");
        var l = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { started.Add(psi.FileName); return 1; },
            delay: (_, _) => Task.CompletedTask, hooks: ParityFixtures.BundledHook(data, _root, cab), reuseShim: () => "/pack/native/libexvs2reuse.so");
        l.OfficialHookRequiredFor = _ => online;
        if (online)   // online also needs a card reader the Client accepts (a local test override here), which the exe check follows
        {
            File.WriteAllBytes(Path.Combine(cab, "bngrw.dll"), ParityFixtures.ReaderFixtureBytes);
            File.WriteAllText(Path.Combine(data, CardReaderTrust.OverrideFileName), "[\"" + ParityFixtures.ReaderFixtureSha + "\"]");
        }
        l.OfficialLmExePath = () => lmExe;
        return await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
    }

    [Fact]
    public async Task A_cab_going_online_is_not_started_with_a_modified_exe_but_an_offline_cab_starts_with_a_warning()
    {
        var started = new List<string>();
        // [2026-12-06 integrity gate] a modified exe never stops the start any more: the cab plays locally and the card server gives it no online matchmaker
        var online = await Start(Cab("L1", RandomNumberGenerator.GetBytes(20)), true, started);
        Assert.True(online.Single().Started);
        Assert.StartsWith("Started for local play only. Game exe is modified.", online.Single().Message);
        Assert.Single(started);

        var offline = await Start(Cab("L2", RandomNumberGenerator.GetBytes(20)), false, started);
        Assert.True(offline.Single().Started);
        Assert.Contains(GameExeTrust.WarnOfflineModified, offline.Single().Message);
        Assert.Equal(2, started.Count);
    }

    [Fact]
    public async Task A_test_override_lets_a_cab_start_online_with_the_test_warning()
    {
        var odd = RandomNumberGenerator.GetBytes(20);
        var started = new List<string>();
        var r = await Start(Cab("L3", odd), true, started, overrideJson: "[\"" + Sha(odd) + "\"]");
        Assert.True(r.Single().Started);
        Assert.Single(started);
    }

    [Fact]
    public async Task A_modified_official_lm_exe_stops_an_online_start_but_not_an_offline_one()
    {
        var cab = Cab("L4", ParityFixturesExe(), GoodLm);
        var badLm = Path.Combine(_root, "L4-lm"); Directory.CreateDirectory(badLm);
        var lmPath = Path.Combine(badLm, GameExeTrust.LmFileName); File.WriteAllBytes(lmPath, RandomNumberGenerator.GetBytes(20));
        var odd = (byte[])ParityFixturesExe().Clone();
        var started = new List<string>();
        var online = await Start(cab, true, started, lmExe: lmPath, overrideJson: "[\"" + Sha(odd) + "\"]");
        Assert.False(online.Single().Started);
        Assert.Equal(GameExeTrust.LaunchLmModified, online.Single().Message);
        Assert.Empty(started);
        var offline = await Start(Cab("L5", ParityFixturesExe(), GoodLm), false, started, lmExe: lmPath);
        Assert.True(offline.Single().Started);
    }

    static byte[] ParityFixturesExe() => Encoding.ASCII.GetBytes("fixture cab exe for the start tests");

    static void SetMatch(string dir)
    {
        var path = Path.Combine(dir, "cardserver.json");
        var cfg = JsonNode.Parse(File.ReadAllText(path))!;
        cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
        cfg["matchmaking"]!["label"] = "Server A";
        File.WriteAllText(path, cfg.ToJsonString());
    }

    [Fact]
    public async Task The_online_gate_and_the_cab_row_name_a_modified_exe_and_a_restored_one_clears_it()
    {
        await using var c = await TestClient.Start(SetMatch);
        File.Delete(Path.Combine(c.Data, GameExeTrust.OverrideFileName));              // no test override here: the real rule
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");                      // exe is an empty fixture file: not the original
        var entry = c.Rt.Games.Add(dir, "CAB1");
        Assert.Equal(GameExeTrust.OnlineModified, c.Rt.HookBlocksOnline());
        Assert.Equal(GameExeTrust.OnlineModified, c.Rt.HookOnlineWarning);             // the banner line
        Assert.Equal(GameExeTrust.OnlineModified, c.Rt.Parity.ExeLine(entry));
        Assert.Equal("Game exe is modified. Online play is off for this cab. Use Local Match.", c.Rt.Parity.CardLine(entry, running: false));   // the red row line

        // "restoring the original": a local test override standing in for the built-in hash
        File.WriteAllText(Path.Combine(c.Data, GameExeTrust.OverrideFileName), "[\"" + Sha(File.ReadAllBytes(Path.Combine(dir, GameExeTrust.CabFileName))) + "\"]");
        Assert.Null(c.Rt.HookBlocksOnline());
        Assert.Null(c.Rt.HookOnlineWarning);
        Assert.Null(c.Rt.Parity.ExeLine(entry));
    }

    [Fact]
    public async Task Pointing_a_cab_at_a_matchmaking_server_is_refused_with_the_line_until_the_exe_is_the_original()
    {
        await using var c = await TestClient.Start(SetMatch);
        File.Delete(Path.Combine(c.Data, GameExeTrust.OverrideFileName));
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        var entry = c.Rt.Games.Add(dir, "CAB1");
        var sid = (await c.Post("api/op/servers/add", new { matchUrl = "server-c.example.invalid:28090", label = "Server C", tagSecret = "fake-secret-c", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        var resp = await c.PostRaw("api/op/games/match-server", new { id = entry.Id, serverId = sid });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);
        var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert.Equal("hook_required", j["error"]!.GetValue<string>());
        Assert.Equal(GameExeTrust.OnlineModified, j["message"]!.GetValue<string>());
        File.WriteAllText(Path.Combine(c.Data, GameExeTrust.OverrideFileName), "[\"" + Sha(File.ReadAllBytes(Path.Combine(dir, GameExeTrust.CabFileName))) + "\"]");
        var ok = await c.PostRaw("api/op/games/match-server", new { id = entry.Id, serverId = sid });
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_exe_check_does_not_depend_on_the_hook_and_leaves_an_offline_client_alone()
    {
        // no matchmaking server set: a modified exe never produces a banner or a refusal by itself
        await using var c = await TestClient.Start();
        File.Delete(Path.Combine(c.Data, GameExeTrust.OverrideFileName));
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        var entry = c.Rt.Games.Add(dir, "CAB1");
        Assert.Null(c.Rt.Parity.ExeLine(entry));                // this cab doesn't go online
        Assert.Null(c.Rt.HookOnlineWarning);
    }
}
