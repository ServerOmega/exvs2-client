using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-12] Shipped hook defaults: an existing cab xinput-hook.ini is moved once to the 2026-12-12 netcode, latency,
/// recovery and display defaults (marker ClientHookDefaults20261212), whatever values it had, so every player starts the same.
/// After the marker is set, the player's own later changes stay.</summary>
public class HookDefaults20261212Tests
{
    private sealed class Run : ICabRunningCheck
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string? RunningIn(string folder) => Busy.Contains(Path.GetFullPath(folder)) ? "the game is running from this folder; close it first" : null;
    }

    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "hookdef1212-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.Defaults20261212Marker;

    // an existing cab ini written by an earlier Client, with older values and every earlier marker present
    private const string OldIni =
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\nNativeResolution=0\r\nShortWaitRescueMs=2\r\nMicroDupSendMs=0\r\n" +
        "SmartDelayLossMargin=0\r\nStuckResultsRescueMs=0\r\nUltraLowDelayRttMs=0\r\nSmartDelayMargin=1\r\nLateFrameStart=0\r\n" +
        "VsyncOff=1\r\nCleanQuit=2\r\nClientHookDefaults20261208=1\r\nClientInputDelayDefaultsOn=1\r\nClientLowLatencyDefaultsOn=1\r\nClientUltraLow26On=1\r\n";

    [Fact]
    public void New_ini_has_the_shipped_defaults_and_the_marker()
    {
        var ini = HookDllSettings.DefaultIni();
        foreach (var (k, v) in HookDllSettings.Defaults20261212.Where(e => !HookDllSettings.IsHiddenAlwaysOn(e.Key))) Assert.Contains($"\r\n{k}={v}\r\n", ini);
        Assert.DoesNotContain("DynamicInputDelay=", ini);   // [2026-12-13] netcode lock: never written
        Assert.Contains($"\r\n{Marker}=1\r\n", ini);
        Assert.Contains($"\r\n; {Marker}: ", ini);
        Assert.Contains("\r\nHolePunch=1\r\n", ini);
        Assert.Contains("\r\nIpv6Direct=1\r\n", ini);
        Assert.Contains("\r\nFastRoomFail=1\r\n", ini);
    }

    [Fact]
    public void Old_values_are_overridden_once_and_the_marker_is_set()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes(OldIni));
        Assert.True(HookDllSettings.ApplyDefaults20261212(doc, out var changes));
        foreach (var (k, v) in HookDllSettings.Defaults20261212.Where(e => !HookDllSettings.IsHiddenAlwaysOn(e.Key))) Assert.Equal(v, doc.Get(HookDllSettings.Section, k)?.Trim());
        Assert.Equal("1", doc.Get(HookDllSettings.Section, Marker));
        Assert.Contains("NativeResolution 0 -> 1", changes);
        Assert.Contains("ShortWaitRescueMs 2 -> auto", changes);
        Assert.Contains("MicroDupSendMs 0 -> auto", changes);
        Assert.Contains("SmartDelayLossMargin 0 -> 1", changes);
        Assert.Contains("StuckResultsRescueMs 0 -> 4000", changes);
        Assert.Contains("UltraLowDelayRttMs 0 -> 26", changes);
        Assert.Equal("1", doc.Get(HookDllSettings.Section, "VsyncOff"));   // VsyncOff is left as the player had it

        // the player changes a value afterwards: a second run leaves it alone
        doc.Set(HookDllSettings.Section, "NativeResolution", "0");
        doc.Set(HookDllSettings.Section, "ShortWaitRescueMs", "3");
        Assert.False(HookDllSettings.ApplyDefaults20261212(doc, out var again));
        Assert.Empty(again);
        Assert.Equal("0", doc.Get(HookDllSettings.Section, "NativeResolution"));
        Assert.Equal("3", doc.Get(HookDllSettings.Section, "ShortWaitRescueMs"));
    }

    [Fact]
    public void A_marker_at_0_runs_the_move_again()
    {
        var doc = IniText.Parse(Encoding.ASCII.GetBytes(OldIni + Marker + "=0\r\n"));
        Assert.True(HookDllSettings.ApplyDefaults20261212(doc, out _));
        Assert.Equal("1", doc.Get(HookDllSettings.Section, Marker));
        Assert.Equal("1", doc.Get(HookDllSettings.Section, "NativeResolution"));
    }

    [Fact]
    public void Cab_ini_is_moved_once_on_disk_and_later_changes_stay()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni, Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.AutoInstallAll(new[] { cab });
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nNativeResolution=1\r\n", text);
        Assert.Contains("\r\nShortWaitRescueMs=auto\r\n", text);
        Assert.Contains("\r\nMicroDupSendMs=auto\r\n", text);
        Assert.Contains("\r\nSmartDelayLossMargin=1\r\n", text);
        Assert.Contains("\r\nStuckResultsRescueMs=4000\r\n", text);
        Assert.Contains("\r\nUltraLowDelayRttMs=26\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("; old Client ini\r\n", text);
        Assert.Contains("\r\nCleanQuit=2\r\n", text);

        // a value set by hand after the move survives the next upkeep
        File.WriteAllText(Ini(cab), text.Replace("\r\nUltraLowDelayRttMs=26\r\n", "\r\nUltraLowDelayRttMs=20\r\n"), Encoding.ASCII);
        s.AutoInstallAll(new[] { cab });
        Assert.Contains("\r\nUltraLowDelayRttMs=20\r\n", File.ReadAllText(Ini(cab)));
    }

    [Fact]
    public void New_keys_are_known_and_checked()
    {
        foreach (var k in new[] { "SmartDelayLossMargin", "MicroDupSendMs", "LowLatencyPresent", "StuckResultsRescueMs" })
        {
            Assert.True(HookDllSettings.IsKnownKey(k), k);
            Assert.True(HookPlayerOptions.IsPlayerFacing(k), k);   // [2026-12-13] on the Hook options screen
        }
        Assert.Empty(HookPlayerOptions.UnclassifiedKeys());
        Assert.Equal("auto", HookDllSettings.Normalize("MicroDupSendMs", "Auto"));
        Assert.Equal("3", HookDllSettings.Normalize("MicroDupSendMs", "3"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("MicroDupSendMs", "9"));
        Assert.Throws<GameFolderException>(() => HookDllSettings.Normalize("SmartDelayLossMargin", "3"));
        Assert.Equal("1", HookDllSettings.Normalize("NativeResolution", "1"));
    }
}
