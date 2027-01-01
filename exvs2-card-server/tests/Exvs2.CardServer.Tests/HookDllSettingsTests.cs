using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class HookDllSettingsTests
{
    private sealed class Run : ICabRunningCheck { public string? Running; public string? RunningIn(string folder) => Running; }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hookset-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

    [Fact]
    public void EveryPatchIsOn_WhenTheIniIsMissing_AndASwitchWritesOnlyItsKey_WithABackup()
    {
        var cab = Tmp(); var ship = Tmp();
        var run = new Run();
        var s = new HookDllSettings(run, ship) { LockNetcode = false };   // [2026-12-02] unlocked: the switch mechanics
        var st = s.Read(cab);
        Assert.False(st.IniPresent); Assert.True(st.Enabled);
        Assert.Equal(new[] { "PairKeepSearching", "FreePlayNoEnd", "DynamicInputDelay" }, st.Patches.Select(p => p.Key));
        Assert.All(st.Patches, p => Assert.True(p.On));

        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), "; mine\r\n[hook]\r\nEnabled=1\r\nLog=0\r\n");
        s.Set(cab, "FreePlayNoEnd", false);   // [2026-12-13] DynamicInputDelay is always on (NetcodeLockTests)
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("; mine", text); Assert.Contains("Log=0", text); Assert.Contains("FreePlayNoEnd=0", text);
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        st = s.Read(cab);
        Assert.False(st.Patches.Single(p => p.Key == "FreePlayNoEnd").On);
        s.Set(cab, "FreePlayNoEnd", true);
        Assert.True(s.Read(cab).Patches.Single(p => p.Key == "FreePlayNoEnd").On);

        run.Running = "vsac29_Release.exe is running";
        s.Set(cab, "FreePlayNoEnd", false);   // hook ini may be saved while the cab runs
        Assert.Contains("FreePlayNoEnd=0", File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName)));
        Assert.Throws<GameFolderException>(() => s.Set(cab, "Bogus", false));
        Assert.Throws<GameFolderException>(() => s.Install(cab));   // hook DLL replace stays blocked
    }

    [Fact]
    public void Install_CopiesTheShippedDll_AndWritesTheDefaultIni_OnlyWhenAsked()
    {
        var cab = Tmp(); var ship = Tmp();
        var s = new HookDllSettings(new Run(), ship);
        Assert.False(s.Read(cab).CanInstall);
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 2, 3 });
        Assert.Throws<GameFolderException>(() => s.Install(cab)); // no cab exe here
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9 });
        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), new byte[] { 7 });
        s.Install(cab);
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName)));
        Assert.Single(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
        Assert.Equal(new byte[] { 9 }, File.ReadAllBytes(Path.Combine(cab, "vsac29_Release.exe")));
        var st = s.Read(cab);
        Assert.True(st.DllPresent); Assert.True(st.IniPresent); Assert.All(st.Patches, p => Assert.True(p.On));
    }

    // ------------------------------------------------------------------ [2026-11-20] auto-install for new folders

    private static (string Cab, string Ship, HookDllSettings S, Run R) Fresh()
    {
        var cab = Tmp(); var ship = Tmp(); var run = new Run();
        File.WriteAllBytes(Path.Combine(ship, ExeFingerprints.HookDllName), new byte[] { 1, 1, 0 });
        File.WriteAllBytes(Path.Combine(cab, "vsac29_Release.exe"), new byte[] { 9, 9 });
        return (cab, ship, new HookDllSettings(run, ship), run);
    }

    [Fact]
    public void AutoInstall_puts_the_dll_and_an_all_on_ini_in_a_new_folder_and_never_touches_the_exe()
    {
        var (cab, _, s, _) = Fresh();
        var r = s.AutoInstall(cab);
        Assert.Equal("installed", r.State);
        Assert.False(r.KeptIni);
        Assert.Equal(new byte[] { 1, 1, 0 }, File.ReadAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName)));
        Assert.Equal(new byte[] { 9, 9 }, File.ReadAllBytes(Path.Combine(cab, "vsac29_Release.exe")));
        Assert.DoesNotContain(Directory.GetFiles(cab), f => Path.GetFileName(f).StartsWith("vsac29_Release.exe.", StringComparison.Ordinal));   // no exe backup: never touched
        var st = s.Read(cab);
        Assert.True(st.Enabled); Assert.All(st.Patches, p => Assert.True(p.On));
        Assert.Equal("already", s.AutoInstall(cab).State);   // again: nothing changes, no backup
        Assert.Empty(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
    }

    [Fact]
    public void AutoInstall_backs_up_a_dll_that_is_not_ours_and_keeps_the_players_ini_switches()
    {
        var (cab, _, s, _) = Fresh();
        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), new byte[] { 6, 6, 6 });   // e.g. another xinput wrapper
        var mine = "; mine\r\n[hook]\r\nEnabled=1\r\nDynamicInputDelay=0\r\n";
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), mine);
        var r = s.AutoInstall(cab);
        Assert.Equal("replaced", r.State);
        Assert.True(r.KeptIni);
        Assert.Contains("backed up", r.Message);
        var bak = Assert.Single(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
        Assert.Equal(new byte[] { 6, 6, 6 }, File.ReadAllBytes(bak));
        var ini = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("; mine", ini);
        Assert.DoesNotContain("DynamicInputDelay=", ini);   // [2026-12-13] netcode lock: the line is removed, the hook runs it on
        Assert.Contains("PairKeepSearching=1", ini);    // missing keys are added at built-in defaults
        Assert.True(s.Read(cab).Patches.Single(p => p.Key == "DynamicInputDelay").On);
        Assert.True(s.Read(cab).Patches.Single(p => p.Key == "PairKeepSearching").On);
    }

    [Fact]
    public void AutoInstall_skips_a_running_game_a_folder_without_the_exe_and_a_client_without_the_dll()
    {
        var (cab, _, s, run) = Fresh();
        run.Running = "vsac29_Release.exe is running";
        var r = s.AutoInstall(cab);
        Assert.Equal("skipped", r.State);
        Assert.Contains("running", r.Message);
        Assert.False(File.Exists(Path.Combine(cab, ExeFingerprints.HookDllName)));
        Assert.False(File.Exists(Path.Combine(cab, HookDllSettings.IniName)));

        var empty = Tmp();
        Assert.Equal("skipped", new HookDllSettings(new Run(), Fresh().Ship).AutoInstall(empty).State);   // no cab exe
        Assert.Equal("skipped", new HookDllSettings(new Run(), Tmp()).AutoInstall(Fresh().Cab).State);   // nothing shipped
    }

    [Fact]
    public void Install_backs_up_a_foreign_dll_even_when_a_backup_with_the_same_name_already_exists()
    {
        var (cab, ship, _, _) = Fresh();
        var stamp = new DateTime(2026, 12, 4, 12, 26, 0, 123);
        var cat = new FolderBackups(() => new DateTimeOffset(stamp, TimeSpan.Zero));
        var s = new HookDllSettings(new Run(), ship, () => stamp) { Catalog = cat };
        var dll = Path.Combine(cab, ExeFingerprints.HookDllName);
        File.WriteAllBytes(dll, new byte[] { 6, 6, 6 });
        // Catalog already has this exact SHA (the earlier bug left the live file in place and then File.Move failed).
        Assert.NotNull(cat.Snapshot(cab, dll, force: true, move: false, note: "Earlier copy"));
        Assert.True(File.Exists(dll));
        // A sidecar with the stamp Install would have used also already exists.
        File.WriteAllBytes(dll + HookDllSettings.BackupTag + stamp.ToString("yyyyMMdd-HHmmss-fff"), new byte[] { 8 });

        var msg = s.Install(cab);

        Assert.Contains("backed up", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new byte[] { 1, 1, 0 }, File.ReadAllBytes(dll));
        Assert.True(cat.List(cab).Count(e => e.Kind == FolderBackups.KindHook) >= 2);
        Assert.DoesNotContain("already exists", msg, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_of_the_same_approved_hook_is_a_noop()
    {
        var (cab, _, s, _) = Fresh();
        File.WriteAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName), new byte[] { 1, 1, 0 });
        var before = Directory.GetFiles(cab).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var msg = s.Install(cab);
        Assert.Contains("already this version", msg, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new byte[] { 1, 1, 0 }, File.ReadAllBytes(Path.Combine(cab, ExeFingerprints.HookDllName)));
        Assert.Empty(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
        // The ini and frametiming file may be created on first install; a second call must not rewrite the DLL or add another backup.
        s.Install(cab);
        Assert.Empty(Directory.GetFiles(cab, ExeFingerprints.HookDllName + HookDllSettings.BackupTag + "*"));
    }

    [Fact]
    public void AutoInstall_asks_to_install_the_hook_when_the_cab_is_running_not_exe_patches()
    {
        var (cab, _, s, run) = Fresh();
        run.Running = "vsac29_Release.exe is running";
        var r = s.AutoInstall(cab);
        Assert.Equal("skipped", r.State);
        Assert.Contains("Close it, then press Install the hook.", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Exe patches", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NameWatch_keys_ship_off_with_a_comment_and_can_be_set_while_the_cab_is_running()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nNameWatch=0\r\n", ini);
        Assert.Contains("\r\nNameWatchNames=\r\n", ini);
        Assert.Contains("; NameWatch: Debug only, needs Trace=1", ini);
        Assert.Contains("; NameWatchNames: ", ini);
        var cab = Tmp(); var run = new Run();
        var s = new HookDllSettings(run, Tmp());
        s.SetValue(cab, "NameWatchNames", "Server,Amuro,Sayla,Kamille");
        s.Set(cab, "NameWatch", true);
        var st = s.Read(cab);
        Assert.Equal("1", st.Settings.Single(x => x.Key == "NameWatch").Value);
        Assert.Equal("0", st.Settings.Single(x => x.Key == "NameWatch").Default);
        Assert.Equal("Server,Amuro,Sayla,Kamille", st.Settings.Single(x => x.Key == "NameWatchNames").Value);
        run.Running = "cab is running";
        s.Set(cab, "NameWatch", false);   // hook ini may be saved while the cab runs
        Assert.Equal("0", s.Read(cab).Settings.Single(x => x.Key == "NameWatch").Value);
    }

    [Fact]
    public void CardTrace_key_ships_off_with_a_comment()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nCardTrace=0\r\n", ini);
        Assert.Contains("; CardTrace: Debug only, needs Trace=1", ini);
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        s.Set(cab, "CardTrace", true);
        var st = s.Read(cab);
        Assert.Equal("1", st.Settings.Single(x => x.Key == "CardTrace").Value);
        Assert.Equal("0", st.Settings.Single(x => x.Key == "CardTrace").Default);
    }

    [Fact]
    public void NameRestore_key_ships_off_with_a_comment()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nNameRestore=0\r\n", ini);
        Assert.Contains("; NameRestore: Test only, needs Trace=1", ini);
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        s.Set(cab, "NameRestore", true);
        var st = s.Read(cab);
        Assert.Equal("1", st.Settings.Single(x => x.Key == "NameRestore").Value);
        Assert.Equal("0", st.Settings.Single(x => x.Key == "NameRestore").Default);
    }

    [Theory]
    [InlineData("TimeRentalInfinite", "; TimeRentalInfinite: Time Rental never runs out")]
    [InlineData("NoMenuTimers", "; NoMenuTimers: Menu and select countdowns stop at 0")]
    [InlineData("TeamUpPracticeHold", "; TeamUpPracticeHold: Team Up pair practice: when the practice is stuck loading")]
    [InlineData("PracticeNetTrace", "; PracticeNetTrace: Team Up practice diagnosis: while searching or in the waiting practice")]
    [InlineData("SharedIpReuseAddr", "; SharedIpReuseAddr: Sets SO_REUSEADDR on this cab's discovery")]
    public void Dev13_mod_keys_ship_off_with_a_comment(string key, string comment)
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains($"\r\n{key}=0\r\n", ini);
        Assert.Contains(comment, ini);
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        s.Set(cab, key, true);
        var st = s.Read(cab);
        Assert.Equal("1", st.Settings.Single(x => x.Key == key).Value);
        Assert.Equal("0", st.Settings.Single(x => x.Key == key).Default);
    }

    [Fact]
    public void DefaultIni_lists_every_hook_key_at_its_built_in_default()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("[hook]", ini);
        Assert.Contains("Enabled=1", ini);
        foreach (var k in HookDllSettings.Known.Where(k => !HookDllSettings.IsHiddenAlwaysOn(k.Key))) Assert.Contains($"{k.Key}=1", ini);
        Assert.DoesNotContain("DynamicInputDelay=", ini);   // [2026-12-13] netcode lock: always on, no setting
        foreach (var k in HookDllSettings.Extra) Assert.Contains($"{k.Key}={HookDllSettings.RecommendedDefault(k.Key, k.Default)}", ini);
        Assert.Contains("InputRedundancy=4", ini);
        Assert.Contains("\r\nAgreedStartDelay=1\r\n", ini);   // on in the locked profile (needs a hook that retries until GO)
        Assert.DoesNotContain("\r\nOverlay=", ini);   // the old overlay window is gone
        Assert.Contains("SmartDelayLower=0", ini);
        Assert.Contains("SmartDelay=1", ini);
        Assert.Contains("Log=1", ini);
        Assert.Contains("JitterHoldMs=10000", ini);
        Assert.Contains("JitterLowerStepMs=5000", ini);
        Assert.Contains("JitterRaiseBurst=0", ini);
        Assert.DoesNotContain("PairKeepSearching=0", ini);
        var picked = HookDllSettings.DefaultIni(new Dictionary<string, bool> { ["PairKeepSearching"] = false, ["FreePlayNoEnd"] = true, ["DynamicInputDelay"] = false });
        Assert.Contains("PairKeepSearching=0", picked);
        Assert.Contains("FreePlayNoEnd=1", picked);
        Assert.DoesNotContain("DynamicInputDelay=", picked);   // [2026-12-13] netcode lock: never written, always on
        Assert.DoesNotContain("DynamicInputDelay=", HookDllSettings.DefaultIni(new Dictionary<string, bool> { ["DynamicInputDelay"] = false }, lockNetcode: false));
        Assert.Contains("InputRedundancy=4", picked); // locked profile, untouched by patch switches
    }

    [Fact]
    public void SetValue_writes_an_extra_hook_key_and_rejects_an_unknown_one()
    {
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };   // [2026-12-02] unlocked for this test
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), HookDllSettings.DefaultIni());
        s.SetValue(cab, "InputRedundancy", "2");
        s.Set(cab, "PingOverlay", true);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("InputRedundancy=2", text);
        Assert.Contains("PingOverlay=1", text);
        var st = s.Read(cab);
        Assert.Equal("2", st.Settings.Single(x => x.Key == "InputRedundancy").Value);
        Assert.Equal("1", st.Settings.Single(x => x.Key == "PingOverlay").Value);
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "Bogus", "1"));
        Assert.Throws<GameFolderException>(() => s.SetValue(cab, "InputRedundancy", "9"));
    }

    // [2026-12-02 items 14-16] the shared netcode profile and the overlay defaults
    [Fact]
    public void Netcode_profile_is_locked_by_default_and_new_ini_matches_the_shipped_delay_hook()
    {
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        Assert.True(s.LockNetcode);
        var ini = HookDllSettings.DefaultIni();
        foreach (var (k, v) in HookDllSettings.NetcodeProfile.Where(e => !HookDllSettings.IsHiddenAlwaysOn(e.Key))) Assert.Contains($"\r\n{k}={v}\r\n", ini);
        Assert.Contains("\r\nPingOverlay=1\r\n", ini);
        Assert.Contains("\r\nPingOverlayPos=bottomleft\r\n", ini);
        Assert.Contains("\r\nPingOverlayWhen=battle\r\n", ini);
        Assert.DoesNotContain("\r\nOverlay=", ini);
        Assert.Equal("1", HookDllSettings.NetcodeProfile["DynamicInputDelay"]);
        Assert.Equal("9", HookDllSettings.NetcodeProfile["MaxInputDelay"]);
        Assert.Equal("9", HookDllSettings.NetcodeProfile["PingProfileLow.MaxInputDelay"]);
        Assert.Equal("9", HookDllSettings.NetcodeProfile["PingProfileMid.MaxInputDelay"]);
        Assert.Equal("10", HookDllSettings.NetcodeProfile["PingProfileHigh.MaxInputDelay"]);   // only the over-154 ms profile may go to 10
        Assert.Equal("1", HookDllSettings.NetcodeProfile["PingProfileLow.SmartDelayMargin"]);
        Assert.Equal("1", HookDllSettings.NetcodeProfile["PingProfileMid.SmartDelayMargin"]);
        Assert.Equal("1", HookDllSettings.NetcodeProfile["PingProfileHigh.SmartDelayMargin"]);
        Assert.Equal("1", HookDllSettings.NetcodeProfile["SubFrameTimeSync"]);
        Assert.Contains("\r\nSubFrameTimeSync=1\r\n", ini);
        Assert.Equal("1", HookDllSettings.NetcodeProfile["AgreedStartDelay"]);

        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), ini);
        var ex = Assert.Throws<GameFolderException>(() => s.SetValue(cab, "InputRedundancy", "2"));
        Assert.Equal(HookDllSettings.NetcodeLockedMessage, ex.Message);
        Assert.Throws<GameFolderException>(() => s.Set(cab, "DynamicInputDelay", false));
        s.SetValue(cab, "InputRedundancy", "4");          // the profile's own value is fine
        s.SetValue(cab, "PingOverlayPos", "bl");          // overlay looks stay the player's choice
        Assert.Contains("PingOverlayPos=bl", File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName)));

        // an ini from elsewhere with other netcode values is brought back to the profile on the next install check
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), "[hook]\r\nEnabled=1\r\nDynamicInputDelay=0\r\nStartDelayFromPing=1\r\nSmartDelay=0\r\n");
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.DoesNotContain("DynamicInputDelay=", text);   // [2026-12-13] netcode lock
        Assert.Contains("StartDelayFromPing=0", text);
        Assert.Contains("SmartDelay=1", text);
        Assert.Equal(HookDllSettings.ShippedHookLabel, HookDllSettings.ReadShippedVersion(HookDllSettings.ShippedHookLabel + "\n" + HookDllSettings.ShippedHookVersion));
    }

    [Fact]
    public void EnsureIniKeys_adds_missing_hold_keys_at_the_new_defaults_and_keeps_existing_values()
    {
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp()) { LockNetcode = false };   // [2026-12-14] unlocked: this test is about the one-time move and a value that is set by hand (a locked cab resets netcode keys on every start)
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), $"[hook]\r\nEnabled=1\r\nJitterHoldMs=0\r\n{HookDllSettings.TesterDefaultsMarker}=1\r\n");   // already moved once
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("JitterHoldMs=0", text);   // already moved once: the tester's 0 is left alone
        Assert.Contains("JitterLowerStepMs=5000", text);
        Assert.Contains("JitterRaiseBurst=0", text);

        var fresh = Tmp();
        s.EnsureIniKeys(fresh);
        var created = File.ReadAllText(Path.Combine(fresh, HookDllSettings.IniName));
        Assert.Contains("JitterHoldMs=10000", created);
        Assert.Contains("JitterLowerStepMs=5000", created);
        Assert.Contains("JitterRaiseBurst=0", created);
    }

    [Fact]
    public void EnsureIniKeys_moves_an_older_locked_ini_to_the_start_delay_on_and_High_cap_10_margin_1_profile()
    {
        var cab = Tmp();
        var s = new HookDllSettings(new Run(), Tmp());
        Assert.True(s.LockNetcode);
        // an ini written by 0.1.0-pre.5: start delay agreement off, High cap 9, High margin 0
        var old = HookDllSettings.DefaultIni(lockNetcode: true)
            .Replace("\r\nAgreedStartDelay=1\r\n", "\r\nAgreedStartDelay=0\r\n")
            .Replace("\r\nPingProfileHigh.MaxInputDelay=10\r\n", "\r\nPingProfileHigh.MaxInputDelay=9\r\n")
            .Replace("\r\nPingProfileHigh.SmartDelayMargin=1\r\n", "\r\nPingProfileHigh.SmartDelayMargin=0\r\n");
        Assert.Contains("\r\nAgreedStartDelay=0\r\n", old);
        Assert.Contains("\r\nPingProfileHigh.MaxInputDelay=9\r\n", old);
        Assert.Contains("\r\nPingProfileHigh.SmartDelayMargin=0\r\n", old);
        File.WriteAllText(Path.Combine(cab, HookDllSettings.IniName), old);
        Assert.NotEqual(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(cab));   // pre.5 cabs no longer share the profile
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Path.Combine(cab, HookDllSettings.IniName));
        Assert.Contains("AgreedStartDelay=1", text);
        Assert.Contains("PingProfileHigh.MaxInputDelay=10", text);
        Assert.Contains("PingProfileHigh.SmartDelayMargin=1", text);
        // the base, Low and Mid caps stay at 9
        Assert.Contains("\r\nMaxInputDelay=9\r\n", text);
        Assert.Contains("PingProfileLow.MaxInputDelay=9", text);
        Assert.Contains("PingProfileMid.MaxInputDelay=9", text);
        Assert.Equal(NetcodeFingerprint.Shared, NetcodeFingerprint.OfFolder(cab));
    }
}
