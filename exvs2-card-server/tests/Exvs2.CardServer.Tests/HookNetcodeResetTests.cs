using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-14] Every Client start puts every netcode key in a cab's xinput-hook.ini back to the shipped default (the template value),
/// so a leftover value (for example MicroDupSendMs=0 from an old test) never stays. Display, window, overlay, controller and card keys, keys the
/// Client doesn't know, and other ini files in the folder (such as a test ini) are left alone.</summary>
public class HookNetcodeResetTests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hooknetreset-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Get(string cab, string key) => IniText.Parse(File.ReadAllBytes(Ini(cab))).Get("hook", key) ?? "(missing)";

    // an existing cab ini from an earlier Client: every one-time move done, netcode values changed away from the defaults, some other settings changed too
    private const string AlteredIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\n" +
        "ClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\nClientLowLatencyDefaultsOn=1\r\nClientUltraLow26On=1\r\nClientHookDefaults20261212=1\r\nClientTesterNetcodeDefaultsOn=1\r\nClientPingOverlayDefaultOn=1\r\n" +
        "MicroDupSendMs=0\r\nMicroDupOnLossMs=0\r\nSmartDelayLossMargin=0\r\nShortWaitRescueMs=0\r\nLateFrameStart=0\r\nLateFrameStartMarginMs=5\r\nUltraLowDelayRttMs=0\r\n" +
        "InputRedundancy=0\r\nInputRedundancyFill=0\r\nSmartDelay=0\r\nSmartDelayJitter=10\r\nJitterHoldMs=0\r\nTimeSync=0\r\nSubFrameTimeSync=0\r\nFramePacer=0\r\nFramePacerAlways=0\r\n" +
        "EarlyInputSend=0\r\nEarlySendDelayCredit=0\r\nRelayFallback=0\r\nTeamUpLanRedirect=0\r\nSharedInputDelay=1\r\nPingProfiles=0\r\nPingProfileHigh.MaxInputDelay=3\r\nPingProfileLow.SmartDelayJitter=50\r\n" +
        "MaxInputDelay=4\r\nMinInputDelay=4\r\nStallTrigger=9\r\nSmartDelayLower=1\r\nAgreedStartDelay=0\r\nExactMath=0\r\n" +
        "NativeResolution=0\r\nRenderScale=75\r\nWindowScaleWidth=1280\r\nWindowScaleHeight=720\r\nPingOverlay=0\r\nPingOverlayPos=bl\r\nCleanQuit=2\r\nVsyncOff=0\r\nLowLatencyPresent=0\r\n" +
        "FocusOnlyKeyboard=0\r\nTapLatch=0\r\nRawInputPump=0\r\nLog=0\r\nNoFullscreenFlash=0\r\nClientCard=0\r\nFrameTiming=0\r\nPostResultsRescueMs=0\r\nDesyncGuard=0\r\nRelayTestBlockDirect=2\r\n" +
        "; a research key the Client does not know\r\nZetaResearchKey=5\r\n";

    private const string Markers = "ClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\nClientLowLatencyDefaultsOn=1\r\nClientUltraLow26On=1\r\nClientHookDefaults20261212=1\r\nClientTesterNetcodeDefaultsOn=1\r\nClientPingOverlayDefaultOn=1\r\n";

    private static readonly string[] Kept =
    {
        "NativeResolution=0", "RenderScale=75", "WindowScaleWidth=1280", "WindowScaleHeight=720", "PingOverlay=0", "PingOverlayPos=bl", "CleanQuit=2", "VsyncOff=0",
        "LowLatencyPresent=0", "FocusOnlyKeyboard=0", "TapLatch=0", "RawInputPump=0", "Log=0", "NoFullscreenFlash=0", "ClientCard=0", "FrameTiming=0", "PostResultsRescueMs=0",
        "DesyncGuard=0", "RelayTestBlockDirect=2", "ZetaResearchKey=5",
    };

    private static string Default(string key) => HookDllSettings.NetcodeResetDefaults.Single(d => d.Key == key).Value;

    [Fact]
    public void A_start_puts_every_netcode_key_back_and_keeps_display_and_unknown_keys()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), AlteredIni, Encoding.ASCII);
        var other = "[x]\r\nMicroDupSendMs=0\r\n";
        File.WriteAllText(Path.Combine(cab, "xinput-hook-test.ini"), other, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());

        s.EnsureIniKeys(cab);   // runs on every cab start (AutoInstall calls it)

        var doc = IniText.Parse(File.ReadAllBytes(Ini(cab)));
        foreach (var (k, v) in HookDllSettings.NetcodeResetDefaults)
            Assert.Equal(v, (doc.Get("hook", k) ?? "(missing)").Trim());
        Assert.Equal("auto", Get(cab, "MicroDupSendMs"));
        Assert.Equal("1", Get(cab, "SmartDelayLossMargin"));
        Assert.Equal("4", Get(cab, "InputRedundancy"));
        Assert.Equal("1", Get(cab, "FramePacerAlways"));
        Assert.Equal("1", Get(cab, "RelayFallback"));
        Assert.Equal("auto", Get(cab, "ShortWaitRescueMs"));
        Assert.Equal("10", Get(cab, "PingProfileHigh.MaxInputDelay"));
        Assert.Equal("", Get(cab, "PingProfileLow.SmartDelayJitter"));
        Assert.Equal("(missing)", Get(cab, "DynamicInputDelay"));   // the always-on delay netcode line is never written
        var text = File.ReadAllText(Ini(cab));
        foreach (var line in Kept) Assert.Contains("\r\n" + line + "\r\n", text);
        Assert.Contains("; a research key the Client does not know\r\n", text);
        Assert.Equal(other, File.ReadAllText(Path.Combine(cab, "xinput-hook-test.ini")));
        Assert.Contains("MicroDupSendMs 0 -> auto", string.Join(";", s.LastNetcodeReset));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));   // backed up first
    }

    [Fact]
    public void Starting_again_changes_nothing_and_a_later_edit_is_reset_on_the_next_start()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), AlteredIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.EnsureIniKeys(cab);   // runs on every cab start (AutoInstall calls it)
        var first = File.ReadAllBytes(Ini(cab));
        s.EnsureIniKeys(cab);   // runs on every cab start (AutoInstall calls it)
        Assert.Equal(first, File.ReadAllBytes(Ini(cab)));
        Assert.Empty(s.LastNetcodeReset);
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));

        File.WriteAllText(Ini(cab), File.ReadAllText(Ini(cab)).Replace("\r\nMicroDupSendMs=auto\r\n", "\r\nMicroDupSendMs=0\r\n"), Encoding.ASCII);   // a hand edit
        s.EnsureIniKeys(cab);   // runs on every cab start
        Assert.Equal("auto", Get(cab, "MicroDupSendMs"));
        Assert.Equal(new[] { "MicroDupSendMs 0 -> auto" }, s.LastNetcodeReset);
    }

    [Fact]
    public void Missing_netcode_keys_are_written_with_the_defaults_and_a_comment()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nNativeResolution=0\r\n" + Markers, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.EnsureIniKeys(cab);   // runs on every cab start (AutoInstall calls it)
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nMicroDupSendMs=auto\r\n", text);
        Assert.Contains("\r\n; MicroDupSendMs: ", text);
        Assert.Contains("\r\nPingProfileMid.InputRedundancy=4\r\n", text);
        Assert.Contains("\r\nNativeResolution=0\r\n", text);

        var doc = IniText.Parse(Encoding.ASCII.GetBytes("[hook]\r\nEnabled=1\r\n"));
        Assert.True(HookDllSettings.ApplyNetcodeReset(doc, out var changes));
        Assert.Contains("MicroDupSendMs added=auto", changes);
        Assert.False(HookDllSettings.ApplyNetcodeReset(doc, out _));
    }

    private static string Ship()
    {
        var ship = Tmp();
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 2, 3, 4 });
        return ship;
    }

    [Fact]
    public void Starting_a_cab_through_AutoInstall_resets_the_netcode_keys_and_says_so()
    {
        var cab = Tmp();
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
        File.WriteAllText(Ini(cab), AlteredIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Ship());
        var r = s.AutoInstall(cab);
        Assert.NotEqual("skipped", r.State);
        Assert.Equal("auto", Get(cab, "MicroDupSendMs"));
        Assert.Equal("1", Get(cab, "RelayFallback"));
        Assert.Contains("Netcode settings were put back to the defaults (", r.Message);
        Assert.Contains("MicroDupSendMs 0 -> auto", r.Message);
        Assert.Equal("0", Get(cab, "NativeResolution"));
        Assert.Equal("bl", Get(cab, "PingOverlayPos"));
    }

    [Fact]
    public void A_running_cab_is_left_alone_until_it_is_closed()
    {
        var cab = Tmp();
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
        File.WriteAllText(Ini(cab), AlteredIni, Encoding.ASCII);
        var run = new Run();
        run.Busy.Add(Path.GetFullPath(cab));
        var s = new HookDllSettings(run, Ship());
        Assert.Equal("skipped", s.AutoInstall(cab).State);
        Assert.Equal(AlteredIni, File.ReadAllText(Ini(cab)));
        run.Busy.Clear();
        Assert.NotEqual("skipped", s.AutoInstall(cab).State);
        Assert.Equal("auto", Get(cab, "MicroDupSendMs"));
    }

    [Fact]
    public void An_operator_who_unlocked_netcode_keeps_their_own_values()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), AlteredIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };
        s.EnsureIniKeys(cab);   // runs on every cab start (AutoInstall calls it)
        Assert.Equal("0", Get(cab, "MicroDupSendMs"));
        Assert.Equal("0", Get(cab, "InputRedundancy"));
        Assert.Empty(s.LastNetcodeReset);
    }

    [Fact]
    public void Netcode_keys_cannot_be_changed_in_Hook_settings_while_locked_but_other_keys_can()
    {
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        File.WriteAllText(Ini(cab), HookDllSettings.DefaultIni(), Encoding.ASCII);
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "MicroDupSendMs", "0"));
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "LateFrameStart", "0"));
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "RelayFallback", "0"));
        s.SetValue(cab, "MicroDupSendMs", "auto");   // the shipped value is accepted
        s.SetValue(cab, "FocusOnlyKeyboard", "0");
        Assert.Equal("0", Get(cab, "FocusOnlyKeyboard"));
        Assert.True(HookDllSettings.IsNetcodeLocked("MicroDupSendMs"));
        Assert.True(HookDllSettings.IsNetcodeLocked("InputRedundancy"));   // the shared profile, as before
        Assert.False(HookDllSettings.IsNetcodeLocked("NativeResolution"));
        Assert.False(HookDllSettings.IsNetcodeLocked("PingOverlay"));
    }

    [Fact]
    public void The_reset_values_are_the_template_values_and_agree_with_the_older_shipped_tables()
    {
        var template = IniText.Parse(Encoding.ASCII.GetBytes(HookDllSettings.DefaultIni()));
        foreach (var (k, v) in HookDllSettings.NetcodeResetDefaults)
            Assert.Equal(v, template.Get("hook", k));   // one source: a new ini gets exactly the reset value
        foreach (var (k, v) in HookDllSettings.NetcodeProfile.Where(p => !HookDllSettings.IsHiddenAlwaysOn(p.Key)))
            Assert.Equal(v, Default(k));
        foreach (var (k, v) in HookDllSettings.Defaults20261212.Where(p => HookDllSettings.IsNetcodeResetKey(p.Key)))
            Assert.Equal(v, Default(k));
        foreach (var k in HookDllSettings.AlwaysOnKeys) Assert.Equal("1", Default(k));
        Assert.DoesNotContain(HookDllSettings.NetcodeResetDefaults, d => HookDllSettings.IsHiddenAlwaysOn(d.Key));
    }

    [Fact]
    public void Every_hook_key_is_either_a_netcode_key_or_listed_as_left_alone()
    {
        var all = HookDllSettings.Known.Select(k => k.Key).Concat(HookDllSettings.Extra.Select(k => k.Key)).Append("Enabled").Distinct().ToList();
        var unclassified = all.Where(k => !HookDllSettings.NetcodeKeys.Contains(k) && !HookDllSettings.NotNetcodeKeys.Contains(k)).ToList();
        Assert.True(unclassified.Count == 0, "Add each new hook key to HookDllSettings.NetcodeKeyNames (reset on every start) or HookDllSettings.NotNetcodeKeys (left alone): " + string.Join(", ", unclassified));
        Assert.Empty(HookDllSettings.NetcodeKeys.Intersect(HookDllSettings.NotNetcodeKeys));
        Assert.Empty(HookDllSettings.NetcodeKeys.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key));
        Assert.Empty(HookDllSettings.NotNetcodeKeys.GroupBy(k => k).Where(g => g.Count() > 1).Select(g => g.Key));
        Assert.All(HookDllSettings.NetcodeKeys, k => Assert.Contains(k, all));   // no stale names
        // every PingProfile key is picked up by its prefix
        Assert.All(HookDllSettings.Extra.Select(k => k.Key).Where(k => k.StartsWith("PingProfile")), k => Assert.Contains(k, HookDllSettings.NetcodeKeys));
        // display, overlay and controller keys are never in the list
        foreach (var k in new[] { "NativeResolution", "RenderScale", "WindowScaleWidth", "PingOverlay", "PingOverlayPos", "VsyncOff", "TapLatch", "RawInputPump", "FocusOnlyKeyboard", "ClientCard", "Log" })
            Assert.DoesNotContain(k, HookDllSettings.NetcodeKeys);
    }
}

