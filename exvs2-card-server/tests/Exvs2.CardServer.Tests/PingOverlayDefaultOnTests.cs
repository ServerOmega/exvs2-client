using System.Text;
using Exvs2.CardServer.Local.GameFiles;
using Exvs2.CardServer.Local.Parity;
using Xunit;

namespace Exvs2.CardServer.Tests;

/// <summary>[2026-12-06] The in-game ping overlay is on by default: new inis get PingOverlay=1, and an existing ini with the
/// old default (PingOverlay=0) is turned on once. A player who turns it off afterwards stays off.</summary>
public class PingOverlayDefaultOnTests
{
    private sealed class Run : ICabRunningCheck { public string? RunningIn(string folder) => null; }
    private static string Tmp() { var d = Path.Combine(Path.GetTempPath(), "povlon-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }
    private static string Ini(string cab) => Path.Combine(cab, HookDllSettings.IniName);
    private static string Marker => HookDllSettings.PingOverlayDefaultMarker;

    private static string OldIni(string pingOverlay) =>
        "; old Client ini\r\n[hook]\r\nEnabled=1\r\nLog=1\r\n; PingOverlay: old note\r\nPingOverlay=" + pingOverlay + "\r\nPingOverlayPos=bl\r\n";

    [Fact]
    public void Defaults_are_on_everywhere_the_Client_reads_them()
    {
        Assert.Equal("1", HookDllSettings.Extra.Single(k => k.Key == "PingOverlay").Default);
        Assert.Equal("1", HookDllSettings.OverlayDefaults["PingOverlay"]);
        Assert.Equal("1", HookDllSettings.RecommendedDefault("PingOverlay", "0"));
        var o = HookPlayerOptions.All.Single(x => x.Key == "PingOverlay");
        Assert.Equal("1", o.Default);
        Assert.Contains("On by default", o.Note);
        Assert.DoesNotContain("Off by default", o.Note);
        Assert.DoesNotContain("Off by default", HookPlayerOptions.Groups.Single(g => g.Id == "overlay").Note);
        foreach (var lockNetcode in new[] { true, false })
        {
            var ini = HookDllSettings.DefaultIni(lockNetcode: lockNetcode);
            Assert.Contains("\r\nPingOverlay=1\r\n", ini);
            Assert.Contains($"\r\n{Marker}=1\r\n", ini);
            Assert.Contains($"\r\n; {Marker}: ", ini);
        }
    }

    [Fact]
    public void New_ini_is_crlf_ascii_without_bom_and_has_the_overlay_on()
    {
        var cab = Tmp();
        Assert.True(new HookDllSettings(new Run(), Tmp()).EnsureIniKeys(cab));
        var bytes = File.ReadAllBytes(Ini(cab));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var text = Encoding.ASCII.GetString(bytes);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        Assert.Contains("\r\nPingOverlay=1\r\n", text);
        Assert.True(HookOverlayFeed.Enabled(cab));
    }

    [Fact]
    public void Existing_ini_with_the_old_default_is_turned_on_once_and_backed_up()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni("0"), Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        Assert.True(s.EnsureIniKeys(cab));
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nPingOverlay=1\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        Assert.Contains("PingOverlayPos=bl\r\n", text);   // the player's other choices are kept
        Assert.Contains("; old Client ini", text);
        Assert.Single(Directory.GetFiles(cab, HookDllSettings.IniName + HookDllSettings.BackupTag + "*"));
        var bytes = File.ReadAllBytes(Ini(cab));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.DoesNotContain("\n", Encoding.ASCII.GetString(bytes).Replace("\r\n", ""));
        Assert.Equal(1, text.Split("\r\nPingOverlay=").Length - 1);
        Assert.Equal(1, text.Split($"\r\n{Marker}=").Length - 1);
    }

    [Fact]
    public void Turned_off_after_the_move_stays_off()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni("0"), Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.EnsureIniKeys(cab);
        s.Set(cab, "PingOverlay", false);
        Assert.Contains("\r\nPingOverlay=0\r\n", File.ReadAllText(Ini(cab)));
        Assert.False(s.EnsureIniKeys(cab));   // nothing more to add: the marker is there
        Assert.Contains("\r\nPingOverlay=0\r\n", File.ReadAllText(Ini(cab)));
        Assert.False(HookOverlayFeed.Enabled(cab));
    }

    [Fact]
    public void Turning_it_off_before_any_backfill_also_stays_off()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni("0"), Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        s.Set(cab, "PingOverlay", false);   // the first write after the update is the player's own "off"
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nPingOverlay=0\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
        s.EnsureIniKeys(cab);
        Assert.Contains("\r\nPingOverlay=0\r\n", File.ReadAllText(Ini(cab)));
    }

    [Fact]
    public void Changing_another_setting_first_still_applies_the_move()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), OldIni("0"), Encoding.ASCII);
        new HookDllSettings(new Run(), Tmp()).SetValue(cab, "PingOverlayPos", "tl");
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\r\nPingOverlay=1\r\n", text);
        Assert.Contains("PingOverlayPos=tl\r\n", text);
        Assert.Contains($"\r\n{Marker}=1\r\n", text);
    }

    [Fact]
    public void Already_on_or_missing_key_gets_the_marker_and_is_left_on()
    {
        var on = Tmp();
        File.WriteAllText(Ini(on), OldIni("1"), Encoding.ASCII);
        var s = new HookDllSettings(new Run(), Tmp());
        Assert.True(s.EnsureIniKeys(on));
        var t = File.ReadAllText(Ini(on));
        Assert.Contains("\r\nPingOverlay=1\r\n", t);
        Assert.Contains($"\r\n{Marker}=1\r\n", t);

        var none = Tmp();
        File.WriteAllText(Ini(none), "[hook]\r\nEnabled=1\r\n", Encoding.ASCII);
        Assert.True(s.EnsureIniKeys(none));
        var n = File.ReadAllText(Ini(none));
        Assert.Contains("PingOverlay=1\r\n", n);
        Assert.Contains($"{Marker}=1\r\n", n);
    }

    [Fact]
    public void Lf_ini_keeps_its_line_endings()
    {
        var cab = Tmp();
        File.WriteAllText(Ini(cab), "[hook]\nEnabled=1\nPingOverlay=0\n", Encoding.ASCII);
        new HookDllSettings(new Run(), Tmp()).EnsureIniKeys(cab);
        var text = File.ReadAllText(Ini(cab));
        Assert.Contains("\nPingOverlay=1\n", text);
        Assert.DoesNotContain("\r\n", text);
    }

    [Fact]
    public void Marker_is_not_a_hook_setting_shown_to_players()
    {
        Assert.False(HookDllSettings.IsKnownKey(Marker));
        Assert.DoesNotContain(Marker, HookPlayerOptions.All.Select(o => o.Key));
        Assert.DoesNotContain(Marker, HookDllSettings.PingOverlayKeys);
        Assert.False(Marker.StartsWith("PingOverlay", StringComparison.Ordinal));   // the hook's PingOverlay* parser never sees it
    }
}
