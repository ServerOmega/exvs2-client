using System.Text;
using System.Text.Json.Nodes;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-15] Every Client start puts the netcode settings (hook ini netcode keys and the dev menu input latency) back to exactly
/// the standard template; a cab whose settings still differ plays offline (offline cab mode); and a big red banner names each difference.</summary>
public sealed class NetcodeLaunchResetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-netlaunch-" + Guid.NewGuid().ToString("N"));
    public NetcodeLaunchResetTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private string Dir(string name) { var d = Path.Combine(_root, name + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Get(string cab, string key) => IniText.Parse(File.ReadAllBytes(Ini(cab))).Get("hook", key) ?? "(missing)";
    private static string Template() => HookDllSettings.DefaultIni(lockNetcode: true);

    // MicroDupSendMs turned off (the player from the 2026-12-14 report), StallTrigger changed, and the HolePunch line deleted
    private static string Stale() => Template()
        .Replace("\nMicroDupSendMs=auto\r\n", "\nMicroDupSendMs=0\r\n")
        .Replace("\nStallTrigger=4\r\n", "\nStallTrigger=8\r\n")
        .Replace("\nHolePunch=1\r\n", "\n");

    private static void WriteTestMode(string folder, int keyDelay)
    {
        var storage = new JsonObject
        {
            [TestModeFile.NetworkIdKey] = new JsonObject { ["type"] = "int", ["value"] = 0 },
            [DevMenuSupport.KeyDelayKey] = new JsonObject { ["type"] = "int", ["value"] = keyDelay },
        };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        Directory.CreateDirectory(Path.Combine(folder, "29"));
        File.WriteAllBytes(GameFolderService.TestModePath(folder), TestModeFile.Pack(1, body, Array.Empty<byte>()));
    }

    private string Cab(string name, string ini, int? keyDelay = null)
    {
        var d = Dir(name);
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { 9 });
        File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n");
        File.WriteAllText(Ini(d), ini, Encoding.ASCII);
        if (keyDelay is int k) WriteTestMode(d, k);
        return d;
    }

    [Fact]
    public void The_template_test_cab_has_the_keys_this_test_changes()
    {
        var t = Template();
        Assert.Contains("\nMicroDupSendMs=auto\r\n", t);
        Assert.Contains("\nStallTrigger=4\r\n", t);
        Assert.Contains("\nHolePunch=1\r\n", t);
        Assert.Contains("\nIpv6Direct=1\r\n", t);
        Assert.Contains("\nFastRoomFail=1\r\n", t);
        Assert.Equal(4, DevMenuSupport.KeyDelayDefault);
        var d = Dir("tpl");
        File.WriteAllText(Ini(d), t, Encoding.ASCII);
        Assert.True(HookDllSettings.NetcodeMismatches(d).Count == 0, "template mismatches: " + string.Join("; ", HookDllSettings.NetcodeMismatches(d).Select(x => x.Key + "=" + (x.Current ?? "null") + " want " + x.Template)));
    }

    [Fact]
    public void Mismatches_name_each_setting_with_its_value_and_the_template_value_count_a_missing_line_and_write_nothing()
    {
        var cab = Cab("a", Stale());
        var before = File.ReadAllBytes(Ini(cab));
        var m = HookDllSettings.NetcodeMismatches(cab);
        Assert.Contains(m, x => x.Key == "MicroDupSendMs" && x.Current == "0" && x.Template == "auto" && x.Setting.StartsWith("Second send of each input"));
        Assert.Contains(m, x => x.Key == "StallTrigger" && x.Current == "8" && x.Template == "4");
        Assert.Contains(m, x => x.Key == "HolePunch" && x.Current is null && x.Template == "1");
        Assert.Equal(3, m.Count);
        Assert.Equal(before, File.ReadAllBytes(Ini(cab)));
        Assert.Empty(HookDllSettings.NetcodeMismatches(Cab("b", Template())));
        Assert.Empty(HookDllSettings.NetcodeMismatches(Dir("nohook")));
    }

    [Fact]
    public void Mismatches_ignore_the_operator_unlock_and_the_hidden_always_on_line()
    {
        var cab = Cab("c", Template() + "DynamicInputDelay=0\r\n");
        Assert.Empty(HookDllSettings.NetcodeMismatches(cab));
        var s = new HookDllSettings(new Run(), Dir("ship")) { LockNetcode = false };
        File.WriteAllText(Ini(cab), Stale());
        Assert.Empty(s.NetcodeDifferences(cab));   // the old read skips an unlocked Client
        Assert.Equal(3, HookDllSettings.NetcodeMismatches(cab).Count);   // the new one never does
    }

    [Fact]
    public void Every_netcode_key_is_reset_to_the_template_including_missing_and_forced_on_keys()
    {
        var cab = Cab("d", Stale().Replace("\nIpv6Direct=1\r\n", "\nIpv6Direct=0\r\n").Replace("\nFastRoomFail=1\r\n", "\nFastRoomFail=0\r\n"));
        var s = new HookDllSettings(new Run(), Dir("ship"));
        Assert.True(s.EnsureIniKeys(cab, dropRetired: false));
        Assert.Equal("auto", Get(cab, "MicroDupSendMs"));
        Assert.Equal("4", Get(cab, "StallTrigger"));
        Assert.Equal("1", Get(cab, "HolePunch"));
        Assert.Equal("1", Get(cab, "Ipv6Direct"));
        Assert.Equal("1", Get(cab, "FastRoomFail"));
        Assert.Equal("(missing)", Get(cab, "DynamicInputDelay"));
        Assert.Empty(HookDllSettings.NetcodeMismatches(cab));
        Assert.Contains(Directory.GetFiles(cab, HookDllSettings.IniName + "*"), f => f != Ini(cab));   // backed up first
    }

    [Fact]
    public void Input_latency_goes_back_to_the_standard_value_with_a_backup_and_a_valid_file()
    {
        var cab = Cab("e", Template(), keyDelay: 0);
        var g = new GameFolderService(Dir("data"), running: new Run());
        g.Add(cab, "V29");
        Assert.Equal(0, GameFolderService.ReadKeyDelay(cab));
        var (ok, line) = g.KeyDelayToDefault("V29");
        Assert.True(ok);
        Assert.Contains("4", line);
        Assert.Equal(4, GameFolderService.ReadKeyDelay(cab));
        Assert.True(TestModeFile.TryParse(File.ReadAllBytes(GameFolderService.TestModePath(cab)), out _, out _));   // SHA-1 recalculated
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(cab, "29"), "testmode_pcb.json.*"));
        Assert.Equal((true, (string?)null), g.KeyDelayToDefault("V29"));   // already standard: nothing written
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Static_delay_reset_preserves_keyDelay_other_flags_and_trailing_bytes_and_skips_running_cabs(bool busy)
    {
        var cab = Cab("static", Template());
        var storage = new JsonObject { [DevMenuSupport.KeyDelayKey] = new JsonObject { ["type"] = 1, ["value"] = 6 } };
        for (var i = 0; i < 62; i++)
            storage[DevMenuSupport.DebugParamKey(i)] = new JsonObject { ["type"] = 1, ["value"] = i % 2 };
        var body = Encoding.UTF8.GetBytes(new JsonObject { ["format_version"] = 1, ["storage"] = storage }.ToJsonString());
        var trailer = new byte[] { 10, 20, 30 };
        Directory.CreateDirectory(Path.Combine(cab, "29"));
        var path = GameFolderService.TestModePath(cab);
        var before = TestModeFile.Pack(1, body, trailer);
        File.WriteAllBytes(path, before);
        var gate = new NetcodeCabGate(() => new[] { Entry(cab) }, _ => busy, id => id);
        Assert.Contains(gate.Fresh(Entry(cab)).Items, i => i.Key == "debugParams[3]" && i.Current == "on" && i.Standard == "off");
        var run = new Run();
        var service = new GameFolderService(Dir("static-data"), running: run);
        service.Add(cab, "Static");
        if (busy) run.Busy.Add(Path.GetFullPath(cab));
        var (ok, line) = service.InputDelayLockOff("Static");
        Assert.Equal(!busy, ok);
        Assert.NotNull(line);
        if (busy)
        {
            Assert.Equal(before, File.ReadAllBytes(path));
            Assert.Equal(1, GameFolderService.ReadInputDelayLock(cab));
            return;
        }
        Assert.True(TestModeFile.TryParse(File.ReadAllBytes(path), out var after, out _));
        Assert.Equal(trailer, after!.Trailing);
        Assert.Equal(6, after.Ints[DevMenuSupport.KeyDelayKey].Value);
        Assert.DoesNotContain(gate.Fresh(Entry(cab)).Items, i => i.Key == "debugParams[3]");
        for (var i = 0; i < 62; i++)
            Assert.Equal(i == 3 ? 0 : i % 2, after.Ints[DevMenuSupport.DebugParamKey(i)].Value);
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(cab, "29"), "testmode_pcb.json.*"));
        var unchanged = File.ReadAllBytes(path);
        Assert.Equal((true, (string?)null), service.InputDelayLockOff("Static"));
        Assert.Equal(unchanged, File.ReadAllBytes(path));
        Assert.True(service.Undo("Static").Ok);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    [Fact]
    public void Static_delay_missing_entries_are_not_created_and_invalid_checksum_is_not_overwritten()
    {
        var cab = Cab("staticmissing", Template(), keyDelay: 6);
        var service = new GameFolderService(Dir("staticmissing-data"), running: new Run());
        service.Add(cab, "Static");
        var path = GameFolderService.TestModePath(cab);
        var before = File.ReadAllBytes(path);
        Assert.Equal((true, (string?)null), service.InputDelayLockOff("Static"));
        Assert.Equal(before, File.ReadAllBytes(path));
        before[16] ^= 1;
        File.WriteAllBytes(path, before);
        Assert.False(service.InputDelayLockOff("Static").Ok);
        Assert.Equal(before, File.ReadAllBytes(path));
        File.Delete(path);
        Assert.Equal((true, (string?)null), service.InputDelayLockOff("Static"));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Input_latency_of_a_running_cab_is_left_alone_and_reported()
    {
        var run = new Run();
        var cab = Cab("f", Template(), keyDelay: 2);
        var g = new GameFolderService(Dir("data"), running: run);
        g.Add(cab, "V29");
        run.Busy.Add(Path.GetFullPath(cab));
        var before = File.ReadAllBytes(GameFolderService.TestModePath(cab));
        var (ok, line) = g.KeyDelayToDefault("V29");
        Assert.False(ok);
        Assert.Contains("wasn't put back", line);
        Assert.Equal(before, File.ReadAllBytes(GameFolderService.TestModePath(cab)));
    }

    [Fact]
    public void No_testmode_file_or_no_entry_is_not_a_difference()
    {
        var cab = Cab("g", Template());
        Assert.Null(GameFolderService.ReadKeyDelay(cab));
        var g = new GameFolderService(Dir("data"), running: new Run());
        g.Add(cab, "V29");
        Assert.Equal((true, (string?)null), g.KeyDelayToDefault("V29"));
    }

    private static GameFolderEntry Entry(string path, string id = "cab1") => new() { Id = id, Name = id, Path = path };

    [Fact]
    public void A_cab_with_different_settings_boots_in_offline_cab_mode_and_a_matching_cab_goes_online()
    {
        var bad = Cab("h", Stale(), keyDelay: 0);
        var good = Cab("i", Template(), keyDelay: 4);
        var running = new HashSet<string>();
        var warns = new List<string>();
        var gate = new NetcodeCabGate(() => new[] { Entry(bad, "cab1"), Entry(good, "cab2") }, g => running.Contains(g.Path), id => id == "cab1" ? "Cab 1" : "Cab 2", warn: warns.Add);
        Assert.False(gate.AllowBoot(Entry(bad, "cab1")));
        Assert.True(gate.AllowBoot(Entry(good, "cab2")));
        Assert.True(gate.AllowBoot(null));
        Assert.True(gate.Blocked(Entry(bad, "cab1")));
        Assert.False(gate.Blocked(Entry(good, "cab2")));
        var w = Assert.Single(warns);
        Assert.Contains("Cab 1: offline cab mode", w);
        Assert.Contains("MicroDupSendMs 0 instead of auto", w);
        Assert.DoesNotContain(bad, w);   // never a path

        // while it runs it keeps the verdict it booted with, even when the file is fixed under it
        running.Add(bad);
        File.WriteAllText(Ini(bad), Template());
        WriteTestMode(bad, 4);
        Assert.True(gate.Check(Entry(bad, "cab1")).Blocks);
        running.Clear();
        Assert.False(gate.Check(Entry(bad, "cab1")).Blocks);
    }

    [Fact]
    public void The_banner_names_each_setting_its_value_and_the_standard_value_in_plain_words()
    {
        var bad = Cab("j", Stale(), keyDelay: 0);
        var gate = new NetcodeCabGate(() => new[] { Entry(bad, "cab1"), Entry(Cab("k", Template()), "cab2") }, _ => false, id => id == "cab1" ? "Cab 1" : "Cab 2");
        var v = gate.View();
        var c = Assert.Single(v.Cabs);
        Assert.Equal("Cab 1", c.Cab);
        Assert.Contains("offline cab mode", c.Heading);
        Assert.Contains("Local play still works", c.Heading);
        Assert.Contains(c.Items, i => i.Key == "MicroDupSendMs" && i.Current == "0" && i.Standard == "auto");
        Assert.Contains(c.Items, i => i.Key == "HolePunch" && i.Current == "(not set)" && i.Standard == "1");
        Assert.Contains(c.Items, i => i.Key == "keyDelay" && i.Setting == "Input latency (dev menu)" && i.Current == "0 frames" && i.Standard == "4 frames");
        Assert.Contains("Play", c.Fix);
        Assert.Contains("1 netcode setting is", new NetcodeCabGate(() => Array.Empty<GameFolderEntry>(), _ => false, id => id) { KeyDelay = _ => null, HookMismatches = _ => new[] { new HookDllSettings.NetcodeMismatch("StallTrigger", "Stall trigger", "8", "4") } }.RowLine(Entry(bad))!);
        foreach (var text in new[] { c.Heading, c.Fix }.Concat(c.Items.Select(i => i.Setting)))
        {
            Assert.DoesNotContain("roll" + "back", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\n", text);
        }
    }

    [Fact]
    public void An_unreadable_settings_file_counts_as_different()
    {
        var gate = new NetcodeCabGate(() => Array.Empty<GameFolderEntry>(), _ => false, id => id)
        { HookMismatches = _ => throw new IOException("locked"), KeyDelay = _ => null };
        var v = gate.Fresh(Entry(Dir("l")));
        Assert.True(v.Unreadable);
        Assert.True(v.Blocks);
        Assert.Contains("couldn't be read", gate.RowLine(Entry(Dir("m")))!);
    }

    [Fact]
    public async Task The_Client_start_reset_puts_every_cab_back_and_the_banner_api_is_empty_after()
    {
        var (c, _) = await ParityWebTests.Start();
        await using var _c = c;
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        File.WriteAllText(Ini(dir), Stale());
        WriteTestMode(dir, 0);
        c.Rt.Games.Add(dir, "CAB1");

        // before the reset: the banner names the cab and each difference
        var before = (await c.Get("api/op/netcode"))["cabs"]!.AsArray();
        var cab = Assert.Single(before)!;
        var keys = cab["items"]!.AsArray().Select(i => i!["key"]!.GetValue<string>()).ToList();
        Assert.Contains("MicroDupSendMs", keys);
        Assert.Contains("HolePunch", keys);
        Assert.Contains("keyDelay", keys);

        c.Rt.ResetNetcodeOnLaunch();
        Assert.Equal("auto", Get(dir, "MicroDupSendMs"));
        Assert.Equal("1", Get(dir, "HolePunch"));
        Assert.Equal(DevMenuSupport.KeyDelayDefault, GameFolderService.ReadKeyDelay(dir));
        Assert.Empty((await c.Get("api/op/netcode"))["cabs"]!.AsArray());
        Assert.Empty(c.Rt.Parity.NetcodeView().Cabs);
    }

    [Fact]
    public async Task Netcode_cant_be_unlocked_any_more()
    {
        await using var c = await TestClient.Start();
        await c.Post("api/op/settings", new { netcodeUnlocked = true });
        Assert.True(c.Rt.Hooks.LockNetcode);
        Assert.True((await c.Get("api/op/patches"))["netcodeLocked"]!.GetValue<bool>());
        Assert.False((await c.Get("api/op/backups"))["netcodeUnlocked"]!.GetValue<bool>());
    }

    [Fact]
    public void The_page_shows_the_red_netcode_banner_and_has_no_unlock_switch()
    {
        string Find(string f) { var d = new DirectoryInfo(AppContext.BaseDirectory); while (d is not null) { var p = Path.Combine(d.FullName, "src", "Exvs2.CardServer", "Web", "wwwroot", f); if (File.Exists(p)) return p; d = d.Parent; } throw new FileNotFoundException(f); }
        var js = File.ReadAllText(Find("app.js"));
        Assert.Contains("function showNetcodeBanner(", js);
        Assert.Contains("api/op/netcode", js);
        Assert.Contains("the standard is ", js);
        Assert.DoesNotContain("Unlock netcode settings (testing only)", js);
        Assert.Contains(".netcode-banner", File.ReadAllText(Find("app.css")));
    }
}
