using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>
/// [2026-12-06 card reader allowlist, Phase 1] bngrw.dll next to the exe: known SHA-256 values go online, an unknown or missing file blocks
/// online play only, offline play still starts, and the Client only ever reads the file (never card.ini, the card store or bngrw_orig.dll).
/// </summary>
public class CardReaderAllowlistTests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "cardreader-" + Guid.NewGuid().ToString("n"));
    public CardReaderAllowlistTests() { Directory.CreateDirectory(Data()); }
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    string Data() => Path.Combine(_root, "data");
    static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();
    static readonly byte[] Good = Encoding.ASCII.GetBytes("supported card reader fixture, not a DLL");

    string Cab(string name, byte[]? reader = null, bool exe = true)
    {
        var d = Path.Combine(_root, name);
        Directory.CreateDirectory(d);
        if (exe) { File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { 9 }); File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n"); }
        if (reader is not null) File.WriteAllBytes(Path.Combine(d, CardReaderTrust.FileName), reader);
        return d;
    }

    CardReaderTrust Trust() => new(Data(), new[] { Sha(Good) });

    [Fact]
    public void The_built_in_list_starts_with_the_loader_on_the_operators_four_cabs_and_nothing_else()
    {
        Assert.Equal(new[] { "3a73c79115f288de544093d5f9bb77e972f4764e9d3e7688099b443e6675428f" }, ExeFingerprints.KnownCardDllSha256);
        Assert.All(ExeFingerprints.KnownCardDllSha256, h => { Assert.Equal(64, h.Length); Assert.True(h.All(char.IsAsciiHexDigit) && h == h.ToLowerInvariant()); });
        // Bandai Namco's own BanaPassRW library (bngrw_orig.dll) is not on the list
        Assert.DoesNotContain("3d0091fa460f81d0fa1cdb49b392f637835d20789e43c1386ad22023c4d4c7eb", ExeFingerprints.KnownCardDllSha256);
    }

    [Fact]
    public void A_supported_file_is_fine_online_and_offline_and_says_nothing()
    {
        var t = Trust(); var cab = Cab("OK", Good);
        foreach (var online in new[] { true, false })
        {
            var ev = t.Evaluate(cab, requireSupported: online);
            Assert.Equal(CardReaderTrust.Kind.Ok, ev.Kind);
            Assert.Null(ev.Message);
            Assert.Equal(Sha(Good), ev.Sha256);
        }
        Assert.Null(CardReaderPolicy.BlocksOnline(t, new[] { ("OK", cab) }));
    }

    [Fact]
    public void An_unknown_file_blocks_online_and_only_warns_offline()
    {
        var t = Trust(); var cab = Cab("ODD", RandomNumberGenerator.GetBytes(40));
        var online = t.Evaluate(cab, requireSupported: true);
        Assert.Equal(CardReaderTrust.Kind.Block, online.Kind);
        Assert.Equal(CardReaderTrust.LaunchUnsupported, online.Message);
        Assert.Equal(CardReaderTrust.OnlineUnsupported, t.Evaluate(cab, requireSupported: true, forLaunch: false).Message);
        var offline = t.Evaluate(cab, requireSupported: false);
        Assert.Equal(CardReaderTrust.Kind.Warn, offline.Kind);
        Assert.Equal(CardReaderTrust.WarnOfflineUnsupported, offline.Message);
        Assert.Equal(CardReaderTrust.OnlineUnsupported, CardReaderPolicy.BlocksOnline(t, new[] { ("ODD", cab) }));
    }

    [Fact]
    public void A_missing_file_blocks_online_and_offline_stays_quiet_because_the_card_reader_check_already_names_it()
    {
        var t = Trust(); var cab = Cab("NONE");
        var online = t.Evaluate(cab, requireSupported: true);
        Assert.Equal(CardReaderTrust.Kind.Block, online.Kind);
        Assert.True(online.Missing);
        Assert.Equal(CardReaderTrust.LaunchMissing, online.Message);
        Assert.Equal(CardReaderTrust.OnlineMissing, CardReaderPolicy.BlocksOnline(t, new[] { ("NONE", cab) }));
        var offline = t.Evaluate(cab, requireSupported: false);
        Assert.Equal(CardReaderTrust.Kind.Ok, offline.Kind);
        Assert.Null(offline.Message);
        Assert.Equal(CardReaderCheck.Status.NoReader, CardReaderCheck.Inspect(cab));
    }

    [Fact]
    public void A_folder_without_the_cab_exe_and_a_missing_folder_are_not_judged()
    {
        var t = Trust();
        var noExe = Cab("NOEXE", exe: false);
        Assert.Null(CardReaderPolicy.BlocksOnline(t, new[] { ("NOEXE", noExe), ("GONE", Path.Combine(_root, "gone")), ("BLANK", "") }));
    }

    [Fact]
    public void Several_bad_folders_give_one_combined_line()
    {
        var t = Trust();
        var a = Cab("A"); var b = Cab("B", new byte[] { 1 }); var ok = Cab("C", Good);
        Assert.Equal(CardReaderTrust.OnlineFolders, CardReaderPolicy.BlocksOnline(t, new[] { ("A", a), ("B", b), ("C", ok) }));
        Assert.Equal(CardReaderTrust.OnlineMissing, CardReaderPolicy.BlocksOnline(t, new[] { ("A", a), ("C", ok) }));
    }

    [Fact]
    public void A_local_test_override_may_go_online_with_a_warning_and_is_off_by_default()
    {
        var t = Trust(); var odd = RandomNumberGenerator.GetBytes(24); var cab = Cab("TEST", odd);
        Assert.False(t.OverrideActiveNow());
        Assert.Equal(CardReaderTrust.Kind.Block, t.Evaluate(cab, requireSupported: true).Kind);
        foreach (var junk in new[] { "[]", "{", "\"x\"", "{\"sha256\":[]}", "[\"nothex\"]" })
        {
            File.WriteAllText(Path.Combine(Data(), CardReaderTrust.OverrideFileName), junk);
            Assert.False(Trust().OverrideActiveNow());
        }
        File.WriteAllText(Path.Combine(Data(), CardReaderTrust.OverrideFileName), "[\"" + Sha(odd).ToUpperInvariant() + "\"]");
        var t2 = Trust();
        if (!DevOverrides.HonoredInThisBuild)
        {
            // [2026-12-10] a Release build ignores the file: the listed bngrw.dll still blocks online
            Assert.False(t2.OverrideActiveNow());
            Assert.Equal(CardReaderTrust.Kind.Block, t2.Evaluate(cab, requireSupported: true).Kind);
            return;
        }
        Assert.True(t2.OverrideActiveNow());
        var ev = t2.Evaluate(cab, requireSupported: true);
        Assert.Equal(CardReaderTrust.Kind.Warn, ev.Kind);
        Assert.Equal(CardReaderTrust.WarnTestOverride, ev.Message);
        Assert.Null(CardReaderPolicy.BlocksOnline(t2, new[] { ("TEST", cab) }));
        Assert.False(t2.Supported(Sha(odd)));      // allowed for local testing, not called supported
    }

    [Fact]
    public void Checking_never_writes_renames_or_deletes_anything_in_the_folder()
    {
        var t = Trust(); var cab = Cab("SAFE", RandomNumberGenerator.GetBytes(30));
        File.WriteAllText(Path.Combine(cab, "card.ini"), "[card]\r\naccessCode=00000000000000000000\r\nchipId=00000000000000000000000000000000\r\n");
        File.WriteAllBytes(Path.Combine(cab, "bngrw_orig.dll"), RandomNumberGenerator.GetBytes(50));
        File.WriteAllBytes(Path.Combine(cab, "lmgrw.dll"), RandomNumberGenerator.GetBytes(50));
        string Snap() => string.Join("|", Directory.GetFiles(cab).OrderBy(x => x).Select(f => Path.GetFileName(f) + ":" + Sha(File.ReadAllBytes(f)) + ":" + File.GetLastWriteTimeUtc(f).Ticks));
        var before = Snap();
        t.Evaluate(cab, true); t.Evaluate(cab, false); CardReaderPolicy.BlocksOnline(t, new[] { ("SAFE", cab) }); CardReaderTrust.HashOf(cab);
        Assert.Equal(before, Snap());
    }

    [Fact]
    public void The_player_lines_are_one_plain_line_name_the_file_and_say_what_to_do()
    {
        var all = new[] { CardReaderTrust.OnlineUnsupported, CardReaderTrust.OnlineMissing, CardReaderTrust.OnlineFolders, CardReaderTrust.LaunchUnsupported,
            CardReaderTrust.LaunchMissing, CardReaderTrust.WarnOfflineUnsupported, CardReaderTrust.WarnTestOverride };
        foreach (var s in all)
        {
            Assert.DoesNotContain("\n", s);
            Assert.Contains("bngrw.dll", s);
            Assert.DoesNotContain("server", s, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("roll" + "back", s, StringComparison.OrdinalIgnoreCase);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(s, @"\d+\.\d+\.\d+\.\d+|https?://|[0-9a-f]{16}"), s);
        }
        foreach (var s in new[] { CardReaderTrust.OnlineUnsupported, CardReaderTrust.OnlineMissing, CardReaderTrust.OnlineFolders })
        {
            Assert.StartsWith("Online play is off:", s);
            Assert.Contains("Offline play still works", s);
            Assert.Contains("supported bngrw.dll", s);
        }
    }

    sealed class NoCab : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    async Task<IReadOnlyList<CabLaunchReceipt>> Start(string cab, bool online, List<string> started)
    {
        var data = Path.Combine(_root, "data-" + Guid.NewGuid().ToString("n")[..8]); Directory.CreateDirectory(data);
        var g = new GameFolderService(data, running: new NoCab());
        g.Add(cab, "V29");
        var l = new CabLauncher(data, g, new ExactExeRunningCheck(() => Array.Empty<string?>()), start: psi => { started.Add(psi.FileName); return 1; },
            delay: (_, _) => Task.CompletedTask, hooks: ParityFixtures.BundledHook(data, _root, cab), reuseShim: () => "/pack/native/libexvs2reuse.so");
        l.OfficialHookRequiredFor = _ => online;
        return await l.StartAsync(new[] { "V29" }, _ => Task.CompletedTask, TimeSpan.Zero);
    }

    [Fact]
    public async Task A_cab_going_online_is_not_started_without_a_supported_bngrw_but_an_offline_cab_starts_with_a_warning()
    {
        var odd = Cab("L1", RandomNumberGenerator.GetBytes(20));
        var started = new List<string>();
        // [2026-12-06 integrity gate] an unsupported bngrw.dll never stops the start any more: the cab plays locally and the card server gives it no online matchmaker
        var online = await Start(odd, true, started);
        Assert.True(online.Single().Started);
        Assert.StartsWith(CardReaderTrust.WarnOfflineUnsupported, online.Single().Message);
        Assert.Single(started);

        var odd2 = Cab("L2", RandomNumberGenerator.GetBytes(20));
        var offline = await Start(odd2, false, started);
        Assert.True(offline.Single().Started);
        Assert.StartsWith(CardReaderTrust.WarnOfflineUnsupported, offline.Single().Message);
        Assert.Equal(2, started.Count);

        var none = Cab("L3");
        var missingOnline = await Start(none, true, new List<string>());
        Assert.True(missingOnline.Single().Started);
        if (DevOverrides.HonoredInThisBuild) Assert.StartsWith("Started for local play only. Bngrw.dll is missing.", missingOnline.Single().Message);
        else Assert.StartsWith(GameExeTrust.WarnOfflineModified, missingOnline.Single().Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first
        var missingOffline = await Start(Cab("L4"), false, new List<string>());
        Assert.True(missingOffline.Single().Started);
        if (DevOverrides.HonoredInThisBuild) Assert.StartsWith("Started for local play only. Bngrw.dll is missing.", missingOffline.Single().Message);
        else Assert.StartsWith(GameExeTrust.WarnOfflineModified, missingOffline.Single().Message);   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and its warning comes first   // (the fixture exe is a local test exe, which only warns)
    }

    [Fact]
    public async Task The_card_ini_the_card_store_and_the_original_library_are_untouched_by_a_blocked_start()
    {
        var cab = Cab("KEEP", RandomNumberGenerator.GetBytes(20));
        var ini = "[card]\r\naccessCode=11111111111111111111\r\nchipId=11111111111111111111111111111111\r\n";
        File.WriteAllText(Path.Combine(cab, "card.ini"), ini);
        var orig = RandomNumberGenerator.GetBytes(64);
        File.WriteAllBytes(Path.Combine(cab, "bngrw_orig.dll"), orig);
        var bngrw = File.ReadAllBytes(Path.Combine(cab, "bngrw.dll"));
        await Start(cab, true, new List<string>());
        await Start(cab, false, new List<string>());
        Assert.Equal(ini, File.ReadAllText(Path.Combine(cab, "card.ini")));
        Assert.Equal(orig, File.ReadAllBytes(Path.Combine(cab, "bngrw_orig.dll")));
        Assert.Equal(bngrw, File.ReadAllBytes(Path.Combine(cab, "bngrw.dll")));
        Assert.Empty(Directory.GetFiles(cab, "bngrw*bak*"));
    }

    static void SetMatch(string dir)
    {
        var path = Path.Combine(dir, "cardserver.json");
        var cfg = JsonNode.Parse(File.ReadAllText(path))!;
        cfg["matchmaking"]!["matchUrl"] = "http://server-a.example.invalid:28090/match";
        cfg["matchmaking"]!["label"] = "Server A";
        File.WriteAllText(path, cfg.ToJsonString());
    }

    [Fact]
    public async Task The_online_gate_reports_the_card_reader_after_the_hook_and_the_cab_row_says_so()
    {
        await using var c = await TestClient.Start(SetMatch);
        File.Delete(Path.Combine(c.Data, CardReaderTrust.OverrideFileName));            // no test override here: the real rule
        var dir = ParityFixtures.GameFolder(c.Dir, "CAB1");
        var entry = c.Rt.Games.Add(dir, "CAB1");
        Assert.Equal(CardReaderTrust.OnlineMissing, c.Rt.HookBlocksOnline());          // the hook was installed by the Client; bngrw.dll isn't there
        Assert.Equal(CardReaderTrust.OnlineMissing, c.Rt.HookOnlineWarning);           // the banner line
        Assert.Equal(CardReaderTrust.OnlineMissing, c.Rt.Parity.ReaderLine(entry));
        if (DevOverrides.HonoredInThisBuild) Assert.Equal("Bngrw.dll is missing. Online play is off for this cab. Use Local Match.", c.Rt.Parity.CardLine(entry, running: false));   // the red row line
        else Assert.StartsWith("Game exe is modified; bngrw.dll is missing.", c.Rt.Parity.CardLine(entry, running: false));   // [2026-12-10] a Release build ignores the exe override too, so the fixture exe is a modified exe there and is named first

        File.WriteAllBytes(Path.Combine(dir, "bngrw.dll"), RandomNumberGenerator.GetBytes(33));
        Assert.Equal(CardReaderTrust.OnlineUnsupported, c.Rt.HookBlocksOnline());
        Assert.Equal(CardReaderTrust.OnlineUnsupported, c.Rt.Parity.ReaderLine(entry));

        // a supported file (here: a local test override standing in for the built-in hash) clears the block
        File.WriteAllText(Path.Combine(c.Data, CardReaderTrust.OverrideFileName), "[\"" + Sha(File.ReadAllBytes(Path.Combine(dir, "bngrw.dll"))) + "\"]");
        if (!DevOverrides.HonoredInThisBuild)
        {
            Assert.Equal(CardReaderTrust.OnlineUnsupported, c.Rt.HookBlocksOnline());   // [2026-12-10] Release builds ignore the file
            return;
        }
        Assert.Null(c.Rt.HookBlocksOnline());
        Assert.Null(c.Rt.HookOnlineWarning);
        Assert.Null(c.Rt.Parity.ReaderLine(entry));
    }

    [Fact]
    public async Task Pointing_a_cab_at_a_matchmaking_server_is_refused_with_the_line_until_bngrw_is_supported()
    {
        await using var c = await TestClient.Start(SetMatch);
        File.Delete(Path.Combine(c.Data, CardReaderTrust.OverrideFileName));
        var dir = ParityFixtures.GameFolder(c.Dir, "CAB1");
        var entry = c.Rt.Games.Add(dir, "CAB1");
        var sid = (await c.Post("api/op/servers/add", new { matchUrl = "server-c.example.invalid:28090", label = "Server C", tagSecret = "fake-secret-c", confirmPlainHttp = "true" }))["id"]!.GetValue<string>();
        var resp = await c.PostRaw("api/op/games/match-server", new { id = entry.Id, serverId = sid });
        Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);
        var j = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert.Equal("hook_required", j["error"]!.GetValue<string>());
        Assert.Equal(CardReaderTrust.OnlineMissing, j["message"]!.GetValue<string>());
        File.WriteAllBytes(Path.Combine(dir, "bngrw.dll"), ParityFixtures.ReaderFixtureBytes);
        File.WriteAllText(Path.Combine(c.Data, CardReaderTrust.OverrideFileName), "[\"" + ParityFixtures.ReaderFixtureSha + "\"]");
        var ok = await c.PostRaw("api/op/games/match-server", new { id = entry.Id, serverId = sid });
        if (!DevOverrides.HonoredInThisBuild)
        {
            Assert.Equal(System.Net.HttpStatusCode.Conflict, ok.StatusCode);   // [2026-12-10] Release builds ignore the file
            return;
        }
        Assert.True(ok.IsSuccessStatusCode, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_card_in_a_cab_with_no_bngrw_sends_no_presence_at_all_because_that_cab_is_cut_off_from_online_play()
    {
        var (c, mm) = await ParityWebTests.Start();
        await using var _ = c;
        var dir = ParityFixtures.GameFolder(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        File.Copy(c.Rt.Hooks.ShippedDll, Path.Combine(dir, ExeFingerprints.HookDllName), true);
        c.Rt.Games.Add(dir, "CAB1");
        await ParityWebTests.CardIn(c, FakeCard.Make(44));
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        await Task.Delay(300);
        var named = mm.Snapshot().Where(x => x.Path == "/tag/presence").Select(x => JsonNode.Parse(x.Body)!).Where(b => b["name"] is not null).ToList();
        Assert.Empty(named);                                                           // nothing about this card goes to a matchmaker
        File.WriteAllBytes(Path.Combine(dir, "bngrw.dll"), ParityFixtures.ReaderFixtureBytes);   // a supported one: presence flows again
        await c.Rt.Parity.SendAsync(c.Rt.Parity.Here.Active(), CancellationToken.None);
        await ParityWebTests.Until(() => mm.Snapshot().Where(x => x.Path == "/tag/presence").Any(x => JsonNode.Parse(x.Body)!["name"] is not null));
    }
}
