using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-08] Install notes say what really changed in xinput-hook.ini, and the new hook timing keys are in every
/// ini at their off values (the held ones are not offered and only accept their off values).</summary>
public class ReleaseNext20261208Tests : IDisposable
{
    readonly string _root = Path.Combine(Path.GetTempPath(), "hook-next1208-" + Guid.NewGuid().ToString("n"));

    public ReleaseNext20261208Tests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    HookDllSettings Ship()
    {
        var ship = Path.Combine(_root, "ship-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(ship);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 2, 3, 4 });
        return new HookDllSettings(shippedDir: ship);
    }

    string Cab(string name)
    {
        var cab = Path.Combine(_root, name);
        Directory.CreateDirectory(cab);
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
        return cab;
    }

    const string OldOverlayLines =
        "; Overlay: A see-through in-game panel.\r\n" +
        "Overlay=1\r\n" +
        "; OverlayShow: show it.\r\n" +
        "OverlayShow=1\r\n" +
        "OverlayKey=F10\r\n" +
        "OverlayPos=tl\r\n";

    [Fact]
    public void Install_that_only_removes_old_keys_does_not_say_keys_were_added()
    {
        var installer = Ship();
        var cab = Cab("ONLYREMOVE");
        Assert.True(installer.EnsureIniKeys(cab));   // a complete ini at this Client's defaults
        var ini = Path.Combine(cab, HookDllSettings.IniName);
        File.AppendAllText(ini, OldOverlayLines, Encoding.ASCII);
        Assert.True(installer.EnsureIniKeys(cab, out var change));
        Assert.Equal(HookDllSettings.IniKeysChange.Removed, change);

        File.AppendAllText(ini, OldOverlayLines, Encoding.ASCII);
        var note = installer.Install(cab);
        Assert.DoesNotContain("keys were added", note);
        Assert.Contains("keys the hook no longer reads were removed", note);
        Assert.DoesNotContain("\r\nOverlay=", File.ReadAllText(ini));
    }

    [Fact]
    public void Install_that_adds_and_removes_says_both()
    {
        var installer = Ship();
        var cab = Cab("BOTH");
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\n" + OldOverlayLines, Encoding.ASCII);
        var note = installer.Install(cab);
        Assert.Contains("keys were added at their built-in defaults and old keys the hook no longer reads were removed", note);
    }

    [Fact]
    public void Install_of_a_complete_ini_adds_no_ini_note()
    {
        var installer = Ship();
        var cab = Cab("SAME");
        installer.EnsureIniKeys(cab);
        Assert.False(installer.EnsureIniKeys(cab, out var change));
        Assert.Equal(HookDllSettings.IniKeysChange.None, change);
        var note = installer.Install(cab);
        Assert.DoesNotContain("keys were added", note);
        Assert.DoesNotContain("were removed", note);
    }

    [Fact]
    public void Every_change_text_is_in_the_english_table()
    {
        var en = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(Exvs2.CardServer.Web.ClientWeb.Asset("i18n.en.json")!))!;
        foreach (var c in new[] { HookDllSettings.IniKeysChange.Added, HookDllSettings.IniKeysChange.Removed,
                     HookDllSettings.IniKeysChange.Added | HookDllSettings.IniKeysChange.Removed, HookDllSettings.IniKeysChange.Updated })
        {
            var text = HookDllSettings.IniKeysChangeText(c).Replace(HookDllSettings.IniName, "{0}");
            Assert.Contains(text, en.Values);
        }
    }

    static readonly string[] TimingKeys = { "LatencyProbe", "LatencyProbeSummarySec", "LateFrameStart", "LateFrameStartMarginMs", "EarlySendDelayCredit" };
    // [2026-12-08] EarlySendDelayCredit is offered in Settings > Hook > Advanced now; the rest stay hidden.
    static readonly string[] HiddenTimingKeys = { "LatencyProbeSummarySec", "LateFrameStartMarginMs" };   // [2026-12-13] LatencyProbe and LateFrameStart are on the Hook options screen

    [Fact]
    public void The_template_lists_the_new_timing_keys_with_crlf_and_no_bom()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nLatencyProbe=0\r\n", ini);
        Assert.Contains("\r\nLatencyProbeSummarySec=10\r\n", ini);
        Assert.Contains("\r\nLateFrameStart=1\r\n", ini);   // [2026-12-12] on by default
        Assert.Contains("\r\nLateFrameStartMarginMs=2\r\n", ini);
        Assert.Contains("\r\nEarlySendDelayCredit=1\r\n", ini);   // [2026-12-08] input delay defaults: on by default
        foreach (var k in TimingKeys) Assert.Contains($"\r\n; {k}: ", ini);
        Assert.DoesNotContain("\n", ini.Replace("\r\n", ""));
        Assert.True(ini.All(ch => ch < 128));   // written as ASCII: no BOM, no non-ASCII bytes

        var installer = Ship();
        var cab = Cab("TPL");
        installer.EnsureIniKeys(cab);
        var bytes = File.ReadAllBytes(Path.Combine(cab, HookDllSettings.IniName));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
    }

    [Fact]
    public void Backfill_adds_the_timing_keys_and_keeps_a_value_already_set()
    {
        var installer = Ship();
        var cab = Cab("CAB1");
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\nLatencyProbe=1\r\n", Encoding.ASCII);
        installer.EnsureIniKeys(cab);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("\r\nLatencyProbe=1\r\n", text);
        Assert.Contains("\r\nLateFrameStart=1\r\n", text);   // [2026-12-12] added at its new default (on)
        Assert.Contains("\r\nEarlySendDelayCredit=1\r\n", text);   // [2026-12-08] added at its new default (on)
    }

    [Fact]
    public void Held_timing_keys_are_not_offered_and_accept_only_their_off_values()
    {
        foreach (var k in TimingKeys) Assert.True(HookDllSettings.IsKnownKey(k));
        foreach (var k in HiddenTimingKeys)
        {
            Assert.True(HookPlayerOptions.IsExcluded(k));
            Assert.False(HookPlayerOptions.IsPlayerFacing(k));
        }
        Assert.True(HookPlayerOptions.IsPlayerFacing("EarlySendDelayCredit"));
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
        Assert.Equal("0", HookDllSettings.Normalize("LateFrameStart", "0"));
        Assert.Equal("0", HookDllSettings.Normalize("EarlySendDelayCredit", "0"));
        Assert.Equal("2", HookDllSettings.Normalize("LateFrameStartMarginMs", "2"));
        Assert.Equal("1", HookDllSettings.Normalize("LateFrameStart", "1"));   // [2026-12-12] no longer held: on by default
        Assert.False(HookDllSettings.IsHeldKey("LateFrameStart"));
        Assert.Equal("1", HookDllSettings.Normalize("EarlySendDelayCredit", "1"));   // [2026-12-08] no longer held: on by default
        Assert.False(HookDllSettings.IsHeldKey("EarlySendDelayCredit"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("LateFrameStartMarginMs", "4"));
        Assert.Equal("1", HookDllSettings.Normalize("LatencyProbe", "1"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("LatencyProbeSummarySec", "99"));

        var installer = Ship();
        var cab = Cab("LIST");
        installer.EnsureIniKeys(cab);
        var opts = installer.Read(cab);
        Assert.DoesNotContain(opts.Settings, s => HookDllSettings.IsHeldKey(s.Key));
        Assert.Contains(opts.Settings, s => s.Key == "LatencyProbe");
    }

    [Fact]
    public void The_timing_keys_stay_out_of_the_shared_netcode_profile()
    {
        foreach (var k in TimingKeys) Assert.False(HookDllSettings.NetcodeProfile.ContainsKey(k));
    }
}
