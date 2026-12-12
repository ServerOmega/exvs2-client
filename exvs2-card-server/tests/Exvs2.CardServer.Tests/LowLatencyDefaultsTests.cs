using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-12] Low latency defaults: LateFrameStart=1, UltraLowDelayRttMs=20 and ShortWaitRescueMs=auto in new inis, and a
/// one-time move of existing cab inis to them (marker ClientLowLatencyDefaultsOn in that cab's xinput-hook.ini). The move runs once
/// per cab, skips a running cab without marking it, keeps LateFrameStart=2 and other values, and keeps the player's later changes.
/// None of the three is a player switch in Hook settings.</summary>
public class LowLatencyDefaultsTests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "lowlatency-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.LowLatencyDefaultsMarker;
    private static int Count(string text, string needle) => text.Split(needle).Length - 1;

    // an existing cab ini written by an earlier Client: LateFrameStart held at 0, all earlier markers present
    private const string OldIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nMinInputDelay=2\r\n; LateFrameStart: old note\r\nLateFrameStart=0\r\n" +
        "LateFrameStartMarginMs=2\r\nCleanQuit=2\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n";

    [Fact]
    public void New_ini_has_the_low_latency_defaults_and_the_marker()
    {
        var ini = HookDllSettings.DefaultIni();
        Assert.Contains("\r\nLateFrameStart=1\r\n", ini);
        Assert.Contains("\r\nLateFrameStartMarginMs=2\r\n", ini);
        Assert.Contains("\r\nUltraLowDelayRttMs=20\r\n", ini);
        Assert.Contains("\r\nShortWaitRescueMs=auto\r\n", ini);
        Assert.Contains("\r\nMinInputDelay=2\r\n", ini);
        Assert.Contains($"\r\n{Marker}=1\r\n", ini);
        Assert.Contains($"\r\n; {Marker}: ", ini);
        foreach (var k in new[] { "LateFrameStart", "UltraLowDelayRttMs", "ShortWaitRescueMs" }) Assert.Contains($"\r\n; {k}: ", ini);
        Assert.DoesNotContain("\r\nLateFrameStart=0\r\n", ini);
        Assert.DoesNotContain("\n", ini.Replace("\r\n", ""));
        Assert.True(ini.All(ch => ch < 128));
    }

    [Fact]
    public void The_three_keys_are_known_and_not_player_switches()
    {
        foreach (var k in new[] { "LateFrameStart", "UltraLowDelayRttMs", "ShortWaitRescueMs" })
        {
            Assert.True(HookDllSettings.IsKnownKey(k));
            Assert.True(HookPlayerOptions.IsExcluded(k));
            Assert.False(HookPlayerOptions.IsPlayerFacing(k));
        }
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
        Assert.Equal("1", HookDllSettings.Normalize("LateFrameStart", "1"));
        Assert.Equal("0", HookDllSettings.Normalize("LateFrameStart", "0"));
        Assert.Equal("20", HookDllSettings.Normalize("UltraLowDelayRttMs", "20"));
        Assert.Equal("0", HookDllSettings.Normalize("UltraLowDelayRttMs", "0"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("UltraLowDelayRttMs", "61"));
        Assert.Equal("auto", HookDllSettings.Normalize("ShortWaitRescueMs", "AUTO"));
        Assert.Equal("5", HookDllSettings.Normalize("ShortWaitRescueMs", "5"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("ShortWaitRescueMs", "11"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("ShortWaitRescueMs", "soon"));
        Assert.Equal((2, 4), HookDllSettings.Ranges["MinInputDelay"]);   // unchanged: UltraLowDelayRttMs=20 works with MinInputDelay=2
    }

    [Fact]
    public void Existing_ini_is_moved_once_backed_up_and_other_lines_stay()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nLateFrameStart=1\r\n", text);
        Assert.Contains("\r\nUltraLowDelayRttMs=20\r\n", text);
        Assert.Contains("\r\nShortWaitRescueMs=auto\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("; old Client ini\r\n", text);
        Assert.Contains("; LateFrameStart: old note\r\n", text);
        Assert.Contains("\r\nLateFrameStartMarginMs=2\r\n", text);
        Assert.Contains("\r\nCleanQuit=2\r\n", text);
        Assert.Contains("\r\nLog=1\r\n", text);
        var bytes = File.ReadAllBytes(Ini(cab));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("\n", Encoding.ASCII.GetString(bytes).Replace("\r\n", ""));
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        var note = Assert.Single(s.DefaultsMigrationNotes);
        Assert.Contains("switched low latency settings to the new defaults once (", note);
        Assert.Contains("LateFrameStart 0 -> 1", note);
    }

    [Fact]
    public void Missing_keys_are_added_at_the_low_latency_defaults_and_zeros_are_raised()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nUltraLowDelayRttMs=0\r\nShortWaitRescueMs=0\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nLateFrameStart=1\r\n", text);
        Assert.Contains("\r\nUltraLowDelayRttMs=20\r\n", text);
        Assert.Contains("\r\nShortWaitRescueMs=auto\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
    }

    [Fact]
    public void LateFrameStart_2_and_other_values_are_kept()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nLateFrameStart=2\r\nUltraLowDelayRttMs=30\r\nShortWaitRescueMs=3\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nLateFrameStart=2\r\n", text);
        Assert.Contains("\r\nUltraLowDelayRttMs=30\r\n", text);
        Assert.Contains("\r\nShortWaitRescueMs=3\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
    }

    [Fact]
    public void Does_not_run_twice_so_turning_them_off_later_sticks()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        Assert.Single(s.DefaultsMigrationNotes);

        s.SetValue(cab, "LateFrameStart", "0");   // turned off by hand after the move
        s.SetValue(cab, "UltraLowDelayRttMs", "0");
        s.AutoInstallAll(new[] { cab });
        s.AutoInstallAll(new[] { cab });
        Assert.Empty(s.DefaultsMigrationNotes);
        s.EnsureIniKeys(cab);
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nLateFrameStart=0\r\n", text);
        Assert.Contains("\r\nUltraLowDelayRttMs=0\r\n", text);
        Assert.Equal(1, Count(text, $"\r\n{Marker}="));
    }

    [Fact]
    public void Running_cab_is_skipped_without_being_marked_and_moved_on_the_next_chance()
    {
        var running = Tmp();
        File.WriteAllText(Ini(running), OldIni, Encoding.ASCII);
        var run = new Run();
        run.Busy.Add(Path.GetFullPath(running));
        var s = new HookDllSettings(run, Tmp());
        s.AutoInstallAll(new[] { running });
        Assert.Equal(OldIni, File.ReadAllText(Ini(running)));
        Assert.Empty(s.DefaultsMigrationNotes);

        run.Busy.Clear();
        s.AutoInstallAll(new[] { running });
        var after = File.ReadAllText(Ini(running));
        Assert.Contains("\r\nLateFrameStart=1\r\n", after);
        Assert.Contains($"\r\n{Marker}=1\r\n", after);
        Assert.Single(s.DefaultsMigrationNotes);
    }

    [Fact]
    public void Already_at_the_defaults_only_gets_the_marker()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\r\nEnabled=1\r\nLateFrameStart=1\r\nUltraLowDelayRttMs=20\r\nShortWaitRescueMs=auto\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\n", Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("low latency settings were already at the new defaults", Assert.Single(s.DefaultsMigrationNotes));
    }
}
