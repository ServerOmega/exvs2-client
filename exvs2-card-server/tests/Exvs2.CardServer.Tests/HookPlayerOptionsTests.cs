using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-03] Player-facing hook options catalog: every shown key is a real hook ini key, and debug knobs stay out.</summary>
public class HookPlayerOptionsTests
{
    [Fact]
    public void Every_player_option_is_a_known_hook_key_with_a_plain_label_and_a_group()
    {
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
        var groups = HookPlayerOptions.Groups.Select(g => g.Id).ToHashSet();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var o in HookPlayerOptions.All)
        {
            Assert.True(keys.Add(o.Key), o.Key);
            Assert.True(HookDllSettings.IsKnownKey(o.Key), o.Key);
            Assert.False(HookPlayerOptions.IsExcluded(o.Key), o.Key);
            Assert.Contains(o.Group, groups);
            Assert.False(string.IsNullOrWhiteSpace(o.Label));
            Assert.False(string.IsNullOrWhiteSpace(o.Note));
            if (o.Kind == "choice")
            {
                Assert.NotNull(o.Options);
                Assert.Contains(o.Default, o.Options!);
            }
        }
        Assert.Contains("TimeRentalInfinite", keys);
        Assert.Contains("NoMenuTimers", keys);
        Assert.Contains("FrameTiming", keys);
        Assert.Contains("LmSingleCab", keys);
        Assert.Contains("ClientCard", keys);
        Assert.Contains("CleanQuit", keys);
        Assert.Contains("PingOverlay", keys);
        Assert.DoesNotContain("DynamicInputDelay", keys);   // [2026-12-13] always on for every player (netcode lock), so not shown
        Assert.Contains("FocusOnlyKeyboard", keys);
    }

    [Fact]
    public void Debug_keys_are_excluded_from_the_player_ui()
    {
        foreach (var k in new[] { "Trace", "PadLog", "RenderLog", "NameProbe", "CardTrace", "NameRestore", "ExceptionDumpFull",
                     "PracticeNetTrace", "PingProfiles", "SmartDelay", "SharedIpReuseAddr" })
            Assert.True(HookPlayerOptions.IsExcluded(k), k);
        Assert.False(HookPlayerOptions.IsPlayerFacing("Trace"));
        Assert.False(HookPlayerOptions.IsPlayerFacing("PadLog"));
        Assert.Contains("FrameTiming=1", HookDllSettings.DefaultIni());
        Assert.Contains("LmSingleCab=1", HookDllSettings.DefaultIni());
        Assert.Contains("ClientCard=1", HookDllSettings.DefaultIni());
        Assert.Contains("PingOverlayOpacity=0", HookDllSettings.DefaultIni());
        Assert.Contains("RenderScale=100", HookDllSettings.DefaultIni());
        Assert.Contains("CleanQuit=0", HookDllSettings.DefaultIni());
        Assert.Contains("WindowScaleWidth=0", HookDllSettings.DefaultIni());
    }

    [Fact]
    public void New_visual_keys_validate_and_can_be_written_while_the_cab_is_marked_running()
    {
        var cab = Path.Combine(Path.GetTempPath(), "hookopt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        var run = new Run { Running = "vsac29_Release.exe is running" };
        var s = new HookDllSettings(run, Path.GetTempPath());
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), HookDllSettings.DefaultIni());
        s.SetValue(cab, "CleanQuit", "1");
        s.Set(cab, "FrameTiming", true);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("CleanQuit=1", text);
        Assert.Contains("FrameTiming=1", text);
        Assert.Contains("\r\n", text);
        Assert.False(text.StartsWith('\uFEFF'));
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "CleanQuit", "9"));
        Assert.Throws<GameFolderException>(() => s.Install(cab));   // replacing the DLL stays blocked while running
    }

    [Fact]
    public void Scaler_settings_are_hidden_everywhere_and_only_their_off_values_are_written()
    {
        Assert.False(HookDllSettings.ShowScalerSettings);
        foreach (var k in HookDllSettings.ScalerKeys)
        {
            Assert.False(HookPlayerOptions.IsPlayerFacing(k), k);
            Assert.DoesNotContain(HookPlayerOptions.All, o => o.Key == k);
            Assert.DoesNotContain(HookPlayerOptions.UnclassifiedKeys(), u => u == k);
        }
        var cab = Path.Combine(Path.GetTempPath(), "hookopt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            // new inis carry the keys at their off defaults
            var def = HookDllSettings.DefaultIni();
            Assert.Contains("\r\nWindowScaleWidth=0\r\n", def);
            Assert.Contains("\r\nWindowScaleHeight=0\r\n", def);
            Assert.Contains("\r\nRenderScale=100\r\n", def);
            Assert.Contains("\r\nNativeResolution=1\r\n", def);   // [2026-12-12] on by default
            Assert.True(def.IndexOf("\r\nNativeResolution=1\r\n", StringComparison.Ordinal) < 65536);   // the hook reads the first 64 KB
            Assert.Contains("\r\nNoFullscreenFlash=1\r\n", def);   // [2026-12-08] on by default
            Assert.True(def.IndexOf("\r\nNoFullscreenFlash=1\r\n", StringComparison.Ordinal) < 65536);
            Assert.Contains("\r\nLoadHitchLog=0\r\n", def);   // loading timings log, off in the template
            Assert.True(def.IndexOf("\r\nLoadHitchLog=0\r\n", StringComparison.Ordinal) < 65536);
            // the Client refuses any non-default value, blank included
            Assert.Throws<GameFolderException>(() => s.SetValue(cab, "RenderScale", "80"));
            Assert.Throws<GameFolderException>(() => s.SetValue(cab, "WindowScaleWidth", "2560"));
            Assert.Throws<GameFolderException>(() => s.SetValue(cab, "WindowScaleHeight", ""));
            Assert.Throws<GameFolderException>(() => s.SetValue(cab, "NativeResolution", "2"));
            s.SetValue(cab, "NativeResolution", "1");   // [2026-12-12] the default (on) is fine
            Assert.Throws<GameFolderException>(() => s.SetEverywhere(new[] { ("c", cab) }, "RenderScale", "70"));
            s.SetValue(cab, "RenderScale", "100");   // the off value is fine
            // a value a player already put in the ini is left alone by ini upkeep and by other writes
            File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\nRenderScale=80\r\nWindowScaleWidth=2560\r\n");
            s.EnsureIniKeys(cab);
            s.SetValue(cab, "CleanQuit", "1");
            var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
            Assert.Contains("RenderScale=80", text);
            Assert.Contains("WindowScaleWidth=2560", text);
            Assert.Contains("\r\nWindowScaleHeight=0\r\n", text);   // a missing key is added at its off default
            Assert.Contains("CleanQuit=1", text);
            // not listed in the cab's hook settings either
            Assert.DoesNotContain(s.Read(cab).Settings, x => HookDllSettings.ScalerKeys.Contains(x.Key));
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Smoother_frame_timing_is_on_by_default_and_the_visual_section_is_about_it_alone()
    {
        var o = HookPlayerOptions.All.Single(x => x.Key == "FrameTiming");
        Assert.Equal("1", o.Default);
        Assert.Equal("1", HookPlayerOptions.EffectiveDefault("FrameTiming", o.Default));
        Assert.Contains("On by default", o.Note);
        Assert.DoesNotContain("Off by default", o.Note);
        Assert.Contains("game logic stays at 60", o.Note);
        Assert.Contains("skipping some presents", o.Note);
        Assert.Equal(new[] { "FrameTiming" }, HookPlayerOptions.All.Where(x => x.Group == "visual").Select(x => x.Key));
        var g = HookPlayerOptions.Groups.Single(x => x.Id == "visual");
        Assert.DoesNotContain("Window size", g.Note);
        Assert.DoesNotContain("3D", g.Note);
        var dll = HookDllSettings.Extra.Single(k => k.Key == "FrameTiming");
        Assert.Equal("1", dll.Default);
        Assert.Contains("HalfRateDraw", dll.Note);
        Assert.Contains("VariableRate", dll.Note);
        Assert.Contains("AllowOnlineSkip", dll.Note);
        Assert.Contains("Enabled=0", dll.Note);
    }

    [Fact]
    public void New_folders_get_real_smoothing_frametiming_defaults_and_existing_files_are_left_alone()
    {
        var text = HookDllSettings.DefaultFrametimingIni();
        Assert.StartsWith("[frametiming]", text);
        Assert.Contains("\r\nHalfRateDraw=1\r\n", text);
        Assert.Contains("\r\nVariableRate=1\r\n", text);
        Assert.Contains("\r\nAllowOnlineSkip=1\r\n", text);
        Assert.Contains("\r\nEnabled=1\r\n", text);
        Assert.Contains("\r\nDrawCap30=0\r\n", text);
        Assert.Contains("\r\nVariableRateCatchUp=0\r\n", text);
        Assert.Contains("\r\nDipMode=0\r\n", text);
        Assert.Contains("\r\nAllowOnlineSkipM2=0\r\n", text);
        Assert.Contains("\r\nSkipMethod=2\r\n", text);
        Assert.Contains("\r\nSkipStages=none\r\n", text);
        Assert.Contains("\r\nLogicCatchUpEffectBegin=3\r\n", text);
        Assert.Contains($"\r\n{HookDllSettings.ParticleSafeDefaultsMarker}=1\r\n", text);
        Assert.DoesNotContain("SkipStages=23", text);
        Assert.Contains("\r\nDesyncLog=1\r\n", text);
        Assert.Contains("\r\nDesyncEveryFrame=0\r\n", text);
        Assert.Contains("\r\nLogicCatchUp=0\r\n", text);   // [0.1.0-pre.8] off until a hook fix for white flashes lands
        Assert.Contains("\r\nLogicCatchUpOnline=0\r\n", text);
        Assert.Contains("\r\nLogicCatchUpProbe=0\r\n", text);
        Assert.Contains($"\r\n{HookDllSettings.LogicCatchUpOffMarker}=1\r\n", text);
        Assert.DoesNotContain("HalfRateDraw=0", text);
        Assert.DoesNotContain("LogicCatchUp=1", text);
        Assert.DoesNotContain("Leave at 2", text);
        Assert.DoesNotContain("DesyncLog=0", text);
        Assert.False(text.StartsWith('\uFEFF'));
        Assert.DoesNotContain("'", text);
        Assert.Contains("\r\n", text);
        Assert.DoesNotContain('\n', text.Replace("\r\n", ""));

        var cab = Path.Combine(Path.GetTempPath(), "hookft-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cab);
        try
        {
            var s = new HookDllSettings(new Run(), Path.GetTempPath());
            Assert.True(s.EnsureFrametimingIni(cab));
            var path = Path.Combine(cab, HookDllSettings.FrametimingIniName);
            var wrote = File.ReadAllText(path);
            Assert.Equal(text, wrote);
            Assert.False(s.EnsureFrametimingIni(cab));
            File.WriteAllText(path, "Enabled=1\r\nHalfRateDraw=0\r\nVariableRate=0\r\nAllowOnlineSkip=0\r\n");
            Assert.False(s.EnsureFrametimingIni(cab));
            var kept = File.ReadAllText(path);
            Assert.Contains("HalfRateDraw=0", kept);
            Assert.DoesNotContain("HalfRateDraw=1", kept);
        }
        finally { Directory.Delete(cab, true); }
    }

    [Fact]
    public void Ping_overlay_defaults_to_simple_with_a_fully_transparent_background()
    {
        Assert.Equal("0", HookPlayerOptions.All.Single(x => x.Key == "PingOverlayOpacity").Default);
        Assert.Equal("simple", HookPlayerOptions.All.Single(x => x.Key == "PingOverlayProfile").Default);
        Assert.Equal("70", HookPlayerOptions.All.Single(x => x.Key == "PingOverlayScale").Default);
        Assert.Equal("0", HookDllSettings.RecommendedDefault("PingOverlayOpacity", "x"));
        Assert.Equal("70", HookDllSettings.RecommendedDefault("PingOverlayScale", "x"));
        Assert.Equal("1", HookPlayerOptions.All.Single(x => x.Key == "LmSingleCab").Default);
    }

    private sealed class Run : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }
}
