using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Web;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>Players can turn shared input delay on in Settings &gt; Hook. That choice stays: every start writes
/// SharedInputDelay=1, every other netcode key is still reset, and the cab stays online.</summary>
public sealed class SharedInputDelayToggleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "exvs2-shareddelay-" + Guid.NewGuid().ToString("N"));
    public SharedInputDelayToggleTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }

    private string Dir(string name) { var d = Path.Combine(_root, name + Guid.NewGuid().ToString("N")[..6]); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Get(string cab, string key) => IniText.Parse(File.ReadAllBytes(Ini(cab))).Get("hook", key) ?? "(missing)";
    private static string Template() => HookDllSettings.DefaultIni(lockNetcode: true);

    private string Cab(string name, string ini)
    {
        var d = Dir(name);
        File.WriteAllBytes(Path.Combine(d, "vsac29_Release.exe"), new byte[] { 9 });
        File.WriteAllText(Path.Combine(d, "config.ini"), "[config]\r\nServer=127.0.0.1:28080\r\n");
        File.WriteAllText(Ini(d), ini, Encoding.ASCII);
        return d;
    }

    [Fact]
    public void Shown_as_an_off_toggle_in_hook_settings()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == "SharedInputDelay");
        Assert.Equal("advanced", o.Group);
        Assert.Equal("onoff", o.Kind);
        Assert.Equal("0", o.Default);
        Assert.Equal("0", HookPlayerOptions.EffectiveDefault(o.Key, o.Default));
        Assert.Equal("Shared input delay", o.Label);
        Assert.False(o.Locked);
        Assert.True(HookPlayerOptions.IsPlayerFacing(o.Key));
        Assert.False(HookPlayerOptions.IsExcluded(o.Key));
        Assert.True(HookDllSettings.IsNetcodeResetKey(o.Key));
        Assert.False(new ClientSettings().SharedInputDelay);
        Assert.Contains("\r\nSharedInputDelay=0\r\n", Template());
        Assert.Equal("0", HookDllSettings.Extra.Single(k => k.Key == "SharedInputDelay").Default);
        Assert.DoesNotContain("roll" + "back", o.Note, StringComparison.OrdinalIgnoreCase);
        Assert.True(o.Note.Length <= 160);
        Assert.Contains("highest input delay", o.Note, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("keeps its own delay", o.Note, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void On_writes_one_on_every_start_and_still_resets_the_other_netcode_keys()
    {
        var stale = Template()
            .Replace("\nSharedInputDelay=0\r\n", "\nSharedInputDelay=1\r\n")
            .Replace("\nStallTrigger=4\r\n", "\nStallTrigger=8\r\n")
            .Replace("\nHolePunch=1\r\n", "\nHolePunch=0\r\n")
            .Replace("\nIpv6Direct=1\r\n", "\nIpv6Direct=0\r\n")
            .Replace("\nFastRoomFail=1\r\n", "\nFastRoomFail=0\r\n")
            .Replace("\nMicroDupSendMs=auto\r\n", "\nMicroDupSendMs=3\r\n");
        var cab = Cab("on", stale);
        var s = new HookDllSettings(new Run(), Dir("ship")) { SharedInputDelay = true };
        s.EnsureIniKeys(cab, dropRetired: false);
        Assert.Equal("1", Get(cab, "SharedInputDelay"));
        Assert.Equal("4", Get(cab, "StallTrigger"));
        Assert.Equal("1", Get(cab, "HolePunch"));
        Assert.Equal("1", Get(cab, "Ipv6Direct"));
        Assert.Equal("1", Get(cab, "FastRoomFail"));
        Assert.Equal("auto", Get(cab, "MicroDupSendMs"));
        Assert.Equal("1", Get(cab, "SmartDelay"));
        Assert.Empty(s.FolderNetcodeMismatches(cab));
        Assert.Empty(HookDllSettings.NetcodeMismatches(cab, microDupSend: true, sharedInputDelay: true));
        Assert.Contains(HookDllSettings.NetcodeMismatches(cab), m => m.Key == "SharedInputDelay");   // default-off check still wants 0
        s.EnsureIniKeys(cab, dropRetired: false);
        Assert.Equal("1", Get(cab, "SharedInputDelay"));
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(cab));
    }

    [Fact]
    public void Turning_shared_input_delay_on_or_off_does_not_change_the_matchmaking_fingerprint()
    {
        Assert.DoesNotContain("SharedInputDelay", HookDllSettings.NetcodeProfile.Keys);
        var off = Template();
        var on = off.Replace("\nSharedInputDelay=0\r\n", "\nSharedInputDelay=1\r\n");
        Assert.Contains("\nSharedInputDelay=0\r\n", off);
        Assert.Contains("\nSharedInputDelay=1\r\n", on);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(IniText.Parse(Encoding.UTF8.GetBytes(on))));
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(IniText.Parse(Encoding.UTF8.GetBytes(off))));
        Assert.Equal(
            NetcodeFingerprint.Of(IniText.Parse(Encoding.UTF8.GetBytes(on))),
            NetcodeFingerprint.Of(IniText.Parse(Encoding.UTF8.GetBytes(off))));
        // a real delay-setting change still changes the fingerprint, so incompatible cabs stay apart
        var delay = off.Replace("\nStallTrigger=4\r\n", "\nStallTrigger=8\r\n");
        Assert.NotEqual(NetcodeFingerprint.Shared, NetcodeFingerprint.Of(IniText.Parse(Encoding.UTF8.GetBytes(delay))));
    }

    [Fact]
    public void A_leftover_one_without_the_toggle_is_still_put_back_to_zero()
    {
        var cab = Cab("leftover", Template().Replace("\nSharedInputDelay=0\r\n", "\nSharedInputDelay=1\r\n"));
        var s = new HookDllSettings(new Run(), Dir("ship"));
        Assert.False(s.SharedInputDelay);
        s.EnsureIniKeys(cab, dropRetired: false);
        Assert.Equal("0", Get(cab, "SharedInputDelay"));
        Assert.Empty(s.FolderNetcodeMismatches(cab));
    }

    [Fact]
    public void Neither_value_is_an_offline_mismatch_when_it_matches_the_toggle()
    {
        var cab = Cab("gate", Template().Replace("\nSharedInputDelay=0\r\n", "\nSharedInputDelay=1\r\n"));
        var s = new HookDllSettings(new Run(), Dir("ship"));
        var entry = new GameFolderEntry { Id = "cab1", Name = "Cab 1", Path = cab };
        var gate = new NetcodeCabGate(() => new[] { entry }, _ => false, id => "Cab 1")
        { HookMismatches = s.FolderNetcodeMismatches, KeyDelay = _ => null };
        Assert.False(gate.AllowBoot(entry));   // leftover 1 is a mismatch while the toggle is off
        s.EnsureIniKeys(cab, dropRetired: false);
        Assert.Equal("0", Get(cab, "SharedInputDelay"));
        Assert.True(gate.AllowBoot(entry));
        Assert.False(gate.Blocked(entry));
        Assert.Empty(gate.View().Cabs);

        s.SharedInputDelay = true;
        Assert.False(gate.AllowBoot(entry));   // off value is a mismatch again once the toggle is on
        s.EnsureIniKeys(cab, dropRetired: false);
        Assert.Equal("1", Get(cab, "SharedInputDelay"));
        Assert.True(gate.AllowBoot(entry));
        Assert.False(gate.Blocked(entry));
        Assert.Empty(gate.View().Cabs);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(cab));
    }

    [Fact]
    public async Task The_hook_toggle_saves_the_choice_writes_every_cab_and_survives_a_restart()
    {
        await using var c = await TestClient.Start();
        var dir = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(dir, "config.ini"), "IpAddress=127.0.0.1\r\n");
        File.WriteAllText(Ini(dir), Template());
        await c.Post("api/op/games/add", new { path = dir, name = "CAB1" });

        var listed = await c.Get("api/op/hook-options");
        var opt = listed["catalog"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "SharedInputDelay")!;
        Assert.Equal("onoff", opt["kind"]!.GetValue<string>());
        Assert.Equal("Shared input delay", opt["label"]!.GetValue<string>());
        Assert.False(opt["locked"]!.GetValue<bool>());
        Assert.Equal("0", listed["values"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "SharedInputDelay")!["value"]!.GetValue<string>());

        var on = await c.Post("api/op/hook-options", new { key = "SharedInputDelay", value = "1" });
        Assert.True(on["ok"]!.GetValue<bool>());
        Assert.True(c.Rt.Settings.SharedInputDelay);
        Assert.True(c.Rt.Hooks.SharedInputDelay);
        Assert.Equal("1", Get(dir, "SharedInputDelay"));
        Assert.Contains("\"sharedInputDelay\": true", File.ReadAllText(Path.Combine(c.Data, "client.json")), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(c.Rt.Hooks.FolderNetcodeMismatches(dir));
        Assert.Empty((await c.Get("api/op/netcode"))["cabs"]!.AsArray());
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(dir));

        File.WriteAllText(Ini(dir), File.ReadAllText(Ini(dir)).Replace("\r\nStallTrigger=4\r\n", "\r\nStallTrigger=8\r\n").Replace("\r\nHolePunch=1\r\n", "\r\nHolePunch=0\r\n"));
        c.Rt.ResetNetcodeOnLaunch();
        Assert.Equal("1", Get(dir, "SharedInputDelay"));
        Assert.Equal("4", Get(dir, "StallTrigger"));
        Assert.Equal("1", Get(dir, "HolePunch"));
        Assert.Empty((await c.Get("api/op/netcode"))["cabs"]!.AsArray());

        var saved = ClientSettings.Load(c.Data);
        Assert.True(saved.SharedInputDelay);

        var off = await c.Post("api/op/hook-options", new { key = "SharedInputDelay", value = "0" });
        Assert.True(off["ok"]!.GetValue<bool>());
        Assert.False(c.Rt.Settings.SharedInputDelay);
        Assert.Equal("0", Get(dir, "SharedInputDelay"));
        Assert.Empty(c.Rt.Hooks.FolderNetcodeMismatches(dir));
        Assert.Empty((await c.Get("api/op/netcode"))["cabs"]!.AsArray());
    }

    [Fact]
    public async Task A_saved_on_choice_is_applied_on_the_next_Client_start()
    {
        await using var c = await TestClient.Start(prepare: dir =>
            File.WriteAllText(Path.Combine(dir, "data", "client.json"), "{\"lm\":{\"mode\":\"off\"},\"sharedInputDelay\":true}"));
        Assert.True(c.Rt.Settings.SharedInputDelay);
        Assert.True(c.Rt.Hooks.SharedInputDelay);
        var cab = ParityFixtures.GameFolderOnline(c.Dir, "CAB1");
        File.AppendAllText(Path.Combine(cab, "config.ini"), "IpAddress=127.0.0.1\r\n");
        File.WriteAllText(Ini(cab), Template().Replace("\nStallTrigger=4\r\n", "\nStallTrigger=8\r\n"));
        c.Rt.Games.Add(cab, "CAB1");
        c.Rt.ResetNetcodeOnLaunch();
        Assert.Equal("1", Get(cab, "SharedInputDelay"));
        Assert.Equal("4", Get(cab, "StallTrigger"));
        Assert.Empty(c.Rt.Hooks.FolderNetcodeMismatches(cab));
        Assert.Empty(c.Rt.Parity.NetcodeView().Cabs);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(cab));
    }

    [Fact]
    public void Label_and_hint_are_in_every_language_table()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == "SharedInputDelay");
        var en = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset("i18n.en.json")!))!;
        Assert.Equal(o.Label, en["extra.hookopt_sid"]);
        Assert.Equal(o.Note, en["extra.hookopt_sid_note"]);
        foreach (var loc in ClientI18n.Locales)
        {
            var t = JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(ClientWeb.Asset($"i18n.{loc}.json")!))!;
            Assert.True(t.ContainsKey("extra.hookopt_sid"), loc);
            Assert.True(t.ContainsKey("extra.hookopt_sid_note"), loc);
            if (loc != "en")
            {
                Assert.NotEqual(en["extra.hookopt_sid"], t["extra.hookopt_sid"]);
                Assert.NotEqual(en["extra.hookopt_sid_note"], t["extra.hookopt_sid_note"]);
            }
        }
    }
}
